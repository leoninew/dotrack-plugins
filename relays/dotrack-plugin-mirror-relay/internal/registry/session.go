package registry

import (
	"context"
	"fmt"
	"log/slog"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	"github.com/coder/websocket"

	"github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/internal/config"
	v1 "github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/protocol/v1"
)

const maxHeartbeatGraceDeferrals = 3

type AgentSnapshot struct {
	AgentID         string                       `json:"agentId"`
	DeviceID        string                       `json:"deviceId,omitempty"`
	PublicKey       string                       `json:"publicKey,omitempty"`
	Fingerprint     string                       `json:"fingerprint,omitempty"`
	Generation      uint64                       `json:"generation"`
	OS              string                       `json:"os"`
	Arch            string                       `json:"arch"`
	Hostname        string                       `json:"hostname"`
	WorkDir         string                       `json:"workDir"`
	AgentVersion    string                       `json:"agentVersion"`
	ConnectedAt     string                       `json:"connectedAt"`
	LastHeartbeatAt string                       `json:"lastHeartbeatAt"`
	ActiveStreams   int                          `json:"activeStreams"`
	Tags            []string                     `json:"tags,omitempty"`
	Capabilities    *v1.AgentCapabilitiesPayload `json:"capabilities,omitempty"`
}

type TunnelSession struct {
	AgentID      string
	DeviceID     string
	PublicKey    string
	Fingerprint  string
	Generation   uint64
	OS           string
	Arch         string
	Hostname     string
	WorkDir      string
	AgentVersion string
	Tags         []string
	Capabilities *v1.AgentCapabilitiesPayload
	ConnectedAt  time.Time

	lastHeartbeatUnixNano atomic.Int64
	lastActivityUnixNano  atomic.Int64

	conn           *websocket.Conn
	cfg            RegistryConfig
	onClose        func(*TunnelSession)
	onPairDecision func(agentID string, decision v1.PairDecisionPayload)
	sessCtx        context.Context
	cancelCtx      context.CancelFunc
	controlCh      chan []byte
	dataCh         chan []byte
	done           chan struct{}
	closeOnce      sync.Once

	streamsMu    sync.Mutex
	streams      map[uint32]*StreamHandle
	nextStreamID atomic.Uint32

	pongMu sync.Mutex
	pongCh chan struct{}

	probeMu       sync.Mutex
	pendingProbes map[string]chan struct{}
	nextProbeID   atomic.Uint64

	rpcMu              sync.Mutex
	pendingChallenges  map[string]chan v1.DeviceAuthChallengeResultPayload
	pendingExchanges   map[string]chan v1.DeviceAuthExchangeResultPayload
	pendingJobControls map[string]chan v1.JobControlResultPayload
	pendingSelfRevokes map[string]chan v1.GrantSelfRevokeResultPayload
}

func normalizeTags(raw []string) []string {
	if len(raw) == 0 {
		return nil
	}
	out := make([]string, 0, len(raw))
	for _, t := range raw {
		trimmed := strings.TrimSpace(t)
		if trimmed != "" {
			out = append(out, trimmed)
		}
	}
	if len(out) == 0 {
		return nil
	}
	return out
}

func newTunnelSession(
	hello v1.AuthHelloPayload,
	rec config.AgentRecord,
	generation uint64,
	conn *websocket.Conn,
	cfg RegistryConfig,
	onClose func(*TunnelSession),
	onPairDecision func(agentID string, decision v1.PairDecisionPayload),
) *TunnelSession {
	now := time.Now().UTC()
	sessCtx, cancelCtx := context.WithCancel(context.Background())
	s := &TunnelSession{
		AgentID:            hello.AgentID,
		DeviceID:           rec.DeviceID,
		PublicKey:          rec.PublicKey,
		Fingerprint:        rec.Fingerprint,
		Generation:         generation,
		OS:                 hello.OS,
		Arch:               hello.Arch,
		Hostname:           hello.Hostname,
		WorkDir:            hello.WorkDir,
		AgentVersion:       hello.AgentVersion,
		Tags:               normalizeTags(hello.Tags),
		Capabilities:       hello.Capabilities.Clone(),
		ConnectedAt:        now,
		conn:               conn,
		cfg:                cfg,
		onClose:            onClose,
		onPairDecision:     onPairDecision,
		sessCtx:            sessCtx,
		cancelCtx:          cancelCtx,
		controlCh:          make(chan []byte, 256),
		dataCh:             make(chan []byte, 1024),
		done:               make(chan struct{}),
		streams:            make(map[uint32]*StreamHandle),
		pendingProbes:      make(map[string]chan struct{}),
		pendingChallenges:  make(map[string]chan v1.DeviceAuthChallengeResultPayload),
		pendingExchanges:   make(map[string]chan v1.DeviceAuthExchangeResultPayload),
		pendingJobControls: make(map[string]chan v1.JobControlResultPayload),
		pendingSelfRevokes: make(map[string]chan v1.GrantSelfRevokeResultPayload),
	}
	nowNano := now.UnixNano()
	s.lastHeartbeatUnixNano.Store(nowNano)
	s.lastActivityUnixNano.Store(nowNano)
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
	var tags []string
	if len(s.Tags) > 0 {
		tags = append([]string(nil), s.Tags...)
	}
	return AgentSnapshot{
		AgentID:         s.AgentID,
		DeviceID:        s.DeviceID,
		PublicKey:       s.PublicKey,
		Fingerprint:     s.Fingerprint,
		Generation:      s.Generation,
		OS:              s.OS,
		Arch:            s.Arch,
		Hostname:        s.Hostname,
		WorkDir:         s.WorkDir,
		AgentVersion:    s.AgentVersion,
		ConnectedAt:     s.ConnectedAt.Format(time.RFC3339),
		LastHeartbeatAt: lastHB.Format(time.RFC3339),
		ActiveStreams:   s.ActiveStreams(),
		Tags:            tags,
		Capabilities:    s.Capabilities.Clone(),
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

	s.rpcMu.Lock()
	clear(s.pendingChallenges)
	clear(s.pendingExchanges)
	clear(s.pendingJobControls)
	for reqID, ch := range s.pendingSelfRevokes {
		close(ch)
		delete(s.pendingSelfRevokes, reqID)
	}
	s.rpcMu.Unlock()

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

func doControlRPC[Resp any](
	s *TunnelSession,
	ctx context.Context,
	pending map[string]chan Resp,
	frameType v1.FrameType,
	buildPayload func(reqID string) any,
) (Resp, error) {
	var zero Resp
	reqID := v1.NewRPCRequestID()
	ch := make(chan Resp, 1)

	s.rpcMu.Lock()
	select {
	case <-s.done:
		s.rpcMu.Unlock()
		return zero, ErrAgentOffline
	default:
	}
	pending[reqID] = ch
	s.rpcMu.Unlock()

	defer func() {
		s.rpcMu.Lock()
		delete(pending, reqID)
		s.rpcMu.Unlock()
	}()

	frameBytes, err := v1.EncodeJSONFrame(frameType, 0, v1.FlagFin, buildPayload(reqID))
	if err != nil {
		return zero, err
	}
	if err := s.SendControl(ctx, frameBytes); err != nil {
		return zero, err
	}
	select {
	case <-s.done:
		return zero, ErrAgentOffline
	case <-ctx.Done():
		return zero, ctx.Err()
	case res, ok := <-ch:
		if !ok {
			return zero, ErrAgentOffline
		}
		return res, nil
	}
}

func dispatchControlRPC[Resp any](
	s *TunnelSession,
	pending map[string]chan Resp,
	frame v1.Frame,
	requestID func(Resp) string,
) {
	res, err := v1.DecodeJSONPayload[Resp](frame)
	if err != nil {
		return
	}
	reqID := requestID(res)
	if reqID == "" {
		return
	}
	s.rpcMu.Lock()
	ch := pending[reqID]
	if ch != nil {
		select {
		case ch <- res:
		default:
		}
	}
	s.rpcMu.Unlock()
}

func (s *TunnelSession) SendPairRequest(ctx context.Context, req v1.PairRequestPayload) error {
	frameBytes, err := v1.EncodeJSONFrame(v1.FramePairRequest, 0, v1.FlagFin, req)
	if err != nil {
		return err
	}
	return s.SendControl(ctx, frameBytes)
}

func (s *TunnelSession) RequestDeviceAuthChallenge(
	ctx context.Context,
	agentID, clientDeviceID string,
) (v1.DeviceAuthChallengeResultPayload, error) {
	return doControlRPC(s, ctx, s.pendingChallenges, v1.FrameDeviceAuthChallenge, func(reqID string) any {
		return v1.DeviceAuthChallengePayload{
			RequestID:      reqID,
			AgentID:        agentID,
			ClientDeviceID: clientDeviceID,
		}
	})
}

func (s *TunnelSession) RequestDeviceAuthExchange(
	ctx context.Context,
	agentID, challengeID, clientDeviceID, signature string,
) (v1.DeviceAuthExchangeResultPayload, error) {
	return doControlRPC(s, ctx, s.pendingExchanges, v1.FrameDeviceAuthExchange, func(reqID string) any {
		return v1.DeviceAuthExchangePayload{
			RequestID:      reqID,
			AgentID:        agentID,
			ChallengeID:    challengeID,
			ClientDeviceID: clientDeviceID,
			Signature:      signature,
		}
	})
}

func (s *TunnelSession) RequestJobControl(
	ctx context.Context,
	req v1.JobControlPayload,
) (v1.JobControlResultPayload, error) {
	return doControlRPC(s, ctx, s.pendingJobControls, v1.FrameJobControl, func(reqID string) any {
		req.RequestID = reqID
		return req
	})
}

func (s *TunnelSession) RequestGrantSelfRevoke(
	ctx context.Context,
	req v1.GrantSelfRevokePayload,
) (v1.GrantSelfRevokeResultPayload, error) {
	return doControlRPC(s, ctx, s.pendingSelfRevokes, v1.FrameGrantSelfRevoke, func(reqID string) any {
		req.RequestID = reqID
		return req
	})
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
	writeCtx, cancel := context.WithTimeout(ctx, s.cfg.HeartbeatTimeout*3)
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

			clearPongWait := func() {
				s.pongMu.Lock()
				if s.pongCh == pongWait {
					s.pongCh = nil
				}
				s.pongMu.Unlock()
			}

			pingBytes, err := v1.EncodeFrame(v1.FramePing, 0, v1.FlagFin, nil)
			if err != nil {
				clearPongWait()
				slog.Warn("tunnel ping encode failed", "agentId", s.AgentID, "generation", s.Generation, "err", err)
				return
			}
			if err := s.SendControl(ctx, pingBytes); err != nil {
				clearPongWait()
				return
			}

			timer := time.NewTimer(s.cfg.HeartbeatTimeout)
			deferrals := 0
		waitPong:
			for {
				select {
				case <-s.done:
					timer.Stop()
					clearPongWait()
					return
				case <-ctx.Done():
					timer.Stop()
					clearPongWait()
					return
				case <-pongWait:
					timer.Stop()
					break waitPong
				case <-timer.C:
					lastActivity := time.Unix(0, s.lastActivityUnixNano.Load()).UTC()
					if time.Since(lastActivity) < s.cfg.HeartbeatTimeout && deferrals < maxHeartbeatGraceDeferrals {
						deferrals++
						slog.Debug("tunnel heartbeat deferred due to recent inbound activity",
							"agentId", s.AgentID,
							"generation", s.Generation,
							"deferral", deferrals,
							"maxDeferrals", maxHeartbeatGraceDeferrals,
							"sinceLastActivityMs", time.Since(lastActivity).Milliseconds(),
						)
						timer.Reset(s.cfg.HeartbeatTimeout)
						continue
					}
					clearPongWait()
					slog.Warn("tunnel heartbeat timeout",
						"agentId", s.AgentID,
						"generation", s.Generation,
						"deferrals", deferrals,
					)
					s.Close(websocket.StatusGoingAway, "heartbeat timeout")
					return
				}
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
		s.lastActivityUnixNano.Store(time.Now().UTC().UnixNano())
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

	case v1.FramePairDecision:
		decision, err := v1.DecodeJSONPayload[v1.PairDecisionPayload](frame)
		if err != nil || decision.RequestID == "" {
			return
		}
		if s.onPairDecision != nil {
			s.onPairDecision(s.AgentID, decision)
		}

	case v1.FrameDeviceAuthChallengeResult:
		dispatchControlRPC(s, s.pendingChallenges, frame, func(r v1.DeviceAuthChallengeResultPayload) string {
			return r.RequestID
		})

	case v1.FrameDeviceAuthExchangeResult:
		dispatchControlRPC(s, s.pendingExchanges, frame, func(r v1.DeviceAuthExchangeResultPayload) string {
			return r.RequestID
		})

	case v1.FrameJobControlResult:
		dispatchControlRPC(s, s.pendingJobControls, frame, func(r v1.JobControlResultPayload) string {
			return r.RequestID
		})

	case v1.FrameGrantSelfRevokeResult:
		dispatchControlRPC(s, s.pendingSelfRevokes, frame, func(r v1.GrantSelfRevokeResultPayload) string {
			return r.RequestID
		})

	case v1.FrameGrantRevoked:
		payload, err := v1.DecodeJSONPayload[v1.GrantRevokedPayload](frame)
		if err != nil || payload.GrantID == "" {
			return
		}
		s.streamsMu.Lock()
		var matched []*StreamHandle
		for id, st := range s.streams {
			if st.GrantID() == payload.GrantID {
				matched = append(matched, st)
				delete(s.streams, id)
			}
		}
		s.streamsMu.Unlock()

		for _, st := range matched {
			st.abort(string(v1.CodeDeviceRevoked), "Device authorization revoked")
		}
		slog.Info("tunnel grant revoked",
			"agentId", s.AgentID,
			"grantId", payload.GrantID,
			"closedStreams", len(matched),
		)
		ackBytes, err := v1.EncodeJSONFrame(v1.FrameGrantRevokedAck, 0, v1.FlagFin, v1.GrantRevokedAckPayload{
			GrantID:       payload.GrantID,
			ClosedStreams: len(matched),
		})
		if err != nil {
			slog.Warn("tunnel grant_revoked_ack encode failed", "agentId", s.AgentID, "grantId", payload.GrantID, "err", err)
			return
		}
		if !s.trySendControl(ackBytes) {
			slog.Warn("tunnel control channel full; dropping grant_revoked_ack", "agentId", s.AgentID, "grantId", payload.GrantID)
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

		case v1.FrameExecStarted:
			if started, err := v1.DecodeJSONPayload[v1.ExecStartedPayload](frame); err == nil && started.GrantID != "" {
				st.SetGrantID(started.GrantID)
			}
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

		case v1.FrameFileReady:
			if ready, err := v1.DecodeJSONPayload[v1.FileReadyPayload](frame); err == nil && ready.GrantID != "" {
				st.SetGrantID(ready.GrantID)
			}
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

		case v1.FrameStdoutData, v1.FrameStderrData, v1.FrameExecExit, v1.FrameStreamWindow,
			v1.FrameFileChunk, v1.FrameFileDone:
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
