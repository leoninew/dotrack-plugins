package registry

import (
	"context"
	"fmt"
	"log/slog"
	"sync"
	"sync/atomic"
	"time"

	"github.com/coder/websocket"

	v1 "github.com/leoninew/dotrack-mirror/relays/mirror-relay/protocol/v1"
)

type AgentSnapshot struct {
	AgentID         string `json:"agentId"`
	Generation      uint64 `json:"generation"`
	OS              string `json:"os"`
	Arch            string `json:"arch"`
	Hostname        string `json:"hostname"`
	WorkDir         string `json:"workDir"`
	AgentVersion    string `json:"agentVersion"`
	ConnectedAt     string `json:"connectedAt"`
	LastHeartbeatAt string `json:"lastHeartbeatAt"`
	ActiveStreams   int    `json:"activeStreams"`
}

type TunnelSession struct {
	AgentID      string
	Generation   uint64
	OS           string
	Arch         string
	Hostname     string
	WorkDir      string
	AgentVersion string
	ConnectedAt  time.Time

	lastHeartbeatUnixNano atomic.Int64

	conn      *websocket.Conn
	cfg       RegistryConfig
	onClose   func(*TunnelSession)
	sessCtx   context.Context
	cancelCtx context.CancelFunc
	controlCh chan []byte
	dataCh    chan []byte
	done      chan struct{}
	closeOnce sync.Once

	streamsMu    sync.Mutex
	streams      map[uint32]*StreamHandle
	nextStreamID atomic.Uint32

	pongMu sync.Mutex
	pongCh chan struct{}

	probeMu       sync.Mutex
	pendingProbes map[string]chan struct{}
	nextProbeID   atomic.Uint64
}

func newTunnelSession(
	hello v1.AuthHelloPayload,
	generation uint64,
	conn *websocket.Conn,
	cfg RegistryConfig,
	onClose func(*TunnelSession),
) *TunnelSession {
	now := time.Now().UTC()
	sessCtx, cancelCtx := context.WithCancel(context.Background())
	s := &TunnelSession{
		AgentID:       hello.AgentID,
		Generation:    generation,
		OS:            hello.OS,
		Arch:          hello.Arch,
		Hostname:      hello.Hostname,
		WorkDir:       hello.WorkDir,
		AgentVersion:  hello.AgentVersion,
		ConnectedAt:   now,
		conn:          conn,
		cfg:           cfg,
		onClose:       onClose,
		sessCtx:       sessCtx,
		cancelCtx:     cancelCtx,
		controlCh:     make(chan []byte, 256),
		dataCh:        make(chan []byte, 1024),
		done:          make(chan struct{}),
		streams:       make(map[uint32]*StreamHandle),
		pendingProbes: make(map[string]chan struct{}),
	}
	s.lastHeartbeatUnixNano.Store(now.UnixNano())
	return s
}

func (s *TunnelSession) Done() <-chan struct{} {
	return s.done
}

func (s *TunnelSession) ActiveStreams() int {
	s.streamsMu.Lock()
	n := len(s.streams)
	s.streamsMu.Unlock()
	return n
}

func (s *TunnelSession) Snapshot() AgentSnapshot {
	lastHB := time.Unix(0, s.lastHeartbeatUnixNano.Load()).UTC()
	return AgentSnapshot{
		AgentID:         s.AgentID,
		Generation:      s.Generation,
		OS:              s.OS,
		Arch:            s.Arch,
		Hostname:        s.Hostname,
		WorkDir:         s.WorkDir,
		AgentVersion:    s.AgentVersion,
		ConnectedAt:     s.ConnectedAt.Format(time.RFC3339),
		LastHeartbeatAt: lastHB.Format(time.RFC3339),
		ActiveStreams:   s.ActiveStreams(),
	}
}

func (s *TunnelSession) Close(code websocket.StatusCode, reason string) {
	s.closeOnce.Do(func() {
		close(s.done)
		if s.onClose != nil {
			s.onClose(s)
		}
		s.failPending()
		if s.conn != nil {
			go func() {
				_ = s.conn.Close(code, reason)
				s.cancelCtx()
			}()
			go func() {
				timer := time.NewTimer(250 * time.Millisecond)
				defer timer.Stop()
				select {
				case <-s.sessCtx.Done():
				case <-timer.C:
					_ = s.conn.CloseNow()
					s.cancelCtx()
				}
			}()
		} else {
			s.cancelCtx()
		}
	})
}

func (s *TunnelSession) failPending() {
	s.probeMu.Lock()
	clear(s.pendingProbes)
	s.probeMu.Unlock()

	s.streamsMu.Lock()
	all := make([]*StreamHandle, 0, len(s.streams))
	for _, st := range s.streams {
		all = append(all, st)
	}
	s.streams = make(map[uint32]*StreamHandle)
	s.streamsMu.Unlock()

	for _, st := range all {
		st.abort(string(v1.CodeTunnelDisconnected), "Tunnel disconnected")
	}
}

func (s *TunnelSession) SendControl(ctx context.Context, frameBytes []byte) error {
	select {
	case <-s.done:
		return ErrAgentOffline
	case <-ctx.Done():
		return ctx.Err()
	case s.controlCh <- frameBytes:
		return nil
	}
}

func (s *TunnelSession) trySendControl(frameBytes []byte) bool {
	select {
	case <-s.done:
		return false
	default:
	}
	select {
	case <-s.done:
		return false
	case s.controlCh <- frameBytes:
		return true
	default:
		return false
	}
}

func (s *TunnelSession) SendData(ctx context.Context, frameBytes []byte) error {
	select {
	case <-s.done:
		return ErrAgentOffline
	case <-ctx.Done():
		return ctx.Err()
	case s.dataCh <- frameBytes:
		return nil
	}
}

func (s *TunnelSession) OpenStream() (*StreamHandle, error) {
	s.streamsMu.Lock()
	defer s.streamsMu.Unlock()
	select {
	case <-s.done:
		return nil, ErrAgentOffline
	default:
	}
	if len(s.streams) >= s.cfg.MaxConcurrentStreams {
		return nil, ErrMaxStreamsReached
	}
	var id uint32
	for {
		id = s.nextStreamID.Add(1)
		if id != 0 && s.streams[id] == nil {
			break
		}
	}
	handle := newStreamHandle(id, s, s.cfg.MaxStreamInbox)
	s.streams[id] = handle
	return handle, nil
}

func (s *TunnelSession) removeStream(id uint32) {
	s.streamsMu.Lock()
	delete(s.streams, id)
	s.streamsMu.Unlock()
}

// Probe sends a correlated PING control frame with a unique opaque nonce
// through the tunnel to the agent and measures the round-trip time until PONG.
func (s *TunnelSession) Probe(ctx context.Context) (time.Duration, error) {
	nonce := fmt.Sprintf("probe:%d", s.nextProbeID.Add(1))
	ch := make(chan struct{})

	s.probeMu.Lock()
	select {
	case <-s.done:
		s.probeMu.Unlock()
		return 0, ErrAgentOffline
	default:
	}
	s.pendingProbes[nonce] = ch
	s.probeMu.Unlock()

	defer func() {
		s.probeMu.Lock()
		delete(s.pendingProbes, nonce)
		s.probeMu.Unlock()
	}()

	pingBytes, err := v1.EncodeFrame(v1.FramePing, 0, v1.FlagFin, []byte(nonce))
	if err != nil {
		return 0, err
	}
	start := time.Now()
	if err := s.SendControl(ctx, pingBytes); err != nil {
		return 0, err
	}

	select {
	case <-ch:
		return time.Since(start), nil
	case <-s.done:
		return 0, ErrAgentOffline
	case <-ctx.Done():
		return 0, ctx.Err()
	}
}

func (s *TunnelSession) run(ctx context.Context) {
	runCtx, cancel := context.WithCancel(ctx)
	stopParent := context.AfterFunc(s.sessCtx, cancel)
	defer func() {
		stopParent()
		cancel()
	}()

	var wg sync.WaitGroup
	wg.Add(3)
	go func() {
		defer wg.Done()
		s.writeLoop(runCtx)
	}()
	go func() {
		defer wg.Done()
		s.heartbeatLoop(runCtx)
	}()
	go func() {
		defer wg.Done()
		s.readLoop(runCtx)
	}()
	wg.Wait()
}

func (s *TunnelSession) writeLoop(ctx context.Context) {
	defer s.Close(websocket.StatusNormalClosure, "writer stopped")
	for {
		// Control queue (streamId == 0 plus EXEC_SIGNAL/STREAM_WINDOW/STREAM_RESET)
		// strictly preempts the data queue on every iteration.
		select {
		case <-s.done:
			return
		case <-ctx.Done():
			return
		case frameBytes := <-s.controlCh:
			if err := s.writeRaw(ctx, frameBytes); err != nil {
				return
			}
		default:
			select {
			case <-s.done:
				return
			case <-ctx.Done():
				return
			case frameBytes := <-s.controlCh:
				if err := s.writeRaw(ctx, frameBytes); err != nil {
					return
				}
			case frameBytes := <-s.dataCh:
				if err := s.writeRaw(ctx, frameBytes); err != nil {
					return
				}
			}
		}
	}
}

func (s *TunnelSession) writeRaw(ctx context.Context, frameBytes []byte) error {
	writeCtx, cancel := context.WithTimeout(ctx, s.cfg.HeartbeatTimeout)
	defer cancel()
	return s.conn.Write(writeCtx, websocket.MessageBinary, frameBytes)
}

func (s *TunnelSession) heartbeatLoop(ctx context.Context) {
	ticker := time.NewTicker(s.cfg.HeartbeatInterval)
	defer ticker.Stop()
	for {
		select {
		case <-s.done:
			return
		case <-ctx.Done():
			return
		case <-ticker.C:
			pongWait := make(chan struct{})
			s.pongMu.Lock()
			s.pongCh = pongWait
			s.pongMu.Unlock()

			pingBytes, err := v1.EncodeFrame(v1.FramePing, 0, v1.FlagFin, nil)
			if err != nil {
				slog.Warn("tunnel ping encode failed", "agentId", s.AgentID, "generation", s.Generation, "err", err)
				return
			}
			if err := s.SendControl(ctx, pingBytes); err != nil {
				return
			}
			timer := time.NewTimer(s.cfg.HeartbeatTimeout)
			select {
			case <-s.done:
				timer.Stop()
				return
			case <-ctx.Done():
				timer.Stop()
				return
			case <-pongWait:
				timer.Stop()
			case <-timer.C:
				slog.Warn("tunnel heartbeat timeout", "agentId", s.AgentID, "generation", s.Generation)
				s.Close(websocket.StatusGoingAway, "heartbeat timeout")
				return
			}
		}
	}
}

func (s *TunnelSession) readLoop(ctx context.Context) {
	defer s.Close(websocket.StatusNormalClosure, "reader closed")
	for {
		msgType, raw, err := s.conn.Read(ctx)
		if err != nil {
			return
		}
		if msgType != websocket.MessageBinary {
			continue
		}
		frame, err := v1.DecodeFrame(raw)
		if err != nil {
			continue
		}
		s.handleFrame(frame)
	}
}

func (s *TunnelSession) handleFrame(frame v1.Frame) {
	switch frame.Type {
	case v1.FramePing:
		s.lastHeartbeatUnixNano.Store(time.Now().UTC().UnixNano())
		pongBytes, err := v1.EncodeFrame(v1.FramePong, 0, v1.FlagFin, frame.Payload)
		if err != nil {
			slog.Warn("tunnel pong encode failed", "agentId", s.AgentID, "err", err)
			return
		}
		if !s.trySendControl(pongBytes) {
			slog.Warn("tunnel control channel full; dropping pong", "agentId", s.AgentID)
		}

	case v1.FramePong:
		s.lastHeartbeatUnixNano.Store(time.Now().UTC().UnixNano())
		if len(frame.Payload) > 0 {
			nonce := string(frame.Payload)
			s.probeMu.Lock()
			probeCh, matched := s.pendingProbes[nonce]
			if matched {
				delete(s.pendingProbes, nonce)
			}
			s.probeMu.Unlock()
			if matched && probeCh != nil {
				close(probeCh)
				return
			}
		}
		s.pongMu.Lock()
		ch := s.pongCh
		s.pongCh = nil
		s.pongMu.Unlock()
		if ch != nil {
			close(ch)
		}

	default:
		if frame.StreamID == 0 {
			return
		}
		s.streamsMu.Lock()
		st := s.streams[frame.StreamID]
		s.streamsMu.Unlock()
		if st == nil {
			return
		}
		switch frame.Type {
		case v1.FrameStreamReset:
			var reset v1.StreamResetPayload
			if payload, err := v1.DecodeJSONPayload[v1.StreamResetPayload](frame); err == nil && payload.Code != "" {
				reset = payload
			} else {
				reset = v1.StreamResetPayload{
					Code:   string(v1.CodeInternalError),
					Reason: "Stream reset",
				}
			}
			s.removeStream(frame.StreamID)
			st.abort(reset.Code, reset.Reason)

		case v1.FrameExecStarted, v1.FrameStdoutData, v1.FrameStderrData, v1.FrameExecExit, v1.FrameStreamWindow:
			if !st.push(StreamMessage{
				Type:    frame.Type,
				Flags:   frame.Flags,
				Payload: frame.Payload,
			}) {
				s.removeStream(frame.StreamID)
				slog.Warn("tunnel stream aborted on inbox overflow", "agentId", s.AgentID, "streamId", frame.StreamID)
				if resetBytes, err := v1.EncodeJSONFrame(v1.FrameStreamReset, frame.StreamID, v1.FlagFin, v1.StreamResetPayload{
					Code:   string(v1.CodeStreamOverflow),
					Reason: "Stream inbox overflow",
				}); err == nil {
					_ = s.trySendControl(resetBytes)
				}
			}
		}
	}
}
