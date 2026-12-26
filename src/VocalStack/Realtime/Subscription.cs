using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using VocalStack.Models;

namespace VocalStack;

public sealed record SubscribeOptions
{
    public string? Lang { get; init; }
    public string? ListenerToken { get; init; }
    public string? ShareCode { get; init; }
    public bool AsOwner { get; init; } = true;
    public bool Audio { get; init; }
    public bool Background { get; init; }
    public long? Since { get; init; }
    public IReadOnlyList<TimeSpan>? CatchUpWaits { get; init; }
    public TimeSpan CatchUpGiveUpAfter { get; init; } = TimeSpan.FromSeconds(60);
    public int MostHeld { get; init; } = 5000;
    public TimeSpan ReadyTimeout { get; init; } = TimeSpan.FromSeconds(15);
}

public abstract record SubscriptionEvent;

public sealed record SubscriptionSnapshot(TranscriptSnapshot Snapshot, string Reason) : SubscriptionEvent;

public sealed record SubscriptionFrame(JsonElement Raw, string Type, long? Seq) : SubscriptionEvent
{
    public ServerFrame? AsServerFrame() => ServerFrame.KnownTags.Contains(Type) ? Raw.Deserialize<ServerFrame>(VocalStackJson.Options) : null;

    public SubscriberFrame? AsSubscriberFrame() => SubscriberFrame.KnownTags.Contains(Type) ? Raw.Deserialize<SubscriberFrame>(VocalStackJson.Options) : null;
}

public sealed record SubscriptionAudio(byte[] Bytes) : SubscriptionEvent;

public sealed record SubscriptionClosed(string? Reason) : SubscriptionEvent;

public sealed class Subscription : IAsyncEnumerable<SubscriptionEvent>, IAsyncDisposable, IDisposable
{
    public const string CatchUpFailed = "catch-up failed";
    private static readonly TimeSpan[] DefaultWaits = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(16), TimeSpan.FromSeconds(30)];

    private readonly object _lock = new();
    private readonly WebSocket _ws;
    private readonly SubscribeOptions _o;
    private readonly Func<long?, CancellationToken, Task<TranscriptSnapshot>> _snap;
    private readonly Channel<SubscriptionEvent> _events = Channel.CreateUnbounded<SubscriptionEvent>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _closing = new();
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private List<(long? Seq, JsonElement Frame)>? _buffering = new();
    private bool _closed;
    private bool _saidClosed;
    private bool _gone;
    private int _replaying;
    private string? _goneWhy;

    private Subscription(string transcriptionId, WebSocket ws, SubscribeOptions o, Func<long?, CancellationToken, Task<TranscriptSnapshot>> snap)
    {
        TranscriptionId = transcriptionId;
        _ws = ws;
        _o = o;
        _snap = snap;
    }

    public string TranscriptionId { get; }

    public long Cursor { get; private set; } = -1;

    public TranscriptSnapshot? Snapshot { get; private set; }

    public IReadOnlyList<string> Sealed { get; private set; } = [];

    internal static async Task<Subscription> OpenAsync(
        string transcriptionId,
        HttpClient http,
        string url,
        IReadOnlyDictionary<string, string> headers,
        SubscribeOptions o,
        Func<long?, CancellationToken, Task<TranscriptSnapshot>> snap,
        CancellationToken ct)
    {
        var ws = await WebSocketOpener.OpenAsync(http, url, headers, o.ReadyTimeout, ct).ConfigureAwait(false);
        var sub = new Subscription(transcriptionId, ws, o, snap);
        _ = Task.Run(sub.ReadLoopAsync);
        try
        {
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                cts.CancelAfter(o.ReadyTimeout);
                using (cts.Token.Register(() => sub._ready.TrySetException(new VocalStackException("engine_unavailable", "no subscribe.ready", retryable: true))))
                    await sub._ready.Task.ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            if (o.Audio) await sub.SetAudioAsync(true, ct).ConfigureAwait(false);
            if (o.Background) await sub.SetBackgroundAsync(true, ct).ConfigureAwait(false);
            if (o.Since is { } since && since >= 0)
            {
                sub.Cursor = since;
                await sub.ResnapshotAsync("gap", ct).ConfigureAwait(false);
                if (sub.Snapshot is null) throw new VocalStackException("engine_unavailable", "socket closed before the catch-up", retryable: true);
            }
            else
            {
                await sub.ResnapshotAsync("initial", ct).ConfigureAwait(false);
            }
        }
        catch
        {
            await sub.CloseAsync().ConfigureAwait(false);
            throw;
        }
        return sub;
    }

    private async Task ReadLoopAsync()
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        string? reason = null;
        try
        {
            while (true)
            {
                var r = await _ws.ReceiveAsync(buffer.AsMemory(), _closing.Token).ConfigureAwait(false);
                if (r.MessageType == WebSocketMessageType.Close)
                {
                    reason = _ws.CloseStatusDescription;
                    break;
                }
                ms.Write(buffer, 0, r.Count);
                if (!r.EndOfMessage) continue;
                var data = ms.ToArray();
                ms.SetLength(0);
                if (r.MessageType == WebSocketMessageType.Binary)
                {
                    Push(new SubscriptionAudio(data));
                    continue;
                }
                JsonElement frame;
                try
                {
                    using var doc = JsonDocument.Parse(data);
                    frame = doc.RootElement.Clone();
                }
                catch (JsonException)
                {
                    continue;
                }
                if (frame.ValueKind != JsonValueKind.Object) continue;
                var type = frame.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                if (type == "subscribe.ready" && !_ready.Task.IsCompleted)
                {
                    if (frame.TryGetProperty("sealed", out var s) && s.ValueKind == JsonValueKind.Array)
                        Sealed = s.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList();
                    _ready.TrySetResult();
                    continue;
                }
                OnFrame(frame);
            }
        }
        catch (Exception e) when (e is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
        _ready.TrySetException(new VocalStackException("engine_unavailable", "socket closed before subscribe.ready", retryable: true));
        lock (_lock)
        {
            if (_ready.Task.IsCompletedSuccessfully && (_buffering is not null || _replaying > 0) && !_closed)
            {
                _gone = true;
                _goneWhy = reason;
                return;
            }
        }
        SayClosed(reason);
        lock (_lock) _closed = true;
        _events.Writer.TryComplete();
    }

    private void SayClosed(string? reason)
    {
        lock (_lock)
        {
            if (_saidClosed) return;
            _saidClosed = true;
        }
        Push(new SubscriptionClosed(reason));
    }

    private void Push(SubscriptionEvent ev) => _events.Writer.TryWrite(ev);

    private static long? SeqOf(JsonElement frame)
    {
        if (frame.TryGetProperty("cursor", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt64(out var cv)) return cv;
        if (frame.TryGetProperty("seq", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var sv)) return sv;
        return null;
    }

    private void OnFrame(JsonElement frame)
    {
        var startCatchUp = false;
        var giveUp = false;
        SubscriptionFrame? push = null;
        lock (_lock)
        {
            if (_closed) return;
            var seq = SeqOf(frame);
            if (_buffering is not null)
            {
                if (_buffering.Count >= _o.MostHeld) giveUp = true;
                else _buffering.Add((seq, frame));
            }
            else if (seq is { } n && n <= Cursor)
            {
                return;
            }
            else if (seq is { } m && m > Cursor + 1)
            {
                _buffering = [(seq, frame)];
                startCatchUp = true;
            }
            else
            {
                if (seq is { } k) Cursor = k;
                var type = frame.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
                if (seq is not null && type == "noop") return;
                push = new SubscriptionFrame(frame, type, seq);
            }
        }
        if (giveUp) _ = GiveUpAsync();
        if (startCatchUp) _ = Task.Run(CatchUpAsync);
        if (push is not null) Push(push);
    }

    private async Task GiveUpAsync()
    {
        lock (_lock)
        {
            if (_closed) return;
            _buffering = null;
        }
        SayClosed(CatchUpFailed);
        await CloseAsync().ConfigureAwait(false);
    }

    private async Task CatchUpAsync()
    {
        var waits = _o.CatchUpWaits is { Count: > 0 } w ? w : DefaultWaits;
        var until = DateTimeOffset.UtcNow + _o.CatchUpGiveUpAfter;
        for (var n = 0; ; n++)
        {
            lock (_lock)
            {
                if (_closed) return;
            }
            try
            {
                await ResnapshotAsync("gap", _closing.Token).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (VocalStackException e)
            {
                if (RefusedForGood(e)) break;
                var wait = waits[Math.Min(n, waits.Count - 1)];
                if (e.RetryAfter is { } asked && asked > wait) wait = asked;
                if (DateTimeOffset.UtcNow + wait > until) break;
                try
                {
                    await Task.Delay(wait, _closing.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
        await GiveUpAsync().ConfigureAwait(false);
    }

    private static bool RefusedForGood(VocalStackException e) =>
        !e.Retryable && e.Status is int s && s >= 400 && s < 500 && s != 408 && s != 429;

    private async Task ResnapshotAsync(string reason, CancellationToken ct)
    {
        long? after;
        lock (_lock) after = reason == "gap" ? Cursor : null;
        var snap = await _snap(after, ct).ConfigureAwait(false);
        List<(long? Seq, JsonElement Frame)> held;
        lock (_lock)
        {
            if (_closed && reason == "gap") return;
            Snapshot = reason == "initial" || Snapshot is null ? snap : Merge(Snapshot, snap);
            Cursor = Math.Max(Cursor, snap.LastSeq);
            held = _buffering ?? new();
            _buffering = null;
            _replaying++;
        }
        Push(new SubscriptionSnapshot(snap, reason));
        foreach (var (_, frame) in held) OnFrame(frame);
        bool finish;
        lock (_lock)
        {
            _replaying--;
            finish = _gone && _buffering is null && _replaying == 0 && !_closed;
        }
        if (!finish) return;
        SayClosed(_goneWhy);
        lock (_lock) _closed = true;
        _events.Writer.TryComplete();
    }

    private static TranscriptSnapshot Merge(TranscriptSnapshot b, TranscriptSnapshot d)
    {
        var segs = new SortedDictionary<long, SegmentView>();
        foreach (var s in b.Segments) segs[s.Seq] = s;
        foreach (var s in d.Segments) segs[s.Seq] = s;
        var sents = new SortedDictionary<long, SentenceView>();
        foreach (var s in b.Sentences) sents[s.SentenceId] = s;
        foreach (var s in d.Sentences) sents[s.SentenceId] = s;
        return d with
        {
            Segments = segs.Values.ToList(),
            Sentences = sents.Values.ToList(),
            Speakers = d.Speakers.Count > 0 ? d.Speakers : b.Speakers,
            Spans = d.Spans.Count > 0 ? d.Spans : b.Spans,
        };
    }

    public Task SetLanguageAsync(string? lang, CancellationToken cancellationToken = default) =>
        SendAsync(new Dictionary<string, object> { ["type"] = "subscribe.update", ["lang"] = lang ?? "none" }, cancellationToken);

    public Task SetAudioAsync(bool enabled, CancellationToken cancellationToken = default) =>
        SendAsync(new Dictionary<string, object> { ["type"] = "subscribe.update", ["audio"] = enabled }, cancellationToken);

    public Task SetBackgroundAsync(bool enabled, CancellationToken cancellationToken = default) =>
        SendAsync(new Dictionary<string, object> { ["type"] = "subscribe.update", ["background"] = enabled }, cancellationToken);

    public Task AskBackgroundAsync(double fromS, CancellationToken cancellationToken = default) =>
        double.IsFinite(fromS) && fromS >= 0
            ? SendAsync(new Dictionary<string, object> { ["type"] = "subscribe.update", ["backgroundFromS"] = fromS }, cancellationToken)
            : Task.CompletedTask;

    public Task AskVoiceFromAsync(long sentenceId, CancellationToken cancellationToken = default) =>
        sentenceId >= 0
            ? SendAsync(new Dictionary<string, object> { ["type"] = "subscribe.update", ["voiceFromSentenceId"] = sentenceId }, cancellationToken)
            : Task.CompletedTask;

    private async Task SendAsync(object frame, CancellationToken ct)
    {
        if (_ws.State != WebSocketState.Open) return;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(frame, VocalStackJson.Options);
        await _send.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is WebSocketException or IOException)
        {
        }
        finally
        {
            _send.Release();
        }
    }

    public async Task CloseAsync()
    {
        lock (_lock)
        {
            if (_closed && _ws.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
            _closed = true;
        }
        try
        {
            if (_ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var c = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", c.Token).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is WebSocketException or IOException or OperationCanceledException)
        {
        }
        finally
        {
            _closing.Cancel();
            _ws.Abort();
            _events.Writer.TryComplete();
        }
    }

    public async ValueTask DisposeAsync() => await CloseAsync().ConfigureAwait(false);

    public void Dispose() => CloseAsync().GetAwaiter().GetResult();

    public async IAsyncEnumerator<SubscriptionEvent> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        var reader = _events.Reader;
        while (await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (reader.TryRead(out var ev)) yield return ev;
        }
    }
}
