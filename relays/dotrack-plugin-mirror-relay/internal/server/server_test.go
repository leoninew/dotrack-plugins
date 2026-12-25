package server_test

import (
	"bytes"
	"context"
	"crypto/ed25519"
	"encoding/base64"
	"encoding/json"
	"fmt"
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

func (id mockAgentIdentity) signRequest(req *http.Request, ts time.Time) {
	tsStr := ts.UTC().Format(time.RFC3339)
	canonical := v1.BuildRelayAPIMessage(req.Method, req.URL.Path, id.AgentID, id.DeviceID, tsStr)
	sig := base64.RawURLEncoding.EncodeToString(ed25519.Sign(id.Priv, []byte(canonical)))
	req.Header.Set(v1.HeaderAgentID, id.AgentID)
	req.Header.Set(v1.HeaderDeviceID, id.DeviceID)
	req.Header.Set(v1.HeaderTimestamp, tsStr)
	req.Header.Set(v1.HeaderSignature, sig)
}

func newTestRelay(t testing.TB, mod func(*config.Config), initialAgents ...config.AgentRecord) (*server.RelayServer, *config.AgentStore, *httptest.Server) {
	t.Helper()
	store, err := config.NewMemoryAgentStore(initialAgents...)
	if err != nil {
		t.Fatalf("NewMemoryAgentStore: %v", err)
	}
	cfg := config.Default()
	cfg.AllowInsecureHTTP = true
	cfg.AutoRegister = false
	cfg.HeartbeatInterval = 5 * time.Second
	cfg.HeartbeatTimeout = 2 * time.Second
	if mod != nil {
		mod(&cfg)
	}
	srv, err := server.New(cfg, store, "0.1.0-test")
	if err != nil {
		t.Fatalf("server.New: %v", err)
	}
	ts := httptest.NewServer(srv.Handler())
	t.Cleanup(func() {
		srv.Close()
		ts.Close()
	})
	return srv, store, ts
}

func connectMockAgent(t testing.TB, ts *httptest.Server, id mockAgentIdentity, hello v1.AuthHelloPayload) (*websocket.Conn, v1.AuthOKPayload) {
	t.Helper()
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	if hello.AgentID == "" {
		hello.AgentID = id.AgentID
	}
	if hello.DeviceID == "" {
		hello.DeviceID = id.DeviceID
	}
	if hello.KeyAlgorithm == "" {
		hello.KeyAlgorithm = v1.KeyAlgorithmEd25519
	}
	if hello.PublicKey == "" {
		hello.PublicKey = id.PublicKey
	}

	wsURL := "ws" + strings.TrimPrefix(ts.URL, "http") + "/tunnel/v1"
	conn, _, err := websocket.Dial(ctx, wsURL, nil)
	if err != nil {
		t.Fatalf("dial /tunnel/v1: %v", err)
	}
	conn.SetReadLimit(v1.MaxWSMessageSize)

	rawHello, err := v1.EncodeJSONFrame(v1.FrameAuthHello, 0, v1.FlagFin, hello)
	if err != nil {
		t.Fatalf("encode AUTH_HELLO: %v", err)
	}
	if err := conn.Write(ctx, websocket.MessageBinary, rawHello); err != nil {
		t.Fatalf("write AUTH_HELLO: %v", err)
	}
	_, rawChal, err := conn.Read(ctx)
	if err != nil {
		t.Fatalf("read AUTH_CHALLENGE: %v", err)
	}
	chalFrame, err := v1.DecodeFrame(rawChal)
	if err != nil || chalFrame.Type != v1.FrameAuthChallenge {
		t.Fatalf("expected AUTH_CHALLENGE frame, got %+v err=%v", chalFrame, err)
	}
	chal, err := v1.DecodeJSONPayload[v1.AuthChallengePayload](chalFrame)
	if err != nil {
		t.Fatalf("decode AUTH_CHALLENGE: %v", err)
	}
	canonical := v1.BuildTunnelAuthMessage(hello.AgentID, hello.DeviceID, hello.PublicKey, chal.ChallengeID, chal.Nonce)
	sig := base64.RawURLEncoding.EncodeToString(ed25519.Sign(id.Priv, []byte(canonical)))
	rawRespBytes, err := v1.EncodeJSONFrame(v1.FrameAuthResponse, 0, v1.FlagFin, v1.AuthResponsePayload{
		ChallengeID: chal.ChallengeID,
		Signature:   sig,
	})
	if err != nil {
		t.Fatalf("encode AUTH_RESPONSE: %v", err)
	}
	if err := conn.Write(ctx, websocket.MessageBinary, rawRespBytes); err != nil {
		t.Fatalf("write AUTH_RESPONSE: %v", err)
	}

	_, rawOK, err := conn.Read(ctx)
	if err != nil {
		t.Fatalf("read AUTH_OK: %v", err)
	}
	frame, err := v1.DecodeFrame(rawOK)
	if err != nil || frame.Type != v1.FrameAuthOK {
		t.Fatalf("expected AUTH_OK frame, got %+v err=%v", frame, err)
	}
	okPayload, err := v1.DecodeJSONPayload[v1.AuthOKPayload](frame)
	if err != nil {
		t.Fatalf("decode AUTH_OK: %v", err)
	}
	return conn, okPayload
}

func TestHealthzAndAgentsBearerAndEd25519SignedAuth(t *testing.T) {
	const apiToken = "tok_relay_admin_api_secret_789"
	linuxAgent := makeAgentIdentity("build-linux-01", "dev-linux00000001", 0x11)
	rogueAgent := makeAgentIdentity("build-linux-01", "dev-linux00000001", 0x99)

	_, store, ts := newTestRelay(t, func(c *config.Config) {
		c.APIToken = apiToken
	}, linuxAgent.record())

	// /healthz works without auth and reports onlineAgents=0 initially.
	resp, err := http.Get(ts.URL + "/healthz")
	if err != nil {
		t.Fatalf("GET /healthz: %v", err)
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		t.Fatalf("expected 200 on /healthz, got %d", resp.StatusCode)
	}
	var hz struct {
		Status       string `json:"status"`
		Mode         string `json:"mode"`
		Version      string `json:"version"`
		OnlineAgents int    `json:"onlineAgents"`
	}
	if err := json.NewDecoder(resp.Body).Decode(&hz); err != nil {
		t.Fatalf("decode /healthz: %v", err)
	}
	if hz.Status != "ok" || hz.Mode != "http" || hz.Version != "0.1.0-test" || hz.OnlineAgents != 0 {
		t.Fatalf("unexpected /healthz payload: %+v", hz)
	}

	// /v1/agents requires Authorization: Bearer or Ed25519 signature headers.
	unauthResp, err := http.Get(ts.URL + "/v1/agents")
	if err != nil {
		t.Fatalf("GET /v1/agents unauth: %v", err)
	}
	defer unauthResp.Body.Close()
	if unauthResp.StatusCode != http.StatusUnauthorized {
		t.Fatalf("expected 401 without auth, got %d", unauthResp.StatusCode)
	}

	// Wrong bearer token rejected with 401.
	badReq, _ := http.NewRequest(http.MethodGet, ts.URL+"/v1/agents", nil)
	badReq.Header.Set("Authorization", "Bearer wrong_token_value")
	badResp, err := http.DefaultClient.Do(badReq)
	if err != nil {
		t.Fatalf("GET /v1/agents wrong token: %v", err)
	}
	badResp.Body.Close()
	if badResp.StatusCode != http.StatusUnauthorized {
		t.Fatalf("expected 401 for wrong bearer token, got %d", badResp.StatusCode)
	}

	// Connect agent and verify /v1/agents & /v1/agents/{id} work with both --api-token and Ed25519 signature headers.
	agentConn, _ := connectMockAgent(t, ts, linuxAgent, v1.AuthHelloPayload{
		OS:              "linux",
		Arch:            "amd64",
		Hostname:        "dev-box",
		WorkDir:         "/workspace",
		AgentVersion:    "0.4.0",
		ProtocolVersion: 1,
		Tags:            []string{"linux"},
	})
	defer agentConn.CloseNow()

	// 1. Bearer --api-token
	bearerReq, _ := http.NewRequest(http.MethodGet, ts.URL+"/v1/agents", nil)
	bearerReq.Header.Set("Authorization", "Bearer "+apiToken)
	bearerResp, err := http.DefaultClient.Do(bearerReq)
	if err != nil {
		t.Fatalf("GET /v1/agents bearer: %v", err)
	}
	var bearerBody struct {
		Agents []struct {
			AgentID     string `json:"agentId"`
			DeviceID    string `json:"deviceId"`
			PublicKey   string `json:"publicKey"`
			Fingerprint string `json:"fingerprint"`
			Generation  uint64 `json:"generation"`
			Hostname    string `json:"hostname"`
		} `json:"agents"`
	}
	_ = json.NewDecoder(bearerResp.Body).Decode(&bearerBody)
	bearerResp.Body.Close()
	if bearerResp.StatusCode != http.StatusOK || len(bearerBody.Agents) != 1 ||
		bearerBody.Agents[0].AgentID != linuxAgent.AgentID ||
		bearerBody.Agents[0].DeviceID != linuxAgent.DeviceID ||
		bearerBody.Agents[0].PublicKey != linuxAgent.PublicKey ||
		bearerBody.Agents[0].Fingerprint != linuxAgent.Fingerprint ||
		bearerBody.Agents[0].Generation != 1 || bearerBody.Agents[0].Hostname != "dev-box" {
		t.Fatalf("unexpected bearer agents response: status=%d body=%+v", bearerResp.StatusCode, bearerBody)
	}

	// 2. Ed25519 signed request to /v1/agents?tag=linux (query excluded from canonical path)
	signedReq, _ := http.NewRequest(http.MethodGet, ts.URL+"/v1/agents?tag=linux", nil)
	linuxAgent.signRequest(signedReq, time.Now().UTC())
	signedResp, err := http.DefaultClient.Do(signedReq)
	if err != nil {
		t.Fatalf("GET /v1/agents signed: %v", err)
	}
	signedResp.Body.Close()
	if signedResp.StatusCode != http.StatusOK {
		t.Fatalf("expected 200 for Ed25519 signed /v1/agents?tag=linux, got %d", signedResp.StatusCode)
	}

	// 3. Ed25519 signed request to /v1/agents/{agentId}
	detailReq, _ := http.NewRequest(http.MethodGet, ts.URL+"/v1/agents/"+linuxAgent.AgentID, nil)
	linuxAgent.signRequest(detailReq, time.Now().UTC())
	detailResp, err := http.DefaultClient.Do(detailReq)
	if err != nil {
		t.Fatalf("GET /v1/agents/{id} signed: %v", err)
	}
	detailResp.Body.Close()
	if detailResp.StatusCode != http.StatusOK {
		t.Fatalf("expected 200 for Ed25519 signed /v1/agents/{id}, got %d", detailResp.StatusCode)
	}

	// 4. Expired timestamp (>300s skew) -> 401
	expiredReq, _ := http.NewRequest(http.MethodGet, ts.URL+"/v1/agents", nil)
	linuxAgent.signRequest(expiredReq, time.Now().UTC().Add(-305*time.Second))
	expiredResp, err := http.DefaultClient.Do(expiredReq)
	if err != nil {
		t.Fatalf("GET /v1/agents expired sig: %v", err)
	}
	expiredResp.Body.Close()
	if expiredResp.StatusCode != http.StatusUnauthorized {
		t.Fatalf("expected 401 for expired signature timestamp, got %d", expiredResp.StatusCode)
	}

	// 5. Wrong private key signature -> 401
	rogueReq, _ := http.NewRequest(http.MethodGet, ts.URL+"/v1/agents", nil)
	rogueAgent.signRequest(rogueReq, time.Now().UTC())
	rogueResp, err := http.DefaultClient.Do(rogueReq)
	if err != nil {
		t.Fatalf("GET /v1/agents rogue sig: %v", err)
	}
	rogueResp.Body.Close()
	if rogueResp.StatusCode != http.StatusUnauthorized {
		t.Fatalf("expected 401 for rogue Ed25519 signature, got %d", rogueResp.StatusCode)
	}

	// 6. Revoking agent immediately invalidates its Ed25519 signed API access while apiToken still works.
	if err := store.Revoke(linuxAgent.AgentID); err != nil {
		t.Fatalf("Revoke: %v", err)
	}
	revokedReq, _ := http.NewRequest(http.MethodGet, ts.URL+"/v1/agents", nil)
	linuxAgent.signRequest(revokedReq, time.Now().UTC())
	revokedResp, err := http.DefaultClient.Do(revokedReq)
	if err != nil {
		t.Fatalf("GET /v1/agents revoked sig: %v", err)
	}
	revokedResp.Body.Close()
	if revokedResp.StatusCode != http.StatusUnauthorized {
		t.Fatalf("expected 401 after agent revoked, got %d", revokedResp.StatusCode)
	}
	adminStillOK, _ := http.NewRequest(http.MethodGet, ts.URL+"/v1/agents", nil)
	adminStillOK.Header.Set("Authorization", "Bearer "+apiToken)
	adminResp, _ := http.DefaultClient.Do(adminStillOK)
	adminResp.Body.Close()
	if adminResp.StatusCode != http.StatusOK {
		t.Fatalf("expected apiToken to remain valid after agent revoke, got %d", adminResp.StatusCode)
	}
}

func TestTrustedProxyCIDREnforcement(t *testing.T) {
	store, err := config.NewMemoryAgentStore()
	if err != nil {
		t.Fatalf("NewMemoryAgentStore: %v", err)
	}
	cfg := config.Default()
	cfg.TrustedProxy = true
	cfg.PublicOrigin = "https://relay.example.com"
	cfg.TrustedProxyCIDRs = []string{"10.0.0.0/8"}
	cfg.APIToken = "tok_admin_123456"

	srv, err := server.New(cfg, store, "0.1.0")
	if err != nil {
		t.Fatalf("server.New: %v", err)
	}
	defer srv.Close()

	// /healthz always returns 200.
	hzRec := httptest.NewRecorder()
	hzReq := httptest.NewRequest(http.MethodGet, "/healthz", nil)
	hzReq.RemoteAddr = "192.168.1.5:1234"
	srv.Handler().ServeHTTP(hzRec, hzReq)
	if hzRec.Code != http.StatusOK {
		t.Fatalf("expected 200 on /healthz, got %d", hzRec.Code)
	}

	// Untrusted peer blocked with 403.
	untrustedRec := httptest.NewRecorder()
	untrustedReq := httptest.NewRequest(http.MethodGet, "/v1/agents", nil)
	untrustedReq.RemoteAddr = "192.168.1.5:1234"
	untrustedReq.Header.Set("Authorization", "Bearer tok_admin_123456")
	untrustedReq.Header.Set("X-Forwarded-Proto", "https")
	srv.Handler().ServeHTTP(untrustedRec, untrustedReq)
	if untrustedRec.Code != http.StatusForbidden {
		t.Fatalf("expected 403 for untrusted peer, got %d", untrustedRec.Code)
	}

	// Trusted peer with http X-Forwarded-Proto blocked with 403.
	httpRec := httptest.NewRecorder()
	httpReq := httptest.NewRequest(http.MethodGet, "/v1/agents", nil)
	httpReq.RemoteAddr = "10.0.0.2:1234"
	httpReq.Header.Set("Authorization", "Bearer tok_admin_123456")
	httpReq.Header.Set("X-Forwarded-Proto", "http")
	srv.Handler().ServeHTTP(httpRec, httpReq)
	if httpRec.Code != http.StatusForbidden {
		t.Fatalf("expected 403 for http X-Forwarded-Proto, got %d", httpRec.Code)
	}

	// Trusted peer with https X-Forwarded-Proto allowed.
	okRec := httptest.NewRecorder()
	okReq := httptest.NewRequest(http.MethodGet, "/v1/agents", nil)
	okReq.RemoteAddr = "10.0.0.2:1234"
	okReq.Header.Set("Authorization", "Bearer tok_admin_123456")
	okReq.Header.Set("X-Forwarded-Proto", "https")
	srv.Handler().ServeHTTP(okRec, okReq)
	if okRec.Code != http.StatusOK {
		t.Fatalf("expected 200 for trusted https proxy, got %d", okRec.Code)
	}
}

func TestExecBidirectionalBridgeWindowAndNoCallerTokenLeak(t *testing.T) {
	// Capture slog output to assert callerToken is never logged.
	var logBuf lockedBuffer
	prevLogger := slog.Default()
	slog.SetDefault(slog.New(slog.NewTextHandler(&logBuf, &slog.HandlerOptions{Level: slog.LevelDebug})))
	t.Cleanup(func() { slog.SetDefault(prevLogger) })

	const callerToken = "tok_ultra_secret_caller_never_log_987654"
	execAgent := makeAgentIdentity("build-linux-01", "dev-exec000000001", 0x21)

	srv, _, ts := newTestRelay(t, nil, execAgent.record())

	agentConn, _ := connectMockAgent(t, ts, execAgent, v1.AuthHelloPayload{
		ProtocolVersion: 1,
	})
	defer agentConn.CloseNow()

	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	// Mock Agent A loop: verifies EXEC_OPEN (with untouched callerToken), stdin binary,
	// EXEC_SIGNAL, STREAM_WINDOW, and replies with EXEC_STARTED, STREAM_WINDOW, STDOUT, STDERR, EXEC_EXIT.
	agentErrCh := make(chan error, 1)
	go func() {
		var openFrame v1.Frame
		for {
			_, raw, err := agentConn.Read(ctx)
			if err != nil {
				agentErrCh <- fmt.Errorf("agent read open: %w", err)
				return
			}
			f, err := v1.DecodeFrame(raw)
			if err != nil {
				agentErrCh <- err
				return
			}
			if f.Type == v1.FramePing {
				pong, _ := v1.EncodeFrame(v1.FramePong, 0, v1.FlagFin, f.Payload)
				_ = agentConn.Write(ctx, websocket.MessageBinary, pong)
				continue
			}
			openFrame = f
			break
		}
		if openFrame.Type != v1.FrameExecOpen || openFrame.StreamID == 0 {
			agentErrCh <- fmt.Errorf("expected EXEC_OPEN with non-zero streamId, got %+v", openFrame)
			return
		}
		openReq, err := v1.DecodeJSONPayload[v1.ExecOpenPayload](openFrame)
		if err != nil {
			agentErrCh <- err
			return
		}
		if openReq.CallerToken != callerToken {
			agentErrCh <- fmt.Errorf("callerToken not preserved: got %q", openReq.CallerToken)
			return
		}
		sid := openFrame.StreamID

		// Send EXEC_STARTED and agent->caller STREAM_WINDOW.
		startedBytes, _ := v1.EncodeJSONFrame(v1.FrameExecStarted, sid, v1.FlagNone, v1.ExecStartedPayload{
			RequestID: openReq.RequestID,
			PID:       9001,
			StartedAt: "2026-12-17T05:00:00Z",
		})
		_ = agentConn.Write(ctx, websocket.MessageBinary, startedBytes)

		winToCaller, _ := v1.EncodeJSONFrame(v1.FrameStreamWindow, sid, v1.FlagNone, v1.StreamWindowPayload{
			DeltaBytes: 131072,
		})
		_ = agentConn.Write(ctx, websocket.MessageBinary, winToCaller)

		var gotStdin []byte
		var gotSignal string
		var gotCallerWin int
		for gotSignal == "" || gotCallerWin == 0 || len(gotStdin) == 0 {
			_, raw, err := agentConn.Read(ctx)
			if err != nil {
				agentErrCh <- fmt.Errorf("agent read stream frame: %w", err)
				return
			}
			f, err := v1.DecodeFrame(raw)
			if err != nil {
				agentErrCh <- err
				return
			}
			if f.StreamID != sid {
				agentErrCh <- fmt.Errorf("unexpected streamId %d (want %d)", f.StreamID, sid)
				return
			}
			switch f.Type {
			case v1.FrameStdinData:
				gotStdin = append(gotStdin, f.Payload...)
			case v1.FrameExecSignal:
				sig, _ := v1.DecodeJSONPayload[v1.ExecSignalPayload](f)
				gotSignal = sig.Signal
			case v1.FrameStreamWindow:
				w, _ := v1.DecodeJSONPayload[v1.StreamWindowPayload](f)
				gotCallerWin = w.DeltaBytes
			}
		}

		if gotSignal != "SIGINT" || gotCallerWin != 262144 {
			agentErrCh <- fmt.Errorf("unexpected signal=%q win=%d", gotSignal, gotCallerWin)
			return
		}

		// Echo binary stdin back on stdout, emit stderr, then EXEC_EXIT.
		outBytes, _ := v1.EncodeFrame(v1.FrameStdoutData, sid, v1.FlagBinary|v1.FlagFin, gotStdin)
		errBytes, _ := v1.EncodeFrame(v1.FrameStderrData, sid, v1.FlagBinary|v1.FlagFin, []byte("diag-err\n"))
		exitBytes, _ := v1.EncodeJSONFrame(v1.FrameExecExit, sid, v1.FlagFin, v1.ExecExitPayload{
			RequestID:  openReq.RequestID,
			ExitCode:   42,
			DurationMs: 15,
		})
		_ = agentConn.Write(ctx, websocket.MessageBinary, outBytes)
		_ = agentConn.Write(ctx, websocket.MessageBinary, errBytes)
		_ = agentConn.Write(ctx, websocket.MessageBinary, exitBytes)
		agentErrCh <- nil
	}()

	// Caller B connects to /exec/v1?agent=build-linux-01.
	execURL := "ws" + strings.TrimPrefix(ts.URL, "http") + "/exec/v1?agent=build-linux-01"
	callerConn, _, err := websocket.Dial(ctx, execURL, nil)
	if err != nil {
		t.Fatalf("dial /exec/v1: %v", err)
	}
	defer callerConn.CloseNow()

	openBytes, _ := v1.EncodeJSONFrame(v1.FrameExecOpen, 1, v1.FlagNone, v1.ExecOpenPayload{
		AgentID:     "build-linux-01",
		RequestID:   "req_bridge_01",
		CallerToken: callerToken,
		Argv:        []string{"cat"},
		HasStdin:    true,
	})
	if err := callerConn.Write(ctx, websocket.MessageBinary, openBytes); err != nil {
		t.Fatalf("caller write EXEC_OPEN: %v", err)
	}

	rawBinaryStdin := []byte{0x00, 0x01, 0x7f, 0x80, 0xfe, 0xff, '\r', '\n'}
	stdinFrame, _ := v1.EncodeFrame(v1.FrameStdinData, 1, v1.FlagBinary|v1.FlagFin, rawBinaryStdin)
	winFrame, _ := v1.EncodeJSONFrame(v1.FrameStreamWindow, 1, v1.FlagNone, v1.StreamWindowPayload{DeltaBytes: 262144})
	sigFrame, _ := v1.EncodeJSONFrame(v1.FrameExecSignal, 1, v1.FlagNone, v1.ExecSignalPayload{Signal: "SIGINT"})
	_ = callerConn.Write(ctx, websocket.MessageBinary, stdinFrame)
	_ = callerConn.Write(ctx, websocket.MessageBinary, winFrame)
	_ = callerConn.Write(ctx, websocket.MessageBinary, sigFrame)

	var (
		sawStarted    bool
		sawAgentWin   int
		gotStdout     []byte
		gotStderr     []byte
		gotExitCode   = -1
	)
	for gotExitCode < 0 {
		_, raw, err := callerConn.Read(ctx)
		if err != nil {
			t.Fatalf("caller read: %v", err)
		}
		f, err := v1.DecodeFrame(raw)
		if err != nil {
			t.Fatalf("caller decode: %v", err)
		}
		if f.StreamID != 1 {
			t.Fatalf("expected caller streamId 1, got %d", f.StreamID)
		}
		switch f.Type {
		case v1.FrameExecStarted:
			sawStarted = true
		case v1.FrameStreamWindow:
			w, _ := v1.DecodeJSONPayload[v1.StreamWindowPayload](f)
			sawAgentWin = w.DeltaBytes
		case v1.FrameStdoutData:
			gotStdout = append(gotStdout, f.Payload...)
		case v1.FrameStderrData:
			gotStderr = append(gotStderr, f.Payload...)
		case v1.FrameExecExit:
			ex, _ := v1.DecodeJSONPayload[v1.ExecExitPayload](f)
			gotExitCode = ex.ExitCode
		}
	}

	if err := <-agentErrCh; err != nil {
		t.Fatalf("agent goroutine failed: %v", err)
	}
	if !sawStarted || sawAgentWin != 131072 || !bytes.Equal(gotStdout, rawBinaryStdin) || string(gotStderr) != "diag-err\n" || gotExitCode != 42 {
		t.Fatalf("bridge mismatch: started=%v win=%d stdout=%x stderr=%q exit=%d", sawStarted, sawAgentWin, gotStdout, string(gotStderr), gotExitCode)
	}

	// Ensure callerToken was never logged.
	if strings.Contains(logBuf.String(), callerToken) {
		t.Fatalf("callerToken leaked into relay logs: %s", logBuf.String())
	}

	// Stream count must return to 0 after completion.
	deadline := time.Now().Add(2 * time.Second)
	for time.Now().Before(deadline) {
		if sess := srv.Registry().Get("build-linux-01"); sess != nil && sess.ActiveStreams() == 0 {
			break
		}
		time.Sleep(10 * time.Millisecond)
	}
	if sess := srv.Registry().Get("build-linux-01"); sess.ActiveStreams() != 0 {
		t.Fatalf("expected 0 active streams, got %d", sess.ActiveStreams())
	}
}

func TestExecPingOnlineAndOffline(t *testing.T) {
	pingAgent := makeAgentIdentity("build-ping-01", "dev-ping000000001", 0x31)
	_, _, ts := newTestRelay(t, nil, pingAgent.record())
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	// Offline agent returns STREAM_RESET(agent_offline).
	execURL := "ws" + strings.TrimPrefix(ts.URL, "http") + "/exec/v1?agent=build-ping-01"
	offConn, _, err := websocket.Dial(ctx, execURL, nil)
	if err != nil {
		t.Fatalf("dial offline ping: %v", err)
	}
	defer offConn.CloseNow()

	pingBytes, _ := v1.EncodeJSONFrame(v1.FramePing, 0, v1.FlagFin, v1.PingProbePayload{
		AgentID:    "build-ping-01",
		ClientTsMs: 1765947600000,
	})
	_ = offConn.Write(ctx, websocket.MessageBinary, pingBytes)
	_, rawOff, err := offConn.Read(ctx)
	if err != nil {
		t.Fatalf("read offline ping resp: %v", err)
	}
	offFrame, err := v1.DecodeFrame(rawOff)
	if err != nil || offFrame.Type != v1.FrameStreamReset {
		t.Fatalf("expected STREAM_RESET for offline agent, got %+v err=%v", offFrame, err)
	}
	offReset, _ := v1.DecodeJSONPayload[v1.StreamResetPayload](offFrame)
	if offReset.Code != string(v1.CodeAgentOffline) {
		t.Fatalf("expected agent_offline, got %+v", offReset)
	}

	// Bring agent online and echo PING -> PONG.
	agentConn, _ := connectMockAgent(t, ts, pingAgent, v1.AuthHelloPayload{
		ProtocolVersion: 1,
	})
	defer agentConn.CloseNow()

	go func() {
		for {
			_, raw, err := agentConn.Read(ctx)
			if err != nil {
				return
			}
			f, err := v1.DecodeFrame(raw)
			if err == nil && f.Type == v1.FramePing {
				time.Sleep(5 * time.Millisecond)
				pong, _ := v1.EncodeFrame(v1.FramePong, 0, v1.FlagFin, f.Payload)
				_ = agentConn.Write(ctx, websocket.MessageBinary, pong)
			}
		}
	}()

	onConn, _, err := websocket.Dial(ctx, execURL, nil)
	if err != nil {
		t.Fatalf("dial online ping: %v", err)
	}
	defer onConn.CloseNow()
	_ = onConn.Write(ctx, websocket.MessageBinary, pingBytes)
	_, rawOn, err := onConn.Read(ctx)
	if err != nil {
		t.Fatalf("read online pong: %v", err)
	}
	onFrame, err := v1.DecodeFrame(rawOn)
	if err != nil || onFrame.Type != v1.FramePong || onFrame.StreamID != 0 {
		t.Fatalf("expected PONG frame, got %+v err=%v", onFrame, err)
	}
	pongPayload, err := v1.DecodeJSONPayload[v1.PongProbePayload](onFrame)
	if err != nil {
		t.Fatalf("decode PONG payload: %v", err)
	}
	if !pongPayload.AgentOnline || pongPayload.AgentID != "build-ping-01" || pongPayload.Generation != 1 || pongPayload.ClientTsMs != 1765947600000 || pongPayload.RelayRttMs < 0 {
		t.Fatalf("unexpected PONG payload: %+v", pongPayload)
	}
}

func TestConcurrentExecMultiplexingAndCallerDisconnectCleanup(t *testing.T) {
	muxAgent := makeAgentIdentity("build-mux-01", "dev-mux0000000001", 0x41)
	srv, _, ts := newTestRelay(t, nil, muxAgent.record())

	agentConn, _ := connectMockAgent(t, ts, muxAgent, v1.AuthHelloPayload{
		ProtocolVersion: 1,
	})
	defer agentConn.CloseNow()

	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()

	var agentWriteMu sync.Mutex
	writeAgent := func(b []byte) {
		agentWriteMu.Lock()
		defer agentWriteMu.Unlock()
		_ = agentConn.Write(ctx, websocket.MessageBinary, b)
	}

	resetObserved := make(chan uint32, 4)

	// Mock agent handles concurrent streams: echoes argv[1] on stdout or hangs on "hang" until STREAM_RESET.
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
			case v1.FramePing:
				pong, _ := v1.EncodeFrame(v1.FramePong, 0, v1.FlagFin, f.Payload)
				writeAgent(pong)
			case v1.FrameExecOpen:
				openReq, err := v1.DecodeJSONPayload[v1.ExecOpenPayload](f)
				if err != nil {
					continue
				}
				sid := f.StreamID
				if openReq.Argv[0] == "hang" {
					started, _ := v1.EncodeJSONFrame(v1.FrameExecStarted, sid, v1.FlagNone, v1.ExecStartedPayload{
						RequestID: openReq.RequestID,
						PID:       100,
						StartedAt: "2026-12-17T05:00:00Z",
					})
					writeAgent(started)
					continue
				}
				go func(streamID uint32, req v1.ExecOpenPayload) {
					out, _ := v1.EncodeFrame(v1.FrameStdoutData, streamID, v1.FlagBinary|v1.FlagFin, []byte("echo:"+req.RequestID))
					ex, _ := v1.EncodeJSONFrame(v1.FrameExecExit, streamID, v1.FlagFin, v1.ExecExitPayload{
						RequestID: req.RequestID,
						ExitCode:  0,
					})
					writeAgent(out)
					writeAgent(ex)
				}(sid, openReq)
			case v1.FrameStreamReset:
				resetObserved <- f.StreamID
			}
		}
	}()

	// Launch 16 concurrent callers.
	const concurrency = 16
	var wg sync.WaitGroup
	errCh := make(chan error, concurrency)
	execURL := "ws" + strings.TrimPrefix(ts.URL, "http") + "/exec/v1"

	for i := 0; i < concurrency; i++ {
		wg.Add(1)
		go func(idx int) {
			defer wg.Done()
			reqID := fmt.Sprintf("req_mux_%02d", idx)
			c, _, err := websocket.Dial(ctx, execURL, nil)
			if err != nil {
				errCh <- err
				return
			}
			defer c.CloseNow()

			openBytes, _ := v1.EncodeJSONFrame(v1.FrameExecOpen, 1, v1.FlagNone, v1.ExecOpenPayload{
				AgentID:   "build-mux-01",
				RequestID: reqID,
				Argv:      []string{"echo", reqID},
			})
			if err := c.Write(ctx, websocket.MessageBinary, openBytes); err != nil {
				errCh <- err
				return
			}

			var out bytes.Buffer
			for {
				_, raw, err := c.Read(ctx)
				if err != nil {
					errCh <- fmt.Errorf("%s read: %w", reqID, err)
					return
				}
				f, err := v1.DecodeFrame(raw)
				if err != nil {
					errCh <- err
					return
				}
				if f.Type == v1.FrameStdoutData {
					out.Write(f.Payload)
				}
				if f.Type == v1.FrameExecExit {
					break
				}
			}
			want := "echo:" + reqID
			if out.String() != want {
				errCh <- fmt.Errorf("stream %s mismatch: want=%q got=%q", reqID, want, out.String())
			}
		}(i)
	}
	wg.Wait()
	close(errCh)
	for err := range errCh {
		t.Fatalf("concurrent exec failed: %v", err)
	}

	// Verify caller abrupt disconnect triggers STREAM_RESET to agent.
	hangConn, _, err := websocket.Dial(ctx, execURL, nil)
	if err != nil {
		t.Fatalf("dial hang caller: %v", err)
	}
	hangOpen, _ := v1.EncodeJSONFrame(v1.FrameExecOpen, 1, v1.FlagNone, v1.ExecOpenPayload{
		AgentID:   "build-mux-01",
		RequestID: "req_hang",
		Argv:      []string{"hang"},
	})
	_ = hangConn.Write(ctx, websocket.MessageBinary, hangOpen)
	// Wait for EXEC_STARTED before abruptly closing caller.
	_, _, err = hangConn.Read(ctx)
	if err != nil {
		t.Fatalf("read hang started: %v", err)
	}
	hangConn.CloseNow()

	select {
	case <-resetObserved:
	case <-time.After(3 * time.Second):
		t.Fatal("expected STREAM_RESET to be sent to agent on caller disconnect")
	}

	deadline := time.Now().Add(2 * time.Second)
	for time.Now().Before(deadline) {
		if sess := srv.Registry().Get("build-mux-01"); sess != nil && sess.ActiveStreams() == 0 {
			break
		}
		time.Sleep(10 * time.Millisecond)
	}
	if sess := srv.Registry().Get("build-mux-01"); sess.ActiveStreams() != 0 {
		t.Fatalf("expected 0 active streams after cleanup, got %d", sess.ActiveStreams())
	}
}

func TestListenAndServeEphemeralPortLogsActualAddress(t *testing.T) {
	var logBuf lockedBuffer
	prevLogger := slog.Default()
	slog.SetDefault(slog.New(slog.NewTextHandler(&logBuf, &slog.HandlerOptions{Level: slog.LevelInfo})))
	t.Cleanup(func() { slog.SetDefault(prevLogger) })

	store, err := config.NewMemoryAgentStore()
	if err != nil {
		t.Fatalf("NewMemoryAgentStore: %v", err)
	}
	cfg := config.Default()
	cfg.ListenAddr = "127.0.0.1:0"
	cfg.AllowInsecureHTTP = true

	srv, err := server.New(cfg, store, "0.1.0-ephemeral")
	if err != nil {
		t.Fatalf("server.New: %v", err)
	}

	ctx, cancel := context.WithCancel(context.Background())
	readyCh := make(chan string, 1)
	doneCh := make(chan error, 1)
	go func() {
		doneCh <- srv.ListenAndServeWithReady(ctx, func(addr string) {
			readyCh <- addr
		})
	}()

	var actualAddr string
	select {
	case actualAddr = <-readyCh:
	case <-time.After(3 * time.Second):
		cancel()
		t.Fatal("timed out waiting for ephemeral listener")
	}

	if strings.HasSuffix(actualAddr, ":0") {
		cancel()
		t.Fatalf("expected non-zero actual port, got %q", actualAddr)
	}
	if !strings.Contains(logBuf.String(), actualAddr) {
		cancel()
		t.Fatalf("expected startup slog to include actual address %q, logs=%s", actualAddr, logBuf.String())
	}

	resp, err := http.Get("http://" + actualAddr + "/healthz")
	if err != nil {
		cancel()
		t.Fatalf("GET ephemeral /healthz: %v", err)
	}
	resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		cancel()
		t.Fatalf("expected 200 on ephemeral /healthz, got %d", resp.StatusCode)
	}

	cancel()
	if err := <-doneCh; err != nil {
		t.Fatalf("ListenAndServeWithReady shutdown error: %v", err)
	}
}
