package config

import (
	"bytes"
	"crypto/ed25519"
	"encoding/base64"
	"errors"
	"net/http/httptest"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
	"time"

	v1 "github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/protocol/v1"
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

	t.Run("max transfer streams bounds enforced", func(t *testing.T) {
		cfg := Default()
		cfg.AllowInsecureHTTP = true
		cfg.MaxTransferStreams = -1
		if err := cfg.Validate(); err == nil {
			t.Fatal("expected error when maxTransferStreams < 1")
		}

		cfg = Default()
		cfg.AllowInsecureHTTP = true
		cfg.MaxConcurrentStreams = 4
		cfg.MaxTransferStreams = 5
		if err := cfg.Validate(); err == nil {
			t.Fatal("expected error when maxTransferStreams exceeds maxConcurrentStreams")
		}

		cfg.MaxTransferStreams = 4
		if err := cfg.Validate(); err != nil {
			t.Fatalf("expected maxTransferStreams == maxConcurrentStreams to be valid, got %v", err)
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
	t.Setenv("MIRROR_RELAY_MAX_TRANSFER_STREAMS", "6")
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
		cfg.MaxTransferStreams != 6 ||
		cfg.PairingTTL != 90*time.Second ||
		cfg.ClaimMemoryTTL != 45*time.Second ||
		cfg.PairRateLimitPerMinute != 20 ||
		cfg.PairMaxPendingPerAgent != 8 {
		t.Fatalf("unexpected env config: %+v", cfg)
	}
}

func testEd25519Keypair(seedByte byte) (ed25519.PrivateKey, string, string) {
	seed := bytes.Repeat([]byte{seedByte}, ed25519.SeedSize)
	priv := ed25519.NewKeyFromSeed(seed)
	pub := priv.Public().(ed25519.PublicKey)
	return priv, base64.RawURLEncoding.EncodeToString(pub), v1.PublicKeyFingerprint(pub)
}

func TestAgentStoreSchemaV2LifecycleTOFUAndSignedAPI(t *testing.T) {
	dir := t.TempDir()
	path := filepath.Join(dir, "agents.json")

	// Unsupported schema version must return ErrUnsupportedStoreVersion.
	unsupportedPath := filepath.Join(dir, "unsupported-schema.json")
	if err := os.WriteFile(unsupportedPath, []byte(`{"version":99,"agents":{}}`), 0o600); err != nil {
		t.Fatalf("write unsupported schema file: %v", err)
	}
	if _, err := OpenAgentStore(unsupportedPath); !errors.Is(err, ErrUnsupportedStoreVersion) {
		t.Fatalf("expected ErrUnsupportedStoreVersion for unsupported schema version, got %v", err)
	}

	store, err := OpenAgentStore(path)
	if err != nil {
		t.Fatalf("OpenAgentStore: %v", err)
	}

	priv1, pub1, fp1 := testEd25519Keypair(0x11)
	priv2, pub2, fp2 := testEd25519Keypair(0x22)
	_, pub3, fp3 := testEd25519Keypair(0x33)
	_, pub4, _ := testEd25519Keypair(0x44)

	// AddKey stores schema v2 record with 0600 permissions on Unix.
	added, err := store.AddKey("build-linux-01", "dev-linux00000001", pub1)
	if err != nil {
		t.Fatalf("AddKey: %v", err)
	}
	if added.AgentID != "build-linux-01" || added.DeviceID != "dev-linux00000001" || added.KeyAlgorithm != v1.KeyAlgorithmEd25519 || added.PublicKey != pub1 || added.Fingerprint != fp1 {
		t.Fatalf("unexpected added record: %+v", added)
	}

	raw, err := os.ReadFile(path)
	if err != nil {
		t.Fatalf("read agents.json: %v", err)
	}
	if !strings.Contains(string(raw), `"version": 2`) || !strings.Contains(string(raw), pub1) {
		t.Fatalf("unexpected schema v2 content: %s", string(raw))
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
	if _, err := store.AddKey("build-linux-01", "dev-linux00000001", pub1); !errors.Is(err, ErrAgentExists) {
		t.Fatalf("expected ErrAgentExists, got %v", err)
	}

	// PreCheckKey & AuthenticateOrRegisterKey accept matching key, reject wrong deviceId/publicKey.
	if err := store.PreCheckKey("build-linux-01", "dev-linux00000001", pub1, false, 10); err != nil {
		t.Fatalf("PreCheckKey valid failed: %v", err)
	}
	if err := store.PreCheckKey("build-linux-01", "dev-other00000001", pub1, true, 10); !errors.Is(err, ErrKeyMismatch) {
		t.Fatalf("expected ErrKeyMismatch for wrong deviceId, got %v", err)
	}
	if err := store.PreCheckKey("build-linux-01", "dev-linux00000001", pub2, true, 10); !errors.Is(err, ErrKeyMismatch) {
		t.Fatalf("expected ErrKeyMismatch for wrong publicKey, got %v", err)
	}
	if rec, err := store.AuthenticateOrRegisterKey("build-linux-01", "dev-linux00000001", pub1, false, 10); err != nil || rec.Fingerprint != fp1 {
		t.Fatalf("AuthenticateOrRegisterKey valid failed: rec=%+v err=%v", rec, err)
	}

	// Signed HTTP API verification (+/-300s window, path, deviceId, signature).
	now := time.Date(2026, 12, 17, 9, 15, 0, 0, time.UTC)
	tsValid := now.Format(time.RFC3339)
	msgValid := v1.BuildRelayAPIMessage("GET", "/v1/agents", "build-linux-01", "dev-linux00000001", tsValid)
	sigValid := base64.RawURLEncoding.EncodeToString(ed25519.Sign(priv1, []byte(msgValid)))
	if !store.VerifySignedAPIRequest("GET", "/v1/agents", "build-linux-01", "dev-linux00000001", tsValid, sigValid, now) {
		t.Fatal("expected valid signed API request to pass")
	}
	if store.VerifySignedAPIRequest("GET", "/v1/agents/build-linux-01", "build-linux-01", "dev-linux00000001", tsValid, sigValid, now) {
		t.Fatal("expected mismatched path to fail signature check")
	}
	if store.VerifySignedAPIRequest("GET", "/v1/agents", "build-linux-01", "dev-linux00000001", tsValid, sigValid, now.Add(301*time.Second)) {
		t.Fatal("expected timestamp outside +300s skew window to fail")
	}
	if store.VerifySignedAPIRequest("GET", "/v1/agents", "build-linux-01", "dev-linux00000001", tsValid, sigValid, now.Add(-301*time.Second)) {
		t.Fatal("expected timestamp outside -300s skew window to fail")
	}
	if !VerifyAPIToken("admin-token-xyz", "admin-token-xyz") {
		t.Fatal("expected matching API token to pass")
	}
	if VerifyAPIToken("wrong", "admin-token-xyz") || VerifyAPIToken("anything", "") {
		t.Fatal("expected invalid or empty API token to fail")
	}

	// RotateKey invalidates old key and activates new key.
	rotated, err := store.RotateKey("build-linux-01", "dev-linux00000002", pub2)
	if err != nil || rotated.Fingerprint != fp2 || rotated.DeviceID != "dev-linux00000002" {
		t.Fatalf("RotateKey failed: rec=%+v err=%v", rotated, err)
	}
	if _, err := store.AuthenticateOrRegisterKey("build-linux-01", "dev-linux00000001", pub1, true, 10); !errors.Is(err, ErrKeyMismatch) {
		t.Fatalf("expected old key to fail after rotate, got %v", err)
	}
	if _, err := store.AuthenticateOrRegisterKey("build-linux-01", "dev-linux00000002", pub2, false, 10); err != nil {
		t.Fatalf("expected rotated key to authenticate, got %v", err)
	}
	// Old signature fails, new signature succeeds.
	if store.VerifySignedAPIRequest("GET", "/v1/agents", "build-linux-01", "dev-linux00000001", tsValid, sigValid, now) {
		t.Fatal("expected old key API signature to fail after rotate")
	}
	msgRotated := v1.BuildRelayAPIMessage("GET", "/v1/agents", "build-linux-01", "dev-linux00000002", tsValid)
	sigRotated := base64.RawURLEncoding.EncodeToString(ed25519.Sign(priv2, []byte(msgRotated)))
	if !store.VerifySignedAPIRequest("GET", "/v1/agents", "build-linux-01", "dev-linux00000002", tsValid, sigRotated, now) {
		t.Fatal("expected rotated key API signature to succeed")
	}

	// Revoke invalidates agent, rejects signed API, prevents TOFU resurrection and rotation.
	if err := store.Revoke("build-linux-01"); err != nil {
		t.Fatalf("Revoke: %v", err)
	}
	if err := store.PreCheckKey("build-linux-01", "dev-linux00000002", pub2, true, 10); !errors.Is(err, ErrAgentRevoked) {
		t.Fatalf("expected ErrAgentRevoked on PreCheckKey, got %v", err)
	}
	if _, err := store.AuthenticateOrRegisterKey("build-linux-01", "dev-brandnew00001", pub3, true, 10); !errors.Is(err, ErrAgentRevoked) {
		t.Fatalf("revoked agent must never be resurrected by TOFU, got %v", err)
	}
	if store.VerifySignedAPIRequest("GET", "/v1/agents", "build-linux-01", "dev-linux00000002", tsValid, sigRotated, now) {
		t.Fatal("revoked agent must fail signed API verification")
	}
	if _, err := store.RotateKey("build-linux-01", "dev-linux00000003", pub3); !errors.Is(err, ErrAgentRevoked) {
		t.Fatalf("expected ErrAgentRevoked on RotateKey, got %v", err)
	}

	// TOFU auto-register rules: disabled, max-agents cap.
	if err := store.PreCheckKey("tofu-agent-01", "dev-tofu000000001", pub3, false, 10); !errors.Is(err, ErrAutoRegisterDisabled) {
		t.Fatalf("expected ErrAutoRegisterDisabled, got %v", err)
	}
	if rec, err := store.AuthenticateOrRegisterKey("tofu-agent-01", "dev-tofu000000001", pub3, true, 1); err != nil || rec.Fingerprint != fp3 {
		t.Fatalf("expected TOFU to succeed when active agents (0) < maxAgents (1): rec=%+v err=%v", rec, err)
	}
	if err := store.PreCheckKey("tofu-agent-02", "dev-tofu000000002", pub4, true, 1); !errors.Is(err, ErrMaxAgentsReached) {
		t.Fatalf("expected ErrMaxAgentsReached when maxAgents=1 reached, got %v", err)
	}

	// Reload from disk verifies persistence.
	reloaded, err := OpenAgentStore(path)
	if err != nil {
		t.Fatalf("reload OpenAgentStore: %v", err)
	}
	if _, err := reloaded.AuthenticateOrRegisterKey("tofu-agent-01", "dev-tofu000000001", pub3, false, 10); err != nil {
		t.Fatalf("expected reloaded store to authenticate TOFU agent: %v", err)
	}
	if reloaded.HasActiveAgent("build-linux-01") {
		t.Fatal("expected revoked agent to stay revoked after reload")
	}
	list := reloaded.List()
	if len(list) != 2 ||
		list[0].AgentID != "build-linux-01" || list[0].Status != "revoked" || list[0].Fingerprint != fp2 ||
		list[1].AgentID != "tofu-agent-01" || list[1].Status != "active" || list[1].DeviceID != "dev-tofu000000001" || list[1].Fingerprint != fp3 {
		t.Fatalf("unexpected agent list: %+v", list)
	}
}
