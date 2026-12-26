using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VocalStack.Models;
using Xunit;

namespace VocalStack.Tests;

public class RealtimeTests
{
    private static readonly HttpClient Http = TestServer.Client();

    private static RealtimeConnectOptions Opts(Action<RealtimeConnectOptions>? more = null)
    {
        var o = new RealtimeConnectOptions { ReadyDeadline = TimeSpan.FromMinutes(2) };
        more?.Invoke(o);
        return o;
    }

    private static async Task<(List<ServerFrame> Frames, VocalStackException? Error)> Drain(RealtimeSession s, TimeSpan? limit = null)
    {
        var frames = new List<ServerFrame>();
        using var cts = new CancellationTokenSource(limit ?? TimeSpan.FromSeconds(30));
        try
        {
            await foreach (var f in s.WithCancellation(cts.Token)) frames.Add(f);
            return (frames, null);
        }
        catch (VocalStackException e)
        {
            return (frames, e);
        }
    }

    [Fact]
    public async Task HappyPathEndsWithDoneAndStats()
    {
        var seen = new List<string>();
        await using var server = new TestServer(async c =>
        {
            await c.SendAsync(new { type = "session.loading", stage = "model" });
            await c.ReadyAsync();
            await c.UntilBytesAsync(6400);
            await c.CommitAsync(0, "hello");
            await c.UntilEofAsync();
            await c.CommitAsync(1, "world");
            await c.DoneAsync();
        });
        await using var s = await RealtimeSession.ConnectAsync(Http, "s1", server.SocketUrl, Opts(o => o.OnFrame = f => seen.Add(f.TypeTag)));
        await s.SendAudioAsync(new byte[6400]);
        await s.EofAsync();
        var (frames, error) = await Drain(s);
        Assert.Null(error);
        Assert.Equal(new[] { "hello", "world" }, frames.OfType<TranscriptCommitted>().Select(c => c.Segment.Text));
        Assert.Equal("eof", s.DoneReason);
        Assert.Equal(2.0, s.Stats!.RealtimeFactor);
        Assert.Equal(new[] { "session.loading", "session.ready", "transcript.committed", "transcript.committed", "session.done" }, seen);
        Assert.Equal("resend=30000&heartbeat=1", server.Queries.Single());
    }

    [Fact]
    public async Task ARestartCloseResendsFromTheByteTheServerTook()
    {
        await using var server = new TestServer(async c =>
        {
            if (c.Index == 0)
            {
                await c.ReadyAsync();
                await c.UntilBytesAsync(6400);
                await c.CloseAsync(1012, "restart;taken=3200");
                return;
            }
            await c.ReadyAsync();
            await c.UntilEofAsync();
            await c.CommitAsync(0, $"got {c.Bytes}");
            await c.DoneAsync();
        });
        await using var s = await RealtimeSession.ConnectAsync(Http, "s1", server.SocketUrl, Opts());
        await s.SendAudioAsync(new byte[6400]);
        await Task.Delay(200);
        await s.EofAsync();
        var (frames, error) = await Drain(s);
        Assert.Null(error);
        Assert.Equal("got 3200", frames.OfType<TranscriptCommitted>().Single().Segment.Text);
        Assert.Contains("resume_from=3200", server.Queries.ElementAt(1));
    }

    [Fact]
    public async Task ADroppedSocketOffersTheKeptAudioAndResendsWhereReadyAsks()
    {
        var gotBefore = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new TestServer(async c =>
        {
            if (c.Index == 0)
            {
                await c.ReadyAsync();
                await c.UntilBytesAsync(6400);
                await c.CommitAsync(4, "before");
                await gotBefore.Task;
                c.Drop();
                return;
            }
            await c.ReadyAsync(new { resumeFrom = 1600 });
            secondUp.TrySetResult();
            await c.UntilEofAsync(TimeSpan.FromMinutes(2));
            await c.CommitAsync(5, $"got {c.Bytes}");
            await c.DoneAsync();
        });
        await using var s = await RealtimeSession.ConnectAsync(Http, "s1", server.SocketUrl, Opts());
        await s.SendAudioAsync(new byte[6400]);
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var eof = Task.Run(async () =>
        {
            await secondUp.Task.WaitAsync(cts.Token);
            await s.EofAsync();
        });
        var frames = new List<ServerFrame>();
        VocalStackException? error = null;
        try
        {
            await foreach (var f in s.WithCancellation(cts.Token))
            {
                frames.Add(f);
                if (f is TranscriptCommitted { Segment.Text: "before" }) gotBefore.TrySetResult();
            }
        }
        catch (VocalStackException e)
        {
            error = e;
        }
        await eof;
        Assert.Null(error);
        Assert.Equal(new[] { "before", "got 4800" }, frames.OfType<TranscriptCommitted>().Select(c => c.Segment.Text));
        var second = server.Queries.ElementAt(1);
        Assert.Contains("kept_from=0", second);
        Assert.Contains("last_seq=4", second);
    }

    [Fact]
    public async Task SilenceAfterHeartbeatsWereAskedForDropsTheSocket()
    {
        await using var server = new TestServer(async c =>
        {
            if (c.Index == 0)
            {
                await c.ReadyAsync(new { heartbeatS = 1 });
                await Task.Delay(TimeSpan.FromSeconds(15));
                return;
            }
            await c.ReadyAsync();
            await c.UntilEofAsync();
            await c.DoneAsync();
        });
        await using var s = await RealtimeSession.ConnectAsync(Http, "s1", server.SocketUrl, Opts());
        await s.SendAudioAsync(new byte[3200]);
        await Task.Delay(TimeSpan.FromSeconds(4.5));
        await s.EofAsync();
        var (_, error) = await Drain(s);
        Assert.Null(error);
        Assert.Equal("eof", s.DoneReason);
        Assert.Equal(2, server.Queries.Count);
    }

    [Fact]
    public async Task AnErrorFrameEndsTheSessionAndLaterAudioIsReportedLost()
    {
        long lost = 0;
        await using var server = new TestServer(async c =>
        {
            await c.ReadyAsync();
            await c.CommitAsync(0, "before");
            await c.SendAsync(new { type = "error", code = "slow_consumer", message = "too slow", retryable = false });
            await c.CloseAsync(1000);
        });
        await using var s = await RealtimeSession.ConnectAsync(Http, "s1", server.SocketUrl, Opts(o => o.OnAudioLost = n => Interlocked.Add(ref lost, n)));
        var (frames, error) = await Drain(s);
        Assert.Equal("slow_consumer", error!.Code);
        Assert.Single(frames);
        await s.SendAudioAsync(new byte[100]);
        Assert.Equal(100, Interlocked.Read(ref lost));
    }

    [Fact]
    public async Task AnotherCloseIsEngineLost()
    {
        await using var server = new TestServer(async c =>
        {
            await c.ReadyAsync();
            await c.CloseAsync(1011, "boom");
        });
        await using var s = await RealtimeSession.ConnectAsync(Http, "s1", server.SocketUrl, Opts());
        var (_, error) = await Drain(s);
        Assert.Equal("engine_lost", error!.Code);
        Assert.True(error.Retryable);
    }

    [Fact]
    public async Task ARefusedUpgradeIsTheServersError()
    {
        await using var server = new TestServer(onHttp: _ => (410, "{\"code\":\"session_expired\",\"message\":\"late\"}", null));
        var e = await Assert.ThrowsAsync<VocalStackException>(() => RealtimeSession.ConnectAsync(Http, "s1", server.SocketUrl, Opts()));
        Assert.Equal("session_expired", e.Code);
        Assert.Equal(410, e.Status);
    }

    [Fact]
    public async Task A503WithRetryAfterIsTriedAgain()
    {
        var calls = 0;
        await using var server = new TestServer(onHttp: _ =>
        {
            Interlocked.Increment(ref calls);
            return (503, "", new Dictionary<string, string> { ["Retry-After"] = "0.01" });
        });
        var e = await Assert.ThrowsAsync<VocalStackException>(() => RealtimeSession.ConnectAsync(Http, "s1", server.SocketUrl, Opts()));
        Assert.Equal("capacity_exceeded", e.Code);
        Assert.Equal(4, calls);
    }

    [Fact]
    public async Task ControlFramesKeepTheirPlaceInTheAudio()
    {
        var order = new List<string>();
        await using var server = new TestServer(async c =>
        {
            await c.ReadyAsync();
            var before = 0L;
            while (true)
            {
                var t = await c.NextAsync();
                if (t is null) break;
                if (t.Length == 0) continue;
                order.Add($"{c.Bytes}:{JsonDocument.Parse(t).RootElement.GetProperty("type").GetString()}");
                if (t.Contains("\"eof\"", StringComparison.Ordinal)) break;
                before = c.Bytes;
            }
            await c.DoneAsync();
        });
        await using var s = await RealtimeSession.ConnectAsync(Http, "s1", server.SocketUrl, Opts());
        await s.SendAudioAsync(new byte[1000]);
        await s.UpdateAsync(spokenLanguage: "ro", translate: ["en"]);
        await s.SendAudioAsync(new byte[500]);
        await s.CancelAsync();
        await s.EofAsync();
        await Drain(s);
        Assert.Equal(new[] { "1000:session.update", "1500:cancel", "1500:eof" }, order);
        Assert.Contains("\"translate\":[\"en\"]", server.Conns.Single().Texts[0]);
    }

    [Fact]
    public async Task CancellingTheReaderThenDisposingStopsEverything()
    {
        await using var server = new TestServer(async c =>
        {
            await c.ReadyAsync();
            await c.CommitAsync(0, "one");
            await Task.Delay(TimeSpan.FromSeconds(10));
        });
        var s = await RealtimeSession.ConnectAsync(Http, "s1", server.SocketUrl, Opts());
        using var cts = new CancellationTokenSource();
        var got = new List<ServerFrame>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var f in s.WithCancellation(cts.Token))
            {
                got.Add(f);
                cts.Cancel();
            }
        });
        Assert.Single(got);
        var closing = s.DisposeAsync().AsTask();
        Assert.Same(closing, await Task.WhenAny(closing, Task.Delay(TimeSpan.FromSeconds(5))));
        await s.SendAudioAsync(new byte[10]);
    }

    [Fact]
    public async Task OpusPacketsCountAs1280BytesAndResendWhole()
    {
        await using var server = new TestServer(async c =>
        {
            if (c.Index == 0)
            {
                await c.ReadyAsync();
                await c.UntilBytesAsync(120);
                await c.CloseAsync(1012, "restart;taken=2560");
                return;
            }
            await c.ReadyAsync();
            await c.UntilEofAsync();
            await c.CommitAsync(0, $"{c.Binaries.Count}");
            await c.DoneAsync();
        });
        await using var s = await RealtimeSession.ConnectAsync(Http, "s1", server.SocketUrl, Opts(o => o.Opus = true));
        Assert.Equal("opus", s.Encoding);
        for (var i = 0; i < 3; i++) await s.SendAudioAsync(new byte[40]);
        await Task.Delay(300);
        await s.EofAsync();
        var (frames, error) = await Drain(s);
        Assert.Null(error);
        Assert.Equal("2", frames.OfType<TranscriptCommitted>().Single().Segment.Text);
        Assert.Contains("audio=opus", server.Queries.First());
        Assert.Contains("resume_from=1280", server.Queries.ElementAt(1));
    }

    [Fact]
    public async Task AFileIsSentAgainFromItsFirstByteWhenTheServerNamesNone()
    {
        var file = new byte[300_000];
        new Random(7).NextBytes(file);
        await using var server = new TestServer(async c =>
        {
            if (c.Index == 0)
            {
                await c.ReadyAsync();
                await c.UntilBytesAsync(100_000);
                await c.CommitAsync(0, "first run");
                await c.CloseAsync(1012, "restart");
                return;
            }
            await c.ReadyAsync();
            await c.UntilEofAsync();
            await c.CommitAsync(0, $"{c.Bytes}");
            await c.DoneAsync();
        });
        await using var s = await RealtimeSession.ConnectAsync(Http, "s1", server.SocketUrl, Opts(o =>
        {
            o.InputKind = "file";
            o.Refile = true;
        }));
        await s.SendFileAsync(file, chunkBytes: 32 * 1024);
        var t = await s.CollectAsync();
        Assert.Equal("300000", t.Text);
        Assert.Equal(1, s.Reruns);
        Assert.Contains("refile=1", server.Queries.First());
        Assert.DoesNotContain("resend=", server.Queries.First());
    }

    [Fact]
    public async Task AudioFromAnAsyncStreamIsSentThenEof()
    {
        await using var server = new TestServer(async c =>
        {
            await c.ReadyAsync();
            await c.UntilEofAsync();
            await c.CommitAsync(0, $"{c.Bytes}");
            await c.DoneAsync();
        });
        await using var s = await RealtimeSession.ConnectAsync(Http, "s1", server.SocketUrl, Opts());
        await s.SendAudioAsync(Chunks(5, 640));
        var t = await s.CollectAsync();
        Assert.Equal("3200", t.Text);
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> Chunks(int n, int size)
    {
        for (var i = 0; i < n; i++)
        {
            await Task.Yield();
            yield return new byte[size];
        }
    }
}

public class SubscriptionTests
{
    [Fact]
    public async Task AGapIsFilledFromASnapshotBeforeLaterFrames()
    {
        var snapshots = 0;
        await using var server = new TestServer(
            async c =>
            {
                await c.SendAsync(new { type = "subscribe.ready", lastSeq = 2, instance = "i", state = "live", transcriptionId = "t1" });
                await Task.Delay(300);
                await c.SendAsync(new { type = "transcript.corrected", cursor = 3 });
                await c.SendAsync(new { type = "transcript.corrected", cursor = 6 });
                await Task.Delay(500);
                await c.CloseAsync(1000, "bye");
            },
            call =>
            {
                var n = Interlocked.Increment(ref snapshots);
                return (200, n == 1 ? "{\"lastSeq\":2,\"segments\":[],\"sentences\":[],\"speakers\":[],\"spans\":[],\"state\":\"live\",\"transcriptionId\":\"t1\"}" : "{\"lastSeq\":5,\"segments\":[{\"seq\":5,\"text\":\"five\"}],\"sentences\":[],\"speakers\":[],\"spans\":[],\"state\":\"live\",\"transcriptionId\":\"t1\"}", null);
            });
        using var http = TestServer.Client();
        await using var vs = new VocalStackClient(http, new VocalStackClientOptions { BaseUrl = server.BaseUrl, DeviceId = "d1" });
        await using var sub = await vs.Transcriptions.SubscribeAsync("t1", new SubscribeOptions { AsOwner = false, ListenerToken = "lt" });
        var seen = new List<string>();
        await foreach (var ev in sub)
        {
            seen.Add(ev switch
            {
                SubscriptionSnapshot sn => $"snapshot:{sn.Reason}:{sn.Snapshot.LastSeq}",
                SubscriptionFrame f => $"frame:{f.Seq}",
                SubscriptionClosed => "closed",
                _ => "?",
            });
            if (ev is SubscriptionClosed) break;
        }
        Assert.Equal(new[] { "snapshot:initial:2", "frame:3", "snapshot:gap:5", "frame:6", "closed" }, seen);
        Assert.Equal(6, sub.Cursor);
        Assert.Equal("five", sub.Snapshot!.Segments.Single().Text);
        Assert.Contains("role=listener", server.Queries.Single());
        Assert.Contains("after=3", server.Calls.Last().Target);
    }

    [Fact]
    public async Task FramesThatArriveWhileTheFirstSnapshotLoadsSurviveTheSocketClosing()
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new TestServer(
            async c =>
            {
                await c.SendAsync(new { type = "subscribe.ready", lastSeq = 2, instance = "i", state = "live", transcriptionId = "t1" });
                await asked.Task;
                await c.SendAsync(new { type = "transcript.corrected", cursor = 3 });
                await c.SayCloseAsync(1000, "over");
                gone.TrySetResult();
            },
            async call =>
            {
                asked.TrySetResult();
                await gone.Task;
                await Task.Delay(200);
                return (200, "{\"lastSeq\":2,\"segments\":[],\"sentences\":[],\"speakers\":[],\"spans\":[],\"state\":\"live\",\"transcriptionId\":\"t1\"}", (IDictionary<string, string>?)null);
            });
        using var http = TestServer.Client();
        await using var vs = new VocalStackClient(http, new VocalStackClientOptions { BaseUrl = server.BaseUrl, DeviceId = "d1" });
        await using var sub = await vs.Transcriptions.SubscribeAsync("t1", new SubscribeOptions { AsOwner = false, ListenerToken = "lt", ReadyTimeout = TimeSpan.FromMinutes(2) });
        var seen = new List<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await foreach (var ev in sub.WithCancellation(cts.Token))
        {
            seen.Add(ev switch
            {
                SubscriptionSnapshot sn => $"snapshot:{sn.Reason}",
                SubscriptionFrame f => $"frame:{f.Seq}",
                SubscriptionClosed c => $"closed:{c.Reason}",
                _ => "?",
            });
        }
        Assert.Equal(new[] { "snapshot:initial", "frame:3", "closed:over" }, seen);
        Assert.Equal(3, sub.Cursor);
    }
}
