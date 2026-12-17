using System.Text.RegularExpressions;
using DotRack.Abstractions.Commands;

namespace DotRack.Plugin.Mirror.Protocol;

/// <summary>
/// Validates <c>agentId</c> identifiers against the <c>mirror-v1</c> contract.
/// </summary>
public static partial class AgentIdValidator
{
    [GeneratedRegex(MirrorProtocolConstants.AgentIdPattern, RegexOptions.CultureInvariant)]
    private static partial Regex AgentIdRegex();

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="agentId"/> matches <see cref="MirrorProtocolConstants.AgentIdPattern"/>.
    /// </summary>
    public static bool IsValid(string? agentId)
    {
        return !string.IsNullOrEmpty(agentId) && AgentIdRegex().IsMatch(agentId);
    }

    /// <summary>
    /// Validates <paramref name="agentId"/> and throws <see cref="CommandUsageException"/> when invalid.
    /// </summary>
    public static string ValidateOrThrow(
        string? agentId,
        string? commandName = null,
        string? memberName = null)
    {
        if (string.IsNullOrWhiteSpace(agentId))
        {
            throw new CommandUsageException(
                "Agent ID is required and must match pattern '^[A-Za-z0-9][A-Za-z0-9._-]{1,63}$'.",
                commandName,
                memberName);
        }

        var trimmed = agentId.Trim();
        if (!IsValid(trimmed))
        {
            throw new CommandUsageException(
                $"Invalid agent ID '{agentId}'. Must be 2-64 characters, start with a letter or digit, and contain only letters, digits, '.', '_', or '-'.",
                commandName,
                memberName);
        }

        return trimmed;
    }
}
