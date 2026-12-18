package config

import (
	"encoding/json"
	"errors"
	"fmt"
	"net"
	"net/http"
	"net/url"
	"os"
	"strconv"
	"strings"
	"time"

	v1 "github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/protocol/v1"
)

const MaxPairingTTL = time.Duration(v1.MaxPairingTTLSeconds) * time.Second

type TLSConfig struct {
	CertFile string `json:"certFile"`
	KeyFile  string `json:"keyFile"`
}

type Config struct {
	ListenAddr             string        `json:"listenAddr"`
	PublicOrigin           string        `json:"publicOrigin"`
	AgentsFile             string        `json:"agentsFile"`
	APIToken               string        `json:"apiToken,omitempty"`
	TLS                    TLSConfig     `json:"tls"`
	TrustedProxy           bool          `json:"trustedProxy"`
	TrustedProxyCIDRs      []string      `json:"trustedProxyCidrs"`
	AllowInsecureHTTP      bool          `json:"allowInsecureHttp"`
	AutoRegister           bool          `json:"autoRegister"`
	MaxAgents              int           `json:"maxAgents"`
	HeartbeatInterval      time.Duration `json:"heartbeatInterval"`
	HeartbeatTimeout       time.Duration `json:"heartbeatTimeout"`
	MaxConcurrentStreams   int           `json:"maxConcurrentStreams"`
	MaxTransferStreams     int           `json:"maxTransferStreams"`
	StreamWindowBytes      int           `json:"streamWindowBytes"`
	PairingTTL             time.Duration `json:"pairingTtl"`
	ClaimMemoryTTL         time.Duration `json:"claimMemoryTtl"`
	PairRateLimitPerMinute int           `json:"pairRateLimitPerMinute"`
	PairMaxPendingPerAgent int           `json:"pairMaxPendingPerAgent"`

	parsedTrustedCIDRs []*net.IPNet
}

func Default() Config {
	return Config{
		ListenAddr:             ":8443",
		AgentsFile:             "./agents.json",
		AutoRegister:           true,
		MaxAgents:              128,
		HeartbeatInterval:      v1.HeartbeatInterval,
		HeartbeatTimeout:       v1.HeartbeatTimeout,
		MaxConcurrentStreams:   v1.MaxConcurrentStreams,
		MaxTransferStreams:     v1.DefaultMaxTransferStreams,
		StreamWindowBytes:      v1.StreamWindowBytes,
		PairingTTL:             time.Duration(v1.DefaultPairingTTLSeconds) * time.Second,
		ClaimMemoryTTL:         time.Duration(v1.ClaimMemoryTTLSeconds) * time.Second,
		PairRateLimitPerMinute: v1.DefaultPairRateLimitPerMinute,
		PairMaxPendingPerAgent: v1.DefaultPairMaxPendingPerAgent,
	}
}

func LoadFile(path string) (Config, error) {
	cfg := Default()
	raw, err := os.ReadFile(path)
	if err != nil {
		return cfg, fmt.Errorf("read config file: %w", err)
	}
	if err := json.Unmarshal(raw, &cfg); err != nil {
		return cfg, fmt.Errorf("parse config file: %w", err)
	}
	return cfg, nil
}

func (c *Config) applyDefaults() {
	def := Default()
	if strings.TrimSpace(c.ListenAddr) == "" {
		c.ListenAddr = def.ListenAddr
	}
	if strings.TrimSpace(c.AgentsFile) == "" {
		c.AgentsFile = def.AgentsFile
	}
	if c.MaxAgents <= 0 {
		c.MaxAgents = def.MaxAgents
	}
	if c.HeartbeatInterval <= 0 {
		c.HeartbeatInterval = def.HeartbeatInterval
	}
	if c.HeartbeatTimeout <= 0 {
		c.HeartbeatTimeout = def.HeartbeatTimeout
	}
	if c.MaxConcurrentStreams <= 0 {
		c.MaxConcurrentStreams = def.MaxConcurrentStreams
	}
	if c.MaxTransferStreams == 0 {
		c.MaxTransferStreams = def.MaxTransferStreams
		if c.MaxTransferStreams > c.MaxConcurrentStreams {
			c.MaxTransferStreams = c.MaxConcurrentStreams
		}
	}
	if c.StreamWindowBytes <= 0 {
		c.StreamWindowBytes = def.StreamWindowBytes
	}
	if c.PairingTTL <= 0 {
		c.PairingTTL = def.PairingTTL
	}
	if c.ClaimMemoryTTL <= 0 {
		c.ClaimMemoryTTL = def.ClaimMemoryTTL
	}
	if c.PairRateLimitPerMinute <= 0 {
		c.PairRateLimitPerMinute = def.PairRateLimitPerMinute
	}
	if c.PairMaxPendingPerAgent <= 0 {
		c.PairMaxPendingPerAgent = def.PairMaxPendingPerAgent
	}
}

func parseEnvDuration(raw string) (time.Duration, error) {
	trimmed := strings.TrimSpace(raw)
	if secs, err := strconv.Atoi(trimmed); err == nil {
		if secs <= 0 {
			return 0, errors.New("duration must be positive")
		}
		return time.Duration(secs) * time.Second, nil
	}
	d, err := time.ParseDuration(trimmed)
	if err != nil || d <= 0 {
		return 0, fmt.Errorf("must be a positive duration or seconds integer")
	}
	return d, nil
}

func parseEnvBool(raw string) (bool, error) {
	switch strings.ToLower(strings.TrimSpace(raw)) {
	case "1", "true", "yes", "on":
		return true, nil
	case "0", "false", "no", "off":
		return false, nil
	default:
		return strconv.ParseBool(strings.TrimSpace(raw))
	}
}

func ParseCIDRList(raw string) []string {
	var out []string
	for _, part := range strings.Split(raw, ",") {
		trimmed := strings.TrimSpace(part)
		if trimmed != "" {
			out = append(out, trimmed)
		}
	}
	return out
}

func (c *Config) ApplyEnv() error {
	if raw, ok := os.LookupEnv("MIRROR_RELAY_LISTEN"); ok && strings.TrimSpace(raw) != "" {
		c.ListenAddr = strings.TrimSpace(raw)
	}
	if raw, ok := os.LookupEnv("MIRROR_RELAY_PUBLIC_ORIGIN"); ok && strings.TrimSpace(raw) != "" {
		c.PublicOrigin = strings.TrimSpace(raw)
	}
	if raw, ok := os.LookupEnv("MIRROR_RELAY_AGENTS_FILE"); ok && strings.TrimSpace(raw) != "" {
		c.AgentsFile = strings.TrimSpace(raw)
	}
	if raw, ok := os.LookupEnv("MIRROR_RELAY_API_TOKEN"); ok && strings.TrimSpace(raw) != "" {
		c.APIToken = strings.TrimSpace(raw)
	}
	if raw, ok := os.LookupEnv("MIRROR_RELAY_TLS_CERT"); ok && strings.TrimSpace(raw) != "" {
		c.TLS.CertFile = strings.TrimSpace(raw)
	}
	if raw, ok := os.LookupEnv("MIRROR_RELAY_TLS_KEY"); ok && strings.TrimSpace(raw) != "" {
		c.TLS.KeyFile = strings.TrimSpace(raw)
	}
	if raw, ok := os.LookupEnv("MIRROR_RELAY_TRUSTED_PROXY"); ok && strings.TrimSpace(raw) != "" {
		val, err := parseEnvBool(raw)
		if err != nil {
			return fmt.Errorf("invalid MIRROR_RELAY_TRUSTED_PROXY value %q: %w", raw, err)
		}
		c.TrustedProxy = val
	}
	if raw, ok := os.LookupEnv("MIRROR_RELAY_TRUSTED_PROXY_CIDRS"); ok && strings.TrimSpace(raw) != "" {
		c.TrustedProxyCIDRs = ParseCIDRList(raw)
	}
	if raw, ok := os.LookupEnv("MIRROR_RELAY_ALLOW_INSECURE_HTTP"); ok && strings.TrimSpace(raw) != "" {
		val, err := parseEnvBool(raw)
		if err != nil {
			return fmt.Errorf("invalid MIRROR_RELAY_ALLOW_INSECURE_HTTP value %q: %w", raw, err)
		}
		c.AllowInsecureHTTP = val
	}
	if raw, ok := os.LookupEnv("MIRROR_RELAY_AUTO_REGISTER"); ok && strings.TrimSpace(raw) != "" {
		val, err := parseEnvBool(raw)
		if err != nil {
			return fmt.Errorf("invalid MIRROR_RELAY_AUTO_REGISTER value %q: %w", raw, err)
		}
		c.AutoRegister = val
	}
	if raw, ok := os.LookupEnv("MIRROR_RELAY_MAX_AGENTS"); ok && strings.TrimSpace(raw) != "" {
		val, err := strconv.Atoi(strings.TrimSpace(raw))
		if err != nil || val <= 0 {
			return fmt.Errorf("invalid MIRROR_RELAY_MAX_AGENTS value %q: must be a positive integer", raw)
		}
		c.MaxAgents = val
	}
	if raw, ok := os.LookupEnv("MIRROR_RELAY_MAX_CONCURRENT_STREAMS"); ok && strings.TrimSpace(raw) != "" {
		val, err := strconv.Atoi(strings.TrimSpace(raw))
		if err != nil || val <= 0 {
			return fmt.Errorf("invalid MIRROR_RELAY_MAX_CONCURRENT_STREAMS value %q: must be a positive integer", raw)
		}
		c.MaxConcurrentStreams = val
	}
	if raw, ok := os.LookupEnv("MIRROR_RELAY_MAX_TRANSFER_STREAMS"); ok && strings.TrimSpace(raw) != "" {
		val, err := strconv.Atoi(strings.TrimSpace(raw))
		if err != nil || val <= 0 {
			return fmt.Errorf("invalid MIRROR_RELAY_MAX_TRANSFER_STREAMS value %q: must be a positive integer", raw)
		}
		c.MaxTransferStreams = val
	}
	if raw, ok := os.LookupEnv("MIRROR_RELAY_PAIRING_TTL"); ok && strings.TrimSpace(raw) != "" {
		val, err := parseEnvDuration(raw)
		if err != nil {
			return fmt.Errorf("invalid MIRROR_RELAY_PAIRING_TTL value %q: %w", raw, err)
		}
		c.PairingTTL = val
	}
	if raw, ok := os.LookupEnv("MIRROR_RELAY_CLAIM_MEMORY_TTL"); ok && strings.TrimSpace(raw) != "" {
		val, err := parseEnvDuration(raw)
		if err != nil {
			return fmt.Errorf("invalid MIRROR_RELAY_CLAIM_MEMORY_TTL value %q: %w", raw, err)
		}
		c.ClaimMemoryTTL = val
	}
	if raw, ok := os.LookupEnv("MIRROR_RELAY_PAIR_RATE_LIMIT_PER_MINUTE"); ok && strings.TrimSpace(raw) != "" {
		val, err := strconv.Atoi(strings.TrimSpace(raw))
		if err != nil || val <= 0 {
			return fmt.Errorf("invalid MIRROR_RELAY_PAIR_RATE_LIMIT_PER_MINUTE value %q: must be a positive integer", raw)
		}
		c.PairRateLimitPerMinute = val
	}
	if raw, ok := os.LookupEnv("MIRROR_RELAY_PAIR_MAX_PENDING_PER_AGENT"); ok && strings.TrimSpace(raw) != "" {
		val, err := strconv.Atoi(strings.TrimSpace(raw))
		if err != nil || val <= 0 {
			return fmt.Errorf("invalid MIRROR_RELAY_PAIR_MAX_PENDING_PER_AGENT value %q: must be a positive integer", raw)
		}
		c.PairMaxPendingPerAgent = val
	}
	return nil
}

func (c *Config) Validate() error {
	c.applyDefaults()
	if c.MaxTransferStreams < 1 {
		return errors.New("maxTransferStreams must be >= 1")
	}
	if c.MaxTransferStreams > c.MaxConcurrentStreams {
		return fmt.Errorf("maxTransferStreams (%d) must not exceed maxConcurrentStreams (%d)", c.MaxTransferStreams, c.MaxConcurrentStreams)
	}
	if c.PairingTTL > MaxPairingTTL {
		return fmt.Errorf("pairingTtl must not exceed %s", MaxPairingTTL)
	}

	hasCert := strings.TrimSpace(c.TLS.CertFile) != ""
	hasKey := strings.TrimSpace(c.TLS.KeyFile) != ""
	if hasCert != hasKey {
		return errors.New("tls.certFile and tls.keyFile must both be provided")
	}
	hasDirectTLS := hasCert && hasKey

	modesEnabled := 0
	if hasDirectTLS {
		modesEnabled++
	}
	if c.TrustedProxy {
		modesEnabled++
	}
	if c.AllowInsecureHTTP {
		modesEnabled++
	}
	if modesEnabled == 0 {
		return errors.New("dotrack-plugin-mirror-relay requires exactly one deployment mode: direct TLS (--tls-cert + --tls-key), --trusted-proxy with --public-origin https://..., or explicit --allow-insecure-http")
	}
	if modesEnabled > 1 {
		return errors.New("deployment modes direct TLS, --trusted-proxy, and --allow-insecure-http are mutually exclusive")
	}

	c.PublicOrigin = strings.TrimRight(strings.TrimSpace(c.PublicOrigin), "/")
	if c.PublicOrigin != "" {
		parsed, err := url.Parse(c.PublicOrigin)
		if err != nil || parsed.Host == "" || parsed.User != nil || parsed.RawQuery != "" || parsed.Fragment != "" || (parsed.Path != "" && parsed.Path != "/") {
			return errors.New("publicOrigin must be a bare origin (e.g. https://relay.example.com)")
		}
		switch strings.ToLower(parsed.Scheme) {
		case "https":
		case "http":
			if !c.AllowInsecureHTTP {
				return errors.New("publicOrigin must use https:// unless --allow-insecure-http is enabled")
			}
		default:
			return errors.New("publicOrigin scheme must be https or http")
		}
		c.PublicOrigin = strings.ToLower(parsed.Scheme) + "://" + parsed.Host
	}

	if c.TrustedProxy && c.PublicOrigin == "" {
		return errors.New("--trusted-proxy mode requires --public-origin with https:// scheme")
	}

	c.parsedTrustedCIDRs = nil
	for _, rawCIDR := range c.TrustedProxyCIDRs {
		cidr := strings.TrimSpace(rawCIDR)
		if cidr == "" {
			continue
		}
		_, ipNet, err := net.ParseCIDR(cidr)
		if err != nil {
			if ip := net.ParseIP(cidr); ip != nil {
				maskBits := 32
				if ip.To4() == nil {
					maskBits = 128
				}
				ipNet = &net.IPNet{IP: ip, Mask: net.CIDRMask(maskBits, maskBits)}
			} else {
				return fmt.Errorf("invalid trustedProxyCidrs entry %q: %w", cidr, err)
			}
		}
		c.parsedTrustedCIDRs = append(c.parsedTrustedCIDRs, ipNet)
	}
	return nil
}

func (c *Config) HasDirectTLS() bool {
	return strings.TrimSpace(c.TLS.CertFile) != "" && strings.TrimSpace(c.TLS.KeyFile) != ""
}

func (c *Config) Mode() string {
	if c.HasDirectTLS() {
		return "direct_tls"
	}
	if c.TrustedProxy {
		return "trusted_proxy"
	}
	if c.AllowInsecureHTTP {
		return "http"
	}
	return "unconfigured"
}

func (c *Config) IsTrustedPeer(r *http.Request) bool {
	if !c.TrustedProxy || r == nil {
		return false
	}
	if len(c.parsedTrustedCIDRs) == 0 {
		return true
	}
	host := extractHostIP(r.RemoteAddr)
	ip := net.ParseIP(host)
	if ip == nil {
		return false
	}
	return c.isIPInTrustedCIDRs(ip)
}

func isSecureForwardedProto(raw string) bool {
	first, _, _ := strings.Cut(raw, ",")
	proto := strings.TrimSpace(first)
	return strings.EqualFold(proto, "https") || strings.EqualFold(proto, "wss")
}

func (c *Config) IsSecureRequest(r *http.Request) bool {
	if r != nil && r.TLS != nil {
		return true
	}
	if c.TrustedProxy {
		if !c.IsTrustedPeer(r) {
			return false
		}
		if proto := strings.TrimSpace(r.Header.Get("X-Forwarded-Proto")); proto != "" {
			return isSecureForwardedProto(proto)
		}
		return true
	}
	return false
}

func (c *Config) ClientIP(r *http.Request) string {
	if r == nil {
		return "unknown"
	}
	peer := extractHostIP(r.RemoteAddr)
	if c.IsTrustedPeer(r) {
		if realIP := strings.TrimSpace(r.Header.Get("X-Real-Ip")); realIP != "" {
			if parsed := net.ParseIP(realIP); parsed != nil {
				return parsed.String()
			}
		}
		if xff := strings.TrimSpace(r.Header.Get("X-Forwarded-For")); xff != "" {
			parts := strings.Split(xff, ",")
			for i := len(parts) - 1; i >= 0; i-- {
				cand := strings.TrimSpace(parts[i])
				if parsed := net.ParseIP(cand); parsed != nil {
					if !c.isIPInTrustedCIDRs(parsed) {
						return parsed.String()
					}
				}
			}
			for _, part := range parts {
				if parsed := net.ParseIP(strings.TrimSpace(part)); parsed != nil {
					return parsed.String()
				}
			}
		}
	}
	if peer == "" {
		return "unknown"
	}
	return peer
}

func (c *Config) isIPInTrustedCIDRs(ip net.IP) bool {
	for _, cidr := range c.parsedTrustedCIDRs {
		if cidr.Contains(ip) {
			return true
		}
	}
	return false
}

func extractHostIP(remoteAddr string) string {
	if remoteAddr == "" {
		return ""
	}
	host, _, err := net.SplitHostPort(remoteAddr)
	if err == nil {
		return host
	}
	return remoteAddr
}
