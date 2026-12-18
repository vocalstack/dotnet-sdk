---
name: vocalstack
description: Use when writing C# or .NET code that calls the VocalStack speech API with the VocalStack NuGet package, for example to transcribe an audio or video URL or a local file, stream live audio for realtime transcription, fetch or export a transcript (PDF, XLSX, SRT, VTT, text, Markdown, JSON), or search transcripts. Covers installing, API keys, base URLs, five copy-paste programs and error handling (401, 402, 403, 429).
---

# VocalStack .NET SDK

The VocalStack API transcribes speech (files, links, live audio), with speaker
labels and translation. The `VocalStack` package has one async client,
`VocalStackClient`, with one group per resource: `vs.Transcriptions`,
`vs.Broadcasts`, `vs.Search`, `vs.Realtime` and a few more
(listed at the end). Answers are records from `VocalStack.Models` with
PascalCase properties; every method ends in `Async` and takes a
`CancellationToken` last.

## What is what

- A **transcription** is a file, a link, a microphone or a stream, transcribed
  and stored. Create one with `await vs.Transcriptions.CreateAsync(...)`. Its id is
  what you read the transcript and exports with:
  `await vs.Transcriptions.TranscriptAsync(tx.Id)`. A live one is one continuous
  transcript however often it is paused and resumed.
- A **job** is a file or link transcription's work:
  `await vs.Transcriptions.WaitForJobAsync(tx.Id)` polls it until it is `done` or `failed`
  (`new WaitForJobOptions { OnProgress = job => ... }` sees each read: `job.State`, `job.Progress.Pct`).
- A **broadcast** is a link listeners open to follow a live transcription.
- A **realtime session** (`vs.Realtime`) is a socket you stream audio into and
  read the transcript from. Nothing is stored. "Session" means only this.

## Install

```sh
dotnet new console -o MyApp && cd MyApp   # .NET 8 or newer
dotnet add package VocalStack
```

Live transcription (program 4) also needs `ffmpeg` on PATH.

Speaker numbers start at 0. A speaker of `-1` means speaker labels were off
for that transcription, so print the text without a speaker.

## Auth and base URL

- Read the key from `VOCALSTACK_API_KEY` and pass it as `ApiKey`. It goes
  out as `Authorization: Bearer <key>`, also on sockets.
- An API key starts with `vs_key_`. There is one kind of key: every call is
  real usage on the account's plan and quotas.
- Keys are for servers. Never put a key in browser or mobile app code or in a
  URL. The API refuses a key sent from a web page (`Origin` header) or in a
  query string.
- Scopes: `read` (read transcripts, search, export), `write` (transcribe
  files and links, open realtime sessions, change things), `recordings:publish`
  (start, pause and stop a stored live transcription and send it audio), or `*`.
- Base URL: `https://api.vocalstack.com` (the default). Override it with
  `VOCALSTACK_BASE_URL` (for example, a local or staging server).

Every program below is a top-level `Program.cs` and opens the client the same
way (a null `BaseUrl` means the default):

```csharp
using VocalStack;
using VocalStack.Models;

await using var vs = new VocalStackClient(new VocalStackClientOptions
{
    BaseUrl = Environment.GetEnvironmentVariable("VOCALSTACK_BASE_URL"),
    ApiKey = Environment.GetEnvironmentVariable("VOCALSTACK_API_KEY"),
});
```

## 1. Transcribe a URL and wait for the result

The server fetches the link itself, so it must be a public http(s) address.
Private, loopback and cloud-metadata addresses are refused.

```csharp
using VocalStack;
using VocalStack.Models;

await using var vs = new VocalStackClient(new VocalStackClientOptions
{
    BaseUrl = Environment.GetEnvironmentVariable("VOCALSTACK_BASE_URL"),
    ApiKey = Environment.GetEnvironmentVariable("VOCALSTACK_API_KEY"),
});

var tx = await vs.Transcriptions.CreateFromUrlAsync(
    "https://raw.githubusercontent.com/openai/whisper/main/tests/jfk.flac",
    new CreateTranscription { Name = "JFK sample" });
var job = await vs.Transcriptions.WaitForJobAsync(tx.Id); // queued -> fetching -> transcribing -> done | failed
if (job.State != JobState.Done) throw new Exception($"transcription {job.State}: {job.Error}");
var snap = await vs.Transcriptions.TranscriptAsync(tx.Id);
foreach (var s in snap.Sentences)
    Console.WriteLine(s.Speaker >= 0 ? $"[speaker {s.Speaker}] {s.Text}" : s.Text);
Console.WriteLine($"transcription id {tx.Id}");
```

## 2. Transcribe a local file

```csharp
using VocalStack;
using VocalStack.Models;

await using var vs = new VocalStackClient(new VocalStackClientOptions
{
    BaseUrl = Environment.GetEnvironmentVariable("VOCALSTACK_BASE_URL"),
    ApiKey = Environment.GetEnvironmentVariable("VOCALSTACK_API_KEY"),
});

var tx = await vs.Transcriptions.CreateAsync(
    FileInput.FromPath(args[0]), // mp3, wav, flac, ogg, m4a, mp4 ...; also FileInput.FromBytes / FromStream
    new CreateTranscription
    {
        // Both optional: "auto" (default) | "on" | "off".
        // Off unless asked for: Summary, Title, SummaryTranslations,
        // TranslationTts (text-to-speech of translations), and ShareLink = true (a public share link).
        Settings = new SettingsPatch { SpokenLanguage = "en", SpeakerLabels = "on" },
    });
var job = await vs.Transcriptions.WaitForJobAsync(tx.Id);
if (job.State != JobState.Done) throw new Exception($"transcription {job.State}: {job.Error}");
var snap = await vs.Transcriptions.TranscriptAsync(tx.Id);
Console.WriteLine(string.Join(" ", snap.Sentences.Select(s => s.Text)));
```

## 3. Fetch a transcript or an export file

The transcript holds segments (with word timings), sentences and speakers.
Export formats are `pdf`, `xlsx`, `srt`, `vtt`, `txt`, `md` and `json`; add
`new ExportOptions { Lang = "<code>" }` for a translated file, `SpeakerLabels = "off"`
(or `"on"`, `"auto"`), `Timestamps = "off"`, `StartS`/`EndS` for one part and
`Summary = true`. `ExportAsync` returns the file's bytes.
`Transcriptions.GetAsync(id)` and `Transcriptions.SummaryAsync(id)` carry `KeyPoints`
(3 to 7 sentences) beside the summary of a transcription over five minutes.

```csharp
using VocalStack;

await using var vs = new VocalStackClient(new VocalStackClientOptions
{
    BaseUrl = Environment.GetEnvironmentVariable("VOCALSTACK_BASE_URL"),
    ApiKey = Environment.GetEnvironmentVariable("VOCALSTACK_API_KEY"),
});

var txId = args[0];
var snap = await vs.Transcriptions.TranscriptAsync(txId);
Console.WriteLine($"{snap.Segments.Count} segments, {snap.Sentences.Count} sentences, state {snap.State}");
await File.WriteAllBytesAsync("transcript.srt", await vs.Transcriptions.ExportAsync(txId, "srt"));
```

## 4. Live transcription from a microphone or a file

A live transcription takes raw PCM: 32-bit float little-endian, 16 kHz, mono.
Create it, start it, and open the publisher socket the grant names.
Here ffmpeg decodes a file, and `RealtimeResource.PaceAsync` sends it at
realtime speed and then calls `EofAsync()`. For a microphone, start ffmpeg on
the microphone (`-f avfoundation -i :0` on macOS, `-f pulse -i default` on
Linux) and pass its standard output to `stream.SendAudioAsync(stdout)`, which
sends it as it arrives and then `eof`.

```csharp
using System.Diagnostics;
using VocalStack;
using VocalStack.Models;

await using var vs = new VocalStackClient(new VocalStackClientOptions
{
    BaseUrl = Environment.GetEnvironmentVariable("VOCALSTACK_BASE_URL"),
    ApiKey = Environment.GetEnvironmentVariable("VOCALSTACK_API_KEY"),
});

var tx = await vs.Transcriptions.CreateLiveAsync(new CreateLiveTranscription
{
    Name = "Live demo",
    Settings = new Settings { SpokenLanguage = "en" },
});
var grant = await vs.Transcriptions.StartAsync(tx.Id);

var ffmpeg = Process.Start(new ProcessStartInfo("ffmpeg", ["-loglevel", "error", "-i", args[0], "-f", "f32le", "-ac", "1", "-ar", "16000", "-"])
{
    RedirectStandardOutput = true,
})!;
using var pcm = new MemoryStream();
await ffmpeg.StandardOutput.BaseStream.CopyToAsync(pcm);

// A cold engine can take a while to load, so allow a long ready deadline.
await using (var stream = await vs.Transcriptions.PublishAsync(grant, new RealtimeConnectOptions { ReadyDeadline = TimeSpan.FromSeconds(180) }))
{
    var feeder = RealtimeResource.PaceAsync(stream, pcm.ToArray()); // then EofAsync(), which ends the transcription
    await foreach (var frame in stream)
    {
        if (frame is TranscriptCommitted c) Console.WriteLine($"[speaker {c.Segment.Speaker}] {c.Segment.Text}");
    }
    await feeder;
}

// To end it without eof: vs.Transcriptions.PauseAsync(tx.Id), then vs.Transcriptions.StopAsync(tx.Id).
// A stopped transcription cannot be started again: create a new one.
var snap = await vs.Transcriptions.TranscriptAsync(tx.Id);
Console.WriteLine("final: " + string.Join(" ", snap.Sentences.Select(s => s.Text)));
```

To transcribe without storing anything, use a realtime session instead:
`(await vs.Realtime.TranscribeFileAsync("talk.mp3")).Text`.

## 5. Search transcripts

```csharp
using VocalStack;

await using var vs = new VocalStackClient(new VocalStackClientOptions
{
    BaseUrl = Environment.GetEnvironmentVariable("VOCALSTACK_BASE_URL"),
    ApiKey = Environment.GetEnvironmentVariable("VOCALSTACK_API_KEY"),
});

var res = await vs.Search.QueryAsync(args[0], new SearchOptions { Limit = 5 }); // 2+ characters
foreach (var h in res.Hits)
    Console.WriteLine($"{h.LinkName} @ {h.MediaStart:F1}s [speaker {h.Speaker}]: {h.Text} (transcription {h.TranscriptionId})");
```

By meaning, in any language, even with none of the words (vector search). Each
hit's `Passage` is its whole paragraph: give the passages to your own model as
context to answer questions about what was said (RAG). Pay as you go counts 60
an hour (`Allowance`); Premium and Enterprise have no limit.

```csharp
var res = await vs.Search.VectorAsync("how much does housing cost");
foreach (var h in res.Hits)
    Console.WriteLine($"{h.Similarity:F2} {h.Passage.MediaStart} {h.Passage.Text}");
```

## Errors

A failed call throws `VocalStack.VocalStackException` with `.Code`, `.Message`,
`.Status`, `.Retryable`, `.Details` (the body's `data.details`, a `JsonElement`),
`.Headers`, `.RetryAfter` (a `TimeSpan`, from `Retry-After`) and `.ResponseBody`.
A `429`, and a `503 unavailable` on a call that is safe to repeat, is retried
for you after its `Retry-After`, twice by default (`MaxRetries` on the options).

| Status | `Code` | What to do |
|---|---|---|
| 401 | `invalid_token`, `key_expired`, `key_revoked` | Check `VOCALSTACK_API_KEY`. Use the replacement key, or create a new one. |
| 403 | `forbidden` | Usually a missing scope: the message names it, and `e.Headers["www-authenticate"]` lists the scopes the route needs. A suspended key or account gets `suspended`. |
| 403 | `terms_acceptance_required` | The account has not accepted the current Terms of Service and Privacy Policy: someone signs in to the Dashboard and accepts them (an organisation's keys work once an owner or admin has). Not retryable until then. |
| 402 | `insufficient_credit` | The account's credit is out, or does not cover the transcription: every transcription is billed at least the plan's minimum (`Rates.MinimumSeconds`, 5 minutes). `Details`: `balance`, `plan`, `topUpUrl`, and `required` when the cost was known up front. Add credit; `await vs.Billing.GetAsync()` shows the balance. |
| 409 | `payment_method_required` | Auto top-up (`vs.Billing.SetAutoTopUpAsync`) and the portal (`vs.Billing.PortalAsync()`) need a payment first (`vs.Billing.CreateCheckoutAsync(new CreateCheckout { Kind = "topup", Amount = 25, AcceptTerms = true })` opens one; a signed-in person's token, never an API key). |
| 402 | `quota_exceeded` | The plan's transcriptions-at-once limit is reached. `Details`: `metric` (`concurrent_transcriptions`), `limit`, `used`, `plan`, `topUpUrl`. |
| 429 | `rate_limited` | Retried automatically; if it still fails, wait `e.RetryAfter`. Every response carries `RateLimit-Limit`, `RateLimit-Remaining` and `RateLimit-Reset`. |
| 503 | `unavailable` | The service is waking (its database was asleep). Retried automatically after `Retry-After` (2 s) on calls that are safe to repeat: GET, HEAD, DELETE, or any call with an `idempotencyKey`. A create without a key is not retried: retry it yourself, with an `idempotencyKey` so it cannot run twice. A realtime socket refused this way throws `unavailable`; a bare 503 there is `capacity_exceeded`. |

```csharp
try
{
    await vs.Search.QueryAsync("country");
}
catch (VocalStackException e) when (e.Code is "insufficient_credit" or "quota_exceeded")
{
    Console.WriteLine($"billing: {e.Message} {e.Details}");
}
catch (VocalStackException e)
{
    Console.WriteLine($"{e.Status} {e.Code} {e.Message}");
}
```

## More

- The other groups: `vs.Transcriptions` (also `ListAsync`, `ListPageAsync`, `GetAsync`,
  `UpdateAsync`, `ArchiveAsync`, `RestoreAsync`, `PurgeAsync`, `ListShareLinksAsync`,
  `CreateShareLinkAsync`, `ListScriptsAsync`, `PauseAsync`, `ResumeAsync`, `StopAsync`,
  `SummarizeAsync`, `SummaryAsync`, `TranslationAsync`, `AudioAsync`, `SubscribeAsync`,
  `HistoryAsync`, `CorrectionsAsync`, `ApplyCorrectionsAsync`, `RequestVoiceAsync`),
  `vs.Uploads` (`SendAsync`, a large file in parts), `vs.Corrections` (`RevertAsync`),
  `vs.ShareLinks`, `vs.Speakers` (with `InviteAsync`, `ListInvitesAsync`, `RenewInviteAsync`,
  `CancelInviteAsync`), `vs.SpeakerInvites` (the invited person's link, no key), `vs.Voices`,
  `vs.Broadcasts`, `vs.Me` (`GetAsync`), `vs.Languages`, `vs.Rtmp`, `vs.Events`,
  `vs.Tags`, `vs.Notion`, `vs.Billing`, `vs.Connect`,
  `vs.Support` (`CreateTicketAsync`, a message to support; `ListTicketsAsync`, `GetTicketAsync`,
  `ReplyTicketAsync`, `CloseTicketAsync` to read support's answers and reply), `vs.MetadataFields`
  (`ListAsync`, `CreateAsync`, `UpdateAsync`, `DeleteAsync`: the workspace's metadata fields;
  `vs.Transcriptions.ListAsync(Lifecycle.Active, new TranscriptionFilter { Metadata = new Dictionary<string, string> { ["preacher"] = "John Smith" } })`
  filters by them), `vs.Meta`.
  Each method is its operation's name in the OpenAPI document, in PascalCase with
  `Async` (`transcriptions.create` is `POST /v1/transcriptions`).
- `<base>/llms.txt` lists every operation in a form written for agents.
  `<base>/llms-full.txt` adds parameters, auth mode, tier and scopes.
- `<base>/docs` is the interactive reference. `<base>/v1/openapi.json` is
  the OpenAPI document; the SDK's models are generated from it.
