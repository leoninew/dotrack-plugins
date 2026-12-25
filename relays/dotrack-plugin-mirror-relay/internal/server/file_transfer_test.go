package server_test

import (
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"log/slog"
	"strings"
	"sync"
	"testing"
	"time"

	"github.com/coder/websocket"

	"github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/internal/config"
	v1 "github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/protocol/v1"
)

func waitForTransferSlots(t testing.TB, check func() int, want int) {
	t.Helper()
	deadline := time.Now().Add(3 * time.Second)
	for time.Now().Before(deadline) {
		if check() == want {
			return
		}
		time.Sleep(15 * time.Millisecond)
	}
	t.Fatalf("timed out waiting for ActiveTransferStreams() == %d, got %d", want, check())
}

func TestFileTransferUploadMultiChunkWindowAndNoSecretLeak(t *testing.T) {
	var logBuf lockedBuffer
	prevLogger := slog.Default()
	slog.SetDefault(slog.New(slog.NewTextHandler(&logBuf, &slog.HandlerOptions{Level: slog.LevelDebug})))
	t.Cleanup(func() { slog.SetDefault(prevLogger) })

	const (
		agentID         = "file-upload-01"
		callerToken     = "caller_secret_upload_never_log_111"
		deviceAuthToken = "mdt_device_secret_upload_never_log_222"
		sensitiveMarker = "TOP_SECRET_FILE_BODY_MARKER_DO_NOT_LOG_999"
	)
	agent := makeAgentIdentity(agentID, "dev-fileup0000001", 0x61)
	srv, _, ts := newTestRelay(t, nil, agent.record())

	agentConn, _ := connectMockAgent(t, ts, agent, v1.AuthHelloPayload{ProtocolVersion: 1})
	defer agentConn.CloseNow()

	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()

	chunk1 := bytes.Repeat([]byte("A"), 128*1024)
	chunk2 := append([]byte(sensitiveMarker), bytes.Repeat([]byte("B"), 128*1024-len(sensitiveMarker))...)
	chunk3 := bytes.Repeat([]byte("C"), 4096)
	fullData := make([]byte, 0, len(chunk1)+len(chunk2)+len(chunk3))
	fullData = append(fullData, chunk1...)
	fullData = append(fullData, chunk2...)
	fullData = append(fullData, chunk3...)
	fullHash := sha256.Sum256(fullData)
	fullHex := hex.EncodeToString(fullHash[:])

	agentErrCh := make(chan error, 1)
	go func() {
		var openReq v1.FileOpenPayload
		var streamID uint32
		var received bytes.Buffer
		var clientDone v1.FileDonePayload

		for {
			_, raw, err := agentConn.Read(ctx)
			if err != nil {
				agentErrCh <- err
				return
			}
			f, err := v1.DecodeFrame(raw)
			if err != nil {
				agentErrCh <- err
				return
			}
			switch f.Type {
			case v1.FramePing:
				pong, _ := v1.EncodeFrame(v1.FramePong, 0, v1.FlagFin, f.Payload)
				_ = agentConn.Write(ctx, websocket.MessageBinary, pong)
			case v1.FrameFileOpen:
				streamID = f.StreamID
				openReq, err = v1.DecodeJSONPayload[v1.FileOpenPayload](f)
				if err != nil {
					agentErrCh <- err
					return
				}
				if openReq.CallerToken != callerToken || openReq.DeviceAuthToken != deviceAuthToken {
					t.Errorf("credentials did not pass through intact: %+v", openReq)
				}
				ready, _ := v1.EncodeJSONFrame(v1.FrameFileReady, streamID, v1.FlagNone, v1.FileReadyPayload{
					RequestID:    openReq.RequestID,
					GrantID:      "grt_upload_01",
					Direction:    v1.FileDirectionUpload,
					RemotePath:   openReq.RemotePath,
					FileSize:     openReq.FileSize,
					ChunkSize:    131072,
					WindowBytes:  524288,
					ResumeOffset: 0,
				})
				_ = agentConn.Write(ctx, websocket.MessageBinary, ready)
			case v1.FrameFileChunk:
				received.Write(f.Payload)
				// Replenish window back to caller after receiving chunk.
				win, _ := v1.EncodeJSONFrame(v1.FrameStreamWindow, streamID, v1.FlagNone, v1.StreamWindowPayload{
					DeltaBytes: len(f.Payload),
				})
				_ = agentConn.Write(ctx, websocket.MessageBinary, win)
			case v1.FrameFileDone:
				if f.Flags != v1.FlagNone {
					t.Errorf("expected caller FILE_DONE flags=0, got %#x", f.Flags)
				}
				clientDone, err = v1.DecodeJSONPayload[v1.FileDonePayload](f)
				if err != nil {
					agentErrCh <- err
					return
				}
				gotHash := sha256.Sum256(received.Bytes())
				gotHex := hex.EncodeToString(gotHash[:])
				if gotHex != clientDone.Sha256 || gotHex != fullHex {
					t.Errorf("upload sha256 mismatch: got=%s client=%s want=%s", gotHex, clientDone.Sha256, fullHex)
				}
				// Agent commits and replies FILE_DONE with FlagFin.
				commit, _ := v1.EncodeJSONFrame(v1.FrameFileDone, streamID, v1.FlagFin, v1.FileDonePayload{
					RequestID:        openReq.RequestID,
					RemotePath:       "/srv/uploads/release.bin",
					Sha256:           gotHex,
					BytesTransferred: int64(received.Len()),
					TotalBytes:       int64(received.Len()),
				})
				_ = agentConn.Write(ctx, websocket.MessageBinary, commit)
				agentErrCh <- nil
				return
			}
		}
	}()

	execURL := "ws" + strings.TrimPrefix(ts.URL, "http") + "/exec/v1?agent=" + agentID
	callerConn, _, err := websocket.Dial(ctx, execURL, nil)
	if err != nil {
		t.Fatalf("dial /exec/v1: %v", err)
	}
	defer callerConn.CloseNow()
	callerConn.SetReadLimit(v1.MaxWSMessageSize)

	openBytes, err := v1.EncodeJSONFrame(v1.FrameFileOpen, 1, v1.FlagNone, v1.FileOpenPayload{
		RequestID:       "req_file_up_01",
		AgentID:         agentID,
		Direction:       v1.FileDirectionUpload,
		RemotePath:      "/srv/uploads/release.bin",
		FileSize:        int64(len(fullData)),
		Overwrite:       true,
		Resume:          false,
		CallerToken:     callerToken,
		ClientDeviceID:  "dev-caller0000001",
		DeviceAuthToken: deviceAuthToken,
	})
	if err != nil {
		t.Fatalf("encode FILE_OPEN: %v", err)
	}
	if err := callerConn.Write(ctx, websocket.MessageBinary, openBytes); err != nil {
		t.Fatalf("write FILE_OPEN: %v", err)
	}

	// Read FILE_READY.
	_, rawReady, err := callerConn.Read(ctx)
	if err != nil {
		t.Fatalf("read FILE_READY: %v", err)
	}
	readyFrame, err := v1.DecodeFrame(rawReady)
	if err != nil || readyFrame.Type != v1.FrameFileReady || readyFrame.StreamID != 1 {
		t.Fatalf("expected FILE_READY on stream 1, got %+v err=%v", readyFrame, err)
	}

	// Send 3 chunks + Caller FILE_DONE (flags = 0).
	for i, chunk := range [][]byte{chunk1, chunk2, chunk3} {
		flags := v1.FlagBinary
		if i == 2 {
			flags |= v1.FlagFin
		}
		frameBytes, err := v1.EncodeFrame(v1.FrameFileChunk, 1, flags, chunk)
		if err != nil {
			t.Fatalf("encode FILE_CHUNK[%d]: %v", i, err)
		}
		if err := callerConn.Write(ctx, websocket.MessageBinary, frameBytes); err != nil {
			t.Fatalf("write FILE_CHUNK[%d]: %v", i, err)
		}
	}
	doneBytes, err := v1.EncodeJSONFrame(v1.FrameFileDone, 1, v1.FlagNone, v1.FileDonePayload{
		RequestID:        "req_file_up_01",
		Sha256:           fullHex,
		BytesTransferred: int64(len(fullData)),
		TotalBytes:       int64(len(fullData)),
	})
	if err != nil {
		t.Fatalf("encode caller FILE_DONE: %v", err)
	}
	if err := callerConn.Write(ctx, websocket.MessageBinary, doneBytes); err != nil {
		t.Fatalf("write caller FILE_DONE: %v", err)
	}

	// Read STREAM_WINDOW frames until Agent's final FILE_DONE(FlagFin).
	var windowUpdates int
	var finalDone *v1.FileDonePayload
	for {
		_, raw, err := callerConn.Read(ctx)
		if err != nil {
			t.Fatalf("read caller frame: %v", err)
		}
		f, err := v1.DecodeFrame(raw)
		if err != nil {
			t.Fatalf("decode caller frame: %v", err)
		}
		switch f.Type {
		case v1.FrameStreamWindow:
			windowUpdates++
		case v1.FrameFileDone:
			if f.Flags&v1.FlagFin == 0 {
				t.Fatalf("expected FlagFin on agent FILE_DONE, got %#x", f.Flags)
			}
			payload, err := v1.DecodeJSONPayload[v1.FileDonePayload](f)
			if err != nil {
				t.Fatalf("decode agent FILE_DONE: %v", err)
			}
			finalDone = &payload
		default:
			t.Fatalf("unexpected frame type %d from relay", f.Type)
		}
		if finalDone != nil {
			break
		}
	}

	if windowUpdates != 3 {
		t.Fatalf("expected 3 STREAM_WINDOW updates, got %d", windowUpdates)
	}
	if finalDone.TotalBytes != int64(len(fullData)) || finalDone.Sha256 != fullHex || finalDone.RemotePath != "/srv/uploads/release.bin" {
		t.Fatalf("unexpected final FILE_DONE: %+v", finalDone)
	}
	if err := <-agentErrCh; err != nil {
		t.Fatalf("agent goroutine failed: %v", err)
	}

	// Relay must close caller WS cleanly after Agent FILE_DONE(FlagFin) and release transfer slot.
	if _, _, err := callerConn.Read(ctx); err == nil {
		t.Fatal("expected caller websocket to be closed after Agent FILE_DONE(FlagFin)")
	}
	waitForTransferSlots(t, srv.ActiveTransferStreams, 0)

	logs := logBuf.String()
	for _, secret := range []string{callerToken, deviceAuthToken, sensitiveMarker} {
		if strings.Contains(logs, secret) {
			t.Fatalf("relay logs leaked sensitive value %q:\n%s", secret, logs)
		}
	}
}

func TestFileTransferDownloadMultiChunkWindowAndQueryFallback(t *testing.T) {
	const agentID = "file-download-01"
	agent := makeAgentIdentity(agentID, "dev-filedn0000001", 0x62)
	srv, _, ts := newTestRelay(t, nil, agent.record())

	agentConn, _ := connectMockAgent(t, ts, agent, v1.AuthHelloPayload{ProtocolVersion: 1})
	defer agentConn.CloseNow()

	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()

	part1 := bytes.Repeat([]byte{0x12}, 256*1024)
	part2 := bytes.Repeat([]byte{0x34}, 100*1024)
	wantData := append(append([]byte(nil), part1...), part2...)
	wantHash := sha256.Sum256(wantData)
	wantHex := hex.EncodeToString(wantHash[:])

	windowReceived := make(chan int, 4)
	go func() {
		var streamID uint32
		for {
			_, raw, err := agentConn.Read(ctx)
			if err != nil {
				return
			}
			f, err := v1.DecodeFrame(raw)
			if err != nil {
				return
			}
			switch f.Type {
			case v1.FramePing:
				pong, _ := v1.EncodeFrame(v1.FramePong, 0, v1.FlagFin, f.Payload)
				_ = agentConn.Write(ctx, websocket.MessageBinary, pong)
			case v1.FrameFileOpen:
				streamID = f.StreamID
				openReq, err := v1.DecodeJSONPayload[v1.FileOpenPayload](f)
				if err != nil {
					return
				}
				if openReq.AgentID != agentID {
					t.Errorf("expected query fallback agentId=%s, got %q", agentID, openReq.AgentID)
				}
				ready, _ := v1.EncodeJSONFrame(v1.FrameFileReady, streamID, v1.FlagNone, v1.FileReadyPayload{
					RequestID:    openReq.RequestID,
					GrantID:      "grt_download_01",
					Direction:    v1.FileDirectionDownload,
					RemotePath:   openReq.RemotePath,
					FileSize:     int64(len(wantData)),
					ChunkSize:    262144,
					WindowBytes:  2097152,
					ResumeOffset: 0,
					MtimeUnixMs:  1766010000000,
				})
				_ = agentConn.Write(ctx, websocket.MessageBinary, ready)

				c1, _ := v1.EncodeFrame(v1.FrameFileChunk, streamID, v1.FlagBinary, part1)
				_ = agentConn.Write(ctx, websocket.MessageBinary, c1)
			case v1.FrameStreamWindow:
				win, err := v1.DecodeJSONPayload[v1.StreamWindowPayload](f)
				if err == nil {
					windowReceived <- win.DeltaBytes
				}
				c2, _ := v1.EncodeFrame(v1.FrameFileChunk, streamID, v1.FlagBinary|v1.FlagFin, part2)
				_ = agentConn.Write(ctx, websocket.MessageBinary, c2)
				done, _ := v1.EncodeJSONFrame(v1.FrameFileDone, streamID, v1.FlagFin, v1.FileDonePayload{
					RequestID:        "req_file_dn_01",
					Sha256:           wantHex,
					BytesTransferred: int64(len(wantData)),
					TotalBytes:       int64(len(wantData)),
				})
				_ = agentConn.Write(ctx, websocket.MessageBinary, done)
				return
			}
		}
	}()

	// Omit agentId in FILE_OPEN payload to exercise query fallback.
	execURL := "ws" + strings.TrimPrefix(ts.URL, "http") + "/exec/v1?agent=" + agentID
	callerConn, _, err := websocket.Dial(ctx, execURL, nil)
	if err != nil {
		t.Fatalf("dial /exec/v1: %v", err)
	}
	defer callerConn.CloseNow()
	callerConn.SetReadLimit(v1.MaxWSMessageSize)

	openBytes, _ := v1.EncodeJSONFrame(v1.FrameFileOpen, 7, v1.FlagNone, v1.FileOpenPayload{
		RequestID:  "req_file_dn_01",
		Direction:  v1.FileDirectionDownload,
		RemotePath: "/var/log/app.tar.gz",
	})
	if err := callerConn.Write(ctx, websocket.MessageBinary, openBytes); err != nil {
		t.Fatalf("write FILE_OPEN: %v", err)
	}

	var got bytes.Buffer
	var gotDone *v1.FileDonePayload
	sentWin := false
	for {
		_, raw, err := callerConn.Read(ctx)
		if err != nil {
			t.Fatalf("read frame: %v", err)
		}
		f, err := v1.DecodeFrame(raw)
		if err != nil {
			t.Fatalf("decode frame: %v", err)
		}
		if f.StreamID != 7 {
			t.Fatalf("expected caller streamId 7, got %d", f.StreamID)
		}
		switch f.Type {
		case v1.FrameFileReady:
			ready, err := v1.DecodeJSONPayload[v1.FileReadyPayload](f)
			if err != nil || ready.Direction != v1.FileDirectionDownload || ready.FileSize != int64(len(wantData)) {
				t.Fatalf("unexpected FILE_READY: %+v err=%v", ready, err)
			}
		case v1.FrameFileChunk:
			got.Write(f.Payload)
			if !sentWin {
				sentWin = true
				winBytes, _ := v1.EncodeJSONFrame(v1.FrameStreamWindow, 7, v1.FlagNone, v1.StreamWindowPayload{
					DeltaBytes: len(f.Payload),
				})
				if err := callerConn.Write(ctx, websocket.MessageBinary, winBytes); err != nil {
					t.Fatalf("write STREAM_WINDOW: %v", err)
				}
			}
		case v1.FrameFileDone:
			if f.Flags&v1.FlagFin == 0 {
				t.Fatalf("expected FlagFin on download FILE_DONE")
			}
			d, err := v1.DecodeJSONPayload[v1.FileDonePayload](f)
			if err != nil {
				t.Fatalf("decode FILE_DONE: %v", err)
			}
			gotDone = &d
		}
		if gotDone != nil {
			break
		}
	}

	if !bytes.Equal(got.Bytes(), wantData) {
		t.Fatalf("download payload mismatch: got %d bytes, want %d bytes", got.Len(), len(wantData))
	}
	if gotDone.Sha256 != wantHex || gotDone.TotalBytes != int64(len(wantData)) {
		t.Fatalf("unexpected download FILE_DONE: %+v", gotDone)
	}
	select {
	case delta := <-windowReceived:
		if delta != len(part1) {
			t.Fatalf("expected agent to receive STREAM_WINDOW delta %d, got %d", len(part1), delta)
		}
	case <-time.After(2 * time.Second):
		t.Fatal("timed out waiting for STREAM_WINDOW on agent")
	}

	if _, _, err := callerConn.Read(ctx); err == nil {
		t.Fatal("expected relay to close caller WS after download FILE_DONE(FlagFin)")
	}
	waitForTransferSlots(t, srv.ActiveTransferStreams, 0)
}

func TestFileTransferE2EEFlagEncryptedBlindPassthrough(t *testing.T) {
	const agentID = "file-e2ee-01"
	agent := makeAgentIdentity(agentID, "dev-filee2ee00001", 0x63)
	srv, _, ts := newTestRelay(t, nil, agent.record())

	agentConn, _ := connectMockAgent(t, ts, agent, v1.AuthHelloPayload{ProtocolVersion: 1})
	defer agentConn.CloseNow()

	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()

	clientEncChunk := []byte{0xde, 0xad, 0xbe, 0xef, 0x01, 0x02, 0x03, 0x04, 0x99, 0xaa, 0xbb, 0xcc}
	clientEncDone := []byte{0x10, 0x20, 0x30, 0x40, 0x50, 0x60, 0x70, 0x80}
	agentEncDone := []byte{0xfe, 0xed, 0xfa, 0xce, 0x11, 0x22, 0x33, 0x44, 0x55}

	gotAgentCheck := make(chan struct{}, 1)
	go func() {
		var streamID uint32
		for {
			_, raw, err := agentConn.Read(ctx)
			if err != nil {
				return
			}
			f, err := v1.DecodeFrame(raw)
			if err != nil {
				return
			}
			switch f.Type {
			case v1.FrameFileOpen:
				streamID = f.StreamID
				openReq, err := v1.DecodeJSONPayload[v1.FileOpenPayload](f)
				if err != nil || openReq.E2EE == nil || openReq.E2EE.Algorithm != v1.E2EEAlgorithmX25519AES256GCM {
					t.Errorf("expected E2EE handshake in FILE_OPEN, got %+v err=%v", openReq, err)
					return
				}
				ready, _ := v1.EncodeJSONFrame(v1.FrameFileReady, streamID, v1.FlagNone, v1.FileReadyPayload{
					RequestID:   openReq.RequestID,
					GrantID:     "grt_e2ee_file_01",
					Direction:   v1.FileDirectionUpload,
					RemotePath:  openReq.RemotePath,
					FileSize:    openReq.FileSize,
					ChunkSize:   262144,
					WindowBytes: 2097152,
					E2EE: &v1.E2EEHandshakePayload{
						Algorithm:          v1.E2EEAlgorithmX25519AES256GCM,
						EphemeralPublicKey: "agent-eph-pub-opaque-b64url",
						AgentDeviceID:      agent.DeviceID,
						AgentPublicKey:     agent.PublicKey,
						Signature:          "agent-ed25519-sig-opaque-b64url",
					},
				})
				_ = agentConn.Write(ctx, websocket.MessageBinary, ready)
			case v1.FrameFileChunk:
				if f.Flags != (v1.FlagBinary|v1.FlagEncrypted|v1.FlagFin) || !bytes.Equal(f.Payload, clientEncChunk) {
					t.Errorf("encrypted FILE_CHUNK altered: flags=%#x payload=%x", f.Flags, f.Payload)
				}
			case v1.FrameFileDone:
				if f.Flags != v1.FlagEncrypted || !bytes.Equal(f.Payload, clientEncDone) {
					t.Errorf("encrypted caller FILE_DONE altered: flags=%#x payload=%x", f.Flags, f.Payload)
				}
				gotAgentCheck <- struct{}{}
				resp, _ := v1.EncodeFrame(v1.FrameFileDone, streamID, v1.FlagEncrypted|v1.FlagFin, agentEncDone)
				_ = agentConn.Write(ctx, websocket.MessageBinary, resp)
				return
			}
		}
	}()

	execURL := "ws" + strings.TrimPrefix(ts.URL, "http") + "/exec/v1?agent=" + agentID
	callerConn, _, err := websocket.Dial(ctx, execURL, nil)
	if err != nil {
		t.Fatalf("dial /exec/v1: %v", err)
	}
	defer callerConn.CloseNow()

	openBytes, _ := v1.EncodeJSONFrame(v1.FrameFileOpen, 1, v1.FlagNone, v1.FileOpenPayload{
		RequestID:  "req_file_e2ee_01",
		AgentID:    agentID,
		Direction:  v1.FileDirectionUpload,
		RemotePath: "/srv/secret.bin",
		FileSize:   12,
		E2EE: &v1.E2EEHandshakePayload{
			Algorithm:          v1.E2EEAlgorithmX25519AES256GCM,
			EphemeralPublicKey: "client-eph-pub-opaque-b64url",
		},
	})
	if err := callerConn.Write(ctx, websocket.MessageBinary, openBytes); err != nil {
		t.Fatalf("write FILE_OPEN: %v", err)
	}

	_, rawReady, err := callerConn.Read(ctx)
	if err != nil {
		t.Fatalf("read FILE_READY: %v", err)
	}
	readyFrame, err := v1.DecodeFrame(rawReady)
	if err != nil || readyFrame.Type != v1.FrameFileReady {
		t.Fatalf("expected FILE_READY, got %+v err=%v", readyFrame, err)
	}
	readyPayload, err := v1.DecodeJSONPayload[v1.FileReadyPayload](readyFrame)
	if err != nil || readyPayload.E2EE == nil || readyPayload.E2EE.Signature != "agent-ed25519-sig-opaque-b64url" {
		t.Fatalf("expected E2EE handshake in FILE_READY, got %+v err=%v", readyPayload, err)
	}

	encChunkFrame, _ := v1.EncodeFrame(v1.FrameFileChunk, 1, v1.FlagBinary|v1.FlagEncrypted|v1.FlagFin, clientEncChunk)
	if err := callerConn.Write(ctx, websocket.MessageBinary, encChunkFrame); err != nil {
		t.Fatalf("write encrypted FILE_CHUNK: %v", err)
	}
	encDoneFrame, _ := v1.EncodeFrame(v1.FrameFileDone, 1, v1.FlagEncrypted, clientEncDone)
	if err := callerConn.Write(ctx, websocket.MessageBinary, encDoneFrame); err != nil {
		t.Fatalf("write encrypted FILE_DONE: %v", err)
	}

	_, rawFinal, err := callerConn.Read(ctx)
	if err != nil {
		t.Fatalf("read final encrypted FILE_DONE: %v", err)
	}
	finalFrame, err := v1.DecodeFrame(rawFinal)
	if err != nil {
		t.Fatalf("decode final FILE_DONE: %v", err)
	}
	if finalFrame.Type != v1.FrameFileDone || finalFrame.Flags != (v1.FlagEncrypted|v1.FlagFin) || !bytes.Equal(finalFrame.Payload, agentEncDone) {
		t.Fatalf("final encrypted FILE_DONE altered: type=%d flags=%#x payload=%x", finalFrame.Type, finalFrame.Flags, finalFrame.Payload)
	}
	<-gotAgentCheck

	if _, _, err := callerConn.Read(ctx); err == nil {
		t.Fatal("expected relay to close WS after encrypted Agent FILE_DONE(FlagEncrypted|FlagFin)")
	}
	waitForTransferSlots(t, srv.ActiveTransferStreams, 0)
}

func TestFileTransferMaxTransferStreamsQuota(t *testing.T) {
	const agentID = "file-quota-01"
	agent := makeAgentIdentity(agentID, "dev-filequota0001", 0x64)
	srv, _, ts := newTestRelay(t, func(cfg *config.Config) {
		cfg.MaxTransferStreams = 2
	}, agent.record())

	agentConn, _ := connectMockAgent(t, ts, agent, v1.AuthHelloPayload{ProtocolVersion: 1})
	defer agentConn.CloseNow()

	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()

	var agentWriteMu sync.Mutex
	writeAgent := func(b []byte) {
		agentWriteMu.Lock()
		defer agentWriteMu.Unlock()
		_ = agentConn.Write(ctx, websocket.MessageBinary, b)
	}

	streamByReq := make(chan struct {
		reqID    string
		streamID uint32
	}, 4)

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
			case v1.FrameFileOpen:
				openReq, err := v1.DecodeJSONPayload[v1.FileOpenPayload](f)
				if err != nil {
					continue
				}
				ready, _ := v1.EncodeJSONFrame(v1.FrameFileReady, f.StreamID, v1.FlagNone, v1.FileReadyPayload{
					RequestID:   openReq.RequestID,
					Direction:   openReq.Direction,
					RemotePath:  openReq.RemotePath,
					ChunkSize:   262144,
					WindowBytes: 2097152,
				})
				writeAgent(ready)
				streamByReq <- struct {
					reqID    string
					streamID uint32
				}{reqID: openReq.RequestID, streamID: f.StreamID}
			}
		}
	}()

	openFileStream := func(reqID string) *websocket.Conn {
		execURL := "ws" + strings.TrimPrefix(ts.URL, "http") + "/exec/v1?agent=" + agentID
		c, _, err := websocket.Dial(ctx, execURL, nil)
		if err != nil {
			t.Fatalf("dial /exec/v1 (%s): %v", reqID, err)
		}
		openBytes, _ := v1.EncodeJSONFrame(v1.FrameFileOpen, 1, v1.FlagNone, v1.FileOpenPayload{
			RequestID:  reqID,
			AgentID:    agentID,
			Direction:  v1.FileDirectionDownload,
			RemotePath: "/tmp/" + reqID + ".bin",
		})
		if err := c.Write(ctx, websocket.MessageBinary, openBytes); err != nil {
			t.Fatalf("write FILE_OPEN (%s): %v", reqID, err)
		}
		return c
	}

	// Open 2 concurrent file transfer streams (fills quota=2).
	c1 := openFileStream("req_q1")
	defer c1.CloseNow()
	_, raw1, err := c1.Read(ctx)
	if err != nil {
		t.Fatalf("read c1 FILE_READY: %v", err)
	}
	if f, err := v1.DecodeFrame(raw1); err != nil || f.Type != v1.FrameFileReady {
		t.Fatalf("expected c1 FILE_READY, got %+v err=%v", f, err)
	}
	s1 := <-streamByReq

	c2 := openFileStream("req_q2")
	defer c2.CloseNow()
	_, raw2, err := c2.Read(ctx)
	if err != nil {
		t.Fatalf("read c2 FILE_READY: %v", err)
	}
	if f, err := v1.DecodeFrame(raw2); err != nil || f.Type != v1.FrameFileReady {
		t.Fatalf("expected c2 FILE_READY, got %+v err=%v", f, err)
	}
	s2 := <-streamByReq

	if got := srv.ActiveTransferStreams(); got != 2 {
		t.Fatalf("expected 2 active transfer streams, got %d", got)
	}

	// 3rd file stream must be rejected immediately with max_streams_reached.
	c3 := openFileStream("req_q3")
	defer c3.CloseNow()
	_, raw3, err := c3.Read(ctx)
	if err != nil {
		t.Fatalf("read c3 reset: %v", err)
	}
	f3, err := v1.DecodeFrame(raw3)
	if err != nil || f3.Type != v1.FrameStreamReset {
		t.Fatalf("expected c3 STREAM_RESET, got %+v err=%v", f3, err)
	}
	reset3, err := v1.DecodeJSONPayload[v1.StreamResetPayload](f3)
	if err != nil || reset3.Code != string(v1.CodeMaxStreamsReached) {
		t.Fatalf("expected max_streams_reached, got %+v err=%v", reset3, err)
	}

	// Finish stream 1 -> slot frees up -> 4th transfer succeeds.
	done1, _ := v1.EncodeJSONFrame(v1.FrameFileDone, s1.streamID, v1.FlagFin, v1.FileDonePayload{
		RequestID: s1.reqID,
	})
	writeAgent(done1)
	_, _, _ = c1.Read(ctx) // FILE_DONE
	_, _, _ = c1.Read(ctx) // WS close
	waitForTransferSlots(t, srv.ActiveTransferStreams, 1)

	c4 := openFileStream("req_q4")
	defer c4.CloseNow()
	_, raw4, err := c4.Read(ctx)
	if err != nil {
		t.Fatalf("read c4 FILE_READY: %v", err)
	}
	if f4, err := v1.DecodeFrame(raw4); err != nil || f4.Type != v1.FrameFileReady {
		t.Fatalf("expected c4 FILE_READY after slot release, got %+v err=%v", f4, err)
	}
	s4 := <-streamByReq

	// Close remaining streams cleanly.
	for _, pair := range []struct {
		conn     *websocket.Conn
		reqID    string
		streamID uint32
	}{
		{c2, s2.reqID, s2.streamID},
		{c4, s4.reqID, s4.streamID},
	} {
		d, _ := v1.EncodeJSONFrame(v1.FrameFileDone, pair.streamID, v1.FlagFin, v1.FileDonePayload{RequestID: pair.reqID})
		writeAgent(d)
		_, _, _ = pair.conn.Read(ctx) // FILE_DONE
		_, _, _ = pair.conn.Read(ctx) // WS close
	}
	waitForTransferSlots(t, srv.ActiveTransferStreams, 0)
}

func TestGrantRevokedTerminatesActiveFileTransferStream(t *testing.T) {
	const agentID = "file-revoke-01"
	agent := makeAgentIdentity(agentID, "dev-filerev000001", 0x65)
	srv, _, ts := newTestRelay(t, nil, agent.record())

	agentConn, _ := connectMockAgent(t, ts, agent, v1.AuthHelloPayload{ProtocolVersion: 1})
	defer agentConn.CloseNow()

	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()

	var agentWriteMu sync.Mutex
	writeAgent := func(b []byte) {
		agentWriteMu.Lock()
		defer agentWriteMu.Unlock()
		_ = agentConn.Write(ctx, websocket.MessageBinary, b)
	}

	startedCh := make(chan struct {
		reqID    string
		streamID uint32
	}, 2)
	ackCh := make(chan v1.GrantRevokedAckPayload, 1)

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
			case v1.FrameFileOpen:
				openReq, err := v1.DecodeJSONPayload[v1.FileOpenPayload](f)
				if err != nil {
					continue
				}
				grantID := "grt_file_revoke_target"
				if openReq.RequestID == "req_file_keep" {
					grantID = "grt_file_keep_other"
				}
				ready, _ := v1.EncodeJSONFrame(v1.FrameFileReady, f.StreamID, v1.FlagNone, v1.FileReadyPayload{
					RequestID:   openReq.RequestID,
					GrantID:     grantID,
					Direction:   openReq.Direction,
					RemotePath:  openReq.RemotePath,
					ChunkSize:   262144,
					WindowBytes: 2097152,
				})
				writeAgent(ready)
				startedCh <- struct {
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

	openTransfer := func(reqID string) *websocket.Conn {
		execURL := "ws" + strings.TrimPrefix(ts.URL, "http") + "/exec/v1?agent=" + agentID
		c, _, err := websocket.Dial(ctx, execURL, nil)
		if err != nil {
			t.Fatalf("dial (%s): %v", reqID, err)
		}
		openBytes, _ := v1.EncodeJSONFrame(v1.FrameFileOpen, 1, v1.FlagNone, v1.FileOpenPayload{
			RequestID:  reqID,
			AgentID:    agentID,
			Direction:  v1.FileDirectionDownload,
			RemotePath: "/srv/" + reqID + ".dat",
		})
		if err := c.Write(ctx, websocket.MessageBinary, openBytes); err != nil {
			t.Fatalf("write FILE_OPEN (%s): %v", reqID, err)
		}
		_, rawReady, err := c.Read(ctx)
		if err != nil {
			t.Fatalf("read FILE_READY (%s): %v", reqID, err)
		}
		if f, err := v1.DecodeFrame(rawReady); err != nil || f.Type != v1.FrameFileReady {
			t.Fatalf("expected FILE_READY (%s), got %+v err=%v", reqID, f, err)
		}
		return c
	}

	cTarget := openTransfer("req_file_target")
	defer cTarget.CloseNow()
	<-startedCh

	cKeep := openTransfer("req_file_keep")
	defer cKeep.CloseNow()
	keepInfo := <-startedCh

	// Send GRANT_REVOKED for grt_file_revoke_target.
	revokedBytes, _ := v1.EncodeJSONFrame(v1.FrameGrantRevoked, 0, v1.FlagFin, v1.GrantRevokedPayload{
		GrantID:        "grt_file_revoke_target",
		ClientDeviceID: "dev-revoked000001",
	})
	writeAgent(revokedBytes)

	// Expect GRANT_REVOKED_ACK with closedStreams == 1.
	select {
	case ack := <-ackCh:
		if ack.GrantID != "grt_file_revoke_target" || ack.ClosedStreams != 1 {
			t.Fatalf("unexpected GRANT_REVOKED_ACK: %+v", ack)
		}
	case <-time.After(3 * time.Second):
		t.Fatal("timed out waiting for GRANT_REVOKED_ACK")
	}

	// Target file transfer must receive STREAM_RESET(device_revoked).
	_, rawReset, err := cTarget.Read(ctx)
	if err != nil {
		t.Fatalf("read revoked target reset: %v", err)
	}
	resetFrame, err := v1.DecodeFrame(rawReset)
	if err != nil || resetFrame.Type != v1.FrameStreamReset {
		t.Fatalf("expected STREAM_RESET on revoked transfer, got %+v err=%v", resetFrame, err)
	}
	resetPayload, err := v1.DecodeJSONPayload[v1.StreamResetPayload](resetFrame)
	if err != nil || resetPayload.Code != string(v1.CodeDeviceRevoked) {
		t.Fatalf("expected device_revoked reset code, got %+v err=%v", resetPayload, err)
	}
	if _, _, err := cTarget.Read(ctx); err == nil {
		t.Fatal("expected revoked caller websocket to close")
	}

	// Unrelated grant's file transfer must remain alive and complete normally.
	doneKeep, _ := v1.EncodeJSONFrame(v1.FrameFileDone, keepInfo.streamID, v1.FlagFin, v1.FileDonePayload{
		RequestID: keepInfo.reqID,
	})
	writeAgent(doneKeep)
	_, rawKeepDone, err := cKeep.Read(ctx)
	if err != nil {
		t.Fatalf("read keep FILE_DONE: %v", err)
	}
	keepFrame, err := v1.DecodeFrame(rawKeepDone)
	if err != nil || keepFrame.Type != v1.FrameFileDone || keepFrame.Flags&v1.FlagFin == 0 {
		t.Fatalf("expected keep stream to complete with FILE_DONE(FlagFin), got %+v err=%v", keepFrame, err)
	}
	if _, _, err := cKeep.Read(ctx); err == nil {
		t.Fatal("expected keep caller websocket to close after FILE_DONE(FlagFin)")
	}

	waitForTransferSlots(t, srv.ActiveTransferStreams, 0)
}

func TestFileOpenValidationErrorsDoNotLeakSlots(t *testing.T) {
	const agentID = "file-val-01"
	agent := makeAgentIdentity(agentID, "dev-fileval000001", 0x66)
	srv, _, ts := newTestRelay(t, nil, agent.record())

	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()

	cases := []struct {
		name     string
		streamID uint32
		payload  v1.FileOpenPayload
		wantCode v1.ErrorCode
	}{
		{
			name:     "streamId zero rejected",
			streamID: 0,
			payload:  v1.FileOpenPayload{AgentID: agentID, Direction: v1.FileDirectionUpload, RemotePath: "/a"},
			wantCode: v1.CodeInvalidRequest,
		},
		{
			name:     "invalid direction rejected",
			streamID: 1,
			payload:  v1.FileOpenPayload{AgentID: agentID, Direction: "sync", RemotePath: "/a"},
			wantCode: v1.CodeInvalidRequest,
		},
		{
			name:     "empty remotePath rejected",
			streamID: 1,
			payload:  v1.FileOpenPayload{AgentID: agentID, Direction: v1.FileDirectionDownload, RemotePath: "   "},
			wantCode: v1.CodeInvalidRequest,
		},
		{
			name:     "negative upload fileSize rejected",
			streamID: 1,
			payload:  v1.FileOpenPayload{AgentID: agentID, Direction: v1.FileDirectionUpload, RemotePath: "/a", FileSize: -1},
			wantCode: v1.CodeInvalidRequest,
		},
		{
			name:     "invalid entryType rejected",
			streamID: 1,
			payload:  v1.FileOpenPayload{AgentID: agentID, Direction: v1.FileDirectionUpload, RemotePath: "/a", EntryType: "symlink"},
			wantCode: v1.CodeInvalidRequest,
		},
		{
			name:     "invalid compression rejected",
			streamID: 1,
			payload:  v1.FileOpenPayload{AgentID: agentID, Direction: v1.FileDirectionUpload, RemotePath: "/a", Compression: "zstd"},
			wantCode: v1.CodeInvalidRequest,
		},
		{
			name:     "too many excludes rejected",
			streamID: 1,
			payload: func() v1.FileOpenPayload {
				excludes := make([]string, v1.MaxDirectoryExcludePatterns+1)
				for i := range excludes {
					excludes[i] = "*.tmp"
				}
				return v1.FileOpenPayload{
					AgentID:     agentID,
					Direction:   v1.FileDirectionDownload,
					RemotePath:  "/workspace/logs",
					EntryType:   v1.FileEntryTypeDirectory,
					Compression: v1.FileCompressionGzip,
					Excludes:    excludes,
				}
			}(),
			wantCode: v1.CodeInvalidRequest,
		},
		{
			name:     "offline agent rejected",
			streamID: 1,
			payload:  v1.FileOpenPayload{AgentID: agentID, Direction: v1.FileDirectionDownload, RemotePath: "/a"},
			wantCode: v1.CodeAgentOffline,
		},
	}

	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			execURL := "ws" + strings.TrimPrefix(ts.URL, "http") + "/exec/v1?agent=" + agentID
			c, _, err := websocket.Dial(ctx, execURL, nil)
			if err != nil {
				t.Fatalf("dial: %v", err)
			}
			defer c.CloseNow()

			rawOpen, _ := v1.EncodeJSONFrame(v1.FrameFileOpen, tc.streamID, v1.FlagNone, tc.payload)
			if err := c.Write(ctx, websocket.MessageBinary, rawOpen); err != nil {
				t.Fatalf("write FILE_OPEN: %v", err)
			}
			_, rawResp, err := c.Read(ctx)
			if err != nil {
				t.Fatalf("read reset: %v", err)
			}
			f, err := v1.DecodeFrame(rawResp)
			if err != nil || f.Type != v1.FrameStreamReset {
				t.Fatalf("expected STREAM_RESET, got %+v err=%v", f, err)
			}
			reset, err := v1.DecodeJSONPayload[v1.StreamResetPayload](f)
			if err != nil || reset.Code != string(tc.wantCode) {
				t.Fatalf("expected code %s, got %+v err=%v", tc.wantCode, reset, err)
			}
		})
	}

	waitForTransferSlots(t, srv.ActiveTransferStreams, 0)
}

func TestFileTransferDirectoryGzipBlindPassthrough(t *testing.T) {
	const agentID = "file-dir-gzip-01"
	agent := makeAgentIdentity(agentID, "dev-filedir000001", 0x67)
	srv, _, ts := newTestRelay(t, nil, agent.record())

	agentConn, _ := connectMockAgent(t, ts, agent, v1.AuthHelloPayload{ProtocolVersion: 1})
	defer agentConn.CloseNow()

	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()

	wantExcludes := []string{".git", "node_modules/**", "*.tmp"}
	// Opaque gzip-stream bytes (relay must never unpack or inspect).
	wireChunk := []byte{0x1f, 0x8b, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x02, 0xff, 0xab, 0xcd, 0xef}

	agentDoneCh := make(chan error, 1)
	go func() {
		var streamID uint32
		for {
			_, raw, err := agentConn.Read(ctx)
			if err != nil {
				agentDoneCh <- err
				return
			}
			f, err := v1.DecodeFrame(raw)
			if err != nil {
				agentDoneCh <- err
				return
			}
			switch f.Type {
			case v1.FramePing:
				pong, _ := v1.EncodeFrame(v1.FramePong, 0, v1.FlagFin, f.Payload)
				_ = agentConn.Write(ctx, websocket.MessageBinary, pong)
			case v1.FrameFileOpen:
				streamID = f.StreamID
				openReq, err := v1.DecodeJSONPayload[v1.FileOpenPayload](f)
				if err != nil {
					agentDoneCh <- err
					return
				}
				if openReq.EntryType != v1.FileEntryTypeDirectory ||
					openReq.Compression != v1.FileCompressionGzip ||
					openReq.FileCount != 12 ||
					openReq.TotalUncompressedBytes != 1048576 ||
					len(openReq.Excludes) != len(wantExcludes) {
					t.Errorf("directory+gzip FILE_OPEN metadata altered: %+v", openReq)
				}
				ready, _ := v1.EncodeJSONFrame(v1.FrameFileReady, streamID, v1.FlagNone, v1.FileReadyPayload{
					RequestID:              openReq.RequestID,
					GrantID:                "grt_dir_gzip_01",
					Direction:              v1.FileDirectionUpload,
					RemotePath:             openReq.RemotePath,
					FileSize:               0,
					ChunkSize:              v1.DefaultFileChunkBytes,
					WindowBytes:            v1.DefaultFileWindowBytes,
					ResumeOffset:           0,
					EntryType:              v1.FileEntryTypeDirectory,
					Compression:            v1.FileCompressionGzip,
					FileCount:              12,
					TotalUncompressedBytes: 1048576,
				})
				_ = agentConn.Write(ctx, websocket.MessageBinary, ready)
			case v1.FrameFileChunk:
				if f.Flags != (v1.FlagBinary|v1.FlagFin) || !bytes.Equal(f.Payload, wireChunk) {
					t.Errorf("gzip wire chunk altered: flags=%#x payload=%x", f.Flags, f.Payload)
				}
			case v1.FrameFileDone:
				clientDone, err := v1.DecodeJSONPayload[v1.FileDonePayload](f)
				if err != nil {
					agentDoneCh <- err
					return
				}
				if clientDone.FilesTransferred != 12 || clientDone.WireBytesTransferred != int64(len(wireChunk)) {
					t.Errorf("caller FILE_DONE dir metrics altered: %+v", clientDone)
				}
				commit, _ := v1.EncodeJSONFrame(v1.FrameFileDone, streamID, v1.FlagFin, v1.FileDonePayload{
					RequestID:            clientDone.RequestID,
					RemotePath:           "/workspace/dist",
					Sha256:               clientDone.Sha256,
					BytesTransferred:     1048576,
					TotalBytes:           1048576,
					FilesTransferred:     12,
					WireBytesTransferred: int64(len(wireChunk)),
				})
				_ = agentConn.Write(ctx, websocket.MessageBinary, commit)
				agentDoneCh <- nil
				return
			}
		}
	}()

	execURL := "ws" + strings.TrimPrefix(ts.URL, "http") + "/exec/v1?agent=" + agentID
	callerConn, _, err := websocket.Dial(ctx, execURL, nil)
	if err != nil {
		t.Fatalf("dial /exec/v1: %v", err)
	}
	defer callerConn.CloseNow()

	openBytes, err := v1.EncodeJSONFrame(v1.FrameFileOpen, 1, v1.FlagNone, v1.FileOpenPayload{
		RequestID:              "req_dir_gzip_01",
		AgentID:                agentID,
		Direction:              v1.FileDirectionUpload,
		RemotePath:             "/workspace/dist",
		FileSize:               0,
		ChunkSize:              v1.DefaultFileChunkBytes,
		WindowBytes:            v1.DefaultFileWindowBytes,
		Resume:                 false,
		Overwrite:              true,
		EntryType:              v1.FileEntryTypeDirectory,
		Compression:            v1.FileCompressionGzip,
		FileCount:              12,
		TotalUncompressedBytes: 1048576,
		Excludes:               wantExcludes,
	})
	if err != nil {
		t.Fatalf("encode FILE_OPEN: %v", err)
	}
	if err := callerConn.Write(ctx, websocket.MessageBinary, openBytes); err != nil {
		t.Fatalf("write FILE_OPEN: %v", err)
	}

	_, rawReady, err := callerConn.Read(ctx)
	if err != nil {
		t.Fatalf("read FILE_READY: %v", err)
	}
	readyFrame, err := v1.DecodeFrame(rawReady)
	if err != nil || readyFrame.Type != v1.FrameFileReady {
		t.Fatalf("expected FILE_READY, got %+v err=%v", readyFrame, err)
	}
	readyPayload, err := v1.DecodeJSONPayload[v1.FileReadyPayload](readyFrame)
	if err != nil ||
		readyPayload.EntryType != v1.FileEntryTypeDirectory ||
		readyPayload.Compression != v1.FileCompressionGzip ||
		readyPayload.FileCount != 12 ||
		readyPayload.TotalUncompressedBytes != 1048576 {
		t.Fatalf("unexpected directory+gzip FILE_READY: %+v err=%v", readyPayload, err)
	}

	chunkFrame, _ := v1.EncodeFrame(v1.FrameFileChunk, 1, v1.FlagBinary|v1.FlagFin, wireChunk)
	if err := callerConn.Write(ctx, websocket.MessageBinary, chunkFrame); err != nil {
		t.Fatalf("write FILE_CHUNK: %v", err)
	}
	callerDoneBytes, _ := v1.EncodeJSONFrame(v1.FrameFileDone, 1, v1.FlagNone, v1.FileDonePayload{
		RequestID:            "req_dir_gzip_01",
		Sha256:               "8907317eb4e055a0a1b5a652f9524f1a166f833af9ba8ec75b791783cfd06995",
		BytesTransferred:     1048576,
		TotalBytes:           1048576,
		FilesTransferred:     12,
		WireBytesTransferred: int64(len(wireChunk)),
	})
	if err := callerConn.Write(ctx, websocket.MessageBinary, callerDoneBytes); err != nil {
		t.Fatalf("write caller FILE_DONE: %v", err)
	}

	_, rawDone, err := callerConn.Read(ctx)
	if err != nil {
		t.Fatalf("read final FILE_DONE: %v", err)
	}
	doneFrame, err := v1.DecodeFrame(rawDone)
	if err != nil || doneFrame.Type != v1.FrameFileDone || doneFrame.Flags&v1.FlagFin == 0 {
		t.Fatalf("expected final FILE_DONE(FlagFin), got %+v err=%v", doneFrame, err)
	}
	finalDone, err := v1.DecodeJSONPayload[v1.FileDonePayload](doneFrame)
	if err != nil || finalDone.FilesTransferred != 12 || finalDone.WireBytesTransferred != int64(len(wireChunk)) {
		t.Fatalf("unexpected final FILE_DONE: %+v err=%v", finalDone, err)
	}

	if err := <-agentDoneCh; err != nil {
		t.Fatalf("agent goroutine failed: %v", err)
	}
	if _, _, err := callerConn.Read(ctx); err == nil {
		t.Fatal("expected relay to close caller WS after Agent FILE_DONE(FlagFin)")
	}
	waitForTransferSlots(t, srv.ActiveTransferStreams, 0)
}
