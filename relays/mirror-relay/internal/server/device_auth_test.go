package server_test

import (
	"bytes"
	"context"
	"log/slog"
	"strings"
	"sync"
	"testing"
	"time"

	"github.com/coder/websocket"

	v1 "github.com/leoninew/dotrack-mirror/relays/mirror-relay/protocol/v1"
)

type syncLogBuffer struct {
	mu  sync.Mutex
	buf bytes.Buffer
}

func (b *syncLogBuffer) Write(p []byte) (int, error) {
	b.mu.Lock()
	defer b.mu.Unlock()
	return b.buf.Write(p)
}

func (b *syncLogBuffer) String() string {
	b.mu.Lock()
	defer b.mu.Unlock()
	return b.buf.String()
}

func TestGrantRevokedTerminatesMatchingStreamsAndAcksWithoutAffectingOtherGrants(t *testing.T) {
	var logBuf syncLogBuffer
	prevLogger := slog.Default()
	slog.SetDefault(slog.New(slog.NewTextHandler(&logBuf, &slog.HandlerOptions{Level: slog.LevelDebug})))
	defer slog.SetDefault(prevLogger)

	const (
		agentID         = "build-revoke-01"
		agentSecret     = "sec_revoke_agent_secret_123456"
		deviceAuthToken = "mdt_sensitive_exec_token_never_log_777"
	)

	srv, _, ts := newTestRelay(t, nil, map[string]string{
		agentID: agentSecret,
	})

	agentConn, _ := connectMockAgent(t, ts, v1.AuthHelloPayload{
		AgentID:         agentID,
		AgentSecret:     agentSecret,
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

	startedStreamIDs := make(chan struct {
		reqID    string
		streamID uint32
	}, 3)
	ackCh := make(chan v1.GrantRevokedAckPayload, 1)

	// Mock agent binds grt_target_01 to req_target_1 & req_target_2, and grt_other_02 to req_other_3.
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
				grantID := "grt_target_01"
				if openReq.RequestID == "req_other_3" {
					grantID = "grt_other_02"
				}
				started, _ := v1.EncodeJSONFrame(v1.FrameExecStarted, f.StreamID, v1.FlagNone, v1.ExecStartedPayload{
					RequestID: openReq.RequestID,
					PID:       500 + int(f.StreamID),
					StartedAt: "2026-12-17T06:00:00Z",
					GrantID:   grantID,
				})
				writeAgent(started)
				startedStreamIDs <- struct {
					reqID    string
					streamID uint32
				}{reqID: openReq.RequestID, streamID: f.StreamID}
			case v1.FrameGrantRevokedAck:
				ack, err := v1.DecodeJSONPayload[v1.GrantRevokedAckPayload](f)
				if err == nil {
					ackCh <- ack
				}
			}
		}
	}()

	openCaller := func(reqID string) *websocket.Conn {
		execURL := "ws" + strings.TrimPrefix(ts.URL, "http") + "/exec/v1?agent=" + agentID
		c, _, err := websocket.Dial(ctx, execURL, nil)
		if err != nil {
			t.Fatalf("dial /exec/v1 (%s): %v", reqID, err)
		}
		openBytes, _ := v1.EncodeJSONFrame(v1.FrameExecOpen, 1, v1.FlagNone, v1.ExecOpenPayload{
			AgentID:         agentID,
			RequestID:       reqID,
			ClientDeviceID:  "dev-9f8e7d6c5b4a3210",
			DeviceAuthToken: deviceAuthToken,
			Argv:            []string{"sleep", "60"},
		})
		if err := c.Write(ctx, websocket.MessageBinary, openBytes); err != nil {
			t.Fatalf("write EXEC_OPEN (%s): %v", reqID, err)
		}
		// Wait until caller receives EXEC_STARTED so GrantID is bound on StreamHandle.
		_, rawStarted, err := c.Read(ctx)
		if err != nil {
			t.Fatalf("read EXEC_STARTED (%s): %v", reqID, err)
		}
		f, err := v1.DecodeFrame(rawStarted)
		if err != nil || f.Type != v1.FrameExecStarted {
			t.Fatalf("expected EXEC_STARTED (%s), got %+v err=%v", reqID, f, err)
		}
		return c
	}

	c1 := openCaller("req_target_1")
	defer c1.CloseNow()
	c2 := openCaller("req_target_2")
	defer c2.CloseNow()
	c3 := openCaller("req_other_3")
	defer c3.CloseNow()

	var otherStreamID uint32
	for i := 0; i < 3; i++ {
		item := <-startedStreamIDs
		if item.reqID == "req_other_3" {
			otherStreamID = item.streamID
		}
	}

	// Agent sends GRANT_REVOKED for grt_target_01.
	revokeBytes, _ := v1.EncodeJSONFrame(v1.FrameGrantRevoked, 0, v1.FlagFin, v1.GrantRevokedPayload{
		GrantID:        "grt_target_01",
		ClientDeviceID: "dev-9f8e7d6c5b4a3210",
	})
	writeAgent(revokeBytes)

	// Agent must receive GRANT_REVOKED_ACK with closedStreams == 2.
	select {
	case ack := <-ackCh:
		if ack.GrantID != "grt_target_01" || ack.ClosedStreams != 2 {
			t.Fatalf("unexpected GRANT_REVOKED_ACK: %+v", ack)
		}
	case <-time.After(3 * time.Second):
		t.Fatal("timed out waiting for GRANT_REVOKED_ACK")
	}

	// Callers c1 and c2 must both immediately receive STREAM_RESET(device_revoked).
	for idx, c := range []*websocket.Conn{c1, c2} {
		_, rawReset, err := c.Read(ctx)
		if err != nil {
			t.Fatalf("caller %d read reset: %v", idx+1, err)
		}
		f, err := v1.DecodeFrame(rawReset)
		if err != nil || f.Type != v1.FrameStreamReset {
			t.Fatalf("caller %d expected STREAM_RESET, got %+v err=%v", idx+1, f, err)
		}
		resetPayload, err := v1.DecodeJSONPayload[v1.StreamResetPayload](f)
		if err != nil || resetPayload.Code != string(v1.CodeDeviceRevoked) {
			t.Fatalf("caller %d expected device_revoked, got %+v err=%v", idx+1, resetPayload, err)
		}
	}

	// Caller c3 (grt_other_02) must still work uninterrupted!
	outBytes, _ := v1.EncodeFrame(v1.FrameStdoutData, otherStreamID, v1.FlagBinary|v1.FlagFin, []byte("still-alive\n"))
	exitBytes, _ := v1.EncodeJSONFrame(v1.FrameExecExit, otherStreamID, v1.FlagFin, v1.ExecExitPayload{
		RequestID: "req_other_3",
		ExitCode:  0,
	})
	writeAgent(outBytes)
	writeAgent(exitBytes)

	_, rawOut, err := c3.Read(ctx)
	if err != nil {
		t.Fatalf("c3 read stdout: %v", err)
	}
	fOut, err := v1.DecodeFrame(rawOut)
	if err != nil || fOut.Type != v1.FrameStdoutData || string(fOut.Payload) != "still-alive\n" {
		t.Fatalf("c3 unexpected stdout: %+v err=%v", fOut, err)
	}
	_, rawExit, err := c3.Read(ctx)
	if err != nil {
		t.Fatalf("c3 read exit: %v", err)
	}
	fExit, err := v1.DecodeFrame(rawExit)
	if err != nil || fExit.Type != v1.FrameExecExit {
		t.Fatalf("c3 expected EXEC_EXIT, got %+v err=%v", fExit, err)
	}

	// All streams must clean up to 0.
	deadline := time.Now().Add(2 * time.Second)
	for time.Now().Before(deadline) {
		if sess := srv.Registry().Get(agentID); sess != nil && sess.ActiveStreams() == 0 {
			break
		}
		time.Sleep(10 * time.Millisecond)
	}
	if sess := srv.Registry().Get(agentID); sess.ActiveStreams() != 0 {
		t.Fatalf("expected 0 active streams after completion, got %d", sess.ActiveStreams())
	}

	// Ensure deviceAuthToken was never logged.
	if strings.Contains(logBuf.String(), deviceAuthToken) {
		t.Fatalf("deviceAuthToken leaked into relay logs: %s", logBuf.String())
	}
}
