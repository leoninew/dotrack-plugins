using Dotrack.Abstractions.Commands;

namespace Dotrack.Plugin.Mirror.Configuration;

/// <summary>
/// Normalizes and constructs HTTP and WebSocket URIs for a configured <c>mirror-relay</c> endpoint.
/// </summary>
public static class MirrorRelayEndpoint
{
    /// <summary>
    /// Resolves the relay base URL from an explicit CLI option or configured settings, validating scheme and syntax.
    /// </summary>
    public static Uri ResolveBaseUri(
        string? cliOverride,
        MirrorSettings settings,
        string? commandName = null)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var raw = !string.IsNullOrWhiteSpace(cliOverride)
            ? cliOverride.Trim()
            : settings.RelayUrl;

        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new CommandUsageException(
                $"Relay URL is required. Pass --relay <URL>, configure '{MirrorConfigurationKeys.RelayUrl}' (e.g. `dotrack config set {MirrorConfigurationKeys.RelayUrl} <URL> --base`), or set {MirrorSettings.GetEnvironmentVariableName(MirrorConfigurationKeys.RelayUrl)}.",
                commandName,
                "--relay");
        }

        return ParseBaseUri(raw, commandName);
    }

    /// <summary>
    /// Validates and parses a relay base URL (<c>http</c>, <c>https</c>, <c>ws</c>, or <c>wss</c>).
    /// </summary>
    public static Uri ParseBaseUri(string rawUrl, string? commandName = null)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) || !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
        {
            throw new CommandUsageException(
                $"Invalid relay URL '{rawUrl}'. Expected an absolute http(s):// or ws(s):// URL.",
                commandName,
                "--relay");
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        if (scheme is not ("http" or "https" or "ws" or "wss"))
        {
            throw new CommandUsageException(
                $"Unsupported relay URL scheme '{uri.Scheme}'. Expected http, https, ws, or wss.",
                commandName,
                "--relay");
        }

        return uri;
    }

    /// <summary>
    /// Builds an HTTP(S) URI targeting <paramref name="relativePath"/> and optional <paramref name="query"/>
    /// under <paramref name="relayBaseUri"/>, preserving any reverse-proxy subpath prefix.
    /// </summary>
    public static Uri BuildHttpUri(Uri relayBaseUri, string relativePath, string? query = null)
    {
        ArgumentNullException.ThrowIfNull(relayBaseUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);

        var httpScheme = relayBaseUri.Scheme.ToLowerInvariant() switch
        {
            "https" or "wss" => "https",
            "http" or "ws" => "http",
            _ => throw new CommandUsageException($"Unsupported relay URL scheme '{relayBaseUri.Scheme}'."),
        };

        return BuildSubpathUri(relayBaseUri, httpScheme, relativePath, query);
    }

    /// <summary>
    /// Builds a WebSocket (WS/WSS) URI targeting <paramref name="relativePath"/> and optional <paramref name="query"/>
    /// under <paramref name="relayBaseUri"/>, preserving any reverse-proxy subpath prefix.
    /// </summary>
    public static Uri BuildWebSocketUri(Uri relayBaseUri, string relativePath, string? query = null)
    {
        ArgumentNullException.ThrowIfNull(relayBaseUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);

        var wsScheme = relayBaseUri.Scheme.ToLowerInvariant() switch
        {
            "https" or "wss" => "wss",
            "http" or "ws" => "ws",
            _ => throw new CommandUsageException($"Unsupported relay URL scheme '{relayBaseUri.Scheme}'."),
        };

        return BuildSubpathUri(relayBaseUri, wsScheme, relativePath, query);
    }

    private static Uri BuildSubpathUri(Uri baseUri, string targetScheme, string relativePath, string? query)
    {
        var basePath = baseUri.AbsolutePath.TrimEnd('/');
        var subPath = relativePath.TrimStart('/');
        var combinedPath = string.IsNullOrEmpty(basePath)
            ? "/" + subPath
            : $"{basePath}/{subPath}";

        var builder = new UriBuilder(baseUri)
        {
            Scheme = targetScheme,
            Path = combinedPath,
            Query = query ?? string.Empty,
            Fragment = string.Empty,
        };

        // Avoid emitting default ports (:80 / :443) when the source URI used the default port.
        if (baseUri.IsDefaultPort)
        {
            builder.Port = -1;
        }

        return builder.Uri;
    }
}
