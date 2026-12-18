# Transcribe a link

> The server fetches a public URL, a YouTube video or a post on a video or audio site, then transcribes it like a file. Asynchronous, with a fetch phase first.

| Endpoint | What it does |
|---|---|
| `GET /v1/transcriptions/probe` | Probe a link |
| `POST /v1/transcriptions` | Create a transcription |
| `GET /v1/transcriptions/{id}/job` | Get a job |
| `GET /v1/transcriptions/{id}/transcript` | Get a transcript |

Give the API a link instead of a file and it fetches the media itself: a public `http(s)` address (an mp3, a video, a podcast episode), a YouTube video, or a public video or audio post on Twitch, Facebook, Instagram, Vimeo, Dailymotion, TikTok, X, SoundCloud, Kick, Mixcloud, Bandcamp, LinkedIn, TED, Internet Archive, Streamable, Odysee, Niconico, VK, BitChute, Wistia, Vidyard, Kaltura, JW Player, Pinterest, Bluesky, Google Drive, Spreaker, iHeartRadio, Audioboom, CNN or Loom (only its audio is downloaded when the site offers it alone). The rest is [Transcribe a file](transcribe-a-file.md): a job to wait on, then the transcript.

## 1. Check the link

`vs.Transcriptions.ProbeAsync(url)` says what a link is before anything is stored: `Kind` is `file` (transcribe it here), `live` (a YouTube or Twitch live, an endless radio stream, an HLS playlist with no end) or `unknown`, and `Ok` is `false` with a `Problem` sentence when the link did not open as media (a web page, an error). For a link from a video or audio site, `SiteName` names the site and `Title`, `DurationS` and `ThumbnailUrl` describe it where the site gives them; a private post, or one that needs a sign-in, is `Ok = false` with `Reason` `forbidden`. A live link never ends, so it is not a file: record it with a live transcription whose source is the link instead ([Go live](go-live.md)).

The probe is optional, and limited to 60 calls a minute. Links to private, loopback or cloud metadata addresses are refused.

## 2. Create the transcription

`vs.Transcriptions.CreateFromUrlAsync(url, new CreateTranscription { Name = … })` (with optional `Settings`, as for a file) answers at once; the server fetches the link afterwards. It is the same call as `CreateAsync(new CreateTranscription { Url = url })`. An idempotency key makes a retried create return the first transcription instead of a second one.

## 3. Wait for the fetch and the transcription

A link job starts in `fetching`, then moves to `transcribing` and `done` (or `failed`, with `Error`). While it fetches, `Progress.Phase` is `fetching` (bytes arriving: `Progress.FetchedBytes` of `Progress.FetchTotalBytes`, when the other end says) or `extracting` (the audio is being taken out of a video), and `Progress.PhasePct` is how far that phase is. A long video takes a while to fetch; poll every few seconds (`WaitForJobAsync` with an `Interval`) rather than in a tight loop.

## 4. Read the transcript

`vs.Transcriptions.TranscriptAsync(id)`, as for a file: `Sentences`, `Segments` with word timings, `Speakers`, and `lang:` for a translation. The transcription's job keeps the link it came from (`job.Source`).

## Complete code

Each program runs as it is once `VOCALSTACK_API_KEY` holds one of your API keys.

### `Program.cs`

```csharp
using VocalStack;
using VocalStack.Models;

var url = args.Length > 0 ? args[0] : "https://raw.githubusercontent.com/openai/whisper/main/tests/jfk.flac";

await using var vs = new VocalStackClient(new VocalStackClientOptions
{
    BaseUrl = "https://api.vocalstack.com",
    ApiKey = Environment.GetEnvironmentVariable("VOCALSTACK_API_KEY"),
});

var probe = await vs.Transcriptions.ProbeAsync(url);
if (!probe.Ok) throw new Exception($"that link did not open: {probe.Problem}");
if (probe.Kind == LinkKind.Live) throw new Exception("a live link: record it with a live transcription instead");

var tx = await vs.Transcriptions.CreateFromUrlAsync(url, new CreateTranscription { Name = "From a link" }, Guid.NewGuid().ToString());

var job = await vs.Transcriptions.WaitForJobAsync(tx.Id, new WaitForJobOptions
{
    Interval = TimeSpan.FromSeconds(3),
    OnProgress = j => Console.WriteLine(j.State == JobState.Fetching
        ? $"{j.Progress.Phase ?? "fetching"} {j.Progress.PhasePct ?? 0}%"
        : $"{j.State} {j.Progress.Pct}%"),
});
if (job.State != JobState.Done) throw new Exception($"transcription {job.State}: {job.Error}");

var snapshot = await vs.Transcriptions.TranscriptAsync(tx.Id);
Console.WriteLine(string.Join(" ", snapshot.Sentences.Select(s => s.Text)));
```

---

The same guide for every SDK and for plain HTTP + WebSocket: https://api.vocalstack.com/docs/guides/transcribe-a-link.md. Every guide: [docs/](./).
