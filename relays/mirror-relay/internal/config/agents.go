package config

import (
	"crypto/sha256"
	"crypto/subtle"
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

const AgentStoreSchemaVersion = 2

var (
	ErrAgentExists             = errors.New("agent already exists")
	ErrAgentNotFound           = errors.New("agent not found")
	ErrAgentRevoked            = errors.New("agent is revoked")
	ErrInvalidAgent            = errors.New("invalid agent identifier")
	ErrInvalidDeviceID         = errors.New("invalid device identifier")
	ErrInvalidPublicKey        = errors.New("invalid ed25519 public key")
	ErrKeyMismatch             = errors.New("agent device identity or public key mismatch")
	ErrAutoRegisterDisabled    = errors.New("agent auto-registration is disabled")
	ErrMaxAgentsReached        = errors.New("maximum registered agents limit reached")
	ErrUnsupportedStoreVersion = errors.New("unsupported agents store schema version")
)

type AgentRecord struct {
	AgentID      string     `json:"agentId"`
	DeviceID     string     `json:"deviceId"`
	KeyAlgorithm string     `json:"keyAlgorithm"`
	PublicKey    string     `json:"publicKey"`
	Fingerprint  string     `json:"fingerprint"`
	Revoked      bool       `json:"revoked,omitempty"`
	CreatedAt    time.Time  `json:"createdAt"`
	UpdatedAt    time.Time  `json:"updatedAt"`
	RevokedAt    *time.Time `json:"revokedAt,omitempty"`
}

type AgentSummary struct {
	AgentID      string     `json:"agentId"`
	DeviceID     string     `json:"deviceId"`
	KeyAlgorithm string     `json:"keyAlgorithm"`
	Fingerprint  string     `json:"fingerprint"`
	Status       string     `json:"status"`
	CreatedAt    time.Time  `json:"createdAt"`
	UpdatedAt    time.Time  `json:"updatedAt"`
	RevokedAt    *time.Time `json:"revokedAt,omitempty"`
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

func validateAndNormalizeKeyInputs(agentID, deviceID, publicKey string) (fingerprint string, err error) {
	if !v1.IsValidAgentID(agentID) {
		return "", fmt.Errorf("%w: %s", ErrInvalidAgent, agentID)
	}
	if !v1.IsValidClientDeviceID(deviceID) {
		return "", fmt.Errorf("%w: %s", ErrInvalidDeviceID, deviceID)
	}
	pub, err := v1.DecodeEd25519PublicKey(publicKey)
	if err != nil {
		return "", ErrInvalidPublicKey
	}
	return v1.PublicKeyFingerprint(pub), nil
}

func NewMemoryAgentStore(initial ...AgentRecord) (*AgentStore, error) {
	store := &AgentStore{
		agents: make(map[string]AgentRecord, len(initial)),
	}
	now := time.Now().UTC()
	for _, rec := range initial {
		fp, err := validateAndNormalizeKeyInputs(rec.AgentID, rec.DeviceID, rec.PublicKey)
		if err != nil {
			return nil, err
		}
		if rec.KeyAlgorithm != "" && rec.KeyAlgorithm != v1.KeyAlgorithmEd25519 {
			return nil, fmt.Errorf("unsupported keyAlgorithm %q for agent %s", rec.KeyAlgorithm, rec.AgentID)
		}
		if rec.Fingerprint != "" && rec.Fingerprint != fp {
			return nil, fmt.Errorf("fingerprint mismatch for agent %s", rec.AgentID)
		}
		rec.KeyAlgorithm = v1.KeyAlgorithmEd25519
		rec.Fingerprint = fp
		if rec.CreatedAt.IsZero() {
			rec.CreatedAt = now
		}
		if rec.UpdatedAt.IsZero() {
			rec.UpdatedAt = now
		}
		store.agents[rec.AgentID] = rec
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
	if parsed.Version != AgentStoreSchemaVersion {
		return fmt.Errorf("%w: got %d, want %d (agents.json v1 is no longer supported; remove or recreate the file)",
			ErrUnsupportedStoreVersion, parsed.Version, AgentStoreSchemaVersion)
	}
	loaded := make(map[string]AgentRecord, len(parsed.Agents))
	for id, rec := range parsed.Agents {
		if rec.AgentID == "" {
			rec.AgentID = id
		}
		if rec.KeyAlgorithm != v1.KeyAlgorithmEd25519 {
			return fmt.Errorf("invalid keyAlgorithm %q for agent %s: expected %q", rec.KeyAlgorithm, rec.AgentID, v1.KeyAlgorithmEd25519)
		}
		fp, err := validateAndNormalizeKeyInputs(rec.AgentID, rec.DeviceID, rec.PublicKey)
		if err != nil {
			return fmt.Errorf("invalid agent record %s: %w", rec.AgentID, err)
		}
		if rec.Fingerprint != "" && rec.Fingerprint != fp {
			return fmt.Errorf("fingerprint mismatch for agent %s", rec.AgentID)
		}
		rec.Fingerprint = fp
		loaded[rec.AgentID] = rec
	}
	s.mu.Lock()
	s.agents = loaded
	s.mu.Unlock()
	return nil
}

func (s *AgentStore) AddKey(agentID, deviceID, publicKey string) (AgentRecord, error) {
	fp, err := validateAndNormalizeKeyInputs(agentID, deviceID, publicKey)
	if err != nil {
		return AgentRecord{}, err
	}
	now := time.Now().UTC()
	rec := AgentRecord{
		AgentID:      agentID,
		DeviceID:     deviceID,
		KeyAlgorithm: v1.KeyAlgorithmEd25519,
		PublicKey:    publicKey,
		Fingerprint:  fp,
		Revoked:      false,
		CreatedAt:    now,
		UpdatedAt:    now,
	}

	s.mu.Lock()
	defer s.mu.Unlock()
	if _, exists := s.agents[agentID]; exists {
		return AgentRecord{}, fmt.Errorf("%w: %s", ErrAgentExists, agentID)
	}
	s.agents[agentID] = rec
	if err := s.saveLocked(); err != nil {
		delete(s.agents, agentID)
		return AgentRecord{}, err
	}
	return rec, nil
}

func (s *AgentStore) RotateKey(agentID, deviceID, publicKey string) (AgentRecord, error) {
	fp, err := validateAndNormalizeKeyInputs(agentID, deviceID, publicKey)
	if err != nil {
		return AgentRecord{}, err
	}

	s.mu.Lock()
	defer s.mu.Unlock()
	prev, exists := s.agents[agentID]
	if !exists {
		return AgentRecord{}, fmt.Errorf("%w: %s", ErrAgentNotFound, agentID)
	}
	if prev.Revoked {
		return AgentRecord{}, fmt.Errorf("%w: %s", ErrAgentRevoked, agentID)
	}
	next := prev
	next.DeviceID = deviceID
	next.KeyAlgorithm = v1.KeyAlgorithmEd25519
	next.PublicKey = publicKey
	next.Fingerprint = fp
	next.UpdatedAt = time.Now().UTC()
	s.agents[agentID] = next
	if err := s.saveLocked(); err != nil {
		s.agents[agentID] = prev
		return AgentRecord{}, err
	}
	return next, nil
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
		out = append(out, AgentSummary{
			AgentID:      rec.AgentID,
			DeviceID:     rec.DeviceID,
			KeyAlgorithm: rec.KeyAlgorithm,
			Fingerprint:  rec.Fingerprint,
			Status:       status,
			CreatedAt:    rec.CreatedAt,
			UpdatedAt:    rec.UpdatedAt,
			RevokedAt:    rec.RevokedAt,
		})
	}
	sort.Slice(out, func(i, j int) bool {
		return out[i].AgentID < out[j].AgentID
	})
	return out
}

func (s *AgentStore) Get(agentID string) (AgentRecord, bool) {
	if !v1.IsValidAgentID(agentID) {
		return AgentRecord{}, false
	}
	s.mu.RLock()
	rec, ok := s.agents[agentID]
	s.mu.RUnlock()
	return rec, ok
}

func (s *AgentStore) HasActiveAgent(agentID string) bool {
	rec, ok := s.Get(agentID)
	return ok && !rec.Revoked
}

func (s *AgentStore) activeCountLocked() int {
	active := 0
	for _, rec := range s.agents {
		if !rec.Revoked {
			active++
		}
	}
	return active
}

// PreCheckKey validates an incoming AUTH_HELLO Ed25519 identity before issuing
// an AUTH_CHALLENGE, rejecting revoked agents, mismatched deviceId/publicKey,
// unknown agents when autoRegister is disabled, and maxAgents overflow.
func (s *AgentStore) PreCheckKey(
	agentID, deviceID, publicKey string,
	autoRegister bool,
	maxAgents int,
) error {
	if _, err := validateAndNormalizeKeyInputs(agentID, deviceID, publicKey); err != nil {
		return err
	}

	s.mu.RLock()
	defer s.mu.RUnlock()

	if rec, ok := s.agents[agentID]; ok {
		if rec.Revoked {
			return ErrAgentRevoked
		}
		if rec.DeviceID != deviceID || subtle.ConstantTimeCompare([]byte(rec.PublicKey), []byte(publicKey)) != 1 {
			return ErrKeyMismatch
		}
		return nil
	}

	if !autoRegister {
		return ErrAutoRegisterDisabled
	}
	if maxAgents > 0 && s.activeCountLocked() >= maxAgents {
		return ErrMaxAgentsReached
	}
	return nil
}

// AuthenticateOrRegisterKey atomically authenticates an existing Ed25519 agent
// identity or performs TOFU first-connect registration under lock after the
// agent has proven private key possession via AUTH_RESPONSE.
// Revoked agents are never resurrected.
func (s *AgentStore) AuthenticateOrRegisterKey(
	agentID, deviceID, publicKey string,
	autoRegister bool,
	maxAgents int,
) (AgentRecord, error) {
	fp, err := validateAndNormalizeKeyInputs(agentID, deviceID, publicKey)
	if err != nil {
		slog.Warn("tunnel auth rejected", "agentId", agentID, "reason", "invalid_identity", "err", err)
		return AgentRecord{}, err
	}

	s.mu.Lock()
	defer s.mu.Unlock()

	if rec, ok := s.agents[agentID]; ok {
		if rec.Revoked {
			slog.Warn("tunnel auth rejected", "agentId", agentID, "deviceId", deviceID, "reason", "agent_revoked")
			return AgentRecord{}, ErrAgentRevoked
		}
		if rec.DeviceID != deviceID || subtle.ConstantTimeCompare([]byte(rec.PublicKey), []byte(publicKey)) != 1 {
			slog.Warn("tunnel auth rejected", "agentId", agentID, "deviceId", deviceID, "reason", "key_mismatch")
			return AgentRecord{}, ErrKeyMismatch
		}
		return rec, nil
	}

	if !autoRegister {
		slog.Warn("tunnel auth rejected", "agentId", agentID, "deviceId", deviceID, "reason", "auto_register_disabled")
		return AgentRecord{}, ErrAutoRegisterDisabled
	}
	if maxAgents > 0 && s.activeCountLocked() >= maxAgents {
		slog.Warn("tunnel auth rejected", "agentId", agentID, "deviceId", deviceID, "reason", "max_agents_reached", "maxAgents", maxAgents)
		return AgentRecord{}, ErrMaxAgentsReached
	}

	now := time.Now().UTC()
	rec := AgentRecord{
		AgentID:      agentID,
		DeviceID:     deviceID,
		KeyAlgorithm: v1.KeyAlgorithmEd25519,
		PublicKey:    publicKey,
		Fingerprint:  fp,
		Revoked:      false,
		CreatedAt:    now,
		UpdatedAt:    now,
	}
	s.agents[agentID] = rec
	if err := s.saveLocked(); err != nil {
		delete(s.agents, agentID)
		slog.Error("tunnel auto-register persist failed", "agentId", agentID, "deviceId", deviceID, "path", s.path, "err", err)
		return AgentRecord{}, err
	}
	slog.Info("tunnel agent auto-registered", "agentId", agentID, "deviceId", deviceID, "fingerprint", fp, "path", s.path)
	return rec, nil
}

// VerifySignedAPIRequest validates an Ed25519-signed read-only HTTP API request
// against an active (non-revoked) registered agent within the +/-300s clock skew window.
func (s *AgentStore) VerifySignedAPIRequest(
	method, path, agentID, deviceID, timestamp, signature string,
	now time.Time,
) bool {
	if method == "" || path == "" || timestamp == "" || signature == "" {
		return false
	}
	if !v1.IsValidAgentID(agentID) || !v1.IsValidClientDeviceID(deviceID) {
		return false
	}
	ts, err := time.Parse(time.RFC3339, timestamp)
	if err != nil {
		return false
	}
	skew := now.UTC().Sub(ts.UTC())
	if skew < 0 {
		skew = -skew
	}
	if skew > time.Duration(v1.RelayAPIMaxSkewSeconds)*time.Second {
		return false
	}

	s.mu.RLock()
	rec, ok := s.agents[agentID]
	s.mu.RUnlock()
	if !ok || rec.Revoked || rec.DeviceID != deviceID || rec.KeyAlgorithm != v1.KeyAlgorithmEd25519 {
		return false
	}
	pub, err := v1.DecodeEd25519PublicKey(rec.PublicKey)
	if err != nil {
		return false
	}
	canonical := v1.BuildRelayAPIMessage(method, path, agentID, deviceID, timestamp)
	return v1.VerifyEd25519Signature(pub, canonical, signature)
}

// VerifyAPIToken checks a bearer token in constant time against the configured
// relay admin API token (--api-token / MIRROR_RELAY_API_TOKEN).
func VerifyAPIToken(token, apiToken string) bool {
	if token == "" || apiToken == "" {
		return false
	}
	candHash := sha256.Sum256([]byte(token))
	apiHash := sha256.Sum256([]byte(apiToken))
	return subtle.ConstantTimeCompare(candHash[:], apiHash[:]) == 1
}

func (s *AgentStore) saveLocked() error {
	if s.path == "" {
		return nil
	}
	if err := os.MkdirAll(filepath.Dir(s.path), 0o700); err != nil {
		return fmt.Errorf("create agents dir: %w", err)
	}
	payload := persistedAgents{
		Version: AgentStoreSchemaVersion,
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
