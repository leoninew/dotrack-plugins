package main

import (
	"bytes"
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"github.com/leoninew/dotrack-mirror/relays/mirror-relay/internal/config"
)

func TestCLIVersionAndAgentCommands(t *testing.T) {
	// version text & json
	var stdout, stderr bytes.Buffer
	if code := run([]string{"version"}, &stdout, &stderr); code != 0 {
		t.Fatalf("version exit=%d stderr=%s", code, stderr.String())
	}
	if !strings.Contains(stdout.String(), "mirror-relay") {
		t.Fatalf("unexpected version output: %q", stdout.String())
	}

	stdout.Reset()
	stderr.Reset()
	if code := run([]string{"version", "--json"}, &stdout, &stderr); code != 0 {
		t.Fatalf("version --json exit=%d stderr=%s", code, stderr.String())
	}
	var ver map[string]any
	if err := json.Unmarshal(stdout.Bytes(), &ver); err != nil {
		t.Fatalf("unmarshal version json: %v", err)
	}
	if ver["protocolVersion"] != float64(1) {
		t.Fatalf("unexpected protocolVersion: %+v", ver)
	}

	// agent add -> list -> rotate -> revoke
	agentsFile := filepath.Join(t.TempDir(), "agents.json")

	stdout.Reset()
	stderr.Reset()
	if code := run([]string{"agent", "add", "--agents-file", agentsFile, "--id", "build-win-01", "--relay-url", "https://relay.example.com"}, &stdout, &stderr); code != 0 {
		t.Fatalf("agent add exit=%d stderr=%s", code, stderr.String())
	}
	var added config.AgentConnectConfig
	if err := json.Unmarshal(stdout.Bytes(), &added); err != nil {
		t.Fatalf("unmarshal add output: %v", err)
	}
	if added.AgentID != "build-win-01" || added.RelayURL != "https://relay.example.com" || len(added.AgentSecret) < 16 {
		t.Fatalf("unexpected add config: %+v", added)
	}

	rawStore, err := os.ReadFile(agentsFile)
	if err != nil {
		t.Fatalf("read agents.json: %v", err)
	}
	if strings.Contains(string(rawStore), added.AgentSecret) {
		t.Fatal("plaintext secret must not appear in agents.json")
	}

	stdout.Reset()
	stderr.Reset()
	if code := run([]string{"agent", "list", "--agents-file", agentsFile, "--json"}, &stdout, &stderr); code != 0 {
		t.Fatalf("agent list exit=%d stderr=%s", code, stderr.String())
	}
	var list []config.AgentSummary
	if err := json.Unmarshal(stdout.Bytes(), &list); err != nil {
		t.Fatalf("unmarshal list output: %v", err)
	}
	if len(list) != 1 || list[0].AgentID != "build-win-01" || list[0].Status != "active" {
		t.Fatalf("unexpected list output: %+v", list)
	}

	stdout.Reset()
	stderr.Reset()
	if code := run([]string{"agent", "rotate", "--agents-file", agentsFile, "--id", "build-win-01"}, &stdout, &stderr); code != 0 {
		t.Fatalf("agent rotate exit=%d stderr=%s", code, stderr.String())
	}
	var rotated config.AgentConnectConfig
	if err := json.Unmarshal(stdout.Bytes(), &rotated); err != nil {
		t.Fatalf("unmarshal rotate output: %v", err)
	}
	if rotated.AgentSecret == added.AgentSecret {
		t.Fatal("expected rotate to issue a new secret")
	}

	stdout.Reset()
	stderr.Reset()
	if code := run([]string{"agent", "revoke", "--agents-file", agentsFile, "--id", "build-win-01"}, &stdout, &stderr); code != 0 {
		t.Fatalf("agent revoke exit=%d stderr=%s", code, stderr.String())
	}

	// serve without deployment mode fails cleanly with exit code 1.
	stdout.Reset()
	stderr.Reset()
	if code := run([]string{"serve", "--agents-file", agentsFile}, &stdout, &stderr); code != 1 {
		t.Fatalf("expected exit code 1 for serve without mode, got %d (stderr=%s)", code, stderr.String())
	}

	// unknown subcommand returns exit code 2.
	stdout.Reset()
	stderr.Reset()
	if code := run([]string{"unknown-cmd"}, &stdout, &stderr); code != 2 {
		t.Fatalf("expected exit code 2 for unknown subcommand, got %d", code)
	}
}
