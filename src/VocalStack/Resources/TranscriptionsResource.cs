using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using VocalStack.Models;

namespace VocalStack;

public sealed record TranscriptionFilter
{
    public string? Q { get; init; }
    public string? Site { get; init; }
    public string? Language { get; init; }
    public string? Kind { get; init; }
    public string? Origin { get; init; }
    public string? Tag { get; init; }
    public string? Broadcast { get; init; }
    public DateTimeOffset? CreatedAfter { get; init; }
    public DateTimeOffset? CreatedBefore { get; init; }
    public bool? Shared { get; init; }
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }

    internal Query AddTo(Query q, bool withQ = true, bool withBroadcast = true)
    {
        if (withQ) q.Add("q", Q);
        q.Add("site", Site).Add("language", Language).Add("kind", Kind).Add("origin", Origin).Add("tag", Tag);
        if (withBroadcast) q.Add("broadcast", Broadcast);
        q.Add("createdAfter", CreatedAfter).Add("createdBefore", CreatedBefore).Add("shared", Shared);
        if (Metadata is not null)
            foreach (var (k, v) in Metadata) q.Add($"metadata[{k}]", v);
        return q;
    }
}

public sealed record ExportOptions
{
    public string? Lang { get; init; }
    public string? ShareCode { get; init; }
    public string? ListenerToken { get; init; }
    public string? SpeakerLabels { get; init; }
    public string? Timestamps { get; init; }
    public double? StartS { get; init; }
    public double? EndS { get; init; }
    public bool Summary { get; init; }
}

public sealed record WaitForJobOptions
{
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan? Timeout { get; init; }
    public Action<TranscriptionJob>? OnProgress { get; init; }
}

public sealed class TranscriptionsResource : ParentResource<Transcription, UpdateTranscription>
{
    private static readonly HashSet<string> Terminal = new() { "done", "failed", "stopped", "cropping" };

    internal TranscriptionsResource(Transport t)
        : base(t, "/v1/transcriptions", "transcriptions")
    {
    }

    public Task<Transcription> GetAsync(string id, string? listenerToken, string? shareCode = null, CancellationToken cancellationToken = default) =>
        T.SendAsync<Transcription>(Request.Get(P(id), Query.Of().Listener(listenerToken, shareCode)), cancellationToken);

    public async Task<IReadOnlyList<Transcription>> ListAsync(string lifecycle, TranscriptionFilter? filter, CancellationToken cancellationToken = default) =>
        await T.AllPagesAsync<Transcription>(c => Request.Get(Base, Filtered(lifecycle, c, null, filter)), Key, cancellationToken).ConfigureAwait(false);

    public Task<IReadOnlyList<Transcription>> ListAsync(TranscriptionFilter filter, string lifecycle = Lifecycle.Active, CancellationToken cancellationToken = default) =>
        ListAsync(lifecycle, filter, cancellationToken);

    public Task<TranscriptionPage> ListPageAsync(string lifecycle = Lifecycle.Active, string? cursor = null, int? limit = null, TranscriptionFilter? filter = null, CancellationToken cancellationToken = default) =>
        T.SendAsync<TranscriptionPage>(Request.Get(Base, Filtered(lifecycle, cursor, limit, filter)), cancellationToken);

    private static Query Filtered(string lifecycle, string? cursor, int? limit, TranscriptionFilter? filter)
    {
        var q = Query.Of().Add("lifecycle", lifecycle).Add("cursor", cursor).Add("limit", limit);
        return filter is null ? q : filter.AddTo(q);
    }

    public Task<Transcription> CreateAsync(CreateTranscription transcription, string? idempotencyKey = null, CancellationToken cancellationToken = default) =>
        T.SendAsync<Transcription>(Request.Post(Base, transcription) with { IdempotencyKey = idempotencyKey }, cancellationToken);

    public async Task<Transcription> CreateAsync(FileInput file, CreateTranscription? options = null, string? idempotencyKey = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        var data = await file.ReadAllAsync(cancellationToken).ConfigureAwait(false);
        var json = JsonSerializer.Serialize(options ?? new CreateTranscription(), VocalStackJson.Options);
        var request = new Request(HttpMethod.Post, Base)
        {
            IdempotencyKey = idempotencyKey,
            Content = () =>
            {
                var form = new MultipartFormDataContent();
                form.Add(new StringContent(json), "options");
                form.Add(FileInput.Part(data, file.ContentType), "file", file.Name);
                return form;
            },
        };
        return await T.SendAsync<Transcription>(request, cancellationToken).ConfigureAwait(false);
    }

    public Task<Transcription> CreateFromUrlAsync(string url, CreateTranscription? options = null, string? idempotencyKey = null, CancellationToken cancellationToken = default) =>
        CreateAsync((options ?? new CreateTranscription()) with { Url = url }, idempotencyKey, cancellationToken);

    public Task<Transcription> CreateLiveAsync(CreateLiveTranscription transcription, string? idempotencyKey = null, CancellationToken cancellationToken = default) =>
        T.SendAsync<Transcription>(Request.Post($"{Base}/live", transcription) with { IdempotencyKey = idempotencyKey }, cancellationToken);

    public async Task<Transcription?> LookupAsync(string url, CancellationToken cancellationToken = default) =>
        (await T.SendAsync<TranscriptionLookup>(Request.Get($"{Base}/lookup", Query.Of().Add("url", url)), cancellationToken).ConfigureAwait(false)).Transcription;

    public Task<LinkProbe> ProbeAsync(string url, string? cursor = null, CancellationToken cancellationToken = default) =>
        T.SendAsync<LinkProbe>(Request.Get($"{Base}/probe", Query.Of().Add("url", url).Add("cursor", cursor)), cancellationToken);

    public Task<Transcription> AttachBroadcastAsync(string id, string broadcastId, CancellationToken cancellationToken = default) =>
        T.SendAsync<Transcription>(Request.Put(P(id, $"/broadcasts/{Transport.Seg(broadcastId)}")), cancellationToken);

    public Task<Transcription> DetachBroadcastAsync(string id, string broadcastId, CancellationToken cancellationToken = default) =>
        T.SendAsync<Transcription>(Request.Delete(P(id, $"/broadcasts/{Transport.Seg(broadcastId)}")), cancellationToken);

    public Task NameAppearanceAsync(string id, int appearance, string? name, CancellationToken cancellationToken = default) =>
        T.SendAsync(Request.Put(P(id, $"/appearances/{appearance}"), new Dictionary<string, string?> { ["name"] = name }), cancellationToken);

    public Task<PublishGrant> StartAsync(string id, StartLiveTranscription? start = null, string? idempotencyKey = null, CancellationToken cancellationToken = default) =>
        T.SendAsync<PublishGrant>(Request.Post(P(id, "/start"), start ?? new StartLiveTranscription()) with { IdempotencyKey = idempotencyKey }, cancellationToken);

    public Task<Transcription> PauseAsync(string id, CancellationToken cancellationToken = default) =>
        T.SendAsync<Transcription>(Request.Post(P(id, "/pause")), cancellationToken);

    public Task<Transcription> ResumeAsync(string id, CancellationToken cancellationToken = default) =>
        T.SendAsync<Transcription>(Request.Post(P(id, "/resume")), cancellationToken);

    public Task<Transcription> StopAsync(string id, string? reason = null, CancellationToken cancellationToken = default) =>
        T.SendAsync<Transcription>(Request.Post(P(id, "/stop"), new Dictionary<string, string?> { ["reason"] = reason }), cancellationToken);

    public Task<PublishGrant> PublishTokenAsync(string id, bool takeover = false, CancellationToken cancellationToken = default) =>
        T.SendAsync<PublishGrant>(Request.Post(P(id, "/publish-token"), new Dictionary<string, bool> { ["takeover"] = takeover }), cancellationToken);

    public async Task<RealtimeSession> PublishAsync(PublishGrant grant, RealtimeConnectOptions? connect = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(grant);
        if (string.IsNullOrEmpty(grant.StreamUrl)) throw new VocalStackException("invalid_state", "this grant has no StreamUrl");
        var c = (connect ?? new RealtimeConnectOptions()).Copy();
        c.ReadyDeadline ??= T.ReadyDeadline;
        c.Opus = c.Opus && await TakesOpusAsync(cancellationToken).ConfigureAwait(false);
        return await RealtimeSession.ConnectAsync(T.Http, grant.SessionId ?? grant.Transcription.Id, grant.StreamUrl!, c, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> TakesOpusAsync(CancellationToken ct)
    {
        try
        {
            var caps = await T.SendAsync<Capabilities>(Request.Get("/v1/realtime/capabilities"), ct).ConfigureAwait(false);
            return caps.Audio.Codecs?.Contains(AudioEncoding.Opus) == true;
        }
        catch (VocalStackException)
        {
            return false;
        }
    }

    public Task<TranscriptionJob> JobAsync(string id, CancellationToken cancellationToken = default) =>
        T.SendAsync<TranscriptionJob>(Request.Get(P(id, "/job")), cancellationToken);

    public Task<TranscriptionJob> StartJobAsync(string id, double? startS = null, double? endS = null, CancellationToken cancellationToken = default) =>
        T.SendAsync<TranscriptionJob>(Request.Post(P(id, "/job/start"), new StartJob { StartS = startS, EndS = endS }), cancellationToken);

    public Task<TranscriptionJob> RetryJobAsync(string id, CancellationToken cancellationToken = default) =>
        T.SendAsync<TranscriptionJob>(Request.Post(P(id, "/job/retry")), cancellationToken);

    public Task<byte[]> JobPreviewAsync(string id, CancellationToken cancellationToken = default) =>
        T.BytesAsync(Request.Get(P(id, "/job/preview")), cancellationToken);

    public async Task<TranscriptionJob> WaitForJobAsync(string id, WaitForJobOptions? options = null, CancellationToken cancellationToken = default)
    {
        var o = options ?? new WaitForJobOptions();
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var job = await JobAsync(id, cancellationToken).ConfigureAwait(false);
            o.OnProgress?.Invoke(job);
            if (Terminal.Contains(job.State)) return job;
            if (o.Timeout is { } limit && clock.Elapsed + o.Interval > limit)
                throw new VocalStackException("timeout", $"job still {job.State} after {limit.TotalSeconds}s", retryable: true);
            await Task.Delay(o.Interval, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task<TranscriptSnapshot> TranscriptAsync(string id, long? after = null, string? lang = null, string? listenerToken = null, string? shareCode = null, CancellationToken cancellationToken = default) =>
        TranscriptAsync(id, after, lang, listenerToken, shareCode, false, cancellationToken);

    internal Task<TranscriptSnapshot> TranscriptAsync(string id, long? after, string? lang, string? listenerToken, string? shareCode, bool asListener, CancellationToken cancellationToken) =>
        T.SendAsync<TranscriptSnapshot>(
            Request.Get(P(id, "/transcript"), Query.Of().Listener(listenerToken, shareCode).Add("after", after).Add("lang", lang).Add("role", asListener ? "listener" : null)) with { Anonymous = asListener },
            cancellationToken);

    public Task<TranslationResult> TranslationAsync(string id, string lang, IEnumerable<long>? sentences = null, string? listenerToken = null, string? shareCode = null, CancellationToken cancellationToken = default)
    {
        var ids = sentences?.ToList();
        var q = Query.Of().Listener(listenerToken, shareCode).Add("lang", lang).Add("sentences", ids is { Count: > 0 } ? string.Join(",", ids) : null);
        return T.SendAsync<TranslationResult>(Request.Get(P(id, "/translation"), q), cancellationToken);
    }

    public Task<SummaryStatus> SummarizeAsync(string id, string? idempotencyKey = null, CancellationToken cancellationToken = default) =>
        T.SendAsync<SummaryStatus>(Request.Post(P(id, "/summarize")) with { IdempotencyKey = idempotencyKey }, cancellationToken);

    public Task<SummaryStatus> SummaryAsync(string id, string? lang = null, string? listenerToken = null, string? shareCode = null, CancellationToken cancellationToken = default) =>
        T.SendAsync<SummaryStatus>(Request.Get(P(id, "/summary"), Query.Of().Listener(listenerToken, shareCode).Add("lang", lang)), cancellationToken);

    public Task<byte[]> ExportAsync(string id, string format, ExportOptions? options = null, CancellationToken cancellationToken = default)
    {
        var o = options ?? new ExportOptions();
        var q = Query.Of()
            .Add("format", format)
            .Add("lang", o.Lang)
            .Add("shareCode", o.ShareCode)
            .Add("listenerToken", o.ListenerToken)
            .Add("speakerLabels", o.SpeakerLabels)
            .Add("timestamps", o.Timestamps)
            .Add("startS", o.StartS)
            .Add("endS", o.EndS)
            .Add("summary", o.Summary ? "true" : null);
        return T.BytesAsync(Request.Get(P(id, "/export"), q), cancellationToken);
    }

    public async Task<string> AudioAsync(string id, string? kind = null, string? lang = null, string? format = null, string? listenerToken = null, string? shareCode = null, CancellationToken cancellationToken = default)
    {
        var q = Query.Of().Listener(listenerToken, shareCode).Add("kind", kind).Add("lang", lang).Add("format", format);
        using var resp = await T.RawAsync(Request.Get(P(id, "/audio"), q) with { Stream = true }, cancellationToken).ConfigureAwait(false);
        var status = (int)resp.StatusCode;
        if (status >= 300 && status < 400 && resp.Headers.Location is { } loc) return loc.IsAbsoluteUri ? loc.ToString() : new Uri(new Uri(T.Url(P(id, "/audio"))), loc).ToString();
        var final = resp.RequestMessage?.RequestUri;
        if (status < 300 && final is not null && final.AbsolutePath != new Uri(T.Url(P(id, "/audio"))).AbsolutePath) return final.ToString();
        throw new VocalStackException("not_found", "no signed URL in the redirect", status: status);
    }

    public Task<byte[]> AudioClipAsync(string id, double startS, double endS, string? listenerToken = null, string? shareCode = null, CancellationToken cancellationToken = default) =>
        T.BytesAsync(Request.Get(P(id, "/audio/clip"), Query.Of().Listener(listenerToken, shareCode).Add("startS", startS).Add("endS", endS)), cancellationToken);

    public Task<MediaToken> MediaTokenAsync(string id, CancellationToken cancellationToken = default) =>
        T.SendAsync<MediaToken>(Request.Get(P(id, "/media-token")), cancellationToken);

    public Task<IReadOnlyList<VoiceTrack>> VoiceAsync(string id, string? lang = null, string? listenerToken = null, string? shareCode = null, CancellationToken cancellationToken = default) =>
        Tracks(Request.Get(P(id, "/voice"), Query.Of().Listener(listenerToken, shareCode).Add("lang", lang)), cancellationToken);

    public Task<IReadOnlyList<VoiceTrack>> RequestVoiceAsync(string id, VoiceRequest request, string? listenerToken = null, string? shareCode = null, string? idempotencyKey = null, CancellationToken cancellationToken = default) =>
        Tracks(Request.Post(P(id, "/voice"), request) with { Query = Query.Of().Listener(listenerToken, shareCode), IdempotencyKey = idempotencyKey }, cancellationToken);

    public Task<IReadOnlyList<VoiceTrack>> RequestVoiceAsync(string id, IEnumerable<string> langs, string? idempotencyKey = null, CancellationToken cancellationToken = default) =>
        RequestVoiceAsync(id, new VoiceRequest { Langs = [.. langs] }, null, null, idempotencyKey, cancellationToken);

    private async Task<IReadOnlyList<VoiceTrack>> Tracks(Request r, CancellationToken ct)
    {
        var data = await T.JsonAsync(r, ct).ConfigureAwait(false);
        if (data is not { ValueKind: JsonValueKind.Array } arr) return [];
        return arr.EnumerateArray().Select(x => Transport.As<VoiceTrack>(x)).ToList();
    }

    public Task<byte[]> VoiceClipAsync(string id, long sentence, string lang, string? format = null, string? voices = null, string? voice = null, int? part = null, string? listenerToken = null, string? shareCode = null, CancellationToken cancellationToken = default)
    {
        var q = Query.Of().Listener(listenerToken, shareCode).Add("lang", lang).Add("voices", voices).Add("voice", voice).Add("format", format).Add("part", part is > 0 ? part : null);
        return T.BytesAsync(Request.Get(P(id, $"/voice/{sentence}"), q), cancellationToken);
    }

    public async Task<IReadOnlyList<Correction>> CorrectionsAsync(string id, CancellationToken cancellationToken = default) =>
        await T.AllPagesAsync<Correction>(c => Request.Get(P(id, "/corrections"), Query.Of().Add("cursor", c)), "corrections", cancellationToken).ConfigureAwait(false);

    public Task<CorrectionPage> CorrectionsPageAsync(string id, string? cursor = null, int? limit = null, CancellationToken cancellationToken = default) =>
        T.SendAsync<CorrectionPage>(Request.Get(P(id, "/corrections"), Query.Of().Add("cursor", cursor).Add("limit", limit)), cancellationToken);

    public async Task<IReadOnlyList<Correction>> ApplyCorrectionsAsync(string id, CorrectionBatch batch, CancellationToken cancellationToken = default) =>
        Transport.Items<Correction>(await T.JsonAsync(Request.Post(P(id, "/corrections"), batch), cancellationToken).ConfigureAwait(false), "corrections");

    public async Task<IReadOnlyList<Correction>> RetranscribeAsync(string id, IEnumerable<long> seqs, string lang, CancellationToken cancellationToken = default) =>
        Transport.Items<Correction>(await T.JsonAsync(Request.Post(P(id, "/retranscribe"), new RetranscribeLine { Seqs = [.. seqs], Lang = lang }), cancellationToken).ConfigureAwait(false), "corrections");

    public async Task<IReadOnlyList<HistoryEvent>> HistoryAsync(string id, long? after = null, int? limit = null, CancellationToken cancellationToken = default) =>
        await T.AllPagesAsync<HistoryEvent>(
            c => Request.Get(P(id, "/history"), c is null ? Query.Of().Add("after", after).Add("limit", limit) : Query.Of().Add("cursor", c).Add("limit", limit)),
            "events",
            cancellationToken).ConfigureAwait(false);

    public Task<TranscriptionHistory> HistoryPageAsync(string id, string? cursor = null, long? after = null, int? limit = null, CancellationToken cancellationToken = default) =>
        T.SendAsync<TranscriptionHistory>(Request.Get(P(id, "/history"), Query.Of().Add("cursor", cursor).Add("after", after).Add("limit", limit)), cancellationToken);

    public async Task<Subscription> SubscribeAsync(string id, SubscribeOptions? options = null, CancellationToken cancellationToken = default)
    {
        var o = options ?? new SubscribeOptions();
        var url = T.WsUrl(P(id, "/subscribe"), Query.Of()
            .Add("lang", o.Lang)
            .Listener(o.ListenerToken, o.ShareCode)
            .Add("role", o.AsOwner ? null : "listener")
            .Add("device", T.DeviceId));
        var headers = o.AsOwner ? await T.AuthHeadersAsync(cancellationToken).ConfigureAwait(false) : new Dictionary<string, string>();
        return await Subscription.OpenAsync(
            id,
            T.Http,
            url,
            headers,
            o,
            (after, ct) => TranscriptAsync(id, after, o.Lang, o.ListenerToken, o.ShareCode, !o.AsOwner, ct),
            cancellationToken).ConfigureAwait(false);
    }
}
