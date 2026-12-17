package main

import (
	"bytes"
	"crypto/ed25519"
	"encoding/base64"
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"github.com/leoninew/dotrack-mirror/relays/mirror-relay/internal/config"
	v1 "github.com/leoninew/dotrack-mirror/relays/mirror-relay/protocol/v1"
)

func testPubKey(seedByte byte) (string, string) {
	priv := ed25519.NewKeyFromSeed(bytes.Repeat([]byte{seedByte}, ed25519.SeedSize))
	pub := priv.Public().(ed25519.PublicKey)
	return base64.RawURLEncoding.EncodeToString(pub), v1.PublicKeyFingerprint(pub)
}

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

	// agent add -> list -> rotate -> revoke (pure Ed25519 schema v2)
	agentsFile := filepath.Join(t.TempDir(), "agents.json")
	pub1, fp1 := testPubKey(0x11)
	pub2, fp2 := testPubKey(0x22)

	// Legacy --secret flag must be rejected with exit code 2.
	stdout.Reset()
	stderr.Reset()
	if code := run([]string{"agent", "add", "--agents-file", agentsFile, "--id", "build-win-01", "--secret", "sec_legacy_123456"}, &stdout, &stderr); code != 2 {
		t.Fatalf("expected exit code 2 for removed --secret flag, got %d", code)
	}

	// Missing --device-id or --public-key fails with exit code 2.
	stdout.Reset()
	stderr.Reset()
	if code := run([]string{"agent", "add", "--agents-file", agentsFile, "--id", "build-win-01"}, &stdout, &stderr); code != 2 {
		t.Fatalf("expected exit code 2 when missing --device-id/--public-key, got %d", code)
	}

	stdout.Reset()
	stderr.Reset()
	if code := run([]string{
		"agent", "add",
		"--agents-file", agentsFile,
		"--id", "build-win-01",
		"--device-id", "dev-win0000000001",
		"--public-key", pub1,
	}, &stdout, &stderr); code != 0 {
		t.Fatalf("agent add exit=%d stderr=%s", code, stderr.String())
	}
	var added config.AgentRecord
	if err := json.Unmarshal(stdout.Bytes(), &added); err != nil {
		t.Fatalf("unmarshal add output: %v", err)
	}
	if added.AgentID != "build-win-01" || added.DeviceID != "dev-win0000000001" || added.PublicKey != pub1 || added.Fingerprint != fp1 {
		t.Fatalf("unexpected add record: %+v", added)
	}

	rawStore, err := os.ReadFile(agentsFile)
	if err != nil {
		t.Fatalf("read agents.json: %v", err)
	}
	if !strings.Contains(string(rawStore), `"version": 2`) || !strings.Contains(string(rawStore), pub1) {
		t.Fatalf("expected schema v2 agents.json with publicKey, got %s", string(rawStore))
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
	if len(list) != 1 || list[0].AgentID != "build-win-01" || list[0].DeviceID != "dev-win0000000001" || list[0].Fingerprint != fp1 || list[0].Status != "active" {
		t.Fatalf("unexpected list output: %+v", list)
	}

	stdout.Reset()
	stderr.Reset()
	if code := run([]string{
		"agent", "rotate",
		"--agents-file", agentsFile,
		"--id", "build-win-01",
		"--device-id", "dev-win0000000002",
		"--public-key", pub2,
	}, &stdout, &stderr); code != 0 {
		t.Fatalf("agent rotate exit=%d stderr=%s", code, stderr.String())
	}
	var rotated config.AgentRecord
	if err := json.Unmarshal(stdout.Bytes(), &rotated); err != nil {
		t.Fatalf("unmarshal rotate output: %v", err)
	}
	if rotated.DeviceID != "dev-win0000000002" || rotated.PublicKey != pub2 || rotated.Fingerprint != fp2 {
		t.Fatalf("unexpected rotate output: %+v", rotated)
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
