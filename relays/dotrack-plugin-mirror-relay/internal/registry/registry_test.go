package registry

import (
	"bytes"
	"context"
	"crypto/ed25519"
	"encoding/base64"
	"errors"
	"fmt"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync"
	"testing"
	"time"

	"github.com/coder/websocket"

	"github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/internal/config"
	v1 "github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/protocol/v1"
)

type testIdentity struct {
	AgentID     string
	DeviceID    string
	Priv        ed25519.PrivateKey
	PublicKey   string
	Fingerprint string
}

func makeTestIdentity(agentID, deviceID string, seedByte byte) testIdentity {
	seed := bytes.Repeat([]byte{seedByte}, ed25519.SeedSize)
	priv := ed25519.NewKeyFromSeed(seed)
	pub := priv.Public().(ed25519.PublicKey)
	return testIdentity{
		AgentID:     agentID,
		DeviceID:    deviceID,
		Priv:        priv,
		PublicKey:   base64.RawURLEncoding.EncodeToString(pub),
		Fingerprint: v1.PublicKeyFingerprint(pub),
	}
}

func (id testIdentity) record() config.AgentRecord {
	return config.AgentRecord{
		AgentID:      id.AgentID,
		DeviceID:     id.DeviceID,
		KeyAlgorithm: v1.KeyAlgorithmEd25519,
		PublicKey:    id.PublicKey,
		Fingerprint:  id.Fingerprint,
	}
}

func (id testIdentity) hello() v1.AuthHelloPayload {
	return v1.AuthHelloPayload{
		AgentID:         id.AgentID,
		DeviceID:        id.DeviceID,
		KeyAlgorithm:    v1.KeyAlgorithmEd25519,
		PublicKey:       id.PublicKey,
		OS:              "linux",
		Arch:            "amd64",
		Hostname:        "host-1",
		WorkDir:         "/work",
		AgentVersion:    "0.4.0",
		ProtocolVersion: 1,
	}
}

// dialTestTunnelRaw sends AUTH_HELLO and returns the first server response frame
// (either AUTH_CHALLENGE or AUTH_ERROR).
func dialTestTunnelRaw(t *testing.T, ts *httptest.Server, hello v1.AuthHelloPayload) (*websocket.Conn, v1.Frame) {
	t.Helper()
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	wsURL := "ws" + strings.TrimPrefix(ts.URL, "http") + "/tunnel/v1"
	conn, _, err := websocket.Dial(ctx, wsURL, nil)
	if err != nil {
		t.Fatalf("dial tunnel: %v", err)
	}
	conn.SetReadLimit(v1.MaxWSMessageSize)

	helloBytes, err := v1.EncodeJSONFrame(v1.FrameAuthHello, 0, v1.FlagFin, hello)
	if err != nil {
		t.Fatalf("encode AUTH_HELLO: %v", err)
	}
	if err := conn.Write(ctx, websocket.MessageBinary, helloBytes); err != nil {
		t.Fatalf("write AUTH_HELLO: %v", err)
	}

	mt, raw, err := conn.Read(ctx)
	if err != nil {
		t.Fatalf("read handshake frame: %v", err)
	}
	if mt != websocket.MessageBinary {
		t.Fatalf("expected binary handshake frame, got %v", mt)
	}
	frame, err := v1.DecodeFrame(raw)
	if err != nil {
		t.Fatalf("decode handshake frame: %v", err)
	}
	return conn, frame
}

// dialTestTunnel performs the complete 3-step Ed25519 handshake:
// AUTH_HELLO -> AUTH_CHALLENGE -> AUTH_RESPONSE -> AUTH_OK (or AUTH_ERROR).
func dialTestTunnel(t *testing.T, ts *httptest.Server, hello v1.AuthHelloPayload, priv ed25519.PrivateKey) (*websocket.Conn, v1.Frame) {
	t.Helper()
	conn, firstFrame := dialTestTunnelRaw(t, ts, hello)
	if firstFrame.Type != v1.FrameAuthChallenge {
		return conn, firstFrame
	}

	chal, err := v1.DecodeJSONPayload[v1.AuthChallengePayload](firstFrame)
	if err != nil {
		t.Fatalf("decode AUTH_CHALLENGE: %v", err)
	}
	if !strings.HasPrefix(chal.ChallengeID, "tchl_") || len(chal.Nonce) < 32 || chal.ExpiresAt == "" {
		t.Fatalf("invalid AUTH_CHALLENGE payload: %+v", chal)
	}

	canonical := v1.BuildTunnelAuthMessage(hello.AgentID, hello.DeviceID, hello.PublicKey, chal.ChallengeID, chal.Nonce)
	sig := base64.RawURLEncoding.EncodeToString(ed25519.Sign(priv, []byte(canonical)))

	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()
	respBytes, err := v1.EncodeJSONFrame(v1.FrameAuthResponse, 0, v1.FlagFin, v1.AuthResponsePayload{
		ChallengeID: chal.ChallengeID,
		Signature:   sig,
	})
	if err != nil {
		t.Fatalf("encode AUTH_RESPONSE: %v", err)
	}
	if err := conn.Write(ctx, websocket.MessageBinary, respBytes); err != nil {
		t.Fatalf("write AUTH_RESPONSE: %v", err)
	}

	mt, raw, err := conn.Read(ctx)
	if err != nil {
		t.Fatalf("read final auth response: %v", err)
	}
	if mt != websocket.MessageBinary {
		t.Fatalf("expected binary auth response, got %v", mt)
	}
	frame, err := v1.DecodeFrame(raw)
	if err != nil {
		t.Fatalf("decode final auth response: %v", err)
	}
	return conn, frame
}

func TestRegistryEd25519AuthChallengeAndGenerationReplacement(t *testing.T) {
	alpha := makeTestIdentity("agent-alpha", "dev-alpha00000001", 0x11)
	rogue := makeTestIdentity("agent-alpha", "dev-rogue00000002", 0x22)

	store, err := config.NewMemoryAgentStore(alpha.record())
	if err != nil {
		t.Fatalf("NewMemoryAgentStore: %v", err)
	}

	reg := NewRegistry(store, RegistryConfig{
		HeartbeatInterval:    5 * time.Second,
		HeartbeatTimeout:     2 * time.Second,
		MaxConcurrentStreams: 4,
		StreamWindowBytes:    v1.StreamWindowBytes,
		AutoRegister:         false,
	})
	defer reg.CloseAll()

	ts := httptest.NewServer(http.HandlerFunc(reg.HandleTunnel))
	defer ts.Close()

	// Invalid agentId rejected before challenge with AUTH_ERROR + 4401.
	badIDHello := alpha.hello()
	badIDHello.AgentID = "-bad"
	badIDConn, badIDFrame := dialTestTunnelRaw(t, ts, badIDHello)
	if badIDFrame.Type != v1.FrameAuthError {
		t.Fatalf("expected AUTH_ERROR for invalid id, got %d", badIDFrame.Type)
	}
	authErr, err := v1.DecodeJSONPayload[v1.AuthErrorPayload](badIDFrame)
	if err != nil || authErr.Code != string(v1.CodeInvalidAgentID) {
		t.Fatalf("unexpected auth error payload: %+v err=%v", authErr, err)
	}
	_, _, readErr := badIDConn.Read(context.Background())
	if websocket.CloseStatus(readErr) != websocket.StatusCode(4401) {
		t.Fatalf("expected WS close status 4401, got %v (err=%v)", websocket.CloseStatus(readErr), readErr)
	}

	// Rogue key claiming existing agentId rejected at PreCheckKey before challenge.
	rogueConn, rogueFrame := dialTestTunnelRaw(t, ts, rogue.hello())
	if rogueFrame.Type != v1.FrameAuthError {
		t.Fatalf("expected AUTH_ERROR for mismatched key, got %d", rogueFrame.Type)
	}
	_, _, readErr = rogueConn.Read(context.Background())
	if websocket.CloseStatus(readErr) != websocket.StatusCode(4401) {
		t.Fatalf("expected WS close status 4401, got %v (err=%v)", websocket.CloseStatus(readErr), readErr)
	}

	// Wrong private key signing AUTH_CHALLENGE rejected with AUTH_ERROR + 4401.
	badSigConn, badSigFrame := dialTestTunnel(t, ts, alpha.hello(), rogue.Priv)
	if badSigFrame.Type != v1.FrameAuthError {
		t.Fatalf("expected AUTH_ERROR for bad signature, got %d", badSigFrame.Type)
	}
	_, _, readErr = badSigConn.Read(context.Background())
	if websocket.CloseStatus(readErr) != websocket.StatusCode(4401) {
		t.Fatalf("expected WS close status 4401, got %v (err=%v)", websocket.CloseStatus(readErr), readErr)
	}

	// Mismatched challengeId rejected with AUTH_ERROR + 4401.
	badChalConn, chalFrame := dialTestTunnelRaw(t, ts, alpha.hello())
	if chalFrame.Type != v1.FrameAuthChallenge {
		t.Fatalf("expected AUTH_CHALLENGE, got %d", chalFrame.Type)
	}
	chal, _ := v1.DecodeJSONPayload[v1.AuthChallengePayload](chalFrame)
	canonical := v1.BuildTunnelAuthMessage(alpha.AgentID, alpha.DeviceID, alpha.PublicKey, chal.ChallengeID, chal.Nonce)
	sig := base64.RawURLEncoding.EncodeToString(ed25519.Sign(alpha.Priv, []byte(canonical)))
	badRespBytes, _ := v1.EncodeJSONFrame(v1.FrameAuthResponse, 0, v1.FlagFin, v1.AuthResponsePayload{
		ChallengeID: "tchl_wrongchallengeid00000000",
		Signature:   sig,
	})
	_ = badChalConn.Write(context.Background(), websocket.MessageBinary, badRespBytes)
	_, rawBadChalResp, err := badChalConn.Read(context.Background())
	if err != nil {
		t.Fatalf("read bad challengeId resp: %v", err)
	}
	if f, err := v1.DecodeFrame(rawBadChalResp); err != nil || f.Type != v1.FrameAuthError {
		t.Fatalf("expected AUTH_ERROR for mismatched challengeId, got %+v err=%v", f, err)
	}
	_, _, readErr = badChalConn.Read(context.Background())
	if websocket.CloseStatus(readErr) != websocket.StatusCode(4401) {
		t.Fatalf("expected WS close status 4401, got %v (err=%v)", websocket.CloseStatus(readErr), readErr)
	}

	// Generation 1 connects with valid Ed25519 challenge-signature handshake.
	conn1, okFrame1 := dialTestTunnel(t, ts, alpha.hello(), alpha.Priv)
	defer conn1.CloseNow()
	if okFrame1.Type != v1.FrameAuthOK {
		t.Fatalf("expected AUTH_OK, got %d", okFrame1.Type)
	}
	ok1, err := v1.DecodeJSONPayload[v1.AuthOKPayload](okFrame1)
	if err != nil {
		t.Fatalf("decode AUTH_OK: %v", err)
	}
	if ok1.Generation != 1 || ok1.AgentID != alpha.AgentID ||
		ok1.DeviceID != alpha.DeviceID || ok1.Fingerprint != alpha.Fingerprint ||
		ok1.StreamWindowBytes != v1.StreamWindowBytes || ok1.MaxChunkBytes != v1.MaxChunkBytes {
		t.Fatalf("unexpected AUTH_OK payload: %+v", ok1)
	}

	sess1 := reg.Get(alpha.AgentID)
	if sess1 == nil || sess1.Generation != 1 || sess1.DeviceID != alpha.DeviceID || sess1.PublicKey != alpha.PublicKey || sess1.Fingerprint != alpha.Fingerprint {
		t.Fatalf("unexpected generation 1 session: %+v", sess1)
	}
	snap1 := sess1.Snapshot()
	if snap1.DeviceID != alpha.DeviceID || snap1.PublicKey != alpha.PublicKey || snap1.Fingerprint != alpha.Fingerprint {
		t.Fatalf("unexpected generation 1 snapshot: %+v", snap1)
	}
	stream1, err := sess1.OpenStream()
	if err != nil {
		t.Fatalf("OpenStream: %v", err)
	}

	// Generation 2 replaces generation 1 atomically and closes old conn with 4001.
	conn2, okFrame2 := dialTestTunnel(t, ts, alpha.hello(), alpha.Priv)
	defer conn2.CloseNow()
	ok2, err := v1.DecodeJSONPayload[v1.AuthOKPayload](okFrame2)
	if err != nil || ok2.Generation != 2 || ok2.DeviceID != alpha.DeviceID || ok2.Fingerprint != alpha.Fingerprint {
		t.Fatalf("expected generation 2 AUTH_OK, got %+v err=%v", ok2, err)
	}

	readCtx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
	defer cancel()
	_, _, oldErr := conn1.Read(readCtx)
	if websocket.CloseStatus(oldErr) != websocket.StatusCode(4001) {
		t.Fatalf("expected superseded connection close status 4001, got %v (err=%v)", websocket.CloseStatus(oldErr), oldErr)
	}

	msg, err := stream1.Next(readCtx)
	if err != nil {
		t.Fatalf("expected reset message on old stream, got err=%v", err)
	}
	if msg.Type != v1.FrameStreamReset || msg.Reset == nil || msg.Reset.Code != string(v1.CodeTunnelDisconnected) {
		t.Fatalf("expected tunnel_disconnected reset, got %+v", msg)
	}

	if curr := reg.Get(alpha.AgentID); curr == nil || curr.Generation != 2 {
		t.Fatalf("expected generation 2 active, got %+v", curr)
	}
}

func TestRegistryTOFUAndAntiHijack(t *testing.T) {
	store, err := config.NewMemoryAgentStore()
	if err != nil {
		t.Fatalf("NewMemoryAgentStore: %v", err)
	}

	reg := NewRegistry(store, RegistryConfig{
		HeartbeatInterval: 10 * time.Second,
		HeartbeatTimeout:  2 * time.Second,
		AutoRegister:      true,
		MaxAgents:         10,
	})
	defer reg.CloseAll()

	ts := httptest.NewServer(http.HandlerFunc(reg.HandleTunnel))
	defer ts.Close()

	first := makeTestIdentity("edge-node-01", "dev-edge000000001", 0x51)
	hijacker := makeTestIdentity("edge-node-01", "dev-hijack0000002", 0x52)

	// First connect succeeds via TOFU and binds public key.
	conn1, okFrame := dialTestTunnel(t, ts, first.hello(), first.Priv)
	defer conn1.CloseNow()
	if okFrame.Type != v1.FrameAuthOK {
		t.Fatalf("expected TOFU AUTH_OK, got %d", okFrame.Type)
	}

	// Second device with different key attempting to hijack same agentId must be rejected!
	hiConn, hiFrame := dialTestTunnel(t, ts, hijacker.hello(), hijacker.Priv)
	defer hiConn.CloseNow()
	if hiFrame.Type != v1.FrameAuthError {
		t.Fatalf("expected AUTH_ERROR for hijack attempt, got %d", hiFrame.Type)
	}
	if curr := reg.Get("edge-node-01"); curr == nil || curr.DeviceID != first.DeviceID || curr.Generation != 1 {
		t.Fatalf("original session must stay intact after failed hijack: %+v", curr)
	}
}

func TestControlFramesPreemptDataFrames(t *testing.T) {
	prio := makeTestIdentity("agent-prio", "dev-prio000000001", 0x31)
	store, err := config.NewMemoryAgentStore(prio.record())
	if err != nil {
		t.Fatalf("NewMemoryAgentStore: %v", err)
	}
	reg := NewRegistry(store, RegistryConfig{
		HeartbeatInterval: 30 * time.Second,
		HeartbeatTimeout:  5 * time.Second,
	})
	defer reg.CloseAll()

	ts := httptest.NewServer(http.HandlerFunc(reg.HandleTunnel))
	defer ts.Close()

	conn, frame := dialTestTunnel(t, ts, prio.hello(), prio.Priv)
	defer conn.CloseNow()
	if frame.Type != v1.FrameAuthOK {
		t.Fatalf("expected AUTH_OK, got %d", frame.Type)
	}

	sess := reg.Get(prio.AgentID)
	if sess == nil {
		t.Fatal("session missing")
	}

	ctx := context.Background()
	const dataCount = 60
	payload := bytes.Repeat([]byte("D"), 4096)
	for i := 0; i < dataCount; i++ {
		raw, err := v1.EncodeFrame(v1.FrameStdinData, 1, v1.FlagBinary, payload)
		if err != nil {
			t.Fatalf("encode data: %v", err)
		}
		if err := sess.SendData(ctx, raw); err != nil {
			t.Fatalf("SendData: %v", err)
		}
	}

	sigBytes, _ := v1.EncodeJSONFrame(v1.FrameExecSignal, 1, v1.FlagNone, v1.ExecSignalPayload{Signal: "SIGINT"})
	winBytes, _ := v1.EncodeJSONFrame(v1.FrameStreamWindow, 1, v1.FlagNone, v1.StreamWindowPayload{DeltaBytes: 262144})
	if err := sess.SendControl(ctx, sigBytes); err != nil {
		t.Fatalf("SendControl signal: %v", err)
	}
	if err := sess.SendControl(ctx, winBytes); err != nil {
		t.Fatalf("SendControl window: %v", err)
	}

	readCtx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()
	sigIdx, winIdx := -1, -1
	for i := 0; i < dataCount+2; i++ {
		_, raw, err := conn.Read(readCtx)
		if err != nil {
			t.Fatalf("read frame %d: %v", i, err)
		}
		f, err := v1.DecodeFrame(raw)
		if err != nil {
			t.Fatalf("decode frame %d: %v", i, err)
		}
		if f.Type == v1.FrameExecSignal {
			sigIdx = i
		}
		if f.Type == v1.FrameStreamWindow {
			winIdx = i
		}
	}
	if sigIdx < 0 || winIdx < 0 {
		t.Fatalf("did not receive control frames: sigIdx=%d winIdx=%d", sigIdx, winIdx)
	}
	if sigIdx >= dataCount-10 || winIdx >= dataCount-10 {
		t.Fatalf("expected control frames to preempt queued data frames, got sigIdx=%d winIdx=%d out of %d", sigIdx, winIdx, dataCount+2)
	}
}

func TestHeartbeatTimeoutAndKeepalive(t *testing.T) {
	silent := makeTestIdentity("agent-silent", "dev-silent0000001", 0x41)
	alive := makeTestIdentity("agent-alive", "dev-alive00000002", 0x42)

	store, err := config.NewMemoryAgentStore(silent.record(), alive.record())
	if err != nil {
		t.Fatalf("NewMemoryAgentStore: %v", err)
	}
	reg := NewRegistry(store, RegistryConfig{
		HeartbeatInterval: 40 * time.Millisecond,
		HeartbeatTimeout:  80 * time.Millisecond,
	})
	defer reg.CloseAll()

	ts := httptest.NewServer(http.HandlerFunc(reg.HandleTunnel))
	defer ts.Close()

	silentConn, frameS := dialTestTunnel(t, ts, silent.hello(), silent.Priv)
	defer silentConn.CloseNow()
	if frameS.Type != v1.FrameAuthOK {
		t.Fatalf("expected silent AUTH_OK, got %d", frameS.Type)
	}

	aliveConn, frameA := dialTestTunnel(t, ts, alive.hello(), alive.Priv)
	defer aliveConn.CloseNow()
	if frameA.Type != v1.FrameAuthOK {
		t.Fatalf("expected alive AUTH_OK, got %d", frameA.Type)
	}

	aliveDone := make(chan struct{})
	go func() {
		defer close(aliveDone)
		ctx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
		defer cancel()
		for {
			mt, raw, err := aliveConn.Read(ctx)
			if err != nil {
				return
			}
			if mt != websocket.MessageBinary {
				continue
			}
			f, err := v1.DecodeFrame(raw)
			if err == nil && f.Type == v1.FramePing {
				pong, _ := v1.EncodeFrame(v1.FramePong, 0, v1.FlagFin, f.Payload)
				_ = aliveConn.Write(ctx, websocket.MessageBinary, pong)
			}
		}
	}()

	deadline := time.Now().Add(2 * time.Second)
	for time.Now().Before(deadline) {
		if reg.Get("agent-silent") == nil {
			break
		}
		time.Sleep(15 * time.Millisecond)
	}
	if reg.Get("agent-silent") != nil {
		t.Fatal("expected silent agent to be evicted on heartbeat timeout")
	}

	time.Sleep(150 * time.Millisecond)
	if reg.Get("agent-alive") == nil {
		t.Fatal("expected alive agent to stay online while answering heartbeats")
	}
	aliveConn.Close(websocket.StatusNormalClosure, "bye")
	<-aliveDone
}

func TestStreamInboxOverflowAndMaxStreams(t *testing.T) {
	ovf := makeTestIdentity("agent-ovf", "dev-ovf0000000001", 0x61)
	store, err := config.NewMemoryAgentStore(ovf.record())
	if err != nil {
		t.Fatalf("NewMemoryAgentStore: %v", err)
	}
	reg := NewRegistry(store, RegistryConfig{
		HeartbeatInterval:    10 * time.Second,
		HeartbeatTimeout:     2 * time.Second,
		MaxConcurrentStreams: 2,
		MaxStreamInbox:       4,
	})
	defer reg.CloseAll()

	ts := httptest.NewServer(http.HandlerFunc(reg.HandleTunnel))
	defer ts.Close()

	conn, frame := dialTestTunnel(t, ts, ovf.hello(), ovf.Priv)
	defer conn.CloseNow()
	if frame.Type != v1.FrameAuthOK {
		t.Fatalf("expected AUTH_OK, got %d", frame.Type)
	}

	sess := reg.Get(ovf.AgentID)
	if sess == nil {
		t.Fatal("missing session")
	}

	s1, err := sess.OpenStream()
	if err != nil {
		t.Fatalf("OpenStream 1: %v", err)
	}
	s2, err := sess.OpenStream()
	if err != nil {
		t.Fatalf("OpenStream 2: %v", err)
	}
	if _, err := sess.OpenStream(); !errors.Is(err, ErrMaxStreamsReached) {
		t.Fatalf("expected ErrMaxStreamsReached, got %v", err)
	}
	s2.Close()

	ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
	defer cancel()
	for i := 0; i < 10; i++ {
		chunk, _ := v1.EncodeFrame(v1.FrameStdoutData, s1.ID, v1.FlagBinary, []byte(fmt.Sprintf("chunk-%d", i)))
		if err := conn.Write(ctx, websocket.MessageBinary, chunk); err != nil {
			t.Fatalf("write chunk %d: %v", i, err)
		}
	}

	_, rawReset, err := conn.Read(ctx)
	if err != nil {
		t.Fatalf("read reset on agent: %v", err)
	}
	resetFrame, err := v1.DecodeFrame(rawReset)
	if err != nil || resetFrame.Type != v1.FrameStreamReset || resetFrame.StreamID != s1.ID {
		t.Fatalf("expected STREAM_RESET for stream %d, got %+v err=%v", s1.ID, resetFrame, err)
	}
	resetPayload, err := v1.DecodeJSONPayload[v1.StreamResetPayload](resetFrame)
	if err != nil || resetPayload.Code != string(v1.CodeStreamOverflow) {
		t.Fatalf("expected stream_overflow code, got %+v err=%v", resetPayload, err)
	}

	msg, err := s1.Next(ctx)
	if err != nil {
		t.Fatalf("s1.Next: %v", err)
	}
	if msg.Type != v1.FrameStreamReset || msg.Reset == nil || msg.Reset.Code != string(v1.CodeStreamOverflow) {
		t.Fatalf("expected caller stream_overflow reset, got %+v", msg)
	}
	if sess.ActiveStreams() != 0 {
		t.Fatalf("expected 0 active streams after overflow, got %d", sess.ActiveStreams())
	}
}

func TestConcurrentProbesCorrelated(t *testing.T) {
	probe := makeTestIdentity("agent-probe", "dev-probe00000001", 0x71)
	store, err := config.NewMemoryAgentStore(probe.record())
	if err != nil {
		t.Fatalf("NewMemoryAgentStore: %v", err)
	}
	reg := NewRegistry(store, RegistryConfig{
		HeartbeatInterval: 10 * time.Second,
		HeartbeatTimeout:  2 * time.Second,
	})
	defer reg.CloseAll()

	ts := httptest.NewServer(http.HandlerFunc(reg.HandleTunnel))
	defer ts.Close()

	conn, frame := dialTestTunnel(t, ts, probe.hello(), probe.Priv)
	defer conn.CloseNow()
	if frame.Type != v1.FrameAuthOK {
		t.Fatalf("expected AUTH_OK, got %d", frame.Type)
	}

	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	go func() {
		for {
			mt, raw, err := conn.Read(ctx)
			if err != nil {
				return
			}
			if mt != websocket.MessageBinary {
				continue
			}
			f, err := v1.DecodeFrame(raw)
			if err == nil && f.Type == v1.FramePing {
				pong, _ := v1.EncodeFrame(v1.FramePong, 0, v1.FlagFin, f.Payload)
				_ = conn.Write(ctx, websocket.MessageBinary, pong)
			}
		}
	}()

	sess := reg.Get(probe.AgentID)
	var wg sync.WaitGroup
	errs := make(chan error, 10)
	for i := 0; i < 10; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			rtt, err := sess.Probe(ctx)
			if err != nil {
				errs <- err
				return
			}
			if rtt < 0 {
				errs <- fmt.Errorf("negative rtt %v", rtt)
			}
		}()
	}
	wg.Wait()
	close(errs)
	for err := range errs {
		t.Fatalf("concurrent probe error: %v", err)
	}
}

func TestHeartbeatDeferredDuringActiveInboundTraffic(t *testing.T) {
	busy := makeTestIdentity("agent-busy", "dev-busy000000001", 0x81)
	store, err := config.NewMemoryAgentStore(busy.record())
	if err != nil {
		t.Fatalf("NewMemoryAgentStore: %v", err)
	}

	const (
		hbInterval = 40 * time.Millisecond
		hbTimeout  = 80 * time.Millisecond
		pongDelay  = 145 * time.Millisecond // ~1.8 * HeartbeatTimeout
	)
	reg := NewRegistry(store, RegistryConfig{
		HeartbeatInterval: hbInterval,
		HeartbeatTimeout:  hbTimeout,
	})
	defer reg.CloseAll()

	ts := httptest.NewServer(http.HandlerFunc(reg.HandleTunnel))
	defer ts.Close()

	conn, frame := dialTestTunnel(t, ts, busy.hello(), busy.Priv)
	defer conn.CloseNow()
	if frame.Type != v1.FrameAuthOK {
		t.Fatalf("expected AUTH_OK, got %d", frame.Type)
	}

	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	var writeMu sync.Mutex
	writeFrame := func(raw []byte) error {
		writeMu.Lock()
		defer writeMu.Unlock()
		return conn.Write(ctx, websocket.MessageBinary, raw)
	}

	// Continuously send valid non-PONG inbound frames so the relay sees active traffic.
	trafficStop := make(chan struct{})
	trafficDone := make(chan struct{})
	go func() {
		defer close(trafficDone)
		winBytes, _ := v1.EncodeJSONFrame(v1.FrameStreamWindow, 1, v1.FlagNone, v1.StreamWindowPayload{DeltaBytes: 65536})
		tk := time.NewTicker(25 * time.Millisecond)
		defer tk.Stop()
		for {
			select {
			case <-trafficStop:
				return
			case <-ctx.Done():
				return
			case <-tk.C:
				if err := writeFrame(winBytes); err != nil {
					return
				}
			}
		}
	}()

	// Delay the first PONG by 1.8 * HeartbeatTimeout, then answer subsequent PINGs immediately.
	delayedPongSent := make(chan struct{})
	readerDone := make(chan struct{})
	go func() {
		defer close(readerDone)
		firstPing := true
		for {
			mt, raw, err := conn.Read(ctx)
			if err != nil {
				return
			}
			if mt != websocket.MessageBinary {
				continue
			}
			f, err := v1.DecodeFrame(raw)
			if err != nil || f.Type != v1.FramePing {
				continue
			}
			if firstPing {
				firstPing = false
				time.Sleep(pongDelay)
				pong, _ := v1.EncodeFrame(v1.FramePong, 0, v1.FlagFin, f.Payload)
				_ = writeFrame(pong)
				close(delayedPongSent)
			} else {
				pong, _ := v1.EncodeFrame(v1.FramePong, 0, v1.FlagFin, f.Payload)
				_ = writeFrame(pong)
			}
		}
	}()

	select {
	case <-delayedPongSent:
	case <-time.After(2 * time.Second):
		t.Fatal("timed out waiting for delayed PONG exchange")
	}

	// Stop synthetic non-PONG traffic and verify the tunnel stayed online and healthy.
	close(trafficStop)
	<-trafficDone

	time.Sleep(150 * time.Millisecond)
	sess := reg.Get(busy.AgentID)
	if sess == nil {
		t.Fatal("expected busy agent to survive delayed PONG during active inbound traffic")
	}
	if _, err := sess.Probe(ctx); err != nil {
		t.Fatalf("expected live tunnel probe to succeed after delayed PONG: %v", err)
	}

	_ = conn.Close(websocket.StatusNormalClosure, "bye")
	<-readerDone
}

func TestHeartbeatBoundedGraceEvictsNonPongAgent(t *testing.T) {
	broken := makeTestIdentity("agent-nopong", "dev-nopong0000001", 0x82)
	store, err := config.NewMemoryAgentStore(broken.record())
	if err != nil {
		t.Fatalf("NewMemoryAgentStore: %v", err)
	}

	const (
		hbInterval = 30 * time.Millisecond
		hbTimeout  = 60 * time.Millisecond
	)
	reg := NewRegistry(store, RegistryConfig{
		HeartbeatInterval: hbInterval,
		HeartbeatTimeout:  hbTimeout,
	})
	defer reg.CloseAll()

	ts := httptest.NewServer(http.HandlerFunc(reg.HandleTunnel))
	defer ts.Close()

	conn, frame := dialTestTunnel(t, ts, broken.hello(), broken.Priv)
	defer conn.CloseNow()
	if frame.Type != v1.FrameAuthOK {
		t.Fatalf("expected AUTH_OK, got %d", frame.Type)
	}

	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	// Continuously send valid non-PONG frames while never answering PING.
	stopTraffic := make(chan struct{})
	trafficDone := make(chan struct{})
	go func() {
		defer close(trafficDone)
		winBytes, _ := v1.EncodeJSONFrame(v1.FrameStreamWindow, 1, v1.FlagNone, v1.StreamWindowPayload{DeltaBytes: 65536})
		tk := time.NewTicker(20 * time.Millisecond)
		defer tk.Stop()
		for {
			select {
			case <-stopTraffic:
				return
			case <-ctx.Done():
				return
			case <-tk.C:
				if err := conn.Write(ctx, websocket.MessageBinary, winBytes); err != nil {
					return
				}
			}
		}
	}()

	// Drain incoming frames so TCP/WS buffers don't stall, but deliberately ignore PING.
	readerDone := make(chan struct{})
	go func() {
		defer close(readerDone)
		for {
			if _, _, err := conn.Read(ctx); err != nil {
				return
			}
		}
	}()

	// Must still be evicted deterministically once maxHeartbeatGraceDeferrals is exhausted.
	evictDeadline := time.Now().Add(2 * time.Second)
	for time.Now().Before(evictDeadline) {
		if reg.Get(broken.AgentID) == nil {
			break
		}
		time.Sleep(15 * time.Millisecond)
	}
	close(stopTraffic)
	<-trafficDone
	<-readerDone

	if reg.Get(broken.AgentID) != nil {
		t.Fatal("expected non-PONG agent to be evicted after bounded heartbeat grace deferrals")
	}
}
