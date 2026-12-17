using System.Text.RegularExpressions;
using DotRack.Abstractions.Commands;

namespace DotRack.Plugin.Mirror.Protocol;

/// <summary>
/// Validates <c>clientDeviceId</c> identifiers against the Stage 2 <c>mirror-v1</c> contract.
/// </summary>
public static partial class ClientDeviceIdValidator
{
    [GeneratedRegex(MirrorProtocolConstants.ClientDeviceIdPattern, RegexOptions.CultureInvariant)]
    private static partial Regex ClientDeviceIdRegex();

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="clientDeviceId"/> matches
    /// <see cref="MirrorProtocolConstants.ClientDeviceIdPattern"/>.
    /// </summary>
    public static bool IsValid(string? clientDeviceId)
    {
        return !string.IsNullOrEmpty(clientDeviceId) && ClientDeviceIdRegex().IsMatch(clientDeviceId);
    }

    /// <summary>
    /// Validates <paramref name="clientDeviceId"/> and throws <see cref="CommandUsageException"/> when invalid.
    /// </summary>
    public static string ValidateOrThrow(
        string? clientDeviceId,
        string? commandName = null,
        string? memberName = null)
    {
        if (string.IsNullOrWhiteSpace(clientDeviceId))
        {
            throw new CommandUsageException(
                "Client device ID is required and must match pattern '^[A-Za-z0-9][A-Za-z0-9._-]{3,63}$'.",
                commandName,
                memberName);
        }

        var trimmed = clientDeviceId.Trim();
        if (!IsValid(trimmed))
        {
            throw new CommandUsageException(
                $"Invalid client device ID '{clientDeviceId}'. Must be 4-64 characters, start with a letter or digit, and contain only letters, digits, '.', '_', or '-'.",
                commandName,
                memberName);
        }

        return trimmed;
    }
}
