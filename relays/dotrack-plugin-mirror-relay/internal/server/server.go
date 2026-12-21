package server

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"log/slog"
	"net"
	"net/http"
	"strings"
	"time"

	"github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/internal/config"
	"github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/internal/pairing"
	"github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/internal/registry"
	v1 "github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/protocol/v1"
)

type RelayServer struct {
	cfg         config.Config
	store       *config.AgentStore
	registry    *registry.Registry
	broker      *pairing.Broker
	transferSem chan struct{}
	version     string
	handler     http.Handler
}

func New(cfg config.Config, store *config.AgentStore, version string) (*RelayServer, error) {
	if err := cfg.Validate(); err != nil {
		return nil, err
	}
	if store == nil {
		return nil, errors.New("agent store is required")
	}
	if strings.TrimSpace(version) == "" {
		version = "dev"
	}

	s := &RelayServer{
		cfg:         cfg,
		store:       store,
		transferSem: make(chan struct{}, cfg.MaxTransferStreams),
		version:     version,
	}
	s.registry = registry.NewRegistry(
		store,
		registry.RegistryConfig{
			HeartbeatInterval:    cfg.HeartbeatInterval,
			HeartbeatTimeout:     cfg.HeartbeatTimeout,
			MaxConcurrentStreams: cfg.MaxConcurrentStreams,
			StreamWindowBytes:    cfg.StreamWindowBytes,
			AutoRegister:         cfg.AutoRegister,
			MaxAgents:            cfg.MaxAgents,
		},
	)
	s.broker = pairing.NewBroker(&s.cfg, s.registry)
	s.registry.SetPairDecisionHandler(s.broker.HandlePairDecision)
	s.handler = http.HandlerFunc(s.route)
	return s, nil
}

func (s *RelayServer) Handler() http.Handler {
	return s.handler
}

func (s *RelayServer) Registry() *registry.Registry {
	return s.registry
}

func (s *RelayServer) Broker() *pairing.Broker {
	return s.broker
}

func (s *RelayServer) ActiveTransferStreams() int {
	return len(s.transferSem)
}

func (s *RelayServer) tryAcquireTransferSlot() bool {
	select {
	case s.transferSem <- struct{}{}:
		return true
	default:
		return false
	}
}

func (s *RelayServer) releaseTransferSlot() {
	select {
	case <-s.transferSem:
	default:
	}
}

func (s *RelayServer) Close() {
	if s.broker != nil {
		s.broker.Close()
	}
	s.registry.CloseAll()
}

func (s *RelayServer) ListenAndServe(ctx context.Context) error {
	return s.ListenAndServeWithReady(ctx, nil)
}

func (s *RelayServer) ListenAndServeWithReady(ctx context.Context, onReady func(addr string)) error {
	ln, err := net.Listen("tcp", s.cfg.ListenAddr)
	if err != nil {
		return err
	}
	actualAddr := ln.Addr().String()
	slog.Info("dotrack-plugin-mirror-relay listening",
		"addr", actualAddr,
		"mode", s.cfg.Mode(),
		"version", s.version,
		"publicOrigin", s.cfg.PublicOrigin,
		"autoRegister", s.cfg.AutoRegister,
		"maxAgents", s.cfg.MaxAgents,
	)
	if onReady != nil {
		onReady(actualAddr)
	}

	srv := &http.Server{
		Handler:           s.handler,
		ReadHeaderTimeout: 10 * time.Second,
	}

	errCh := make(chan error, 1)
	go func() {
		var serveErr error
		if s.cfg.HasDirectTLS() {
			serveErr = srv.ServeTLS(ln, s.cfg.TLS.CertFile, s.cfg.TLS.KeyFile)
		} else {
			serveErr = srv.Serve(ln)
		}
		if serveErr != nil && !errors.Is(serveErr, http.ErrServerClosed) {
			errCh <- serveErr
			return
		}
		errCh <- nil
	}()

	select {
	case serveErr := <-errCh:
		s.Close()
		return serveErr
	case <-ctx.Done():
		shutdownCtx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
		_ = srv.Shutdown(shutdownCtx)
		cancel()
		s.Close()
		return <-errCh
	}
}

func (s *RelayServer) route(w http.ResponseWriter, r *http.Request) {
	path := r.URL.Path

	if path == "/healthz" {
		if r.Method != http.MethodGet && r.Method != http.MethodHead {
			v1.WriteJSONError(w, http.StatusMethodNotAllowed, v1.CodeInvalidRequest, "Method not allowed")
			return
		}
		s.handleHealthz(w, r)
		return
	}

	if s.cfg.TrustedProxy && r.TLS == nil {
		if !s.cfg.IsTrustedPeer(r) {
			v1.WriteJSONError(w, http.StatusForbidden, v1.CodeUnauthorized, "Request peer is not in trustedProxyCidrs")
			return
		}
		if !s.cfg.IsSecureRequest(r) {
			v1.WriteJSONError(w, http.StatusForbidden, v1.CodeUnauthorized, "HTTPS is required via trusted proxy")
			return
		}
	}

	switch {
	case path == "/v1/agents":
		if r.Method != http.MethodGet {
			v1.WriteJSONError(w, http.StatusMethodNotAllowed, v1.CodeInvalidRequest, "Method not allowed")
			return
		}
		s.handleListAgents(w, r)
	case strings.HasPrefix(path, "/v1/agents/"):
		if r.Method != http.MethodGet {
			v1.WriteJSONError(w, http.StatusMethodNotAllowed, v1.CodeInvalidRequest, "Method not allowed")
			return
		}
		agentID := strings.TrimPrefix(path, "/v1/agents/")
		if agentID == "" || strings.Contains(agentID, "/") {
			v1.WriteJSONError(w, http.StatusNotFound, v1.CodeInvalidRequest, "Not found")
			return
		}
		s.handleGetAgent(w, r, agentID)
	case path == "/v1/jobs":
		if r.Method != http.MethodPost {
			v1.WriteJSONError(w, http.StatusMethodNotAllowed, v1.CodeInvalidRequest, "Method not allowed")
			return
		}
		s.handleJobControl(w, r)
	case path == "/v1/pairings":
		if r.Method != http.MethodPost {
			v1.WriteJSONError(w, http.StatusMethodNotAllowed, v1.CodeInvalidRequest, "Method not allowed")
			return
		}
		s.broker.HandleCreatePairing(w, r)
	case strings.HasPrefix(path, "/v1/pairings/"):
		if r.Method != http.MethodGet {
			v1.WriteJSONError(w, http.StatusMethodNotAllowed, v1.CodeInvalidRequest, "Method not allowed")
			return
		}
		requestID := strings.TrimPrefix(path, "/v1/pairings/")
		if requestID == "" || strings.Contains(requestID, "/") {
			v1.WriteJSONError(w, http.StatusNotFound, v1.CodePairingExpired, "Pairing request not found or expired")
			return
		}
		s.broker.HandleGetPairing(w, r, requestID)
	case path == "/v1/auth/challenge":
		if r.Method != http.MethodPost {
			v1.WriteJSONError(w, http.StatusMethodNotAllowed, v1.CodeInvalidRequest, "Method not allowed")
			return
		}
		s.broker.HandleDeviceAuthChallenge(w, r)
	case path == "/v1/auth/exchange":
		if r.Method != http.MethodPost {
			v1.WriteJSONError(w, http.StatusMethodNotAllowed, v1.CodeInvalidRequest, "Method not allowed")
			return
		}
		s.broker.HandleDeviceAuthExchange(w, r)
	case path == "/v1/auth/revoke":
		if r.Method != http.MethodPost {
			v1.WriteJSONError(w, http.StatusMethodNotAllowed, v1.CodeInvalidRequest, "Method not allowed")
			return
		}
		s.broker.HandleSelfRevoke(w, r)
	case path == "/tunnel/v1":
		if r.Method != http.MethodGet {
			v1.WriteJSONError(w, http.StatusMethodNotAllowed, v1.CodeInvalidRequest, "Method not allowed")
			return
		}
		s.registry.HandleTunnel(w, r)
	case path == "/exec/v1":
		if r.Method != http.MethodGet {
			v1.WriteJSONError(w, http.StatusMethodNotAllowed, v1.CodeInvalidRequest, "Method not allowed")
			return
		}
		s.handleExec(w, r)
	default:
		v1.WriteJSONError(w, http.StatusNotFound, v1.CodeInvalidRequest, "Not found")
	}
}

type healthzResponse struct {
	Status       string `json:"status"`
	Mode         string `json:"mode"`
	Version      string `json:"version"`
	OnlineAgents int    `json:"onlineAgents"`
}

func (s *RelayServer) handleHealthz(w http.ResponseWriter, _ *http.Request) {
	w.Header().Set("Content-Type", "application/json; charset=utf-8")
	w.WriteHeader(http.StatusOK)
	_ = json.NewEncoder(w).Encode(healthzResponse{
		Status:       "ok",
		Mode:         s.cfg.Mode(),
		Version:      s.version,
		OnlineAgents: s.registry.OnlineCount(),
	})
}

type agentsListResponse struct {
	Agents []registry.AgentSnapshot `json:"agents"`
}

type agentDetailResponse struct {
	Agent registry.AgentSnapshot `json:"agent"`
}

func (s *RelayServer) authorizeAgentReadAPI(r *http.Request) bool {
	if token, ok := extractBearerToken(r.Header.Get("Authorization")); ok {
		if config.VerifyAPIToken(token, s.cfg.APIToken) {
			return true
		}
	}
	agentID := strings.TrimSpace(r.Header.Get(v1.HeaderAgentID))
	deviceID := strings.TrimSpace(r.Header.Get(v1.HeaderDeviceID))
	timestamp := strings.TrimSpace(r.Header.Get(v1.HeaderTimestamp))
	signature := strings.TrimSpace(r.Header.Get(v1.HeaderSignature))
	if agentID != "" && deviceID != "" && timestamp != "" && signature != "" {
		return s.store.VerifySignedAPIRequest(r.Method, r.URL.Path, agentID, deviceID, timestamp, signature, time.Now().UTC())
	}
	return false
}

func (s *RelayServer) handleListAgents(w http.ResponseWriter, r *http.Request) {
	if !s.authorizeAgentReadAPI(r) {
		w.Header().Set("WWW-Authenticate", `Bearer realm="dotrack-plugin-mirror-relay"`)
		v1.WriteJSONError(w, http.StatusUnauthorized, v1.CodeUnauthorized, "Missing or invalid bearer token or device signature")
		return
	}

	agents := s.registry.ListOnline()
	tagFilter := strings.TrimSpace(r.URL.Query().Get("tag"))
	if tagFilter != "" {
		filtered := make([]registry.AgentSnapshot, 0, len(agents))
		for _, a := range agents {
			if hasTagFold(a.Tags, tagFilter) {
				filtered = append(filtered, a)
			}
		}
		agents = filtered
	}
	if agents == nil {
		agents = []registry.AgentSnapshot{}
	}
	w.Header().Set("Content-Type", "application/json; charset=utf-8")
	w.WriteHeader(http.StatusOK)
	_ = json.NewEncoder(w).Encode(agentsListResponse{Agents: agents})
}

func (s *RelayServer) handleGetAgent(w http.ResponseWriter, r *http.Request, agentID string) {
	if !s.authorizeAgentReadAPI(r) {
		w.Header().Set("WWW-Authenticate", `Bearer realm="dotrack-plugin-mirror-relay"`)
		v1.WriteJSONError(w, http.StatusUnauthorized, v1.CodeUnauthorized, "Missing or invalid bearer token or device signature")
		return
	}

	if !v1.IsValidAgentID(agentID) {
		v1.WriteJSONError(w, http.StatusBadRequest, v1.CodeInvalidAgentID, "Invalid agentId format")
		return
	}
	sess := s.registry.Get(agentID)
	if sess == nil {
		v1.WriteJSONError(w, http.StatusNotFound, v1.CodeAgentOffline, fmt.Sprintf("Target agent '%s' is not connected", agentID))
		return
	}
	w.Header().Set("Content-Type", "application/json; charset=utf-8")
	w.WriteHeader(http.StatusOK)
	_ = json.NewEncoder(w).Encode(agentDetailResponse{Agent: sess.Snapshot()})
}

func hasTagFold(tags []string, target string) bool {
	for _, t := range tags {
		if strings.EqualFold(t, target) {
			return true
		}
	}
	return false
}

func extractBearerToken(header string) (string, bool) {
	header = strings.TrimSpace(header)
	if len(header) < len("Bearer ") {
		return "", false
	}
	if !strings.EqualFold(header[:len("Bearer ")], "Bearer ") {
		return "", false
	}
	token := strings.TrimSpace(header[len("Bearer "):])
	if token == "" {
		return "", false
	}
	return token, true
}
