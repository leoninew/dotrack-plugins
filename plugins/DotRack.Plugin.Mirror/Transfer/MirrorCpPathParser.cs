using DotRack.Abstractions.Commands;
using DotRack.Plugin.Mirror.Protocol;

namespace DotRack.Plugin.Mirror.Transfer;

/// <summary>
/// Parsed source or destination endpoint for <c>dotrack mirror cp &lt;source&gt; &lt;destination&gt;</c>.
/// </summary>
public sealed record MirrorCpEndpoint(bool IsRemote, string? AgentId, string Path);

/// <summary>
/// Resolved transfer direction, target agent, and local/remote paths for <c>dotrack mirror cp</c>.
/// </summary>
public sealed record MirrorCpResolution(
    string Direction,
    string TargetAgentId,
    string LocalPath,
    string RemotePath);

/// <summary>
/// Parses <c>scp</c>-style <c>&lt;agentId&gt;:&lt;remotePath&gt;</c> endpoints while ensuring
/// Windows drive paths (<c>C:\...</c>, <c>D:/...</c>, <c>E:file.txt</c>) and URI schemes are
/// never misclassified as remote endpoints.
/// </summary>
public static class MirrorCpPathParser
{
    /// <summary>
    /// Parses a single <c>cp</c> argument into a local or remote <see cref="MirrorCpEndpoint"/>.
    /// </summary>
    public static MirrorCpEndpoint ParseEndpoint(string rawEndpoint, string commandName = "mirror cp")
    {
        if (string.IsNullOrWhiteSpace(rawEndpoint))
        {
            throw new CommandUsageException("Copy source and destination paths cannot be empty.", commandName);
        }

        var trimmed = rawEndpoint.Trim();
        var colonIndex = trimmed.IndexOf(':');

        // A single-character prefix before ':' (e.g. C:\foo, D:/bar, E:baz) is always a Windows drive specifier.
        if (colonIndex < 2)
        {
            return new MirrorCpEndpoint(false, null, trimmed);
        }

        var left = trimmed[..colonIndex];
        var right = trimmed[(colonIndex + 1)..];

        // Any path separator before ':' means this is a local path containing a colon in a filename/directory.
        if (left.IndexOfAny(['/', '\\']) >= 0)
        {
            return new MirrorCpEndpoint(false, null, trimmed);
        }

        // URI schemes (http://, https://, file://, etc.) are never remote agent endpoints.
        if (right.StartsWith("//", StringComparison.Ordinal))
        {
            return new MirrorCpEndpoint(false, null, trimmed);
        }

        if (!AgentIdValidator.IsValid(left))
        {
            return new MirrorCpEndpoint(false, null, trimmed);
        }

        if (string.IsNullOrWhiteSpace(right))
        {
            throw new CommandUsageException(
                $"Remote path after '{left}:' cannot be empty.",
                commandName);
        }

        return new MirrorCpEndpoint(true, left, right);
    }

    /// <summary>
    /// Resolves a <c>cp</c> source/destination pair into an upload or download plan and validates
    /// that exactly one side is remote and consistent with any explicit <c>--target</c> option.
    /// </summary>
    public static MirrorCpResolution ResolvePair(
        string source,
        string destination,
        string? explicitTargetOption,
        bool recursive = false,
        string commandName = "mirror cp")
    {
        var src = ParseEndpoint(source, commandName);
        var dst = ParseEndpoint(destination, commandName);

        if (!src.IsRemote && !dst.IsRemote)
        {
            throw new CommandUsageException(
                "At least one of <source> or <destination> must be a remote '<agentId>:<path>' endpoint.",
                commandName);
        }

        if (src.IsRemote && dst.IsRemote)
        {
            throw new CommandUsageException(
                "Remote-to-remote copy is not supported; one endpoint must be a local path.",
                commandName);
        }

        var remoteAgentId = src.IsRemote ? src.AgentId! : dst.AgentId!;
        if (!string.IsNullOrWhiteSpace(explicitTargetOption) &&
            !string.Equals(explicitTargetOption.Trim(), remoteAgentId, StringComparison.Ordinal))
        {
            throw new CommandUsageException(
                $"Target option '--target {explicitTargetOption.Trim()}' conflicts with remote endpoint agent '{remoteAgentId}'.",
                commandName,
                "--target");
        }

        if (!src.IsRemote && dst.IsRemote)
        {
            // Upload: local -> agent:remote
            var localPath = src.Path;
            var remotePath = dst.Path;
            if (remotePath.EndsWith('/') || remotePath.EndsWith('\\'))
            {
                var leafName = Path.GetFileName(localPath.TrimEnd('/', '\\'));
                if (!string.IsNullOrEmpty(leafName))
                {
                    remotePath += leafName;
                }
            }

            return new MirrorCpResolution(
                MirrorProtocolConstants.FileDirectionUpload,
                remoteAgentId,
                localPath,
                remotePath);
        }
        else
        {
            // Download: agent:remote -> local
            var remotePath = src.Path;
            var remoteLeaf = FileTransferHelpers.ExtractRemoteFileName(remotePath);
            var localPath = dst.Path;

            if (string.Equals(localPath, ".", StringComparison.Ordinal) ||
                string.Equals(localPath, "..", StringComparison.Ordinal) ||
                localPath.EndsWith('/') ||
                localPath.EndsWith('\\') ||
                (!recursive && Directory.Exists(localPath)))
            {
                if (!string.IsNullOrWhiteSpace(remoteLeaf))
                {
                    localPath = Path.Combine(localPath, remoteLeaf);
                }
            }

            return new MirrorCpResolution(
                MirrorProtocolConstants.FileDirectionDownload,
                remoteAgentId,
                localPath,
                remotePath);
        }
    }
}
