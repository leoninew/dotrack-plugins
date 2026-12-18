using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using DotRack.Plugin.Mirror.Protocol;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Parameters;

namespace DotRack.Plugin.Mirror.Security;

/// <summary>
/// Ephemeral RFC 7748 X25519 key pair encoded as unpadded base64url (43 characters each).
/// </summary>
public sealed record X25519KeyPair(
    string PrivateKeyBase64Url,
    string PublicKeyBase64Url);

/// <summary>
/// Derived directional AES-256-GCM keys and 12-byte base IVs for a single E2EE execution session.
/// </summary>
internal sealed record MirrorE2eeDerivedKeys(
    byte[] SharedSecret,
    byte[] Salt,
    byte[] C2AKey,
    byte[] C2ABaseIv,
    byte[] A2CKey,
    byte[] A2CBaseIv);

/// <summary>
/// Stage 3 end-to-end payload encryption session implementing RFC 7748 X25519 ephemeral key agreement,
/// HKDF-SHA256 directional key derivation, and per-channel AES-256-GCM framing with strict monotonic
/// anti-replay sequence counters (<c>SPEC.md</c> Section 9.2).
/// </summary>
public sealed class MirrorE2eeSession : IDisposable
{
    /// <summary>X25519 key length in bytes.</summary>
    public const int X25519KeySizeBytes = 32;

    /// <summary>AES-256 key length in bytes.</summary>
    public const int AesKeySizeBytes = 32;

    /// <summary>AES-GCM nonce length in bytes.</summary>
    public const int NonceSizeBytes = 12;

    /// <summary>AES-GCM authentication tag length in bytes.</summary>
    public const int TagSizeBytes = 16;

    /// <summary>Sequence prefix length in bytes (big-endian uint64).</summary>
    public const int SeqSizeBytes = 8;

    /// <summary>Total fixed length of the frame AAD in bytes (23 prefix + 1 ver + 1 type + 2 flags + 8 seq = 35).</summary>
    public const int AadSizeBytes = 35;

    private static readonly byte[] Zero32 = new byte[32];
    private static readonly byte[] AadPrefixBytes = Encoding.ASCII.GetBytes(MirrorProtocolConstants.E2eeAadPrefix);
    private static readonly byte[] InfoC2ABytes = Encoding.ASCII.GetBytes(MirrorProtocolConstants.E2eeInfoC2A);
    private static readonly byte[] InfoA2CBytes = Encoding.ASCII.GetBytes(MirrorProtocolConstants.E2eeInfoA2C);

    private readonly bool _isClient;
    private readonly byte[] _c2aKey;
    private readonly byte[] _c2aBaseIv;
    private readonly byte[] _a2cKey;
    private readonly byte[] _a2cBaseIv;

    private readonly object _stdinLock = new();
    private readonly object _stdoutLock = new();
    private readonly object _stderrLock = new();
    private readonly object _fileChunkC2ALock = new();
    private readonly object _fileChunkA2CLock = new();

    private ulong _stdinSeq;
    private ulong _stdoutSeq;
    private ulong _stderrSeq;
    private ulong _fileChunkC2ASeq;
    private ulong _fileChunkA2CSeq;
    private int _disposed;

    private MirrorE2eeSession(
        bool isClient,
        byte[] c2aKey,
        byte[] c2aBaseIv,
        byte[] a2cKey,
        byte[] a2cBaseIv)
    {
        _isClient = isClient;
        _c2aKey = c2aKey;
        _c2aBaseIv = c2aBaseIv;
        _a2cKey = a2cKey;
        _a2cBaseIv = a2cBaseIv;
    }

    /// <summary>
    /// Generates a new cryptographically random RFC 7748 X25519 ephemeral key pair.
    /// </summary>
    public static X25519KeyPair GenerateEphemeralKeyPair()
    {
        var privateBytes = RandomNumberGenerator.GetBytes(X25519KeySizeBytes);
        try
        {
            return FromPrivateKey(privateBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privateBytes);
        }
    }

    /// <summary>
    /// Derives an X25519 key pair deterministically from a 32-byte raw private scalar.
    /// </summary>
    public static X25519KeyPair FromPrivateKey(ReadOnlySpan<byte> privateKey32)
    {
        if (privateKey32.Length != X25519KeySizeBytes)
        {
            throw new ArgumentException($"X25519 private key must be exactly {X25519KeySizeBytes} bytes.", nameof(privateKey32));
        }

        var copy = privateKey32.ToArray();
        try
        {
            var privParams = new X25519PrivateKeyParameters(copy, 0);
            var pubBytes = privParams.GeneratePublicKey().GetEncoded();
            return new X25519KeyPair(
                Ed25519DeviceCrypto.Base64UrlEncode(copy),
                Ed25519DeviceCrypto.Base64UrlEncode(pubBytes));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(copy);
        }
    }

    /// <summary>
    /// Derives an X25519 key pair from an unpadded base64url-encoded 32-byte private key.
    /// </summary>
    public static X25519KeyPair FromPrivateKeyBase64Url(string privateKeyBase64Url)
    {
        if (!Ed25519DeviceCrypto.TryBase64UrlDecode(privateKeyBase64Url, out var privateBytes) ||
            privateBytes.Length != X25519KeySizeBytes)
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.E2eeHandshakeFailed,
                "Invalid base64url-encoded 32-byte X25519 private key.");
        }

        try
        {
            return FromPrivateKey(privateBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privateBytes);
        }
    }

    /// <summary>
    /// Signs the agent's ephemeral X25519 handshake response with the agent's Ed25519 identity key
    /// to prevent relay MITM attacks (<c>SPEC.md</c> Section 10.3).
    /// </summary>
    public static E2eeHandshakePayload SignAgentHandshake(
        string requestId,
        string agentId,
        string agentDeviceId,
        string agentPublicKey,
        string agentPrivateKeySeed,
        string clientEphemeralPublicKey,
        string agentEphemeralPublicKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentDeviceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentPublicKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentPrivateKeySeed);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientEphemeralPublicKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentEphemeralPublicKey);

        var canonical = Ed25519DeviceCrypto.BuildE2eeHandshakeMessage(
            requestId,
            agentId,
            agentDeviceId,
            clientEphemeralPublicKey,
            agentEphemeralPublicKey);

        var signature = Ed25519DeviceCrypto.SignBase64Url(agentPrivateKeySeed, canonical);

        return new E2eeHandshakePayload
        {
            Algorithm = MirrorProtocolConstants.E2eeAlgorithmX25519Aes256Gcm,
            EphemeralPublicKey = agentEphemeralPublicKey,
            AgentDeviceId = agentDeviceId,
            AgentPublicKey = agentPublicKey,
            Signature = signature,
        };
    }

    /// <summary>
    /// Creates an E2EE session on the caller (client B) side after receiving <c>EXEC_STARTED.e2ee</c>,
    /// enforcing mandatory Stage 4 Ed25519 signature verification and optional pinned agent public-key / device-ID matching.
    /// </summary>
    public static MirrorE2eeSession CreateForClient(
        string requestId,
        string agentId,
        X25519KeyPair clientEphemeral,
        E2eeHandshakePayload? agentHandshake,
        string? pinnedAgentPublicKey = null,
        string? pinnedAgentDeviceId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentNullException.ThrowIfNull(clientEphemeral);

        ValidateHandshakePayload(agentHandshake, "agent");
        VerifyAgentHandshakeSignature(
            requestId,
            agentId,
            clientEphemeral.PublicKeyBase64Url,
            agentHandshake!,
            pinnedAgentPublicKey,
            pinnedAgentDeviceId);

        var keys = DeriveKeys(
            requestId,
            clientEphemeral.PrivateKeyBase64Url,
            clientEphemeral.PublicKeyBase64Url,
            agentHandshake!.EphemeralPublicKey,
            localIsClient: true);

        CryptographicOperations.ZeroMemory(keys.SharedSecret);
        CryptographicOperations.ZeroMemory(keys.Salt);

        return new MirrorE2eeSession(
            isClient: true,
            keys.C2AKey,
            keys.C2ABaseIv,
            keys.A2CKey,
            keys.A2CBaseIv);
    }

    private static void VerifyAgentHandshakeSignature(
        string requestId,
        string agentId,
        string clientEphemeralPublicKey,
        E2eeHandshakePayload agentHandshake,
        string? pinnedAgentPublicKey,
        string? pinnedAgentDeviceId)
    {
        if (string.IsNullOrWhiteSpace(agentHandshake.AgentDeviceId) ||
            string.IsNullOrWhiteSpace(agentHandshake.AgentPublicKey) ||
            string.IsNullOrWhiteSpace(agentHandshake.Signature))
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.E2eeHandshakeFailed,
                "Agent E2EE handshake is missing required Ed25519 authentication fields (agentDeviceId, agentPublicKey, signature).");
        }

        if (!string.IsNullOrWhiteSpace(pinnedAgentPublicKey) &&
            !string.Equals(agentHandshake.AgentPublicKey, pinnedAgentPublicKey.Trim(), StringComparison.Ordinal))
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.E2eeHandshakeFailed,
                $"Agent E2EE handshake public key does not match pinned public key for '{agentId}' (possible relay MITM).");
        }

        if (!string.IsNullOrWhiteSpace(pinnedAgentDeviceId) &&
            !string.Equals(agentHandshake.AgentDeviceId, pinnedAgentDeviceId.Trim(), StringComparison.Ordinal))
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.E2eeHandshakeFailed,
                $"Agent E2EE handshake deviceId '{agentHandshake.AgentDeviceId}' does not match pinned deviceId '{pinnedAgentDeviceId}' for '{agentId}'.");
        }

        var canonical = Ed25519DeviceCrypto.BuildE2eeHandshakeMessage(
            requestId,
            agentId,
            agentHandshake.AgentDeviceId,
            clientEphemeralPublicKey,
            agentHandshake.EphemeralPublicKey);

        if (!Ed25519DeviceCrypto.VerifyBase64Url(agentHandshake.AgentPublicKey, canonical, agentHandshake.Signature))
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.E2eeHandshakeFailed,
                $"Invalid Ed25519 signature on agent E2EE handshake for '{agentId}'.");
        }
    }

    /// <summary>
    /// Creates an E2EE session on the agent (A) side after receiving <c>EXEC_OPEN.e2ee</c>.
    /// </summary>
    public static MirrorE2eeSession CreateForAgent(
        string requestId,
        X25519KeyPair agentEphemeral,
        E2eeHandshakePayload? clientHandshake)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ArgumentNullException.ThrowIfNull(agentEphemeral);

        ValidateHandshakePayload(clientHandshake, "client");

        var keys = DeriveKeys(
            requestId,
            agentEphemeral.PrivateKeyBase64Url,
            clientHandshake!.EphemeralPublicKey,
            agentEphemeral.PublicKeyBase64Url,
            localIsClient: false);

        CryptographicOperations.ZeroMemory(keys.SharedSecret);
        CryptographicOperations.ZeroMemory(keys.Salt);

        return new MirrorE2eeSession(
            isClient: false,
            keys.C2AKey,
            keys.C2ABaseIv,
            keys.A2CKey,
            keys.A2CBaseIv);
    }

    /// <summary>
    /// Encrypts a single <c>STDIN_DATA</c>, <c>STDOUT_DATA</c>, <c>STDERR_DATA</c>, or <c>FILE_CHUNK</c> frame
    /// (including empty FIN frames) using the channel's strictly monotonic sequence number.
    /// </summary>
    public MirrorFrame EncryptFrame(
        MirrorFrameType frameType,
        uint streamId,
        ReadOnlySpan<byte> plaintext,
        bool fin = false)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ValidateDirectionForEncrypt(frameType);

        var maxPlaintext = frameType == MirrorFrameType.FileChunk
            ? MirrorProtocolConstants.MaxFileChunkBytes - MirrorProtocolConstants.E2eeFrameOverheadBytes
            : MirrorProtocolConstants.E2eeMaxPlaintextChunkBytes;

        if (plaintext.Length > maxPlaintext)
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.E2eeHandshakeFailed,
                $"E2EE plaintext chunk length {plaintext.Length} exceeds maximum {maxPlaintext} bytes.");
        }

        var flags = MirrorFrameFlags.Binary | MirrorFrameFlags.Encrypted |
                    (fin ? MirrorFrameFlags.Fin : MirrorFrameFlags.None);

        var useC2A = IsC2AChannel(frameType, isEncrypt: true);
        var channelLock = GetChannelLock(frameType, useC2A);
        var (key, baseIv) = GetChannelKeyAndIv(useC2A);

        lock (channelLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            var seq = GetChannelSeq(frameType, useC2A);
            if (seq == ulong.MaxValue)
            {
                throw new MirrorProtocolException(
                    MirrorErrorCodes.E2eeHandshakeFailed,
                    $"E2EE sequence number exhausted on channel {frameType}.");
            }

            Span<byte> nonce = stackalloc byte[NonceSizeBytes];
            BuildNonce(baseIv, frameType, seq, nonce);

            Span<byte> aad = stackalloc byte[AadSizeBytes];
            BuildAad(MirrorProtocolConstants.Version, frameType, flags, seq, aad);

            var wirePayload = new byte[SeqSizeBytes + plaintext.Length + TagSizeBytes];
            BinaryPrimitives.WriteUInt64BigEndian(wirePayload.AsSpan(0, SeqSizeBytes), seq);

            var ciphertextSpan = wirePayload.AsSpan(SeqSizeBytes, plaintext.Length);
            var tagSpan = wirePayload.AsSpan(SeqSizeBytes + plaintext.Length, TagSizeBytes);

            using var aes = new AesGcm(key, TagSizeBytes);
            aes.Encrypt(nonce, plaintext, ciphertextSpan, tagSpan, aad);

            SetChannelSeq(frameType, useC2A, seq + 1);
            return new MirrorFrame(MirrorProtocolConstants.Version, frameType, streamId, flags, wirePayload);
        }
    }

    /// <summary>
    /// Authenticates and decrypts an incoming <c>STDIN_DATA</c>, <c>STDOUT_DATA</c>, <c>STDERR_DATA</c>, or <c>FILE_CHUNK</c> frame,
    /// enforcing <see cref="MirrorFrameFlags.Encrypted"/>, exact monotonic sequence order, and AES-256-GCM integrity.
    /// </summary>
    public byte[] DecryptFrame(MirrorFrame frame)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ValidateDirectionForDecrypt(frame.Type);

        if (!frame.IsEncrypted)
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.E2eeHandshakeFailed,
                $"Received unencrypted {frame.Type} frame on an E2EE-protected stream.");
        }

        var payloadSpan = frame.Payload.Span;
        if (payloadSpan.Length < MirrorProtocolConstants.E2eeFrameOverheadBytes)
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.E2eeHandshakeFailed,
                $"Encrypted {frame.Type} payload length {payloadSpan.Length} is shorter than minimum {MirrorProtocolConstants.E2eeFrameOverheadBytes}-byte overhead.");
        }

        var useC2A = IsC2AChannel(frame.Type, isEncrypt: false);
        var channelLock = GetChannelLock(frame.Type, useC2A);
        var (key, baseIv) = GetChannelKeyAndIv(useC2A);

        lock (channelLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            var expectedSeq = GetChannelSeq(frame.Type, useC2A);
            var wireSeq = BinaryPrimitives.ReadUInt64BigEndian(payloadSpan[..SeqSizeBytes]);
            if (wireSeq != expectedSeq)
            {
                throw new MirrorProtocolException(
                    MirrorErrorCodes.E2eeHandshakeFailed,
                    $"E2EE sequence mismatch on {frame.Type}: expected {expectedSeq}, received {wireSeq}.");
            }

            Span<byte> nonce = stackalloc byte[NonceSizeBytes];
            BuildNonce(baseIv, frame.Type, wireSeq, nonce);

            Span<byte> aad = stackalloc byte[AadSizeBytes];
            BuildAad(frame.Version, frame.Type, frame.Flags, wireSeq, aad);

            var cipherLen = payloadSpan.Length - SeqSizeBytes - TagSizeBytes;
            var ciphertextSpan = payloadSpan.Slice(SeqSizeBytes, cipherLen);
            var tagSpan = payloadSpan.Slice(SeqSizeBytes + cipherLen, TagSizeBytes);
            var plaintext = cipherLen == 0 ? Array.Empty<byte>() : new byte[cipherLen];

            try
            {
                using var aes = new AesGcm(key, TagSizeBytes);
                aes.Decrypt(nonce, ciphertextSpan, tagSpan, plaintext, aad);
            }
            catch (CryptographicException ex)
            {
                throw new MirrorProtocolException(
                    MirrorErrorCodes.E2eeHandshakeFailed,
                    $"E2EE AES-256-GCM authentication failed on {frame.Type} (seq={wireSeq}).",
                    ex);
            }

            SetChannelSeq(frame.Type, useC2A, expectedSeq + 1);
            return plaintext;
        }
    }

    internal static MirrorE2eeDerivedKeys DeriveKeys(
        string requestId,
        string localPrivateKeyBase64Url,
        string clientPublicKeyBase64Url,
        string agentPublicKeyBase64Url,
        bool localIsClient)
    {
        if (!Ed25519DeviceCrypto.TryBase64UrlDecode(localPrivateKeyBase64Url, out var localPrivBytes) ||
            localPrivBytes.Length != X25519KeySizeBytes)
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.E2eeHandshakeFailed,
                "Invalid local X25519 private key.");
        }

        var remotePubB64 = localIsClient ? agentPublicKeyBase64Url : clientPublicKeyBase64Url;
        if (!Ed25519DeviceCrypto.TryBase64UrlDecode(remotePubB64, out var remotePubBytes) ||
            remotePubBytes.Length != X25519KeySizeBytes)
        {
            CryptographicOperations.ZeroMemory(localPrivBytes);
            throw new MirrorProtocolException(
                MirrorErrorCodes.E2eeHandshakeFailed,
                "Invalid remote X25519 ephemeral public key.");
        }

        byte[] sharedSecret;
        try
        {
            sharedSecret = ComputeSharedSecret(localPrivBytes, remotePubBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(localPrivBytes);
        }

        var salt = ComputeSalt(requestId, clientPublicKeyBase64Url, agentPublicKeyBase64Url);
        var c2aMaterial = HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret, AesKeySizeBytes + NonceSizeBytes, salt, InfoC2ABytes);
        var a2cMaterial = HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret, AesKeySizeBytes + NonceSizeBytes, salt, InfoA2CBytes);

        var c2aKey = c2aMaterial[..AesKeySizeBytes];
        var c2aBaseIv = c2aMaterial[AesKeySizeBytes..];
        var a2cKey = a2cMaterial[..AesKeySizeBytes];
        var a2cBaseIv = a2cMaterial[AesKeySizeBytes..];

        CryptographicOperations.ZeroMemory(c2aMaterial);
        CryptographicOperations.ZeroMemory(a2cMaterial);

        return new MirrorE2eeDerivedKeys(sharedSecret, salt, c2aKey, c2aBaseIv, a2cKey, a2cBaseIv);
    }

    internal static byte[] ComputeSharedSecret(ReadOnlySpan<byte> localPrivateKey32, ReadOnlySpan<byte> remotePublicKey32)
    {
        if (localPrivateKey32.Length != X25519KeySizeBytes || remotePublicKey32.Length != X25519KeySizeBytes)
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.E2eeHandshakeFailed,
                "X25519 keys must be exactly 32 bytes.");
        }

        var privCopy = localPrivateKey32.ToArray();
        try
        {
            var privParams = new X25519PrivateKeyParameters(privCopy, 0);
            var pubParams = new X25519PublicKeyParameters(remotePublicKey32.ToArray(), 0);
            var agreement = new X25519Agreement();
            agreement.Init(privParams);

            var shared = new byte[agreement.AgreementSize];
            agreement.CalculateAgreement(pubParams, shared, 0);

            if (CryptographicOperations.FixedTimeEquals(shared, Zero32))
            {
                CryptographicOperations.ZeroMemory(shared);
                throw new MirrorProtocolException(
                    MirrorErrorCodes.E2eeHandshakeFailed,
                    "X25519 key agreement produced a low-order all-zero shared secret.");
            }

            return shared;
        }
        catch (MirrorProtocolException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.E2eeHandshakeFailed,
                $"X25519 key agreement failed: {ex.Message}",
                ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privCopy);
        }
    }

    internal static byte[] ComputeSalt(string requestId, string clientPublicKeyBase64Url, string agentPublicKeyBase64Url)
    {
        var input = string.Join(
            '\n',
            MirrorProtocolConstants.E2eeSaltPrefix,
            requestId,
            clientPublicKeyBase64Url,
            agentPublicKeyBase64Url);
        return SHA256.HashData(Encoding.UTF8.GetBytes(input));
    }

    internal static void BuildNonce(
        ReadOnlySpan<byte> baseIv12,
        MirrorFrameType frameType,
        ulong seq,
        Span<byte> destination12)
    {
        baseIv12.CopyTo(destination12);
        destination12[0] ^= (byte)frameType;

        Span<byte> seqBytes = stackalloc byte[SeqSizeBytes];
        BinaryPrimitives.WriteUInt64BigEndian(seqBytes, seq);
        for (var i = 0; i < SeqSizeBytes; i++)
        {
            destination12[4 + i] ^= seqBytes[i];
        }
    }

    internal static void BuildAad(
        byte version,
        MirrorFrameType frameType,
        MirrorFrameFlags flags,
        ulong seq,
        Span<byte> destination35)
    {
        AadPrefixBytes.CopyTo(destination35);
        destination35[23] = version;
        destination35[24] = (byte)frameType;
        BinaryPrimitives.WriteUInt16BigEndian(destination35.Slice(25, 2), (ushort)flags);
        BinaryPrimitives.WriteUInt64BigEndian(destination35.Slice(27, 8), seq);
    }

    private static void ValidateHandshakePayload(E2eeHandshakePayload? payload, string peerRole)
    {
        if (payload is null)
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.E2eeHandshakeFailed,
                $"Missing E2EE handshake payload from {peerRole}.");
        }

        if (!string.Equals(payload.Algorithm, MirrorProtocolConstants.E2eeAlgorithmX25519Aes256Gcm, StringComparison.Ordinal))
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.E2eeHandshakeFailed,
                $"Unsupported E2EE algorithm '{payload.Algorithm}' from {peerRole}; expected '{MirrorProtocolConstants.E2eeAlgorithmX25519Aes256Gcm}'.");
        }

        if (!Ed25519DeviceCrypto.TryBase64UrlDecode(payload.EphemeralPublicKey, out var rawPub) ||
            rawPub.Length != X25519KeySizeBytes)
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.E2eeHandshakeFailed,
                $"Invalid X25519 ephemeralPublicKey from {peerRole}.");
        }
    }

    private void ValidateDirectionForEncrypt(MirrorFrameType frameType)
    {
        if (_isClient)
        {
            if (frameType is not (MirrorFrameType.StdinData or MirrorFrameType.FileChunk))
            {
                throw new MirrorProtocolException(
                    MirrorErrorCodes.E2eeHandshakeFailed,
                    $"Client E2EE session can only encrypt STDIN_DATA or FILE_CHUNK, not {frameType}.");
            }
        }
        else if (frameType is not (MirrorFrameType.StdoutData or MirrorFrameType.StderrData or MirrorFrameType.FileChunk))
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.E2eeHandshakeFailed,
                $"Agent E2EE session can only encrypt STDOUT_DATA, STDERR_DATA, or FILE_CHUNK, not {frameType}.");
        }
    }

    private void ValidateDirectionForDecrypt(MirrorFrameType frameType)
    {
        if (_isClient)
        {
            if (frameType is not (MirrorFrameType.StdoutData or MirrorFrameType.StderrData or MirrorFrameType.FileChunk))
            {
                throw new MirrorProtocolException(
                    MirrorErrorCodes.E2eeHandshakeFailed,
                    $"Client E2EE session can only decrypt STDOUT_DATA, STDERR_DATA, or FILE_CHUNK, not {frameType}.");
            }
        }
        else if (frameType is not (MirrorFrameType.StdinData or MirrorFrameType.FileChunk))
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.E2eeHandshakeFailed,
                $"Agent E2EE session can only decrypt STDIN_DATA or FILE_CHUNK, not {frameType}.");
        }
    }

    private bool IsC2AChannel(MirrorFrameType frameType, bool isEncrypt) => frameType switch
    {
        MirrorFrameType.StdinData => true,
        MirrorFrameType.StdoutData or MirrorFrameType.StderrData => false,
        MirrorFrameType.FileChunk => _isClient ? isEncrypt : !isEncrypt,
        _ => throw new MirrorProtocolException(MirrorErrorCodes.E2eeHandshakeFailed, $"Unsupported E2EE frame type {frameType}."),
    };

    private object GetChannelLock(MirrorFrameType frameType, bool useC2A) => frameType switch
    {
        MirrorFrameType.StdinData => _stdinLock,
        MirrorFrameType.StdoutData => _stdoutLock,
        MirrorFrameType.StderrData => _stderrLock,
        MirrorFrameType.FileChunk => useC2A ? _fileChunkC2ALock : _fileChunkA2CLock,
        _ => throw new MirrorProtocolException(MirrorErrorCodes.E2eeHandshakeFailed, $"Unsupported E2EE frame type {frameType}."),
    };

    private (byte[] Key, byte[] BaseIv) GetChannelKeyAndIv(bool useC2A) =>
        useC2A ? (_c2aKey, _c2aBaseIv) : (_a2cKey, _a2cBaseIv);

    private ulong GetChannelSeq(MirrorFrameType frameType, bool useC2A) => frameType switch
    {
        MirrorFrameType.StdinData => _stdinSeq,
        MirrorFrameType.StdoutData => _stdoutSeq,
        MirrorFrameType.StderrData => _stderrSeq,
        MirrorFrameType.FileChunk => useC2A ? _fileChunkC2ASeq : _fileChunkA2CSeq,
        _ => throw new MirrorProtocolException(MirrorErrorCodes.E2eeHandshakeFailed, $"Unsupported E2EE frame type {frameType}."),
    };

    private void SetChannelSeq(MirrorFrameType frameType, bool useC2A, ulong nextSeq)
    {
        switch (frameType)
        {
            case MirrorFrameType.StdinData:
                _stdinSeq = nextSeq;
                break;
            case MirrorFrameType.StdoutData:
                _stdoutSeq = nextSeq;
                break;
            case MirrorFrameType.StderrData:
                _stderrSeq = nextSeq;
                break;
            case MirrorFrameType.FileChunk:
                if (useC2A)
                {
                    _fileChunkC2ASeq = nextSeq;
                }
                else
                {
                    _fileChunkA2CSeq = nextSeq;
                }

                break;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CryptographicOperations.ZeroMemory(_c2aKey);
        CryptographicOperations.ZeroMemory(_c2aBaseIv);
        CryptographicOperations.ZeroMemory(_a2cKey);
        CryptographicOperations.ZeroMemory(_a2cBaseIv);
    }
}
