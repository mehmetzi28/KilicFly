using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace KilicFly.Core.Connector;

/// <summary>What the tablet app could read back after loading a plan. See connector/src/deliver.js for the values.</summary>
public sealed record PlanResult(string Id, string Tablet, string Avionics, string Atc, IReadOnlyList<string>? Unknown, string? Error);

/// <summary>
/// The PC side of the MSFS 2024 tablet connector: a tiny HTTP server that only this PC can reach. The tablet app
/// asks for a plan every two seconds; one waits here until the app has reported what it did with it.
/// A plain socket instead of HttpListener, which can need administrator rights on Windows.
/// </summary>
public sealed class ConnectorServer(int port = ConnectorServer.DefaultPort) : IDisposable
{
    public const int DefaultPort = 47824; // also in connector/src/app.js
    private const int MaxRequestBytes = 64 * 1024;
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan SeenFor = TimeSpan.FromSeconds(10);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _cts = new();
    private TcpListener? _listener;
    private (string Id, PlanRoute Route)? _pending;
    private DateTime _leasedUntilUtc;
    private DateTime _lastSeenUtc;

    /// <summary>The tablet app loaded a plan, or failed to. Raised on a worker thread.</summary>
    public event Action<PlanRoute, PlanResult>? Finished;

    public int Port { get; private set; } = port;

    /// <summary>True while the tablet app is asking for plans, or is busy loading one.</summary>
    public bool TabletConnected
    {
        get
        {
            lock (_gate)
            {
                var now = DateTime.UtcNow;
                return now - _lastSeenUtc < SeenFor || (_pending is not null && now < _leasedUntilUtc);
            }
        }
    }

    /// <summary>Starts listening. False when the port is taken, for example by a second KilicFly.</summary>
    public bool Start()
    {
        var listener = new TcpListener(IPAddress.Loopback, Port);
        try { listener.Start(); }
        catch (SocketException) { return false; }
        _listener = listener;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = AcceptAsync(listener);
        return true;
    }

    /// <summary>Holds a plan for the tablet app. It replaces one that is still waiting.</summary>
    public void Offer(PlanRoute route)
    {
        lock (_gate)
        {
            _pending = (Guid.NewGuid().ToString("N"), route);
            _leasedUntilUtc = default;
        }
    }

    private async Task AcceptAsync(TcpListener listener)
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { return; }
            catch (SocketException) { continue; }
            _ = ServeAsync(client);
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
        {
            limit.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var stream = client.GetStream();
                var request = await ReadAsync(stream, limit.Token).ConfigureAwait(false);
                if (request is null) return;
                var (status, body, after) = Answer(request);
                // Only the tablet's own pages (coui://) may read the answer; websites in a browser get no permission.
                var origin = request.Headers.GetValueOrDefault("origin");
                var head = $"HTTP/1.1 {status}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n" +
                           "Cache-Control: no-store\r\nConnection: close\r\n" +
                           (origin is null || IsWebsite(origin) ? "" : $"Access-Control-Allow-Origin: {origin}\r\n") + "\r\n";
                await stream.WriteAsync(Encoding.UTF8.GetBytes(head + body), limit.Token).ConfigureAwait(false);
                after?.Invoke();
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        }
    }

    private static bool IsWebsite(string origin) => origin.StartsWith("http", StringComparison.OrdinalIgnoreCase);

    private (string Status, string Body, Action? After) Answer(Request r)
    {
        // The Host check stops a website that points its own name at this PC.
        if (r.Headers.GetValueOrDefault("host") is not { } host || (host != $"127.0.0.1:{Port}" && host != $"localhost:{Port}")
            || (r.Headers.GetValueOrDefault("origin") is { } origin && IsWebsite(origin)))
            return ("403 Forbidden", "{}", null);

        var path = r.Path.Split('?')[0];
        if (r.Method == "GET" && path == "/plan")
        {
            lock (_gate)
            {
                var now = DateTime.UtcNow;
                _lastSeenUtc = now;
                if (_pending is not { } p || now < _leasedUntilUtc) return ("200 OK", """{"id":null,"plan":null}""", null);
                _leasedUntilUtc = now + Lease; // offered again if no report comes back
                return ("200 OK", JsonSerializer.Serialize(new { id = p.Id, plan = p.Route }, Json), null);
            }
        }
        if (r.Method == "POST" && path == "/result")
        {
            PlanResult? result;
            try { result = JsonSerializer.Deserialize<PlanResult>(r.Body, Json); }
            catch (JsonException) { result = null; }
            if (result?.Id is null) return ("400 Bad Request", "{}", null);
            lock (_gate)
            {
                _lastSeenUtc = DateTime.UtcNow;
                if (_pending is not { } p || p.Id != result.Id) return ("200 OK", "{}", null); // replaced by a newer plan meanwhile
                _pending = null;
                return ("200 OK", "{}", () => Finished?.Invoke(p.Route, result));
            }
        }
        return ("404 Not Found", "{}", null);
    }

    private sealed record Request(string Method, string Path, IReadOnlyDictionary<string, string> Headers, string Body);

    private static async Task<Request?> ReadAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[MaxRequestBytes];
        var length = 0;
        int headEnd;
        while ((headEnd = buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8)) < 0)
        {
            if (length == buffer.Length) return null;
            var n = await stream.ReadAsync(buffer.AsMemory(length), ct).ConfigureAwait(false);
            if (n == 0) return null;
            length += n;
        }
        var lines = Encoding.ASCII.GetString(buffer, 0, headEnd).Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length != 3) return null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
            if (line.IndexOf(':') is > 0 and var colon) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();

        var bodyStart = headEnd + 4;
        if (!int.TryParse(headers.GetValueOrDefault("content-length", "0"), out var bodyLength) || bodyLength < 0 || bodyStart + bodyLength > buffer.Length) return null;
        while (length < bodyStart + bodyLength)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(length), ct).ConfigureAwait(false);
            if (n == 0) return null;
            length += n;
        }
        return new Request(first[0], first[1], headers, Encoding.UTF8.GetString(buffer, bodyStart, bodyLength));
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener?.Dispose();
    }
}
