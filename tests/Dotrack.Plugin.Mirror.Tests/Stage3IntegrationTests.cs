using System.Net;
using System.Text;
using System.Text.Json;
using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Plugin.Mirror.Agent;
using Dotrack.Plugin.Mirror.Commands;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Exec;
using Dotrack.Plugin.Mirror.Policy;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Relay;
using Dotrack.Plugin.Mirror.Security;
using Dotrack.Plugin.Mirror.Tests.TestHelpers;
using Xunit;

namespace Dotrack.Plugin.Mirror.Tests;

public sealed class Stage3IntegrationTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "dotrack-mirror-stage3-int", Guid.NewGuid().ToString("N"));

    public Stage3IntegrationTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    [Fact]
    public async Task RemoteProcessExecutor_PolicyDeniedAndRequireE2ee_SendStreamResetAndWriteAuditWithoutSecrets()
    {
        var auditPath = Path.Combine(_tempRoot, "audit.jsonl");
        using var auditWriter = new AuditLogWriter(auditPath);
        var auth = TestDeviceAuthHelper.CreateAuthorizedDevice(_tempRoot, "policy-agent");

        var (agentWs, relayWs) = InMemoryWebSocket.CreatePair();
        await using var agentChannel = new MirrorWebSocketFrameChannel(agentWs);
        await using var relayChannel = new MirrorWebSocketFrameChannel(relayWs);
        await using var sender = new PrioritizedFrameSender(agentChannel);
        using var diag = new StringWriter();

        var policy = new AgentPolicyConfig
        {
            AllowedCommands = ["dotnet"],
            RequireE2ee = true,
        };

        await using var executor = new RemoteProcessExecutor(
            new AgentExecutionOptions
            {
                AgentId = "policy-agent",
                Generation = 3,
                DefaultWorkDir = _tempRoot,
                DeviceAuthService = auth.DeviceAuth,
                PolicyEvaluator = new AgentPolicyEvaluator(policy),
                AuditWriter = auditWriter,
            },
            sender,
            diag);

        // 1. Missing E2EE rejected with e2ee_required
        executor.HandleExecOpen(1, new ExecOpenPayload
        {
            RequestId = "req_no_e2ee",
            AgentId = "policy-agent",
            ClientDeviceId = auth.ClientDeviceId,
            DeviceAuthToken = auth.DeviceToken,
            Argv = ["dotnet", "--version"],
        });

        var reset1 = await relayChannel.ReceiveFrameAsync();
        Assert.NotNull(reset1);
        Assert.Equal(MirrorFrameType.StreamReset, reset1.Value.Type);
        var payload1 = reset1.Value.DecodeJsonPayload<StreamResetPayload>();
        Assert.Equal(MirrorErrorCodes.E2eeRequired, payload1.Code);

        // 2. Valid E2EE but disallowed command rejected with policy_denied
        var clientKeys = MirrorE2eeSession.GenerateEphemeralKeyPair();
        executor.HandleExecOpen(2, new ExecOpenPayload
        {
            RequestId = "req_disallowed_cmd",
            AgentId = "policy-agent",
            ClientDeviceId = auth.ClientDeviceId,
            DeviceAuthToken = auth.DeviceToken,
            Argv = ["curl", "https://example.com"],
            E2ee = new E2eeHandshakePayload
            {
                Algorithm = MirrorProtocolConstants.E2eeAlgorithmX25519Aes256Gcm,
                EphemeralPublicKey = clientKeys.PublicKeyBase64Url,
            },
        });

        var reset2 = await relayChannel.ReceiveFrameAsync();
        Assert.NotNull(reset2);
        Assert.Equal(MirrorFrameType.StreamReset, reset2.Value.Type);
        var payload2 = reset2.Value.DecodeJsonPayload<StreamResetPayload>();
        Assert.Equal(MirrorErrorCodes.PolicyDenied, payload2.Code);

        var lines = await WaitForFileLinesAsync(auditPath, expectedLines: 2);
        Assert.Equal(2, lines.Length);
        var allText = string.Join('\n', lines);
        Assert.DoesNotContain(auth.DeviceToken, allText, StringComparison.Ordinal);

        var docs = lines.Select(static line => JsonDocument.Parse(line)).ToArray();
        try
        {
            var byRequestId = docs.ToDictionary(
                static d => d.RootElement.GetProperty("requestId").GetString() ?? string.Empty,
                static d => d.RootElement,
                StringComparer.Ordinal);

            Assert.True(byRequestId.TryGetValue("req_no_e2ee", out var doc1));
            Assert.Equal(MirrorErrorCodes.E2eeRequired, doc1.GetProperty("outcome").GetString());
            Assert.False(string.IsNullOrWhiteSpace(doc1.GetProperty("policyReason").GetString()));

            Assert.True(byRequestId.TryGetValue("req_disallowed_cmd", out var doc2));
            Assert.Equal(MirrorErrorCodes.PolicyDenied, doc2.GetProperty("outcome").GetString());
            Assert.Contains("curl", doc2.GetProperty("policyReason").GetString(), StringComparison.Ordinal);
        }
        finally
        {
            foreach (var doc in docs)
            {
                doc.Dispose();
            }
        }
    }

    [Fact]
    public async Task MirrorExecCommand_RejectsCombiningE2eeAndDetach()
    {
        var connector = new FakeWebSocketConnector((_, _) => throw new InvalidOperationException("Should not connect."));
        var execRunner = new MirrorExecRunner(connector);

        var ctx = new FakeCommandContext(
            OutputFormat.Text,
            new Dictionary<string, string?>
            {
                [MirrorConfigurationKeys.RelayUrl] = "https://relay.example.com",
                [MirrorConfigurationKeys.DefaultTarget] = "agent-01",
            },
            tempRoot: _tempRoot)
        {
            UnmatchedTokens = ["--", "echo", "hello"],
        };

        var cmd = new MirrorExecCommand(execRunner, new DeviceIdentityStore(), new TrustedDeviceStore())
        {
            E2ee = true,
            Detach = true,
        };

        await Assert.ThrowsAsync<CommandUsageException>(() => cmd.ExecuteAsync(ctx));
    }

    [Fact]
    public async Task TargetsTagFilter_Capabilities_AndJobsCommands_FollowRelayHttpContractAndDeviceAuthRefresh()
    {
        var identityStore = new DeviceIdentityStore();
        var trustStore = new TrustedDeviceStore();
        var resolver = new MirrorCredentialResolver(new FakeEnvironmentVariableProvider());

        var configDict = new Dictionary<string, string?>
        {
            [MirrorConfigurationKeys.RelayUrl] = "https://relay.example.com",
            [MirrorConfigurationKeys.DefaultTarget] = "gpu-01",
        };
        var sharedCtx = new FakeCommandContext(OutputFormat.Json, configDict, tempRoot: _tempRoot);
        sharedCtx.SecretStore.SetSecret(MirrorProtocolConstants.SecretStoreScope, MirrorSecretKeys.DefaultRelayApiTokenKey, "api_tok_01");

        // Initialize local device & paired target
        var identity = identityStore.EnsureInitialized(
            sharedCtx.Paths.DataDirectory,
            sharedCtx.Secrets,
            new DeviceInitOptions { DeviceId = "dev-jobs-01", Label = "laptop" }).Identity;
        trustStore.SavePairedTarget(sharedCtx.Paths.DataDirectory, new PairedTargetRecord
        {
            AgentId = "gpu-01",
            GrantId = "grt_0123456789abcdef01234567",
            RelayUrl = "https://relay.example.com",
            PairedAt = "2026-12-17T06:00:00Z",
        });

        // Pre-populate an expired cached device token to verify single silent refresh
        var cacheKey = MirrorSecretKeys.BuildDeviceGrantTokenKey("gpu-01");
        sharedCtx.SecretStore.SetSecret(MirrorProtocolConstants.SecretStoreScope, cacheKey, "mdt_expired_token");

        var challengeCount = 0;
        var exchangeCount = 0;
        var jobsCallCount = 0;
        var revokeOnNextJobCall = false;

        using var httpClient = new HttpClient(new StubHttpMessageHandler(async request =>
        {
            var pathAndQuery = request.RequestUri!.PathAndQuery;
            if (request.Method == HttpMethod.Get && pathAndQuery == "/v1/agents?tag=gpu")
            {
                return JsonResponse(HttpStatusCode.OK, new
                {
                    agents = new[]
                    {
                        new
                        {
                            agentId = "gpu-01",
                            generation = 2,
                            os = "linux",
                            arch = "amd64",
                            hostname = "gpu-host",
                            workDir = "/work",
                            agentVersion = "0.1.0",
                            activeStreams = 0,
                            tags = new[] { "gpu", "linux" },
                            capabilities = new
                            {
                                policyMode = "allowlist",
                                allowShell = false,
                                allowedCommands = new[] { "git", "dotnet" },
                                supportsE2EE = true,
                                requireE2EE = false,
                                supportsDetach = true,
                            },
                        },
                    },
                });
            }

            if (request.Method == HttpMethod.Get && pathAndQuery == "/v1/agents/gpu-01")
            {
                return JsonResponse(HttpStatusCode.OK, new
                {
                    agent = new
                    {
                        agentId = "gpu-01",
                        generation = 2,
                        os = "linux",
                        arch = "amd64",
                        hostname = "gpu-host",
                        workDir = "/work",
                        agentVersion = "0.1.0",
                        tags = new[] { "gpu" },
                        capabilities = new
                        {
                            policyMode = "allowlist",
                            allowShell = false,
                            allowedCommands = new[] { "dotnet" },
                            exposedTools = new[] { new { name = "dotnet", available = true, path = "/usr/bin/dotnet" } },
                            supportsE2EE = true,
                            requireE2EE = true,
                            supportsDetach = true,
                        },
                    },
                });
            }

            if (request.Method == HttpMethod.Get && pathAndQuery == "/v1/agents/offline-agent")
            {
                return JsonResponse(HttpStatusCode.NotFound, new { code = "agent_offline", message = "Target agent is not connected" });
            }

            if (request.Method == HttpMethod.Post && pathAndQuery == "/v1/auth/challenge")
            {
                challengeCount++;
                return JsonResponse(HttpStatusCode.OK, new
                {
                    challengeId = "chl_0123456789abcdef01234567",
                    nonce = "nonce_stage3_jobs_test",
                    agentId = "gpu-01",
                    expiresAt = "2026-12-17T07:00:00Z",
                });
            }

            if (request.Method == HttpMethod.Post && pathAndQuery == "/v1/auth/exchange")
            {
                exchangeCount++;
                var bodyText = await request.Content!.ReadAsStringAsync();
                using var bodyDoc = JsonDocument.Parse(bodyText);
                var sig = bodyDoc.RootElement.GetProperty("signature").GetString()!;
                var canonical = Ed25519DeviceCrypto.BuildDeviceAuthMessage("gpu-01", identity.DeviceId, "chl_0123456789abcdef01234567", "nonce_stage3_jobs_test");
                Assert.True(Ed25519DeviceCrypto.VerifyBase64Url(identity.PublicKey, canonical, sig));

                return JsonResponse(HttpStatusCode.OK, new
                {
                    status = "authorized",
                    agentId = "gpu-01",
                    grantId = "grt_0123456789abcdef01234567",
                    deviceToken = "mdt_fresh_token_01",
                    expiresAt = "2026-12-17T07:10:00Z",
                });
            }

            if (request.Method == HttpMethod.Post && pathAndQuery == "/v1/jobs")
            {
                jobsCallCount++;
                var bodyText = await request.Content!.ReadAsStringAsync();
                using var bodyDoc = JsonDocument.Parse(bodyText);
                var action = bodyDoc.RootElement.GetProperty("action").GetString();
                var token = bodyDoc.RootElement.TryGetProperty("deviceAuthToken", out var tokEl) ? tokEl.GetString() : null;

                if (revokeOnNextJobCall)
                {
                    return JsonResponse(HttpStatusCode.Forbidden, new { code = "device_revoked", message = "Device has been revoked" });
                }

                if (token == "mdt_expired_token")
                {
                    return JsonResponse(HttpStatusCode.Unauthorized, new { code = "device_token_expired", message = "Token expired" });
                }

                Assert.Equal("mdt_fresh_token_01", token);

                if (action == "list")
                {
                    return JsonResponse(HttpStatusCode.OK, new
                    {
                        requestId = "rpc_1",
                        ok = true,
                        jobs = new[]
                        {
                            new
                            {
                                jobId = "job_0123456789abcdef",
                                agentId = "gpu-01",
                                status = "completed",
                                argv = new[] { "dotnet", "test" },
                                exitCode = 0,
                                pid = 1234,
                                durationMs = 500,
                            },
                        },
                    });
                }

                if (action == "logs")
                {
                    return JsonResponse(HttpStatusCode.OK, new
                    {
                        requestId = "rpc_2",
                        ok = true,
                        job = new { jobId = "job_0123456789abcdef", agentId = "gpu-01", status = "completed", exitCode = 0 },
                        stdout = "all green\n",
                        stderr = "warn line\n",
                        truncated = false,
                    });
                }

                if (action == "status" && bodyDoc.RootElement.GetProperty("jobId").GetString() == "job_0000000000000000")
                {
                    return JsonResponse(HttpStatusCode.NotFound, new { code = "job_not_found", message = "Job not found" });
                }
            }

            return JsonResponse(HttpStatusCode.NotFound, new { code = "invalid_request", message = $"Unexpected route {pathAndQuery}" });
        }));

        var relayClient = new RelayHttpClient(httpClient);

        // 1. mirror targets --tag gpu
        var targetsCtx = new FakeCommandContext(OutputFormat.Text, configDict, secretStore: sharedCtx.SecretStore, tempRoot: _tempRoot);
        var targetsCmd = new MirrorTargetsCommand(relayClient, resolver, identityStore) { Tag = "gpu" };
        Assert.Equal(ExitCodes.Success, await targetsCmd.ExecuteAsync(targetsCtx));
        Assert.Contains("gpu-01", targetsCtx.OutputWriter.StdoutText);
        Assert.Contains("policy=allowlist", targetsCtx.OutputWriter.StdoutText);
        Assert.Contains("tags=gpu,linux", targetsCtx.OutputWriter.StdoutText);

        // 2. mirror capabilities gpu-01 (JSON) & offline agent (255)
        var capsCtx = new FakeCommandContext(OutputFormat.Json, configDict, secretStore: sharedCtx.SecretStore, tempRoot: _tempRoot);
        var capsCmd = new MirrorCapabilitiesCommand(relayClient, resolver, identityStore, trustStore) { TargetArgument = "gpu-01" };
        Assert.Equal(ExitCodes.Success, await capsCmd.ExecuteAsync(capsCtx));
        using (var doc = JsonDocument.Parse(capsCtx.OutputWriter.StdoutText))
        {
            Assert.True(doc.RootElement.GetProperty("transportOk").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("agent").GetProperty("capabilities").GetProperty("requireE2EE").GetBoolean());
        }

        var offlineCapsCtx = new FakeCommandContext(OutputFormat.Json, configDict, secretStore: sharedCtx.SecretStore, tempRoot: _tempRoot);
        var offlineCapsExit = await new MirrorCapabilitiesCommand(relayClient, resolver, identityStore, trustStore) { Target = "offline-agent" }.ExecuteAsync(offlineCapsCtx);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, offlineCapsExit);
        Assert.Contains("[mirror:agent_offline]", offlineCapsCtx.OutputWriter.StderrText);

        // 3. mirror jobs list: hits expired cached token -> silently refreshes once -> succeeds and updates cache
        var jobsListCtx = new FakeCommandContext(OutputFormat.Json, configDict, secretStore: sharedCtx.SecretStore, tempRoot: _tempRoot);
        var jobsListCmd = new MirrorJobsListCommand(relayClient, identityStore, trustStore);
        Assert.Equal(ExitCodes.Success, await jobsListCmd.ExecuteAsync(jobsListCtx));
        Assert.Equal(1, challengeCount);
        Assert.Equal(1, exchangeCount);
        Assert.Equal(2, jobsCallCount);
        Assert.Equal("mdt_fresh_token_01", sharedCtx.SecretStore.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, cacheKey));

        // 4. mirror jobs logs reuses fresh cached token without extra challenge/exchange
        var jobsLogsCtx = new FakeCommandContext(OutputFormat.Text, configDict, secretStore: sharedCtx.SecretStore, tempRoot: _tempRoot);
        var jobsLogsCmd = new MirrorJobsLogsCommand(relayClient, identityStore, trustStore) { JobId = "job_0123456789abcdef" };
        Assert.Equal(ExitCodes.Success, await jobsLogsCmd.ExecuteAsync(jobsLogsCtx));
        Assert.Equal(1, challengeCount);
        Assert.Equal("all green\n", jobsLogsCtx.OutputWriter.StdoutText);
        Assert.Equal("warn line\n", jobsLogsCtx.OutputWriter.StderrText);

        // 5. mirror jobs status on unknown jobId returns 255 with [mirror:job_not_found]
        var missingJobCtx = new FakeCommandContext(OutputFormat.Json, configDict, secretStore: sharedCtx.SecretStore, tempRoot: _tempRoot);
        var missingJobExit = await new MirrorJobsStatusCommand(relayClient, identityStore, trustStore) { JobId = "job_0000000000000000" }.ExecuteAsync(missingJobCtx);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, missingJobExit);
        Assert.Contains("[mirror:job_not_found]", missingJobCtx.OutputWriter.StderrText);

        // 6. Revoked device clears cached token and returns 255 with [mirror:device_revoked]
        revokeOnNextJobCall = true;
        var revokedCtx = new FakeCommandContext(OutputFormat.Json, configDict, secretStore: sharedCtx.SecretStore, tempRoot: _tempRoot);
        var revokedExit = await new MirrorJobsListCommand(relayClient, identityStore, trustStore).ExecuteAsync(revokedCtx);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, revokedExit);
        Assert.Contains("[mirror:device_revoked]", revokedCtx.OutputWriter.StderrText);
        Assert.Null(sharedCtx.SecretStore.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, cacheKey));
    }

    private static async Task<string[]> WaitForFileLinesAsync(string filePath, int expectedLines)
    {
        for (var i = 0; i < 60; i++)
        {
            if (File.Exists(filePath))
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(fs, Encoding.UTF8);
                var content = await reader.ReadToEndAsync();
                var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (lines.Length >= expectedLines)
                {
                    return lines;
                }
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Timed out waiting for {expectedLines} lines in '{filePath}'.");
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, object payload) => new(statusCode)
    {
        Content = new StringContent(JsonSerializer.Serialize(payload, MirrorFrameCodec.JsonOptions), Encoding.UTF8, "application/json"),
    };

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request);
    }
}
