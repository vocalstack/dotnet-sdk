using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VocalStack.Models;

namespace VocalStack;

public sealed class RealtimeTranscript
{
    public RealtimeTranscript(IReadOnlyList<CommittedSegment> segments, string? doneReason, SessionStats? stats)
    {
        Segments = segments;
        DoneReason = doneReason;
        Stats = stats;
    }

    public IReadOnlyList<CommittedSegment> Segments { get; }

    public string? DoneReason { get; }

    public SessionStats? Stats { get; }

    public string Text => string.Join(" ", Segments.Select(s => s.Text));

    public override string ToString() =>
        $"RealtimeTranscript(Segments={Segments.Count}, DoneReason={DoneReason ?? "none"}{(Stats is null ? "" : $", Realtime={Stats.RealtimeFactor}x")})";
}

public sealed class RealtimeResource
{
    private readonly Transport _t;

    internal RealtimeResource(Transport t) => _t = t;

    public Task<CreateSessionResponse> CreateSessionAsync(SessionOptions options, string? idempotencyKey = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return _t.SendAsync<CreateSessionResponse>(Request.Post("/v1/realtime/sessions", options) with { IdempotencyKey = idempotencyKey }, cancellationToken);
    }

    public async Task<RealtimeSession> ConnectAsync(SessionOptions? options = null, RealtimeConnectOptions? connect = null, CancellationToken cancellationToken = default)
    {
        options ??= new SessionOptions();
        var wantsOpus = options.Audio?.Encoding == AudioEncoding.Opus;
        CreateSessionResponse created;
        try
        {
            created = await CreateSessionAsync(options, null, cancellationToken).ConfigureAwait(false);
        }
        catch (VocalStackException e) when (wantsOpus && e.Code == "invalid_options")
        {
            options = options with { Audio = null };
            wantsOpus = false;
            created = await CreateSessionAsync(options, null, cancellationToken).ConfigureAwait(false);
        }
        var c = (connect ?? new RealtimeConnectOptions()).Copy();
        c.ReadyDeadline ??= _t.ReadyDeadline;
        c.InputKind ??= options.Input?.Kind;
        c.BytesPerSecond = BytesPerSecond(options);
        if (c.ResendBufferBytes is null && c.InputKind is not ("file" or "url"))
            c.ResendBufferBytes = (long)Math.Ceiling(c.BytesPerSecond * c.ResendBuffer.TotalSeconds);
        c.Opus = wantsOpus;
        return await RealtimeSession.ConnectAsync(_t.Http, created.SessionId, created.StreamUrl, c, cancellationToken).ConfigureAwait(false);
    }

    public static int BytesPerSecond(SessionOptions? options)
    {
        var rate = options?.Audio?.SampleRate ?? 16000;
        var channels = options?.Audio?.Channels ?? 1;
        return (int)(rate * channels * 4);
    }

    public Task<Capabilities> CapabilitiesAsync(CancellationToken cancellationToken = default) =>
        _t.SendAsync<Capabilities>(Request.Get("/v1/realtime/capabilities"), cancellationToken);

    public Task WarmAsync(string clientKind, bool canStart, string? spokenLanguage = null, CancellationToken cancellationToken = default) =>
        _t.SendAsync(Request.Post("/v1/realtime/warm", new WarmRequest { ClientKind = clientKind, CanStart = canStart, SpokenLanguage = spokenLanguage }), cancellationToken);

    public async Task<RealtimeTranscript> TranscribeFileAsync(string path, SessionOptions? options = null, Action<CommittedSegment>? onCommit = null, Action<TranscriptProgress>? onProgress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        var again = File.Exists(path) && (File.GetAttributes(path) & FileAttributes.Device) == 0;
        await using var session = await ConnectAsync(FileOptions(options), new RealtimeConnectOptions { Refile = again }, cancellationToken).ConfigureAwait(false);
        await session.SendFileAsync(path, cancellationToken: cancellationToken).ConfigureAwait(false);
        return await session.CollectAsync(onCommit, onProgress, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RealtimeTranscript> TranscribeFileAsync(byte[] file, SessionOptions? options = null, Action<CommittedSegment>? onCommit = null, Action<TranscriptProgress>? onProgress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        await using var session = await ConnectAsync(FileOptions(options), new RealtimeConnectOptions { Refile = true }, cancellationToken).ConfigureAwait(false);
        await session.SendFileAsync(file, cancellationToken: cancellationToken).ConfigureAwait(false);
        return await session.CollectAsync(onCommit, onProgress, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RealtimeTranscript> TranscribeFileAsync(Stream file, SessionOptions? options = null, Action<CommittedSegment>? onCommit = null, Action<TranscriptProgress>? onProgress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        await using var session = await ConnectAsync(FileOptions(options), new RealtimeConnectOptions { Refile = file.CanSeek }, cancellationToken).ConfigureAwait(false);
        await session.SendFileAsync(file, cancellationToken: cancellationToken).ConfigureAwait(false);
        return await session.CollectAsync(onCommit, onProgress, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RealtimeTranscript> TranscribeUrlAsync(string url, SessionOptions? options = null, Action<CommittedSegment>? onCommit = null, Action<TranscriptProgress>? onProgress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(url);
        var o = (options ?? new SessionOptions()) with { Input = new InputOptions { Kind = Models.InputKind.Url, Url = url } };
        await using var session = await ConnectAsync(o, new RealtimeConnectOptions { Refile = true }, cancellationToken).ConfigureAwait(false);
        return await session.CollectAsync(onCommit, onProgress, cancellationToken).ConfigureAwait(false);
    }

    private static SessionOptions FileOptions(SessionOptions? options) =>
        (options ?? new SessionOptions()) with { Input = new InputOptions { Kind = Models.InputKind.File } };

    public static async Task PaceAsync(RealtimeSession session, ReadOnlyMemory<byte> pcm, TimeSpan? chunk = null, double speed = 1.0, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        const int bytesPerSecond = 16000 * 4;
        var size = Math.Max(4, (int)(bytesPerSecond * (chunk ?? TimeSpan.FromMilliseconds(250)).TotalSeconds) & ~3);
        var clock = Stopwatch.StartNew();
        var sentS = 0.0;
        for (var off = 0; off < pcm.Length; off += size)
        {
            var piece = pcm.Slice(off, Math.Min(size, pcm.Length - off));
            await session.SendAudioAsync(piece, cancellationToken).ConfigureAwait(false);
            sentS += piece.Length / (double)bytesPerSecond;
            var delay = sentS / speed - clock.Elapsed.TotalSeconds;
            if (delay > 0) await Task.Delay(TimeSpan.FromSeconds(delay), cancellationToken).ConfigureAwait(false);
        }
        await session.EofAsync(cancellationToken).ConfigureAwait(false);
    }
}
