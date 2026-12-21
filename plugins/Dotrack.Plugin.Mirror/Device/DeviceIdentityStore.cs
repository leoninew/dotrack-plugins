using Dotrack.Abstractions.Security;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Security;

namespace Dotrack.Plugin.Mirror.Device;

/// <summary>
/// Public metadata for the local client device persisted at <c>&lt;DataDir&gt;/mirror/device.json</c>.
/// Never contains the Ed25519 private key seed (which is persisted exclusively in <see cref="ISecretStore"/>).
/// </summary>
public sealed record DeviceIdentity
{
    /// <summary>Unique device identifier (<c>&lt;hostname-slug&gt;-&lt;6hex&gt;</c> or operator-specified).</summary>
    public string DeviceId { get; init; } = string.Empty;

    /// <summary>Human-friendly label describing this device.</summary>
    public string Label { get; init; } = string.Empty;

    /// <summary>Key algorithm identifier (<c>ed25519</c>).</summary>
    public string KeyAlgorithm { get; init; } = MirrorProtocolConstants.DeviceKeyAlgorithmEd25519;

    /// <summary>32-byte raw Ed25519 public key encoded as unpadded base64url.</summary>
    public string PublicKey { get; init; } = string.Empty;

    /// <summary>16-character lowercase hex SHA-256 prefix fingerprint of <see cref="PublicKey"/>.</summary>
    public string Fingerprint { get; init; } = string.Empty;

    /// <summary>UTC RFC3339 timestamp when this device identity was first created.</summary>
    public string CreatedAt { get; init; } = string.Empty;

    /// <summary>UTC RFC3339 timestamp when this device identity was last updated or rotated.</summary>
    public string UpdatedAt { get; init; } = string.Empty;
}

/// <summary>
/// Options controlling <see cref="DeviceIdentityStore.EnsureInitialized"/>.
/// </summary>
public sealed record DeviceInitOptions
{
    /// <summary>Optional custom <c>deviceId</c> overriding the generated <c>&lt;hostname-slug&gt;-&lt;6hex&gt;</c> ID.</summary>
    public string? DeviceId { get; init; }

    /// <summary>Optional device label (defaults to <see cref="Environment.MachineName"/>).</summary>
    public string? Label { get; init; }

    /// <summary>When <see langword="true"/>, regenerates the identity and key pair even if already initialized.</summary>
    public bool Force { get; init; }

    /// <summary>Whether headless Unix hosts without a keyring may fall back to <c>0600</c> secret storage.</summary>
    public bool AllowCleartextFallback { get; init; }
}

/// <summary>
/// Result of initializing or loading the local device identity.
/// </summary>
public sealed record DeviceInitResult(DeviceIdentity Identity, bool Created);

/// <summary>
/// Manages local device identity public metadata (<c>&lt;DataDir&gt;/mirror/device.json</c>)
/// paired with the Ed25519 private seed stored in <see cref="ISecretStore"/> under scope <c>dotrack.mirror</c>,
/// key <c>device-private-key</c>.
/// </summary>
public sealed class DeviceIdentityStore
{
    /// <summary>
    /// Returns the path to <c>&lt;DataDir&gt;/mirror/device.json</c>.
    /// </summary>
    public static string GetFilePath(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        return Path.Combine(dataDirectory, "mirror", "device.json");
    }

    /// <summary>
    /// Attempts to load the public device metadata from disk without touching <see cref="ISecretStore"/>.
    /// </summary>
    public DeviceIdentity? TryGet(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        return AtomicJsonFileStore.ReadOrDefault<DeviceIdentity>(GetFilePath(dataDirectory));
    }

    /// <summary>
    /// Attempts to read the base64url Ed25519 private key seed from <see cref="ISecretStore"/>.
    /// </summary>
    public string? TryGetPrivateKeySeed(ISecretStore secrets)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        return secrets.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, MirrorSecretKeys.DevicePrivateKey);
    }

    /// <summary>
    /// Ensures a local device identity and Ed25519 key pair exist, creating them if missing or when
    /// <see cref="DeviceInitOptions.Force"/> is set. Private key material is written to <see cref="ISecretStore"/>
    /// before public metadata is atomically committed to disk.
    /// </summary>
    public DeviceInitResult EnsureInitialized(
        string dataDirectory,
        ISecretStore secrets,
        DeviceInitOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentNullException.ThrowIfNull(secrets);

        var opts = options ?? new DeviceInitOptions();
        var filePath = GetFilePath(dataDirectory);

        return AtomicJsonFileStore.ExecuteWithFileLock(filePath, () =>
        {
            var existing = AtomicJsonFileStore.ReadOrDefault<DeviceIdentity>(filePath);
            var existingSeed = secrets.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, MirrorSecretKeys.DevicePrivateKey);

            if (!opts.Force && existing is not null && !string.IsNullOrEmpty(existingSeed))
            {
                return new DeviceInitResult(existing, Created: false);
            }

            var deviceId = string.IsNullOrWhiteSpace(opts.DeviceId)
                ? Ed25519DeviceCrypto.GenerateDefaultDeviceId()
                : ClientDeviceIdValidator.ValidateOrThrow(opts.DeviceId, "mirror device init", "--id");

            var label = ResolveLabel(opts.Label, existing?.Label);
            var keyPair = Ed25519DeviceCrypto.GenerateKeyPair();
            var now = DateTimeOffset.UtcNow.ToString("O");

            // Persist private key seed in ISecretStore BEFORE committing public metadata to disk.
            secrets.SetSecret(
                MirrorProtocolConstants.SecretStoreScope,
                MirrorSecretKeys.DevicePrivateKey,
                keyPair.SeedBase64Url,
                new SecretStoreOptions { AllowClearTextFallback = opts.AllowCleartextFallback });

            if (opts.Force)
            {
                ClearCachedDeviceGrantTokens(secrets);
            }

            var identity = new DeviceIdentity
            {
                DeviceId = deviceId,
                Label = label,
                KeyAlgorithm = MirrorProtocolConstants.DeviceKeyAlgorithmEd25519,
                PublicKey = keyPair.PublicKeyBase64Url,
                Fingerprint = keyPair.Fingerprint,
                CreatedAt = now,
                UpdatedAt = now,
            };

            AtomicJsonFileStore.WriteAtomic(filePath, identity);
            return new DeviceInitResult(identity, Created: true);
        });
    }

    /// <summary>
    /// Rotates the local device's Ed25519 key pair while preserving <see cref="DeviceIdentity.DeviceId"/> and
    /// <see cref="DeviceIdentity.CreatedAt"/> (or initializing a new identity if none existed).
    /// </summary>
    public DeviceIdentity Rotate(
        string dataDirectory,
        ISecretStore secrets,
        string? labelOverride = null,
        bool allowCleartextFallback = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentNullException.ThrowIfNull(secrets);

        var filePath = GetFilePath(dataDirectory);

        return AtomicJsonFileStore.ExecuteWithFileLock(filePath, () =>
        {
            var existing = AtomicJsonFileStore.ReadOrDefault<DeviceIdentity>(filePath);
            var keyPair = Ed25519DeviceCrypto.GenerateKeyPair();
            var now = DateTimeOffset.UtcNow.ToString("O");

            secrets.SetSecret(
                MirrorProtocolConstants.SecretStoreScope,
                MirrorSecretKeys.DevicePrivateKey,
                keyPair.SeedBase64Url,
                new SecretStoreOptions { AllowClearTextFallback = allowCleartextFallback });

            // Purge any cached short-lived device grant tokens minted under the previous key pair.
            ClearCachedDeviceGrantTokens(secrets);

            var identity = new DeviceIdentity
            {
                DeviceId = existing is not null && ClientDeviceIdValidator.IsValid(existing.DeviceId)
                    ? existing.DeviceId
                    : Ed25519DeviceCrypto.GenerateDefaultDeviceId(),
                Label = ResolveLabel(labelOverride, existing?.Label),
                KeyAlgorithm = MirrorProtocolConstants.DeviceKeyAlgorithmEd25519,
                PublicKey = keyPair.PublicKeyBase64Url,
                Fingerprint = keyPair.Fingerprint,
                CreatedAt = existing is not null && !string.IsNullOrWhiteSpace(existing.CreatedAt)
                    ? existing.CreatedAt
                    : now,
                UpdatedAt = now,
            };

            AtomicJsonFileStore.WriteAtomic(filePath, identity);
            return identity;
        });
    }

    private static string ResolveLabel(string? requestedLabel, string? existingLabel)
    {
        if (!string.IsNullOrWhiteSpace(requestedLabel))
        {
            return requestedLabel.Trim();
        }

        if (!string.IsNullOrWhiteSpace(existingLabel))
        {
            return existingLabel.Trim();
        }

        var machine = Environment.MachineName;
        return string.IsNullOrWhiteSpace(machine) ? "dotrack-device" : machine.Trim();
    }

    private static void ClearCachedDeviceGrantTokens(ISecretStore secrets)
    {
        try
        {
            var keys = secrets.ListKeys(MirrorProtocolConstants.SecretStoreScope);
            foreach (var key in keys)
            {
                if (key.StartsWith(MirrorSecretKeys.DeviceGrantTokenPrefix, StringComparison.Ordinal))
                {
                    secrets.DeleteSecret(MirrorProtocolConstants.SecretStoreScope, key);
                }
            }
        }
        catch
        {
            // Best-effort purge of stale grant tokens after key rotation/re-init.
        }
    }
}
