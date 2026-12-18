# Go live

> Publish live audio to a stored transcription, and put it on a broadcast link listeners open. Control is HTTP; audio is one WebSocket.

| Endpoint | What it does |
|---|---|
| `POST /v1/transcriptions/live` | Create a live transcription |
| `POST /v1/broadcasts` | Create a broadcast |
| `PUT /v1/transcriptions/{id}/broadcasts/{broadcast}` | Attach a broadcast |
| `POST /v1/transcriptions/{id}/start` | Start a live transcription |
| `POST /v1/transcriptions/{id}/pause` | Pause a transcription |
| `POST /v1/transcriptions/{id}/resume` | Resume a transcription |
| `POST /v1/transcriptions/{id}/stop` | Stop a transcription |
| `WS /v1/realtime/sessions/{token}/socket` | Connect to the `streamUrl` a realtime session returned (treat it as opaque). |

A realtime session is gone when its socket closes. To keep what is said, and let other people follow it as it happens, publish to a **live transcription**: it is stored as it is spoken, listed under Transcriptions, and can be read, translated, exported and shared afterwards. A **broadcast** is the link listeners open (`Code`, `ShareUrl`); it is fed by the live transcriptions attached to it. The order: create the live transcription, optionally put it on a broadcast, start it, publish audio to its `streamUrl`, and control it over HTTP.

## 1. Create a live transcription

`vs.Transcriptions.CreateLiveAsync(new CreateLiveTranscription { Name = …, Settings = … })` (`SpokenLanguage`, `SpeakerLabels`, `LatencyMode`…) creates it idle (`State` `idle`). Nothing is recorded until you start it. Its `Source` can also be a stream the server pulls itself (a YouTube, Twitch or Kick live, an internet radio address: `new CaptureSourceStream { Url = … }`), in which case there is no audio for you to send. Or an RTMP encoder (OBS, vMix…): the source URL is the `ServerUrl` of `vs.Rtmp.StatusAsync()`, and the encoder publishes there with a stream key. An app that drives the encoder (a plugin in it, say) makes a key of its own with `vs.Rtmp.CreateKeyAsync` rather than taking the account's, which another encoder may be using: every key of the account feeds the same source.

## 2. Put it on a broadcast

`vs.Broadcasts.CreateAsync(new CreateBroadcast { Name = … })` creates the link (`Code`, and `ShareUrl` to hand out; `Access = "private"` and a `Password` keep it to the people you give them). `vs.Transcriptions.AttachBroadcastAsync(txId, broadcastId)` feeds it from the live transcription. A transcription feeds one broadcast at a time (attaching it to another moves it there), and a broadcast can be fed by several transcriptions. Listeners follow it with the subscribe socket ([Listen](listen.md)).

## 3. Start it

`vs.Transcriptions.StartAsync(id)` starts it and answers with a publish grant: `Transcription` (the same transcription, now `pending`), `SessionId` and `StreamUrl`. A transcription runs once: it can be paused and resumed as often as you like, but once stopped it cannot be started again (create a new one). A `409 conflict` with `takeover` in its `Details` means another device is sending its audio now; repeat with `new StartLiveTranscription { Takeover = true }` to send it from here instead.

## 4. Publish audio

`vs.Transcriptions.PublishAsync(grant)` connects to `StreamUrl`, and you publish exactly as on a realtime session ([Stream a microphone](stream-a-microphone.md)): it returns at `session.ready`, you send raw PCM (`pcm_f32le`, 16 kHz, mono), and read commits back. The difference is that every commit is also stored and fanned out to the transcription's subscribers, translated into the languages they read. A cold machine can take a minute to become ready: give it a long ready deadline (`new RealtimeConnectOptions { ReadyDeadline = TimeSpan.FromSeconds(180) }`).

## 5. Pause, resume and stop

Control is HTTP, never a frame on the socket: `PauseAsync` (idempotent), `ResumeAsync`, and `StopAsync`, which is allowed only from paused. Sending `eof` on the publisher socket also ends it. A transcription moves `live` ⇄ `paused` → `ended` → `finalized` (its transcript settled); paused and resumed as often as you like, it stays one transcript. Listeners stay connected through `ended`. One left paused longer than `Settings.MaxPauseS` ends by itself. One live for `Settings.MaxSilenceS` with nobody speaking (3600 s, an hour, unless set, at most 3600; music, noise and a quiet room count as silence, time paused does not) ends by itself too, with `EndReason` `max_silence`.

## Complete code

Each program runs as it is once `VOCALSTACK_API_KEY` holds one of your API keys.

### `Program.cs`

```csharp
using System.Diagnostics;
using VocalStack;
using VocalStack.Models;

await using var vs = new VocalStackClient(new VocalStackClientOptions
{
    BaseUrl = "https://api.vocalstack.com",
    ApiKey = Environment.GetEnvironmentVariable("VOCALSTACK_API_KEY"),
});

var tx = await vs.Transcriptions.CreateLiveAsync(new CreateLiveTranscription
{
    Name = "Town hall",
    Settings = new Settings { SpokenLanguage = "en" },
});

var broadcast = await vs.Broadcasts.CreateAsync(new CreateBroadcast { Name = "Town hall" });
await vs.Transcriptions.AttachBroadcastAsync(tx.Id, broadcast.Id);
Console.WriteLine($"listeners open {broadcast.ShareUrl}");

var grant = await vs.Transcriptions.StartAsync(tx.Id);

// -re is not needed here: PaceAsync sends the PCM at its own pace.
using var ffmpeg = Process.Start(new ProcessStartInfo("ffmpeg", ["-loglevel", "error", "-i", "./talk.mp3", "-f", "f32le", "-ac", "1", "-ar", "16000", "-"])
{
    RedirectStandardOutput = true,
})!;
using var pcm = new MemoryStream();
await ffmpeg.StandardOutput.BaseStream.CopyToAsync(pcm);

await using (var stream = await vs.Transcriptions.PublishAsync(grant, new RealtimeConnectOptions { ReadyDeadline = TimeSpan.FromSeconds(180) }))
{
    var feeder = RealtimeResource.PaceAsync(stream, pcm.ToArray()); // real time, then eof: the transcription ends
    await foreach (var frame in stream)
    {
        if (frame is TranscriptCommitted c) Console.WriteLine($"#{c.Segment.Seq} {c.Segment.Text}");
    }
    await feeder;
}

// To end without eof: await vs.Transcriptions.PauseAsync(tx.Id), then StopAsync(tx.Id).
Console.WriteLine($"ended: {(await vs.Transcriptions.GetAsync(tx.Id)).State}");
```

---

The same guide for every SDK and for plain HTTP + WebSocket: https://api.vocalstack.com/docs/guides/go-live.md. Every guide: [docs/](./).
