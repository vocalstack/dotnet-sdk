# Transcribe a file

> Upload a file, wait for its job, read the transcript and export it. Asynchronous; nothing to keep open.

| Endpoint | What it does |
|---|---|
| `POST /v1/transcriptions` | Create a transcription |
| `GET /v1/transcriptions/{id}/job` | Get a job |
| `GET /v1/transcriptions/{id}/transcript` | Get a transcript |
| `GET /v1/transcriptions/{id}/export` | Export a transcription |

A file transcription is stored: it is listed under Transcriptions, can be shared and exported, and its transcript can be read any time later. The work is asynchronous. The upload answers at once; the server transcribes at full speed (much faster than the audio plays) while you wait on its job: upload, then read the job until it is `done`, then read the transcript.

To transcribe without storing anything, stream the file through a realtime session instead ([Stream a file at full speed](stream-a-file.md)).

## 1. Upload the file

`POST /v1/transcriptions` takes the file as `multipart/form-data` (`file`, plus an optional `options` part, JSON) and answers `201` with the transcription. Its `Id` is what everything that follows is addressed by. In the SDK, `vs.Transcriptions.CreateAsync(FileInput, CreateTranscription?)` sends both; a `FileInput` is a path (`FileInput.FromPath`), bytes (`FromBytes`) or a stream (`FromStream`). A very large file can go straight to storage in parts first with `vs.Uploads.SendAsync(file)`, then `CreateAsync(new CreateTranscription { UploadId = upload.Id })`.

`Settings` are optional: `SpokenLanguage` (a code such as `en`; absent, the language is detected), `SpeakerLabels` (`auto` by default: lines are labelled once a second speaker is heard; `on` or `off`). The extras are off unless asked for: `Summary` and `Title` (the language model's summary and title, read with `vs.Transcriptions.SummaryAsync`), `SummaryTranslations`, and `TranslationTts` (text-to-speech of translations: each translation language a listener reads is spoken). `Translate` lists up to 10 languages every line is translated into as the file is transcribed, kept with the transcript; with `TranslationTts` on, the finished file is also read aloud in each ([Translation](translation-and-voices.md)). `ShareLink = true` beside `Settings` makes a public share link to the transcript. A transcription under a minute never gets a summary, a title or voices; one over five minutes also gets `KeyPoints` beside its summary (3 to 7 of the most important points made, one sentence each, in the summary's language), on the transcription and on the summary. Most audio and video files (mp3, wav, flac, ogg, m4a, mp4…) up to the size in `vs.Realtime.CapabilitiesAsync()` (`Limits.MaxUploadBytes`) are accepted; a video keeps only its audio.

Send an idempotency key with the upload. If the API answers `503 unavailable` while it wakes, the SDK retries a create only when it carries one, and a retry with the same key returns the first answer instead of a second transcription.

## 2. Wait for the job

A job moves `queued` → `transcribing` → `done`, or `failed` with `Error` and, when it is machine-readable, `ErrorCode` (`insufficient_credit`: the file costs more than the account's credit). A link job passes through `fetching` first ([Transcribe a link](transcribe-a-link.md)).

There are no webhooks. Read the job until the state is `done` or `failed`: `vs.Transcriptions.WaitForJobAsync` does it every 2 s (`WaitForJobOptions.Interval`), and hands each read to `OnProgress` with `Progress.Pct` (0 to 100) and `Progress.ProcessedS`, the media seconds done so far; the program prints a line only when the state or the percentage changes. A page that is open anyway can follow the transcription's events socket instead (`vs.Transcriptions.EventsAsync(id)`, a `job.progress` frame per step).

## 3. Read the transcript

`vs.Transcriptions.TranscriptAsync(id)` answers with the whole transcript: `Sentences` (what to show people, with `Speaker`, `Start` and `End` in seconds), `Segments` (with word timings in `Words`) and `Speakers`. Speakers are numbered from 0; `-1` means speaker labels were off. Pass `lang: "es"` to read it translated.

## 4. Export it

`vs.Transcriptions.ExportAsync(id, format)` returns the file's bytes: `pdf`, `xlsx`, `srt`, `vtt`, `txt`, `md` or `json`, with `ExportOptions` for `Lang` (a translated one), `SpeakerLabels` (`auto`, `on`, `off`), `Timestamps` (`paragraph`, `line`, `off`), `StartS`/`EndS` for one part, and `Summary = true` to put the summary (and its key points) first.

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

var tx = await vs.Transcriptions.CreateAsync(
    FileInput.FromPath("./talk.mp3"),
    new CreateTranscription
    {
        Name = "Talk",
        Settings = new SettingsPatch { SpokenLanguage = "en", SpeakerLabels = "on" },
    },
    idempotencyKey: Guid.NewGuid().ToString()); // makes a retried upload safe

var last = "";
var job = await vs.Transcriptions.WaitForJobAsync(tx.Id, new WaitForJobOptions
{
    // Called on every read of the job: print it when it changes.
    OnProgress = j =>
    {
        var line = $"{j.State} {j.Progress.Pct}%";
        if (line != last)
        {
            last = line;
            Console.WriteLine(line);
        }
    },
});
if (job.State != JobState.Done) throw new Exception($"transcription {job.State}: {job.Error}");

var snapshot = await vs.Transcriptions.TranscriptAsync(tx.Id);
foreach (var s in snapshot.Sentences)
    Console.WriteLine(s.Speaker >= 0 ? $"[speaker {s.Speaker}] {s.Text}" : s.Text);

await File.WriteAllBytesAsync("talk.srt", await vs.Transcriptions.ExportAsync(tx.Id, "srt"));
Console.WriteLine("wrote talk.srt");
```

---

The same guide for every SDK and for plain HTTP + WebSocket: https://api.vocalstack.com/docs/guides/transcribe-a-file.md. Every guide: [docs/](./).
