package server

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log/slog"
	"net/http"
	"strings"

	"github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/internal/registry"
	v1 "github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/protocol/v1"
)

const maxJobControlBodyBytes = 16 * 1024

func (s *RelayServer) handleJobControl(w http.ResponseWriter, r *http.Request) {
	limited := io.LimitReader(r.Body, maxJobControlBodyBytes+1)
	raw, err := io.ReadAll(limited)
	if err != nil || len(raw) == 0 || len(raw) > maxJobControlBodyBytes {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidRequest, "Malformed or oversized JSON request body")
		return
	}

	var req v1.JobControlHTTPRequest
	if err := json.Unmarshal(raw, &req); err != nil {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidRequest, "Malformed JSON request body")
		return
	}

	req.AgentID = strings.TrimSpace(req.AgentID)
	req.Action = strings.TrimSpace(req.Action)
	req.JobID = strings.TrimSpace(req.JobID)
	req.ClientDeviceID = strings.TrimSpace(req.ClientDeviceID)

	if !v1.IsValidAgentID(req.AgentID) {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidAgentID, "Invalid agentId format")
		return
	}
	if !v1.IsValidJobAction(req.Action) {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidRequest, "Unsupported job action; expected list, status, logs, or cancel")
		return
	}
	if req.Action != "list" && req.JobID == "" {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidRequest, "jobId is required for status, logs, and cancel actions")
		return
	}
	if req.TailBytes < 0 {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidRequest, "tailBytes must not be negative")
		return
	}

	clientIP := s.cfg.ClientIP(r)
	if !s.broker.AllowJobControlAttempt(clientIP) {
		slog.Warn("job control rate limited", "agentId", req.AgentID, "action", req.Action, "clientIP", clientIP)
		w.Header().Set("Retry-After", "30")
		v1.WriteJSONError(w, http.StatusTooManyRequests, v1.CodePairingRateLimited, "Too many job control requests; retry later")
		return
	}

	tunnel := s.registry.Get(req.AgentID)
	if tunnel == nil {
		v1.WriteJSONError(w, http.StatusServiceUnavailable, v1.CodeAgentOffline, fmt.Sprintf("Target agent '%s' is not connected", req.AgentID))
		return
	}

	rpcCtx, cancel := context.WithTimeout(r.Context(), s.cfg.HeartbeatTimeout)
	res, err := tunnel.RequestJobControl(rpcCtx, v1.JobControlPayload{
		AgentID:         req.AgentID,
		Action:          req.Action,
		JobID:           req.JobID,
		TailBytes:       req.TailBytes,
		CallerToken:     req.CallerToken,
		ClientDeviceID:  req.ClientDeviceID,
		DeviceAuthToken: req.DeviceAuthToken,
	})
	cancel()
	if err != nil {
		if errors.Is(err, registry.ErrAgentOffline) {
			v1.WriteJSONError(w, http.StatusServiceUnavailable, v1.CodeAgentOffline, fmt.Sprintf("Target agent '%s' disconnected", req.AgentID))
			return
		}
		v1.WriteJSONError(w, http.StatusServiceUnavailable, v1.CodeTunnelDisconnected, "Agent job control request timed out")
		return
	}

	// Never log callerToken or deviceAuthToken.
	slog.Debug("job control completed",
		"agentId", req.AgentID,
		"action", req.Action,
		"jobId", req.JobID,
		"ok", res.OK,
		"errorCode", res.ErrorCode,
		"clientIP", clientIP,
	)

	if !res.OK {
		writeJobControlRPCError(w, res.ErrorCode, res.Message)
		return
	}

	w.Header().Set("Content-Type", "application/json; charset=utf-8")
	w.WriteHeader(http.StatusOK)
	_ = json.NewEncoder(w).Encode(res)
}

func writeJobControlRPCError(w http.ResponseWriter, rawCode, message string) {
	code := v1.ErrorCode(strings.TrimSpace(rawCode))
	if code == "" {
		code = v1.CodeInternalError
	}
	msg := strings.TrimSpace(message)
	if msg == "" {
		msg = "Job control request failed"
	}

	switch code {
	case v1.CodeCallerAuthFailed, v1.CodeDeviceTokenExpired, v1.CodeInvalidDeviceSignature,
		v1.CodeChallengeExpired, v1.CodeUnauthorized, v1.CodeAuthFailed:
		v1.WriteJSONError(w, http.StatusUnauthorized, code, msg)
	case v1.CodeDeviceNotTrusted, v1.CodeDeviceRevoked, v1.CodePolicyDenied:
		v1.WriteJSONError(w, http.StatusForbidden, code, msg)
	case v1.CodeJobNotFound:
		v1.WriteJSONError(w, http.StatusNotFound, code, msg)
	case v1.CodePairingRateLimited:
		w.Header().Set("Retry-After", "30")
		v1.WriteJSONError(w, http.StatusTooManyRequests, code, msg)
	case v1.CodeAgentOffline, v1.CodeTunnelDisconnected:
		v1.WriteJSONError(w, http.StatusServiceUnavailable, code, msg)
	case v1.CodeInvalidRequest, v1.CodeInvalidAgentID, v1.CodeInvalidDeviceAuth:
		v1.WriteJSONError(w, http.StatusBadRequest, code, msg)
	default:
		v1.WriteJSONError(w, http.StatusInternalServerError, code, msg)
	}
}
