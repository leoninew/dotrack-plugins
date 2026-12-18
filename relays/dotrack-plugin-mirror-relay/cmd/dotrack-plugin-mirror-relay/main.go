package main

import (
	"context"
	"encoding/json"
	"flag"
	"fmt"
	"io"
	"log/slog"
	"os"
	"os/signal"
	"runtime"
	"strings"
	"syscall"
	"time"

	"github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/internal/config"
	"github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/internal/server"
	v1 "github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/protocol/v1"
)

var (
	Version   = "dev"
	Commit    = "none"
	BuildDate = "unknown"
)

func main() {
	os.Exit(run(os.Args[1:], os.Stdout, os.Stderr))
}

func run(args []string, stdout, stderr io.Writer) int {
	if len(args) == 0 {
		printUsage(stderr)
		return 2
	}
	switch args[0] {
	case "serve":
		return runServe(args[1:], stdout, stderr)
	case "agent":
		return runAgent(args[1:], stdout, stderr)
	case "version":
		return runVersion(args[1:], stdout, stderr)
	case "-h", "--help", "help":
		printUsage(stdout)
		return 0
	default:
		fmt.Fprintf(stderr, "unknown subcommand %q\n", args[0])
		printUsage(stderr)
		return 2
	}
}

func printUsage(w io.Writer) {
	fmt.Fprintln(w, "Usage:")
	fmt.Fprintln(w, "  dotrack-plugin-mirror-relay serve [flags]")
	fmt.Fprintln(w, "  dotrack-plugin-mirror-relay agent <add|list|rotate|revoke> [flags]")
	fmt.Fprintln(w, "  dotrack-plugin-mirror-relay version [--json]")
}

func runVersion(args []string, stdout, stderr io.Writer) int {
	fs := flag.NewFlagSet("version", flag.ContinueOnError)
	fs.SetOutput(stderr)
	jsonOutput := fs.Bool("json", false, "Output version metadata as JSON")
	if err := fs.Parse(args); err != nil {
		return 2
	}
	if *jsonOutput {
		return printJSON(stdout, stderr, map[string]any{
			"version":         Version,
			"commit":          Commit,
			"buildDate":       BuildDate,
			"goVersion":       runtime.Version(),
			"protocolVersion": v1.Version,
		})
	}
	fmt.Fprintf(stdout, "dotrack-plugin-mirror-relay %s (commit %s, built %s, %s, protocol v%d)\n",
		Version, Commit, BuildDate, runtime.Version(), v1.Version)
	return 0
}

func runServe(args []string, stdout, stderr io.Writer) int {
	fs := flag.NewFlagSet("serve", flag.ContinueOnError)
	fs.SetOutput(stderr)

	configPath := fs.String("config", "", "Path to JSON config file")
	listenAddr := fs.String("listen", "", "Listen address (e.g. :8443 or 127.0.0.1:0)")
	publicOrigin := fs.String("public-origin", "", "Public origin (e.g. https://relay.example.com)")
	agentsFile := fs.String("agents-file", "", "Path to agents JSON store (schema v2)")
	apiToken := fs.String("api-token", "", "Optional bearer token for GET /v1/agents*")
	tlsCert := fs.String("tls-cert", "", "TLS certificate file path (direct TLS mode)")
	tlsKey := fs.String("tls-key", "", "TLS private key file path (direct TLS mode)")
	trustedProxy := fs.Bool("trusted-proxy", false, "Run behind a TLS-terminating reverse proxy")
	trustedProxyCIDRs := fs.String("trusted-proxy-cidrs", "", "Comma-separated CIDR or IP list of trusted reverse proxies")
	allowInsecureHTTP := fs.Bool("allow-insecure-http", false, "Allow plain HTTP for LAN or local testing")
	autoRegister := fs.Bool("auto-register", true, "Auto-register new agents on first connect (TOFU)")
	maxAgents := fs.Int("max-agents", 0, "Maximum active registered agents (default 128)")
	maxConcurrentStreams := fs.Int("max-concurrent-streams", 0, "Maximum concurrent exec streams per agent tunnel (default 64)")
	maxTransferStreams := fs.Int("max-transfer-streams", 0, "Maximum concurrent file transfer streams on relay (default 8)")
	heartbeatInterval := fs.Duration("heartbeat-interval", 0, "Tunnel heartbeat interval (default 20s)")
	heartbeatTimeout := fs.Duration("heartbeat-timeout", 0, "Tunnel heartbeat timeout (default 10s)")
	pairingTTL := fs.Duration("pairing-ttl", 0, "Device pairing ticket TTL (default 120s, max 180s)")
	claimMemoryTTL := fs.Duration("claim-memory-ttl", 0, "Approved pairing claim retention TTL (default 60s)")
	pairRateLimit := fs.Int("pair-rate-limit", 0, "Max pairing/auth requests per client IP per minute (default 10)")
	pairMaxPending := fs.Int("pair-max-pending", 0, "Max pending pairing requests per target agent (default 5)")

	if err := fs.Parse(args); err != nil {
		return 2
	}

	cfg := config.Default()
	if *configPath != "" {
		loaded, err := config.LoadFile(*configPath)
		if err != nil {
			fmt.Fprintf(stderr, "config error: %v\n", err)
			return 1
		}
		cfg = loaded
	}
	if err := cfg.ApplyEnv(); err != nil {
		fmt.Fprintf(stderr, "config env error: %v\n", err)
		return 1
	}

	fs.Visit(func(f *flag.Flag) {
		switch f.Name {
		case "listen":
			cfg.ListenAddr = *listenAddr
		case "public-origin":
			cfg.PublicOrigin = *publicOrigin
		case "agents-file":
			cfg.AgentsFile = *agentsFile
		case "api-token":
			cfg.APIToken = *apiToken
		case "tls-cert":
			cfg.TLS.CertFile = *tlsCert
		case "tls-key":
			cfg.TLS.KeyFile = *tlsKey
		case "trusted-proxy":
			cfg.TrustedProxy = *trustedProxy
		case "trusted-proxy-cidrs":
			cfg.TrustedProxyCIDRs = config.ParseCIDRList(*trustedProxyCIDRs)
		case "allow-insecure-http":
			cfg.AllowInsecureHTTP = *allowInsecureHTTP
		case "auto-register":
			cfg.AutoRegister = *autoRegister
		case "max-agents":
			cfg.MaxAgents = *maxAgents
		case "max-concurrent-streams":
			cfg.MaxConcurrentStreams = *maxConcurrentStreams
		case "max-transfer-streams":
			if *maxTransferStreams <= 0 {
				cfg.MaxTransferStreams = -1
			} else {
				cfg.MaxTransferStreams = *maxTransferStreams
			}
		case "heartbeat-interval":
			if *heartbeatInterval > 0 {
				cfg.HeartbeatInterval = *heartbeatInterval
			}
		case "heartbeat-timeout":
			if *heartbeatTimeout > 0 {
				cfg.HeartbeatTimeout = *heartbeatTimeout
			}
		case "pairing-ttl":
			if *pairingTTL > 0 {
				cfg.PairingTTL = *pairingTTL
			}
		case "claim-memory-ttl":
			if *claimMemoryTTL > 0 {
				cfg.ClaimMemoryTTL = *claimMemoryTTL
			}
		case "pair-rate-limit":
			cfg.PairRateLimitPerMinute = *pairRateLimit
		case "pair-max-pending":
			cfg.PairMaxPendingPerAgent = *pairMaxPending
		}
	})

	logger := slog.New(slog.NewTextHandler(stderr, &slog.HandlerOptions{
		Level: slog.LevelInfo,
	}))
	slog.SetDefault(logger)

	if err := cfg.Validate(); err != nil {
		slog.Error("invalid relay config", "err", err)
		return 1
	}

	store, err := config.OpenAgentStore(cfg.AgentsFile)
	if err != nil {
		slog.Error("open agents store failed", "path", cfg.AgentsFile, "err", err)
		return 1
	}

	srv, err := server.New(cfg, store, Version)
	if err != nil {
		slog.Error("initialize relay failed", "err", err)
		return 1
	}

	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()

	slog.Info("dotrack-plugin-mirror-relay starting",
		"version", Version,
		"listen", cfg.ListenAddr,
		"mode", cfg.Mode(),
		"publicOrigin", cfg.PublicOrigin,
		"autoRegister", cfg.AutoRegister,
		"maxAgents", cfg.MaxAgents,
		"maxTransferStreams", cfg.MaxTransferStreams,
		"agentsCount", len(store.List()),
		"agentsFile", cfg.AgentsFile,
		"apiTokenConfigured", cfg.APIToken != "",
	)
	if err := srv.ListenAndServe(ctx); err != nil {
		slog.Error("dotrack-plugin-mirror-relay stopped with error", "err", err)
		return 1
	}
	slog.Info("dotrack-plugin-mirror-relay stopped")
	_ = stdout
	return 0
}

func runAgent(args []string, stdout, stderr io.Writer) int {
	if len(args) == 0 {
		fmt.Fprintln(stderr, "Usage: dotrack-plugin-mirror-relay agent <add|list|rotate|revoke> [flags]")
		return 2
	}
	action := args[0]
	fs := flag.NewFlagSet("agent "+action, flag.ContinueOnError)
	fs.SetOutput(stderr)

	configPath := fs.String("config", "", "Path to JSON config file")
	agentsFile := fs.String("agents-file", "", "Path to agents JSON store (schema v2)")
	agentID := fs.String("id", "", "Agent ID matching "+v1.AgentIDPattern)
	deviceID := fs.String("device-id", "", "Ed25519 device ID matching "+v1.ClientDeviceIDPattern)
	publicKey := fs.String("public-key", "", "Ed25519 32-byte raw public key (base64url, no padding)")
	jsonOutput := fs.Bool("json", false, "Format list output as JSON")

	if err := fs.Parse(args[1:]); err != nil {
		return 2
	}

	cfg := config.Default()
	if *configPath != "" {
		loaded, err := config.LoadFile(*configPath)
		if err != nil {
			fmt.Fprintf(stderr, "config error: %v\n", err)
			return 1
		}
		cfg = loaded
	}
	if err := cfg.ApplyEnv(); err != nil {
		fmt.Fprintf(stderr, "config env error: %v\n", err)
		return 1
	}
	if *agentsFile != "" {
		cfg.AgentsFile = *agentsFile
	}

	store, err := config.OpenAgentStore(cfg.AgentsFile)
	if err != nil {
		fmt.Fprintf(stderr, "open agents store: %v\n", err)
		return 1
	}

	switch action {
	case "add":
		if strings.TrimSpace(*agentID) == "" || strings.TrimSpace(*deviceID) == "" || strings.TrimSpace(*publicKey) == "" {
			fmt.Fprintln(stderr, "--id, --device-id, and --public-key are required")
			return 2
		}
		rec, err := store.AddKey(strings.TrimSpace(*agentID), strings.TrimSpace(*deviceID), strings.TrimSpace(*publicKey))
		if err != nil {
			fmt.Fprintf(stderr, "add agent failed: %v\n", err)
			return 1
		}
		return printJSON(stdout, stderr, rec)

	case "rotate":
		if strings.TrimSpace(*agentID) == "" || strings.TrimSpace(*deviceID) == "" || strings.TrimSpace(*publicKey) == "" {
			fmt.Fprintln(stderr, "--id, --device-id, and --public-key are required")
			return 2
		}
		rec, err := store.RotateKey(strings.TrimSpace(*agentID), strings.TrimSpace(*deviceID), strings.TrimSpace(*publicKey))
		if err != nil {
			fmt.Fprintf(stderr, "rotate agent failed: %v\n", err)
			return 1
		}
		return printJSON(stdout, stderr, rec)

	case "revoke":
		if strings.TrimSpace(*agentID) == "" {
			fmt.Fprintln(stderr, "--id is required")
			return 2
		}
		if err := store.Revoke(strings.TrimSpace(*agentID)); err != nil {
			fmt.Fprintf(stderr, "revoke agent failed: %v\n", err)
			return 1
		}
		return printJSON(stdout, stderr, map[string]string{
			"agentId": strings.TrimSpace(*agentID),
			"status":  "revoked",
		})

	case "list":
		items := store.List()
		if *jsonOutput {
			return printJSON(stdout, stderr, items)
		}
		for _, item := range items {
			fmt.Fprintf(stdout, "%s\t%s\t%s\t%s\t%s\n", item.AgentID, item.DeviceID, item.Status, item.UpdatedAt.Format(time.RFC3339), item.Fingerprint)
		}
		return 0

	default:
		fmt.Fprintf(stderr, "unknown agent subcommand %q\n", action)
		return 2
	}
}

func printJSON(stdout, stderr io.Writer, v any) int {
	enc := json.NewEncoder(stdout)
	enc.SetIndent("", "  ")
	if err := enc.Encode(v); err != nil {
		fmt.Fprintf(stderr, "encode json: %v\n", err)
		return 1
	}
	return 0
}
