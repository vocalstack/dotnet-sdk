# VocalStack for .NET

The VocalStack speech API for .NET (net8.0 or newer): one client,
`VocalStackClient`, with one group per resource. Every call is `async` and takes
a `CancellationToken`. Requests go through `HttpClient`; answers are records
generated from the API's one OpenAPI document (`/v1/openapi.json`), in the
`VocalStack.Models` namespace. There are no dependencies beyond the .NET
libraries.

Read more about VocalStack and our other SDKs on the [VocalStack website](https://vocalstack.com/).

```csharp
using VocalStack;
using VocalStack.Models;

await using var vs = new VocalStackClient(Environment.GetEnvironmentVariable("VOCALSTACK_API_KEY")!); // BaseUrl defaults to https://api.vocalstack.com

var tx = await vs.Transcriptions.CreateFromUrlAsync("https://example.com/talk.mp3"); // or CreateAsync(FileInput.FromPath("talk.mp3"))
var job = await vs.Transcriptions.WaitForJobAsync(tx.Id);                             // done | failed | cropping
var snap = await vs.Transcriptions.TranscriptAsync(tx.Id);
Console.WriteLine(string.Join(" ", snap.Sentences.Select(s => s.Text)));
await File.WriteAllBytesAsync("talk.srt", await vs.Transcriptions.ExportAsync(tx.Id, "srt"));
```

## Install

```sh
dotnet add package VocalStack
```

<!-- sdk-docs: generated from the VocalStack API guides; edits here are overwritten -->

## Guides

- [Quickstart](https://github.com/vocalstack/dotnet-sdk/blob/main/docs/quickstart.md): An API key, the SDK, and your first transcript in a dozen lines.
- [Transcribe a file](https://github.com/vocalstack/dotnet-sdk/blob/main/docs/transcribe-a-file.md): Upload a file, wait for its job, read the transcript and export it. Asynchronous; nothing to keep open.
- [Transcribe a link](https://github.com/vocalstack/dotnet-sdk/blob/main/docs/transcribe-a-link.md): The server fetches a public URL, a YouTube video or a post on a video or audio site, then transcribes it like a file. Asynchronous, with a fetch phase first.
- [Search your transcriptions](https://github.com/vocalstack/dotnet-sdk/blob/main/docs/search-transcriptions.md): Find transcriptions by words in their name or link, site, language, kind, tag and date, keep the shared ones, and play each with its share code.
- [Stream a microphone](https://github.com/vocalstack/dotnet-sdk/blob/main/docs/stream-a-microphone.md): Live audio in, transcript events out, over one WebSocket. Drafts replace the live tail; commits append.
- [Stream a file at full speed](https://github.com/vocalstack/dotnet-sdk/blob/main/docs/stream-a-file.md): Send a file's bytes through a realtime session and read the transcript as fast as the server makes it. Nothing is stored.
- [Go live](https://github.com/vocalstack/dotnet-sdk/blob/main/docs/go-live.md): Publish live audio to a stored transcription, and put it on a broadcast link listeners open. Control is HTTP; audio is one WebSocket.
- [Listen](https://github.com/vocalstack/dotnet-sdk/blob/main/docs/listen.md): Follow a transcription as it happens, in any language: subscribe, catch up from a snapshot, then apply live frames in order.
- [Live translation and spoken translations](https://github.com/vocalstack/dotnet-sdk/blob/main/docs/translation-and-voices.md): Translate a stream as it is spoken, and have each translated sentence spoken back in a voice. Text frames and audio clips, over the same socket.
- [Connect an app with one click](https://github.com/vocalstack/dotnet-sdk/blob/main/docs/connect-an-app.md): Let the people who use your app connect their VocalStack account with one Authenticate click — OAuth 2.0 authorization code with PKCE, where the access token is an API key — instead of pasting a key.
- [Errors, retries and limits](https://github.com/vocalstack/dotnet-sdk/blob/main/docs/errors-and-limits.md): One error envelope everywhere; what to retry (429, 503 unavailable) and how to make a retry safe (Idempotency-Key); credit, plan limits and the 402s.

<!-- /sdk-docs -->

## What is what

| Name | What it is | Group |
|---|---|---|
| realtime session | a signed token plus one socket; nothing stored | `vs.Realtime` |
| broadcast | the link listeners open | `vs.Broadcasts` |
| transcription | a file, link, microphone or stream, transcribed and stored | `vs.Transcriptions` |
| job | a file or link transcription's work | `vs.Transcriptions.JobAsync`, `WaitForJobAsync` |

The other groups: `vs.Uploads`, `vs.Corrections`, `vs.ShareLinks`, `vs.Tags`,
`vs.Notion`, `vs.MetadataFields`, `vs.Speakers`, `vs.SpeakerInvites`,
`vs.Voices`, `vs.Search`, `vs.Support`, `vs.Me`, `vs.Connect`, `vs.Billing`,
`vs.Languages`, `vs.Rtmp`, `vs.Events`, `vs.Meta`. Method names are the
document's `operationId`s in PascalCase with `Async` (`transcriptions.createLive`
is `vs.Transcriptions.CreateLiveAsync`). Request bodies are the generated
records, filled with object initializers
(`new CreateTranscription { Settings = new SettingsPatch { SpokenLanguage = "en" } }`);
unset fields are left out of the request. Lists return `IReadOnlyList<T>` and
read every page (`ListPageAsync` and the `*PageAsync` methods read one); binary
answers (`ExportAsync`, `AudioClipAsync`, `Speakers.SampleAsync`, ...) return
`byte[]`. Enumerated values are plain strings, with the known ones as constants
(`JobState.Done`, `Lifecycle.Archived`), so a value the server adds later never
breaks a client. A field the SDK does not know yet is kept in each record's
`ExtensionData`.

```csharp
new VocalStackClient(new VocalStackClientOptions
{
    BaseUrl = null,                 // default https://api.vocalstack.com
    ApiKey = null,                  // an API key (vs_key_...), for a server
    Token = null,                   // or: an access token / browser token
    TokenProvider = null,           // or: a callback read per request
    ActingPrincipal = null,         // act for a workspace (X-Acting-Principal)
    DeviceId = null,
    MaxRetries = 2,                 // 429s, and 503 unavailable on safe calls, retried after Retry-After
    Timeout = TimeSpan.FromSeconds(300),
    ReadyDeadline = TimeSpan.FromSeconds(30), // how long a socket may take to report ready
});
```

### Your own HttpClient

Pass an `HttpClient` to share a handler, a proxy or `IHttpClientFactory` with the
rest of your app. Sockets are opened through the same client.

```csharp
builder.Services.AddHttpClient("vocalstack");
builder.Services.AddSingleton(sp => new VocalStackClient(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient("vocalstack"),
    new VocalStackClientOptions { ApiKey = builder.Configuration["VocalStack:ApiKey"] }));
```

A client you hand an `HttpClient` to does not dispose it. Turn automatic
redirects off on its handler if you call `Transcriptions.AudioAsync` (it returns
the signed media URL the server redirects to; with redirects on it still
returns the final URL, after the download has started).

## Realtime sessions and live transcriptions

```csharp
await using var vs = new VocalStackClient(key);

// Nothing stored: a file through one socket.
var result = await vs.Realtime.TranscribeFileAsync("meeting.mp3", new SessionOptions { SpokenLanguage = "en" });
Console.WriteLine(result.Text);

// A stored live transcription: start it, stream raw PCM
// (f32le, 16 kHz, mono) into the publisher socket.
var tx = await vs.Transcriptions.CreateLiveAsync(new CreateLiveTranscription { Name = "Standup" });
var grant = await vs.Transcriptions.StartAsync(tx.Id);
await using var stream = await vs.Transcriptions.PublishAsync(grant);
var feeder = RealtimeResource.PaceAsync(stream, pcm); // then EofAsync()
await foreach (var frame in stream)
{
    if (frame is TranscriptCommitted c) Console.WriteLine($"{c.Segment.Speaker} {c.Segment.Text}");
}
await feeder;
```

`RealtimeResource.PaceAsync` is the static helper that sends a PCM buffer at
real-time speed and then calls `EofAsync`. A session takes audio as
`ReadOnlyMemory<byte>` chunks, `float[]` samples, a `Stream`
(`SendAudioAsync(stream)` reads it to its end, then sends `eof`) or an
`IAsyncEnumerable<ReadOnlyMemory<byte>>`. Iterating it (`await foreach`) yields
the `transcript.*` frames as `ServerFrame` records: match on
`TranscriptCommitted`, `TranscriptDraft`, `TranscriptTranslated`,
`TranscriptSentence`, `TranscriptVoice` and the rest. `OnFrame` on
`RealtimeConnectOptions` sees every frame, lifecycle ones included.
`CollectAsync` reads a session to its end into a `RealtimeTranscript`
(`Segments`, one per `seq`, the last received; `Text`; `DoneReason`; `Stats`).

- `transcript.draft` frames **fully replace** the live tail; never append them.
- `transcript.committed` segments are immutable, gapless by `Segment.Seq`,
  and carry word timings.
- A reconnect of a live session says `last_seq=<n>` in the stream URL's query,
  the highest `seq` of the committed lines it received (nothing before the
  first), so the server sends only the lines after it. A server that does not
  read it sends the committed lines the client may not have received again,
  and a line that did arrive then comes a second time: keep lines by `seq`.
- A connection that dies without closing (a network change, a frozen path) is
  noticed: every connect says `heartbeat=1` in the stream URL's query, and a
  server that answers with `heartbeatS` on `session.ready` sends a
  `session.heartbeat` frame that often. When nothing at all arrived for three
  times `heartbeatS` the socket is dropped and the session goes on as after a
  socket lost with no close frame. The reconnect after any live socket lost
  with no close frame offers the audio still kept (`kept_from=<byte>`), and
  sends it again from the byte `session.ready` names (`resumeFrom`); when it
  names none, nothing is sent again. A server that sends no `heartbeatS` is
  never judged by its silence. `Heartbeat = false` on `RealtimeConnectOptions`
  turns it off.
- A dropped connection ends the realtime session (to go on, create a new one),
  except after a restart close (1012) or when the server it was on died: the
  SDK then reconnects to the same `streamUrl` and the session goes on. A
  restart close that comes before `session.ready` is followed the same way
  inside the connect (about 1, 2 and 4 s apart, three more tries at most).
- After a restart close, when the server says how many bytes it took
  (`taken=`), the SDK sends the audio after that byte again. For this a
  session keeps the last 30 seconds of audio sent, about 1.9 MB at 16 kHz mono.
  `ResendBuffer` (or `ResendBufferBytes`) on `RealtimeConnectOptions` changes
  the size, zero keeps nothing, and `OnAudioLost(bytes)` is called when some
  audio could not be sent again. A file given to `SendFileAsync` or
  `TranscribeFileAsync` is not kept: it is read again from the byte the server
  named, or, on a file session (`input.kind` `file`), sent again from its first
  byte. So give a path, bytes or a seekable stream rather than one that can be
  read only once. The reconnecting runs on the session's own background task,
  so a caller that only sends audio is carried on as well; frames read
  meanwhile are kept for the iterator.
- When the session could not be carried on it ends with an error: iterating
  it throws the `VocalStackException`, and `OnAudioLost` is called with the
  bytes that were waiting and with the size of every `SendAudioAsync` made
  after the end. `SendAudioAsync` itself never throws it.
- A file or link session's socket URL says `refile=1` when the client can
  start over (`Refile = true`; `TranscribeFileAsync` and `TranscribeUrlAsync`
  set it themselves). Only then does the server, when its machine stops
  mid-way, transcribe again from the start on the next socket; `Reruns` counts
  the restarts, and `CollectAsync` keeps the last run alone.
- Every connect of a session that keeps audio adds `resend=<ms>` to the stream
  URL's query, the length of its buffer in milliseconds (`resend=30000` by
  default).
- A reconnect the server answers with 503 "try again" is tried for up to about
  90 seconds before the session ends with `engine_lost`. A 503 that carries
  `Retry-After` is tried again after that long.
- Sessions, subscriptions and event sockets are `IAsyncDisposable`: disposing
  closes the socket and stops their background tasks. Cancelling the token of
  an `await foreach` stops reading without closing the session.

## Errors

`VocalStackException` carries `Code` (the contract's error code), `Message`,
`Status`, `Retryable`, `Details` (a `JsonElement`: quota numbers, code
suggestions), `Headers`, `RetryAfter` and `ResponseBody`.

Verified against a language-agnostic conformance suite shared by every
VocalStack SDK. For agents: `SKILL.md`.
