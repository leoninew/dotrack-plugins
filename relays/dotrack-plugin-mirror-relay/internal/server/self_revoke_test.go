package server_test

import (
	"bytes"
	"context"
	"encoding/json"
	"log/slog"
	"net/http"
	"strings"
	"testing"
	"time"

	"github.com/coder/websocket"

	"github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/internal/config"
	v1 "github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/protocol/v1"
)

func boolPtr(v bool) *bool { return &v }
func intPtr(v int) *int    { return &v }

func postSelfRevokeJSON(t testing.TB, url string, body any) *http.Response {
	t.Helper()
	raw, err := json.Marshal(body)
	if err != nil {
		t.Fatalf("marshal json: %v", err)
	}
	resp, err := http.Post(url+"/v1/auth/revoke", "application/json", bytes.NewReader(raw))
	if err != nil {
		t.Fatalf("POST /v1/auth/revoke: %v", err)
	}
	return resp
}

func TestSelfRevokeEndpointValidationOfflineMappingTimeoutRateLimitAndZeroLog(t *testing.T) {
	var logBuf lockedBuffer
	prevLogger := slog.Default()
	slog.SetDefault(slog.New(slog.NewTextHandler(&logBuf, &slog.HandlerOptions{Level: slog.LevelDebug})))
	t.Cleanup(func() { slog.SetDefault(prevLogger) })

	const (
		agentID        = "build-selfrev-01"
		clientDeviceID = "dev-9f8e7d6c5b4a3210"
		validGrantID   = "grt_0123456789abcdef"
		validTimestamp = "2026-12-21T08:00:00Z"
		secretSig      = "0sXjJYVTxVz78if3W90BMD1ScrBqCqPJyAWeFyBFrWVdoQz-u_KnAJz0CY2v2_55TRaRXtSmyPIHbuB8n-RfDQ"
	)
	agentIdent := makeAgentIdentity(agentID, "dev-selfrev00001", 0x61)

	_, _, ts := newTestRelay(t, func(cfg *config.Config) {
		cfg.HeartbeatTimeout = 250 * time.Millisecond
		cfg.PairRateLimitPerMinute = 8
	}, agentIdent.record())

	// 1. Method not allowed.
	getResp, err := http.Get(ts.URL + "/v1/auth/revoke")
	if err != nil {
		t.Fatalf("GET /v1/auth/revoke: %v", err)
	}
	getResp.Body.Close()
	if getResp.StatusCode != http.StatusMethodNotAllowed {
		t.Fatalf("expected 405 for GET, got %d", getResp.StatusCode)
	}

	// 2. Malformed JSON and invalid fields -> 400 invalid_request.
	badJSONResp, err := http.Post(ts.URL+"/v1/auth/revoke", "application/json", strings.NewReader("{bad"))
	if err != nil {
		t.Fatalf("POST malformed json: %v", err)
	}
	var badErr v1.ErrorResponse
	_ = json.NewDecoder(badJSONResp.Body).Decode(&badErr)
	badJSONResp.Body.Close()
	if badJSONResp.StatusCode != http.StatusBadRequest || badErr.Code != v1.CodeInvalidRequest {
		t.Fatalf("malformed json: want 400/invalid_request got %d/%s", badJSONResp.StatusCode, badErr.Code)
	}

	invalidCases := []struct {
		name string
		req  v1.SelfRevokeRequest
	}{
		{"invalid_agent_id", v1.SelfRevokeRequest{AgentID: "x", ClientDeviceID: clientDeviceID, GrantID: validGrantID, Timestamp: validTimestamp, Signature: secretSig}},
		{"invalid_device_id", v1.SelfRevokeRequest{AgentID: agentID, ClientDeviceID: "a", GrantID: validGrantID, Timestamp: validTimestamp, Signature: secretSig}},
		{"missing_grant_id", v1.SelfRevokeRequest{AgentID: agentID, ClientDeviceID: clientDeviceID, GrantID: "", Timestamp: validTimestamp, Signature: secretSig}},
		{"bad_grant_prefix", v1.SelfRevokeRequest{AgentID: agentID, ClientDeviceID: clientDeviceID, GrantID: "bad_0123", Timestamp: validTimestamp, Signature: secretSig}},
		{"invalid_timestamp", v1.SelfRevokeRequest{AgentID: agentID, ClientDeviceID: clientDeviceID, GrantID: validGrantID, Timestamp: "not-a-time", Signature: secretSig}},
		{"missing_signature", v1.SelfRevokeRequest{AgentID: agentID, ClientDeviceID: clientDeviceID, GrantID: validGrantID, Timestamp: validTimestamp, Signature: ""}},
		{"oversized_signature", v1.SelfRevokeRequest{AgentID: agentID, ClientDeviceID: clientDeviceID, GrantID: validGrantID, Timestamp: validTimestamp, Signature: strings.Repeat("a", 257)}},
	}
	for _, tc := range invalidCases {
		r := postSelfRevokeJSON(t, ts.URL, tc.req)
		var er v1.ErrorResponse
		_ = json.NewDecoder(r.Body).Decode(&er)
		r.Body.Close()
		if r.StatusCode != http.StatusBadRequest || er.Code != v1.CodeInvalidRequest {
			t.Fatalf("%s: want 400/invalid_request got %d/%s", tc.name, r.StatusCode, er.Code)
		}
	}

	// 3. Offline agent -> 503 agent_offline.
	offResp := postSelfRevokeJSON(t, ts.URL, v1.SelfRevokeRequest{
		AgentID: agentID, ClientDeviceID: clientDeviceID, GrantID: validGrantID, Timestamp: validTimestamp, Signature: secretSig,
	})
	var offErr v1.ErrorResponse
	_ = json.NewDecoder(offResp.Body).Decode(&offErr)
	offResp.Body.Close()
	if offResp.StatusCode != http.StatusServiceUnavailable || offErr.Code != v1.CodeAgentOffline {
		t.Fatalf("offline: want 503/agent_offline got %d/%s", offResp.StatusCode, offErr.Code)
	}

	// Bring mock agent online.
	agentConn, _ := connectMockAgent(t, ts, agentIdent, v1.AuthHelloPayload{ProtocolVersion: 1})
	defer agentConn.CloseNow()

	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	gotFrameCh := make(chan v1.GrantSelfRevokePayload, 1)
	go func() {
		for {
			_, raw, readErr := agentConn.Read(ctx)
			if readErr != nil {
				return
			}
			f, decErr := v1.DecodeFrame(raw)
			if decErr != nil {
				continue
			}
			if f.Type == v1.FramePing {
				pong, _ := v1.EncodeFrame(v1.FramePong, 0, v1.FlagFin, f.Payload)
				_ = agentConn.Write(ctx, websocket.MessageBinary, pong)
				continue
			}
			if f.Type != v1.FrameGrantSelfRevoke {
				continue
			}
			if f.StreamID != 0 || !f.IsFin() {
				t.Errorf("GRANT_SELF_REVOKE must have streamId=0 and FlagFin, got streamId=%d flags=%d", f.StreamID, f.Flags)
			}
			req, _ := v1.DecodeJSONPayload[v1.GrantSelfRevokePayload](f)
			select {
			case gotFrameCh <- req:
			default:
			}
			var res v1.GrantSelfRevokeResultPayload
			switch req.GrantID {
			case validGrantID:
				res = v1.GrantSelfRevokeResultPayload{
					RequestID:      req.RequestID,
					OK:             true,
					Revoked:        boolPtr(true),
					AlreadyRevoked: boolPtr(false),
					GrantID:        req.GrantID,
					ClosedStreams:  intPtr(2),
				}
			case "grt_already_revoked":
				res = v1.GrantSelfRevokeResultPayload{
					RequestID:      req.RequestID,
					OK:             true,
					Revoked:        boolPtr(true),
					AlreadyRevoked: boolPtr(true),
					GrantID:        req.GrantID,
					ClosedStreams:  intPtr(0),
				}
			case "grt_bad_signature":
				res = v1.GrantSelfRevokeResultPayload{
					RequestID: req.RequestID,
					OK:        false,
					ErrorCode: string(v1.CodeInvalidDeviceSignature),
				}
			case "grt_not_trusted":
				res = v1.GrantSelfRevokeResultPayload{
					RequestID: req.RequestID,
					OK:        false,
					ErrorCode: string(v1.CodeDeviceNotTrusted),
				}
			case "grt_mismatch_resp":
				res = v1.GrantSelfRevokeResultPayload{
					RequestID:      req.RequestID,
					OK:             true,
					Revoked:        boolPtr(true),
					AlreadyRevoked: boolPtr(false),
					GrantID:        "grt_other",
				}
			case "grt_timeout":
				continue // intentionally do not reply -> 504 tunnel_disconnected
			}
			out, _ := v1.EncodeJSONFrame(v1.FrameGrantSelfRevokeResult, 0, v1.FlagFin, res)
			_ = agentConn.Write(ctx, websocket.MessageBinary, out)
		}
	}()

	// 4. Success (200 ok, alreadyRevoked=false).
	okResp := postSelfRevokeJSON(t, ts.URL, v1.SelfRevokeRequest{
		AgentID: agentID, ClientDeviceID: clientDeviceID, GrantID: validGrantID, Timestamp: validTimestamp, Signature: secretSig,
	})
	var okBody v1.SelfRevokeResponse
	_ = json.NewDecoder(okResp.Body).Decode(&okBody)
	okResp.Body.Close()
	if okResp.StatusCode != http.StatusOK || !okBody.OK || !okBody.Revoked || okBody.AlreadyRevoked || okBody.GrantID != validGrantID {
		t.Fatalf("ok revoke mismatch: status=%d body=%+v", okResp.StatusCode, okBody)
	}
	forwarded := <-gotFrameCh
	if forwarded.RequestID == "" || forwarded.AgentID != agentID || forwarded.ClientDeviceID != clientDeviceID ||
		forwarded.GrantID != validGrantID || forwarded.Timestamp != validTimestamp || forwarded.Signature != secretSig {
		t.Fatalf("forwarded GRANT_SELF_REVOKE mismatch: %+v", forwarded)
	}

	// 5. Idempotent already revoked (200 ok, alreadyRevoked=true).
	dupResp := postSelfRevokeJSON(t, ts.URL, v1.SelfRevokeRequest{
		AgentID: agentID, ClientDeviceID: clientDeviceID, GrantID: "grt_already_revoked", Timestamp: validTimestamp, Signature: secretSig,
	})
	var dupBody v1.SelfRevokeResponse
	_ = json.NewDecoder(dupResp.Body).Decode(&dupBody)
	dupResp.Body.Close()
	if dupResp.StatusCode != http.StatusOK || !dupBody.OK || !dupBody.Revoked || !dupBody.AlreadyRevoked || dupBody.GrantID != "grt_already_revoked" {
		t.Fatalf("alreadyRevoked mismatch: status=%d body=%+v", dupResp.StatusCode, dupBody)
	}

	// 6. Error mappings: 401, 403, 502, 504.
	for _, tc := range []struct {
		grantID    string
		wantStatus int
		wantCode   v1.ErrorCode
	}{
		{"grt_bad_signature", http.StatusUnauthorized, v1.CodeInvalidDeviceSignature},
		{"grt_not_trusted", http.StatusForbidden, v1.CodeDeviceNotTrusted},
		{"grt_mismatch_resp", http.StatusBadGateway, v1.CodeInternalError},
		{"grt_timeout", http.StatusGatewayTimeout, v1.CodeTunnelDisconnected},
	} {
		r := postSelfRevokeJSON(t, ts.URL, v1.SelfRevokeRequest{
			AgentID: agentID, ClientDeviceID: clientDeviceID, GrantID: tc.grantID, Timestamp: validTimestamp, Signature: secretSig,
		})
		var er v1.ErrorResponse
		_ = json.NewDecoder(r.Body).Decode(&er)
		r.Body.Close()
		if r.StatusCode != tc.wantStatus || er.Code != tc.wantCode {
			t.Fatalf("%s: want %d/%s got %d/%s", tc.grantID, tc.wantStatus, tc.wantCode, r.StatusCode, er.Code)
		}
	}

	// 7. Rate limit: 1 offline + 6 online = 7 attempts consumed above (PairRateLimitPerMinute = 8).
	// 8th passes (200), 9th is rate limited (429 + Retry-After: 30).
	r8 := postSelfRevokeJSON(t, ts.URL, v1.SelfRevokeRequest{
		AgentID: agentID, ClientDeviceID: clientDeviceID, GrantID: validGrantID, Timestamp: validTimestamp, Signature: secretSig,
	})
	r8.Body.Close()
	if r8.StatusCode != http.StatusOK {
		t.Fatalf("8th request expected 200, got %d", r8.StatusCode)
	}
	r9 := postSelfRevokeJSON(t, ts.URL, v1.SelfRevokeRequest{
		AgentID: agentID, ClientDeviceID: clientDeviceID, GrantID: validGrantID, Timestamp: validTimestamp, Signature: secretSig,
	})
	var rlErr v1.ErrorResponse
	_ = json.NewDecoder(r9.Body).Decode(&rlErr)
	r9.Body.Close()
	if r9.StatusCode != http.StatusTooManyRequests || r9.Header.Get("Retry-After") != "30" || rlErr.Code != v1.CodePairingRateLimited {
		t.Fatalf("9th request expected 429/Retry-After:30/pairing_rate_limited, got %d/%q/%s", r9.StatusCode, r9.Header.Get("Retry-After"), rlErr.Code)
	}

	// 8. Ensure signature was never logged.
	if strings.Contains(logBuf.String(), secretSig) {
		t.Fatalf("signature leaked into relay logs: %s", logBuf.String())
	}
}
