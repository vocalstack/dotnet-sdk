# Changelog

## 2.9.5

Models and descriptions follow contract 2.9.5: `CreateTranscription` takes an optional `page`, the web page a link was found on; the transcribe-a-file guide says when a summary is not made.

## 2.9.4

Docs follow contract 2.9.3: the quickstart and the transcribe-a-link guide are brought up to date (new job error codes for links, probe wording).

## 2.9.3

Models and descriptions follow contract 2.9.2: a blocked transcription says whether it is still under review or was removed (`state` on `Blocked`, `BlockedState`), and a refused link says why in the error's details (`link`: `off`, `private`, `unresolved` or `invalid`).

## 2.9.2

A subscription whose socket closes just as a snapshot's held frames are being delivered no longer says closed before the snapshot or drops those frames: the closed event waits until they are out.

## 2.9.1

Models and descriptions follow contract 2.9.1: a Notion send can wait for a transcription that is still recording or being transcribed, and a Notion page can be found by its link.

A subscription no longer loses the frames that arrive while a snapshot is loading when the socket closes in that time: they are delivered after the snapshot, and the closed event comes last.

## 2.9.0 — first release

The VocalStack .NET SDK on NuGet (`VocalStack`): one client grouped by resource, typed models from the API contract, and realtime WebSocket streaming with reconnect and resume.
