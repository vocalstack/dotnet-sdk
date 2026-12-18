# Search your transcriptions

> Find transcriptions by words in their name or link, site, language, kind, tag and date, keep the shared ones, and play each with its share code.

| Endpoint | What it does |
|---|---|
| `GET /v1/transcriptions` | List transcriptions |
| `POST /v1/transcriptions/{id}/share-links` | Create a share link |

`GET /v1/transcriptions` takes the same filters as the dashboard's search: give any of them and every one must match. The server filters before it pages, so `Total` is the number of matches and `NextCursor` pages through matches only. In the SDK the filters are a `TranscriptionFilter`.

## 1. Filter the list

| `TranscriptionFilter` | Keeps |
|---|---|
| `Q` | Every word in the name, the source's name or its link, in any case: `Q = "team meeting"` |
| `Site` | Links from that site, by its id: `youtube`, `vimeo`, `loom`, `soundcloud`, `twitch`… |
| `Language` | That spoken language, set or detected: `en`, `es`… |
| `Kind` | `file` (an upload), `link` (a URL) or `live` (a microphone or a stream) |
| `Tag` | That tag, by its id or its name (`vs.Tags.ListAsync()`) |
| `Origin` | Where it was made: `dashboard`, `api`, `extension`… |
| `Broadcast` | The live transcriptions feeding that broadcast, by its id |
| `CreatedAfter`, `CreatedBefore` | A `DateTimeOffset`, sent as an RFC 3339 time |
| `Metadata` | Metadata field key to value, as `vs.MetadataFields.ListAsync()` gives the keys |

The lifecycle is the first argument: `Lifecycle.Active` (the default), `Lifecycle.Archived` or `"all"`. Every English YouTube interview made this year is `new TranscriptionFilter { Q = "interview", Site = "youtube", Language = "en", CreatedAfter = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) }`. A value that does not parse (a `Kind` of `video`) is `400 invalid_options`. `ListAsync` reads every page of matches and `ListPageAsync` reads one.

## 2. Keep the shared ones

`Shared = true` keeps the transcriptions with a live share link, and each one carries `ShareCode`, the code of its newest link. `Shared = false` keeps those with none. A transcription gets a share link when it is created with `ShareLink = true`, from the dashboard's Share button, or from `vs.Transcriptions.CreateShareLinkAsync`. A revoked link no longer counts.

## 3. Play them

A share code plays in the open-source [`@vocalstack/player`](https://github.com/vocalstack/player) with no key, so the page that lists your videos needs no credential. Call the API on your server, where the API key stays, and send the page only the codes:

```tsx
import { VocalStackPlayer } from '@vocalstack/player'
import '@vocalstack/player/style.css'

export function Videos({ codes }: { codes: string[] }) {
  return codes.map((code) => <VocalStackPlayer key={code} id={code} />)
}
```

Anyone with a share code can open that transcript (`vs.ShareLinks.OpenAsync(code)`, `/v1/shares/{code}`): share only what you mean to publish.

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

var page = await vs.Transcriptions.ListPageAsync(limit: 20, filter: new TranscriptionFilter
{
    Q = "interview",
    Site = "youtube",
    Language = "en",
    CreatedAfter = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
});
Console.WriteLine($"{page.Total} match");

var videos = await vs.Transcriptions.ListAsync(Lifecycle.Active, new TranscriptionFilter { Shared = true, Q = "interview", Site = "youtube" });

var codes = videos.Select(v => v.ShareCode).ToList();
Console.WriteLine(string.Join(", ", codes));
```

---

The same guide for every SDK and for plain HTTP + WebSocket: https://api.vocalstack.com/docs/guides/search-transcriptions.md. Every guide: [docs/](./).
