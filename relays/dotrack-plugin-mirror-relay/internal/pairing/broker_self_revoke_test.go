package pairing

import (
	"sync"
	"testing"
	"time"

	"github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/internal/config"
	"github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/internal/registry"
)

func TestBrokerSelfRevokeRateLimitAndPruneCleanup(t *testing.T) {
	cfg := config.Default()
	cfg.AllowInsecureHTTP = true
	cfg.PairRateLimitPerMinute = 2

	store, err := config.NewMemoryAgentStore()
	if err != nil {
		t.Fatalf("NewMemoryAgentStore: %v", err)
	}
	reg := registry.NewRegistry(store, registry.RegistryConfig{
		HeartbeatInterval:    cfg.HeartbeatInterval,
		HeartbeatTimeout:     cfg.HeartbeatTimeout,
		MaxConcurrentStreams: cfg.MaxConcurrentStreams,
		StreamWindowBytes:    cfg.StreamWindowBytes,
	})
	b := NewBroker(&cfg, reg)
	defer b.Close()

	var clockMu sync.Mutex
	now := time.Date(2026, 12, 21, 8, 0, 0, 0, time.UTC)
	b.SetNowFunc(func() time.Time {
		clockMu.Lock()
		defer clockMu.Unlock()
		return now
	})
	advance := func(d time.Duration) {
		clockMu.Lock()
		now = now.Add(d)
		clockMu.Unlock()
	}

	if !b.allowSelfRevokeAttempt("203.0.113.10") {
		t.Fatal("1st attempt should pass")
	}
	if !b.allowSelfRevokeAttempt("203.0.113.10") {
		t.Fatal("2nd attempt should pass")
	}
	if b.allowSelfRevokeAttempt("203.0.113.10") {
		t.Fatal("3rd attempt within 1m should be rate limited")
	}
	if !b.allowSelfRevokeAttempt("203.0.113.11") {
		t.Fatal("different IP should have independent bucket")
	}

	// Advance past 1 minute window and verify pruneLocked drops expired timestamps and empty keys.
	advance(61 * time.Second)
	b.mu.Lock()
	b.pruneLocked(b.nowFn())
	remaining := len(b.selfRevokeAttempts)
	b.mu.Unlock()
	if remaining != 0 {
		t.Fatalf("expected pruneLocked to remove all expired selfRevokeAttempts keys, got %d", remaining)
	}

	// After window expiry, the original IP is allowed again.
	if !b.allowSelfRevokeAttempt("203.0.113.10") {
		t.Fatal("attempt after sliding window expiry should pass")
	}

	// Close must clear selfRevokeAttempts immediately.
	b.Close()
	b.mu.Lock()
	afterClose := len(b.selfRevokeAttempts)
	b.mu.Unlock()
	if afterClose != 0 {
		t.Fatalf("expected Close to clear selfRevokeAttempts, got %d", afterClose)
	}
}
