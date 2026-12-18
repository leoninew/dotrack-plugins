using System.Text;
using System.Text.RegularExpressions;

namespace Dotrack.Plugin.Mirror.Transfer;

/// <summary>
/// Simple cross-platform glob matcher for <c>--exclude</c> patterns during recursive directory transfers.
/// Supports <c>*</c>, <c>?</c>, <c>**</c>, directory-only trailing <c>/</c>, and bare name/extension
/// patterns (for example <c>.git</c>, <c>node_modules/**</c>, <c>*.tmp</c>) against POSIX relative paths.
/// </summary>
public sealed class TransferGlobMatcher
{
    private readonly List<CompiledPattern> _patterns;

    /// <summary>
    /// Initializes a new instance of the <see cref="TransferGlobMatcher"/> class.
    /// </summary>
    public TransferGlobMatcher(IEnumerable<string>? patterns, bool? ignoreCase = null)
    {
        var caseInsensitive = ignoreCase ?? OperatingSystem.IsWindows();
        var options = RegexOptions.Compiled | RegexOptions.CultureInvariant |
                      (caseInsensitive ? RegexOptions.IgnoreCase : RegexOptions.None);

        _patterns = [];
        if (patterns is null)
        {
            return;
        }

        foreach (var raw in patterns)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var normalized = NormalizePattern(raw, out var directoryOnly, out var matchWholeSubtree);
            if (string.IsNullOrEmpty(normalized))
            {
                continue;
            }

            var hasSlash = normalized.Contains('/', StringComparison.Ordinal);
            var coreRegex = GlobToRegexFragment(normalized);

            Regex fullMatch;
            Regex? subtreeDirMatch = null;

            if (!hasSlash)
            {
                // Bare pattern (e.g. ".git", "*.tmp", "build/") matches any segment or anything under a matched segment.
                fullMatch = new Regex($"^(?:.*/)?{coreRegex}(?:/.*)?$", options);
            }
            else
            {
                // Anchored path pattern (e.g. "node_modules/**", "src/**/*.log").
                // When a pattern ends with "/**", also treat the parent directory itself as excluded so we don't emit empty dirs.
                fullMatch = new Regex($"^{coreRegex}(?:/.*)?$", options);
                if (matchWholeSubtree && normalized.EndsWith("/**", StringComparison.Ordinal))
                {
                    var prefix = normalized[..^3];
                    if (!string.IsNullOrEmpty(prefix))
                    {
                        var prefixRegex = GlobToRegexFragment(prefix);
                        subtreeDirMatch = new Regex($"^{prefixRegex}$", options);
                    }
                }
            }

            _patterns.Add(new CompiledPattern(fullMatch, subtreeDirMatch, directoryOnly, !hasSlash));
        }
    }

    /// <summary>Gets whether any active exclude pattern is configured.</summary>
    public bool HasPatterns => _patterns.Count > 0;

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="relativePath"/> should be excluded.
    /// </summary>
    public bool IsExcluded(string relativePath, bool isDirectory)
    {
        if (_patterns.Count == 0 || string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }

        var posix = NormalizeRelativePath(relativePath);
        if (string.IsNullOrEmpty(posix))
        {
            return false;
        }

        foreach (var pattern in _patterns)
        {
            if (pattern.DirectoryOnly)
            {
                // Directory-only pattern like "build/" matches directory "build" or any descendant "build/...".
                if (isDirectory && pattern.FullMatch.IsMatch(posix))
                {
                    return true;
                }

                // For a file, check whether any ancestor directory matches.
                var lastSlash = posix.LastIndexOf('/');
                if (lastSlash > 0 && pattern.FullMatch.IsMatch(posix[..lastSlash]))
                {
                    return true;
                }

                continue;
            }

            if (pattern.FullMatch.IsMatch(posix))
            {
                return true;
            }

            if (isDirectory && pattern.SubtreeDirMatch is not null && pattern.SubtreeDirMatch.IsMatch(posix))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Normalizes a relative path to POSIX <c>'/'</c> separators with no leading or trailing slashes.</summary>
    public static string NormalizeRelativePath(string relativePath)
    {
        var posix = relativePath.Trim().Replace('\\', '/');
        while (posix.StartsWith("./", StringComparison.Ordinal))
        {
            posix = posix[2..];
        }

        return posix.Trim('/');
    }

    private static string NormalizePattern(string raw, out bool directoryOnly, out bool matchWholeSubtree)
    {
        var p = raw.Trim().Replace('\\', '/');
        while (p.StartsWith("./", StringComparison.Ordinal))
        {
            p = p[2..];
        }

        p = p.TrimStart('/');
        directoryOnly = p.EndsWith('/');
        p = p.TrimEnd('/');
        matchWholeSubtree = p.EndsWith("/**", StringComparison.Ordinal);
        return p;
    }

    private static string GlobToRegexFragment(string glob)
    {
        var sb = new StringBuilder(glob.Length * 2);
        var i = 0;
        while (i < glob.Length)
        {
            var c = glob[i];
            if (c == '*')
            {
                if (i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    if (i + 2 < glob.Length && glob[i + 2] == '/')
                    {
                        sb.Append("(?:.*/)?");
                        i += 3;
                        continue;
                    }

                    sb.Append(".*");
                    i += 2;
                    continue;
                }

                sb.Append("[^/]*");
                i++;
                continue;
            }

            if (c == '?')
            {
                sb.Append("[^/]");
                i++;
                continue;
            }

            sb.Append(Regex.Escape(c.ToString()));
            i++;
        }

        return sb.ToString();
    }

    private sealed record CompiledPattern(
        Regex FullMatch,
        Regex? SubtreeDirMatch,
        bool DirectoryOnly,
        bool IsBarePattern);
}
