using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VocalStack.Tests;

public sealed class WsConn
{
    private readonly NetworkStream _net;

    public WsConn(int index, string query, WebSocket ws, NetworkStream net)
    {
        Index = index;
        Query = query;
        Ws = ws;
        _net = net;
    }

    public int Index { get; }
    public string Query { get; }
    public WebSocket Ws { get; }
    public long Bytes { get; private set; }
    public List<string> Texts { get; } = new();
    public List<byte[]> Binaries { get; } = new();

    public Task SendAsync(object frame) =>
        Ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(frame), WebSocketMessageType.Text, true, CancellationToken.None);

    public Task ReadyAsync(object? extra = null)
    {
        var d = new Dictionary<string, object> { ["type"] = "session.ready" };
        if (extra is not null)
            foreach (var p in extra.GetType().GetProperties()) d[p.Name] = p.GetValue(extra)!;
        return SendAsync(d);
    }

    public Task CommitAsync(long seq, string text) => SendAsync(new
    {
        type = "transcript.committed",
        segment = new { seq, speaker = 0, start = 0.0, end = 1.0, text, words = Array.Empty<object>() },
    });

    public Task DoneAsync(string reason = "eof") => SendAsync(new
    {
        type = "session.done",
        reason,
        stats = new { audioS = 1.0, processingS = 0.5, realtimeFactor = 2.0 },
    });

    public async Task<string?> NextAsync(TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
        var buf = new byte[64 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            ValueWebSocketReceiveResult r;
            try
            {
                r = await Ws.ReceiveAsync(buf.AsMemory(), cts.Token);
            }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException)
            {
                return null;
            }
            if (r.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buf, 0, r.Count);
            if (!r.EndOfMessage) continue;
            if (r.MessageType == WebSocketMessageType.Binary)
            {
                Bytes += ms.Length;
                Binaries.Add(ms.ToArray());
                return "";
            }
            var text = Encoding.UTF8.GetString(ms.ToArray());
            Texts.Add(text);
            return text;
        }
    }

    public async Task<bool> UntilBytesAsync(long n, TimeSpan? timeout = null)
    {
        var until = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (Bytes < n)
        {
            var left = until - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) return false;
            if (await NextAsync(left) is null) return Bytes >= n;
        }
        return true;
    }

    public async Task<bool> UntilEofAsync(TimeSpan? timeout = null)
    {
        var until = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (true)
        {
            var left = until - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) return false;
            var text = await NextAsync(left);
            if (text is null) return false;
            if (text.Contains("\"eof\"", StringComparison.Ordinal)) return true;
        }
    }

    public async Task SayCloseAsync(int code, string reason = "")
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Ws.CloseOutputAsync((WebSocketCloseStatus)code, reason, cts.Token);
    }

    public async Task CloseAsync(int code, string reason = "")
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await Ws.CloseOutputAsync((WebSocketCloseStatus)code, reason, cts.Token);
        }
        catch (Exception)
        {
        }
        await Task.Delay(50);
        Drop();
    }

    public void Drop()
    {
        try
        {
            _net.Socket.Close(0);
        }
        catch (Exception)
        {
        }
        Ws.Abort();
    }
}

public sealed record HttpCall(string Method, string Target, IReadOnlyDictionary<string, string> Headers, string Body);

public sealed class TestServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<WsConn, Task>? _onSocket;
    private readonly Func<HttpCall, (int Status, string Body, IDictionary<string, string>? Headers)>? _onHttp;
    private readonly Func<HttpCall, Task<(int Status, string Body, IDictionary<string, string>? Headers)>>? _onHttpAsync;
    private int _sockets;

    public TestServer(Func<WsConn, Task>? onSocket = null, Func<HttpCall, (int, string, IDictionary<string, string>?)>? onHttp = null)
    {
        _onSocket = onSocket;
        _onHttp = onHttp;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _ = Task.Run(AcceptLoop);
    }

    public TestServer(Func<WsConn, Task> onSocket, Func<HttpCall, Task<(int, string, IDictionary<string, string>?)>> onHttpAsync)
        : this(onSocket)
    {
        _onHttpAsync = onHttpAsync;
    }

    public static HttpClient Client() => new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
    });

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public string BaseUrl => $"http://127.0.0.1:{Port}";
    public string SocketUrl => $"ws://127.0.0.1:{Port}/v1/realtime/sessions/tok/socket";
    public ConcurrentQueue<string> Queries { get; } = new();
    public ConcurrentQueue<HttpCall> Calls { get; } = new();
    public ConcurrentQueue<WsConn> Conns { get; } = new();
    public ConcurrentQueue<Exception> Errors { get; } = new();

    private async Task AcceptLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception)
            {
                return;
            }
            _ = Task.Run(() => Handle(client));
        }
    }

    private async Task Handle(TcpClient client)
    {
        var net = client.GetStream();
        try
        {
            var head = await ReadHead(net);
            var lines = head.Split("\r\n");
            var first = lines[0].Split(' ');
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var l in lines[1..])
            {
                var i = l.IndexOf(':');
                if (i > 0) headers[l[..i].Trim()] = l[(i + 1)..].Trim();
            }
            var target = first[1];
            var q = target.Contains('?') ? target[(target.IndexOf('?') + 1)..] : "";
            if (_onSocket is not null && headers.TryGetValue("upgrade", out var up) && up.Equals("websocket", StringComparison.OrdinalIgnoreCase))
            {
                Queries.Enqueue(q);
                var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(headers["sec-websocket-key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                var resp = $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n";
                await net.WriteAsync(Encoding.ASCII.GetBytes(resp));
                var ws = WebSocket.CreateFromStream(net, new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.Zero });
                var conn = new WsConn(Interlocked.Increment(ref _sockets) - 1, q, ws, net);
                Conns.Enqueue(conn);
                if (_onSocket is not null) await _onSocket(conn);
                return;
            }
            var length = headers.TryGetValue("content-length", out var cl) ? int.Parse(cl) : 0;
            var body = new byte[length];
            var got = 0;
            while (got < length) got += await net.ReadAsync(body.AsMemory(got));
            var call = new HttpCall(first[0], target, headers, Encoding.UTF8.GetString(body));
            Calls.Enqueue(call);
            var (status, text, extra) = _onHttpAsync is not null ? await _onHttpAsync(call) : _onHttp is null ? (404, "{\"code\":\"not_found\",\"message\":\"no\"}", null) : _onHttp(call);
            var bytes = Encoding.UTF8.GetBytes(text);
            var sb = new StringBuilder($"HTTP/1.1 {status} X\r\ncontent-type: application/json\r\ncontent-length: {bytes.Length}\r\nconnection: close\r\n");
            if (extra is not null)
                foreach (var (k, v) in extra) sb.Append($"{k}: {v}\r\n");
            sb.Append("\r\n");
            await net.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()));
            await net.WriteAsync(bytes);
            await net.FlushAsync();
            client.Close();
        }
        catch (Exception e)
        {
            Errors.Enqueue(e);
            client.Close();
        }
    }

    private static async Task<string> ReadHead(NetworkStream net)
    {
        var buf = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            var n = await net.ReadAsync(one);
            if (n == 0) throw new IOException("closed before the request head");
            buf.Add(one[0]);
            var c = buf.Count;
            if (c >= 4 && buf[c - 4] == '\r' && buf[c - 3] == '\n' && buf[c - 2] == '\r' && buf[c - 1] == '\n')
                return Encoding.ASCII.GetString(buf.ToArray(), 0, c - 4);
        }
    }

    public ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        foreach (var c in Conns) c.Drop();
        return default;
    }
}
