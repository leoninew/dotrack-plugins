package pairing

import (
	"context"
	"crypto/rand"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log/slog"
	"math/big"
	"net/http"
	"strings"
	"time"

	"github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/internal/registry"
	v1 "github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/protocol/v1"
)

const maxPairingRequestBodyBytes = 16 * 1024

func (b *Broker) HandleCreatePairing(w http.ResponseWriter, r *http.Request) {
	var req v1.CreatePairingRequest
	if !decodeJSONBody(r, &req) {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidRequest, "Malformed JSON request body")
		return
	}

	req.AgentID = strings.TrimSpace(req.AgentID)
	req.ClientDeviceID = strings.TrimSpace(req.ClientDeviceID)
	req.ClientKeyAlgorithm = strings.TrimSpace(req.ClientKeyAlgorithm)
	req.ClientPublicKey = strings.TrimSpace(req.ClientPublicKey)
	req.ClientProof = strings.TrimSpace(req.ClientProof)
	req.ClientProofIssuedAt = strings.TrimSpace(req.ClientProofIssuedAt)
	req.JoinProof = strings.TrimSpace(req.JoinProof)

	if !v1.IsValidAgentID(req.AgentID) {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidAgentID, "Invalid agentId format")
		return
	}
	if !v1.IsValidClientDeviceID(req.ClientDeviceID) {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidDeviceAuth, "Invalid clientDeviceId format")
		return
	}
	if req.ClientKeyAlgorithm != v1.KeyAlgorithmEd25519 {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidDeviceAuth, "Unsupported clientKeyAlgorithm; expected ed25519")
		return
	}
	pubKey, err := v1.DecodeEd25519PublicKey(req.ClientPublicKey)
	if err != nil {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidDeviceAuth, "Invalid Ed25519 clientPublicKey")
		return
	}
	if req.ClientProof == "" || len(req.ClientProof) > 256 {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidDeviceAuth, "Missing or invalid clientProof")
		return
	}
	if _, err := time.Parse(time.RFC3339, req.ClientProofIssuedAt); err != nil {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidDeviceAuth, "Invalid clientProofIssuedAt timestamp")
		return
	}
	if len(req.JoinProof) > v1.MaxJoinProofLength {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidRequest, "joinProof exceeds maximum allowed length")
		return
	}

	label := strings.TrimSpace(req.DeviceLabel)
	if label == "" {
		label = "Dotrack CLI"
	} else if runes := []rune(label); len(runes) > 128 {
		label = string(runes[:128])
	}

	tunnel := b.registry.Get(req.AgentID)
	if tunnel == nil {
		v1.WriteJSONError(w, http.StatusServiceUnavailable, v1.CodeAgentOffline, fmt.Sprintf("Target agent '%s' is not connected", req.AgentID))
		return
	}

	reqID, confirmCode, claimSecret, err := generatePairingTokens()
	if err != nil {
		v1.WriteJSONError(w, http.StatusInternalServerError, v1.CodeInternalError, "Failed to generate pairing tokens")
		return
	}

	clientIP := b.cfg.ClientIP(r)
	pairingTTL := b.effectivePairingTTL()

	b.mu.Lock()
	now := b.nowFn()
	b.pruneLocked(now)

	attempts := b.pairAttempts[clientIP]
	pendingCount := 0
	for _, existing := range b.pairings {
		if existing.AgentID == req.AgentID && existing.status(now, true) == v1.PairingPending {
			pendingCount++
		}
	}
	if len(attempts) >= b.effectiveRateLimit() ||
		pendingCount >= b.effectiveMaxPending() ||
		len(b.pairings) >= v1.MaxGlobalPairings {
		total := len(b.pairings)
		b.mu.Unlock()
		slog.Warn("pairing rate limited",
			"agentId", req.AgentID,
			"clientIP", clientIP,
			"ipAttempts", len(attempts),
			"pendingCount", pendingCount,
			"totalPairings", total,
		)
		writeRateLimited(w)
		return
	}

	expiresAt := now.Add(pairingTTL)
	rec := &pairRecord{
		RequestID:        reqID,
		AgentID:          req.AgentID,
		ConfirmCode:      confirmCode,
		ClaimSecretBytes: []byte(claimSecret),
		Status:           v1.PairingPending,
		ExpiresAt:        expiresAt,
	}
	b.pairAttempts[clientIP] = append(attempts, now)
	b.pairings[reqID] = rec
	b.mu.Unlock()

	fingerprint := v1.PublicKeyFingerprint(pubKey)
	expiresAtISO := expiresAt.UTC().Format(time.RFC3339)

	sendCtx, cancel := context.WithTimeout(r.Context(), b.cfg.HeartbeatTimeout)
	err = tunnel.SendPairRequest(sendCtx, v1.PairRequestPayload{
		RequestID:           reqID,
		AgentID:             req.AgentID,
		DeviceLabel:         label,
		ConfirmCode:         confirmCode,
		ExpiresAt:           expiresAtISO,
		ClientDeviceID:      req.ClientDeviceID,
		ClientKeyAlgorithm:  req.ClientKeyAlgorithm,
		ClientPublicKey:     req.ClientPublicKey,
		ClientFingerprint:   fingerprint,
		ClientProof:         req.ClientProof,
		ClientProofIssuedAt: req.ClientProofIssuedAt,
		JoinProof:           req.JoinProof,
	})
	cancel()
	if err != nil {
		b.mu.Lock()
		if current := b.pairings[reqID]; current == rec {
			current.wipe()
			delete(b.pairings, reqID)
		}
		b.mu.Unlock()
		slog.Warn("pairing dispatch failed", "agentId", req.AgentID, "requestId", reqID, "err", err)
		v1.WriteJSONError(w, http.StatusServiceUnavailable, v1.CodeAgentOffline, fmt.Sprintf("Target agent '%s' disconnected", req.AgentID))
		return
	}

	slog.Info("pairing created",
		"agentId", req.AgentID,
		"requestId", reqID,
		"clientDeviceId", req.ClientDeviceID,
		"fingerprint", fingerprint,
		"clientIP", clientIP,
	)

	writeJSON(w, http.StatusOK, v1.CreatePairingResponse{
		RequestID:   reqID,
		AgentID:     req.AgentID,
		ConfirmCode: confirmCode,
		ClaimSecret: claimSecret,
		Status:      v1.PairingPending,
		ExpiresAt:   expiresAtISO,
	})
}

func (b *Broker) HandleGetPairing(w http.ResponseWriter, r *http.Request, requestID string) {
	claimSecret := strings.TrimSpace(r.Header.Get(v1.ClaimSecretHeader))

	b.mu.Lock()
	now := b.nowFn()
	b.pruneLocked(now)

	rec := b.findAuthorizedRecordLocked(requestID, claimSecret)
	if rec == nil {
		b.mu.Unlock()
		v1.WriteJSONError(w, http.StatusNotFound, v1.CodePairingExpired, "Pairing request not found or expired")
		return
	}

	agentID := rec.AgentID
	online := b.registry.Get(agentID) != nil
	status := rec.status(now, online)
	resp := v1.PairingStatusResponse{
		RequestID:        rec.RequestID,
		AgentID:          rec.AgentID,
		ConfirmCode:      rec.ConfirmCode,
		Status:           status,
		GrantID:          rec.GrantID,
		AgentDeviceID:    rec.AgentDeviceID,
		AgentPublicKey:   rec.AgentPublicKey,
		AgentFingerprint: rec.AgentFingerprint,
		Reason:           rec.Reason,
		ExpiresAt:        rec.ExpiresAt.UTC().Format(time.RFC3339),
	}
	b.mu.Unlock()

	writeJSON(w, http.StatusOK, resp)
}

func (b *Broker) HandleDeviceAuthChallenge(w http.ResponseWriter, r *http.Request) {
	var req v1.DeviceAuthChallengeRequest
	if !decodeJSONBody(r, &req) {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidDeviceAuth, "Malformed JSON request body")
		return
	}

	req.AgentID = strings.TrimSpace(req.AgentID)
	req.ClientDeviceID = strings.TrimSpace(req.ClientDeviceID)
	if !v1.IsValidAgentID(req.AgentID) {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidAgentID, "Invalid agentId format")
		return
	}
	if !v1.IsValidClientDeviceID(req.ClientDeviceID) {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidDeviceAuth, "Invalid clientDeviceId format")
		return
	}

	clientIP := b.cfg.ClientIP(r)
	if !b.allowAuthChallengeAttempt(clientIP) {
		slog.Warn("device auth challenge rate limited", "agentId", req.AgentID, "clientIP", clientIP)
		writeRateLimited(w)
		return
	}

	tunnel := b.registry.Get(req.AgentID)
	if tunnel == nil {
		v1.WriteJSONError(w, http.StatusServiceUnavailable, v1.CodeAgentOffline, fmt.Sprintf("Target agent '%s' is not connected", req.AgentID))
		return
	}

	rpcCtx, cancel := context.WithTimeout(r.Context(), b.cfg.HeartbeatTimeout)
	res, err := tunnel.RequestDeviceAuthChallenge(rpcCtx, req.AgentID, req.ClientDeviceID)
	cancel()
	if err != nil {
		if errors.Is(err, registry.ErrAgentOffline) {
			v1.WriteJSONError(w, http.StatusServiceUnavailable, v1.CodeAgentOffline, fmt.Sprintf("Target agent '%s' disconnected", req.AgentID))
			return
		}
		v1.WriteJSONError(w, http.StatusServiceUnavailable, v1.CodeTunnelDisconnected, "Agent challenge request timed out")
		return
	}

	if !res.OK {
		writeDeviceAuthRPCError(w, res.ErrorCode, v1.CodeDeviceNotTrusted)
		return
	}
	if res.ChallengeID == "" || res.Nonce == "" || res.ExpiresAt == "" || (res.AgentID != "" && res.AgentID != req.AgentID) {
		v1.WriteJSONError(w, http.StatusBadGateway, v1.CodeInternalError, "Invalid challenge response from agent")
		return
	}

	writeJSON(w, http.StatusOK, v1.DeviceAuthChallengeResponse{
		ChallengeID: res.ChallengeID,
		Nonce:       res.Nonce,
		AgentID:     req.AgentID,
		ExpiresAt:   res.ExpiresAt,
	})
}

func (b *Broker) HandleDeviceAuthExchange(w http.ResponseWriter, r *http.Request) {
	var req v1.DeviceAuthExchangeRequest
	if !decodeJSONBody(r, &req) {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidDeviceAuth, "Malformed JSON request body")
		return
	}

	req.AgentID = strings.TrimSpace(req.AgentID)
	req.ChallengeID = strings.TrimSpace(req.ChallengeID)
	req.ClientDeviceID = strings.TrimSpace(req.ClientDeviceID)
	req.Signature = strings.TrimSpace(req.Signature)

	if !v1.IsValidAgentID(req.AgentID) {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidAgentID, "Invalid agentId format")
		return
	}
	if req.ChallengeID == "" || len(req.ChallengeID) > 128 {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidDeviceAuth, "Invalid challengeId")
		return
	}
	if !v1.IsValidClientDeviceID(req.ClientDeviceID) {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidDeviceAuth, "Invalid clientDeviceId format")
		return
	}
	if req.Signature == "" || len(req.Signature) > 256 {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidDeviceAuth, "Invalid signature")
		return
	}

	clientIP := b.cfg.ClientIP(r)
	if !b.allowAuthExchangeAttempt(clientIP) {
		slog.Warn("device auth exchange rate limited", "agentId", req.AgentID, "clientIP", clientIP)
		writeRateLimited(w)
		return
	}

	tunnel := b.registry.Get(req.AgentID)
	if tunnel == nil {
		v1.WriteJSONError(w, http.StatusServiceUnavailable, v1.CodeAgentOffline, fmt.Sprintf("Target agent '%s' is not connected", req.AgentID))
		return
	}

	rpcCtx, cancel := context.WithTimeout(r.Context(), b.cfg.HeartbeatTimeout)
	res, err := tunnel.RequestDeviceAuthExchange(rpcCtx, req.AgentID, req.ChallengeID, req.ClientDeviceID, req.Signature)
	cancel()
	if err != nil {
		if errors.Is(err, registry.ErrAgentOffline) {
			v1.WriteJSONError(w, http.StatusServiceUnavailable, v1.CodeAgentOffline, fmt.Sprintf("Target agent '%s' disconnected", req.AgentID))
			return
		}
		v1.WriteJSONError(w, http.StatusServiceUnavailable, v1.CodeTunnelDisconnected, "Agent exchange request timed out")
		return
	}

	if !res.OK {
		writeDeviceAuthRPCError(w, res.ErrorCode, v1.CodeInvalidDeviceSignature)
		return
	}
	if res.GrantID == "" || res.DeviceToken == "" || (res.AgentID != "" && res.AgentID != req.AgentID) {
		v1.WriteJSONError(w, http.StatusBadGateway, v1.CodeInternalError, "Invalid exchange response from agent")
		return
	}

	// Never log or persist res.DeviceToken.
	slog.Info("device auth exchanged",
		"agentId", req.AgentID,
		"clientDeviceId", req.ClientDeviceID,
		"grantId", res.GrantID,
		"clientIP", clientIP,
	)

	writeJSON(w, http.StatusOK, v1.DeviceAuthExchangeResponse{
		Status:      "authorized",
		AgentID:     req.AgentID,
		GrantID:     res.GrantID,
		DeviceToken: res.DeviceToken,
		ExpiresAt:   res.ExpiresAt,
	})
}

func (b *Broker) HandleSelfRevoke(w http.ResponseWriter, r *http.Request) {
	var req v1.SelfRevokeRequest
	if !decodeJSONBody(r, &req) {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidRequest, "Invalid self-revoke request payload")
		return
	}

	req.AgentID = strings.TrimSpace(req.AgentID)
	req.ClientDeviceID = strings.TrimSpace(req.ClientDeviceID)
	req.GrantID = strings.TrimSpace(req.GrantID)
	req.Timestamp = strings.TrimSpace(req.Timestamp)
	req.Signature = strings.TrimSpace(req.Signature)

	if !v1.IsValidAgentID(req.AgentID) {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidRequest, "Invalid agentId format")
		return
	}
	if !v1.IsValidClientDeviceID(req.ClientDeviceID) {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidRequest, "Invalid clientDeviceId format")
		return
	}
	if !v1.IsValidGrantID(req.GrantID) {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidRequest, "Invalid grantId format")
		return
	}
	if _, err := time.Parse(time.RFC3339Nano, req.Timestamp); err != nil {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidRequest, "Invalid timestamp format")
		return
	}
	if req.Signature == "" || len(req.Signature) > 256 {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidRequest, "Invalid signature")
		return
	}

	clientIP := b.cfg.ClientIP(r)
	if !b.allowSelfRevokeAttempt(clientIP) {
		slog.Warn("device self-revoke rate limited", "agentId", req.AgentID, "clientIP", clientIP)
		writeRateLimited(w)
		return
	}

	tunnel := b.registry.Get(req.AgentID)
	if tunnel == nil {
		v1.WriteJSONError(w, http.StatusServiceUnavailable, v1.CodeAgentOffline, "Target agent is not connected")
		return
	}

	rpcCtx, cancel := context.WithTimeout(r.Context(), b.cfg.HeartbeatTimeout)
	res, err := tunnel.RequestGrantSelfRevoke(rpcCtx, v1.GrantSelfRevokePayload{
		AgentID:        req.AgentID,
		ClientDeviceID: req.ClientDeviceID,
		GrantID:        req.GrantID,
		Timestamp:      req.Timestamp,
		Signature:      req.Signature,
	})
	cancel()
	if err != nil {
		if errors.Is(err, registry.ErrAgentOffline) {
			v1.WriteJSONError(w, http.StatusServiceUnavailable, v1.CodeAgentOffline, "Target agent disconnected")
			return
		}
		v1.WriteJSONError(w, http.StatusGatewayTimeout, v1.CodeTunnelDisconnected, "Timed out waiting for agent self-revoke response")
		return
	}

	if !res.OK {
		writeSelfRevokeRPCError(w, res.ErrorCode, res.Message)
		return
	}
	if res.GrantID != "" && res.GrantID != req.GrantID {
		v1.WriteJSONError(w, http.StatusBadGateway, v1.CodeInternalError, "Invalid self-revoke response from agent")
		return
	}
	if res.Revoked != nil && !*res.Revoked {
		v1.WriteJSONError(w, http.StatusBadGateway, v1.CodeInternalError, "Invalid self-revoke response from agent")
		return
	}

	alreadyRevoked := res.AlreadyRevoked != nil && *res.AlreadyRevoked
	// Never log signature or any secret material.
	slog.Info("device self-revoke completed",
		"agentId", req.AgentID,
		"clientDeviceId", req.ClientDeviceID,
		"grantId", req.GrantID,
		"alreadyRevoked", alreadyRevoked,
		"clientIP", clientIP,
	)

	writeJSON(w, http.StatusOK, v1.SelfRevokeResponse{
		OK:             true,
		Revoked:        true,
		AlreadyRevoked: alreadyRevoked,
		GrantID:        req.GrantID,
	})
}

func writeSelfRevokeRPCError(w http.ResponseWriter, rawCode, rawMessage string) {
	code := v1.ErrorCode(strings.TrimSpace(rawCode))
	if code == "" {
		code = v1.CodeDeviceNotTrusted
	}
	msg := strings.TrimSpace(rawMessage)
	switch code {
	case v1.CodeInvalidDeviceSignature:
		if msg == "" {
			msg = "Invalid self-revoke Ed25519 signature or timestamp outside +/-300s window"
		}
		v1.WriteJSONError(w, http.StatusUnauthorized, code, msg)
	case v1.CodeDeviceNotTrusted:
		if msg == "" {
			msg = "Client device is not trusted or grantId does not match"
		}
		v1.WriteJSONError(w, http.StatusForbidden, code, msg)
	case v1.CodeDeviceRevoked:
		if msg == "" {
			msg = "Device authorization has been revoked"
		}
		v1.WriteJSONError(w, http.StatusForbidden, code, msg)
	case v1.CodePairingRateLimited:
		writeRateLimited(w)
	case v1.CodeInvalidRequest, v1.CodeInvalidAgentID, v1.CodeInvalidDeviceAuth:
		if msg == "" {
			msg = "Invalid self-revoke request payload"
		}
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidRequest, msg)
	case v1.CodeAgentOffline:
		if msg == "" {
			msg = "Target agent is not connected"
		}
		v1.WriteJSONError(w, http.StatusServiceUnavailable, code, msg)
	case v1.CodeTunnelDisconnected:
		if msg == "" {
			msg = "Timed out waiting for agent self-revoke response"
		}
		v1.WriteJSONError(w, http.StatusGatewayTimeout, code, msg)
	default:
		if msg == "" {
			msg = "Client device is not trusted or grantId does not match"
		}
		v1.WriteJSONError(w, http.StatusForbidden, v1.CodeDeviceNotTrusted, msg)
	}
}

func writeDeviceAuthRPCError(w http.ResponseWriter, rawCode string, fallback v1.ErrorCode) {
	code := v1.ErrorCode(strings.TrimSpace(rawCode))
	if code == "" {
		code = fallback
	}
	switch code {
	case v1.CodeDeviceNotTrusted:
		v1.WriteJSONError(w, http.StatusForbidden, code, "Device is not trusted by target agent")
	case v1.CodeDeviceRevoked:
		v1.WriteJSONError(w, http.StatusForbidden, code, "Device authorization has been revoked")
	case v1.CodeInvalidDeviceSignature:
		v1.WriteJSONError(w, http.StatusUnauthorized, code, "Invalid device signature")
	case v1.CodeChallengeExpired:
		v1.WriteJSONError(w, http.StatusUnauthorized, code, "Device auth challenge expired or already used")
	case v1.CodeDeviceTokenExpired:
		v1.WriteJSONError(w, http.StatusUnauthorized, code, "Device auth token expired")
	case v1.CodePairingRateLimited:
		writeRateLimited(w)
	case v1.CodeInvalidDeviceAuth, v1.CodeInvalidRequest, v1.CodeInvalidAgentID:
		v1.WriteJSONError(w, http.StatusBadRequest, code, "Invalid device authentication request")
	case v1.CodeAgentOffline, v1.CodeTunnelDisconnected:
		v1.WriteJSONError(w, http.StatusServiceUnavailable, code, "Target agent is unavailable")
	default:
		if fallback == v1.CodeDeviceNotTrusted {
			v1.WriteJSONError(w, http.StatusForbidden, fallback, "Device is not trusted")
		} else {
			v1.WriteJSONError(w, http.StatusUnauthorized, fallback, "Device authentication failed")
		}
	}
}

func writeRateLimited(w http.ResponseWriter) {
	w.Header().Set("Retry-After", "30")
	v1.WriteJSONError(w, http.StatusTooManyRequests, v1.CodePairingRateLimited, "Too many pairing or authentication requests; retry later")
}

func writeJSON(w http.ResponseWriter, status int, payload any) {
	w.Header().Set("Content-Type", "application/json; charset=utf-8")
	w.WriteHeader(status)
	_ = json.NewEncoder(w).Encode(payload)
}

func decodeJSONBody(r *http.Request, target any) bool {
	if r == nil || r.Body == nil {
		return false
	}
	limited := io.LimitReader(r.Body, maxPairingRequestBodyBytes+1)
	raw, err := io.ReadAll(limited)
	if err != nil || len(raw) == 0 || len(raw) > maxPairingRequestBodyBytes {
		return false
	}
	if err := json.Unmarshal(raw, target); err != nil {
		return false
	}
	return true
}

func generatePairingTokens() (reqID, confirmCode, claimSecret string, err error) {
	var rawID [16]byte
	if _, err := rand.Read(rawID[:]); err != nil {
		return "", "", "", err
	}
	n, err := rand.Int(rand.Reader, big.NewInt(1_000_000))
	if err != nil {
		return "", "", "", err
	}
	var rawClaim [32]byte
	if _, err := rand.Read(rawClaim[:]); err != nil {
		return "", "", "", err
	}
	return "pair_" + hex.EncodeToString(rawID[:]),
		fmt.Sprintf("%06d", n.Int64()),
		base64.RawURLEncoding.EncodeToString(rawClaim[:]),
		nil
}
