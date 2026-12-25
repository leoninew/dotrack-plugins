package server_test

import (
	"bytes"
	"context"
	"encoding/json"
	"log/slog"
	"net/http"
	"strings"
	"testing"
	"time"

	"github.com/coder/websocket"

	"github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/internal/config"
	"github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/internal/registry"
	v1 "github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/protocol/v1"
)

func TestAgentsCapabilitiesTagFilteringAndDetailEndpoint(t *testing.T) {
	const apiToken = "tok_stage3_admin_api_01234567"
	gpuAgent := makeAgentIdentity("agent-gpu", "dev-gpu0000000001", 0x61)
	winAgent := makeAgentIdentity("agent-win", "dev-win0000000002", 0x62)

	_, _, ts := newTestRelay(t, func(c *config.Config) {
		c.APIToken = apiToken
	}, gpuAgent.record(), winAgent.record())

	gpuConn, _ := connectMockAgent(t, ts, gpuAgent, v1.AuthHelloPayload{
		OS:              "linux",
		Arch:            "amd64",
		Hostname:        "gpu-node-01",
		WorkDir:         "/workspace",
		AgentVersion:    "0.4.0",
		ProtocolVersion: 1,
		Tags:            []string{"linux", "gpu", "dotnet"},
		Capabilities: &v1.AgentCapabilitiesPayload{
			PolicyMode:      "allowlist",
			AllowShell:      false,
			AllowedCommands: []string{"git", "dotnet"},
			ExposedTools: []v1.ExposedToolPayload{
				{Name: "git", Available: true, Path: "/usr/bin/git"},
				{Name: "dotnet", Available: true, Path: "/usr/bin/dotnet"},
			},
			SupportsE2EE:   true,
			RequireE2EE:    true,
			SupportsDetach: true,
		},
	})
	defer gpuConn.CloseNow()

	winConn, _ := connectMockAgent(t, ts, winAgent, v1.AuthHelloPayload{
		OS:              "windows",
		Arch:            "amd64",
		Hostname:        "win-box-02",
		ProtocolVersion: 1,
		Tags:            []string{"windows"},
	})
	defer winConn.CloseNow()

	doGet := func(path, token string) *http.Response {
		req, _ := http.NewRequest(http.MethodGet, ts.URL+path, nil)
		if token != "" {
			req.Header.Set("Authorization", "Bearer "+token)
		}
		resp, err := http.DefaultClient.Do(req)
		if err != nil {
			t.Fatalf("GET %s: %v", path, err)
		}
		return resp
	}

	// GET /v1/agents returns both with tags and capabilities.
	allResp := doGet("/v1/agents", apiToken)
	var allBody struct {
		Agents []registry.AgentSnapshot `json:"agents"`
	}
	_ = json.NewDecoder(allResp.Body).Decode(&allBody)
	allResp.Body.Close()
	if allResp.StatusCode != http.StatusOK || len(allBody.Agents) != 2 {
		t.Fatalf("expected 2 agents, got status=%d count=%d", allResp.StatusCode, len(allBody.Agents))
	}

	// Case-insensitive ?tag=GPU filters to agent-gpu only.
	tagResp := doGet("/v1/agents?tag=GPU", apiToken)
	var tagBody struct {
		Agents []registry.AgentSnapshot `json:"agents"`
	}
	_ = json.NewDecoder(tagResp.Body).Decode(&tagBody)
	tagResp.Body.Close()
	if tagResp.StatusCode != http.StatusOK || len(tagBody.Agents) != 1 || tagBody.Agents[0].AgentID != "agent-gpu" {
		t.Fatalf("expected agent-gpu for ?tag=GPU, got status=%d body=%+v", tagResp.StatusCode, tagBody)
	}
	if tagBody.Agents[0].Capabilities == nil || !tagBody.Agents[0].Capabilities.RequireE2EE || tagBody.Agents[0].Capabilities.PolicyMode != "allowlist" {
		t.Fatalf("capabilities mismatch: %+v", tagBody.Agents[0].Capabilities)
	}

	// Unmatched tag returns empty list.
	noneResp := doGet("/v1/agents?tag=nonexistent", apiToken)
	var noneBody struct {
		Agents []registry.AgentSnapshot `json:"agents"`
	}
	_ = json.NewDecoder(noneResp.Body).Decode(&noneBody)
	noneResp.Body.Close()
	if noneResp.StatusCode != http.StatusOK || len(noneBody.Agents) != 0 {
		t.Fatalf("expected 0 agents for unmatched tag, got status=%d body=%+v", noneResp.StatusCode, noneBody)
	}

	// GET /v1/agents/{agentId} requires auth.
	unauthResp := doGet("/v1/agents/agent-gpu", "")
	unauthResp.Body.Close()
	if unauthResp.StatusCode != http.StatusUnauthorized {
		t.Fatalf("expected 401 without bearer token, got %d", unauthResp.StatusCode)
	}

	// Invalid agentId -> 400.
	badIDResp := doGet("/v1/agents/-bad", apiToken)
	badIDResp.Body.Close()
	if badIDResp.StatusCode != http.StatusBadRequest {
		t.Fatalf("expected 400 for invalid agentId, got %d", badIDResp.StatusCode)
	}

	// Offline agent -> 404 agent_offline.
	offResp := doGet("/v1/agents/offline-agent", apiToken)
	var offErr v1.ErrorResponse
	_ = json.NewDecoder(offResp.Body).Decode(&offErr)
	offResp.Body.Close()
	if offResp.StatusCode != http.StatusNotFound || offErr.Code != v1.CodeAgentOffline {
		t.Fatalf("expected 404 agent_offline, got %d %+v", offResp.StatusCode, offErr)
	}

	// Online agent detail -> 200 {"agent": ...}.
	detResp := doGet("/v1/agents/agent-gpu", apiToken)
	var detBody struct {
		Agent registry.AgentSnapshot `json:"agent"`
	}
	_ = json.NewDecoder(detResp.Body).Decode(&detBody)
	detResp.Body.Close()
	if detResp.StatusCode != http.StatusOK || detBody.Agent.AgentID != "agent-gpu" || detBody.Agent.Capabilities == nil || len(detBody.Agent.Capabilities.ExposedTools) != 2 {
		t.Fatalf("unexpected detail response: status=%d body=%+v", detResp.StatusCode, detBody)
	}
}

func TestJobControlEndpointErrorMappingsRateLimitAndZeroTokenLeak(t *testing.T) {
	var logBuf lockedBuffer
	prevLogger := slog.Default()
	slog.SetDefault(slog.New(slog.NewTextHandler(&logBuf, &slog.HandlerOptions{Level: slog.LevelDebug})))
	t.Cleanup(func() { slog.SetDefault(prevLogger) })

	const (
		agentID         = "build-jobs-01"
		callerToken     = "tok_jobs_secret_never_log_11111"
		deviceAuthToken = "mdt_jobs_secret_never_log_22222"
	)
	jobsAgent := makeAgentIdentity(agentID, "dev-jobs000000001", 0x63)

	_, _, ts := newTestRelay(t, func(c *config.Config) {
		c.PairRateLimitPerMinute = 9
	}, jobsAgent.record())

	postJob := func(body any) *http.Response {
		raw, _ := json.Marshal(body)
		resp, err := http.Post(ts.URL+"/v1/jobs", "application/json", bytes.NewReader(raw))
		if err != nil {
			t.Fatalf("POST /v1/jobs: %v", err)
		}
		return resp
	}

	// Validation errors (do not consume rate limit).
	for _, bad := range []v1.JobControlHTTPRequest{
		{AgentID: "-bad", Action: "list"},
		{AgentID: agentID, Action: "delete"},
		{AgentID: agentID, Action: "logs"}, // missing jobId
		{AgentID: agentID, Action: "logs", JobID: "job_1", TailBytes: -1},
	} {
		r := postJob(bad)
		r.Body.Close()
		if r.StatusCode != http.StatusBadRequest {
			t.Fatalf("expected 400 for %+v, got %d", bad, r.StatusCode)
		}
	}

	// Offline agent -> 503 agent_offline (consumes attempt #1).
	offResp := postJob(v1.JobControlHTTPRequest{AgentID: agentID, Action: "list"})
	var offErr v1.ErrorResponse
	_ = json.NewDecoder(offResp.Body).Decode(&offErr)
	offResp.Body.Close()
	if offResp.StatusCode != http.StatusServiceUnavailable || offErr.Code != v1.CodeAgentOffline {
		t.Fatalf("expected 503 agent_offline, got %d %+v", offResp.StatusCode, offErr)
	}

	// Connect mock agent answering FrameJobControl.
	agentConn, _ := connectMockAgent(t, ts, jobsAgent, v1.AuthHelloPayload{
		ProtocolVersion: 1,
	})
	defer agentConn.CloseNow()

	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	go func() {
		for {
			_, raw, err := agentConn.Read(ctx)
			if err != nil {
				return
			}
			f, err := v1.DecodeFrame(raw)
			if err != nil || f.Type != v1.FrameJobControl {
				continue
			}
			req, _ := v1.DecodeJSONPayload[v1.JobControlPayload](f)
			var res v1.JobControlResultPayload
			res.RequestID = req.RequestID

			switch req.JobID {
			case "err_caller_auth":
				res.ErrorCode = string(v1.CodeCallerAuthFailed)
			case "err_token_expired":
				res.ErrorCode = string(v1.CodeDeviceTokenExpired)
			case "err_not_trusted":
				res.ErrorCode = string(v1.CodeDeviceNotTrusted)
			case "err_revoked":
				res.ErrorCode = string(v1.CodeDeviceRevoked)
			case "err_policy":
				res.ErrorCode = string(v1.CodePolicyDenied)
			case "err_missing":
				res.ErrorCode = string(v1.CodeJobNotFound)
			default:
				if req.CallerToken != callerToken || req.DeviceAuthToken != deviceAuthToken {
					res.ErrorCode = string(v1.CodeCallerAuthFailed)
				} else {
					res.OK = true
					exitZero := 0
					stdout := "build ok\n"
					stderr := ""
					truncated := false
					job := v1.JobSummary{
						JobID:    "job_a1b2c3d4e5f60708",
						AgentID:  agentID,
						Status:   "completed",
						ExitCode: &exitZero,
					}
					if req.Action == "list" {
						res.Jobs = []v1.JobSummary{job}
					} else {
						res.Job = &job
						res.Stdout = &stdout
						res.Stderr = &stderr
						res.Truncated = &truncated
					}
				}
			}
			out, _ := v1.EncodeJSONFrame(v1.FrameJobControlResult, 0, v1.FlagFin, res)
			_ = agentConn.Write(ctx, websocket.MessageBinary, out)
		}
	}()

	// Attempt #2: list succeeds with blind token forwarding.
	listResp := postJob(v1.JobControlHTTPRequest{
		AgentID:         agentID,
		Action:          "list",
		CallerToken:     callerToken,
		ClientDeviceID:  "dev-9f8e7d6c5b4a3210",
		DeviceAuthToken: deviceAuthToken,
	})
	var listRes v1.JobControlResultPayload
	_ = json.NewDecoder(listResp.Body).Decode(&listRes)
	listResp.Body.Close()
	if listResp.StatusCode != http.StatusOK || !listRes.OK || len(listRes.Jobs) != 1 || listRes.Jobs[0].JobID != "job_a1b2c3d4e5f60708" {
		t.Fatalf("list failed: status=%d res=%+v", listResp.StatusCode, listRes)
	}

	// Attempt #3: logs succeeds with stdout/stderr/truncated preserved.
	logsResp := postJob(v1.JobControlHTTPRequest{
		AgentID:         agentID,
		Action:          "logs",
		JobID:           "job_a1b2c3d4e5f60708",
		TailBytes:       4096,
		CallerToken:     callerToken,
		ClientDeviceID:  "dev-9f8e7d6c5b4a3210",
		DeviceAuthToken: deviceAuthToken,
	})
	var logsRes v1.JobControlResultPayload
	_ = json.NewDecoder(logsResp.Body).Decode(&logsRes)
	logsResp.Body.Close()
	if logsResp.StatusCode != http.StatusOK || !logsRes.OK || logsRes.Stdout == nil || *logsRes.Stdout != "build ok\n" || logsRes.Stderr == nil || *logsRes.Stderr != "" || logsRes.Truncated == nil || *logsRes.Truncated {
		t.Fatalf("logs failed: status=%d res=%+v", logsResp.StatusCode, logsRes)
	}

	// Attempts #4..#9: error code -> HTTP status mappings.
	for _, tc := range []struct {
		jobID      string
		wantStatus int
		wantCode   v1.ErrorCode
	}{
		{"err_caller_auth", http.StatusUnauthorized, v1.CodeCallerAuthFailed},
		{"err_token_expired", http.StatusUnauthorized, v1.CodeDeviceTokenExpired},
		{"err_not_trusted", http.StatusForbidden, v1.CodeDeviceNotTrusted},
		{"err_revoked", http.StatusForbidden, v1.CodeDeviceRevoked},
		{"err_policy", http.StatusForbidden, v1.CodePolicyDenied},
		{"err_missing", http.StatusNotFound, v1.CodeJobNotFound},
	} {
		r := postJob(v1.JobControlHTTPRequest{AgentID: agentID, Action: "status", JobID: tc.jobID})
		var er v1.ErrorResponse
		_ = json.NewDecoder(r.Body).Decode(&er)
		r.Body.Close()
		if r.StatusCode != tc.wantStatus || er.Code != tc.wantCode {
			t.Fatalf("job %s: want %d/%s got %d/%s", tc.jobID, tc.wantStatus, tc.wantCode, r.StatusCode, er.Code)
		}
	}

	// Attempt #10 exceeds PairRateLimitPerMinute=9 -> 429 + Retry-After: 30.
	rateResp := postJob(v1.JobControlHTTPRequest{AgentID: agentID, Action: "list"})
	var rateErr v1.ErrorResponse
	_ = json.NewDecoder(rateResp.Body).Decode(&rateErr)
	rateResp.Body.Close()
	if rateResp.StatusCode != http.StatusTooManyRequests || rateResp.Header.Get("Retry-After") != "30" || rateErr.Code != v1.CodePairingRateLimited {
		t.Fatalf("expected 429 pairing_rate_limited, got %d header=%q err=%+v", rateResp.StatusCode, rateResp.Header.Get("Retry-After"), rateErr)
	}

	// Ensure neither callerToken nor deviceAuthToken ever appeared in logs.
	logs := logBuf.String()
	if strings.Contains(logs, callerToken) || strings.Contains(logs, deviceAuthToken) {
		t.Fatalf("sensitive token leaked into relay logs: %s", logs)
	}
}

func TestExecEncryptedFramesOpaquePassthrough(t *testing.T) {
	const agentID = "build-e2ee-01"
	e2eeAgent := makeAgentIdentity(agentID, "dev-e2ee000000001", 0x64)

	_, _, ts := newTestRelay(t, nil, e2eeAgent.record())

	agentConn, _ := connectMockAgent(t, ts, e2eeAgent, v1.AuthHelloPayload{
		ProtocolVersion: 1,
	})
	defer agentConn.CloseNow()

	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	clientPub := "hSDwCYkwp1R0i33ctD73Wg2_Og0mOBr066SpjqqbTmo"
	agentPub := "3p7bfXt9wbTTW2HC7OQ1Nz-DQ8hbeGdNrfx-FG-IK08"
	opaqueStdinCipher := []byte{0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xaa, 0xbb, 0xcc, 0xdd, 0xee, 0xff}
	opaqueStdoutCipher := []byte{0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66}

	agentErrCh := make(chan error, 1)
	go func() {
		_, rawOpen, err := agentConn.Read(ctx)
		if err != nil {
			agentErrCh <- err
			return
		}
		fOpen, err := v1.DecodeFrame(rawOpen)
		if err != nil || fOpen.Type != v1.FrameExecOpen {
			agentErrCh <- err
			return
		}
		openPayload, err := v1.DecodeJSONPayload[v1.ExecOpenPayload](fOpen)
		if err != nil || openPayload.E2EE == nil || openPayload.E2EE.EphemeralPublicKey != clientPub {
			t.Errorf("E2EE handshake not preserved on EXEC_OPEN: %+v err=%v", openPayload, err)
			agentErrCh <- nil
			return
		}
		sid := fOpen.StreamID

		started, _ := v1.EncodeJSONFrame(v1.FrameExecStarted, sid, v1.FlagNone, v1.ExecStartedPayload{
			RequestID: openPayload.RequestID,
			PID:       777,
			StartedAt: "2026-12-17T06:00:00Z",
			E2EE: &v1.E2EEHandshakePayload{
				Algorithm:          v1.E2EEAlgorithmX25519AES256GCM,
				EphemeralPublicKey: agentPub,
				AgentDeviceID:      e2eeAgent.DeviceID,
				AgentPublicKey:     e2eeAgent.PublicKey,
				Signature:          "T75nUxT3VUAp544elKPT2KyL5WSlKxDAGZ6akoNLfqQZB1LPPluN0ojxQbzbCsWUezJ6L02UvLBzhE8RaN8NAQ",
			},
		})
		_ = agentConn.Write(ctx, websocket.MessageBinary, started)

		_, rawStdin, err := agentConn.Read(ctx)
		if err != nil {
			agentErrCh <- err
			return
		}
		fStdin, err := v1.DecodeFrame(rawStdin)
		if err != nil || fStdin.Type != v1.FrameStdinData || fStdin.Flags != (v1.FlagBinary|v1.FlagFin|v1.FlagEncrypted) || !bytes.Equal(fStdin.Payload, opaqueStdinCipher) {
			t.Errorf("encrypted STDIN_DATA altered by relay: %+v err=%v", fStdin, err)
			agentErrCh <- nil
			return
		}

		outFrame, _ := v1.EncodeFrame(v1.FrameStdoutData, sid, v1.FlagBinary|v1.FlagFin|v1.FlagEncrypted, opaqueStdoutCipher)
		exitFrame, _ := v1.EncodeJSONFrame(v1.FrameExecExit, sid, v1.FlagFin, v1.ExecExitPayload{
			RequestID: openPayload.RequestID,
			ExitCode:  0,
		})
		_ = agentConn.Write(ctx, websocket.MessageBinary, outFrame)
		_ = agentConn.Write(ctx, websocket.MessageBinary, exitFrame)
		agentErrCh <- nil
	}()

	execURL := "ws" + strings.TrimPrefix(ts.URL, "http") + "/exec/v1?agent=" + agentID
	callerConn, _, err := websocket.Dial(ctx, execURL, nil)
	if err != nil {
		t.Fatalf("dial /exec/v1: %v", err)
	}
	defer callerConn.CloseNow()

	openFrame, _ := v1.EncodeJSONFrame(v1.FrameExecOpen, 1, v1.FlagNone, v1.ExecOpenPayload{
		AgentID:   agentID,
		RequestID: "req_e2ee_pass_01",
		Argv:      []string{"cat"},
		HasStdin:  true,
		E2EE: &v1.E2EEHandshakePayload{
			Algorithm:          v1.E2EEAlgorithmX25519AES256GCM,
			EphemeralPublicKey: clientPub,
		},
	})
	_ = callerConn.Write(ctx, websocket.MessageBinary, openFrame)

	_, rawStarted, err := callerConn.Read(ctx)
	if err != nil {
		t.Fatalf("read EXEC_STARTED: %v", err)
	}
	fStarted, _ := v1.DecodeFrame(rawStarted)
	startedPayload, _ := v1.DecodeJSONPayload[v1.ExecStartedPayload](fStarted)
	if startedPayload.E2EE == nil || startedPayload.E2EE.EphemeralPublicKey != agentPub ||
		startedPayload.E2EE.AgentDeviceID != e2eeAgent.DeviceID ||
		startedPayload.E2EE.AgentPublicKey != e2eeAgent.PublicKey ||
		startedPayload.E2EE.Signature == "" {
		t.Fatalf("E2EE signed handshake not preserved on EXEC_STARTED: %+v", startedPayload)
	}

	stdinFrame, _ := v1.EncodeFrame(v1.FrameStdinData, 1, v1.FlagBinary|v1.FlagFin|v1.FlagEncrypted, opaqueStdinCipher)
	_ = callerConn.Write(ctx, websocket.MessageBinary, stdinFrame)

	_, rawOut, err := callerConn.Read(ctx)
	if err != nil {
		t.Fatalf("read encrypted STDOUT_DATA: %v", err)
	}
	fOut, err := v1.DecodeFrame(rawOut)
	if err != nil || fOut.Type != v1.FrameStdoutData || !fOut.IsEncrypted() || fOut.Flags != (v1.FlagBinary|v1.FlagFin|v1.FlagEncrypted) || !bytes.Equal(fOut.Payload, opaqueStdoutCipher) {
		t.Fatalf("encrypted STDOUT_DATA altered by relay: %+v err=%v", fOut, err)
	}

	_, rawExit, err := callerConn.Read(ctx)
	if err != nil {
		t.Fatalf("read EXEC_EXIT: %v", err)
	}
	fExit, _ := v1.DecodeFrame(rawExit)
	if fExit.Type != v1.FrameExecExit {
		t.Fatalf("expected EXEC_EXIT, got %+v", fExit)
	}
	if err := <-agentErrCh; err != nil {
		t.Fatalf("agent goroutine error: %v", err)
	}
}
