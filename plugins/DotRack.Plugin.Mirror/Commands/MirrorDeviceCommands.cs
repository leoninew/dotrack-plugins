using DotRack.Abstractions.Commands;
using DotRack.Abstractions.Output;
using DotRack.Abstractions.Security;
using DotRack.Plugin.Mirror.Configuration;
using DotRack.Plugin.Mirror.Device;

namespace DotRack.Plugin.Mirror.Commands;

/// <summary>
/// Command group for managing the local Ed25519 client device identity (<c>dotrack mirror device</c>).
/// </summary>
[Command("device", Description = "Initialize, inspect, or rotate this machine's Ed25519 device identity.")]
public sealed class MirrorDeviceCommand : CommandBase<MirrorRootCommand>
{
}

/// <summary>
/// Initializes the local Ed25519 device identity, persisting public metadata to <c>device.json</c>
/// and the private seed exclusively in <see cref="ISecretStore"/>.
/// </summary>
[Command("init", Description = "Initialize this machine's Ed25519 device key pair and public metadata.")]
public sealed class MirrorDeviceInitCommand(DeviceIdentityStore identityStore) : CommandBase<MirrorDeviceCommand>
{
    private readonly DeviceIdentityStore _identityStore = identityStore ?? throw new ArgumentNullException(nameof(identityStore));

    [Option("--id", Description = "Optional custom device ID matching ^[A-Za-z0-9][A-Za-z0-9._-]{3,63}$.")]
    public string? DeviceId { get; set; }

    [Option("--label", Description = "Human-friendly device label (defaults to machine hostname).")]
    public string? Label { get; set; }

    [Option("--force", Description = "Regenerate device ID and Ed25519 key pair even if already initialized.")]
    public bool Force { get; set; }

    [Option("--allow-cleartext-fallback", Description = "Allow 0600 file fallback on headless Unix environments without a keyring.")]
    public bool AllowCleartextFallback { get; set; }

    /// <inheritdoc />
    public override Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var settings = MirrorSettings.FromConfiguration(context.Configuration);
        var allowFallback = AllowCleartextFallback || settings.AllowCleartextSecretFallback;

        try
        {
            var result = _identityStore.EnsureInitialized(
                context.Paths.DataDirectory,
                context.Secrets,
                new DeviceInitOptions
                {
                    DeviceId = DeviceId,
                    Label = Label,
                    Force = Force,
                    AllowCleartextFallback = allowFallback,
                });

            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    result.Created,
                    result.Identity.DeviceId,
                    result.Identity.Label,
                    result.Identity.KeyAlgorithm,
                    result.Identity.PublicKey,
                    result.Identity.Fingerprint,
                    result.Identity.CreatedAt,
                    result.Identity.UpdatedAt,
                    PrivateKeyStored = true,
                });
            }
            else
            {
                context.Output.WriteResultLine(result.Created
                    ? $"Initialized device identity '{result.Identity.DeviceId}'."
                    : $"Device identity '{result.Identity.DeviceId}' is already initialized.");
                context.Output.WriteResultLine($"Label: {result.Identity.Label}");
                context.Output.WriteResultLine($"Algorithm: {result.Identity.KeyAlgorithm}");
                context.Output.WriteResultLine($"Fingerprint: {result.Identity.Fingerprint}");
                context.Output.WriteResultLine($"Public Key: {result.Identity.PublicKey}");
            }

            return Task.FromResult(ExitCodes.Success);
        }
        catch (SecretStoreException ex)
        {
            var hint = allowFallback
                ? string.Empty
                : " Pass --allow-cleartext-fallback or set mirror:allowCleartextSecretFallback=true on headless Unix hosts without a keyring.";
            context.Output.WriteError($"[mirror:secret_store_error] {ex.Message}{hint}");
            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    Created = false,
                    ErrorCode = "secret_store_error",
                    ex.Message,
                });
            }

            return Task.FromResult(ExitCodes.RuntimeError);
        }
    }
}

/// <summary>
/// Displays the local device's public metadata and key storage status without ever printing private key material.
/// </summary>
[Command("show", Description = "Display this machine's public device identity and fingerprint (never prints private key).")]
public sealed class MirrorDeviceShowCommand(DeviceIdentityStore identityStore) : CommandBase<MirrorDeviceCommand>
{
    private readonly DeviceIdentityStore _identityStore = identityStore ?? throw new ArgumentNullException(nameof(identityStore));

    /// <inheritdoc />
    public override Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var identity = _identityStore.TryGet(context.Paths.DataDirectory);
        var hasPrivateKey = !string.IsNullOrEmpty(_identityStore.TryGetPrivateKeySeed(context.Secrets));

        if (identity is null)
        {
            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    Initialized = false,
                    PrivateKeyStored = hasPrivateKey,
                });
            }
            else
            {
                context.Output.WriteResultLine("Device identity is not initialized. Run 'dotrack mirror device init'.");
            }

            return Task.FromResult(ExitCodes.Success);
        }

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                Initialized = true,
                identity.DeviceId,
                identity.Label,
                identity.KeyAlgorithm,
                identity.PublicKey,
                identity.Fingerprint,
                identity.CreatedAt,
                identity.UpdatedAt,
                PrivateKeyStored = hasPrivateKey,
            });
        }
        else
        {
            context.Output.WriteResultLine($"Device ID: {identity.DeviceId}");
            context.Output.WriteResultLine($"Label: {identity.Label}");
            context.Output.WriteResultLine($"Algorithm: {identity.KeyAlgorithm}");
            context.Output.WriteResultLine($"Fingerprint: {identity.Fingerprint}");
            context.Output.WriteResultLine($"Public Key: {identity.PublicKey}");
            context.Output.WriteResultLine($"Created At: {identity.CreatedAt}");
            context.Output.WriteResultLine($"Updated At: {identity.UpdatedAt}");
            context.Output.WriteResultLine($"Private Key Stored: {(hasPrivateKey ? "true" : "false")}");
        }

        return Task.FromResult(ExitCodes.Success);
    }
}

/// <summary>
/// Rotates the local device's Ed25519 key pair while keeping the existing device ID.
/// </summary>
[Command("rotate", Description = "Rotate this machine's Ed25519 key pair and update stored metadata.")]
public sealed class MirrorDeviceRotateCommand(DeviceIdentityStore identityStore) : CommandBase<MirrorDeviceCommand>
{
    private readonly DeviceIdentityStore _identityStore = identityStore ?? throw new ArgumentNullException(nameof(identityStore));

    [Option("--label", Description = "Optional updated human-friendly device label.")]
    public string? Label { get; set; }

    [Option("--allow-cleartext-fallback", Description = "Allow 0600 file fallback on headless Unix environments without a keyring.")]
    public bool AllowCleartextFallback { get; set; }

    /// <inheritdoc />
    public override Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var settings = MirrorSettings.FromConfiguration(context.Configuration);
        var allowFallback = AllowCleartextFallback || settings.AllowCleartextSecretFallback;

        try
        {
            var identity = _identityStore.Rotate(
                context.Paths.DataDirectory,
                context.Secrets,
                Label,
                allowFallback);

            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    Rotated = true,
                    identity.DeviceId,
                    identity.Label,
                    identity.KeyAlgorithm,
                    identity.PublicKey,
                    identity.Fingerprint,
                    identity.CreatedAt,
                    identity.UpdatedAt,
                    PrivateKeyStored = true,
                });
            }
            else
            {
                context.Output.WriteResultLine($"Rotated Ed25519 key pair for device '{identity.DeviceId}'.");
                context.Output.WriteResultLine($"New Fingerprint: {identity.Fingerprint}");
                context.Output.WriteResultLine($"New Public Key: {identity.PublicKey}");
                context.Output.WriteResultLine("Note: Re-pair this device with target agents using 'dotrack mirror pair'.");
            }

            return Task.FromResult(ExitCodes.Success);
        }
        catch (SecretStoreException ex)
        {
            var hint = allowFallback
                ? string.Empty
                : " Pass --allow-cleartext-fallback or set mirror:allowCleartextSecretFallback=true on headless Unix hosts without a keyring.";
            context.Output.WriteError($"[mirror:secret_store_error] {ex.Message}{hint}");
            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    Rotated = false,
                    ErrorCode = "secret_store_error",
                    ex.Message,
                });
            }

            return Task.FromResult(ExitCodes.RuntimeError);
        }
    }
}
