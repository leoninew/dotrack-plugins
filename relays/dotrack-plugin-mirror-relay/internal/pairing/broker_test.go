package pairing_test

import (
	"bytes"
	"context"
	"crypto/ed25519"
	"encoding/base64"
	"encoding/json"
	"log/slog"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync"
	"testing"
	"time"

	"github.com/coder/websocket"

	"github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/internal/config"
	"github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/internal/server"
	v1 "github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/protocol/v1"
)

func makeEd25519PairingReq(t testing.TB, agentID, clientDeviceID string) (v1.CreatePairingRequest, ed25519.PrivateKey, string) {
	t.Helper()
	seed := bytes.Repeat([]byte{0x42}, ed25519.SeedSize)
	priv := ed25519.NewKeyFromSeed(seed)
	pub := priv.Public().(ed25519.PublicKey)
	pubB64 := base64.RawURLEncoding.EncodeToString(pub)
	fp := v1.PublicKeyFingerprint(pub)
	issuedAt := "2026-12-17T06:00:00Z"
	msg := v1.BuildPairProofMessage(agentID, clientDeviceID, v1.KeyAlgorithmEd25519, pubB64, issuedAt)
	proof := base64.RawURLEncoding.EncodeToString(ed25519.Sign(priv, []byte(msg)))
	return v1.CreatePairingRequest{
		AgentID:             agentID,
		DeviceLabel:         "laptop-test",
		ClientDeviceID:      clientDeviceID,
		ClientKeyAlgorithm:  v1.KeyAlgorithmEd25519,
		ClientPublicKey:     pubB64,
		ClientProof:         proof,
		ClientProofIssuedAt: issuedAt,
	}, priv, fp
}

type mockAgentIdentity struct {
	AgentID     string
	DeviceID    string
	Priv        ed25519.PrivateKey
	PublicKey   string
	Fingerprint string
}

func makeAgentIdentity(agentID, deviceID string, seedByte byte) mockAgentIdentity {
	seed := bytes.Repeat([]byte{seedByte}, ed25519.SeedSize)
	priv := ed25519.NewKeyFromSeed(seed)
	pub := priv.Public().(ed25519.PublicKey)
	return mockAgentIdentity{
		AgentID:     agentID,
		DeviceID:    deviceID,
		Priv:        priv,
		PublicKey:   base64.RawURLEncoding.EncodeToString(pub),
		Fingerprint: v1.PublicKeyFingerprint(pub),
	}
}

func (id mockAgentIdentity) record() config.AgentRecord {
	return config.AgentRecord{
		AgentID:      id.AgentID,
		DeviceID:     id.DeviceID,
		KeyAlgorithm: v1.KeyAlgorithmEd25519,
		PublicKey:    id.PublicKey,
		Fingerprint:  id.Fingerprint,
	}
}

func dialAgent(t testing.TB, ts *httptest.Server, id mockAgentIdentity) *websocket.Conn {
	t.Helper()
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	wsURL := "ws" + strings.TrimPrefix(ts.URL, "http") + "/tunnel/v1"
	conn, _, err := websocket.Dial(ctx, wsURL, nil)
	if err != nil {
		t.Fatalf("dial /tunnel/v1: %v", err)
	}
	conn.SetReadLimit(v1.MaxWSMessageSize)

	hello, _ := v1.EncodeJSONFrame(v1.FrameAuthHello, 0, v1.FlagFin, v1.AuthHelloPayload{
		AgentID:         id.AgentID,
		DeviceID:        id.DeviceID,
		KeyAlgorithm:    v1.KeyAlgorithmEd25519,
		PublicKey:       id.PublicKey,
		ProtocolVersion: 1,
	})
	if err := conn.Write(ctx, websocket.MessageBinary, hello); err != nil {
		t.Fatalf("write AUTH_HELLO: %v", err)
	}
	_, rawChal, err := conn.Read(ctx)
	if err != nil {
		t.Fatalf("read AUTH_CHALLENGE: %v", err)
	}
	cf, err := v1.DecodeFrame(rawChal)
	if err != nil || cf.Type != v1.FrameAuthChallenge {
		t.Fatalf("expected AUTH_CHALLENGE, got %+v err=%v", cf, err)
	}
	chal, err := v1.DecodeJSONPayload[v1.AuthChallengePayload](cf)
	if err != nil {
		t.Fatalf("decode AUTH_CHALLENGE: %v", err)
	}
	canonical := v1.BuildTunnelAuthMessage(id.AgentID, id.DeviceID, id.PublicKey, chal.ChallengeID, chal.Nonce)
	sig := base64.RawURLEncoding.EncodeToString(ed25519.Sign(id.Priv, []byte(canonical)))
	respBytes, _ := v1.EncodeJSONFrame(v1.FrameAuthResponse, 0, v1.FlagFin, v1.AuthResponsePayload{
		ChallengeID: chal.ChallengeID,
		Signature:   sig,
	})
	if err := conn.Write(ctx, websocket.MessageBinary, respBytes); err != nil {
		t.Fatalf("write AUTH_RESPONSE: %v", err)
	}
	_, rawOK, err := conn.Read(ctx)
	if err != nil {
		t.Fatalf("read AUTH_OK: %v", err)
	}
	f, err := v1.DecodeFrame(rawOK)
	if err != nil || f.Type != v1.FrameAuthOK {
		t.Fatalf("expected AUTH_OK, got %+v err=%v", f, err)
	}
	return conn
}

func postJSON(t testing.TB, url string, body any) *http.Response {
	t.Helper()
	raw, err := json.Marshal(body)
	if err != nil {
		t.Fatalf("marshal json: %v", err)
	}
	resp, err := http.Post(url, "application/json", bytes.NewReader(raw))
	if err != nil {
		t.Fatalf("POST %s: %v", url, err)
	}
	return resp
}

type lockedBuffer struct {
	mu  sync.Mutex
	buf bytes.Buffer
}

func (b *lockedBuffer) Write(p []byte) (int, error) {
	b.mu.Lock()
	defer b.mu.Unlock()
	return b.buf.Write(p)
}

func (b *lockedBuffer) String() string {
	b.mu.Lock()
	defer b.mu.Unlock()
	return b.buf.String()
}

func TestPairingLifecycleApprovalRejectionExpiryAndOffline(t *testing.T) {
	var logBuf lockedBuffer
	prevLogger := slog.Default()
	slog.SetDefault(slog.New(slog.NewTextHandler(&logBuf, &slog.HandlerOptions{Level: slog.LevelDebug})))
	t.Cleanup(func() { slog.SetDefault(prevLogger) })

	const agentID = "build-linux-01"
	agentIdent := makeAgentIdentity(agentID, "dev-agent00000001", 0x11)
	store, err := config.NewMemoryAgentStore(agentIdent.record())
	if err != nil {
		t.Fatalf("NewMemoryAgentStore: %v", err)
	}
	cfg := config.Default()
	cfg.AllowInsecureHTTP = true
	cfg.HeartbeatInterval = 10 * time.Second
	cfg.HeartbeatTimeout = 2 * time.Second
	cfg.PairingTTL = 120 * time.Second
	cfg.ClaimMemoryTTL = 60 * time.Second

	srv, err := server.New(cfg, store, "0.2.0-test")
	if err != nil {
		t.Fatalf("server.New: %v", err)
	}
	ts := httptest.NewServer(srv.Handler())
	defer func() {
		srv.Close()
		ts.Close()
	}()

	var clockMu sync.Mutex
	now := time.Date(2026, 12, 17, 6, 0, 0, 0, time.UTC)
	srv.Broker().SetNowFunc(func() time.Time {
		clockMu.Lock()
		defer clockMu.Unlock()
		return now
	})
	advance := func(d time.Duration) {
		clockMu.Lock()
		now = now.Add(d)
		clockMu.Unlock()
	}

	reqBody, _, expectedFP := makeEd25519PairingReq(t, agentID, "dev-9f8e7d6c5b4a3210")

	// Offline agent returns 503 agent_offline.
	offResp := postJSON(t, ts.URL+"/v1/pairings", reqBody)
	offResp.Body.Close()
	if offResp.StatusCode != http.StatusServiceUnavailable {
		t.Fatalf("expected 503 when agent offline, got %d", offResp.StatusCode)
	}

	// Bring agent online.
	agentConn := dialAgent(t, ts, agentIdent)
	defer agentConn.CloseNow()

	// Create pairing #1 (will be approved).
	createResp := postJSON(t, ts.URL+"/v1/pairings", reqBody)
	defer createResp.Body.Close()
	if createResp.StatusCode != http.StatusOK {
		t.Fatalf("expected 200 on POST /v1/pairings, got %d", createResp.StatusCode)
	}
	var created v1.CreatePairingResponse
	if err := json.NewDecoder(createResp.Body).Decode(&created); err != nil {
		t.Fatalf("decode create response: %v", err)
	}
	if !strings.HasPrefix(created.RequestID, "pair_") || len(created.ConfirmCode) != 6 || len(created.ClaimSecret) < 32 || created.Status != v1.PairingPending {
		t.Fatalf("unexpected create response: %+v", created)
	}

	// Agent receives PAIR_REQUEST control frame with matching confirmCode and computed fingerprint.
	readCtx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
	defer cancel()
	_, rawPairReq, err := agentConn.Read(readCtx)
	if err != nil {
		t.Fatalf("agent read PAIR_REQUEST: %v", err)
	}
	pairFrame, err := v1.DecodeFrame(rawPairReq)
	if err != nil || pairFrame.Type != v1.FramePairRequest || pairFrame.StreamID != 0 {
		t.Fatalf("expected PAIR_REQUEST frame, got %+v err=%v", pairFrame, err)
	}
	pairPayload, err := v1.DecodeJSONPayload[v1.PairRequestPayload](pairFrame)
	if err != nil {
		t.Fatalf("decode PAIR_REQUEST: %v", err)
	}
	if pairPayload.RequestID != created.RequestID || pairPayload.ConfirmCode != created.ConfirmCode || pairPayload.ClientFingerprint != expectedFP {
		t.Fatalf("PAIR_REQUEST mismatch: %+v", pairPayload)
	}

	// GET without or with wrong X-Mirror-Claim-Secret returns 404 pairing_expired.
	noHdrResp, err := http.Get(ts.URL + "/v1/pairings/" + created.RequestID)
	if err != nil {
		t.Fatalf("GET without header: %v", err)
	}
	noHdrResp.Body.Close()
	if noHdrResp.StatusCode != http.StatusNotFound {
		t.Fatalf("expected 404 without claim header, got %d", noHdrResp.StatusCode)
	}

	pollStatus := func(reqID, secret string) (int, v1.PairingStatusResponse) {
		r, _ := http.NewRequest(http.MethodGet, ts.URL+"/v1/pairings/"+reqID, nil)
		r.Header.Set(v1.ClaimSecretHeader, secret)
		resp, err := http.DefaultClient.Do(r)
		if err != nil {
			t.Fatalf("GET pairing status: %v", err)
		}
		defer resp.Body.Close()
		var out v1.PairingStatusResponse
		_ = json.NewDecoder(resp.Body).Decode(&out)
		return resp.StatusCode, out
	}

	// Pending status with valid X-Mirror-Claim-Secret.
	code, st := pollStatus(created.RequestID, created.ClaimSecret)
	if code != http.StatusOK || st.Status != v1.PairingPending || st.GrantID != "" {
		t.Fatalf("expected pending status, got code=%d body=%+v", code, st)
	}

	// Spoofed PAIR_DECISION with mismatched agentPublicKey must be ignored.
	spoofBytes, _ := v1.EncodeJSONFrame(v1.FramePairDecision, 0, v1.FlagFin, v1.PairDecisionPayload{
		RequestID:        created.RequestID,
		Approved:         true,
		GrantID:          "grt_spoofed_01",
		ClientDeviceID:   "dev-9f8e7d6c5b4a3210",
		AgentDeviceID:    agentIdent.DeviceID,
		AgentPublicKey:   "11qYAYKxCrfVS_7TyWQHOg7hcvPapiMlrwIaaPcHURo",
		AgentFingerprint: "21fe31dfa154a261",
	})
	if err := agentConn.Write(readCtx, websocket.MessageBinary, spoofBytes); err != nil {
		t.Fatalf("write spoofed PAIR_DECISION: %v", err)
	}
	time.Sleep(50 * time.Millisecond)
	code, st = pollStatus(created.RequestID, created.ClaimSecret)
	if code != http.StatusOK || st.Status != v1.PairingPending {
		t.Fatalf("expected spoofed PAIR_DECISION to be ignored, got code=%d body=%+v", code, st)
	}

	// Agent sends valid PAIR_DECISION(approved=true, grantId) with authenticated agent identity.
	decisionBytes, _ := v1.EncodeJSONFrame(v1.FramePairDecision, 0, v1.FlagFin, v1.PairDecisionPayload{
		RequestID:        created.RequestID,
		Approved:         true,
		GrantID:          "grt_approved_01",
		ClientDeviceID:   "dev-9f8e7d6c5b4a3210",
		AgentDeviceID:    agentIdent.DeviceID,
		AgentPublicKey:   agentIdent.PublicKey,
		AgentFingerprint: agentIdent.Fingerprint,
	})
	if err := agentConn.Write(readCtx, websocket.MessageBinary, decisionBytes); err != nil {
		t.Fatalf("write PAIR_DECISION: %v", err)
	}

	deadline := time.Now().Add(2 * time.Second)
	for time.Now().Before(deadline) {
		code, st = pollStatus(created.RequestID, created.ClaimSecret)
		if code == http.StatusOK && st.Status == v1.PairingApproved {
			break
		}
		time.Sleep(15 * time.Millisecond)
	}
	if st.Status != v1.PairingApproved || st.GrantID != "grt_approved_01" ||
		st.AgentDeviceID != agentIdent.DeviceID || st.AgentPublicKey != agentIdent.PublicKey || st.AgentFingerprint != agentIdent.Fingerprint {
		t.Fatalf("expected approved with grantId and agent pinning fields, got code=%d body=%+v", code, st)
	}

	// Advance past ClaimMemoryTTL (60s) -> ticket is wiped and returns 404.
	advance(61 * time.Second)
	code, _ = pollStatus(created.RequestID, created.ClaimSecret)
	if code != http.StatusNotFound {
		t.Fatalf("expected 404 after ClaimMemoryTTL elapsed, got %d", code)
	}

	// Create pairing #2 (will be rejected).
	createResp2 := postJSON(t, ts.URL+"/v1/pairings", reqBody)
	var created2 v1.CreatePairingResponse
	_ = json.NewDecoder(createResp2.Body).Decode(&created2)
	createResp2.Body.Close()
	_, _, _ = agentConn.Read(readCtx) // consume PAIR_REQUEST

	rejectBytes, _ := v1.EncodeJSONFrame(v1.FramePairDecision, 0, v1.FlagFin, v1.PairDecisionPayload{
		RequestID: created2.RequestID,
		Approved:  false,
		Reason:    "denied by operator",
	})
	_ = agentConn.Write(readCtx, websocket.MessageBinary, rejectBytes)

	deadline = time.Now().Add(2 * time.Second)
	for time.Now().Before(deadline) {
		code, st = pollStatus(created2.RequestID, created2.ClaimSecret)
		if code == http.StatusOK && st.Status == v1.PairingRejected {
			break
		}
		time.Sleep(15 * time.Millisecond)
	}
	if st.Status != v1.PairingRejected {
		t.Fatalf("expected rejected status, got code=%d body=%+v", code, st)
	}

	// Create pairing #3, then disconnect agent -> status reports offline.
	createResp3 := postJSON(t, ts.URL+"/v1/pairings", reqBody)
	var created3 v1.CreatePairingResponse
	_ = json.NewDecoder(createResp3.Body).Decode(&created3)
	createResp3.Body.Close()
	_, _, _ = agentConn.Read(readCtx)

	agentConn.Close(websocket.StatusNormalClosure, "bye")
	deadline = time.Now().Add(2 * time.Second)
	for time.Now().Before(deadline) {
		if srv.Registry().Get(agentID) == nil {
			break
		}
		time.Sleep(15 * time.Millisecond)
	}
	code, st = pollStatus(created3.RequestID, created3.ClaimSecret)
	if code != http.StatusOK || st.Status != v1.PairingOffline {
		t.Fatalf("expected offline status when agent disconnects, got code=%d body=%+v", code, st)
	}

	// Ensure claimSecret was never logged.
	if strings.Contains(logBuf.String(), created.ClaimSecret) || strings.Contains(logBuf.String(), created2.ClaimSecret) {
		t.Fatalf("claimSecret leaked into relay logs: %s", logBuf.String())
	}
}

func TestPairingRateLimitsAndPendingCap(t *testing.T) {
	const agentID = "build-rate-01"
	agentIdent := makeAgentIdentity(agentID, "dev-rate000000001", 0x21)
	store, _ := config.NewMemoryAgentStore(agentIdent.record())
	cfg := config.Default()
	cfg.AllowInsecureHTTP = true
	cfg.HeartbeatInterval = 10 * time.Second
	cfg.HeartbeatTimeout = 2 * time.Second
	cfg.PairRateLimitPerMinute = 3
	cfg.PairMaxPendingPerAgent = 2

	srv, err := server.New(cfg, store, "0.2.0-test")
	if err != nil {
		t.Fatalf("server.New: %v", err)
	}
	ts := httptest.NewServer(srv.Handler())
	defer func() {
		srv.Close()
		ts.Close()
	}()

	agentConn := dialAgent(t, ts, agentIdent)
	defer agentConn.CloseNow()
	go func() {
		for {
			if _, _, err := agentConn.Read(context.Background()); err != nil {
				return
			}
		}
	}()

	reqBody, _, _ := makeEd25519PairingReq(t, agentID, "dev-rate-test-0001")

	// First 2 succeed (hitting PairMaxPendingPerAgent=2).
	for i := 0; i < 2; i++ {
		resp := postJSON(t, ts.URL+"/v1/pairings", reqBody)
		resp.Body.Close()
		if resp.StatusCode != http.StatusOK {
			t.Fatalf("pairing %d expected 200, got %d", i+1, resp.StatusCode)
		}
	}

	// 3rd hits pending cap -> 429 + Retry-After: 30 + pairing_rate_limited.
	limited := postJSON(t, ts.URL+"/v1/pairings", reqBody)
	defer limited.Body.Close()
	if limited.StatusCode != http.StatusTooManyRequests {
		t.Fatalf("expected 429 on 3rd pending pairing, got %d", limited.StatusCode)
	}
	if limited.Header.Get("Retry-After") != "30" {
		t.Fatalf("expected Retry-After: 30, got %q", limited.Header.Get("Retry-After"))
	}
	var errBody v1.ErrorResponse
	_ = json.NewDecoder(limited.Body).Decode(&errBody)
	if errBody.Code != v1.CodePairingRateLimited {
		t.Fatalf("expected pairing_rate_limited, got %+v", errBody)
	}
}

func TestDeviceAuthChallengeExchangeErrorsAndZeroTokenLog(t *testing.T) {
	var logBuf lockedBuffer
	prevLogger := slog.Default()
	slog.SetDefault(slog.New(slog.NewTextHandler(&logBuf, &slog.HandlerOptions{Level: slog.LevelDebug})))
	t.Cleanup(func() { slog.SetDefault(prevLogger) })

	const (
		agentID     = "build-auth-01"
		issuedToken = "mdt_super_secret_bound_token_never_log_0123456"
	)
	agentIdent := makeAgentIdentity(agentID, "dev-auth000000001", 0x31)
	store, _ := config.NewMemoryAgentStore(agentIdent.record())
	cfg := config.Default()
	cfg.AllowInsecureHTTP = true
	cfg.HeartbeatInterval = 10 * time.Second
	cfg.HeartbeatTimeout = 2 * time.Second
	cfg.PairRateLimitPerMinute = 5

	srv, err := server.New(cfg, store, "0.2.0-test")
	if err != nil {
		t.Fatalf("server.New: %v", err)
	}
	ts := httptest.NewServer(srv.Handler())
	defer func() {
		srv.Close()
		ts.Close()
	}()

	agentConn := dialAgent(t, ts, agentIdent)
	defer agentConn.CloseNow()

	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	// Mock Agent A handles challenge & exchange RPCs based on clientDeviceId/signature.
	go func() {
		for {
			_, raw, err := agentConn.Read(ctx)
			if err != nil {
				return
			}
			f, err := v1.DecodeFrame(raw)
			if err != nil {
				continue
			}
			switch f.Type {
			case v1.FrameDeviceAuthChallenge:
				req, _ := v1.DecodeJSONPayload[v1.DeviceAuthChallengePayload](f)
				var res v1.DeviceAuthChallengeResultPayload
				switch req.ClientDeviceID {
				case "dev-untrusted-01":
					res = v1.DeviceAuthChallengeResultPayload{RequestID: req.RequestID, OK: false, ErrorCode: string(v1.CodeDeviceNotTrusted)}
				case "dev-revoked-01":
					res = v1.DeviceAuthChallengeResultPayload{RequestID: req.RequestID, OK: false, ErrorCode: string(v1.CodeDeviceRevoked)}
				default:
					res = v1.DeviceAuthChallengeResultPayload{
						RequestID:   req.RequestID,
						OK:          true,
						ChallengeID: "chl_test_01",
						Nonce:       "nonce_test_01",
						AgentID:     agentID,
						ExpiresAt:   "2026-12-17T06:00:30Z",
					}
				}
				out, _ := v1.EncodeJSONFrame(v1.FrameDeviceAuthChallengeResult, 0, v1.FlagFin, res)
				_ = agentConn.Write(ctx, websocket.MessageBinary, out)

			case v1.FrameDeviceAuthExchange:
				req, _ := v1.DecodeJSONPayload[v1.DeviceAuthExchangePayload](f)
				var res v1.DeviceAuthExchangeResultPayload
				switch req.Signature {
				case "bad-sig":
					res = v1.DeviceAuthExchangeResultPayload{RequestID: req.RequestID, OK: false, ErrorCode: string(v1.CodeInvalidDeviceSignature)}
				case "expired-chl":
					res = v1.DeviceAuthExchangeResultPayload{RequestID: req.RequestID, OK: false, ErrorCode: string(v1.CodeChallengeExpired)}
				case "revoked-dev":
					res = v1.DeviceAuthExchangeResultPayload{RequestID: req.RequestID, OK: false, ErrorCode: string(v1.CodeDeviceRevoked)}
				default:
					res = v1.DeviceAuthExchangeResultPayload{
						RequestID:   req.RequestID,
						OK:          true,
						GrantID:     "grt_device_01",
						DeviceToken: issuedToken,
						AgentID:     agentID,
						ExpiresAt:   "2026-12-17T06:10:00Z",
					}
				}
				out, _ := v1.EncodeJSONFrame(v1.FrameDeviceAuthExchangeResult, 0, v1.FlagFin, res)
				_ = agentConn.Write(ctx, websocket.MessageBinary, out)
			}
		}
	}()

	// 1. Challenge success
	cResp := postJSON(t, ts.URL+"/v1/auth/challenge", v1.DeviceAuthChallengeRequest{
		AgentID:        agentID,
		ClientDeviceID: "dev-trusted-01",
	})
	var chal v1.DeviceAuthChallengeResponse
	_ = json.NewDecoder(cResp.Body).Decode(&chal)
	cResp.Body.Close()
	if cResp.StatusCode != http.StatusOK || chal.ChallengeID != "chl_test_01" || chal.Nonce != "nonce_test_01" {
		t.Fatalf("unexpected challenge resp: code=%d body=%+v", cResp.StatusCode, chal)
	}

	// 2. Challenge untrusted -> 403, revoked -> 403
	for _, tc := range []struct {
		dev  string
		code v1.ErrorCode
	}{
		{"dev-untrusted-01", v1.CodeDeviceNotTrusted},
		{"dev-revoked-01", v1.CodeDeviceRevoked},
	} {
		r := postJSON(t, ts.URL+"/v1/auth/challenge", v1.DeviceAuthChallengeRequest{AgentID: agentID, ClientDeviceID: tc.dev})
		var er v1.ErrorResponse
		_ = json.NewDecoder(r.Body).Decode(&er)
		r.Body.Close()
		if r.StatusCode != http.StatusForbidden || er.Code != tc.code {
			t.Fatalf("challenge %s: want 403/%s got %d/%s", tc.dev, tc.code, r.StatusCode, er.Code)
		}
	}

	// 3. Exchange success
	eResp := postJSON(t, ts.URL+"/v1/auth/exchange", v1.DeviceAuthExchangeRequest{
		AgentID:        agentID,
		ChallengeID:    "chl_test_01",
		ClientDeviceID: "dev-trusted-01",
		Signature:      "valid-sig",
	})
	var exch v1.DeviceAuthExchangeResponse
	_ = json.NewDecoder(eResp.Body).Decode(&exch)
	eResp.Body.Close()
	if eResp.StatusCode != http.StatusOK || exch.Status != "authorized" || exch.GrantID != "grt_device_01" || exch.DeviceToken != issuedToken {
		t.Fatalf("unexpected exchange resp: code=%d body=%+v", eResp.StatusCode, exch)
	}

	// 4. Exchange error status mappings
	for _, tc := range []struct {
		sig        string
		wantStatus int
		wantCode   v1.ErrorCode
	}{
		{"bad-sig", http.StatusUnauthorized, v1.CodeInvalidDeviceSignature},
		{"expired-chl", http.StatusUnauthorized, v1.CodeChallengeExpired},
		{"revoked-dev", http.StatusForbidden, v1.CodeDeviceRevoked},
	} {
		r := postJSON(t, ts.URL+"/v1/auth/exchange", v1.DeviceAuthExchangeRequest{
			AgentID:        agentID,
			ChallengeID:    "chl_test_01",
			ClientDeviceID: "dev-trusted-01",
			Signature:      tc.sig,
		})
		var er v1.ErrorResponse
		_ = json.NewDecoder(r.Body).Decode(&er)
		r.Body.Close()
		if r.StatusCode != tc.wantStatus || er.Code != tc.wantCode {
			t.Fatalf("exchange %s: want %d/%s got %d/%s", tc.sig, tc.wantStatus, tc.wantCode, r.StatusCode, er.Code)
		}
	}

	// 5. Rate limit on exchange after 5 requests (we did 4 above, 5th succeeds, 6th -> 429)
	r5 := postJSON(t, ts.URL+"/v1/auth/exchange", v1.DeviceAuthExchangeRequest{
		AgentID: agentID, ChallengeID: "chl_test_01", ClientDeviceID: "dev-trusted-01", Signature: "valid-sig",
	})
	r5.Body.Close()
	if r5.StatusCode != http.StatusOK {
		t.Fatalf("5th exchange expected 200, got %d", r5.StatusCode)
	}
	r6 := postJSON(t, ts.URL+"/v1/auth/exchange", v1.DeviceAuthExchangeRequest{
		AgentID: agentID, ChallengeID: "chl_test_01", ClientDeviceID: "dev-trusted-01", Signature: "valid-sig",
	})
	r6.Body.Close()
	if r6.StatusCode != http.StatusTooManyRequests || r6.Header.Get("Retry-After") != "30" {
		t.Fatalf("6th exchange expected 429 + Retry-After: 30, got %d (%q)", r6.StatusCode, r6.Header.Get("Retry-After"))
	}

	// 6. Verify deviceToken was never logged.
	if strings.Contains(logBuf.String(), issuedToken) {
		t.Fatalf("deviceToken leaked into relay logs: %s", logBuf.String())
	}
}

func TestPairingJoinProofBlindPassthroughApprovalRejectionAndZeroLog(t *testing.T) {
	var logBuf lockedBuffer
	prevLogger := slog.Default()
	slog.SetDefault(slog.New(slog.NewTextHandler(&logBuf, &slog.HandlerOptions{Level: slog.LevelDebug})))
	t.Cleanup(func() { slog.SetDefault(prevLogger) })

	const (
		agentID    = "build-join-01"
		validProof = "h05iE7XGJJ9p-d7P74FUUdzmkzbgPPDI2hG7GVEisK4"
		badProof   = "zzzzzz_wrong_join_proof_never_log_012345678"
	)
	agentIdent := makeAgentIdentity(agentID, "dev-joinagent0001", 0x77)
	store, err := config.NewMemoryAgentStore(agentIdent.record())
	if err != nil {
		t.Fatalf("NewMemoryAgentStore: %v", err)
	}
	cfg := config.Default()
	cfg.AllowInsecureHTTP = true
	cfg.HeartbeatInterval = 10 * time.Second
	cfg.HeartbeatTimeout = 2 * time.Second

	srv, err := server.New(cfg, store, "0.5.0-test")
	if err != nil {
		t.Fatalf("server.New: %v", err)
	}
	ts := httptest.NewServer(srv.Handler())
	defer func() {
		srv.Close()
		ts.Close()
	}()

	agentConn := dialAgent(t, ts, agentIdent)
	defer agentConn.CloseNow()

	pollStatus := func(reqID, secret string) (int, v1.PairingStatusResponse) {
		r, _ := http.NewRequest(http.MethodGet, ts.URL+"/v1/pairings/"+reqID, nil)
		r.Header.Set(v1.ClaimSecretHeader, secret)
		resp, err := http.DefaultClient.Do(r)
		if err != nil {
			t.Fatalf("GET pairing status: %v", err)
		}
		defer resp.Body.Close()
		var out v1.PairingStatusResponse
		_ = json.NewDecoder(resp.Body).Decode(&out)
		return resp.StatusCode, out
	}

	// 1. Oversized joinProof (> 128 chars) must be rejected with 400 invalid_request.
	oversizedReq, _, _ := makeEd25519PairingReq(t, agentID, "dev-joinclient001")
	oversizedReq.JoinProof = strings.Repeat("a", v1.MaxJoinProofLength+1)
	overResp := postJSON(t, ts.URL+"/v1/pairings", oversizedReq)
	var overErr v1.ErrorResponse
	_ = json.NewDecoder(overResp.Body).Decode(&overErr)
	overResp.Body.Close()
	if overResp.StatusCode != http.StatusBadRequest || overErr.Code != v1.CodeInvalidRequest {
		t.Fatalf("expected 400 invalid_request for oversized joinProof, got %d %+v", overResp.StatusCode, overErr)
	}

	// 2. Valid joinProof is forwarded verbatim in PAIR_REQUEST; Agent auto-approves immediately.
	okReq, _, _ := makeEd25519PairingReq(t, agentID, "dev-joinclient001")
	okReq.JoinProof = validProof
	createResp := postJSON(t, ts.URL+"/v1/pairings", okReq)
	var created v1.CreatePairingResponse
	_ = json.NewDecoder(createResp.Body).Decode(&created)
	createResp.Body.Close()
	if createResp.StatusCode != http.StatusOK {
		t.Fatalf("expected 200 for joinProof pairing, got %d", createResp.StatusCode)
	}

	readCtx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
	defer cancel()
	_, rawPairReq, err := agentConn.Read(readCtx)
	if err != nil {
		t.Fatalf("agent read PAIR_REQUEST: %v", err)
	}
	f, err := v1.DecodeFrame(rawPairReq)
	if err != nil || f.Type != v1.FramePairRequest {
		t.Fatalf("expected PAIR_REQUEST, got %+v err=%v", f, err)
	}
	pairPayload, err := v1.DecodeJSONPayload[v1.PairRequestPayload](f)
	if err != nil {
		t.Fatalf("decode PAIR_REQUEST: %v", err)
	}
	if pairPayload.JoinProof != validProof {
		t.Fatalf("joinProof was not passed through verbatim: want=%q got=%q", validProof, pairPayload.JoinProof)
	}

	approveBytes, _ := v1.EncodeJSONFrame(v1.FramePairDecision, 0, v1.FlagFin, v1.PairDecisionPayload{
		RequestID:        created.RequestID,
		Approved:         true,
		GrantID:          "grt_joincode_auto_01",
		ClientDeviceID:   "dev-joinclient001",
		AgentDeviceID:    agentIdent.DeviceID,
		AgentPublicKey:   agentIdent.PublicKey,
		AgentFingerprint: agentIdent.Fingerprint,
	})
	if err := agentConn.Write(readCtx, websocket.MessageBinary, approveBytes); err != nil {
		t.Fatalf("write PAIR_DECISION approve: %v", err)
	}

	var code int
	var st v1.PairingStatusResponse
	deadline := time.Now().Add(2 * time.Second)
	for time.Now().Before(deadline) {
		code, st = pollStatus(created.RequestID, created.ClaimSecret)
		if code == http.StatusOK && st.Status == v1.PairingApproved {
			break
		}
		time.Sleep(15 * time.Millisecond)
	}
	if st.Status != v1.PairingApproved || st.GrantID != "grt_joincode_auto_01" ||
		st.AgentDeviceID != agentIdent.DeviceID || st.AgentPublicKey != agentIdent.PublicKey || st.AgentFingerprint != agentIdent.Fingerprint {
		t.Fatalf("expected auto-approved pairing with agent pinning, got code=%d body=%+v", code, st)
	}

	// 3. Invalid joinProof -> Agent rejects with reason="join_code_invalid" -> GET returns rejected + reason.
	badReq, _, _ := makeEd25519PairingReq(t, agentID, "dev-joinclient002")
	badReq.JoinProof = badProof
	badCreateResp := postJSON(t, ts.URL+"/v1/pairings", badReq)
	var badCreated v1.CreatePairingResponse
	_ = json.NewDecoder(badCreateResp.Body).Decode(&badCreated)
	badCreateResp.Body.Close()
	if badCreateResp.StatusCode != http.StatusOK {
		t.Fatalf("expected 200 creating bad-proof pairing, got %d", badCreateResp.StatusCode)
	}

	_, rawBadPairReq, err := agentConn.Read(readCtx)
	if err != nil {
		t.Fatalf("agent read bad PAIR_REQUEST: %v", err)
	}
	bf, _ := v1.DecodeFrame(rawBadPairReq)
	badPayload, _ := v1.DecodeJSONPayload[v1.PairRequestPayload](bf)
	if badPayload.JoinProof != badProof {
		t.Fatalf("bad joinProof mismatch: want=%q got=%q", badProof, badPayload.JoinProof)
	}

	rejectBytes, _ := v1.EncodeJSONFrame(v1.FramePairDecision, 0, v1.FlagFin, v1.PairDecisionPayload{
		RequestID: badCreated.RequestID,
		Approved:  false,
		Reason:    string(v1.ErrCodeJoinCodeInvalid),
	})
	if err := agentConn.Write(readCtx, websocket.MessageBinary, rejectBytes); err != nil {
		t.Fatalf("write PAIR_DECISION reject: %v", err)
	}

	deadline = time.Now().Add(2 * time.Second)
	for time.Now().Before(deadline) {
		code, st = pollStatus(badCreated.RequestID, badCreated.ClaimSecret)
		if code == http.StatusOK && st.Status == v1.PairingRejected {
			break
		}
		time.Sleep(15 * time.Millisecond)
	}
	if st.Status != v1.PairingRejected || st.Reason != string(v1.ErrCodeJoinCodeInvalid) {
		t.Fatalf("expected rejected with reason=%q, got code=%d body=%+v", v1.ErrCodeJoinCodeInvalid, code, st)
	}

	// 4. Verify joinProof values NEVER appear in relay logs.
	logs := logBuf.String()
	if strings.Contains(logs, validProof) || strings.Contains(logs, badProof) {
		t.Fatalf("joinProof leaked into relay logs: %s", logs)
	}
}
