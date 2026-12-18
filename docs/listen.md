# Listen

> Follow a transcription as it happens, in any language: subscribe, catch up from a snapshot, then apply live frames in order.

| Endpoint | What it does |
|---|---|
| `GET /v1/transcriptions/{id}/transcript` | Get a transcript |
| `GET /v1/transcriptions/{id}` | Get a transcription |
| `WS /v1/transcriptions/{id}/subscribe` | Follow a recording: first frame `subscribe.ready {lastSeq}`, then `GET /v1/transcriptions/{id}/transcript` and discard buffered frames with `seq <= lastSeq`. |

Anyone allowed to read a transcription can follow it live over its subscribe socket: the owner with an API key, a reader with a share link's code, anyone at all on a public broadcast. The socket sends what changes from the moment it opens; what was said before is read once, from a snapshot. Getting the two to meet without a gap or a duplicate is the whole trick, and the cursor makes it exact. `vs.Transcriptions.SubscribeAsync` does all of it for you.

## 1. Find the transcription

Subscribing takes a transcription id. The owner has it already: the transcription's `Id` (the publish grant's `Transcription.Id` is the same), or a broadcast's `CurrentTranscription.TranscriptionId`. Each press of Record on a broadcast makes a new transcription, so a screen waiting for a broadcast to go live opens its events socket (`vs.Broadcasts.EventsAsync(id)`, or `vs.Transcriptions.EventsAsync(id)` for one transcription) and gets `transcription.started` with the `transcriptionId` the moment it does. An events socket that falls behind (it reads frames more slowly than they are sent) is closed with code 4004: reconnect. On open it sends the current `transcription.started` when a transcription is live and nothing else again, so a `transcription.ended` sent meanwhile is missed: read the transcription (`vs.Transcriptions.GetAsync(id)`) or, as its owner, the broadcast once after reconnecting.

## 2. Subscribe

The socket is `WS /v1/transcriptions/{id}/subscribe`. The owner sends the API key as `Authorization: Bearer …` (never in the URL), which `SubscribeAsync` does by default; a share link's reader passes `ShareCode` with `AsOwner = false`; a public broadcast's listener sends nothing (`AsOwner = false`). `Lang = "es"` reads it translated (through a share link, the link must allow translation), and VocalStack picks the voice that speaks it ([Live translation and spoken translations](translation-and-voices.md)). The first frame is `subscribe.ready`: the transcription's `state` and `lastSeq`, the cursor the live sequence is at.

## 3. Catch up

The snapshot is the transcript read with the same language and credential: every sentence and segment up to the snapshot's own `LastSeq`. Every durable frame on the socket carries a `cursor`, gapless per transcription; frames whose `cursor` is at or below the snapshot's `LastSeq` are in it already and are skipped, and the rest are applied in order. A listener gets a `noop` frame in place of one withheld from it, so the cursor never skips. If it does jump (a dropped frame, `subscribe.gap`), the transcript is read again with `after=<cursor>` and the subscription carries on from its `LastSeq`.

A subscription hands you a `SubscriptionSnapshot` first (`Reason` `initial`), then `SubscriptionFrame` events (`Type`, `Seq`, the frame as `Raw` JSON, or typed with `AsServerFrame()` / `AsSubscriberFrame()`), a `SubscriptionSnapshot` with `Reason` `gap` after each catch-up (merged into `sub.Snapshot`), `SubscriptionAudio` when you asked for live audio, and `SubscriptionClosed` at the end. When the catch-up read fails (a rate limit, a network blip) it holds the frames that arrive and asks again, waiting 1, 2, 4 and up to 30 seconds between tries, or as long as a rate limit asks. If the transcript still cannot be read after a minute, or the answer is a refusal, the subscription ends with a `SubscriptionClosed` whose `Reason` is `Subscription.CatchUpFailed` (`catch-up failed`): subscribe again to start from a fresh snapshot. To come back after any dropped subscription without reading the whole transcript again, pass the old subscription's `Cursor` as `Since` (`new SubscribeOptions { Since = sub.Cursor }`): its first snapshot is then only what changed after that cursor, merged like a gap. A subscriber that falls behind (it reads frames more slowly than they are sent) is closed with code 4004: subscribe again and come back from the last `Cursor`, the same way.

```text
+0.0s {"type":"subscribe.ready","transcriptionId":"5c0d…","lastSeq":41,"state":"live","instance":"api-1"}
+0.2s {"type":"(snapshot)","lastSeq":42,"text":"Good morning, everyone. Thanks for coming in today."}
+0.6s {"type":"transcript.committed","cursor":42,"seq":42,"segment":{"seq":17,"start":5.1,"end":6.0,"text":"Thanks for coming in today.","speaker":0,"words":[]}}
+1.9s {"type":"transcript.committed","cursor":43,"seq":43,"segment":{"seq":18,"start":6.4,"end":8.2,"text":"Let us start with the budget.","speaker":0,"words":[]}}
+2.2s {"type":"transcript.translated","cursor":44,"seq":18,"translations":{"es":"Empecemos por el presupuesto."}}
+3.0s {"type":"noop","cursor":45,"seq":45}
+4.4s {"type":"recording.state","cursor":46,"seq":46,"transcriptionId":"5c0d…","state":"paused"}
```

## 4. Follow it live

From there, frames arrive as the transcription goes: `transcript.committed` appends a segment (a subscriber gets no drafts), `transcript.sentence` replaces a whole sentence by `sentenceId`, `transcript.translated` fills a segment's translations, `transcript.amended` (the engine) and `transcript.corrected` (a person) rewrite one in place, and `recording.state` says `live`, `paused`, `ended`, `finalized`. Change language without reopening: `sub.SetLanguageAsync("fr")` sends `{"type":"subscribe.update","lang":"fr"}`; then read the snapshot again in it.

## 5. When it ends

At `ended` the socket stays open: corrections and the last translations can still arrive until `finalized`. Dispose the subscription when you are done. Afterwards, the snapshot is the whole transcript, and `vs.Transcriptions.GetAsync(id)` says how it ended (`State`, `EndReason`).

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

var transcriptionId = args[0]; // a transcription's id, or a broadcast's CurrentTranscription.TranscriptionId

// The owner, with the key. A share link's reader: ShareCode = "CODE", AsOwner = false.
await using var sub = await vs.Transcriptions.SubscribeAsync(transcriptionId, new SubscribeOptions { Lang = "es" });

await foreach (var ev in sub)
{
    switch (ev)
    {
        case SubscriptionSnapshot { Reason: "initial" } s:
            foreach (var sentence in s.Snapshot.Sentences)
                Console.WriteLine($"{sentence.Text} {sentence.Translations?.GetValueOrDefault("es")}");
            break;
        case SubscriptionSnapshot gap:
            foreach (var seg in gap.Snapshot.Segments) Console.WriteLine(seg.Text); // what was missed
            break;
        case SubscriptionFrame { Type: "transcript.committed" } f:
            Console.WriteLine(f.Raw.GetProperty("segment").GetProperty("text").GetString());
            break;
        case SubscriptionFrame { Type: "transcript.translated" } f:
            Console.WriteLine($"  es: {f.Raw.GetProperty("translations").GetProperty("es").GetString()}");
            break;
        case SubscriptionFrame { Type: "recording.state" } f:
            var state = f.Raw.GetProperty("state").GetString();
            Console.WriteLine($"[{state}]");
            if (state == "finalized") await sub.CloseAsync();
            break;
        case SubscriptionClosed c:
            Console.WriteLine($"closed {c.Reason}");
            break;
    }
}
```

---

The same guide for every SDK and for plain HTTP + WebSocket: https://api.vocalstack.com/docs/guides/listen.md. Every guide: [docs/](./).
