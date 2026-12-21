package registry

import (
	"context"
	"errors"
	"testing"
	"time"

	"github.com/coder/websocket"

	"github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/internal/config"
	v1 "github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/protocol/v1"
)

func TestFailPendingClosesAndClearsPendingSelfRevokes(t *testing.T) {
	sess := newTunnelSession(
		v1.AuthHelloPayload{AgentID: "build-01"},
		config.AgentRecord{AgentID: "build-01", DeviceID: "dev-agent00001"},
		1,
		nil,
		RegistryConfig{
			HeartbeatInterval:    10 * time.Second,
			HeartbeatTimeout:     2 * time.Second,
			MaxConcurrentStreams: 4,
			StreamWindowBytes:    v1.StreamWindowBytes,
		},
		nil,
		nil,
	)

	ch := make(chan v1.GrantSelfRevokeResultPayload, 1)
	sess.rpcMu.Lock()
	sess.pendingSelfRevokes["rpc_leak_check"] = ch
	sess.rpcMu.Unlock()

	sess.failPending()

	sess.rpcMu.Lock()
	remaining := len(sess.pendingSelfRevokes)
	sess.rpcMu.Unlock()
	if remaining != 0 {
		t.Fatalf("expected pendingSelfRevokes to be empty after failPending, got %d", remaining)
	}
	if _, ok := <-ch; ok {
		t.Fatal("expected channel in pendingSelfRevokes to be closed by failPending")
	}
}

func TestRequestGrantSelfRevokeDisconnectAndTimeoutCleanup(t *testing.T) {
	newSess := func() *TunnelSession {
		return newTunnelSession(
			v1.AuthHelloPayload{AgentID: "build-01"},
			config.AgentRecord{AgentID: "build-01", DeviceID: "dev-agent00001"},
			1,
			nil,
			RegistryConfig{
				HeartbeatInterval:    10 * time.Second,
				HeartbeatTimeout:     2 * time.Second,
				MaxConcurrentStreams: 4,
				StreamWindowBytes:    v1.StreamWindowBytes,
			},
			nil,
			nil,
		)
	}

	// 1. Timeout removes pending entry.
	s1 := newSess()
	timeoutCtx, cancel := context.WithTimeout(context.Background(), 30*time.Millisecond)
	defer cancel()
	_, err := s1.RequestGrantSelfRevoke(timeoutCtx, v1.GrantSelfRevokePayload{
		AgentID:        "build-01",
		ClientDeviceID: "dev-client0001",
		GrantID:        "grt_0123456789abcdef",
		Timestamp:      "2026-12-21T08:00:00Z",
		Signature:      "sig",
	})
	if !errors.Is(err, context.DeadlineExceeded) {
		t.Fatalf("expected context.DeadlineExceeded, got %v", err)
	}
	s1.rpcMu.Lock()
	n1 := len(s1.pendingSelfRevokes)
	s1.rpcMu.Unlock()
	if n1 != 0 {
		t.Fatalf("expected pendingSelfRevokes to be cleaned after timeout, got %d", n1)
	}

	// 2. Disconnect wakes waiting RPC promptly with ErrAgentOffline (never zero-value nil err).
	s2 := newSess()
	errCh := make(chan error, 1)
	go func() {
		_, rpcErr := s2.RequestGrantSelfRevoke(context.Background(), v1.GrantSelfRevokePayload{
			AgentID:        "build-01",
			ClientDeviceID: "dev-client0001",
			GrantID:        "grt_0123456789abcdef",
			Timestamp:      "2026-12-21T08:00:00Z",
			Signature:      "sig",
		})
		errCh <- rpcErr
	}()

	deadline := time.Now().Add(time.Second)
	for time.Now().Before(deadline) {
		s2.rpcMu.Lock()
		n := len(s2.pendingSelfRevokes)
		s2.rpcMu.Unlock()
		if n == 1 {
			break
		}
		time.Sleep(5 * time.Millisecond)
	}
	s2.Close(websocket.StatusNormalClosure, "drop")

	select {
	case rpcErr := <-errCh:
		if !errors.Is(rpcErr, ErrAgentOffline) {
			t.Fatalf("expected ErrAgentOffline on disconnect, got %v", rpcErr)
		}
	case <-time.After(time.Second):
		t.Fatal("RequestGrantSelfRevoke did not return promptly after Close")
	}

	s2.rpcMu.Lock()
	n2 := len(s2.pendingSelfRevokes)
	s2.rpcMu.Unlock()
	if n2 != 0 {
		t.Fatalf("expected pendingSelfRevokes to be empty after Close, got %d", n2)
	}
}
