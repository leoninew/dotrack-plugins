using DotRack.Abstractions.Commands;
using DotRack.Abstractions.Output;
using DotRack.Abstractions.Security;
using DotRack.Plugin.Mirror.Agent;
using DotRack.Plugin.Mirror.Configuration;
using DotRack.Plugin.Mirror.Device;
using DotRack.Plugin.Mirror.Protocol;
using DotRack.Plugin.Mirror.Relay;
using DotRack.Plugin.Mirror.Security;
using Microsoft.Extensions.DependencyInjection;

namespace DotRack.Plugin.Mirror.Commands;

/// <summary>
/// Command group for managing detached background jobs on remote mirror agents (<c>dotrack mirror jobs</c>).
/// </summary>
[Command("jobs", Description = "Inspect, read logs from, and cancel detached background jobs on a remote mirror agent.")]
public sealed class MirrorJobsCommand : CommandBase<MirrorRootCommand>
{
}

/// <summary>
/// Shared execution base for <c>dotrack mirror jobs &lt;list|status|logs|cancel&gt;</c>,
/// reproducing <see cref="Exec.MirrorExecRunner"/> device-token caching, single silent refresh,
/// and revocation cache eviction semantics.
/// </summary>
public abstract class MirrorJobsSubcommandBase : CommandBase<MirrorJobsCommand>
{
    private readonly IRelayHttpClient _relayHttpClient;
    private readonly MirrorCredentialResolver _credentialResolver;
    private readonly DeviceIdentityStore _identityStore;
    private readonly TrustedDeviceStore _trustStore;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorJobsSubcommandBase"/> class.
    /// </summary>
    protected MirrorJobsSubcommandBase(
        IRelayHttpClient relayHttpClient,
        MirrorCredentialResolver credentialResolver,
        DeviceIdentityStore identityStore,
        TrustedDeviceStore trustStore)
    {
        _relayHttpClient = relayHttpClient ?? throw new ArgumentNullException(nameof(relayHttpClient));
        _credentialResolver = credentialResolver ?? throw new ArgumentNullException(nameof(credentialResolver));
        _identityStore = identityStore ?? throw new ArgumentNullException(nameof(identityStore));
        _trustStore = trustStore ?? throw new ArgumentNullException(nameof(trustStore));
    }

    [Option("-t|--target", Description = "Target agent ID (overrides mirror:defaultTarget).")]
    public string? Target { get; set; }

    [Option("-r|--relay", Description = "Relay base URL (overrides mirror:relayUrl).")]
    public string? Relay { get; set; }

    [Option("--auth-mode", Description = "Authentication mode: auto (default), device, or token.")]
    public string? AuthMode { get; set; }

    [Option("--allow-cleartext-fallback", Description = "Allow 0600 file fallback when caching device grant tokens on headless Unix hosts.")]
    public bool AllowCleartextFallback { get; set; }

    [Option("--timeout", Description = "Request timeout in seconds (default: 10).")]
    public int TimeoutSeconds { get; set; } = MirrorProtocolConstants.HeartbeatTimeoutSeconds;

    /// <summary>
    /// Sends a <c>POST /v1/jobs</c> control request with automatic Stage 2 device-token caching,
    /// single silent refresh on token expiry, and revocation cache cleanup.
    /// </summary>
    protected async Task<(bool Ok, int ExitCode, string TargetAgentId, JobControlResultPayload? Result)> ExecuteJobControlAsync(
        ICommandContext context,
        string commandName,
        string action,
        string? jobId,
        int? tailBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (TimeoutSeconds <= 0)
        {
            throw new CommandUsageException("--timeout must be a positive integer.", commandName, "--timeout");
        }

        if (tailBytes is < 0)
        {
            throw new CommandUsageException("--tail-bytes cannot be negative.", commandName, "--tail-bytes");
        }

        var authMode = MirrorAuthModeParser.Parse(AuthMode, commandName);
        var settings = MirrorSettings.FromConfiguration(context.Configuration);
        var relayBaseUri = MirrorRelayEndpoint.ResolveBaseUri(Relay, settings, commandName);

        var rawTarget = !string.IsNullOrWhiteSpace(Target) ? Target : settings.DefaultTarget;
        var targetAgentId = AgentIdValidator.ValidateOrThrow(rawTarget, commandName, "--target");

        var callerToken = _credentialResolver.Resolve(context.Secrets, MirrorSecretKind.CallerToken, targetAgentId);
        var allowCleartextFallback = AllowCleartextFallback || settings.AllowCleartextSecretFallback;

        var identity = _identityStore.TryGet(context.Paths.DataDirectory);
        var deviceSeed = _identityStore.TryGetPrivateKeySeed(context.Secrets);
        var hasLocalDevice = identity is not null && !string.IsNullOrEmpty(deviceSeed);
        var isTargetPaired = hasLocalDevice && _trustStore.TryGetPairedTarget(context.Paths.DataDirectory, targetAgentId) is not null;

        bool useDeviceAuth;
        switch (authMode)
        {
            case MirrorAuthMode.Token:
                useDeviceAuth = false;
                break;

            case MirrorAuthMode.Device:
                if (!hasLocalDevice)
                {
                    const string msg = "Local device identity is not initialized. Run 'dotrack mirror device init' and 'dotrack mirror pair'.";
                    WriteJobError(context, targetAgentId, action, jobId, MirrorErrorCodes.DeviceNotTrusted, msg);
                    return (false, MirrorProtocolConstants.ExitCodeTransportError, targetAgentId, null);
                }

                useDeviceAuth = true;
                break;

            case MirrorAuthMode.Auto:
            default:
                useDeviceAuth = hasLocalDevice && (isTargetPaired || !callerToken.HasValue);
                break;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));

        if (!useDeviceAuth)
        {
            try
            {
                var result = await _relayHttpClient
                    .SendJobControlAsync(
                        relayBaseUri,
                        new JobControlHttpRequest
                        {
                            AgentId = targetAgentId,
                            Action = action,
                            JobId = jobId,
                            TailBytes = tailBytes,
                            CallerToken = callerToken.Value,
                        },
                        timeoutCts.Token)
                    .ConfigureAwait(false);
                return (true, ExitCodes.Success, targetAgentId, result);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return (false, ExitCodes.Cancelled, targetAgentId, null);
            }
            catch (OperationCanceledException)
            {
                WriteJobError(context, targetAgentId, action, jobId, MirrorErrorCodes.RelayUnreachable, "Timed out waiting for relay /v1/jobs response.");
                return (false, MirrorProtocolConstants.ExitCodeTransportError, targetAgentId, null);
            }
            catch (RelayRequestException ex)
            {
                WriteJobError(context, targetAgentId, action, jobId, ex.ErrorCode, ex.Message);
                return (false, MirrorProtocolConstants.ExitCodeTransportError, targetAgentId, null);
            }
        }

        // Device authentication flow with cached token reuse and single silent refresh
        var cacheKey = MirrorSecretKeys.BuildDeviceGrantTokenKey(targetAgentId);
        var cachedToken = context.Secrets.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, cacheKey);
        var usedCached = !string.IsNullOrEmpty(cachedToken);
        var activeToken = cachedToken;

        if (!usedCached)
        {
            var acquired = await AcquireDeviceTokenAsync(
                relayBaseUri,
                targetAgentId,
                identity!.DeviceId,
                deviceSeed!,
                cacheKey,
                allowCleartextFallback,
                context,
                action,
                jobId,
                timeoutCts.Token,
                cancellationToken).ConfigureAwait(false);

            if (!acquired.Success)
            {
                return (false, acquired.ExitCode, targetAgentId, null);
            }

            activeToken = acquired.Token!;
        }

        try
        {
            var result = await _relayHttpClient
                .SendJobControlAsync(
                    relayBaseUri,
                    new JobControlHttpRequest
                    {
                        AgentId = targetAgentId,
                        Action = action,
                        JobId = jobId,
                        TailBytes = tailBytes,
                        ClientDeviceId = identity!.DeviceId,
                        DeviceAuthToken = activeToken,
                    },
                    timeoutCts.Token)
                .ConfigureAwait(false);
            return (true, ExitCodes.Success, targetAgentId, result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (false, ExitCodes.Cancelled, targetAgentId, null);
        }
        catch (OperationCanceledException)
        {
            WriteJobError(context, targetAgentId, action, jobId, MirrorErrorCodes.RelayUnreachable, "Timed out waiting for relay /v1/jobs response.");
            return (false, MirrorProtocolConstants.ExitCodeTransportError, targetAgentId, null);
        }
        catch (RelayRequestException ex)
        {
            if (IsPermanentTrustFailure(ex.ErrorCode))
            {
                TryDeleteCachedToken(context.Secrets, cacheKey);
                WriteJobError(context, targetAgentId, action, jobId, ex.ErrorCode, ex.Message);
                return (false, MirrorProtocolConstants.ExitCodeTransportError, targetAgentId, null);
            }

            if (usedCached && IsRetryableTokenError(ex.ErrorCode))
            {
                TryDeleteCachedToken(context.Secrets, cacheKey);

                var refreshed = await AcquireDeviceTokenAsync(
                    relayBaseUri,
                    targetAgentId,
                    identity!.DeviceId,
                    deviceSeed!,
                    cacheKey,
                    allowCleartextFallback,
                    context,
                    action,
                    jobId,
                    timeoutCts.Token,
                    cancellationToken).ConfigureAwait(false);

                if (!refreshed.Success)
                {
                    return (false, refreshed.ExitCode, targetAgentId, null);
                }

                try
                {
                    var retryResult = await _relayHttpClient
                        .SendJobControlAsync(
                            relayBaseUri,
                            new JobControlHttpRequest
                            {
                                AgentId = targetAgentId,
                                Action = action,
                                JobId = jobId,
                                TailBytes = tailBytes,
                                ClientDeviceId = identity.DeviceId,
                                DeviceAuthToken = refreshed.Token!,
                            },
                            timeoutCts.Token)
                        .ConfigureAwait(false);
                    return (true, ExitCodes.Success, targetAgentId, retryResult);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return (false, ExitCodes.Cancelled, targetAgentId, null);
                }
                catch (OperationCanceledException)
                {
                    WriteJobError(context, targetAgentId, action, jobId, MirrorErrorCodes.RelayUnreachable, "Timed out waiting for relay /v1/jobs response.");
                    return (false, MirrorProtocolConstants.ExitCodeTransportError, targetAgentId, null);
                }
                catch (RelayRequestException retryEx)
                {
                    if (IsPermanentTrustFailure(retryEx.ErrorCode) || IsRetryableTokenError(retryEx.ErrorCode))
                    {
                        TryDeleteCachedToken(context.Secrets, cacheKey);
                    }

                    WriteJobError(context, targetAgentId, action, jobId, retryEx.ErrorCode, retryEx.Message);
                    return (false, MirrorProtocolConstants.ExitCodeTransportError, targetAgentId, null);
                }
            }

            if (IsRetryableTokenError(ex.ErrorCode))
            {
                TryDeleteCachedToken(context.Secrets, cacheKey);
            }

            WriteJobError(context, targetAgentId, action, jobId, ex.ErrorCode, ex.Message);
            return (false, MirrorProtocolConstants.ExitCodeTransportError, targetAgentId, null);
        }
    }

    private async Task<(bool Success, string? Token, int ExitCode)> AcquireDeviceTokenAsync(
        Uri relayBaseUri,
        string targetAgentId,
        string clientDeviceId,
        string deviceSeed,
        string cacheKey,
        bool allowCleartextFallback,
        ICommandContext context,
        string action,
        string? jobId,
        CancellationToken timeoutToken,
        CancellationToken callerCancelToken)
    {
        try
        {
            var challenge = await _relayHttpClient
                .RequestDeviceAuthChallengeAsync(
                    relayBaseUri,
                    new DeviceAuthChallengeRequest
                    {
                        AgentId = targetAgentId,
                        ClientDeviceId = clientDeviceId,
                    },
                    timeoutToken)
                .ConfigureAwait(false);

            var canonical = Ed25519DeviceCrypto.BuildDeviceAuthMessage(
                targetAgentId,
                clientDeviceId,
                challenge.ChallengeId,
                challenge.Nonce);
            var signature = Ed25519DeviceCrypto.SignBase64Url(deviceSeed, canonical);

            var exchange = await _relayHttpClient
                .ExchangeDeviceAuthAsync(
                    relayBaseUri,
                    new DeviceAuthExchangeRequest
                    {
                        AgentId = targetAgentId,
                        ChallengeId = challenge.ChallengeId,
                        ClientDeviceId = clientDeviceId,
                        Signature = signature,
                    },
                    timeoutToken)
                .ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(exchange.DeviceToken))
            {
                WriteJobError(context, targetAgentId, action, jobId, MirrorErrorCodes.InvalidDeviceAuth, "Relay returned an empty device authentication token.");
                return (false, null, MirrorProtocolConstants.ExitCodeTransportError);
            }

            try
            {
                context.Secrets.SetSecret(
                    MirrorProtocolConstants.SecretStoreScope,
                    cacheKey,
                    exchange.DeviceToken,
                    new SecretStoreOptions { AllowClearTextFallback = allowCleartextFallback });
            }
            catch (SecretStoreException ex)
            {
                context.Output.WriteWarning($"[mirror:cache_warning] Could not cache device grant token in ISecretStore: {ex.Message}");
            }

            return (true, exchange.DeviceToken, ExitCodes.Success);
        }
        catch (OperationCanceledException) when (callerCancelToken.IsCancellationRequested)
        {
            return (false, null, ExitCodes.Cancelled);
        }
        catch (OperationCanceledException)
        {
            WriteJobError(context, targetAgentId, action, jobId, MirrorErrorCodes.RelayUnreachable, "Timed out authenticating device against relay.");
            return (false, null, MirrorProtocolConstants.ExitCodeTransportError);
        }
        catch (RelayRequestException ex)
        {
            if (IsPermanentTrustFailure(ex.ErrorCode))
            {
                TryDeleteCachedToken(context.Secrets, cacheKey);
            }

            WriteJobError(context, targetAgentId, action, jobId, ex.ErrorCode, ex.Message);
            return (false, null, MirrorProtocolConstants.ExitCodeTransportError);
        }
    }

    protected static void WriteJobSummaryText(ICommandContext context, JobSummaryPayload job)
    {
        var exitText = job.ExitCode.HasValue ? job.ExitCode.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "-";
        context.Output.WriteResultLine(
            $"{job.JobId}\t{job.Status}\texit={exitText}\tpid={job.Pid}\tdurationMs={job.DurationMs}\t{string.Join(' ', job.Argv ?? [])}");
    }

    private static bool IsRetryableTokenError(string errorCode) =>
        string.Equals(errorCode, MirrorErrorCodes.DeviceTokenExpired, StringComparison.Ordinal) ||
        string.Equals(errorCode, MirrorErrorCodes.CallerAuthFailed, StringComparison.Ordinal);

    private static bool IsPermanentTrustFailure(string errorCode) =>
        string.Equals(errorCode, MirrorErrorCodes.DeviceRevoked, StringComparison.Ordinal) ||
        string.Equals(errorCode, MirrorErrorCodes.DeviceNotTrusted, StringComparison.Ordinal);

    private static void TryDeleteCachedToken(ISecretStore secrets, string cacheKey)
    {
        try
        {
            secrets.DeleteSecret(MirrorProtocolConstants.SecretStoreScope, cacheKey);
        }
        catch
        {
            // Best-effort cache cleanup.
        }
    }

    private static void WriteJobError(
        ICommandContext context,
        string agentId,
        string action,
        string? jobId,
        string errorCode,
        string message)
    {
        context.Output.WriteError($"[mirror:{errorCode}] {message}");
        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                TransportOk = false,
                AgentId = agentId,
                Action = action,
                JobId = jobId,
                ErrorCode = errorCode,
                Message = message,
            });
        }
    }
}

/// <summary>
/// Lists detached background jobs on a remote mirror agent (<c>dotrack mirror jobs list</c>).
/// </summary>
[Command("list", Aliases = ["ls"], Description = "List detached background jobs on a remote mirror agent.")]
public sealed class MirrorJobsListCommand : MirrorJobsSubcommandBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorJobsListCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorJobsListCommand(
        IRelayHttpClient relayHttpClient,
        MirrorCredentialResolver credentialResolver,
        DeviceIdentityStore identityStore,
        TrustedDeviceStore trustStore)
        : base(relayHttpClient, credentialResolver, identityStore, trustStore)
    {
    }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        var (ok, exitCode, agentId, result) = await ExecuteJobControlAsync(
            context,
            "mirror jobs list",
            "list",
            jobId: null,
            tailBytes: null,
            cancellationToken).ConfigureAwait(false);

        if (!ok || result is null)
        {
            return exitCode;
        }

        var jobs = result.Jobs ?? [];
        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                TransportOk = true,
                AgentId = agentId,
                Count = jobs.Count,
                Jobs = jobs,
            });
        }
        else if (jobs.Count == 0)
        {
            context.Output.WriteResultLine($"No detached jobs found on agent '{agentId}'.");
        }
        else
        {
            foreach (var job in jobs)
            {
                WriteJobSummaryText(context, job);
            }
        }

        return ExitCodes.Success;
    }
}

/// <summary>
/// Queries the status of a single detached background job (<c>dotrack mirror jobs status &lt;jobId&gt;</c>).
/// </summary>
[Command("status", Description = "Show status details for a detached background job.")]
public sealed class MirrorJobsStatusCommand : MirrorJobsSubcommandBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorJobsStatusCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorJobsStatusCommand(
        IRelayHttpClient relayHttpClient,
        MirrorCredentialResolver credentialResolver,
        DeviceIdentityStore identityStore,
        TrustedDeviceStore trustStore)
        : base(relayHttpClient, credentialResolver, identityStore, trustStore)
    {
    }

    [Argument(0, "job-id", Description = "Detached job identifier (job_<16hex>).", Required = true)]
    public string JobId { get; set; } = string.Empty;

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(JobId))
        {
            throw new CommandUsageException("job-id is required.", "mirror jobs status", "job-id");
        }

        var (ok, exitCode, agentId, result) = await ExecuteJobControlAsync(
            context,
            "mirror jobs status",
            "status",
            jobId: JobId.Trim(),
            tailBytes: null,
            cancellationToken).ConfigureAwait(false);

        if (!ok || result is null)
        {
            return exitCode;
        }

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                TransportOk = true,
                AgentId = agentId,
                result.Job,
            });
        }
        else if (result.Job is not null)
        {
            WriteJobSummaryText(context, result.Job);
        }

        return ExitCodes.Success;
    }
}

/// <summary>
/// Reads trailing stdout/stderr logs from a detached background job (<c>dotrack mirror jobs logs &lt;jobId&gt;</c>).
/// </summary>
[Command("logs", Description = "Fetch trailing stdout and stderr logs from a detached background job.")]
public sealed class MirrorJobsLogsCommand : MirrorJobsSubcommandBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorJobsLogsCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorJobsLogsCommand(
        IRelayHttpClient relayHttpClient,
        MirrorCredentialResolver credentialResolver,
        DeviceIdentityStore identityStore,
        TrustedDeviceStore trustStore)
        : base(relayHttpClient, credentialResolver, identityStore, trustStore)
    {
    }

    [Argument(0, "job-id", Description = "Detached job identifier (job_<16hex>).", Required = true)]
    public string JobId { get; set; } = string.Empty;

    [Option("--tail-bytes", Description = "Maximum trailing bytes to fetch per stream (default: 65536, max: 262144).")]
    public int TailBytes { get; set; } = DetachedJobManager.DefaultTailBytes;

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(JobId))
        {
            throw new CommandUsageException("job-id is required.", "mirror jobs logs", "job-id");
        }

        var (ok, exitCode, agentId, result) = await ExecuteJobControlAsync(
            context,
            "mirror jobs logs",
            "logs",
            jobId: JobId.Trim(),
            tailBytes: TailBytes,
            cancellationToken).ConfigureAwait(false);

        if (!ok || result is null)
        {
            return exitCode;
        }

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                TransportOk = true,
                AgentId = agentId,
                result.Job,
                Stdout = result.Stdout ?? string.Empty,
                Stderr = result.Stderr ?? string.Empty,
                Truncated = result.Truncated ?? false,
            });
        }
        else
        {
            if (!string.IsNullOrEmpty(result.Stdout))
            {
                context.Output.WriteResult(result.Stdout);
            }

            if (!string.IsNullOrEmpty(result.Stderr))
            {
                context.Output.StandardError.Write(result.Stderr);
                context.Output.StandardError.Flush();
            }

            if (result.Truncated == true)
            {
                context.Output.WriteDiagnostic($"[mirror:logs] Output truncated to trailing {TailBytes} bytes.");
            }
        }

        return ExitCodes.Success;
    }
}

/// <summary>
/// Cancels a running detached background job and kills its entire process tree (<c>dotrack mirror jobs cancel &lt;jobId&gt;</c>).
/// </summary>
[Command("cancel", Description = "Cancel a running detached background job and kill its process tree.")]
public sealed class MirrorJobsCancelCommand : MirrorJobsSubcommandBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorJobsCancelCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorJobsCancelCommand(
        IRelayHttpClient relayHttpClient,
        MirrorCredentialResolver credentialResolver,
        DeviceIdentityStore identityStore,
        TrustedDeviceStore trustStore)
        : base(relayHttpClient, credentialResolver, identityStore, trustStore)
    {
    }

    [Argument(0, "job-id", Description = "Detached job identifier (job_<16hex>).", Required = true)]
    public string JobId { get; set; } = string.Empty;

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(JobId))
        {
            throw new CommandUsageException("job-id is required.", "mirror jobs cancel", "job-id");
        }

        var (ok, exitCode, agentId, result) = await ExecuteJobControlAsync(
            context,
            "mirror jobs cancel",
            "cancel",
            jobId: JobId.Trim(),
            tailBytes: null,
            cancellationToken).ConfigureAwait(false);

        if (!ok || result is null)
        {
            return exitCode;
        }

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                TransportOk = true,
                AgentId = agentId,
                result.Job,
            });
        }
        else if (result.Job is not null)
        {
            context.Output.WriteResultLine($"Job '{result.Job.JobId}' status: {result.Job.Status}.");
        }

        return ExitCodes.Success;
    }
}
