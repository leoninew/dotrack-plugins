using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using DotRack.Plugin.Mirror.Configuration;
using DotRack.Plugin.Mirror.Protocol;

namespace DotRack.Plugin.Mirror.Relay;

/// <summary>
/// Exception raised when an HTTP management request to <c>mirror-relay</c> fails.
/// </summary>
public sealed class RelayRequestException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="RelayRequestException"/> class.
    /// </summary>
    public RelayRequestException(
        string errorCode,
        string message,
        HttpStatusCode? statusCode = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);
        ErrorCode = errorCode;
        StatusCode = statusCode;
    }

    /// <summary>Gets the canonical <c>mirror-v1</c> error code.</summary>
    public string ErrorCode { get; }

    /// <summary>Gets the HTTP status code returned by the relay, if a response was received.</summary>
    public HttpStatusCode? StatusCode { get; }
}

/// <summary>
/// HTTP client for querying <c>mirror-relay</c> health and online agents endpoints.
/// </summary>
public interface IRelayHttpClient
{
    /// <summary>Calls <c>GET /healthz</c> on the specified relay base URI.</summary>
    Task<RelayHealthResponse> GetHealthAsync(
        Uri relayBaseUri,
        CancellationToken cancellationToken = default);

    /// <summary>Calls <c>GET /v1/agents</c> with optional Bearer authentication.</summary>
    Task<RelayAgentsResponse> GetAgentsAsync(
        Uri relayBaseUri,
        string? bearerToken,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default implementation of <see cref="IRelayHttpClient"/>.
/// </summary>
public sealed class RelayHttpClient : IRelayHttpClient
{
    private readonly HttpClient _httpClient;

    /// <summary>
    /// Initializes a new instance of the <see cref="RelayHttpClient"/> class.
    /// </summary>
    public RelayHttpClient(HttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
    }

    /// <inheritdoc />
    public async Task<RelayHealthResponse> GetHealthAsync(
        Uri relayBaseUri,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relayBaseUri);

        var endpoint = MirrorRelayEndpoint.BuildHttpUri(relayBaseUri, "/healthz");
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        return await SendAndDeserializeAsync<RelayHealthResponse>(request, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<RelayAgentsResponse> GetAgentsAsync(
        Uri relayBaseUri,
        string? bearerToken,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relayBaseUri);

        var endpoint = MirrorRelayEndpoint.BuildHttpUri(relayBaseUri, "/v1/agents");
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        if (!string.IsNullOrEmpty(bearerToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }

        return await SendAndDeserializeAsync<RelayAgentsResponse>(request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<T> SendAndDeserializeAsync<T>(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var parsedError = TryParseError(body);
                var errorCode = !string.IsNullOrWhiteSpace(parsedError?.Code)
                    ? parsedError.Code
                    : response.StatusCode == HttpStatusCode.Unauthorized
                        ? MirrorErrorCodes.Unauthorized
                        : MirrorErrorCodes.InternalError;

                var message = !string.IsNullOrWhiteSpace(parsedError?.Message)
                    ? parsedError.Message
                    : $"Relay returned HTTP {(int)response.StatusCode} {response.ReasonPhrase}.";

                throw new RelayRequestException(errorCode, message, response.StatusCode);
            }

            try
            {
                var payload = JsonSerializer.Deserialize<T>(body, MirrorFrameCodec.JsonOptions);
                if (payload is null)
                {
                    throw new RelayRequestException(
                        MirrorErrorCodes.InternalError,
                        $"Relay response from '{request.RequestUri}' was empty or null.",
                        response.StatusCode);
                }

                return payload;
            }
            catch (JsonException ex)
            {
                throw new RelayRequestException(
                    MirrorErrorCodes.InternalError,
                    $"Relay returned invalid JSON from '{request.RequestUri}': {ex.Message}",
                    response.StatusCode,
                    ex);
            }
        }
        catch (RelayRequestException)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            throw new RelayRequestException(
                MirrorErrorCodes.RelayUnreachable,
                $"Failed to connect to relay at '{request.RequestUri}': {ex.Message}",
                innerException: ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RelayRequestException(
                MirrorErrorCodes.RelayUnreachable,
                $"Timed out waiting for relay response from '{request.RequestUri}'.",
                innerException: ex);
        }
    }

    private static RelayHttpErrorResponse? TryParseError(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<RelayHttpErrorResponse>(body, MirrorFrameCodec.JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
