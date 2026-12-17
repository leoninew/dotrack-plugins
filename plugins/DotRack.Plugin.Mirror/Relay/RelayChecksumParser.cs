using System.Security.Cryptography;

namespace DotRack.Plugin.Mirror.Relay;

/// <summary>
/// Parses standard <c>sha256sum</c> checksum manifests (<c>checksums.txt</c>) and verifies downloaded files.
/// </summary>
public static class RelayChecksumParser
{
    /// <summary>
    /// Parses a <c>checksums.txt</c> document into a case-sensitive filename-to-lowercase-SHA256 dictionary.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ParseManifest(string manifestContent)
    {
        ArgumentNullException.ThrowIfNull(manifestContent);

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        using var reader = new StringReader(manifestContent);
        string? line;
        var lineNumber = 0;

        while ((line = reader.ReadLine()) is not null)
        {
            lineNumber++;
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            var separatorIndex = trimmed.IndexOfAny([' ', '\t']);
            if (separatorIndex != 64)
            {
                throw new RelayDownloadException(
                    "invalid_checksum_manifest",
                    $"Invalid checksum line {lineNumber}: expected 64-character SHA-256 hex digest followed by filename.");
            }

            var hex = trimmed[..64];
            if (!IsValidSha256Hex(hex))
            {
                throw new RelayDownloadException(
                    "invalid_checksum_manifest",
                    $"Invalid SHA-256 hex digest on checksum line {lineNumber}.");
            }

            var filePart = trimmed[64..].TrimStart(' ', '\t');
            if (filePart.StartsWith('*'))
            {
                filePart = filePart[1..];
            }

            if (filePart.StartsWith("./", StringComparison.Ordinal))
            {
                filePart = filePart[2..];
            }

            if (string.IsNullOrWhiteSpace(filePart))
            {
                throw new RelayDownloadException(
                    "invalid_checksum_manifest",
                    $"Missing filename on checksum line {lineNumber}.");
            }

            result[filePart] = hex.ToLowerInvariant();
        }

        return result;
    }

    /// <summary>
    /// Computes the lowercase SHA-256 hex digest of a file on disk.
    /// </summary>
    public static async Task<string> ComputeFileSha256HexAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            useAsync: true);

        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// Compares two 64-character hex SHA-256 digests in constant time.
    /// </summary>
    public static bool FixedTimeEqualsHex(string expectedHex, string actualHex)
    {
        if (!IsValidSha256Hex(expectedHex) || !IsValidSha256Hex(actualHex))
        {
            return false;
        }

        var expectedBytes = Convert.FromHexString(expectedHex);
        var actualBytes = Convert.FromHexString(actualHex);
        return CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }

    private static bool IsValidSha256Hex(string value)
    {
        if (value.Length != 64)
        {
            return false;
        }

        foreach (var ch in value)
        {
            var isHex = (ch >= '0' && ch <= '9') ||
                        (ch >= 'a' && ch <= 'f') ||
                        (ch >= 'A' && ch <= 'F');
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }
}
