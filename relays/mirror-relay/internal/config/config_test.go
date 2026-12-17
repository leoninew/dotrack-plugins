package config

import (
	"errors"
	"net/http/httptest"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
	"time"
)

func TestConfigModeValidation(t *testing.T) {
	t.Run("no mode fails", func(t *testing.T) {
		cfg := Default()
		if err := cfg.Validate(); err == nil {
			t.Fatal("expected error when no deployment mode is configured")
		}
	})

	t.Run("partial tls fails", func(t *testing.T) {
		cfg := Default()
		cfg.TLS.CertFile = "/tmp/cert.pem"
		if err := cfg.Validate(); err == nil {
			t.Fatal("expected error when only tls cert is set")
		}
	})

	t.Run("direct tls valid", func(t *testing.T) {
		cfg := Default()
		cfg.TLS.CertFile = "/tmp/cert.pem"
		cfg.TLS.KeyFile = "/tmp/key.pem"
		if err := cfg.Validate(); err != nil {
			t.Fatalf("unexpected error: %v", err)
		}
		if cfg.Mode() != "direct_tls" {
			t.Fatalf("expected direct_tls, got %s", cfg.Mode())
		}
	})

	t.Run("trusted proxy requires https public origin", func(t *testing.T) {
		cfg := Default()
		cfg.TrustedProxy = true
		if err := cfg.Validate(); err == nil {
			t.Fatal("expected error when trusted-proxy lacks public-origin")
		}

		cfg.PublicOrigin = "http://relay.example.com"
		if err := cfg.Validate(); err == nil {
			t.Fatal("expected error when trusted-proxy uses http public-origin")
		}

		cfg.PublicOrigin = "https://relay.example.com/path"
		if err := cfg.Validate(); err == nil {
			t.Fatal("expected error when public-origin contains path")
		}

		cfg.PublicOrigin = "https://relay.example.com/"
		cfg.TrustedProxyCIDRs = []string{"10.0.0.0/8", "127.0.0.1"}
		if err := cfg.Validate(); err != nil {
			t.Fatalf("unexpected error: %v", err)
		}
		if cfg.Mode() != "trusted_proxy" {
			t.Fatalf("expected trusted_proxy, got %s", cfg.Mode())
		}
		if cfg.PublicOrigin != "https://relay.example.com" {
			t.Fatalf("expected normalized origin, got %q", cfg.PublicOrigin)
		}
	})

	t.Run("allow insecure http valid", func(t *testing.T) {
		cfg := Default()
		cfg.AllowInsecureHTTP = true
		if err := cfg.Validate(); err != nil {
			t.Fatalf("unexpected error: %v", err)
		}
		if cfg.Mode() != "http" {
			t.Fatalf("expected http, got %s", cfg.Mode())
		}
	})

	t.Run("mutually exclusive modes fail", func(t *testing.T) {
		cases := []struct {
			name string
			mod  func(*Config)
		}{
			{
				name: "direct_tls + trusted_proxy",
				mod: func(c *Config) {
					c.TLS = TLSConfig{CertFile: "c.pem", KeyFile: "k.pem"}
					c.TrustedProxy = true
					c.PublicOrigin = "https://relay.example.com"
				},
			},
			{
				name: "direct_tls + allow_insecure_http",
				mod: func(c *Config) {
					c.TLS = TLSConfig{CertFile: "c.pem", KeyFile: "k.pem"}
					c.AllowInsecureHTTP = true
				},
			},
			{
				name: "trusted_proxy + allow_insecure_http",
				mod: func(c *Config) {
					c.TrustedProxy = true
					c.PublicOrigin = "https://relay.example.com"
					c.AllowInsecureHTTP = true
				},
			},
		}
		for _, tc := range cases {
			t.Run(tc.name, func(t *testing.T) {
				cfg := Default()
				tc.mod(&cfg)
				if err := cfg.Validate(); err == nil {
					t.Fatalf("expected error for mutually exclusive modes: %s", tc.name)
				}
			})
		}
	})

	t.Run("invalid trusted proxy cidr fails", func(t *testing.T) {
		cfg := Default()
		cfg.TrustedProxy = true
		cfg.PublicOrigin = "https://relay.example.com"
		cfg.TrustedProxyCIDRs = []string{"not-a-cidr"}
		if err := cfg.Validate(); err == nil {
			t.Fatal("expected error for invalid CIDR")
		}
	})

	t.Run("pairing ttl cap enforced", func(t *testing.T) {
		cfg := Default()
		cfg.AllowInsecureHTTP = true
		cfg.PairingTTL = 181 * time.Second
		if err := cfg.Validate(); err == nil {
			t.Fatal("expected error when pairingTtl exceeds 180s")
		}
		cfg.PairingTTL = 180 * time.Second
		if err := cfg.Validate(); err != nil {
			t.Fatalf("expected 180s pairingTtl to be valid, got %v", err)
		}
	})
}

func TestConfigTrustedPeerAndClientIP(t *testing.T) {
	cfg := Default()
	cfg.TrustedProxy = true
	cfg.PublicOrigin = "https://relay.example.com"
	cfg.TrustedProxyCIDRs = []string{"10.0.0.0/8", "127.0.0.1"}
	if err := cfg.Validate(); err != nil {
		t.Fatalf("validate: %v", err)
	}

	req := httptest.NewRequest("GET", "/v1/agents", nil)
	req.RemoteAddr = "10.1.2.3:54321"
	req.Header.Set("X-Forwarded-Proto", "https")
	req.Header.Set("X-Forwarded-For", "203.0.113.5, 10.1.2.3")
	if !cfg.IsTrustedPeer(req) {
		t.Fatal("expected 10.1.2.3 to be trusted peer")
	}
	if !cfg.IsSecureRequest(req) {
		t.Fatal("expected secure request via trusted proxy")
	}
	if got := cfg.ClientIP(req); got != "203.0.113.5" {
		t.Fatalf("expected client IP 203.0.113.5, got %q", got)
	}

	untrusted := httptest.NewRequest("GET", "/v1/agents", nil)
	untrusted.RemoteAddr = "198.51.100.9:12345"
	untrusted.Header.Set("X-Forwarded-Proto", "https")
	untrusted.Header.Set("X-Forwarded-For", "203.0.113.5")
	if cfg.IsTrustedPeer(untrusted) {
		t.Fatal("expected 198.51.100.9 to be untrusted")
	}
	if cfg.IsSecureRequest(untrusted) {
		t.Fatal("expected untrusted peer not to be treated as secure")
	}
	if got := cfg.ClientIP(untrusted); got != "198.51.100.9" {
		t.Fatalf("expected peer IP 198.51.100.9, got %q", got)
	}
}

func TestConfigApplyEnv(t *testing.T) {
	t.Setenv("MIRROR_RELAY_LISTEN", "127.0.0.1:0")
	t.Setenv("MIRROR_RELAY_PUBLIC_ORIGIN", "https://relay.example.com")
	t.Setenv("MIRROR_RELAY_AGENTS_FILE", "/tmp/agents.json")
	t.Setenv("MIRROR_RELAY_API_TOKEN", "api_tok_secret_123456")
	t.Setenv("MIRROR_RELAY_TRUSTED_PROXY", "true")
	t.Setenv("MIRROR_RELAY_TRUSTED_PROXY_CIDRS", "10.0.0.0/8, 127.0.0.1")
	t.Setenv("MIRROR_RELAY_AUTO_REGISTER", "false")
	t.Setenv("MIRROR_RELAY_MAX_AGENTS", "32")
	t.Setenv("MIRROR_RELAY_MAX_CONCURRENT_STREAMS", "16")
	t.Setenv("MIRROR_RELAY_PAIRING_TTL", "90s")
	t.Setenv("MIRROR_RELAY_CLAIM_MEMORY_TTL", "45")
	t.Setenv("MIRROR_RELAY_PAIR_RATE_LIMIT_PER_MINUTE", "20")
	t.Setenv("MIRROR_RELAY_PAIR_MAX_PENDING_PER_AGENT", "8")

	cfg := Default()
	if err := cfg.ApplyEnv(); err != nil {
		t.Fatalf("ApplyEnv: %v", err)
	}
	if err := cfg.Validate(); err != nil {
		t.Fatalf("Validate: %v", err)
	}
	if cfg.ListenAddr != "127.0.0.1:0" ||
		cfg.PublicOrigin != "https://relay.example.com" ||
		cfg.AgentsFile != "/tmp/agents.json" ||
		cfg.APIToken != "api_tok_secret_123456" ||
		!cfg.TrustedProxy ||
		len(cfg.TrustedProxyCIDRs) != 2 ||
		cfg.AutoRegister ||
		cfg.MaxAgents != 32 ||
		cfg.MaxConcurrentStreams != 16 ||
		cfg.PairingTTL != 90*time.Second ||
		cfg.ClaimMemoryTTL != 45*time.Second ||
		cfg.PairRateLimitPerMinute != 20 ||
		cfg.PairMaxPendingPerAgent != 8 {
		t.Fatalf("unexpected env config: %+v", cfg)
	}
}

func TestAgentStoreLifecycleSecurityAndTOFU(t *testing.T) {
	dir := t.TempDir()
	path := filepath.Join(dir, "agents.json")

	store, err := OpenAgentStore(path)
	if err != nil {
		t.Fatalf("OpenAgentStore: %v", err)
	}

	// Add agent and verify only SHA-256 hash is persisted.
	added, err := store.Add("build-linux-01", "https://relay.example.com")
	if err != nil {
		t.Fatalf("Add: %v", err)
	}
	if !strings.HasPrefix(added.AgentSecret, "sec_") || len(added.AgentSecret) < MinAgentSecretLen {
		t.Fatalf("unexpected generated secret format: %q", added.AgentSecret)
	}

	raw, err := os.ReadFile(path)
	if err != nil {
		t.Fatalf("read agents.json: %v", err)
	}
	if strings.Contains(string(raw), added.AgentSecret) {
		t.Fatal("plaintext secret leaked to agents.json")
	}
	if !strings.Contains(string(raw), "sha256:") {
		t.Fatal("expected sha256: digest in agents.json")
	}
	if runtime.GOOS != "windows" {
		info, err := os.Stat(path)
		if err != nil {
			t.Fatalf("stat agents.json: %v", err)
		}
		if info.Mode().Perm() != 0o600 {
			t.Fatalf("expected 0600 permissions on agents.json, got %o", info.Mode().Perm())
		}
	}

	// Duplicate add fails.
	if _, err := store.Add("build-linux-01", "https://relay.example.com"); !errors.Is(err, ErrAgentExists) {
		t.Fatalf("expected ErrAgentExists, got %v", err)
	}

	// Auth with right/wrong secrets.
	if !store.AuthenticateOrRegister("build-linux-01", added.AgentSecret, false, 10) {
		t.Fatal("expected valid secret to authenticate")
	}
	if store.AuthenticateOrRegister("build-linux-01", "wrong_secret_value_1234", true, 10) {
		t.Fatal("expected wrong secret to fail")
	}

	// Bearer token verification against active agent secret and api token.
	if !VerifyBearerToken(added.AgentSecret, "", store) {
		t.Fatal("expected active agent secret to pass bearer verification")
	}
	if !VerifyBearerToken("admin-token-xyz", "admin-token-xyz", store) {
		t.Fatal("expected api token to pass bearer verification")
	}
	if VerifyBearerToken("invalid-token", "admin-token-xyz", store) {
		t.Fatal("expected invalid token to fail bearer verification")
	}

	// Rotate invalidates old secret and accepts new secret.
	rotated, err := store.Rotate("build-linux-01", "https://relay.example.com")
	if err != nil {
		t.Fatalf("Rotate: %v", err)
	}
	if store.AuthenticateOrRegister("build-linux-01", added.AgentSecret, true, 10) {
		t.Fatal("expected old secret to fail after rotate")
	}
	if !store.AuthenticateOrRegister("build-linux-01", rotated.AgentSecret, false, 10) {
		t.Fatal("expected rotated secret to succeed")
	}

	// Revoke invalidates agent and prevents TOFU resurrection and rotation.
	if err := store.Revoke("build-linux-01"); err != nil {
		t.Fatalf("Revoke: %v", err)
	}
	if store.AuthenticateOrRegister("build-linux-01", rotated.AgentSecret, true, 10) {
		t.Fatal("expected revoked agent to be rejected")
	}
	if store.AuthenticateOrRegister("build-linux-01", "brand_new_secret_long_enough_1234", true, 10) {
		t.Fatal("revoked agent must never be resurrected by auto-register")
	}
	if VerifyBearerToken(rotated.AgentSecret, "", store) {
		t.Fatal("revoked agent secret must fail bearer verification")
	}
	if _, err := store.Rotate("build-linux-01", "https://relay.example.com"); !errors.Is(err, ErrAgentRevoked) {
		t.Fatalf("expected ErrAgentRevoked on rotate, got %v", err)
	}

	// TOFU auto-register rules: disabled, short secret, max-agents cap.
	if store.AuthenticateOrRegister("tofu-agent-01", "sec_valid_tofu_secret_1234", false, 10) {
		t.Fatal("expected auto-register=false to reject unknown agent")
	}
	if store.AuthenticateOrRegister("tofu-agent-01", "short_secret", true, 10) {
		t.Fatal("expected short secret (<16) to be rejected by TOFU")
	}
	if !store.AuthenticateOrRegister("tofu-agent-01", "sec_valid_tofu_secret_1234", true, 1) {
		t.Fatal("expected TOFU to succeed when active agents (0) < maxAgents (1)")
	}
	// MaxAgents=1 now reached (revoked build-linux-01 does not count as active, tofu-agent-01 does).
	if store.AuthenticateOrRegister("tofu-agent-02", "sec_second_tofu_secret_5678", true, 1) {
		t.Fatal("expected TOFU to fail when maxAgents limit is reached")
	}

	// Reload from disk verifies persistence.
	reloaded, err := OpenAgentStore(path)
	if err != nil {
		t.Fatalf("reload OpenAgentStore: %v", err)
	}
	if !reloaded.AuthenticateOrRegister("tofu-agent-01", "sec_valid_tofu_secret_1234", false, 10) {
		t.Fatal("expected reloaded store to authenticate TOFU-registered agent")
	}
	if reloaded.HasActiveAgent("build-linux-01") {
		t.Fatal("expected revoked agent to stay revoked after reload")
	}
	list := reloaded.List()
	if len(list) != 2 || list[0].AgentID != "build-linux-01" || list[0].Status != "revoked" || list[1].AgentID != "tofu-agent-01" || list[1].Status != "active" {
		t.Fatalf("unexpected agent list: %+v", list)
	}
}
