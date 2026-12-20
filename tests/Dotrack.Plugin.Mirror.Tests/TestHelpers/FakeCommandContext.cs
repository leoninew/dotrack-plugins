using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Host;
using Dotrack.Abstractions.Output;
using Dotrack.Abstractions.Security;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Security;
using Microsoft.Extensions.Configuration;

namespace Dotrack.Plugin.Mirror.Tests.TestHelpers;

internal sealed class FakeCommandContext : ICommandContext
{
    public FakeCommandContext(
        OutputFormat format = OutputFormat.Text,
        IDictionary<string, string?>? configValues = null,
        string? stdinText = null,
        InMemorySecretStore? secretStore = null,
        string? tempRoot = null,
        byte[]? stdinBytes = null,
        bool isInputRedirected = true,
        IEnvironmentVariableProvider? envProvider = null)
    {
        Format = format;
        OutputWriter = new FakeOutputWriter(format);
        StreamsImpl = stdinBytes is not null
            ? new FakeCommandStreams(stdinBytes, isInputRedirected)
            : new FakeCommandStreams(stdinText ?? string.Empty, isInputRedirected);
        SecretStore = secretStore ?? new InMemorySecretStore();
        Configuration = new InMemoryConfiguration(configValues ?? new Dictionary<string, string?>());
        Paths = new FakeHostPaths(tempRoot ?? Path.Combine(Path.GetTempPath(), "dotrack-mirror-tests", Guid.NewGuid().ToString("N")));
        Host = new FakeHostMetadata();
        EnvironmentProvider = envProvider ?? new FakeEnvironmentVariableProvider();
        Services = new SingleServiceProvider(EnvironmentProvider);
    }

    public IEnvironmentVariableProvider EnvironmentProvider { get; }

    public FakeOutputWriter OutputWriter { get; }

    public FakeCommandStreams StreamsImpl { get; }

    public InMemorySecretStore SecretStore { get; }

    public OutputFormat Format { get; }

    public IOutputWriter Output => OutputWriter;

    public ICommandStreams Streams => StreamsImpl;

    public ISecretStore Secrets => SecretStore;

    public IServiceProvider Services { get; }

    public IConfiguration Configuration { get; }

    public IHostMetadata Host { get; }

    public IHostPaths Paths { get; }

    public bool IsVerbose { get; set; }

    public string ActiveProfile { get; set; } = "default";

    public IReadOnlyList<string> UnmatchedTokens { get; set; } = [];

    public bool HasOption(string name) => false;

    public bool TryGetOptionValue<T>(string name, out T? value)
    {
        value = default;
        return false;
    }

    public bool TryGetArgumentValue<T>(string name, out T? value)
    {
        value = default;
        return false;
    }

    private sealed class SingleServiceProvider(IEnvironmentVariableProvider envProvider) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(IEnvironmentVariableProvider) ? envProvider : null;
    }
}

internal sealed class FakeOutputWriter : IOutputWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly StringWriter _stdout = new();
    private readonly StringWriter _stderr = new();

    public FakeOutputWriter(OutputFormat format)
    {
        Format = format;
    }

    public OutputFormat Format { get; }

    public TextWriter StandardOutput => _stdout;

    public TextWriter StandardError => _stderr;

    public string StdoutText => _stdout.ToString();

    public string StderrText => _stderr.ToString();

    public void WriteResult(string text) => _stdout.Write(text);

    public void WriteResultLine(string text = "") => _stdout.WriteLine(text);

    public void WriteJson<T>(T value) => _stdout.WriteLine(JsonSerializer.Serialize(value, JsonOptions));

    public void WriteDiagnostic(string message) => _stderr.WriteLine(message);

    public void WriteWarning(string message) => _stderr.WriteLine(message);

    public void WriteError(string message) => _stderr.WriteLine(message);

    public void Flush()
    {
        _stdout.Flush();
        _stderr.Flush();
    }
}

internal sealed class FakeCommandStreams : ICommandStreams
{
    private readonly byte[] _stdinBytes;
    private readonly MemoryStream _stdoutStream = new();
    private readonly MemoryStream _stderrStream = new();

    public FakeCommandStreams(string stdinText, bool isInputRedirected = true)
    {
        _stdinBytes = Encoding.UTF8.GetBytes(stdinText);
        StandardInput = new StringReader(stdinText);
        IsInputRedirected = isInputRedirected;
    }

    public FakeCommandStreams(byte[] stdinBytes, bool isInputRedirected = true)
    {
        _stdinBytes = stdinBytes;
        StandardInput = new StringReader(Encoding.UTF8.GetString(stdinBytes));
        IsInputRedirected = isInputRedirected;
    }

    public TextReader StandardInput { get; }

    public bool IsInputRedirected { get; set; }

    public bool IsOutputRedirected { get; set; } = true;

    public bool IsErrorRedirected { get; set; } = true;

    public byte[] StdoutBytes => _stdoutStream.ToArray();

    public byte[] StderrBytes => _stderrStream.ToArray();

    public Stream OpenStandardInput() => new MemoryStream(_stdinBytes, writable: false);

    public Stream OpenStandardOutput() => new NonClosingStream(_stdoutStream);

    public Stream OpenStandardError() => new NonClosingStream(_stderrStream);

    private sealed class NonClosingStream(MemoryStream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.WriteAsync(buffer, cancellationToken);
    }
}

internal sealed class InMemorySecretStore : ISecretStore
{
    private readonly Dictionary<string, Dictionary<string, string>> _scopes = new(StringComparer.Ordinal);

    public bool RequireCleartextFallbackFlag { get; set; }

    public SecretStoreOptions? LastSetOptions { get; private set; }

    public void SetSecret(string scope, string key, string value, SecretStoreOptions? options = null)
    {
        LastSetOptions = options;
        if (RequireCleartextFallbackFlag && options?.AllowClearTextFallback != true)
        {
            throw new SecretStoreException("No OS keyring is available and cleartext fallback is disabled.");
        }

        if (!_scopes.TryGetValue(scope, out var map))
        {
            map = new Dictionary<string, string>(StringComparer.Ordinal);
            _scopes[scope] = map;
        }

        map[key] = value;
    }

    public string? TryGetSecret(string scope, string key)
    {
        return _scopes.TryGetValue(scope, out var map) && map.TryGetValue(key, out var value)
            ? value
            : null;
    }

    public bool DeleteSecret(string scope, string key)
    {
        return _scopes.TryGetValue(scope, out var map) && map.Remove(key);
    }

    public IReadOnlyList<string> ListKeys(string scope)
    {
        if (!_scopes.TryGetValue(scope, out var map))
        {
            return [];
        }

        return map.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToArray();
    }
}

internal sealed class FakeEnvironmentVariableProvider : IEnvironmentVariableProvider
{
    private readonly Dictionary<string, string?> _values;

    public FakeEnvironmentVariableProvider(IDictionary<string, string?>? initial = null)
    {
        _values = initial is null
            ? new Dictionary<string, string?>(StringComparer.Ordinal)
            : new Dictionary<string, string?>(initial, StringComparer.Ordinal);
    }

    public void Set(string name, string? value) => _values[name] = value;

    public string? GetEnvironmentVariable(string name) =>
        _values.TryGetValue(name, out var value) ? value : null;
}

internal sealed class FakeHostPaths : IHostPaths
{
    public FakeHostPaths(string root)
    {
        HomeDirectory = root;
        ConfigDirectory = Path.Combine(root, "config");
        DataDirectory = Path.Combine(root, "data");
        CacheDirectory = Path.Combine(root, "cache");
        PluginsDirectory = Path.Combine(root, "plugins");
    }

    public string HomeDirectory { get; }

    public string ConfigDirectory { get; }

    public string DataDirectory { get; }

    public string CacheDirectory { get; }

    public string PluginsDirectory { get; }
}

internal sealed class FakeHostMetadata : IHostMetadata
{
    public string ApplicationName => "Dotrack";

    public string CommandName => "dotrack";

    public string EnvironmentVariablePrefix => "DOTRACK_";

    public string Version => "0.0.2";

    public HostApiVersion HostApiVersion => HostApiVersion.Current;
}

internal sealed class InMemoryConfiguration : IConfiguration
{
    private readonly Dictionary<string, string?> _values;

    public InMemoryConfiguration(IDictionary<string, string?>? values = null)
    {
        _values = values is null
            ? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string?>(values, StringComparer.OrdinalIgnoreCase);
    }

    public string? this[string key]
    {
        get => _values.TryGetValue(key, out var val) ? val : null;
        set => _values[key] = value;
    }

    public IEnumerable<IConfigurationSection> GetChildren() => [];

    public Microsoft.Extensions.Primitives.IChangeToken GetReloadToken() =>
        throw new NotSupportedException();

    public IConfigurationSection GetSection(string key) =>
        throw new NotSupportedException();
}

internal sealed class FakeServiceCollection : List<Microsoft.Extensions.DependencyInjection.ServiceDescriptor>, Microsoft.Extensions.DependencyInjection.IServiceCollection
{
}

/// <summary>
/// Minimal loopback TCP HTTP/1.1 mock server requiring no OS URLACL permissions on Windows/Linux/macOS.
/// </summary>
internal sealed class LocalHttpMockServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly Func<MockHttpRequest, MockHttpResponse> _handler;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private int _requestCount;

    public LocalHttpMockServer(Func<MockHttpRequest, MockHttpResponse> handler)
    {
        _handler = handler;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        BaseUri = new Uri($"http://127.0.0.1:{port}");
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public Uri BaseUri { get; }

    public int RequestCount => Volatile.Read(ref _requestCount);

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }

            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);

                var requestLine = await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(requestLine))
                {
                    return;
                }

                var parts = requestLine.Split(' ');
                var method = parts.Length > 0 ? parts[0] : "GET";
                var path = parts.Length > 1 ? parts[1] : "/";

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                while (await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false) is { } headerLine && headerLine.Length > 0)
                {
                    var colon = headerLine.IndexOf(':');
                    if (colon > 0)
                    {
                        headers[headerLine[..colon].Trim()] = headerLine[(colon + 1)..].Trim();
                    }
                }

                Interlocked.Increment(ref _requestCount);
                var response = _handler(new MockHttpRequest(method, path, headers));
                var reason = response.StatusCode switch
                {
                    200 => "OK",
                    401 => "Unauthorized",
                    404 => "Not Found",
                    500 => "Internal Server Error",
                    _ => "Status",
                };

                var headerText =
                    $"HTTP/1.1 {response.StatusCode} {reason}\r\n" +
                    $"Content-Type: {response.ContentType}\r\n" +
                    $"Content-Length: {response.Body.Length}\r\n" +
                    "Connection: close\r\n\r\n";

                var headerBytes = Encoding.ASCII.GetBytes(headerText);
                await stream.WriteAsync(headerBytes, _cts.Token).ConfigureAwait(false);
                if (response.Body.Length > 0)
                {
                    await stream.WriteAsync(response.Body, _cts.Token).ConfigureAwait(false);
                }

                await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Client disconnected or server shutting down.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        try
        {
            await _acceptLoop.ConfigureAwait(false);
        }
        catch
        {
            // Ignore shutdown exceptions.
        }

        _cts.Dispose();
    }
}

internal sealed record MockHttpRequest(
    string Method,
    string Path,
    IReadOnlyDictionary<string, string> Headers);

internal sealed record MockHttpResponse(
    int StatusCode,
    byte[] Body,
    string ContentType = "application/octet-stream")
{
    public static MockHttpResponse Text(int statusCode, string text, string contentType = "text/plain; charset=utf-8") =>
        new(statusCode, Encoding.UTF8.GetBytes(text), contentType);

    public static MockHttpResponse Json(int statusCode, string json) =>
        new(statusCode, Encoding.UTF8.GetBytes(json), "application/json");
}

/// <summary>
/// Paired in-memory <see cref="WebSocket"/> implementation for deterministic binary frame &amp; command tests.
/// </summary>
internal sealed class InMemoryWebSocket : WebSocket
{
    private readonly Channel<MessageSegment> _incoming;
    private readonly Channel<MessageSegment> _outgoing;
    private WebSocketState _state = WebSocketState.Open;
    private WebSocketCloseStatus? _closeStatus;
    private string? _closeDescription;
    private MessageSegment? _pendingSegment;
    private int _pendingOffset;

    private InMemoryWebSocket(Channel<MessageSegment> incoming, Channel<MessageSegment> outgoing)
    {
        _incoming = incoming;
        _outgoing = outgoing;
    }

    public static (InMemoryWebSocket Client, InMemoryWebSocket Server) CreatePair()
    {
        var c2s = Channel.CreateUnbounded<MessageSegment>();
        var s2c = Channel.CreateUnbounded<MessageSegment>();
        return (new InMemoryWebSocket(s2c, c2s), new InMemoryWebSocket(c2s, s2c));
    }

    public override WebSocketCloseStatus? CloseStatus => _closeStatus;

    public override string? CloseStatusDescription => _closeDescription;

    public override WebSocketState State => _state;

    public override string? SubProtocol => null;

    public override void Abort()
    {
        _state = WebSocketState.Aborted;
        _outgoing.Writer.TryComplete();
    }

    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
    {
        _closeStatus = closeStatus;
        _closeDescription = statusDescription;
        _state = WebSocketState.Closed;
        _outgoing.Writer.TryWrite(new MessageSegment([], WebSocketMessageType.Close, true, closeStatus, statusDescription));
        _outgoing.Writer.TryComplete();
        return Task.CompletedTask;
    }

    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
    {
        _closeStatus = closeStatus;
        _closeDescription = statusDescription;
        _state = WebSocketState.CloseSent;
        _outgoing.Writer.TryWrite(new MessageSegment([], WebSocketMessageType.Close, true, closeStatus, statusDescription));
        return Task.CompletedTask;
    }

    public override void Dispose()
    {
        if (_state != WebSocketState.Closed)
        {
            _state = WebSocketState.Closed;
        }

        _outgoing.Writer.TryComplete();
    }

    public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
    {
        MessageSegment segment;
        if (_pendingSegment is not null)
        {
            segment = _pendingSegment;
        }
        else
        {
            if (!await _incoming.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false) ||
                !_incoming.Reader.TryRead(out segment!))
            {
                _state = WebSocketState.Closed;
                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true, WebSocketCloseStatus.NormalClosure, "eof");
            }

            _pendingOffset = 0;
        }

        if (segment.MessageType == WebSocketMessageType.Close)
        {
            _pendingSegment = null;
            _closeStatus = segment.CloseStatus ?? WebSocketCloseStatus.NormalClosure;
            _closeDescription = segment.CloseDescription;
            _state = WebSocketState.CloseReceived;
            return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true, _closeStatus, _closeDescription);
        }

        var remaining = segment.Data.Length - _pendingOffset;
        var toCopy = Math.Min(remaining, buffer.Count);
        Buffer.BlockCopy(segment.Data, _pendingOffset, buffer.Array!, buffer.Offset, toCopy);
        _pendingOffset += toCopy;

        var reachedSegmentEnd = _pendingOffset >= segment.Data.Length;
        var endOfMessage = reachedSegmentEnd && segment.EndOfMessage;

        if (reachedSegmentEnd)
        {
            _pendingSegment = null;
            _pendingOffset = 0;
        }
        else
        {
            _pendingSegment = segment;
        }

        return new WebSocketReceiveResult(toCopy, segment.MessageType, endOfMessage);
    }

    public override Task SendAsync(
        ArraySegment<byte> buffer,
        WebSocketMessageType messageType,
        bool endOfMessage,
        CancellationToken cancellationToken)
    {
        var copy = new byte[buffer.Count];
        if (buffer.Count > 0)
        {
            Buffer.BlockCopy(buffer.Array!, buffer.Offset, copy, 0, buffer.Count);
        }

        _outgoing.Writer.TryWrite(new MessageSegment(copy, messageType, endOfMessage));
        return Task.CompletedTask;
    }

    private sealed record MessageSegment(
        byte[] Data,
        WebSocketMessageType MessageType,
        bool EndOfMessage,
        WebSocketCloseStatus? CloseStatus = null,
        string? CloseDescription = null);
}

internal sealed class FakeWebSocketConnector(Func<Uri, CancellationToken, Task<MirrorWebSocketFrameChannel>> connect)
    : IMirrorWebSocketConnector
{
    public Uri? LastConnectedUri { get; private set; }

    public Task<MirrorWebSocketFrameChannel> ConnectAsync(Uri endpoint, CancellationToken cancellationToken = default)
    {
        LastConnectedUri = endpoint;
        return connect(endpoint, cancellationToken);
    }
}
