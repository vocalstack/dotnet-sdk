using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using VocalStack.Models;

namespace VocalStack;

public sealed class RealtimeConnectOptions
{
    public TimeSpan? ReadyDeadline { get; set; }

    public Action<ServerFrame>? OnFrame { get; set; }

    public TimeSpan ResendBuffer { get; set; } = RealtimeSession.DefaultResendBuffer;

    public long? ResendBufferBytes { get; set; }

    public Action<long>? OnAudioLost { get; set; }

    public int BytesPerSecond { get; set; } = 64000;

    public string? InputKind { get; set; }

    public bool Refile { get; set; }

    public bool Heartbeat { get; set; } = true;

    public bool Opus { get; set; }

    internal RealtimeConnectOptions Copy() => (RealtimeConnectOptions)MemberwiseClone();
}

public sealed partial class RealtimeSession : IAsyncEnumerable<ServerFrame>, IAsyncDisposable, IDisposable
{
    public static readonly TimeSpan DefaultReadyDeadline = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultResendBuffer = TimeSpan.FromSeconds(30);
    public const int RestartClose = 1012;
    public const int OpusPacketBytes = 1280;

    internal const int RestartTries = 3;
    internal static readonly double[] LostWaitsS = [1, 2, 4, 8, 15, 15, 15, 15];
    internal static readonly double[] LostUnansweredWaitsS = [2, 3, 4];
    internal const double SteadyS = 30;
    internal const int EarlyRecoveries = 1;
    internal const long MaxPendingBytes = 4 * 1024 * 1024;
    internal const double RefusedTotalS = 90;
    internal const double LostTotalS = 90;
    internal const double LastTryS = 5;
    internal const int FileFrames = 1024;
    internal const double Jitter = 0.3;
    internal const int KeptFrames = 32;
    internal const int LiveFrames = 256;
    internal const int HeartbeatsMissed = 3;
    internal const double FirstRetryAfterMostS = 30;
    internal const long FileWindowBytes = 1024 * 1024;
    internal const int FileChunkBytes = 256 * 1024;

    private sealed class Chunk
    {
        public Chunk(byte[] data, long pcm)
        {
            Data = data;
            Pcm = pcm;
        }

        public byte[] Data { get; }
        public long Pcm { get; }
    }

    private sealed class Text
    {
        public Text(long at, string body)
        {
            At = at;
            Body = body;
        }

        public long At { get; }
        public string Body { get; }
        public bool Done { get; set; }
    }

    private sealed record Rerun : ServerFrame
    {
        public override string TypeTag => "";
    }

    private sealed record Opened(WebSocket Socket, SessionReady? Ready);

    private readonly object _lock = new();
    private readonly HttpClient _http;
    private readonly RealtimeConnectOptions _o;
    private readonly string _streamUrl;
    private readonly TimeSpan _readyDeadline;
    private readonly bool _opus;
    private readonly bool _wholeFile;
    private readonly bool _refile;
    private readonly long _ringBytes;
    private readonly int _bytesPerSecond;
    private readonly Channel<ServerFrame> _events = Channel.CreateUnbounded<ServerFrame>(new UnboundedChannelOptions { SingleReader = true });
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly CancellationTokenSource _closing = new();
    private readonly List<Chunk> _ring = new();
    private readonly List<Text> _texts = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private WebSocket _ws;
    private SessionReady? _ready;
    private long _gen;
    private long _ringStart;
    private long _sent;
    private long _pos;
    private long _started;
    private long _base;
    private bool _holding;
    private long? _kept;
    private long? _resume;
    private long? _lastSeq;
    private long _framesGone = -1;
    private VocalStackException? _error;
    private bool _closed;
    private bool _ended;
    private int _reconnects;
    private int _earlyRecoveries;
    private double _openedAt;
    private double _heardAt;
    private bool _wentSilent;
    private FileRun? _file;
    private Task? _reader;
    private Task? _writer;
    private int _enumerated;

    private RealtimeSession(string sessionId, HttpClient http, string streamUrl, Opened opened, RealtimeConnectOptions o, TimeSpan readyDeadline)
    {
        SessionId = sessionId;
        _http = http;
        _o = o;
        _streamUrl = streamUrl;
        _readyDeadline = readyDeadline;
        _wholeFile = o.InputKind is "file" or "url";
        _opus = o.Opus && !_wholeFile;
        _refile = o.Refile && _wholeFile;
        _bytesPerSecond = Math.Max(1, o.BytesPerSecond);
        _ringBytes = RingBytes(o);
        Encoding = _opus ? "opus" : "pcm_f32le";
        _ws = opened.Socket;
        _ready = opened.Ready;
        _openedAt = Now;
        _heardAt = Now;
    }

    public string SessionId { get; }

    public string Encoding { get; }

    public string? DoneReason { get; private set; }

    public SessionStats? Stats { get; private set; }

    public int Reruns { get; private set; }

    private double Now => _clock.Elapsed.TotalSeconds;

    public static Task<RealtimeSession> ConnectAsync(string sessionId, string streamUrl, RealtimeConnectOptions? options = null, CancellationToken cancellationToken = default) =>
        ConnectAsync(SharedHttp.Value, sessionId, streamUrl, options, cancellationToken);

    public static async Task<RealtimeSession> ConnectAsync(HttpClient http, string sessionId, string streamUrl, RealtimeConnectOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(streamUrl);
        var o = (options ?? new RealtimeConnectOptions()).Copy();
        if (o.ResendBufferBytes is < 0) throw new ArgumentOutOfRangeException(nameof(options), "ResendBufferBytes must be 0 or more");
        if (o.ResendBuffer < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options), "ResendBuffer must be 0 or more");
        var deadline = o.ReadyDeadline ?? DefaultReadyDeadline;
        var ring = RingBytes(o);
        var whole = o.InputKind is "file" or "url";
        var opus = o.Opus && !whole;
        var url = streamUrl;
        if (opus) url = WithQuery(url, "audio", "opus");
        var plain = WithResend(url, ring * 1000.0 / Math.Max(1, o.BytesPerSecond));
        if (o.Refile && whole) plain = WithQuery(plain, "refile", "1");
        if (o.Heartbeat) plain = WithQuery(plain, "heartbeat", "1");
        var tries = 0;
        var next = plain;
        while (true)
        {
            try
            {
                var opened = await OpenReadyAsync(http, next, deadline, o.OnFrame, cancellationToken).ConfigureAwait(false);
                var session = new RealtimeSession(sessionId, http, url, opened, o, deadline);
                session.Start();
                return session;
            }
            catch (VocalStackException e)
            {
                var asked = e.AskedWait is { } w && w > TimeSpan.Zero ? w : (TimeSpan?)null;
                if ((!e.RestartClose && asked is null) || tries >= RestartTries) throw;
                var wait = asked is null
                    ? Jittered(Math.Pow(2, tries))
                    : Math.Min(asked.Value.TotalSeconds, FirstRetryAfterMostS) * (1 + Random.Shared.NextDouble() * Jitter);
                await Task.Delay(TimeSpan.FromSeconds(wait), cancellationToken).ConfigureAwait(false);
                tries++;
                next = ring > 0 && e.RestartTaken == 0 ? WithQuery(plain, "resume_from", "0") : plain;
            }
        }
    }

    private static readonly Lazy<HttpClient> SharedHttp = new(() => new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = System.Threading.Timeout.InfiniteTimeSpan });

    internal static long RingBytes(RealtimeConnectOptions o)
    {
        if (o.ResendBufferBytes is { } b) return b;
        if (o.InputKind is "file" or "url") return 0;
        return (long)Math.Ceiling(Math.Max(1, o.BytesPerSecond) * o.ResendBuffer.TotalSeconds);
    }

    internal static double Jittered(double seconds) => seconds * (1 - Jitter + Random.Shared.NextDouble() * 2 * Jitter);

    internal static string WithQuery(string url, string name, string value)
    {
        var hash = url.IndexOf('#');
        var head = hash < 0 ? url : url.Substring(0, hash);
        var tail = hash < 0 ? "" : url.Substring(hash);
        return $"{head}{(head.Contains('?') ? '&' : '?')}{name}={value}{tail}";
    }

    internal static string WithResend(string url, double ms) =>
        ms >= 1 ? WithQuery(url, "resend", ((long)ms).ToString(CultureInfo.InvariantCulture)) : url;

    [GeneratedRegex(@"^\s*taken\s*=\s*([0-9]{1,15})\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex TakenPart();

    public static long? TakenFrom(string? reason)
    {
        if (reason is null) return null;
        foreach (var part in reason.Split(';'))
        {
            var m = TakenPart().Match(part);
            if (m.Success) return long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        }
        return null;
    }

    private static async Task<Opened> OpenReadyAsync(HttpClient http, string url, TimeSpan deadline, Action<ServerFrame>? onFrame, CancellationToken ct)
    {
        var ws = await WebSocketOpener.OpenAsync(http, url, null, deadline, ct).ConfigureAwait(false);
        try
        {
            return await UntilReadyAsync(ws, deadline, onFrame, ct).ConfigureAwait(false);
        }
        catch
        {
            ws.Abort();
            ws.Dispose();
            throw;
        }
    }

    private static async Task<Opened> UntilReadyAsync(WebSocket ws, TimeSpan deadline, Action<ServerFrame>? onFrame, CancellationToken ct)
    {
        var sawFrame = false;
        while (true)
        {
            Message msg;
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                cts.CancelAfter(deadline);
                try
                {
                    msg = await ReceiveAsync(ws, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    var secs = deadline.TotalSeconds.ToString(CultureInfo.InvariantCulture);
                    if (sawFrame)
                        throw new VocalStackException("engine_unavailable", $"engine did not become ready within {secs}s", retryable: true);
                    throw VocalStackException.CapacityExceeded($"no response from stream host within {secs}s (fleet may be saturated)");
                }
                catch (Exception e) when (e is WebSocketException or IOException)
                {
                    throw new VocalStackException("engine_unavailable", "connection closed before ready", retryable: true, innerException: e);
                }
            }
            if (msg.Close is { } close)
            {
                var restart = close.Status == RestartClose;
                throw new VocalStackException("engine_unavailable", "connection closed before ready", retryable: true)
                {
                    RestartClose = restart,
                    RestartTaken = restart ? TakenFrom(close.Reason) : null,
                };
            }
            if (msg.Text is null) continue;
            sawFrame = true;
            var frame = ParseFrame(msg.Text);
            if (frame is null) continue;
            Hand(onFrame, frame);
            if (frame is SessionReady ready) return new Opened(ws, ready);
            if (frame is ErrorFrame err)
            {
                try
                {
                    using var c = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", c.Token).ConfigureAwait(false);
                }
                catch (Exception e) when (e is WebSocketException or IOException or OperationCanceledException)
                {
                }
                throw new VocalStackException(err.Code, err.Message, err.Retryable);
            }
        }
    }

    public static ServerFrame? ParseFrame(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var t) || t.ValueKind != JsonValueKind.String) return null;
            var frame = root.Deserialize<ServerFrame>(VocalStackJson.Options);
            return frame is UnknownServerFrame u && !ServerFrame.KnownTags.Contains(u.TypeTag) ? null : frame;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void Hand(Action<ServerFrame>? onFrame, ServerFrame frame)
    {
        if (onFrame is null) return;
        try
        {
            onFrame(frame);
        }
        catch (Exception)
        {
        }
    }

    private readonly record struct CloseInfo(int? Status, string? Reason);

    private readonly record struct Message(string? Text, bool Binary, CloseInfo? Close);

    private static async Task<Message> ReceiveAsync(WebSocket ws, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            using var ms = new MemoryStream();
            while (true)
            {
                var r = await ws.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                if (r.MessageType == WebSocketMessageType.Close)
                {
                    var status = ws.CloseStatus is { } s ? (int)s : (int?)null;
                    return new Message(null, false, new CloseInfo(status, ws.CloseStatusDescription));
                }
                ms.Write(buffer, 0, r.Count);
                if (!r.EndOfMessage) continue;
                if (r.MessageType == WebSocketMessageType.Binary) return new Message(null, true, null);
                return new Message(System.Text.Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length), false, null);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void Start()
    {
        _reader = Task.Run(ReadLoopAsync);
        _writer = Task.Run(WriteLoopAsync);
        Watch();
    }

    private void Signal()
    {
        try
        {
            _wake.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public async ValueTask SendAudioAsync(ReadOnlyMemory<byte> audio, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_opus && audio.IsEmpty) return;
        var data = audio.ToArray();
        long n = _opus ? OpusPacketBytes : data.Length;
        long lost = 0;
        lock (_lock)
        {
            if (_closed || DoneReason is not null || _file is not null && _file.Pumping) return;
            if (_error is not null)
            {
                lost = n;
            }
            else
            {
                var waiting = _holding;
                if (waiting && _sent - _pos + n > Math.Max(_ringBytes, MaxPendingBytes))
                {
                    lost = n;
                }
                else if (n > 0)
                {
                    _ring.Add(new Chunk(data, n));
                    _sent += n;
                }
            }
        }
        if (lost > 0)
        {
            Lose(lost);
            return;
        }
        Signal();
        await BackpressureAsync(cancellationToken).ConfigureAwait(false);
    }

    public ValueTask SendAudioAsync(float[] samples, CancellationToken cancellationToken = default)
    {
        var bytes = new byte[samples.Length * 4];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        return SendAudioAsync(bytes, cancellationToken);
    }

    public async Task SendAudioAsync(IAsyncEnumerable<ReadOnlyMemory<byte>> audio, bool eof = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(audio);
        await foreach (var chunk in audio.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (IsOver) return;
            await SendAudioAsync(chunk, cancellationToken).ConfigureAwait(false);
        }
        if (eof) await EofAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SendAudioAsync(Stream audio, int chunkBytes = 6400, bool eof = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(audio);
        if (_opus) throw new InvalidOperationException("an Opus session takes one packet per SendAudioAsync call, not a stream");
        var size = Math.Max(4, chunkBytes);
        var buf = new byte[size];
        while (!IsOver)
        {
            var n = await ReadFullAsync(audio, buf, cancellationToken).ConfigureAwait(false);
            if (n == 0) break;
            await SendAudioAsync(buf.AsMemory(0, n), cancellationToken).ConfigureAwait(false);
        }
        if (eof) await EofAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> ReadFullAsync(Stream s, byte[] buf, CancellationToken ct)
    {
        var got = 0;
        while (got < buf.Length)
        {
            var n = await s.ReadAsync(buf.AsMemory(got), ct).ConfigureAwait(false);
            if (n == 0) break;
            got += n;
        }
        return got;
    }

    private bool IsOver
    {
        get
        {
            lock (_lock) return _closed || _error is not null || DoneReason is not null;
        }
    }

    private async ValueTask BackpressureAsync(CancellationToken ct)
    {
        while (true)
        {
            lock (_lock)
            {
                if (_closed || _error is not null || DoneReason is not null || _holding || _sent - _pos <= FileWindowBytes) return;
            }
            await Task.Delay(5, ct).ConfigureAwait(false);
        }
    }

    private void Lose(long n)
    {
        if (n <= 0 || _o.OnAudioLost is null) return;
        try
        {
            _o.OnAudioLost(n);
        }
        catch (Exception)
        {
        }
    }

    private void QueueText(string body)
    {
        lock (_lock)
        {
            if (_closed) return;
            var at = _sent;
            var i = _texts.Count;
            while (i > 0 && _texts[i - 1].At > at) i--;
            _texts.Insert(i, new Text(at, body));
        }
        Signal();
    }

    public Task EofAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        QueueText("{\"type\":\"eof\"}");
        return Task.CompletedTask;
    }

    public Task UpdateAsync(string? latencyMode = null, string? spokenLanguage = null, string? speakerLabels = null, IReadOnlyList<string>? translate = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var frame = new Dictionary<string, object> { ["type"] = "session.update" };
        if (latencyMode is not null) frame["latencyMode"] = latencyMode;
        if (spokenLanguage is not null) frame["spokenLanguage"] = spokenLanguage;
        if (speakerLabels is not null) frame["speakerLabels"] = speakerLabels;
        if (translate is not null) frame["translate"] = translate;
        QueueText(JsonSerializer.Serialize(frame, VocalStackJson.Options));
        return Task.CompletedTask;
    }

    public Task CancelAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        QueueText("{\"type\":\"cancel\"}");
        return Task.CompletedTask;
    }

    private async Task WriteLoopAsync()
    {
        var token = _closing.Token;
        while (true)
        {
            try
            {
                await _wake.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            while (true)
            {
                WebSocket ws;
                long gen;
                Text? text = null;
                ReadOnlyMemory<byte> bytes = default;
                long end = 0;
                lock (_lock)
                {
                    if (_closed || _error is not null || _ended) return;
                    if (_holding) break;
                    ws = _ws;
                    gen = _gen;
                    foreach (var t in _texts)
                    {
                        if (t.Done) continue;
                        if (t.At <= _pos) text = t;
                        break;
                    }
                    if (text is null)
                    {
                        if (_pos >= _sent) break;
                        long nextText = long.MaxValue;
                        foreach (var t in _texts)
                        {
                            if (!t.Done)
                            {
                                nextText = t.At;
                                break;
                            }
                        }
                        var off = _ringStart;
                        Chunk? chunk = null;
                        foreach (var c in _ring)
                        {
                            if (off + c.Pcm > _pos)
                            {
                                chunk = c;
                                break;
                            }
                            off += c.Pcm;
                        }
                        if (chunk is null) break;
                        if (_opus)
                        {
                            bytes = chunk.Data;
                            end = off + chunk.Pcm;
                        }
                        else
                        {
                            var from = (int)(_pos - off);
                            var to = (int)Math.Min(chunk.Pcm, Math.Max(from + 1, nextText - off));
                            if (nextText <= _pos) break;
                            bytes = chunk.Data.AsMemory(from, to - from);
                            end = off + to;
                        }
                        _started = Math.Max(_started, end);
                    }
                }
                try
                {
                    if (text is not null)
                    {
                        await ws.SendAsync(System.Text.Encoding.UTF8.GetBytes(text.Body), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
                    }
                    else
                    {
                        await ws.SendAsync(bytes, WebSocketMessageType.Binary, true, token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception e) when (e is WebSocketException or IOException or ObjectDisposedException or InvalidOperationException)
                {
                    break;
                }
                lock (_lock)
                {
                    if (gen != _gen) continue;
                    if (text is not null) text.Done = true;
                    else _pos = Math.Max(_pos, end);
                    Trim();
                }
            }
        }
    }

    private void Trim()
    {
        long floor = _holding ? _pos : Math.Min(_sent - _ringBytes, _pos);
        if (_file is not null) floor = _pos;
        if (_kept is { } k) floor = Math.Min(floor, k);
        var drop = 0;
        while (drop < _ring.Count && _ringStart + _ring[drop].Pcm <= floor)
        {
            _ringStart += _ring[drop].Pcm;
            drop++;
        }
        if (drop > 0) _ring.RemoveRange(0, drop);
        var done = 0;
        foreach (var t in _texts)
        {
            if (!t.Done) break;
            done++;
        }
        var cut = 0;
        while (cut < done)
        {
            var t = _texts[cut];
            if (_file is not null)
            {
                if (done - cut <= FileFrames) break;
                _framesGone = Math.Max(_framesGone, t.At);
            }
            else if (done - cut <= KeptFrames || (t.At >= _ringStart && done - cut <= LiveFrames))
            {
                break;
            }
            cut++;
        }
        if (cut > 0) _texts.RemoveRange(0, cut);
    }

    private void Watch()
    {
        var every = _o.Heartbeat && _ready?.HeartbeatS is { } h && h > 0 ? (double)h : 0;
        if (every <= 0) return;
        var gen = _gen;
        var ws = _ws;
        var dead = every * HeartbeatsMissed;
        var tick = Math.Min(1.0, Math.Max(0.01, dead / 12));
        var late = Math.Min(2.0, every / 2);
        _heardAt = Now;
        _ = Task.Run(async () =>
        {
            var last = Now;
            while (true)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(tick), _closing.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                lock (_lock)
                {
                    if (gen != _gen || _closed || _error is not null || DoneReason is not null || _holding) return;
                    var now = Now;
                    var cameLate = now - last > tick + late;
                    last = now;
                    if (cameLate)
                    {
                        _heardAt = now;
                        continue;
                    }
                    if (now - _heardAt < dead) continue;
                    _wentSilent = true;
                }
                ws.Abort();
                return;
            }
        });
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (true)
            {
                WebSocket ws;
                lock (_lock)
                {
                    if (_closed || _error is not null || DoneReason is not null) break;
                    ws = _ws;
                }
                Message msg;
                CloseInfo? lostWith = null;
                var dropped = false;
                try
                {
                    msg = await ReceiveAsync(ws, _closing.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_closing.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception e) when (e is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException)
                {
                    msg = default;
                    dropped = true;
                }
                if (!dropped && msg.Close is null)
                {
                    lock (_lock) _heardAt = Now;
                    if (msg.Text is not null && Take(msg.Text)) break;
                    continue;
                }
                lostWith = msg.Close;
                bool silent;
                lock (_lock)
                {
                    if (_closed || _error is not null || DoneReason is not null) break;
                    silent = _wentSilent;
                    _wentSilent = false;
                }
                try
                {
                    ws.Abort();
                }
                catch (Exception)
                {
                }
                await NextSocketAsync(lostWith, silent).ConfigureAwait(false);
            }
        }
        catch (VocalStackException e)
        {
            Fail(e);
        }
        catch (Exception e)
        {
            Fail(new VocalStackException("engine_lost", $"the realtime session failed: {e.Message}", retryable: true, innerException: e));
        }
        finally
        {
            Finish();
        }
    }

    private bool Take(string text)
    {
        var frame = ParseFrame(text);
        if (frame is null) return false;
        Hand(_o.OnFrame, frame);
        if (frame is UnknownServerFrame u) frame = Lenient(u);
        switch (frame)
        {
            case TranscriptCommitted c:
                lock (_lock)
                {
                    if (c.Segment.Seq >= 0) _lastSeq = _lastSeq is { } l ? Math.Max(l, c.Segment.Seq) : c.Segment.Seq;
                }
                _events.Writer.TryWrite(frame);
                return false;
            case SessionDone done:
                lock (_lock)
                {
                    DoneReason = done.Reason;
                    Stats = done.Stats;
                }
                return true;
            case ErrorFrame err:
                long lost;
                lock (_lock)
                {
                    lost = _holding && !_closed && DoneReason is null ? Waiting() : 0;
                    _error ??= new VocalStackException(err.Code, err.Message, err.Retryable);
                }
                Lose(lost);
                return true;
            default:
                if (frame.TypeTag.StartsWith("transcript.", StringComparison.Ordinal)) _events.Writer.TryWrite(frame);
                return false;
        }
    }

    private static ServerFrame Lenient(UnknownServerFrame u)
    {
        var raw = u.Raw;
        string? Str(string k) => raw.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        return u.TypeTag switch
        {
            "error" => new ErrorFrame
            {
                Code = Str("code") ?? "internal",
                Message = Str("message") ?? Str("code") ?? "the server reported an error",
                Retryable = raw.TryGetProperty("retryable", out var r) && r.ValueKind == JsonValueKind.True,
            },
            "session.done" => new SessionDone { Reason = Str("reason") ?? "" },
            _ => u,
        };
    }

    private long Waiting()
    {
        if (_file is not null) return 0;
        return Math.Max(0, _sent - _pos);
    }

    private async Task NextSocketAsync(CloseInfo? close, bool silent)
    {
        try
        {
            if (close is { Status: RestartClose } restart)
            {
                Hold(restart.Reason, true, false);
                await ReconnectAsync().ConfigureAwait(false);
                return;
            }
            bool young;
            lock (_lock) young = Now - _openedAt < SteadyS;
            if (close is null && (!young || _earlyRecoveries < EarlyRecoveries))
            {
                if (young) _earlyRecoveries++;
                Hold(null, false, !_wholeFile || silent);
                await RecoverAsync().ConfigureAwait(false);
                return;
            }
            throw VocalStackException.EngineLost(close?.Status);
        }
        catch (VocalStackException e)
        {
            long lost;
            lock (_lock)
            {
                lost = Waiting();
                if (_closed) return;
                _error ??= e;
            }
            Lose(lost);
            throw;
        }
    }

    private void Hold(string? reason, bool restart, bool silent)
    {
        long lost = 0;
        VocalStackException? gone = null;
        lock (_lock)
        {
            var taken = restart ? TakenFrom(reason) : null;
            var valid = taken is { } tk && _base + tk <= _started;
            var whole = !valid && _wholeFile && _file is not null;
            var start = valid ? _base + taken!.Value : whole ? _file!.Origin : _pos;
            if ((valid || whole) && _file is not null && _file.Reread && start <= _framesGone)
            {
                gone = FramesGone();
            }
            else
            {
                if (valid || whole)
                    foreach (var t in _texts)
                        if (t.At >= start) t.Done = false;
                if (_file is not null)
                {
                    if (start < _ringStart || start > _sent)
                    {
                        _ring.Clear();
                        _ringStart = start;
                        _sent = start;
                        _file.RewindTo = start;
                    }
                }
                else if (start < _ringStart)
                {
                    lost = _ringStart - start;
                    start = _ringStart;
                }
                if (_opus && _file is null)
                {
                    start = _ringStart + (start - _ringStart) / OpusPacketBytes * OpusPacketBytes;
                    if (valid) start = Math.Max(_ringStart, start - OpusPacketBytes);
                }
                _resume = valid ? start - _base : null;
                _pos = start;
                _holding = true;
                _gen++;
                var keeps = silent && !valid && _file is null && _ringBytes > 0;
                _kept = keeps ? Math.Min(start, Math.Max(_ringStart, _base)) : null;
                Trim();
            }
        }
        if (gone is not null) throw gone;
        Lose(lost);
    }

    private string NextUrl()
    {
        lock (_lock)
        {
            var url = WithResend(_streamUrl, _ringBytes * 1000.0 / _bytesPerSecond);
            if (_refile) url = WithQuery(url, "refile", "1");
            if (_o.Heartbeat) url = WithQuery(url, "heartbeat", "1");
            if (_kept is { } k && _resume is null) url = WithQuery(url, "kept_from", (k - _base).ToString(CultureInfo.InvariantCulture));
            if (_resume is { } r) url = WithQuery(url, "resume_from", r.ToString(CultureInfo.InvariantCulture));
            if (_lastSeq is { } s && !_wholeFile) url = WithQuery(url, "last_seq", s.ToString(CultureInfo.InvariantCulture));
            return url;
        }
    }

    private async Task<bool> WaitAsync(double seconds)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, seconds)), _closing.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        lock (_lock) return !_closed && _error is null;
    }

    private async Task<Opened?> OpenAgainAsync(double? withinS)
    {
        var deadline = withinS is { } w ? TimeSpan.FromSeconds(Math.Min(_readyDeadline.TotalSeconds, Math.Max(LastTryS, w))) : _readyDeadline;
        try
        {
            var opened = await OpenReadyAsync(_http, NextUrl(), deadline, _o.OnFrame, _closing.Token).ConfigureAwait(false);
            lock (_lock)
            {
                if (!_closed && _error is null) return opened;
            }
            opened.Socket.Abort();
            opened.Socket.Dispose();
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (VocalStackException)
        {
            lock (_lock)
            {
                if (_closed || _error is not null) return null;
            }
            throw;
        }
    }

    private async Task ReconnectAsync()
    {
        lock (_lock)
        {
            if (Now - _openedAt >= SteadyS) _reconnects = 0;
        }
        var again = 0;
        double? wait = null;
        double? until = null;
        var last = false;
        while (true)
        {
            lock (_lock)
            {
                if (_closed || _error is not null) return;
            }
            if (wait is null)
            {
                if (_reconnects >= RestartTries) break;
                wait = Jittered(Math.Pow(2, _reconnects));
                _reconnects++;
            }
            if (!await WaitAsync(wait.Value).ConfigureAwait(false)) return;
            wait = null;
            Opened? opened;
            try
            {
                opened = await OpenAgainAsync(until is { } u ? u - Now : null).ConfigureAwait(false);
            }
            catch (VocalStackException e)
            {
                if (!e.Retryable) throw;
                if (last || (until is { } u0 && Now >= u0)) break;
                if (!e.Answered) continue;
                var asked = e.AskedWait is { } aw && aw > TimeSpan.Zero ? aw.TotalSeconds : (double?)null;
                if (asked is null && again >= LostWaitsS.Length) break;
                until ??= Now + RefusedTotalS;
                var left = until.Value - Now;
                if (left <= 0) break;
                if (asked is null)
                {
                    wait = Jittered(LostWaitsS[again]);
                    again++;
                }
                else
                {
                    wait = asked.Value * (1 + Random.Shared.NextDouble() * Jitter);
                }
                last = wait >= left;
                wait = Math.Min(left, wait.Value);
                continue;
            }
            if (opened is null) return;
            Resume(opened);
            return;
        }
        lock (_lock)
        {
            if (_closed || _error is not null) return;
        }
        throw VocalStackException.EngineLost(RestartClose);
    }

    private async Task RecoverAsync()
    {
        var until = Now + LostTotalS;
        var unanswered = 0;
        double? after = null;
        foreach (var step in LostWaitsS)
        {
            var wait = after ?? step;
            after = null;
            var left = until - Now;
            if (left <= 0) break;
            if (!await WaitAsync(Math.Min(left, Jittered(wait))).ConfigureAwait(false)) return;
            Opened? opened;
            try
            {
                opened = await OpenAgainAsync(until - Now).ConfigureAwait(false);
            }
            catch (VocalStackException e)
            {
                if (!e.Retryable) break;
                if (e.Answered) continue;
                if (!e.Unanswered) break;
                if (unanswered >= LostUnansweredWaitsS.Length) break;
                after = LostUnansweredWaitsS[unanswered];
                unanswered++;
                continue;
            }
            if (opened is null) return;
            Resume(opened);
            return;
        }
        lock (_lock)
        {
            if (_closed || _error is not null) return;
        }
        throw VocalStackException.EngineLost();
    }

    private void Resume(Opened opened)
    {
        lock (_lock)
        {
            if (_wholeFile && _resume is null) _events.Writer.TryWrite(new Rerun());
            var start = _pos;
            var kept = _kept;
            _kept = null;
            if (kept is { } k && _resume is null && opened.Ready?.ResumeFrom is { } again && again >= 0)
            {
                var at = Math.Max(_base + again, k);
                if (at < start)
                {
                    foreach (var t in _texts)
                        if (t.At >= at) t.Done = false;
                    start = at;
                }
            }
            foreach (var t in _texts)
                if (t.At < start) t.Done = true;
            _ws = opened.Socket;
            _ready = opened.Ready;
            _openedAt = Now;
            _heardAt = Now;
            _gen++;
            _pos = start;
            _base = start;
            _started = start;
            _resume = null;
            _holding = false;
            Trim();
            if (_file is not null) _file.Wake();
        }
        Watch();
        Signal();
    }

    private void Fail(VocalStackException err)
    {
        long lost;
        bool failed;
        lock (_lock)
        {
            lost = Waiting();
            failed = _error is null && !_closed && DoneReason is null;
            if (failed) _error = err;
        }
        if (failed) Lose(lost);
    }

    private void Finish()
    {
        WebSocket ws;
        VocalStackException? err;
        lock (_lock)
        {
            _ended = true;
            ws = _ws;
            err = _closed ? null : _error;
        }
        _file?.Wake();
        Signal();
        if (err is not null) _events.Writer.TryComplete(err);
        else _events.Writer.TryComplete();
        if (DoneReason is not null)
        {
            _ = CloseQuietlyAsync(ws);
        }
        else
        {
            try
            {
                ws.Abort();
            }
            catch (Exception)
            {
            }
        }
    }

    private static async Task CloseQuietlyAsync(WebSocket ws)
    {
        try
        {
            using var c = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", c.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
        finally
        {
            ws.Abort();
            ws.Dispose();
        }
    }

    public async Task CloseAsync()
    {
        WebSocket ws;
        lock (_lock)
        {
            if (_closed) return;
            _closed = true;
            ws = _ws;
        }
        _closing.Cancel();
        _file?.Wake();
        _events.Writer.TryComplete();
        await CloseQuietlyAsync(ws).ConfigureAwait(false);
        try
        {
            if (_reader is not null) await _reader.ConfigureAwait(false);
            if (_writer is not null) await _writer.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    public async ValueTask DisposeAsync() => await CloseAsync().ConfigureAwait(false);

    public void Dispose() => CloseAsync().GetAwaiter().GetResult();

    public IAsyncEnumerator<ServerFrame> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _enumerated, 1) == 1)
            throw new InvalidOperationException("a realtime session can be read by one reader at a time");
        return Events(cancellationToken);
    }

    private async IAsyncEnumerator<ServerFrame> Events(CancellationToken ct)
    {
        try
        {
            var reader = _events.Reader;
            while (true)
            {
                bool more;
                try
                {
                    more = await reader.WaitToReadAsync(ct).ConfigureAwait(false);
                }
                catch (VocalStackException)
                {
                    throw;
                }
                catch (ChannelClosedException e) when (e.InnerException is VocalStackException v)
                {
                    throw v;
                }
                if (!more)
                {
                    await reader.Completion.ConfigureAwait(false);
                    yield break;
                }
                while (reader.TryRead(out var frame))
                {
                    if (frame is Rerun)
                    {
                        Reruns++;
                        continue;
                    }
                    yield return frame;
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _enumerated, 0);
        }
    }

    public Task PaceAsync(ReadOnlyMemory<byte> pcm, TimeSpan? chunk = null, double speed = 1.0, CancellationToken cancellationToken = default) =>
        RealtimeResource.PaceAsync(this, pcm, chunk, speed, cancellationToken);

    public async Task<RealtimeTranscript> CollectAsync(Action<CommittedSegment>? onCommit = null, Action<TranscriptProgress>? onProgress = null, CancellationToken cancellationToken = default)
    {
        var segments = new List<CommittedSegment>();
        var run = Reruns;
        await foreach (var ev in this.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (Reruns != run)
            {
                run = Reruns;
                segments.Clear();
            }
            if (ev is TranscriptCommitted c)
            {
                var at = segments.FindIndex(s => s.Seq == c.Segment.Seq);
                if (at < 0) segments.Add(c.Segment);
                else segments[at] = c.Segment;
                onCommit?.Invoke(c.Segment);
            }
            else if (ev is TranscriptProgress p)
            {
                onProgress?.Invoke(p);
            }
        }
        return new RealtimeTranscript(segments, DoneReason, Stats);
    }

    private static VocalStackException FramesGone() => new(
        "engine_lost",
        $"The server restarted while the file was being sent and asked for it again from a byte before control frames that are no longer kept (the newest {FileFrames.ToString(CultureInfo.InvariantCulture)} are); send the file again in a new realtime session.",
        retryable: true);
}
