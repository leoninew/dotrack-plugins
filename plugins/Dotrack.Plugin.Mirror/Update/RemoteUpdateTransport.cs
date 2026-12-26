using System.Text.Json;
using System.Text.Json.Serialization;
using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Host;
using Dotrack.Abstractions.Output;
using Dotrack.Abstractions.Security;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Exec;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Relay;
using Dotrack.Plugin.Mirror.Transfer;

namespace Dotrack.Plugin.Mirror.Update;

/// <summary>
/// Outcome of probing a remote agent via <c>PING</c>.
/// </summary>
public sealed record RemotePingOutcome(
    bool TransportOk,
    bool Online,
    long Generation,
    string? ErrorCode,
    string? ErrorMessage);

/// <summary>
/// Buffered outcome of running a remote command without writing to the outer CLI streams.
/// </summary>
public sealed record RemoteExecOutcome(
    bool TransportOk,
    int? RemoteExitCode,
    string Stdout,
    string Stderr,
    string? ErrorCode,
    string? ErrorMessage);

/// <summary>
/// Buffered outcome of uploading a local file to a remote agent without writing to the outer CLI streams.
/// </summary>
public sealed record RemoteFilePushOutcome(
    bool TransportOk,
    long BytesTransferred,
    string? Sha256,
    string? ErrorCode,
    string? ErrorMessage,
    string? RemotePath = null);

/// <summary>
/// Silent, buffered control-plane transport used by <see cref="RemoteUpdateOrchestrator"/>.
/// Ensures nested exec and transfer runners never pollute the outer command's <c>stdout</c>/<c>stderr</c>.
/// </summary>
public interface IRemoteUpdateTransport
{
    /// <summary>Probes a target agent and returns its online state and tunnel generation.</summary>
    Task<RemotePingOutcome> PingAsync(
        RemoteTargetDescriptor target,
        int timeoutSeconds = MirrorProtocolConstants.HeartbeatTimeoutSeconds,
        CancellationToken cancellationToken = default);

    /// <summary>Executes a remote command in buffered JSON mode (no shell unless explicitly requested).</summary>
    Task<RemoteExecOutcome> ExecAsync(
        RemoteTargetDescriptor target,
        ICommandContext context,
        IReadOnlyList<string> argv,
        int timeoutSeconds = 60,
        string? cwd = null,
        bool useShell = false,
        CancellationToken cancellationToken = default);

    /// <summary>Pushes a local file to a remote path with progress disabled and buffered output capture.</summary>
    Task<RemoteFilePushOutcome> PushFileAsync(
        RemoteTargetDescriptor target,
        ICommandContext context,
        string localPath,
        string remotePath,
        bool overwrite = true,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default <see cref="IRemoteUpdateTransport"/> backed by <see cref="MirrorPingService"/>,
/// <see cref="MirrorExecRunner"/>, and <see cref="MirrorFileTransferRunner"/> wrapped in a
/// silent <c>BufferedCommandContext</c> with automatic single <c>e2ee_required</c> retry.
/// </summary>
public sealed class MirrorRemoteUpdateTransport : IRemoteUpdateTransport
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly MirrorPingService _pingService;
    private readonly MirrorExecRunner _execRunner;
    private readonly MirrorFileTransferRunner _transferRunner;
    private readonly DeviceIdentityStore _identityStore;
    private readonly TrustedDeviceStore _trustStore;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorRemoteUpdateTransport"/> class.
    /// </summary>
    public MirrorRemoteUpdateTransport(
        MirrorPingService pingService,
        MirrorExecRunner execRunner,
        MirrorFileTransferRunner transferRunner,
        DeviceIdentityStore identityStore,
        TrustedDeviceStore trustStore)
    {
        _pingService = pingService ?? throw new ArgumentNullException(nameof(pingService));
        _execRunner = execRunner ?? throw new ArgumentNullException(nameof(execRunner));
        _transferRunner = transferRunner ?? throw new ArgumentNullException(nameof(transferRunner));
        _identityStore = identityStore ?? throw new ArgumentNullException(nameof(identityStore));
        _trustStore = trustStore ?? throw new ArgumentNullException(nameof(trustStore));
    }

    /// <inheritdoc />
    public async Task<RemotePingOutcome> PingAsync(
        RemoteTargetDescriptor target,
        int timeoutSeconds = MirrorProtocolConstants.HeartbeatTimeoutSeconds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);

        var outcome = await _pingService
            .ProbeAsync(target.RelayBaseUri, target.AgentId, timeoutSeconds, cancellationToken)
            .ConfigureAwait(false);

        return new RemotePingOutcome(
            TransportOk: outcome.TransportOk,
            Online: outcome.TransportOk && outcome.AgentOnline,
            Generation: outcome.Generation,
            ErrorCode: outcome.ErrorCode,
            ErrorMessage: outcome.Message);
    }

    /// <inheritdoc />
    public async Task<RemoteExecOutcome> ExecAsync(
        RemoteTargetDescriptor target,
        ICommandContext context,
        IReadOnlyList<string> argv,
        int timeoutSeconds = 60,
        string? cwd = null,
        bool useShell = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(argv);

        var settings = MirrorSettings.FromContext(context);
        var identity = _identityStore.TryGet(context.Paths.DataDirectory);
        var deviceSeed = _identityStore.TryGetPrivateKeySeed(context.Secrets);
        if (identity is null || string.IsNullOrWhiteSpace(deviceSeed))
        {
            return new RemoteExecOutcome(
                TransportOk: false,
                RemoteExitCode: null,
                Stdout: string.Empty,
                Stderr: string.Empty,
                ErrorCode: MirrorErrorCodes.DeviceNotTrusted,
                ErrorMessage: "Local Ed25519 device identity is not initialized. Pair with a host using 'dotrack mirror join <dmj1_...>'.");
        }

        var pairedTarget = target.PairedTarget ?? _trustStore.TryGetPairedTarget(context.Paths.DataDirectory, target.AgentId);
        var useE2ee = settings.DefaultE2ee;

        var first = await ExecuteExecOnceAsync(
            target,
            context,
            identity,
            deviceSeed,
            settings.AllowCleartextSecretFallback,
            pairedTarget,
            argv,
            timeoutSeconds,
            cwd,
            useShell,
            useE2ee,
            cancellationToken).ConfigureAwait(false);

        if (!first.TransportOk &&
            !useE2ee &&
            string.Equals(first.ErrorCode, MirrorErrorCodes.E2eeRequired, StringComparison.OrdinalIgnoreCase))
        {
            return await ExecuteExecOnceAsync(
                target,
                context,
                identity,
                deviceSeed,
                settings.AllowCleartextSecretFallback,
                pairedTarget,
                argv,
                timeoutSeconds,
                cwd,
                useShell,
                useE2ee: true,
                cancellationToken).ConfigureAwait(false);
        }

        return first;
    }

    /// <inheritdoc />
    public async Task<RemoteFilePushOutcome> PushFileAsync(
        RemoteTargetDescriptor target,
        ICommandContext context,
        string localPath,
        string remotePath,
        bool overwrite = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(localPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(remotePath);

        var settings = MirrorSettings.FromContext(context);
        var identity = _identityStore.TryGet(context.Paths.DataDirectory);
        var deviceSeed = _identityStore.TryGetPrivateKeySeed(context.Secrets);
        if (identity is null || string.IsNullOrWhiteSpace(deviceSeed))
        {
            return new RemoteFilePushOutcome(
                TransportOk: false,
                BytesTransferred: 0,
                Sha256: null,
                ErrorCode: MirrorErrorCodes.DeviceNotTrusted,
                ErrorMessage: "Local Ed25519 device identity is not initialized. Pair with a host using 'dotrack mirror join <dmj1_...>'.");
        }

        var pairedTarget = target.PairedTarget ?? _trustStore.TryGetPairedTarget(context.Paths.DataDirectory, target.AgentId);
        var useE2ee = settings.DefaultE2ee;

        var first = await ExecutePushOnceAsync(
            target,
            context,
            identity,
            deviceSeed,
            settings.AllowCleartextSecretFallback,
            pairedTarget,
            localPath,
            remotePath,
            overwrite,
            useE2ee,
            cancellationToken).ConfigureAwait(false);

        if (!first.TransportOk &&
            !useE2ee &&
            string.Equals(first.ErrorCode, MirrorErrorCodes.E2eeRequired, StringComparison.OrdinalIgnoreCase))
        {
            return await ExecutePushOnceAsync(
                target,
                context,
                identity,
                deviceSeed,
                settings.AllowCleartextSecretFallback,
                pairedTarget,
                localPath,
                remotePath,
                overwrite,
                useE2ee: true,
                cancellationToken).ConfigureAwait(false);
        }

        return first;
    }

    private async Task<RemoteExecOutcome> ExecuteExecOnceAsync(
        RemoteTargetDescriptor target,
        ICommandContext outerContext,
        DeviceIdentity identity,
        string deviceSeed,
        bool allowCleartextFallback,
        PairedTargetRecord? pairedTarget,
        IReadOnlyList<string> argv,
        int timeoutSeconds,
        string? cwd,
        bool useShell,
        bool useE2ee,
        CancellationToken cancellationToken)
    {
        var buffered = new BufferedCommandContext(outerContext);
        var options = new MirrorExecOptions
        {
            RelayBaseUri = target.RelayBaseUri,
            TargetAgentId = target.AgentId,
            ClientDeviceId = identity.DeviceId,
            DevicePrivateKeySeed = deviceSeed,
            AllowCleartextSecretFallback = allowCleartextFallback,
            Argv = argv,
            Shell = useShell,
            Cwd = cwd,
            TimeoutSeconds = timeoutSeconds,
            HasStdin = false,
            RawMode = false,
            UseE2ee = useE2ee,
            PinnedAgentPublicKey = pairedTarget?.AgentPublicKey,
            PinnedAgentDeviceId = pairedTarget?.AgentDeviceId,
            Detach = false,
        };

        var exitCode = await _execRunner.ExecuteAsync(options, buffered, cancellationToken).ConfigureAwait(false);
        var rawJson = buffered.StdoutText.Trim();
        if (!string.IsNullOrEmpty(rawJson))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<MirrorExecJsonResult>(rawJson, JsonOptions);
                if (parsed is not null)
                {
                    return new RemoteExecOutcome(
                        TransportOk: parsed.TransportOk,
                        RemoteExitCode: parsed.RemoteExitCode,
                        Stdout: parsed.Stdout,
                        Stderr: parsed.Stderr,
                        ErrorCode: parsed.ErrorCode,
                        ErrorMessage: parsed.ErrorMessage);
                }
            }
            catch (JsonException)
            {
                // Fall back to captured raw output below.
            }
        }

        var transportOk = exitCode != MirrorProtocolConstants.ExitCodeTransportError;
        return new RemoteExecOutcome(
            TransportOk: transportOk,
            RemoteExitCode: transportOk ? exitCode : null,
            Stdout: buffered.StdoutText,
            Stderr: buffered.StderrText,
            ErrorCode: transportOk ? null : MirrorErrorCodes.InternalError,
            ErrorMessage: transportOk ? null : buffered.StderrText.Trim());
    }

    private async Task<RemoteFilePushOutcome> ExecutePushOnceAsync(
        RemoteTargetDescriptor target,
        ICommandContext outerContext,
        DeviceIdentity identity,
        string deviceSeed,
        bool allowCleartextFallback,
        PairedTargetRecord? pairedTarget,
        string localPath,
        string remotePath,
        bool overwrite,
        bool useE2ee,
        CancellationToken cancellationToken)
    {
        var buffered = new BufferedCommandContext(outerContext);
        var options = new MirrorFileTransferOptions
        {
            RelayBaseUri = target.RelayBaseUri,
            TargetAgentId = target.AgentId,
            Direction = MirrorProtocolConstants.FileDirectionUpload,
            LocalPath = localPath,
            RemotePath = remotePath,
            ClientDeviceId = identity.DeviceId,
            DevicePrivateKeySeed = deviceSeed,
            AllowCleartextSecretFallback = allowCleartextFallback,
            Resume = !overwrite,
            Overwrite = overwrite,
            UseE2ee = useE2ee,
            PinnedAgentPublicKey = pairedTarget?.AgentPublicKey,
            PinnedAgentDeviceId = pairedTarget?.AgentDeviceId,
            ProgressMode = TransferProgressMode.Disabled,
        };

        var exitCode = await _transferRunner.ExecuteAsync(options, buffered, cancellationToken).ConfigureAwait(false);
        var rawJson = buffered.StdoutText.Trim();
        if (!string.IsNullOrEmpty(rawJson))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<MirrorFileTransferJsonResult>(rawJson, JsonOptions);
                if (parsed is not null)
                {
                    return new RemoteFilePushOutcome(
                        TransportOk: parsed.TransportOk,
                        BytesTransferred: parsed.BytesTransferred,
                        Sha256: parsed.Sha256,
                        ErrorCode: parsed.ErrorCode,
                        ErrorMessage: parsed.ErrorMessage,
                        RemotePath: string.IsNullOrWhiteSpace(parsed.RemotePath) ? null : parsed.RemotePath);
                }
            }
            catch (JsonException)
            {
                // Fall back to exit code below.
            }
        }

        var ok = exitCode == ExitCodes.Success;
        return new RemoteFilePushOutcome(
            TransportOk: ok,
            BytesTransferred: 0,
            Sha256: null,
            ErrorCode: ok ? null : MirrorErrorCodes.TransferAborted,
            ErrorMessage: ok ? null : buffered.StderrText.Trim());
    }

    /// <summary>
    /// Wraps an outer <see cref="ICommandContext"/> so nested runner calls emit JSON strictly
    /// to in-memory buffers without touching the outer process streams.
    /// </summary>
    private sealed class BufferedCommandContext : ICommandContext
    {
        private readonly ICommandContext _inner;
        private readonly CapturingOutputWriter _output = new();
        private readonly NullCommandStreams _streams = new();

        public BufferedCommandContext(ICommandContext inner)
        {
            _inner = inner;
        }

        public string StdoutText => _output.StdoutText;
        public string StderrText => _output.StderrText;

        public OutputFormat Format => OutputFormat.Json;
        public IOutputWriter Output => _output;
        public ICommandStreams Streams => _streams;
        public ISecretStore Secrets => _inner.Secrets;
        public IServiceProvider Services => _inner.Services;
        public Microsoft.Extensions.Configuration.IConfiguration Configuration => _inner.Configuration;
        public IHostMetadata Host => _inner.Host;
        public IHostPaths Paths => _inner.Paths;
        public bool IsVerbose => _inner.IsVerbose;
        public string ActiveProfile => _inner.ActiveProfile;
        public IReadOnlyList<string> UnmatchedTokens => [];

        public bool HasOption(string name) => false;

        public bool TryGetOptionValue<T>(string name, out T? value)
        {
            value = default;
            return false;
        }

        public bool TryGetArgumentValue<T>(string name, out T? value)
        {
            value = default;
            return false;
        }
    }

    private sealed class CapturingOutputWriter : IOutputWriter
    {
        private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        };

        private readonly StringWriter _stdout = new();
        private readonly StringWriter _stderr = new();

        public OutputFormat Format => OutputFormat.Json;
        public TextWriter StandardOutput => _stdout;
        public TextWriter StandardError => _stderr;
        public string StdoutText => _stdout.ToString();
        public string StderrText => _stderr.ToString();

        public void WriteResult(string text) => _stdout.Write(text);
        public void WriteResultLine(string text = "") => _stdout.WriteLine(text);
        public void WriteJson<T>(T value) => _stdout.WriteLine(JsonSerializer.Serialize(value, SerializerOptions));
        public void WriteDiagnostic(string message) => _stderr.WriteLine(message);
        public void WriteWarning(string message) => _stderr.WriteLine(message);
        public void WriteError(string message) => _stderr.WriteLine(message);

        public void Flush()
        {
            _stdout.Flush();
            _stderr.Flush();
        }
    }

    private sealed class NullCommandStreams : ICommandStreams
    {
        public TextReader StandardInput => TextReader.Null;
        public bool IsInputRedirected => false;
        public bool IsOutputRedirected => true;
        public bool IsErrorRedirected => true;

        public Stream OpenStandardInput() => Stream.Null;
        public Stream OpenStandardOutput() => Stream.Null;
        public Stream OpenStandardError() => Stream.Null;
    }
}
