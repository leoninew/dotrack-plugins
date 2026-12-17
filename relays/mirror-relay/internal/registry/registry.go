package registry

import (
	"context"
	"errors"
	"fmt"
	"log/slog"
	"net/http"
	"sort"
	"sync"
	"time"

	"github.com/coder/websocket"

	v1 "github.com/leoninew/dotrack-mirror/relays/mirror-relay/protocol/v1"
)

var (
	ErrAgentOffline      = errors.New("agent offline")
	ErrMaxStreamsReached = errors.New("maximum concurrent streams reached")
	ErrStreamClosed      = errors.New("stream closed")
)

type AgentVerifier interface {
	HasActiveAgent(agentID string) bool
	AuthenticateOrRegister(agentID, secret string, autoRegister bool, maxAgents int) bool
}

type RegistryConfig struct {
	HeartbeatInterval    time.Duration
	HeartbeatTimeout     time.Duration
	MaxConcurrentStreams int
	StreamWindowBytes    int
	MaxStreamInbox       int
	AutoRegister         bool
	MaxAgents            int
}

type Registry struct {
	verifier       AgentVerifier
	cfg            RegistryConfig
	onPairDecision func(agentID string, decision v1.PairDecisionPayload)

	mu          sync.RWMutex
	tunnels     map[string]*TunnelSession
	generations map[string]uint64
}

func (r *Registry) SetPairDecisionHandler(fn func(agentID string, decision v1.PairDecisionPayload)) {
	r.mu.Lock()
	r.onPairDecision = fn
	r.mu.Unlock()
}

func NewRegistry(verifier AgentVerifier, cfg RegistryConfig) *Registry {
	if cfg.HeartbeatInterval <= 0 {
		cfg.HeartbeatInterval = v1.HeartbeatInterval
	}
	if cfg.HeartbeatTimeout <= 0 {
		cfg.HeartbeatTimeout = v1.HeartbeatTimeout
	}
	if cfg.MaxConcurrentStreams <= 0 {
		cfg.MaxConcurrentStreams = v1.MaxConcurrentStreams
	}
	if cfg.StreamWindowBytes <= 0 {
		cfg.StreamWindowBytes = v1.StreamWindowBytes
	}
	if cfg.MaxStreamInbox <= 0 {
		cfg.MaxStreamInbox = DefaultMaxStreamInbox
	}
	return &Registry{
		verifier:    verifier,
		cfg:         cfg,
		tunnels:     make(map[string]*TunnelSession),
		generations: make(map[string]uint64),
	}
}

func (r *Registry) Get(agentID string) *TunnelSession {
	r.mu.RLock()
	defer r.mu.RUnlock()
	return r.tunnels[agentID]
}

func (r *Registry) OnlineCount() int {
	r.mu.RLock()
	n := len(r.tunnels)
	r.mu.RUnlock()
	return n
}

func (r *Registry) ListOnline() []AgentSnapshot {
	r.mu.RLock()
	sessions := make([]*TunnelSession, 0, len(r.tunnels))
	for _, s := range r.tunnels {
		sessions = append(sessions, s)
	}
	r.mu.RUnlock()

	out := make([]AgentSnapshot, 0, len(sessions))
	for _, s := range sessions {
		out = append(out, s.Snapshot())
	}
	sort.Slice(out, func(i, j int) bool {
		return out[i].AgentID < out[j].AgentID
	})
	return out
}

func (r *Registry) CloseAll() {
	r.mu.Lock()
	all := make([]*TunnelSession, 0, len(r.tunnels))
	for id, sess := range r.tunnels {
		all = append(all, sess)
		delete(r.tunnels, id)
	}
	r.mu.Unlock()
	for _, sess := range all {
		sess.Close(websocket.StatusGoingAway, "Relay shutting down")
	}
}

func (r *Registry) HandleTunnel(w http.ResponseWriter, req *http.Request) {
	conn, err := websocket.Accept(w, req, &websocket.AcceptOptions{
		InsecureSkipVerify: true,
	})
	if err != nil {
		return
	}
	conn.SetReadLimit(v1.MaxWSMessageSize)

	authCtx, cancelAuth := context.WithTimeout(req.Context(), r.cfg.HeartbeatTimeout)
	msgType, rawHello, err := conn.Read(authCtx)
	cancelAuth()
	if err != nil || msgType != websocket.MessageBinary {
		slog.Warn("tunnel handshake rejected", "remoteAddr", req.RemoteAddr, "reason", "missing_auth_hello", "err", err)
		_ = conn.Close(websocket.StatusPolicyViolation, "missing auth_hello")
		return
	}
	helloFrame, err := v1.DecodeFrame(rawHello)
	if err != nil || helloFrame.Type != v1.FrameAuthHello || helloFrame.StreamID != 0 {
		slog.Warn("tunnel handshake rejected", "remoteAddr", req.RemoteAddr, "reason", "invalid_auth_frame")
		r.rejectAuth(req.Context(), conn, v1.CodeInvalidRequest, "Expected AUTH_HELLO control frame")
		return
	}
	hello, err := v1.DecodeJSONPayload[v1.AuthHelloPayload](helloFrame)
	if err != nil {
		slog.Warn("tunnel handshake rejected", "remoteAddr", req.RemoteAddr, "reason", "malformed_auth_hello")
		r.rejectAuth(req.Context(), conn, v1.CodeInvalidRequest, "Malformed AUTH_HELLO payload")
		return
	}
	if hello.ProtocolVersion != 0 && hello.ProtocolVersion != int(v1.Version) {
		slog.Warn("tunnel handshake rejected", "agentId", hello.AgentID, "protocolVersion", hello.ProtocolVersion, "reason", "unsupported_protocol_version")
		r.rejectAuth(req.Context(), conn, v1.CodeInvalidRequest, "Unsupported protocol version")
		return
	}
	if !v1.IsValidAgentID(hello.AgentID) {
		slog.Warn("tunnel handshake rejected", "agentId", hello.AgentID, "reason", "invalid_agent_id")
		r.rejectAuth(req.Context(), conn, v1.CodeInvalidAgentID, "Invalid agentId format")
		return
	}
	if !r.verifier.AuthenticateOrRegister(hello.AgentID, hello.AgentSecret, r.cfg.AutoRegister, r.cfg.MaxAgents) {
		r.rejectAuth(req.Context(), conn, v1.CodeAuthFailed, "Invalid agent credentials")
		return
	}

	r.mu.Lock()
	r.generations[hello.AgentID]++
	gen := r.generations[hello.AgentID]
	previous := r.tunnels[hello.AgentID]
	agentID := hello.AgentID
	onPairDecision := r.onPairDecision
	session := newTunnelSession(hello, gen, conn, r.cfg, func(closed *TunnelSession) {
		r.removeIfMatch(agentID, closed)
	}, onPairDecision)
	r.tunnels[agentID] = session
	r.mu.Unlock()

	if previous != nil {
		previous.Close(websocket.StatusCode(4001), "Superseded by new tunnel generation")
	}

	hbIntervalSec := int(r.cfg.HeartbeatInterval / time.Second)
	if hbIntervalSec <= 0 {
		hbIntervalSec = 1
	}
	hbTimeoutSec := int(r.cfg.HeartbeatTimeout / time.Second)
	if hbTimeoutSec <= 0 {
		hbTimeoutSec = 1
	}

	authOK, err := v1.EncodeJSONFrame(v1.FrameAuthOK, 0, v1.FlagFin, v1.AuthOKPayload{
		AgentID:              hello.AgentID,
		Generation:           gen,
		HeartbeatIntervalSec: hbIntervalSec,
		HeartbeatTimeoutSec:  hbTimeoutSec,
		StreamWindowBytes:    r.cfg.StreamWindowBytes,
		MaxChunkBytes:        v1.MaxChunkBytes,
	})
	if err != nil {
		slog.Warn("tunnel auth_ok encode failed", "agentId", hello.AgentID, "generation", gen, "err", err)
		session.Close(websocket.StatusInternalError, "failed encoding auth_ok")
		r.removeIfMatch(hello.AgentID, session)
		return
	}
	if err := session.SendControl(req.Context(), authOK); err != nil {
		slog.Warn("tunnel auth_ok send failed", "agentId", hello.AgentID, "generation", gen, "err", err)
		session.Close(websocket.StatusInternalError, "failed sending auth_ok")
		r.removeIfMatch(hello.AgentID, session)
		return
	}

	slog.Info("tunnel connected",
		"agentId", hello.AgentID,
		"generation", gen,
		"os", hello.OS,
		"arch", hello.Arch,
		"remoteAddr", req.RemoteAddr,
		"replacedPrevious", previous != nil,
	)

	defer func() {
		session.Close(websocket.StatusNormalClosure, "session ended")
		r.removeIfMatch(hello.AgentID, session)
		slog.Info("tunnel disconnected", "agentId", hello.AgentID, "generation", gen)
	}()

	session.run(req.Context())
}

func (r *Registry) removeIfMatch(agentID string, session *TunnelSession) {
	r.mu.Lock()
	if r.tunnels[agentID] == session {
		delete(r.tunnels, agentID)
	}
	r.mu.Unlock()
}

func (r *Registry) rejectAuth(ctx context.Context, conn *websocket.Conn, code v1.ErrorCode, message string) {
	errBytes, err := v1.EncodeJSONFrame(v1.FrameAuthError, 0, v1.FlagFin, v1.AuthErrorPayload{
		Code:    string(code),
		Message: message,
	})
	if err == nil {
		writeCtx, cancel := context.WithTimeout(ctx, r.cfg.HeartbeatTimeout)
		_ = conn.Write(writeCtx, websocket.MessageBinary, errBytes)
		cancel()
	}
	_ = conn.Close(websocket.StatusCode(4401), fmt.Sprintf("%s: %s", code, message))
}
