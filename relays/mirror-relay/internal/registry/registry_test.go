package registry

import (
	"bytes"
	"context"
	"errors"
	"fmt"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync"
	"testing"
	"time"

	"github.com/coder/websocket"

	"github.com/leoninew/dotrack-mirror/relays/mirror-relay/internal/config"
	v1 "github.com/leoninew/dotrack-mirror/relays/mirror-relay/protocol/v1"
)

func dialTestTunnel(t *testing.T, ts *httptest.Server, hello v1.AuthHelloPayload) (*websocket.Conn, v1.Frame) {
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
		t.Fatalf("read auth response: %v", err)
	}
	if mt != websocket.MessageBinary {
		t.Fatalf("expected binary auth response, got %v", mt)
	}
	frame, err := v1.DecodeFrame(raw)
	if err != nil {
		t.Fatalf("decode auth response: %v", err)
	}
	return conn, frame
}

func TestRegistryAuthAndGenerationReplacement(t *testing.T) {
	store, err := config.NewMemoryAgentStore(map[string]string{
		"agent-alpha": "sec_alpha_valid_secret_012345",
	})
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

	// Invalid agentId rejected with AUTH_ERROR + 4401.
	badIDConn, badIDFrame := dialTestTunnel(t, ts, v1.AuthHelloPayload{
		AgentID:     "-bad",
		AgentSecret: "sec_alpha_valid_secret_012345",
	})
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

	// Wrong secret rejected with AUTH_ERROR + 4401.
	badSecConn, badSecFrame := dialTestTunnel(t, ts, v1.AuthHelloPayload{
		AgentID:     "agent-alpha",
		AgentSecret: "wrong_secret_value_123456",
	})
	if badSecFrame.Type != v1.FrameAuthError {
		t.Fatalf("expected AUTH_ERROR for wrong secret, got %d", badSecFrame.Type)
	}
	_, _, readErr = badSecConn.Read(context.Background())
	if websocket.CloseStatus(readErr) != websocket.StatusCode(4401) {
		t.Fatalf("expected WS close status 4401, got %v (err=%v)", websocket.CloseStatus(readErr), readErr)
	}

	// Generation 1 connects.
	conn1, okFrame1 := dialTestTunnel(t, ts, v1.AuthHelloPayload{
		AgentID:         "agent-alpha",
		AgentSecret:     "sec_alpha_valid_secret_012345",
		OS:              "linux",
		Arch:            "amd64",
		Hostname:        "host-1",
		WorkDir:         "/work",
		AgentVersion:    "0.1.0",
		ProtocolVersion: 1,
	})
	defer conn1.CloseNow()
	if okFrame1.Type != v1.FrameAuthOK {
		t.Fatalf("expected AUTH_OK, got %d", okFrame1.Type)
	}
	ok1, err := v1.DecodeJSONPayload[v1.AuthOKPayload](okFrame1)
	if err != nil {
		t.Fatalf("decode AUTH_OK: %v", err)
	}
	if ok1.Generation != 1 || ok1.AgentID != "agent-alpha" || ok1.StreamWindowBytes != v1.StreamWindowBytes || ok1.MaxChunkBytes != v1.MaxChunkBytes {
		t.Fatalf("unexpected AUTH_OK payload: %+v", ok1)
	}

	sess1 := reg.Get("agent-alpha")
	if sess1 == nil || sess1.Generation != 1 {
		t.Fatalf("expected generation 1 session, got %+v", sess1)
	}
	stream1, err := sess1.OpenStream()
	if err != nil {
		t.Fatalf("OpenStream: %v", err)
	}

	// Generation 2 replaces generation 1 atomically and closes old conn with 4001.
	conn2, okFrame2 := dialTestTunnel(t, ts, v1.AuthHelloPayload{
		AgentID:         "agent-alpha",
		AgentSecret:     "sec_alpha_valid_secret_012345",
		OS:              "linux",
		Arch:            "amd64",
		ProtocolVersion: 1,
	})
	defer conn2.CloseNow()
	ok2, err := v1.DecodeJSONPayload[v1.AuthOKPayload](okFrame2)
	if err != nil || ok2.Generation != 2 {
		t.Fatalf("expected generation 2 AUTH_OK, got %+v err=%v", ok2, err)
	}

	// Old connection must close with 4001.
	readCtx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
	defer cancel()
	_, _, oldErr := conn1.Read(readCtx)
	if websocket.CloseStatus(oldErr) != websocket.StatusCode(4001) {
		t.Fatalf("expected superseded connection close status 4001, got %v (err=%v)", websocket.CloseStatus(oldErr), oldErr)
	}

	// Active stream on old session must receive tunnel_disconnected reset.
	msg, err := stream1.Next(readCtx)
	if err != nil {
		t.Fatalf("expected reset message on old stream, got err=%v", err)
	}
	if msg.Type != v1.FrameStreamReset || msg.Reset == nil || msg.Reset.Code != string(v1.CodeTunnelDisconnected) {
		t.Fatalf("expected tunnel_disconnected reset, got %+v", msg)
	}

	if curr := reg.Get("agent-alpha"); curr == nil || curr.Generation != 2 {
		t.Fatalf("expected generation 2 active, got %+v", curr)
	}
}

func TestControlFramesPreemptDataFrames(t *testing.T) {
	store, err := config.NewMemoryAgentStore(map[string]string{
		"agent-prio": "sec_prio_valid_secret_0123456",
	})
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

	conn, frame := dialTestTunnel(t, ts, v1.AuthHelloPayload{
		AgentID:     "agent-prio",
		AgentSecret: "sec_prio_valid_secret_0123456",
	})
	defer conn.CloseNow()
	if frame.Type != v1.FrameAuthOK {
		t.Fatalf("expected AUTH_OK, got %d", frame.Type)
	}

	sess := reg.Get("agent-prio")
	if sess == nil {
		t.Fatal("session missing")
	}

	// Flood dataCh while reader is paused, then enqueue control frames.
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

	// Read frames and confirm both control frames arrive well before all 60 data frames.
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
	store, err := config.NewMemoryAgentStore(map[string]string{
		"agent-silent": "sec_silent_valid_secret_12345",
		"agent-alive":  "sec_alive_valid_secret_123456",
	})
	if err != nil {
		t.Fatalf("NewMemoryAgentStore: %v", err)
	}
	reg := NewRegistry(store, RegistryConfig{
		HeartbeatInterval: 40 * time.Millisecond,
		HeartbeatTimeout:  60 * time.Millisecond,
	})
	defer reg.CloseAll()

	ts := httptest.NewServer(http.HandlerFunc(reg.HandleTunnel))
	defer ts.Close()

	// Silent agent ignores PING and must be evicted quickly.
	silentConn, _ := dialTestTunnel(t, ts, v1.AuthHelloPayload{
		AgentID:     "agent-silent",
		AgentSecret: "sec_silent_valid_secret_12345",
	})
	defer silentConn.CloseNow()

	// Alive agent echoes PONG and stays online across multiple heartbeat intervals.
	aliveConn, _ := dialTestTunnel(t, ts, v1.AuthHelloPayload{
		AgentID:     "agent-alive",
		AgentSecret: "sec_alive_valid_secret_123456",
	})
	defer aliveConn.CloseNow()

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

	// Alive agent should remain connected well past timeout.
	time.Sleep(150 * time.Millisecond)
	if reg.Get("agent-alive") == nil {
		t.Fatal("expected alive agent to stay online while answering heartbeats")
	}
	aliveConn.Close(websocket.StatusNormalClosure, "bye")
	<-aliveDone
}

func TestStreamInboxOverflowAndMaxStreams(t *testing.T) {
	store, err := config.NewMemoryAgentStore(map[string]string{
		"agent-ovf": "sec_overflow_valid_secret_123",
	})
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

	conn, _ := dialTestTunnel(t, ts, v1.AuthHelloPayload{
		AgentID:     "agent-ovf",
		AgentSecret: "sec_overflow_valid_secret_123",
	})
	defer conn.CloseNow()

	sess := reg.Get("agent-ovf")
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

	// Flood s1 from agent side beyond MaxStreamInbox=4 without caller reading.
	ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
	defer cancel()
	for i := 0; i < 10; i++ {
		chunk, _ := v1.EncodeFrame(v1.FrameStdoutData, s1.ID, v1.FlagBinary, []byte(fmt.Sprintf("chunk-%d", i)))
		if err := conn.Write(ctx, websocket.MessageBinary, chunk); err != nil {
			t.Fatalf("write chunk %d: %v", i, err)
		}
	}

	// Agent must receive STREAM_RESET(stream_overflow).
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

	// Caller reading s1 must observe stream_overflow reset.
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
	store, err := config.NewMemoryAgentStore(map[string]string{
		"agent-probe": "sec_probe_valid_secret_123456",
	})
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

	conn, _ := dialTestTunnel(t, ts, v1.AuthHelloPayload{
		AgentID:     "agent-probe",
		AgentSecret: "sec_probe_valid_secret_123456",
	})
	defer conn.CloseNow()

	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	// Echo all PING payloads back as PONG.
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

	sess := reg.Get("agent-probe")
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
