# Quickstart

> An API key, the SDK, and your first transcript in a dozen lines.

| Endpoint | What it does |
|---|---|
| `POST /v1/transcriptions` | Create a transcription |
| `GET /v1/transcriptions/{id}/job` | Get a job |
| `GET /v1/transcriptions/{id}/transcript` | Get a transcript |

Three steps: create an API key, install the SDK, transcribe a file. The program at the end uploads `talk.mp3` (any mp3, wav, flac, ogg, m4a or mp4 works), waits for its job and prints the transcript.

## 1. Create an API key

Open Developers → API keys and create a key with the **Read** and **Write** permissions. It is shown once: copy it into `VOCALSTACK_API_KEY`. By default a key reaches only what it creates; to read transcriptions made in the dashboard too, pick **Everything on this account** on its **Reach** tab (you can change it later with **Edit key**).

A key is for servers and scripts. The API refuses one sent from a web page or in a URL, so never put it in browser or app code; a browser or a phone streams through a session your server creates (see [Stream a microphone](stream-a-microphone.md)).

## 2. Install the SDK

One client, `VocalStackClient`, grouped by resource: `vs.Transcriptions`, `vs.Broadcasts`, `vs.Realtime` and a few more. It runs on .NET 8 or newer and installs from NuGet.

```sh
dotnet add package VocalStack
```

## 3. Transcribe a file

Transcribing a file is asynchronous: the upload answers at once with a transcription and its job, the job runs on the server, and the transcript is read when the job is done. There are no webhooks: `vs.Transcriptions.WaitForJobAsync` polls the job for you (every 2 s by default).

Every transcription is real usage: its audio spends the account's credit at the plan's rate per hour, billed per second with at least the plan's minimum per transcription (`Rates.MinimumSeconds` on `vs.Billing.GetAsync()`), and when the credit does not cover a new one the API answers `402 insufficient_credit` ([Errors, retries and limits](errors-and-limits.md)). [Transcribe a file](transcribe-a-file.md) covers the job's states, progress and exports.

## 4. Next

- [Transcribe a link](transcribe-a-link.md): the server fetches a public URL, a YouTube video, or a video on Vimeo, SoundCloud, TikTok, X and other sites.
- [Stream a microphone](stream-a-microphone.md): live audio in, transcript events out, over one WebSocket.
- [Errors, retries and limits](errors-and-limits.md): what to do with a 402, a 429 or a 503.

## Complete code

Each program runs as it is once `VOCALSTACK_API_KEY` holds one of your API keys.

### `Terminal`

```bash
export VOCALSTACK_API_KEY="<your API key>"
dotnet new console -o Quickstart && cd Quickstart
dotnet add package VocalStack
# replace Program.cs with the program below
dotnet run
```

### `Program.cs`

```csharp
using VocalStack;
using VocalStack.Models;

await using var vs = new VocalStackClient(new VocalStackClientOptions
{
    BaseUrl = "https://api.vocalstack.com",
    ApiKey = Environment.GetEnvironmentVariable("VOCALSTACK_API_KEY"),
});

var tx = await vs.Transcriptions.CreateAsync(FileInput.FromPath("./talk.mp3"));
var job = await vs.Transcriptions.WaitForJobAsync(tx.Id); // queued -> transcribing -> done
if (job.State != JobState.Done) throw new Exception($"transcription {job.State}: {job.Error}");

var snapshot = await vs.Transcriptions.TranscriptAsync(tx.Id);
foreach (var sentence in snapshot.Sentences) Console.WriteLine(sentence.Text);
```

---

The same guide for every SDK and for plain HTTP + WebSocket: https://api.vocalstack.com/docs/guides/quickstart.md. Every guide: [docs/](./).
