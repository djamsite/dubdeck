# DubDeck architecture

## Pipeline

```
 directory scanners (N)          file channel           copy workers (M, adaptive)
 ┌──────────────────┐   bounded  ┌──────────┐   permit  ┌───────────────────────────┐
 │ enumerate tree,  ├──────────► │ FileWork ├─────────► │ compare → copy → verify →  │
 │ apply filters    │            │  queue   │           │ atomic rename → metadata → │
 │ (parallel BFS)   │            └──────────┘           │ journal                    │
 └──────────────────┘                                   └───────────────────────────┘
        │                                                          ▲
        └── mirror: record every source path ──────────────────────┘ (purge runs after files)
```

- **Scanning and copying overlap.** Enumeration streams `FileWork` into a bounded channel while
  workers drain it, so copying starts within milliseconds of the job starting and the UI shows a
  growing total (`bytesFound+`) as it scans.
- **Concurrency is a live, resizable permit count** (`DynamicLimiter`). Up to `workerCount` worker
  loops exist; the limiter decides how many may copy at once. A governor adjusts it every 2 s.
- **Per large file, the reader runs ahead of the writer** through a small ring of pooled buffers
  (`PipelineDepth`), hashing on the way past when verification is on. Small files take a single
  buffered path with no pipeline overhead.

## The copy itself

There are two ways to write a file, chosen per file:

1. **Kernel copy (`CopyFileEx`)**: the default for files under 32 MB when no checksum is needed. It is the path robocopy and
   Explorer use: the bytes move inside the kernel, and dates and attributes come along. The progress callback drives pause,
   speed limit and cancel. Larger files use it only when both sides are on the same server, which can then copy without sending
   the data through this PC.
2. **Managed pipeline**: for full verification, for checksum lists, and for files of 32 MB and more, so that an unfinished copy
   can be kept and continued. It reads with `SequentialScan` and hashes on the way. With the `Auto` cache setting it writes files
   of 256 MB and more straight through to the disk.

A new file under 1 MB is written directly to its own name, if the settings allow it. Everything else goes to a `.dubpart` first.

After the bytes are written:

- **Source check:** if the size or date of the source changed, the file is copied again.
- **Verify:** `Quick` compares size and date. `Full` reads the copy back with `FILE_FLAG_NO_BUFFERING`, so it checks what is on
  the disk and not what is still in memory, and compares the checksums.
- **Rename:** the `.dubpart` gets its final name in one step.
- **Name clashes:** if two sources would land on one name (`Photo.jpg` and `photo.jpg`, or a Windows short name such as
  `IMPORT~1.TXT`), only one is copied. The other is reported and stays where it is.
- **Deleting (Move and Mirror):** by open handle, after checking where that handle really is. A folder that is swapped for a link
  in the meantime leads nowhere. Move also checks that extra data streams have arrived.
- **As administrator:** links to other folders inside the source or destination are refused.
- **Metadata:** dates, attributes and, if chosen, permissions. What the kernel copy already did is skipped.

## Resuming: the journal

`JobJournal` is an append-only file. A single background task writes it, so the copy workers never wait for the disk:

```
D\t<path>\t<size>\t<date>             file finished
P\t<path>\t<size>\t<date>\t<offset>   large file: this many bytes are safely on the disk
E                                   the run ended by itself
```

An offset is written down only after those bytes were flushed. The length of the `.dubpart` proves nothing, because Windows can
give it the full size at the start.

On the next run:

- A finished file is skipped, if the copy is still there and still has the right size and date.
- A `.dubpart` is continued from its last safe offset, if the source did not change and samples of both sides match. When
  checksums are on, the part that is already there is hashed first.
- If the last run has no `E` line, it was cut off by a crash or a power cut. Copies written in its last minutes are then compared
  byte by byte, because Windows may have saved their size and date but not their content.

## Device awareness

`ResourceMonitor` samples system + process CPU and memory once per second (Win32 `GetSystemTimes` /
`GlobalMemoryStatusEx`, with `/proc` fallbacks on Linux) and is shared by every job, so concurrent
jobs back off together. The `NAS` mode keeps a fixed number of files. In the other modes the per-job governor:

- halves concurrency if free RAM drops below the floor,
- cuts it by a quarter if CPU exceeds the ceiling (lowered automatically in Low/Background priority),
- adds a worker when there's CPU headroom **and** throughput isn't already falling,
- never exceeds a memory budget (`chunk × pipelineDepth × workers`).

## Reliability building blocks

- `PauseGate`: an async gate; pausing parks every worker, resume releases them.
- `Throttle`: a token bucket for the bandwidth cap; its rate can change mid-flight.
- `DynamicLimiter`: a semaphore whose permit count can grow or shrink at runtime, with
  cancellation-safe waiters.
- `ErrorClassifier`: maps exceptions/Win32 codes to `Transient` (retry with exponential backoff +
  jitter), `DiskFull` (pause for the user to free space, then continue), `SourceMissing`, `Verify`,
  or `Permanent` (fail this file, keep going).

A single failed file never stops the job; it's recorded with its error kind and retried on the next
run (its journal entry is absent, so it's re-attempted).

## Service & API

`DubDeck.Server` is an ASP.NET minimal-API app that also hosts the built UI as static files and can
run as a Windows Service. `JobManager` (a `BackgroundService`) owns persistence (atomic JSON writes),
the job queue + parallel cap, the scheduler (one-shot and repeating), and graceful shutdown. On stop
it signals running jobs, which checkpoint and resume next launch. Live state reaches the browser over
one Server-Sent-Events stream at 1 Hz; per-job logs and errors are polled on demand.

## Front-end

Plain HTML, CSS and JavaScript in `ui/public/console/`, without a build step. `core.js` holds the options and the link to the
engine, `console.js` draws the main window, and `mini.js` the side monitor and the own window of one job.
