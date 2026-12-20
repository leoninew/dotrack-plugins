using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Security;
using Dotrack.Plugin.Mirror.Transfer;
using Microsoft.Extensions.DependencyInjection;

namespace Dotrack.Plugin.Mirror.Commands;

/// <summary>
/// Shared base class for <c>dotrack mirror push</c> and <c>dotrack mirror pull</c> providing
/// consistent option validation, profile defaults inheritance, and auth/E2EE resolution.
/// </summary>
public abstract class MirrorFileTransferCommandBase : CommandBase<MirrorRootCommand>
{
    private readonly MirrorFileTransferRunner _transferRunner;
    private readonly MirrorCredentialResolver _credentialResolver;
    private readonly DeviceIdentityStore _identityStore;
    private readonly TrustedDeviceStore _trustStore;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorFileTransferCommandBase"/> class.
    /// </summary>
    protected MirrorFileTransferCommandBase(
        MirrorFileTransferRunner transferRunner,
        MirrorCredentialResolver credentialResolver,
        DeviceIdentityStore identityStore,
        TrustedDeviceStore trustStore)
    {
        _transferRunner = transferRunner ?? throw new ArgumentNullException(nameof(transferRunner));
        _credentialResolver = credentialResolver ?? throw new ArgumentNullException(nameof(credentialResolver));
        _identityStore = identityStore ?? throw new ArgumentNullException(nameof(identityStore));
        _trustStore = trustStore ?? throw new ArgumentNullException(nameof(trustStore));
    }

    [Option("-t|--target", Description = "Target agent ID (overrides mirror:defaultTarget).")]
    public string? Target { get; set; }

    [Option("-r|--relay", Description = "Relay base URL (overrides mirror:relayUrl).")]
    public string? Relay { get; set; }

    [Option("--resume", Description = "Resume interrupted transfers using sibling .part files (enabled by default).")]
    public bool Resume { get; set; }

    [Option("--no-resume", Description = "Disable resume and transfer the complete file from byte 0.")]
    public bool NoResume { get; set; }

    [Option("--overwrite", Description = "Allow replacing an existing destination file (disabled by default).")]
    public bool Overwrite { get; set; }

    [Option("-R|--recursive", Description = "Transfer directories recursively as a streaming PAX tar archive.")]
    public bool Recursive { get; set; }

    [Option("-z|--compress", Description = "Enable streaming Gzip compression (auto-skips already-compressed single-file extensions).")]
    public bool Compress { get; set; }

    [Option("--compress-force", Description = "Force streaming Gzip compression even for already-compressed file extensions.")]
    public bool CompressForce { get; set; }

    [Option("--exclude", Description = "Exclude glob pattern for recursive directory transfers (repeatable or comma-separated, max 64).")]
    public string[]? Exclude { get; set; }

    [Option("--e2ee", Description = "Encrypt file chunks end-to-end with X25519 + AES-256-GCM.")]
    public bool E2ee { get; set; }

    [Option("--no-e2ee", Description = "Disable end-to-end encryption for this transfer (overrides defaultE2ee from profile/config).")]
    public bool NoE2ee { get; set; }

    [Option("--chunk-size", Description = "Chunk size in bytes or with k/m suffix (64k-512k, default: 256k).")]
    public string? ChunkSize { get; set; }

    [Option("--window-size", Description = "Per-stream sliding window in bytes or with k/m suffix (512k-4m, default: 2m).")]
    public string? WindowSize { get; set; }

    [Option("--idle-timeout", Description = "Idle timeout in seconds without data progress (default: 60).")]
    public int IdleTimeoutSeconds { get; set; } = MirrorProtocolConstants.DefaultFileIdleTimeoutSeconds;

    [Option("--no-progress", Description = "Suppress all transfer progress output on stderr.")]
    public bool NoProgress { get; set; }

    [Option("--progress-json", Description = "Emit NDJSON progress events to stderr.")]
    public bool ProgressJson { get; set; }

    [Option("--auth-mode", Description = "Authentication mode: auto (default), device, or token.")]
    public string? AuthMode { get; set; }

    [Option("--allow-cleartext-fallback", Description = "Allow 0600 file fallback when caching device grant tokens on headless Unix hosts.")]
    public bool AllowCleartextFallback { get; set; }

    /// <summary>Gets the canonical command name for usage error diagnostics.</summary>
    protected abstract string CommandName { get; }

    /// <summary>Resolves transfer direction, target host selector/agentId, local path, and remote path.</summary>
    protected abstract MirrorCpResolution ResolveTransferPlan(ICommandContext context, MirrorSettings settings, TrustedDeviceStore trustStore);

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (Resume && NoResume)
        {
            throw new CommandUsageException("--resume and --no-resume cannot be used together.", CommandName, "--no-resume");
        }

        if (E2ee && NoE2ee)
        {
            throw new CommandUsageException("--e2ee and --no-e2ee cannot be used together.", CommandName, "--no-e2ee");
        }

        if (NoProgress && ProgressJson)
        {
            throw new CommandUsageException("--no-progress and --progress-json cannot be used together.", CommandName, "--progress-json");
        }

        if (IdleTimeoutSeconds <= 0)
        {
            throw new CommandUsageException("--idle-timeout must be a positive integer.", CommandName, "--idle-timeout");
        }

        var parsedChunkSize = FileTransferHelpers.ParseByteSizeOption(
            ChunkSize,
            MirrorProtocolConstants.DefaultFileChunkBytes,
            MirrorProtocolConstants.MinFileChunkBytes,
            MirrorProtocolConstants.MaxFileChunkBytes,
            CommandName,
            "--chunk-size");

        var parsedWindowSize = FileTransferHelpers.ParseByteSizeOption(
            WindowSize,
            MirrorProtocolConstants.DefaultFileWindowBytes,
            MirrorProtocolConstants.MinFileWindowBytes,
            MirrorProtocolConstants.MaxFileWindowBytes,
            CommandName,
            "--window-size");

        var excludes = FileTransferHelpers.ParseExcludePatterns(Exclude, CommandName);
        var authMode = MirrorAuthModeParser.Parse(AuthMode, CommandName);
        var settings = MirrorSettings.FromContext(context);
        var plan = ResolveTransferPlan(context, settings, _trustStore);
        var resolvedTarget = MirrorTargetResolver.Resolve(context, settings, _trustStore, plan.TargetAgentId, Relay, CommandName);
        var relayBaseUri = resolvedTarget.RelayBaseUri;
        var targetAgentId = resolvedTarget.AgentId;
        var direction = plan.Direction;
        var localPath = plan.LocalPath;
        var remotePath = plan.RemotePath;
        var effectiveResume = !NoResume;
        var effectiveUseE2ee = E2ee || (!NoE2ee && settings.DefaultE2ee);
        var allowCleartextFallback = AllowCleartextFallback || settings.AllowCleartextSecretFallback;

        var progressMode = NoProgress
            ? TransferProgressMode.Disabled
            : ProgressJson
                ? TransferProgressMode.Json
                : TransferProgressMode.Auto;

        var callerToken = _credentialResolver.Resolve(context.Secrets, MirrorSecretKind.CallerToken, targetAgentId);
        var identity = _identityStore.TryGet(context.Paths.DataDirectory);
        var deviceSeed = _identityStore.TryGetPrivateKeySeed(context.Secrets);
        var hasLocalDevice = identity is not null && !string.IsNullOrEmpty(deviceSeed);
        var pairedTarget = resolvedTarget.PairedTarget ?? _trustStore.TryGetPairedTarget(context.Paths.DataDirectory, targetAgentId);
        var isTargetPaired = hasLocalDevice && pairedTarget is not null;

        bool useDeviceAuth;
        switch (authMode)
        {
            case MirrorAuthMode.Token:
                useDeviceAuth = false;
                break;

            case MirrorAuthMode.Device:
                if (!hasLocalDevice)
                {
                    const string message = "Local device identity is not initialized. Run 'dotrack mirror device init' and 'dotrack mirror pair'.";
                    context.Output.WriteError($"[mirror:{MirrorErrorCodes.DeviceNotTrusted}] {message}");
                    if (context.Format == OutputFormat.Json)
                    {
                        context.Output.WriteJson(new MirrorFileTransferJsonResult
                        {
                            TransportOk = false,
                            AgentId = targetAgentId,
                            Direction = direction,
                            LocalPath = localPath,
                            RemotePath = remotePath,
                            ErrorCode = MirrorErrorCodes.DeviceNotTrusted,
                            ErrorMessage = message,
                        });
                    }

                    return MirrorProtocolConstants.ExitCodeTransportError;
                }

                useDeviceAuth = true;
                break;

            case MirrorAuthMode.Auto:
            default:
                useDeviceAuth = hasLocalDevice && (isTargetPaired || !callerToken.HasValue);
                break;
        }

        var options = new MirrorFileTransferOptions
        {
            RelayBaseUri = relayBaseUri,
            TargetAgentId = targetAgentId,
            Direction = direction,
            LocalPath = localPath,
            RemotePath = remotePath,
            CallerToken = useDeviceAuth ? null : callerToken.Value,
            UseDeviceAuth = useDeviceAuth,
            ClientDeviceId = useDeviceAuth ? identity!.DeviceId : null,
            DevicePrivateKeySeed = useDeviceAuth ? deviceSeed : null,
            AllowCleartextSecretFallback = allowCleartextFallback,
            Resume = effectiveResume,
            Overwrite = Overwrite,
            UseE2ee = effectiveUseE2ee,
            PinnedAgentPublicKey = pairedTarget?.AgentPublicKey,
            PinnedAgentDeviceId = pairedTarget?.AgentDeviceId,
            ChunkSize = parsedChunkSize,
            WindowBytes = parsedWindowSize,
            IdleTimeoutSeconds = IdleTimeoutSeconds,
            ProgressMode = progressMode,
            Recursive = Recursive,
            Compress = Compress,
            CompressForce = CompressForce,
            Excludes = excludes,
        };

        return await _transferRunner
            .ExecuteAsync(options, context, cancellationToken)
            .ConfigureAwait(false);
    }
}

/// <summary>
/// Uploads a local file or directory to a remote mirror agent (<c>dotrack mirror push &lt;localPath&gt; [remotePath]</c>).
/// </summary>
[Command("push", Description = "Upload a local file or directory (-R) to a remote mirror agent with chunking, compression, resume, and optional E2EE.")]
public sealed class MirrorPushCommand : MirrorFileTransferCommandBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorPushCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorPushCommand(
        MirrorFileTransferRunner transferRunner,
        MirrorCredentialResolver credentialResolver,
        DeviceIdentityStore identityStore,
        TrustedDeviceStore trustStore)
        : base(transferRunner, credentialResolver, identityStore, trustStore)
    {
    }

    [Argument(0, "localPath", Description = "Local source file or directory path to upload.", Required = true)]
    public string LocalPath { get; set; } = string.Empty;

    [Argument(1, "remotePath", Description = "Optional remote destination path (defaults to source name in agent workdir).", Required = false)]
    public string? RemotePath { get; set; }

    /// <inheritdoc />
    protected override string CommandName => "mirror push";

    /// <inheritdoc />
    protected override MirrorCpResolution ResolveTransferPlan(ICommandContext context, MirrorSettings settings, TrustedDeviceStore trustStore)
    {
        var rawTarget = !string.IsNullOrWhiteSpace(Target) ? Target.Trim() : settings.DefaultTarget;
        var paired = !string.IsNullOrWhiteSpace(rawTarget) ? trustStore.ResolvePairedTarget(context.Paths.DataDirectory, rawTarget) : null;
        var targetAgentId = paired?.AgentId ?? AgentIdValidator.ValidateOrThrow(rawTarget, CommandName, "--target");

        if (string.IsNullOrWhiteSpace(LocalPath))
        {
            throw new CommandUsageException("Local source path is required.", CommandName, "localPath");
        }

        var trimmedLocal = LocalPath.Trim();
        var fileName = Path.GetFileName(trimmedLocal.TrimEnd('/', '\\'));
        string resolvedRemote;

        if (string.IsNullOrWhiteSpace(RemotePath))
        {
            resolvedRemote = fileName;
        }
        else
        {
            var trimmedRemote = RemotePath.Trim();
            if (trimmedRemote.EndsWith('/') || trimmedRemote.EndsWith('\\'))
            {
                resolvedRemote = trimmedRemote + fileName;
            }
            else
            {
                resolvedRemote = trimmedRemote;
            }
        }

        return new MirrorCpResolution(MirrorProtocolConstants.FileDirectionUpload, targetAgentId, trimmedLocal, resolvedRemote);
    }
}

/// <summary>
/// Downloads a remote file or directory from a mirror agent (<c>dotrack mirror pull &lt;remotePath&gt; [localPath]</c>).
/// </summary>
[Command("pull", Description = "Download a remote file or directory (-R) from a mirror agent with chunking, compression, resume, and optional E2EE.")]
public sealed class MirrorPullCommand : MirrorFileTransferCommandBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorPullCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorPullCommand(
        MirrorFileTransferRunner transferRunner,
        MirrorCredentialResolver credentialResolver,
        DeviceIdentityStore identityStore,
        TrustedDeviceStore trustStore)
        : base(transferRunner, credentialResolver, identityStore, trustStore)
    {
    }

    [Argument(0, "remotePath", Description = "Remote source file or directory path on the target agent.", Required = true)]
    public string RemotePath { get; set; } = string.Empty;

    [Argument(1, "localPath", Description = "Optional local destination file or directory path (defaults to remote name in current directory).", Required = false)]
    public string? LocalPath { get; set; }

    /// <inheritdoc />
    protected override string CommandName => "mirror pull";

    /// <inheritdoc />
    protected override MirrorCpResolution ResolveTransferPlan(ICommandContext context, MirrorSettings settings, TrustedDeviceStore trustStore)
    {
        var rawTarget = !string.IsNullOrWhiteSpace(Target) ? Target.Trim() : settings.DefaultTarget;
        var paired = !string.IsNullOrWhiteSpace(rawTarget) ? trustStore.ResolvePairedTarget(context.Paths.DataDirectory, rawTarget) : null;
        var targetAgentId = paired?.AgentId ?? AgentIdValidator.ValidateOrThrow(rawTarget, CommandName, "--target");

        if (string.IsNullOrWhiteSpace(RemotePath))
        {
            throw new CommandUsageException("Remote source path is required.", CommandName, "remotePath");
        }

        var trimmedRemote = RemotePath.Trim();
        var remoteFileName = FileTransferHelpers.ExtractRemoteFileName(trimmedRemote);
        if (string.IsNullOrWhiteSpace(remoteFileName))
        {
            throw new CommandUsageException($"Cannot determine file or directory name from remote path '{RemotePath}'.", CommandName, "remotePath");
        }

        string resolvedLocal;
        if (string.IsNullOrWhiteSpace(LocalPath))
        {
            resolvedLocal = Path.Combine(Environment.CurrentDirectory, remoteFileName);
        }
        else
        {
            var trimmedLocal = LocalPath.Trim();
            var isRelativeCurrentOrTrailingSep =
                string.Equals(trimmedLocal, ".", StringComparison.Ordinal) ||
                string.Equals(trimmedLocal, "..", StringComparison.Ordinal) ||
                trimmedLocal.EndsWith('/') ||
                trimmedLocal.EndsWith('\\');

            if (isRelativeCurrentOrTrailingSep || (!Recursive && Directory.Exists(trimmedLocal)))
            {
                resolvedLocal = Path.Combine(trimmedLocal, remoteFileName);
            }
            else
            {
                resolvedLocal = trimmedLocal;
            }
        }

        return new MirrorCpResolution(MirrorProtocolConstants.FileDirectionDownload, targetAgentId, resolvedLocal, trimmedRemote);
    }
}
