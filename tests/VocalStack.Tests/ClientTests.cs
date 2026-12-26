using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VocalStack.Models;
using Xunit;

namespace VocalStack.Tests;

public sealed class FakeHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _answers = new();

    public List<(HttpRequestMessage Request, string Body)> Requests { get; } = new();

    public FakeHandler Answer(int status, string body, params (string, string)[] headers)
    {
        _answers.Enqueue(_ =>
        {
            var r = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            foreach (var (k, v) in headers) r.Headers.TryAddWithoutValidation(k, v);
            return r;
        });
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((request, body));
        if (_answers.Count == 0) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        return _answers.Dequeue()(request);
    }
}

public class ClientTests
{
    private static (VocalStackClient Client, FakeHandler Handler) Make(VocalStackClientOptions? o = null)
    {
        var h = new FakeHandler();
        o ??= new VocalStackClientOptions { ApiKey = "vs_key_test" };
        o.BaseUrl ??= "https://api.example.com";
        return (new VocalStackClient(new HttpClient(h), o), h);
    }

    private static string Header(HttpRequestMessage r, string name) =>
        r.Headers.TryGetValues(name, out var v) ? string.Join(",", v) : "";

    [Fact]
    public async Task SendsTheKeyAndDecodesTheModel()
    {
        var (vs, h) = Make();
        h.Answer(200, "{\"status\":\"ok\",\"version\":\"1\",\"newField\":7}");
        var health = await vs.Meta.HealthAsync();
        Assert.Equal("ok", health.Status);
        Assert.Equal(7, health.ExtensionData!["newField"].GetInt32());
        Assert.Equal("Bearer vs_key_test", Header(h.Requests[0].Request, "authorization"));
        Assert.Equal("https://api.example.com/v1/health", h.Requests[0].Request.RequestUri!.ToString());
        Assert.Equal("2.9.5", VocalStackClient.Version);
        Assert.Equal("vocalstack-dotnet/2.9.5", h.Requests[0].Request.Headers.UserAgent.ToString());
    }

    [Fact]
    public async Task ReadsTheTokenPerRequestAndSendsDeviceAndWorkspace()
    {
        var n = 0;
        var (vs, h) = Make(new VocalStackClientOptions
        {
            TokenProvider = _ => new ValueTask<string?>($"tok-{++n}"),
            DeviceId = "dev-1",
            ActingPrincipal = "ws-1",
        });
        await vs.Me.GetAsync();
        await vs.Me.GetAsync();
        Assert.Equal("Bearer tok-1", Header(h.Requests[0].Request, "authorization"));
        Assert.Equal("Bearer tok-2", Header(h.Requests[1].Request, "authorization"));
        Assert.Equal("dev-1", Header(h.Requests[0].Request, "x-device-id"));
        Assert.Equal("ws-1", Header(h.Requests[0].Request, "x-acting-principal"));
    }

    [Fact]
    public void RefusesAKeyAndATokenTogether()
    {
        Assert.Throws<ArgumentException>(() => new VocalStackClient(new VocalStackClientOptions { ApiKey = "k", Token = "t" }));
    }

    [Fact]
    public async Task AnonymousCallsSendNoCredential()
    {
        var (vs, h) = Make();
        h.Answer(200, "{}");
        await vs.ShareLinks.OpenAsync("abc");
        Assert.Equal("", Header(h.Requests[0].Request, "authorization"));
    }

    [Fact]
    public async Task ErrorsKeepStatusCodeDetailsAndBody()
    {
        var (vs, h) = Make();
        const string body = "{\"code\":\"insufficient_credit\",\"message\":\"top up\",\"data\":{\"retryable\":false,\"details\":{\"balance\":0}}}";
        h.Answer(402, body);
        var e = await Assert.ThrowsAsync<VocalStackException>(() => vs.Broadcasts.GetAsync("b1"));
        Assert.Equal("insufficient_credit", e.Code);
        Assert.Equal(402, e.Status);
        Assert.Equal("top up", e.Message);
        Assert.False(e.Retryable);
        Assert.Equal(0, e.Details!.Value.GetProperty("balance").GetInt32());
        Assert.Equal(body, e.ResponseBody);
    }

    [Fact]
    public async Task ABodyThatIsNotTheEnvelopeIsInternal()
    {
        var (vs, h) = Make();
        h.Answer(500, "<html>oops</html>");
        var e = await Assert.ThrowsAsync<VocalStackException>(() => vs.Broadcasts.GetAsync("b1"));
        Assert.Equal("internal", e.Code);
        Assert.Equal(500, e.Status);
        Assert.Equal("<html>oops</html>", e.ResponseBody);
    }

    [Fact]
    public async Task RetriesA429AfterItsRetryAfter()
    {
        var (vs, h) = Make();
        h.Answer(429, "{\"code\":\"rate_limited\",\"message\":\"slow\",\"data\":{\"retryable\":true}}", ("Retry-After", "0"));
        h.Answer(200, "{}");
        await vs.Broadcasts.GetAsync("b1");
        Assert.Equal(2, h.Requests.Count);
    }

    [Fact]
    public async Task GivesUpAfterMaxRetries()
    {
        var (vs, h) = Make(new VocalStackClientOptions { ApiKey = "k", MaxRetries = 1 });
        for (var i = 0; i < 3; i++) h.Answer(429, "{\"code\":\"rate_limited\",\"message\":\"slow\"}", ("Retry-After", "0"));
        var e = await Assert.ThrowsAsync<VocalStackException>(() => vs.Broadcasts.GetAsync("b1"));
        Assert.Equal("rate_limited", e.Code);
        Assert.Equal(TimeSpan.Zero, e.RetryAfter);
        Assert.Equal(2, h.Requests.Count);
    }

    [Fact]
    public async Task A503OnAPostIsRetriedOnlyWithAnIdempotencyKey()
    {
        const string unavailable = "{\"code\":\"unavailable\",\"message\":\"waking\",\"data\":{\"retryable\":true}}";
        var (vs, h) = Make();
        h.Answer(503, unavailable, ("Retry-After", "0"));
        await Assert.ThrowsAsync<VocalStackException>(() => vs.Broadcasts.CreateAsync(new CreateBroadcast { Name = "x" }));
        Assert.Single(h.Requests);

        var (vs2, h2) = Make();
        h2.Answer(503, unavailable, ("Retry-After", "0")).Answer(201, "{\"id\":\"b1\"}");
        var b = await vs2.Broadcasts.CreateAsync(new CreateBroadcast { Name = "x" }, idempotencyKey: "k1");
        Assert.Equal("b1", b.Id);
        Assert.Equal(2, h2.Requests.Count);
        Assert.Equal("k1", Header(h2.Requests[1].Request, "idempotency-key"));
    }

    [Fact]
    public async Task ListsReadEveryPage()
    {
        var (vs, h) = Make();
        h.Answer(200, "{\"tags\":[{\"id\":\"a\",\"name\":\"A\"}],\"nextCursor\":\"c2\"}");
        h.Answer(200, "{\"tags\":[{\"id\":\"b\",\"name\":\"B\"}],\"nextCursor\":null}");
        var tags = await vs.Tags.ListAsync();
        Assert.Equal(new[] { "a", "b" }, tags.Select(t => t.Id));
        Assert.Equal("cursor=c2", h.Requests[1].Request.RequestUri!.Query.TrimStart('?'));
    }

    [Fact]
    public async Task ListFiltersGoOnTheQuery()
    {
        var (vs, h) = Make();
        h.Answer(200, "{\"transcriptions\":[],\"nextCursor\":null}");
        await vs.Transcriptions.ListAsync(new TranscriptionFilter { Q = "budget", Shared = true, Metadata = new Dictionary<string, string> { ["preacher"] = "John Smith" } });
        Assert.Equal("?lifecycle=active&q=budget&shared=true&metadata%5Bpreacher%5D=John%20Smith", h.Requests[0].Request.RequestUri!.Query);
    }

    [Fact]
    public async Task PathSegmentsAndQueriesAreEscaped()
    {
        var (vs, h) = Make();
        await vs.Billing.DeletePaymentMethodAsync("pm_1/a b");
        await vs.Transcriptions.ProbeAsync("https://x.example/a?b=1&c=2");
        Assert.EndsWith("/v1/billing/payment-methods/pm_1%2Fa%20b", h.Requests[0].Request.RequestUri!.AbsoluteUri);
        Assert.Equal("?url=https%3A%2F%2Fx.example%2Fa%3Fb%3D1%26c%3D2", h.Requests[1].Request.RequestUri!.Query);
    }

    [Fact]
    public async Task RequestBodiesLeaveOutUnsetFields()
    {
        var (vs, h) = Make();
        h.Answer(201, "{}");
        await vs.Transcriptions.CreateFromUrlAsync("https://x.example/a.mp3", new CreateTranscription { Name = "A" });
        Assert.Equal("{\"name\":\"A\",\"url\":\"https://x.example/a.mp3\"}", h.Requests[0].Body);
    }

    [Fact]
    public async Task NameAppearanceSendsANullName()
    {
        var (vs, h) = Make();
        await vs.Transcriptions.NameAppearanceAsync("t1", 2, null);
        Assert.Equal("{\"name\":null}", h.Requests[0].Body);
    }

    [Fact]
    public async Task MetadataFieldResetsSendNulls()
    {
        var (vs, h) = Make();
        h.Answer(200, "{}");
        await vs.MetadataFields.UpdateAsync("location", new UpdateMetadataField { Label = "Place" }, reset: ["icon"]);
        Assert.Equal("{\"label\":\"Place\",\"icon\":null}", h.Requests[0].Body);
    }

    [Fact]
    public async Task ConnectTokenReadsOAuthErrors()
    {
        var (vs, h) = Make();
        h.Answer(400, "{\"error\":\"invalid_grant\",\"error_description\":\"used\"}");
        var e = await Assert.ThrowsAsync<VocalStackException>(() => vs.Connect.TokenAsync("c", "v", "https://app/cb"));
        Assert.Equal("invalid_grant", e.Code);
        Assert.Equal("used", e.Message);
        Assert.Equal("", Header(h.Requests[0].Request, "authorization"));
        Assert.Contains("grant_type=authorization_code", h.Requests[0].Body);
    }

    [Fact]
    public async Task WaitForJobPollsUntilTerminal()
    {
        var (vs, h) = Make();
        h.Answer(200, "{\"state\":\"queued\"}").Answer(200, "{\"state\":\"transcribing\"}").Answer(200, "{\"state\":\"done\"}");
        var seen = new List<string>();
        var job = await vs.Transcriptions.WaitForJobAsync("t1", new WaitForJobOptions { Interval = TimeSpan.FromMilliseconds(1), OnProgress = j => seen.Add(j.State) });
        Assert.Equal(JobState.Done, job.State);
        Assert.Equal(new[] { "queued", "transcribing", "done" }, seen);
    }

    [Fact]
    public async Task CancellationStopsARequest()
    {
        var (vs, _) = Make();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => vs.Meta.HealthAsync(cts.Token));
    }

    [Fact]
    public async Task AudioReturnsTheRedirect()
    {
        var h = new FakeHandler();
        var vs = new VocalStackClient(new HttpClient(h), new VocalStackClientOptions { BaseUrl = "https://api.example.com", ApiKey = "k" });
        h.Answer(302, "", ("Location", "https://media.example.com/a.mp3"));
        Assert.Equal("https://media.example.com/a.mp3", await vs.Transcriptions.AudioAsync("t1", kind: "source"));
    }
}

public class ModelTests
{
    [Fact]
    public void ParsesKnownFramesAndIgnoresUnknownOnes()
    {
        var f = RealtimeSession.ParseFrame("{\"type\":\"transcript.committed\",\"segment\":{\"seq\":3,\"speaker\":0,\"start\":0,\"end\":1,\"text\":\"hi\",\"words\":[],\"decoder\":\"brand_new\"}}");
        var c = Assert.IsType<TranscriptCommitted>(f);
        Assert.Equal(3, c.Segment.Seq);
        Assert.Equal("brand_new", c.Segment.Decoder);
        Assert.Null(RealtimeSession.ParseFrame("{\"type\":\"transcript.fromTheFuture\"}"));
        Assert.Null(RealtimeSession.ParseFrame("not json"));
    }

    [Fact]
    public void AKnownFrameThatDoesNotFitItsModelIsStillHandedOn()
    {
        var f = RealtimeSession.ParseFrame("{\"type\":\"error\",\"code\":\"slow_consumer\",\"message\":7}");
        Assert.NotNull(f);
        Assert.Equal("error", f!.TypeTag);
    }

    [Fact]
    public void UnionsKeepAnUnknownVariant()
    {
        var json = "{\"kind\":\"satellite\",\"orbit\":\"leo\"}";
        var s = JsonSerializer.Deserialize<CaptureSource>(json, VocalStackJson.Options);
        var u = Assert.IsType<UnknownCaptureSource>(s);
        Assert.Equal("satellite", u.KindTag);
        Assert.Equal(json, JsonSerializer.Serialize<CaptureSource>(u, VocalStackJson.Options));
        var mic = JsonSerializer.Deserialize<CaptureSource>("{\"kind\":\"mic\"}", VocalStackJson.Options);
        Assert.IsType<CaptureSourceMic>(mic);
        Assert.Equal("{\"kind\":\"mic\"}", JsonSerializer.Serialize(mic, VocalStackJson.Options));
    }

    [Fact]
    public void TimesRoundTripInUtc()
    {
        var r = JsonSerializer.Deserialize<CreateSessionResponse>("{\"sessionId\":\"s\",\"streamUrl\":\"ws://x\",\"expiresAt\":\"2026-01-02T03:04:05Z\"}", VocalStackJson.Options)!;
        Assert.Equal(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), r.ExpiresAt);
        Assert.Contains("\"expiresAt\":\"2026-01-02T03:04:05Z\"", JsonSerializer.Serialize(r, VocalStackJson.Options));
    }

    [Fact]
    public void OpenEnumsAreStringsWithKnownValues()
    {
        Assert.Contains(JobState.Cropping, JobState.Known);
        var job = JsonSerializer.Deserialize<TranscriptionJob>("{\"state\":\"defrosting\"}", VocalStackJson.Options)!;
        Assert.Equal("defrosting", job.State);
    }
}

public class HelperTests
{
    [Theory]
    [InlineData("restart;taken=48000", 48000L)]
    [InlineData("restart; TAKEN = 12 ", 12L)]
    [InlineData("restart", null)]
    [InlineData("taken=abc", null)]
    [InlineData(null, null)]
    public void ReadsTakenFromARestartReason(string? reason, long? want) => Assert.Equal(want, RealtimeSession.TakenFrom(reason));

    [Fact]
    public void AddsQueryParametersBeforeTheFragment()
    {
        Assert.Equal("ws://x/s?a=1&resend=30000#f", RealtimeSession.WithResend(RealtimeSession.WithQuery("ws://x/s#f", "a", "1"), 30000));
        Assert.Equal("ws://x/s", RealtimeSession.WithResend("ws://x/s", 0.5));
    }

    [Fact]
    public void RefusedUpgradesMapToTheirErrors()
    {
        Assert.Equal("capacity_exceeded", WebSocketOpener.Refused(503, "", null).Code);
        Assert.Equal("unavailable", WebSocketOpener.Refused(503, "{\"code\":\"unavailable\",\"message\":\"waking\",\"data\":{\"retryable\":true}}", null).Code);
        Assert.Equal("capacity_exceeded", WebSocketOpener.Refused(502, "bad gateway", null).Code);
        Assert.Equal("session_expired", WebSocketOpener.Refused(410, "{\"code\":\"session_expired\",\"message\":\"late\"}", null).Code);
    }

    [Fact]
    public void BytesPerSecondFollowsTheAudioFormat()
    {
        Assert.Equal(64000, RealtimeResource.BytesPerSecond(null));
        Assert.Equal(48000 * 2 * 4, RealtimeResource.BytesPerSecond(new SessionOptions { Audio = new AudioFormat { SampleRate = 48000, Channels = 2 } }));
    }
}
