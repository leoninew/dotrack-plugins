using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace Dotrack.Plugin.Mirror.Templates;

/// <summary>
/// Target newline convention enforced by <see cref="EmbeddedTemplateRenderer.Render"/>
/// independent of the repository checkout's line endings.
/// </summary>
internal enum TemplateLineEnding
{
    /// <summary>Windows CRLF (<c>\r\n</c>).</summary>
    CrLf,

    /// <summary>POSIX LF (<c>\n</c>).</summary>
    Lf,
}

/// <summary>
/// Loads embedded script/XML template files from assembly manifest resources and renders them
/// with single-pass placeholder substitution, fail-fast missing-token checks, and deterministic
/// CRLF/LF line-ending normalization.
/// </summary>
internal static partial class EmbeddedTemplateRenderer
{
    private const string ResourcePrefix = "Dotrack.Plugin.Mirror.";
    private static readonly Assembly ResourceAssembly = typeof(EmbeddedTemplateRenderer).Assembly;
    private static readonly ConcurrentDictionary<string, string> RawCache = new(StringComparer.Ordinal);
    private static readonly Regex PlaceholderPattern = CreatePlaceholderRegex();

    /// <summary>
    /// Loads the raw UTF-8 text (stripping any optional BOM) of an embedded template resource
    /// identified by its project-relative path (e.g. <c>"Update/Templates/windows-self-update.ps1"</c>).
    /// </summary>
    public static string LoadRaw(string relativeResourcePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativeResourcePath);
        var resourceName = BuildManifestResourceName(relativeResourcePath);

        return RawCache.GetOrAdd(resourceName, static name =>
        {
            using var stream = ResourceAssembly.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"Embedded template resource '{name}' was not found.");

            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var text = reader.ReadToEnd();
            return text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
        });
    }

    /// <summary>
    /// Renders an embedded template using single-pass <c>{{TOKEN}}</c> replacement (preventing double expansion),
    /// throwing <see cref="InvalidOperationException"/> if any placeholder is missing from <paramref name="tokens"/>,
    /// and enforcing <paramref name="lineEnding"/>.
    /// </summary>
    public static string Render(
        string relativeResourcePath,
        IReadOnlyDictionary<string, string> tokens,
        TemplateLineEnding lineEnding)
    {
        ArgumentNullException.ThrowIfNull(tokens);

        var raw = LoadRaw(relativeResourcePath);
        var normalized = NormalizeToLf(raw);

        var rendered = PlaceholderPattern.Replace(normalized, match =>
        {
            var key = match.Groups["key"].Value;
            if (!tokens.TryGetValue(key, out var value))
            {
                throw new InvalidOperationException(
                    $"Missing required template token '{{{{{key}}}}}' while rendering '{relativeResourcePath}'.");
            }

            return value;
        });

        var finalLf = NormalizeToLf(rendered);
        return lineEnding == TemplateLineEnding.CrLf
            ? finalLf.Replace("\n", "\r\n", StringComparison.Ordinal)
            : finalLf;
    }

    /// <summary>
    /// Lists all embedded manifest resource names located under a <c>Templates</c> directory.
    /// </summary>
    public static IReadOnlyList<string> ListEmbeddedTemplates() =>
        ResourceAssembly.GetManifestResourceNames()
            .Where(static name => name.Contains(".Templates.", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToArray();

    internal static string BuildManifestResourceName(string relativeResourcePath)
    {
        var normalized = relativeResourcePath
            .Trim()
            .Replace('/', '.')
            .Replace('\\', '.')
            .TrimStart('.');

        return ResourcePrefix + normalized;
    }

    private static string NormalizeToLf(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\r", "\n", StringComparison.Ordinal);

    [GeneratedRegex(@"\{\{(?<key>[A-Z0-9_]+)\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex CreatePlaceholderRegex();
}
