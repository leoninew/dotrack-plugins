package config

import (
	"crypto/rand"
	"crypto/sha256"
	"crypto/subtle"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"log/slog"
	"os"
	"path/filepath"
	"runtime"
	"sort"
	"strings"
	"sync"
	"time"

	v1 "github.com/leoninew/dotrack-mirror/relays/mirror-relay/protocol/v1"
)

const (
	agentStoreVersion  = 1
	sha256Prefix       = "sha256:"
	MinAgentSecretLen  = 16
)

var (
	ErrAgentExists   = errors.New("agent already exists")
	ErrAgentNotFound = errors.New("agent not found")
	ErrAgentRevoked  = errors.New("agent is revoked")
	ErrInvalidAgent  = errors.New("invalid agent identifier")
	ErrWeakSecret    = errors.New("agent secret must be at least 16 characters")
)

type AgentRecord struct {
	AgentID    string     `json:"agentId"`
	SecretHash string     `json:"secretHash"`
	Revoked    bool       `json:"revoked,omitempty"`
	CreatedAt  time.Time  `json:"createdAt"`
	UpdatedAt  time.Time  `json:"updatedAt"`
	RevokedAt  *time.Time `json:"revokedAt,omitempty"`
}

type AgentSummary struct {
	AgentID          string     `json:"agentId"`
	Status           string     `json:"status"`
	CreatedAt        time.Time  `json:"createdAt"`
	UpdatedAt        time.Time  `json:"updatedAt"`
	RevokedAt        *time.Time `json:"revokedAt,omitempty"`
	SecretDigestHint string     `json:"secretDigestHint"`
}

type AgentConnectConfig struct {
	RelayURL    string `json:"relayUrl"`
	AgentID     string `json:"agentId"`
	AgentSecret string `json:"agentSecret"`
}

type persistedAgents struct {
	Version int                    `json:"version"`
	Agents  map[string]AgentRecord `json:"agents"`
}

type AgentStore struct {
	mu     sync.RWMutex
	path   string
	agents map[string]AgentRecord
}

func NewMemoryAgentStore(initial map[string]string) (*AgentStore, error) {
	store := &AgentStore{
		agents: make(map[string]AgentRecord),
	}
	now := time.Now().UTC()
	for id, secret := range initial {
		if !v1.IsValidAgentID(id) {
			return nil, fmt.Errorf("%w: %s", ErrInvalidAgent, id)
		}
		if strings.TrimSpace(secret) == "" {
			return nil, fmt.Errorf("empty secret for agent %s", id)
		}
		store.agents[id] = AgentRecord{
			AgentID:    id,
			SecretHash: HashSecret(secret),
			CreatedAt:  now,
			UpdatedAt:  now,
		}
	}
	return store, nil
}

func OpenAgentStore(path string) (*AgentStore, error) {
	absPath, err := filepath.Abs(path)
	if err != nil {
		return nil, fmt.Errorf("resolve agents file path: %w", err)
	}
	store := &AgentStore{
		path:   absPath,
		agents: make(map[string]AgentRecord),
	}
	if err := store.Reload(); err != nil {
		return nil, err
	}
	return store, nil
}

func (s *AgentStore) Reload() error {
	if s.path == "" {
		return nil
	}
	raw, err := os.ReadFile(s.path)
	if errors.Is(err, os.ErrNotExist) {
		s.mu.Lock()
		s.agents = make(map[string]AgentRecord)
		s.mu.Unlock()
		return nil
	}
	if err != nil {
		return fmt.Errorf("read agents file: %w", err)
	}
	if len(strings.TrimSpace(string(raw))) == 0 {
		s.mu.Lock()
		s.agents = make(map[string]AgentRecord)
		s.mu.Unlock()
		return nil
	}
	var parsed persistedAgents
	if err := json.Unmarshal(raw, &parsed); err != nil {
		return fmt.Errorf("parse agents file: %w", err)
	}
	loaded := make(map[string]AgentRecord, len(parsed.Agents))
	for id, rec := range parsed.Agents {
		if rec.AgentID == "" {
			rec.AgentID = id
		}
		if !v1.IsValidAgentID(rec.AgentID) {
			return fmt.Errorf("%w: %s", ErrInvalidAgent, rec.AgentID)
		}
		if _, err := parseDigestHex(rec.SecretHash); err != nil {
			return fmt.Errorf("invalid digest for agent %s: %w", rec.AgentID, err)
		}
		loaded[rec.AgentID] = rec
	}
	s.mu.Lock()
	s.agents = loaded
	s.mu.Unlock()
	return nil
}

func (s *AgentStore) Add(agentID, relayURL string) (AgentConnectConfig, error) {
	secret, err := GenerateSecret()
	if err != nil {
		return AgentConnectConfig{}, err
	}
	return s.AddWithSecret(agentID, secret, relayURL)
}

func (s *AgentStore) AddWithSecret(agentID, secret, relayURL string) (AgentConnectConfig, error) {
	if !v1.IsValidAgentID(agentID) {
		return AgentConnectConfig{}, fmt.Errorf("%w: %s", ErrInvalidAgent, agentID)
	}
	if len(strings.TrimSpace(secret)) < MinAgentSecretLen {
		return AgentConnectConfig{}, ErrWeakSecret
	}
	now := time.Now().UTC()
	rec := AgentRecord{
		AgentID:    agentID,
		SecretHash: HashSecret(secret),
		Revoked:    false,
		CreatedAt:  now,
		UpdatedAt:  now,
	}

	s.mu.Lock()
	defer s.mu.Unlock()
	if _, exists := s.agents[agentID]; exists {
		return AgentConnectConfig{}, fmt.Errorf("%w: %s", ErrAgentExists, agentID)
	}
	s.agents[agentID] = rec
	if err := s.saveLocked(); err != nil {
		delete(s.agents, agentID)
		return AgentConnectConfig{}, err
	}
	return AgentConnectConfig{
		RelayURL:    strings.TrimRight(relayURL, "/"),
		AgentID:     agentID,
		AgentSecret: secret,
	}, nil
}

func (s *AgentStore) Rotate(agentID, relayURL string) (AgentConnectConfig, error) {
	if !v1.IsValidAgentID(agentID) {
		return AgentConnectConfig{}, fmt.Errorf("%w: %s", ErrInvalidAgent, agentID)
	}
	secret, err := GenerateSecret()
	if err != nil {
		return AgentConnectConfig{}, err
	}

	s.mu.Lock()
	defer s.mu.Unlock()
	prev, exists := s.agents[agentID]
	if !exists {
		return AgentConnectConfig{}, fmt.Errorf("%w: %s", ErrAgentNotFound, agentID)
	}
	if prev.Revoked {
		return AgentConnectConfig{}, fmt.Errorf("%w: %s", ErrAgentRevoked, agentID)
	}
	next := prev
	next.SecretHash = HashSecret(secret)
	next.UpdatedAt = time.Now().UTC()
	s.agents[agentID] = next
	if err := s.saveLocked(); err != nil {
		s.agents[agentID] = prev
		return AgentConnectConfig{}, err
	}
	return AgentConnectConfig{
		RelayURL:    strings.TrimRight(relayURL, "/"),
		AgentID:     agentID,
		AgentSecret: secret,
	}, nil
}

func (s *AgentStore) Revoke(agentID string) error {
	if !v1.IsValidAgentID(agentID) {
		return fmt.Errorf("%w: %s", ErrInvalidAgent, agentID)
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	prev, exists := s.agents[agentID]
	if !exists {
		return fmt.Errorf("%w: %s", ErrAgentNotFound, agentID)
	}
	if prev.Revoked {
		return nil
	}
	now := time.Now().UTC()
	next := prev
	next.Revoked = true
	next.UpdatedAt = now
	next.RevokedAt = &now
	s.agents[agentID] = next
	if err := s.saveLocked(); err != nil {
		s.agents[agentID] = prev
		return err
	}
	return nil
}

func (s *AgentStore) List() []AgentSummary {
	s.mu.RLock()
	defer s.mu.RUnlock()
	out := make([]AgentSummary, 0, len(s.agents))
	for _, rec := range s.agents {
		status := "active"
		if rec.Revoked {
			status = "revoked"
		}
		hint := rec.SecretHash
		if len(hint) > 19 {
			hint = hint[:19] + "..."
		}
		out = append(out, AgentSummary{
			AgentID:          rec.AgentID,
			Status:           status,
			CreatedAt:        rec.CreatedAt,
			UpdatedAt:        rec.UpdatedAt,
			RevokedAt:        rec.RevokedAt,
			SecretDigestHint: hint,
		})
	}
	sort.Slice(out, func(i, j int) bool {
		return out[i].AgentID < out[j].AgentID
	})
	return out
}

func (s *AgentStore) HasActiveAgent(agentID string) bool {
	if !v1.IsValidAgentID(agentID) {
		return false
	}
	s.mu.RLock()
	rec, ok := s.agents[agentID]
	s.mu.RUnlock()
	return ok && !rec.Revoked
}

// AuthenticateOrRegister verifies credentials for an existing agent or, when
// autoRegister is enabled and the agent ID is unseen, registers its SHA-256
// digest on first connect (TOFU). Revoked agents are never resurrected.
func (s *AgentStore) AuthenticateOrRegister(
	agentID, secret string,
	autoRegister bool,
	maxAgents int,
) bool {
	if !v1.IsValidAgentID(agentID) || secret == "" {
		slog.Warn("tunnel auth rejected", "agentId", agentID, "reason", "invalid_request")
		return false
	}
	candidate := sha256.Sum256([]byte(secret))

	s.mu.Lock()
	defer s.mu.Unlock()

	if rec, ok := s.agents[agentID]; ok {
		if rec.Revoked {
			var dummy [sha256.Size]byte
			_ = subtle.ConstantTimeCompare(candidate[:], dummy[:])
			slog.Warn("tunnel auth rejected", "agentId", agentID, "reason", "agent_revoked")
			return false
		}
		expectedBytes, err := parseDigestHex(rec.SecretHash)
		if err != nil {
			slog.Error("tunnel auth rejected", "agentId", agentID, "reason", "corrupt_digest", "err", err)
			return false
		}
		if subtle.ConstantTimeCompare(candidate[:], expectedBytes) != 1 {
			slog.Warn("tunnel auth rejected", "agentId", agentID, "reason", "secret_mismatch")
			return false
		}
		return true
	}

	if !autoRegister {
		var dummy [sha256.Size]byte
		_ = subtle.ConstantTimeCompare(candidate[:], dummy[:])
		slog.Warn("tunnel auth rejected", "agentId", agentID, "reason", "auto_register_disabled")
		return false
	}
	if len(strings.TrimSpace(secret)) < MinAgentSecretLen {
		var dummy [sha256.Size]byte
		_ = subtle.ConstantTimeCompare(candidate[:], dummy[:])
		slog.Warn("tunnel auth rejected", "agentId", agentID, "reason", "secret_too_short")
		return false
	}

	if maxAgents > 0 {
		active := 0
		for _, rec := range s.agents {
			if !rec.Revoked {
				active++
			}
		}
		if active >= maxAgents {
			slog.Warn("tunnel auth rejected", "agentId", agentID, "reason", "max_agents_reached", "maxAgents", maxAgents)
			return false
		}
	}

	now := time.Now().UTC()
	s.agents[agentID] = AgentRecord{
		AgentID:    agentID,
		SecretHash: HashSecret(secret),
		CreatedAt:  now,
		UpdatedAt:  now,
	}
	if err := s.saveLocked(); err != nil {
		delete(s.agents, agentID)
		slog.Error("tunnel auto-register persist failed", "agentId", agentID, "path", s.path, "err", err)
		return false
	}
	slog.Info("tunnel agent auto-registered", "agentId", agentID, "path", s.path)
	return true
}

// VerifyAnyActiveSecret performs constant-time SHA-256 verification against all
// non-revoked agent records without short-circuiting.
func (s *AgentStore) VerifyAnyActiveSecret(token string) bool {
	if token == "" {
		return false
	}
	candidate := sha256.Sum256([]byte(token))

	s.mu.RLock()
	defer s.mu.RUnlock()

	matched := 0
	for _, rec := range s.agents {
		if rec.Revoked {
			continue
		}
		expectedBytes, err := parseDigestHex(rec.SecretHash)
		if err != nil {
			continue
		}
		matched |= subtle.ConstantTimeCompare(candidate[:], expectedBytes)
	}
	return matched == 1
}

// VerifyBearerToken checks token in constant time against apiToken (if non-empty)
// or any active non-revoked agent secret in store.
func VerifyBearerToken(token, apiToken string, store *AgentStore) bool {
	if token == "" {
		return false
	}
	matched := 0
	if apiToken != "" {
		candHash := sha256.Sum256([]byte(token))
		apiHash := sha256.Sum256([]byte(apiToken))
		matched |= subtle.ConstantTimeCompare(candHash[:], apiHash[:])
	}
	if store != nil && store.VerifyAnyActiveSecret(token) {
		matched = 1
	}
	return matched == 1
}

func (s *AgentStore) saveLocked() error {
	if s.path == "" {
		return nil
	}
	if err := os.MkdirAll(filepath.Dir(s.path), 0o700); err != nil {
		return fmt.Errorf("create agents dir: %w", err)
	}
	payload := persistedAgents{
		Version: agentStoreVersion,
		Agents:  s.agents,
	}
	raw, err := json.MarshalIndent(payload, "", "  ")
	if err != nil {
		return fmt.Errorf("marshal agents file: %w", err)
	}
	raw = append(raw, '\n')

	tmpFile, err := os.CreateTemp(filepath.Dir(s.path), ".mirror-agents-*.tmp")
	if err != nil {
		return fmt.Errorf("create temp agents file: %w", err)
	}
	tmpPath := tmpFile.Name()
	cleanup := true
	defer func() {
		if cleanup {
			_ = tmpFile.Close()
			_ = os.Remove(tmpPath)
		}
	}()

	if runtime.GOOS != "windows" {
		_ = tmpFile.Chmod(0o600)
	}
	if _, err := tmpFile.Write(raw); err != nil {
		return fmt.Errorf("write temp agents file: %w", err)
	}
	if err := tmpFile.Sync(); err != nil {
		return fmt.Errorf("sync temp agents file: %w", err)
	}
	if err := tmpFile.Close(); err != nil {
		return fmt.Errorf("close temp agents file: %w", err)
	}
	if err := os.Rename(tmpPath, s.path); err != nil {
		return fmt.Errorf("replace agents file: %w", err)
	}
	cleanup = false
	if runtime.GOOS != "windows" {
		_ = os.Chmod(s.path, 0o600)
	}
	return nil
}

func GenerateSecret() (string, error) {
	var buf [32]byte
	if _, err := rand.Read(buf[:]); err != nil {
		return "", fmt.Errorf("generate agent secret: %w", err)
	}
	return "sec_" + base64.RawURLEncoding.EncodeToString(buf[:]), nil
}

func HashSecret(secret string) string {
	digest := sha256.Sum256([]byte(secret))
	return sha256Prefix + hex.EncodeToString(digest[:])
}

func parseDigestHex(raw string) ([]byte, error) {
	if !strings.HasPrefix(strings.TrimSpace(raw), sha256Prefix) {
		return nil, errors.New("expected sha256: prefix")
	}
	trimmed := strings.TrimPrefix(strings.TrimSpace(raw), sha256Prefix)
	decoded, err := hex.DecodeString(trimmed)
	if err != nil || len(decoded) != sha256.Size {
		return nil, errors.New("expected 32-byte sha256 hex digest")
	}
	return decoded, nil
}
