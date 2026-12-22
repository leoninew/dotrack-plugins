using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Security;

namespace Dotrack.Plugin.Mirror.Relay;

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

    /// <summary>Calls <c>GET /v1/agents</c> with optional Bearer token or Ed25519 device signature and tag filter.</summary>
    Task<RelayAgentsResponse> GetAgentsAsync(
        Uri relayBaseUri,
        string? bearerToken,
        string? tag = null,
        RelayApiDeviceAuth? deviceAuth = null,
        CancellationToken cancellationToken = default);

    /// <summary>Calls <c>GET /v1/agents/{agentId}</c> with optional Bearer token or Ed25519 device signature.</summary>
    Task<RelayAgentDetailResponse> GetAgentAsync(
        Uri relayBaseUri,
        string agentId,
        string? bearerToken,
        RelayApiDeviceAuth? deviceAuth = null,
        CancellationToken cancellationToken = default);

    /// <summary>Calls <c>POST /v1/jobs</c> to perform a background job control action.</summary>
    Task<JobControlResultPayload> SendJobControlAsync(
        Uri relayBaseUri,
        JobControlHttpRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Calls <c>POST /v1/pairings</c> to initiate a short-code device pairing request.</summary>
    Task<CreatePairingResponse> CreatePairingAsync(
        Uri relayBaseUri,
        CreatePairingRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Calls <c>GET /v1/pairings/{requestId}</c> with <c>X-Mirror-Claim-Secret</c> authentication.</summary>
    Task<PairingStatusResponse> GetPairingStatusAsync(
        Uri relayBaseUri,
        string requestId,
        string claimSecret,
        CancellationToken cancellationToken = default);

    /// <summary>Calls <c>POST /v1/auth/challenge</c> to request a single-use Ed25519 challenge from the target agent.</summary>
    Task<DeviceAuthChallengeResponse> RequestDeviceAuthChallengeAsync(
        Uri relayBaseUri,
        DeviceAuthChallengeRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Calls <c>POST /v1/auth/exchange</c> to trade a signed challenge for a short-lived device token.</summary>
    Task<DeviceAuthExchangeResponse> ExchangeDeviceAuthAsync(
        Uri relayBaseUri,
        DeviceAuthExchangeRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Calls <c>POST /v1/auth/revoke</c> to notify the target agent to revoke this client's grant.</summary>
    Task<DeviceSelfRevokeResponse> RevokeSelfAsync(
        Uri relayBaseUri,
        DeviceSelfRevokeRequest request,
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
        return await SendAndDeserializeAsync<RelayHealthResponse>(
            request,
            cancellationToken,
            notFoundFallbackCode: MirrorErrorCodes.RelayUnreachable,
            serviceUnavailableFallbackCode: MirrorErrorCodes.RelayUnreachable).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<RelayAgentsResponse> GetAgentsAsync(
        Uri relayBaseUri,
        string? bearerToken,
        string? tag = null,
        RelayApiDeviceAuth? deviceAuth = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relayBaseUri);

        const string relativePath = "/v1/agents";
        var query = string.IsNullOrWhiteSpace(tag)
            ? null
            : $"tag={Uri.EscapeDataString(tag.Trim())}";
        var endpoint = MirrorRelayEndpoint.BuildHttpUri(relayBaseUri, relativePath, query);
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        ApplyRelayApiAuth(request, relativePath, bearerToken, deviceAuth);

        return await SendAndDeserializeAsync<RelayAgentsResponse>(
            request,
            cancellationToken,
            notFoundFallbackCode: MirrorErrorCodes.RelayUnreachable,
            serviceUnavailableFallbackCode: MirrorErrorCodes.RelayUnreachable).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<RelayAgentDetailResponse> GetAgentAsync(
        Uri relayBaseUri,
        string agentId,
        string? bearerToken,
        RelayApiDeviceAuth? deviceAuth = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relayBaseUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);

        var relativePath = $"/v1/agents/{Uri.EscapeDataString(agentId.Trim())}";
        var endpoint = MirrorRelayEndpoint.BuildHttpUri(relayBaseUri, relativePath);
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        ApplyRelayApiAuth(request, relativePath, bearerToken, deviceAuth);

        return await SendAndDeserializeAsync<RelayAgentDetailResponse>(
            request,
            cancellationToken,
            notFoundFallbackCode: MirrorErrorCodes.AgentOffline).ConfigureAwait(false);
    }

    private static void ApplyRelayApiAuth(
        HttpRequestMessage request,
        string canonicalPathWithoutQuery,
        string? bearerToken,
        RelayApiDeviceAuth? deviceAuth)
    {
        if (!string.IsNullOrEmpty(bearerToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            return;
        }

        if (deviceAuth is null ||
            string.IsNullOrWhiteSpace(deviceAuth.AgentId) ||
            string.IsNullOrWhiteSpace(deviceAuth.DeviceId) ||
            string.IsNullOrWhiteSpace(deviceAuth.PrivateKeySeed))
        {
            return;
        }

        var timestamp = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var canonical = Ed25519DeviceCrypto.BuildRelayApiMessage(
            request.Method.Method,
            canonicalPathWithoutQuery,
            deviceAuth.AgentId,
            deviceAuth.DeviceId,
            timestamp);
        var signature = Ed25519DeviceCrypto.SignBase64Url(deviceAuth.PrivateKeySeed, canonical);

        request.Headers.TryAddWithoutValidation(MirrorProtocolConstants.RelayApiAgentIdHeader, deviceAuth.AgentId);
        request.Headers.TryAddWithoutValidation(MirrorProtocolConstants.RelayApiDeviceIdHeader, deviceAuth.DeviceId);
        request.Headers.TryAddWithoutValidation(MirrorProtocolConstants.RelayApiTimestampHeader, timestamp);
        request.Headers.TryAddWithoutValidation(MirrorProtocolConstants.RelayApiSignatureHeader, signature);
    }

    /// <inheritdoc />
    public async Task<JobControlResultPayload> SendJobControlAsync(
        Uri relayBaseUri,
        JobControlHttpRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relayBaseUri);
        ArgumentNullException.ThrowIfNull(request);

        var endpoint = MirrorRelayEndpoint.BuildHttpUri(relayBaseUri, "/v1/jobs");
        using var httpRequest = CreateJsonPostRequest(endpoint, request);
        return await SendAndDeserializeAsync<JobControlResultPayload>(
            httpRequest,
            cancellationToken,
            notFoundFallbackCode: MirrorErrorCodes.JobNotFound).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<CreatePairingResponse> CreatePairingAsync(
        Uri relayBaseUri,
        CreatePairingRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relayBaseUri);
        ArgumentNullException.ThrowIfNull(request);

        var endpoint = MirrorRelayEndpoint.BuildHttpUri(relayBaseUri, "/v1/pairings");
        using var httpRequest = CreateJsonPostRequest(endpoint, request);
        return await SendAndDeserializeAsync<CreatePairingResponse>(httpRequest, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<PairingStatusResponse> GetPairingStatusAsync(
        Uri relayBaseUri,
        string requestId,
        string claimSecret,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relayBaseUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ArgumentException.ThrowIfNullOrWhiteSpace(claimSecret);

        var endpoint = MirrorRelayEndpoint.BuildHttpUri(relayBaseUri, $"/v1/pairings/{Uri.EscapeDataString(requestId.Trim())}");
        using var httpRequest = new HttpRequestMessage(HttpMethod.Get, endpoint);
        httpRequest.Headers.TryAddWithoutValidation(MirrorProtocolConstants.ClaimSecretHeader, claimSecret);
        return await SendAndDeserializeAsync<PairingStatusResponse>(
            httpRequest,
            cancellationToken,
            notFoundFallbackCode: MirrorErrorCodes.PairingExpired).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<DeviceAuthChallengeResponse> RequestDeviceAuthChallengeAsync(
        Uri relayBaseUri,
        DeviceAuthChallengeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relayBaseUri);
        ArgumentNullException.ThrowIfNull(request);

        var endpoint = MirrorRelayEndpoint.BuildHttpUri(relayBaseUri, "/v1/auth/challenge");
        using var httpRequest = CreateJsonPostRequest(endpoint, request);
        return await SendAndDeserializeAsync<DeviceAuthChallengeResponse>(httpRequest, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<DeviceAuthExchangeResponse> ExchangeDeviceAuthAsync(
        Uri relayBaseUri,
        DeviceAuthExchangeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relayBaseUri);
        ArgumentNullException.ThrowIfNull(request);

        var endpoint = MirrorRelayEndpoint.BuildHttpUri(relayBaseUri, "/v1/auth/exchange");
        using var httpRequest = CreateJsonPostRequest(endpoint, request);
        return await SendAndDeserializeAsync<DeviceAuthExchangeResponse>(httpRequest, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<DeviceSelfRevokeResponse> RevokeSelfAsync(
        Uri relayBaseUri,
        DeviceSelfRevokeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relayBaseUri);
        ArgumentNullException.ThrowIfNull(request);

        var endpoint = MirrorRelayEndpoint.BuildHttpUri(relayBaseUri, "/v1/auth/revoke");
        using var httpRequest = CreateJsonPostRequest(endpoint, request);
        return await SendAndDeserializeAsync<DeviceSelfRevokeResponse>(
            httpRequest,
            cancellationToken,
            notFoundFallbackCode: MirrorErrorCodes.RelayUnreachable,
            serviceUnavailableFallbackCode: MirrorErrorCodes.AgentOffline).ConfigureAwait(false);
    }

    private static HttpRequestMessage CreateJsonPostRequest<TPayload>(Uri endpoint, TPayload payload)
    {
        var json = JsonSerializer.Serialize(payload, MirrorFrameCodec.JsonOptions);
        return new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
    }

    private async Task<T> SendAndDeserializeAsync<T>(
        HttpRequestMessage request,
        CancellationToken cancellationToken,
        string notFoundFallbackCode = MirrorErrorCodes.RelayUnreachable,
        string serviceUnavailableFallbackCode = MirrorErrorCodes.AgentOffline)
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
                    : MapFallbackStatusErrorCode(response.StatusCode, notFoundFallbackCode, serviceUnavailableFallbackCode);

                var reasonSuffix = string.IsNullOrWhiteSpace(response.ReasonPhrase)
                    ? string.Empty
                    : $" {response.ReasonPhrase.Trim()}";
                var message = !string.IsNullOrWhiteSpace(parsedError?.Message)
                    ? parsedError.Message
                    : $"Relay endpoint '{request.RequestUri}' returned HTTP {(int)response.StatusCode}{reasonSuffix}.";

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
            var detail = ex.InnerException is not null && !string.IsNullOrWhiteSpace(ex.InnerException.Message)
                ? $"{ex.Message} ({ex.InnerException.Message})"
                : ex.Message;
            throw new RelayRequestException(
                MirrorErrorCodes.RelayUnreachable,
                $"Failed to connect to relay at '{request.RequestUri}': {detail}",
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

    private static string MapFallbackStatusErrorCode(
        HttpStatusCode statusCode,
        string notFoundFallbackCode,
        string serviceUnavailableFallbackCode) => statusCode switch
    {
        HttpStatusCode.Unauthorized => MirrorErrorCodes.Unauthorized,
        HttpStatusCode.Forbidden => MirrorErrorCodes.DeviceNotTrusted,
        HttpStatusCode.NotFound => notFoundFallbackCode,
        HttpStatusCode.TooManyRequests => MirrorErrorCodes.PairingRateLimited,
        HttpStatusCode.BadGateway => MirrorErrorCodes.RelayUnreachable,
        HttpStatusCode.ServiceUnavailable => serviceUnavailableFallbackCode,
        HttpStatusCode.GatewayTimeout => MirrorErrorCodes.RelayUnreachable,
        HttpStatusCode.BadRequest => MirrorErrorCodes.InvalidRequest,
        _ => MirrorErrorCodes.InternalError,
    };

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
