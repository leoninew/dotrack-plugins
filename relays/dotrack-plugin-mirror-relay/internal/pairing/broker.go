package pairing

import (
	"crypto/subtle"
	"log/slog"
	"strings"
	"sync"
	"time"

	"github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/internal/config"
	"github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/internal/registry"
	v1 "github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/protocol/v1"
)

type pairRecord struct {
	RequestID        string
	AgentID          string
	ConfirmCode      string
	ClaimSecretBytes []byte
	Status           v1.PairingStatus
	ExpiresAt        time.Time
	ClaimExpiresAt   time.Time
	GrantID          string
	AgentDeviceID    string
	AgentPublicKey   string
	AgentFingerprint string
	Reason           string
}

func (p *pairRecord) wipe() {
	if len(p.ClaimSecretBytes) > 0 {
		clear(p.ClaimSecretBytes)
		p.ClaimSecretBytes = nil
	}
	p.ConfirmCode = ""
	p.GrantID = ""
	p.AgentDeviceID = ""
	p.AgentPublicKey = ""
	p.AgentFingerprint = ""
	p.Reason = ""
}

func (p *pairRecord) isExpired(now time.Time) bool {
	if !now.Before(p.ExpiresAt) {
		return true
	}
	if (p.Status == v1.PairingApproved || p.Status == v1.PairingRejected) &&
		!p.ClaimExpiresAt.IsZero() && !now.Before(p.ClaimExpiresAt) {
		return true
	}
	return false
}

func (p *pairRecord) status(now time.Time, online bool) v1.PairingStatus {
	if p.isExpired(now) {
		return v1.PairingExpired
	}
	if p.Status == v1.PairingPending && !online {
		return v1.PairingOffline
	}
	return p.Status
}

type Broker struct {
	cfg      *config.Config
	registry *registry.Registry
	nowFn    func() time.Time

	mu                    sync.Mutex
	pairings              map[string]*pairRecord
	pairAttempts          map[string][]time.Time
	authChallengeAttempts map[string][]time.Time
	authExchangeAttempts  map[string][]time.Time
	jobControlAttempts    map[string][]time.Time
	selfRevokeAttempts    map[string][]time.Time

	stopCh   chan struct{}
	stopOnce sync.Once
}

func NewBroker(cfg *config.Config, reg *registry.Registry) *Broker {
	b := &Broker{
		cfg:                   cfg,
		registry:              reg,
		nowFn:                 time.Now,
		pairings:              make(map[string]*pairRecord),
		pairAttempts:          make(map[string][]time.Time),
		authChallengeAttempts: make(map[string][]time.Time),
		authExchangeAttempts:  make(map[string][]time.Time),
		jobControlAttempts:    make(map[string][]time.Time),
		selfRevokeAttempts:    make(map[string][]time.Time),
		stopCh:                make(chan struct{}),
	}
	go b.cleanupLoop()
	return b
}

// SetNowFunc overrides the clock for deterministic TTL testing.
func (b *Broker) SetNowFunc(fn func() time.Time) {
	b.mu.Lock()
	if fn == nil {
		b.nowFn = time.Now
	} else {
		b.nowFn = fn
	}
	b.mu.Unlock()
}

func (b *Broker) now() time.Time {
	b.mu.Lock()
	fn := b.nowFn
	b.mu.Unlock()
	return fn()
}

func (b *Broker) Close() {
	b.stopOnce.Do(func() {
		close(b.stopCh)
		b.mu.Lock()
		for id, rec := range b.pairings {
			rec.wipe()
			delete(b.pairings, id)
		}
		b.pairAttempts = make(map[string][]time.Time)
		b.authChallengeAttempts = make(map[string][]time.Time)
		b.authExchangeAttempts = make(map[string][]time.Time)
		b.jobControlAttempts = make(map[string][]time.Time)
		b.selfRevokeAttempts = make(map[string][]time.Time)
		b.mu.Unlock()
	})
}

func (b *Broker) cleanupLoop() {
	ticker := time.NewTicker(5 * time.Second)
	defer ticker.Stop()
	for {
		select {
		case <-b.stopCh:
			return
		case <-ticker.C:
			b.mu.Lock()
			b.pruneLocked(b.nowFn())
			b.mu.Unlock()
		}
	}
}

func (b *Broker) pruneLocked(now time.Time) {
	for id, rec := range b.pairings {
		if rec.isExpired(now) {
			rec.wipe()
			delete(b.pairings, id)
		}
	}
	cutoff := now.Add(-time.Minute)
	pruneAttemptMap(b.pairAttempts, cutoff)
	pruneAttemptMap(b.authChallengeAttempts, cutoff)
	pruneAttemptMap(b.authExchangeAttempts, cutoff)
	pruneAttemptMap(b.jobControlAttempts, cutoff)
	pruneAttemptMap(b.selfRevokeAttempts, cutoff)
}

func pruneAttemptMap(attempts map[string][]time.Time, cutoff time.Time) {
	for ip, times := range attempts {
		kept := times[:0]
		for _, ts := range times {
			if ts.After(cutoff) {
				kept = append(kept, ts)
			}
		}
		if len(kept) == 0 {
			delete(attempts, ip)
		} else {
			attempts[ip] = kept
		}
	}
}

func (b *Broker) HandlePairDecision(agentID string, decision v1.PairDecisionPayload) {
	sess := b.registry.Get(agentID)

	b.mu.Lock()
	defer b.mu.Unlock()

	now := b.nowFn()
	b.pruneLocked(now)

	rec, ok := b.pairings[decision.RequestID]
	if !ok || rec.AgentID != agentID || rec.status(now, true) != v1.PairingPending {
		return
	}

	claimExp := now.Add(b.effectiveClaimMemoryTTL())
	if claimExp.After(rec.ExpiresAt) {
		claimExp = rec.ExpiresAt
	}

	if decision.Approved && decision.GrantID != "" {
		if sess == nil {
			slog.Warn("pairing decision ignored: agent session unavailable",
				"agentId", agentID,
				"requestId", decision.RequestID,
			)
			return
		}
		if devID := strings.TrimSpace(decision.AgentDeviceID); devID != "" && devID != sess.DeviceID {
			slog.Warn("pairing decision rejected: agentDeviceId mismatch",
				"agentId", agentID,
				"requestId", decision.RequestID,
				"declared", devID,
				"authenticated", sess.DeviceID,
			)
			return
		}
		if pubKey := strings.TrimSpace(decision.AgentPublicKey); pubKey != "" && pubKey != sess.PublicKey {
			slog.Warn("pairing decision rejected: agentPublicKey mismatch",
				"agentId", agentID,
				"requestId", decision.RequestID,
			)
			return
		}
		if fp := strings.TrimSpace(decision.AgentFingerprint); fp != "" && fp != sess.Fingerprint {
			slog.Warn("pairing decision rejected: agentFingerprint mismatch",
				"agentId", agentID,
				"requestId", decision.RequestID,
				"declared", fp,
				"authenticated", sess.Fingerprint,
			)
			return
		}

		rec.Status = v1.PairingApproved
		rec.GrantID = decision.GrantID
		rec.AgentDeviceID = sess.DeviceID
		rec.AgentPublicKey = sess.PublicKey
		rec.AgentFingerprint = sess.Fingerprint
		rec.ClaimExpiresAt = claimExp
		slog.Info("pairing decision received",
			"agentId", agentID,
			"requestId", decision.RequestID,
			"approved", true,
			"grantId", decision.GrantID,
			"agentDeviceId", sess.DeviceID,
			"agentFingerprint", sess.Fingerprint,
		)
	} else if !decision.Approved {
		rec.Status = v1.PairingRejected
		rec.Reason = strings.TrimSpace(decision.Reason)
		rec.ClaimExpiresAt = claimExp
		slog.Info("pairing decision received",
			"agentId", agentID,
			"requestId", decision.RequestID,
			"approved", false,
			"reason", rec.Reason,
		)
	}
}

func (b *Broker) effectivePairingTTL() time.Duration {
	ttl := b.cfg.PairingTTL
	if ttl <= 0 {
		ttl = time.Duration(v1.DefaultPairingTTLSeconds) * time.Second
	}
	if ttl > config.MaxPairingTTL {
		return config.MaxPairingTTL
	}
	return ttl
}

func (b *Broker) effectiveClaimMemoryTTL() time.Duration {
	ttl := b.cfg.ClaimMemoryTTL
	if ttl <= 0 {
		ttl = time.Duration(v1.ClaimMemoryTTLSeconds) * time.Second
	}
	return ttl
}

func (b *Broker) effectiveRateLimit() int {
	if b.cfg.PairRateLimitPerMinute <= 0 {
		return v1.DefaultPairRateLimitPerMinute
	}
	return b.cfg.PairRateLimitPerMinute
}

func (b *Broker) effectiveMaxPending() int {
	if b.cfg.PairMaxPendingPerAgent <= 0 {
		return v1.DefaultPairMaxPendingPerAgent
	}
	return b.cfg.PairMaxPendingPerAgent
}

func (b *Broker) allowAuthChallengeAttempt(clientIP string) bool {
	b.mu.Lock()
	defer b.mu.Unlock()
	now := b.nowFn()
	b.pruneLocked(now)
	return b.allowAttemptLocked(b.authChallengeAttempts, clientIP, now)
}

func (b *Broker) allowAuthExchangeAttempt(clientIP string) bool {
	b.mu.Lock()
	defer b.mu.Unlock()
	now := b.nowFn()
	b.pruneLocked(now)
	return b.allowAttemptLocked(b.authExchangeAttempts, clientIP, now)
}

func (b *Broker) AllowJobControlAttempt(clientIP string) bool {
	b.mu.Lock()
	defer b.mu.Unlock()
	now := b.nowFn()
	b.pruneLocked(now)
	return b.allowAttemptLocked(b.jobControlAttempts, clientIP, now)
}

func (b *Broker) allowSelfRevokeAttempt(clientIP string) bool {
	b.mu.Lock()
	defer b.mu.Unlock()
	now := b.nowFn()
	b.pruneLocked(now)
	return b.allowAttemptLocked(b.selfRevokeAttempts, clientIP, now)
}

func (b *Broker) allowAttemptLocked(attemptsMap map[string][]time.Time, clientIP string, now time.Time) bool {
	attempts := attemptsMap[clientIP]
	if len(attempts) >= b.effectiveRateLimit() {
		return false
	}
	attemptsMap[clientIP] = append(attempts, now)
	return true
}

func (b *Broker) findAuthorizedRecordLocked(requestID, claimSecret string) *pairRecord {
	if requestID == "" || claimSecret == "" {
		return nil
	}
	rec, ok := b.pairings[requestID]
	if !ok || len(rec.ClaimSecretBytes) == 0 {
		return nil
	}
	if subtle.ConstantTimeCompare(rec.ClaimSecretBytes, []byte(claimSecret)) != 1 {
		return nil
	}
	return rec
}
