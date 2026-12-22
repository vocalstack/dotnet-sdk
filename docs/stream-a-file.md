<!-- Generated from https://api.vocalstack.com/docs/guides/stream-a-file.md; edits here are overwritten. -->

# Stream a file at full speed

> Send a file's bytes through a realtime session and read the transcript as fast as the server makes it. Nothing is stored.

| Endpoint | What it does |
|---|---|
| `POST /v1/realtime/sessions` | Create a realtime session |
| `WS /v1/realtime/sessions/{token}/socket` | Connect to the `streamUrl` a realtime session returned (treat it as opaque). |

A realtime session can take a whole file instead of a live microphone: you send the file's own bytes (mp3, wav, flac, ogg, m4a, a video…), the server decodes them and transcribes at full speed, many times faster than the audio plays, and the transcript comes back over the same socket. Nothing is stored. When you want the transcript kept, shareable and exportable, create a transcription instead ([Transcribe a file](transcribe-a-file.md)).

1. You → VocalStack: `POST /v1/realtime/sessions` (input: { kind: "file" })
2. VocalStack → you: `{ streamUrl }`
3. You → VocalStack: `open a WebSocket to streamUrl`
4. VocalStack → you: `session.ready`
5. You → VocalStack: `the file's bytes` (binary frames, as fast as the socket takes them)
6. You → VocalStack: `{"type":"eof"}` (transcription starts here)
7. VocalStack → you: `transcript.progress` (every few seconds)
8. VocalStack → you: `transcript.committed` (appends a final segment)
9. VocalStack → you: `session.done`

## 1. Create a file session

`POST /v1/realtime/sessions` with `input: { kind: "file" }` and the usual options (`spokenLanguage`, `translate`, `speakerLabels`). A file session sends no drafts unless you ask (`events: { drafts: true }`): a draft previews a live tail, and a file has none. The file's decoded length must fit `limits.maxDurationS` (`GET /v1/realtime/capabilities`); a longer one is refused with `invalid_audio`. With `input: { kind: "url", url: "https://…" }` the server fetches the file itself: open the socket, send no bytes and no `eof`, and read the same frames.

## 2. Send the bytes

Open the socket, wait for `session.ready`, then send the file as binary frames in chunks (the SDKs send 256 KB at a time and hold back while the socket's buffer is full), followed by `{"type":"eof"}`. Transcription starts at `eof`: no transcript frame arrives before it. `vs.realtime.transcribeFile` (TypeScript and Swift), `vs.realtime.transcribe_file` (Python and Ruby), `$vs->realtime->transcribeFile` (PHP), `vs.realtime().transcribeFile` (Java), `vs.Realtime.TranscribeFileAsync` (C#) and `vs.Realtime.TranscribeFile` (Go) do all of this in one call.

## 3. Follow the progress

`transcript.progress` arrives on a timer (it is also the keep-alive) with `processedS`, the media seconds transcribed so far, and `totalS` once the file's length is known. Commits arrive as they are made, in order, with gapless `seq`; append them.

```text
+0.0s {"type":"session.ready"}
+2.1s {"type":"transcript.progress","processedS":0,"totalS":184.2}
+4.1s {"type":"transcript.progress","processedS":31.5,"totalS":184.2}
+4.3s {"type":"transcript.committed","segment":{"seq":0,"start":0.0,"end":4.2,"text":"Welcome back to the show.","speaker":0,"words":[{"start":0.0,"end":0.4,"text":"Welcome"},{"start":0.4,"end":0.7,"text":"back"},{"start":0.7,"end":0.9,"text":"to"},{"start":0.9,"end":1.0,"text":"the"},{"start":1.0,"end":1.4,"text":"show."}]}}
+4.4s {"type":"transcript.committed","segment":{"seq":1,"start":4.6,"end":9.8,"text":"Today we are talking about rivers.","speaker":0,"words":[{"start":4.6,"end":4.9,"text":"Today"},{"start":4.9,"end":5.1,"text":"we"},{"start":5.1,"end":5.3,"text":"are"},{"start":5.3,"end":5.8,"text":"talking"},{"start":5.8,"end":6.1,"text":"about"},{"start":6.1,"end":6.7,"text":"rivers."}]}}
+6.1s {"type":"transcript.progress","processedS":96.0,"totalS":184.2}
+8.0s {"type":"transcript.progress","processedS":184.2,"totalS":184.2}
+8.2s {"type":"session.done","reason":"eof","stats":{"audioS":184.2,"processingS":6.1,"realtimeFactor":30.2}}
```

## 4. Finish

After the last commit the server sends `session.done`: `reason` is `eof`, or `max_duration` when a file with no declared length ran past the limit and was cut, and `stats.realtimeFactor` says how much faster than real time it ran. The socket then closes. A server that restarts goes on serving a file's socket until it has to go, and sends it no restart close. When the file is not done by then, the socket drops with no close frame and the same `streamUrl` is accepted once, within about 90 seconds: the server keeps nothing of an upload it did not finish, so send the file again from its first byte, and it is transcribed again from its start (the SDKs do this when given a path, a Blob or bytes). After that, create a new realtime session.

## Complete code

Each program runs as it is once `VOCALSTACK_API_KEY` holds one of your API keys.

### `Program.cs`

```csharp
using VocalStack;
using VocalStack.Models;

await using var vs = new VocalStackClient(new VocalStackClientOptions
{
    BaseUrl = "https://api.vocalstack.com",
    ApiKey = Environment.GetEnvironmentVariable("VOCALSTACK_API_KEY"),
});

// TranscribeFileAsync creates the file session, sends the bytes and eof, and
// collects what comes back. Nothing is stored.
var result = await vs.Realtime.TranscribeFileAsync(
    "./talk.mp3",
    new SessionOptions { SpokenLanguage = "en", SpeakerLabels = "on" },
    onProgress: p => Console.WriteLine($"{p.ProcessedS:F0} s of {p.TotalS?.ToString("F0") ?? "?"} s"),
    onCommit: segment => Console.WriteLine($"#{segment.Seq} [{segment.Speaker}] {segment.Text}"));

Console.WriteLine(result.Text);
Console.WriteLine($"{result.DoneReason}: {result.Stats?.RealtimeFactor}× real time");
```

---

The same guide for every SDK and for plain HTTP + WebSocket: https://api.vocalstack.com/docs/guides/stream-a-file.md. Every guide: [docs/](./).
