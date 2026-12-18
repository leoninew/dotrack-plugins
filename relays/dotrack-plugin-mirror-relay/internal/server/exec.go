package server

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"log/slog"
	"net/http"
	"strings"
	"sync"
	"sync/atomic"

	"github.com/coder/websocket"

	"github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/internal/registry"
	v1 "github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/protocol/v1"
)

func (s *RelayServer) handleExec(w http.ResponseWriter, req *http.Request) {
	conn, err := websocket.Accept(w, req, &websocket.AcceptOptions{
		InsecureSkipVerify: true,
	})
	if err != nil {
		return
	}
	conn.SetReadLimit(v1.MaxWSMessageSize)

	var callerWriteMu sync.Mutex
	writeCaller := func(ctx context.Context, raw []byte) error {
		callerWriteMu.Lock()
		defer callerWriteMu.Unlock()
		writeCtx, cancel := context.WithTimeout(ctx, s.cfg.HeartbeatTimeout)
		defer cancel()
		return conn.Write(writeCtx, websocket.MessageBinary, raw)
	}
	sendResetAndClose := func(streamID uint32, code v1.ErrorCode, reason string) {
		if resetBytes, encErr := v1.EncodeJSONFrame(v1.FrameStreamReset, streamID, v1.FlagFin, v1.StreamResetPayload{
			Code:   string(code),
			Reason: reason,
		}); encErr == nil {
			_ = writeCaller(req.Context(), resetBytes)
		}
		_ = conn.Close(websocket.StatusNormalClosure, string(code))
	}

	firstCtx, cancelFirst := context.WithTimeout(req.Context(), s.cfg.HeartbeatTimeout)
	msgType, rawFirst, err := conn.Read(firstCtx)
	cancelFirst()
	if err != nil || msgType != websocket.MessageBinary {
		sendResetAndClose(0, v1.CodeInvalidRequest, "Expected binary mirror-v1 initial frame")
		return
	}

	firstFrame, err := v1.DecodeFrame(rawFirst)
	if err != nil {
		sendResetAndClose(0, v1.CodeInvalidRequest, "Invalid mirror-v1 frame")
		return
	}

	queryAgentID := strings.TrimSpace(req.URL.Query().Get("agent"))

	switch firstFrame.Type {
	case v1.FramePing:
		if firstFrame.StreamID != 0 {
			sendResetAndClose(firstFrame.StreamID, v1.CodeInvalidRequest, "PING frame must use streamId 0")
			return
		}
		s.handleExecPing(req.Context(), conn, writeCaller, sendResetAndClose, firstFrame, queryAgentID)

	case v1.FrameExecOpen:
		if firstFrame.StreamID == 0 {
			sendResetAndClose(0, v1.CodeInvalidRequest, "EXEC_OPEN frame must use streamId >= 1")
			return
		}
		s.handleExecOpen(req.Context(), conn, writeCaller, sendResetAndClose, firstFrame, queryAgentID)

	case v1.FrameFileOpen:
		if firstFrame.StreamID == 0 {
			sendResetAndClose(0, v1.CodeInvalidRequest, "FILE_OPEN frame must use streamId >= 1")
			return
		}
		s.handleFileOpen(req.Context(), conn, writeCaller, sendResetAndClose, firstFrame, queryAgentID)

	default:
		sendResetAndClose(firstFrame.StreamID, v1.CodeInvalidRequest, "Initial /exec/v1 frame must be EXEC_OPEN, FILE_OPEN, or PING")
	}
}

func (s *RelayServer) handleExecPing(
	ctx context.Context,
	conn *websocket.Conn,
	writeCaller func(context.Context, []byte) error,
	sendResetAndClose func(uint32, v1.ErrorCode, string),
	firstFrame v1.Frame,
	queryAgentID string,
) {
	var probeReq v1.PingProbePayload
	if len(firstFrame.Payload) > 0 {
		trimmed := strings.TrimSpace(string(firstFrame.Payload))
		if strings.HasPrefix(trimmed, "{") {
			if err := json.Unmarshal(firstFrame.Payload, &probeReq); err != nil {
				sendResetAndClose(0, v1.CodeInvalidRequest, "Malformed PING JSON payload")
				return
			}
		}
	}

	agentID := strings.TrimSpace(probeReq.AgentID)
	if agentID == "" {
		agentID = queryAgentID
	} else if queryAgentID != "" && agentID != queryAgentID {
		sendResetAndClose(0, v1.CodeInvalidRequest, "Query agent does not match PING payload agentId")
		return
	}

	if !v1.IsValidAgentID(agentID) {
		sendResetAndClose(0, v1.CodeInvalidAgentID, "Invalid agentId")
		return
	}

	sess := s.registry.Get(agentID)
	if sess == nil {
		sendResetAndClose(0, v1.CodeAgentOffline, fmt.Sprintf("Target agent '%s' is not connected", agentID))
		return
	}

	probeCtx, cancel := context.WithTimeout(ctx, s.cfg.HeartbeatTimeout)
	rtt, err := sess.Probe(probeCtx)
	cancel()
	if err != nil {
		if errors.Is(err, registry.ErrAgentOffline) {
			sendResetAndClose(0, v1.CodeAgentOffline, fmt.Sprintf("Target agent '%s' disconnected", agentID))
			return
		}
		sendResetAndClose(0, v1.CodeTunnelDisconnected, "Agent probe timed out")
		return
	}

	pongBytes, err := v1.EncodeJSONFrame(v1.FramePong, 0, v1.FlagFin, v1.PongProbePayload{
		AgentID:     agentID,
		AgentOnline: true,
		Generation:  sess.Generation,
		RelayRttMs:  rtt.Milliseconds(),
		ClientTsMs:  probeReq.ClientTsMs,
	})
	if err != nil {
		sendResetAndClose(0, v1.CodeInternalError, "Failed to encode PONG")
		return
	}
	_ = writeCaller(ctx, pongBytes)
	_ = conn.Close(websocket.StatusNormalClosure, "pong")
}

func (s *RelayServer) handleExecOpen(
	ctx context.Context,
	conn *websocket.Conn,
	writeCaller func(context.Context, []byte) error,
	sendResetAndClose func(uint32, v1.ErrorCode, string),
	firstFrame v1.Frame,
	queryAgentID string,
) {
	callerStreamID := firstFrame.StreamID

	// Decode only routing/validation fields; callerToken is strictly opaque to
	// the relay and must never be logged, inspected, or persisted.
	openPayload, err := v1.DecodeJSONPayload[v1.ExecOpenPayload](firstFrame)
	if err != nil {
		sendResetAndClose(callerStreamID, v1.CodeInvalidRequest, "Malformed EXEC_OPEN payload")
		return
	}

	agentID := strings.TrimSpace(openPayload.AgentID)
	usedQueryFallback := false
	if agentID == "" {
		agentID = queryAgentID
		usedQueryFallback = true
	} else if queryAgentID != "" && agentID != queryAgentID {
		sendResetAndClose(callerStreamID, v1.CodeInvalidRequest, "Query agent does not match EXEC_OPEN agentId")
		return
	}

	if !v1.IsValidAgentID(agentID) {
		sendResetAndClose(callerStreamID, v1.CodeInvalidAgentID, "Invalid agentId")
		return
	}
	if len(openPayload.Argv) == 0 || strings.TrimSpace(openPayload.Argv[0]) == "" {
		sendResetAndClose(callerStreamID, v1.CodeInvalidRequest, "EXEC_OPEN argv must be non-empty")
		return
	}

	sess := s.registry.Get(agentID)
	if sess == nil {
		sendResetAndClose(callerStreamID, v1.CodeAgentOffline, fmt.Sprintf("Target agent '%s' is not connected", agentID))
		return
	}

	stream, err := sess.OpenStream()
	if err != nil {
		switch {
		case errors.Is(err, registry.ErrMaxStreamsReached):
			sendResetAndClose(callerStreamID, v1.CodeMaxStreamsReached, "Maximum concurrent streams reached")
		case errors.Is(err, registry.ErrAgentOffline):
			sendResetAndClose(callerStreamID, v1.CodeAgentOffline, fmt.Sprintf("Target agent '%s' is not connected", agentID))
		default:
			sendResetAndClose(callerStreamID, v1.CodeInternalError, "Failed to open tunnel stream")
		}
		return
	}

	var remoteEnded atomic.Bool
	var sentResetToAgent atomic.Bool
	defer func() {
		if !remoteEnded.Load() && !sentResetToAgent.Load() {
			stream.TrySendReset(string(v1.CodeTunnelDisconnected), "Caller disconnected")
		}
		stream.Close()
	}()

	var openFrameBytes []byte
	if usedQueryFallback {
		openPayload.AgentID = agentID
		openFrameBytes, err = v1.EncodeJSONFrame(v1.FrameExecOpen, stream.ID, firstFrame.Flags, openPayload)
	} else {
		// Forward original payload bytes untouched so callerToken and any
		// forward-compatible fields pass through intact.
		openFrameBytes, err = v1.EncodeFrame(v1.FrameExecOpen, stream.ID, firstFrame.Flags, firstFrame.Payload)
	}
	if err != nil {
		sendResetAndClose(callerStreamID, v1.CodeInternalError, "Failed to encode EXEC_OPEN")
		return
	}
	if err := stream.SendData(ctx, openFrameBytes); err != nil {
		sendResetAndClose(callerStreamID, v1.CodeAgentOffline, fmt.Sprintf("Target agent '%s' disconnected", agentID))
		return
	}

	slog.Debug("exec stream opened",
		"agentId", agentID,
		"requestId", openPayload.RequestID,
		"tunnelStreamId", stream.ID,
		"generation", sess.Generation,
	)

	bridgeCtx, cancelBridge := context.WithCancel(ctx)
	defer cancelBridge()

	var wg sync.WaitGroup
	wg.Add(2)

	// Tunnel (Agent A) -> Caller (B)
	go func() {
		defer wg.Done()
		defer cancelBridge()

		for {
			msg, err := stream.Next(bridgeCtx)
			if err != nil {
				if !remoteEnded.Load() && errors.Is(err, registry.ErrStreamClosed) {
					sendResetAndClose(callerStreamID, v1.CodeTunnelDisconnected, "Tunnel stream closed")
				}
				return
			}

			if msg.Type == v1.FrameStreamReset {
				remoteEnded.Store(true)
				stream.Close()
				reset := v1.StreamResetPayload{
					Code:   string(v1.CodeInternalError),
					Reason: "Stream reset",
				}
				if msg.Reset != nil {
					reset = *msg.Reset
				}
				if rawReset, encErr := v1.EncodeJSONFrame(v1.FrameStreamReset, callerStreamID, v1.FlagFin, reset); encErr == nil {
					_ = writeCaller(ctx, rawReset)
				}
				_ = conn.Close(websocket.StatusNormalClosure, reset.Code)
				return
			}

			outBytes, encErr := v1.EncodeFrame(msg.Type, callerStreamID, msg.Flags, msg.Payload)
			if encErr != nil {
				return
			}
			if writeErr := writeCaller(bridgeCtx, outBytes); writeErr != nil {
				return
			}
			if msg.Type == v1.FrameExecExit {
				remoteEnded.Store(true)
				stream.Close()
				_ = conn.Close(websocket.StatusNormalClosure, "exec_exit")
				return
			}
		}
	}()

	// Caller (B) -> Tunnel (Agent A)
	go func() {
		defer wg.Done()
		defer cancelBridge()

		for {
			mt, raw, readErr := conn.Read(bridgeCtx)
			if readErr != nil {
				return
			}
			if mt != websocket.MessageBinary {
				continue
			}
			frame, decErr := v1.DecodeFrame(raw)
			if decErr != nil {
				sendResetAndClose(callerStreamID, v1.CodeInvalidRequest, "Invalid mirror-v1 frame")
				return
			}

			switch frame.Type {
			case v1.FramePing:
				if frame.StreamID == 0 {
					if pongBytes, encErr := v1.EncodeFrame(v1.FramePong, 0, v1.FlagFin, frame.Payload); encErr == nil {
						_ = writeCaller(bridgeCtx, pongBytes)
					}
				}

			case v1.FrameStdinData:
				if err := stream.SendFrame(bridgeCtx, v1.FrameStdinData, frame.Flags, frame.Payload); err != nil {
					return
				}

			case v1.FrameExecSignal:
				// EXEC_SIGNAL uses control priority in StreamHandle.SendFrame.
				if err := stream.SendFrame(bridgeCtx, v1.FrameExecSignal, frame.Flags, frame.Payload); err != nil {
					return
				}

			case v1.FrameStreamWindow:
				// STREAM_WINDOW uses control priority in StreamHandle.SendFrame.
				if err := stream.SendFrame(bridgeCtx, v1.FrameStreamWindow, frame.Flags, frame.Payload); err != nil {
					return
				}

			case v1.FrameStreamReset:
				sentResetToAgent.Store(true)
				_ = stream.SendFrame(bridgeCtx, v1.FrameStreamReset, v1.FlagFin, frame.Payload)
				return

			default:
				sendResetAndClose(callerStreamID, v1.CodeInvalidRequest, "Unsupported frame type on /exec/v1")
				return
			}
		}
	}()

	wg.Wait()
}

func (s *RelayServer) handleFileOpen(
	ctx context.Context,
	conn *websocket.Conn,
	writeCaller func(context.Context, []byte) error,
	sendResetAndClose func(uint32, v1.ErrorCode, string),
	firstFrame v1.Frame,
	queryAgentID string,
) {
	callerStreamID := firstFrame.StreamID

	// Decode only routing/validation fields; callerToken and deviceAuthToken are
	// strictly opaque to the relay and must never be logged, inspected, or persisted.
	openPayload, err := v1.DecodeJSONPayload[v1.FileOpenPayload](firstFrame)
	if err != nil {
		sendResetAndClose(callerStreamID, v1.CodeInvalidRequest, "Malformed FILE_OPEN payload")
		return
	}

	agentID := strings.TrimSpace(openPayload.AgentID)
	usedQueryFallback := false
	if agentID == "" {
		agentID = queryAgentID
		usedQueryFallback = true
	} else if queryAgentID != "" && agentID != queryAgentID {
		sendResetAndClose(callerStreamID, v1.CodeInvalidRequest, "Query agent does not match FILE_OPEN agentId")
		return
	}

	if !v1.IsValidAgentID(agentID) {
		sendResetAndClose(callerStreamID, v1.CodeInvalidAgentID, "Invalid agentId")
		return
	}
	if !v1.IsValidFileDirection(openPayload.Direction) {
		sendResetAndClose(callerStreamID, v1.CodeInvalidRequest, "FILE_OPEN direction must be 'upload' or 'download'")
		return
	}
	if strings.TrimSpace(openPayload.RemotePath) == "" {
		sendResetAndClose(callerStreamID, v1.CodeInvalidRequest, "FILE_OPEN remotePath must be non-empty")
		return
	}
	if openPayload.Direction == v1.FileDirectionUpload && openPayload.FileSize < 0 {
		sendResetAndClose(callerStreamID, v1.CodeInvalidRequest, "FILE_OPEN fileSize must be >= 0 for upload")
		return
	}
	if openPayload.EntryType != "" && !v1.IsValidFileEntryType(openPayload.EntryType) {
		sendResetAndClose(callerStreamID, v1.CodeInvalidRequest, "FILE_OPEN entryType must be 'file' or 'directory'")
		return
	}
	if openPayload.Compression != "" && !v1.IsValidFileCompression(openPayload.Compression) {
		sendResetAndClose(callerStreamID, v1.CodeInvalidRequest, "FILE_OPEN compression must be 'none' or 'gzip'")
		return
	}
	if len(openPayload.Excludes) > v1.MaxDirectoryExcludePatterns {
		sendResetAndClose(callerStreamID, v1.CodeInvalidRequest, fmt.Sprintf("FILE_OPEN excludes exceeds maximum of %d patterns", v1.MaxDirectoryExcludePatterns))
		return
	}

	sess := s.registry.Get(agentID)
	if sess == nil {
		sendResetAndClose(callerStreamID, v1.CodeAgentOffline, fmt.Sprintf("Target agent '%s' is not connected", agentID))
		return
	}

	if !s.tryAcquireTransferSlot() {
		sendResetAndClose(callerStreamID, v1.CodeMaxStreamsReached, "Maximum concurrent file transfer streams reached")
		return
	}
	var releaseSlotOnce sync.Once
	releaseSlot := func() {
		releaseSlotOnce.Do(s.releaseTransferSlot)
	}
	defer releaseSlot()

	stream, err := sess.OpenStream()
	if err != nil {
		switch {
		case errors.Is(err, registry.ErrMaxStreamsReached):
			sendResetAndClose(callerStreamID, v1.CodeMaxStreamsReached, "Maximum concurrent streams reached")
		case errors.Is(err, registry.ErrAgentOffline):
			sendResetAndClose(callerStreamID, v1.CodeAgentOffline, fmt.Sprintf("Target agent '%s' is not connected", agentID))
		default:
			sendResetAndClose(callerStreamID, v1.CodeInternalError, "Failed to open tunnel stream")
		}
		return
	}

	var remoteEnded atomic.Bool
	var sentResetToAgent atomic.Bool
	defer func() {
		if !remoteEnded.Load() && !sentResetToAgent.Load() {
			stream.TrySendReset(string(v1.CodeTunnelDisconnected), "Caller disconnected")
		}
		stream.Close()
	}()

	var openFrameBytes []byte
	if usedQueryFallback {
		openPayload.AgentID = agentID
		openFrameBytes, err = v1.EncodeJSONFrame(v1.FrameFileOpen, stream.ID, firstFrame.Flags, openPayload)
	} else {
		// Forward original payload bytes untouched so credentials, E2EE handshake,
		// and any forward-compatible fields pass through intact.
		openFrameBytes, err = v1.EncodeFrame(v1.FrameFileOpen, stream.ID, firstFrame.Flags, firstFrame.Payload)
	}
	if err != nil {
		sendResetAndClose(callerStreamID, v1.CodeInternalError, "Failed to encode FILE_OPEN")
		return
	}
	if err := stream.SendData(ctx, openFrameBytes); err != nil {
		sendResetAndClose(callerStreamID, v1.CodeAgentOffline, fmt.Sprintf("Target agent '%s' disconnected", agentID))
		return
	}

	slog.Debug("file transfer stream opened",
		"agentId", agentID,
		"requestId", openPayload.RequestID,
		"direction", openPayload.Direction,
		"tunnelStreamId", stream.ID,
		"generation", sess.Generation,
	)

	bridgeCtx, cancelBridge := context.WithCancel(ctx)
	defer cancelBridge()

	var wg sync.WaitGroup
	wg.Add(2)

	// Tunnel (Agent A) -> Caller (B)
	go func() {
		defer wg.Done()
		defer cancelBridge()

		for {
			msg, err := stream.Next(bridgeCtx)
			if err != nil {
				if !remoteEnded.Load() && errors.Is(err, registry.ErrStreamClosed) {
					sendResetAndClose(callerStreamID, v1.CodeTunnelDisconnected, "Tunnel stream closed")
				}
				return
			}

			if msg.Type == v1.FrameStreamReset {
				remoteEnded.Store(true)
				stream.Close()
				releaseSlot()
				reset := v1.StreamResetPayload{
					Code:   string(v1.CodeInternalError),
					Reason: "Stream reset",
				}
				if msg.Reset != nil {
					reset = *msg.Reset
				}
				if rawReset, encErr := v1.EncodeJSONFrame(v1.FrameStreamReset, callerStreamID, v1.FlagFin, reset); encErr == nil {
					_ = writeCaller(ctx, rawReset)
				}
				_ = conn.Close(websocket.StatusNormalClosure, reset.Code)
				return
			}

			switch msg.Type {
			case v1.FrameFileReady, v1.FrameFileChunk, v1.FrameFileDone, v1.FrameStreamWindow:
				outBytes, encErr := v1.EncodeFrame(msg.Type, callerStreamID, msg.Flags, msg.Payload)
				if encErr != nil {
					return
				}
				if writeErr := writeCaller(bridgeCtx, outBytes); writeErr != nil {
					return
				}
				if msg.Type == v1.FrameFileDone && (msg.Flags&v1.FlagFin) != 0 {
					remoteEnded.Store(true)
					stream.Close()
					releaseSlot()
					_ = conn.Close(websocket.StatusNormalClosure, "file_done")
					return
				}
			}
		}
	}()

	// Caller (B) -> Tunnel (Agent A)
	go func() {
		defer wg.Done()
		defer cancelBridge()

		for {
			mt, raw, readErr := conn.Read(bridgeCtx)
			if readErr != nil {
				return
			}
			if mt != websocket.MessageBinary {
				continue
			}
			frame, decErr := v1.DecodeFrame(raw)
			if decErr != nil {
				sendResetAndClose(callerStreamID, v1.CodeInvalidRequest, "Invalid mirror-v1 frame")
				return
			}

			switch frame.Type {
			case v1.FramePing:
				if frame.StreamID == 0 {
					if pongBytes, encErr := v1.EncodeFrame(v1.FramePong, 0, v1.FlagFin, frame.Payload); encErr == nil {
						_ = writeCaller(bridgeCtx, pongBytes)
					}
				}

			case v1.FrameFileChunk:
				if err := stream.SendFrame(bridgeCtx, v1.FrameFileChunk, frame.Flags, frame.Payload); err != nil {
					return
				}

			case v1.FrameFileDone:
				if err := stream.SendFrame(bridgeCtx, v1.FrameFileDone, frame.Flags, frame.Payload); err != nil {
					return
				}

			case v1.FrameStreamWindow:
				if err := stream.SendFrame(bridgeCtx, v1.FrameStreamWindow, frame.Flags, frame.Payload); err != nil {
					return
				}

			case v1.FrameStreamReset:
				sentResetToAgent.Store(true)
				_ = stream.SendFrame(bridgeCtx, v1.FrameStreamReset, v1.FlagFin, frame.Payload)
				return

			default:
				sendResetAndClose(callerStreamID, v1.CodeInvalidRequest, "Unsupported frame type on file transfer stream")
				return
			}
		}
	}()

	wg.Wait()
}
