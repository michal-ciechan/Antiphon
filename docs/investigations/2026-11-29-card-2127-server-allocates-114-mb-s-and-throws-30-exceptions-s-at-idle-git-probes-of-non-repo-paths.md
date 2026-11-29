# CARD-2127 allocation profile addendum — HTTP route attribution

The desktop server's outbound `GET http://localhost:17204/sessions/{id}/transcript` accounted for **76.40 MB/s** and **22.83 MB/s** of sampled large-array growth in two loss-free traces. The server's standing Claude resume-receipt check made eight calls for the same session and accounted for **71.03 MB/s** and **22.83 MB/s** on its own. A full read returned **124.10 MB** of chunked JSON. Its hold weight was **176.83 MB**, above the server's **64 MiB** transcript hold limit, so the next check fetched the full transcript again.

This addendum accompanies the [initial server allocation profile](2026-11-29-server-allocation-profile.md), originally published at `ad55c48d98f81f3b4ff23dd1c0cbcbdf270db2a1` on `origin/feat/card-task-70092c00`. The assigned worktree branch started at the verified master tip `f6eb9fc71b26026bd7008df0c95cae7b1a5e0137`.

## Route and rate

Both windows captured production desktop server PID 111332, SHA `5c0883bf203d122fdc7d4556e79087af2a683669`, running .NET 9.0.23. The local runner reported SHA `ecc9bfaa5bfa91c80aa022bca09f86aa7b693a91` and advertised `transcriptSinceV1`. Server and runner source references below are at their respective running SHAs. MB is decimal. Rates are sums of `GCAllocationTick.AllocationAmount64` divided by the recorded window length.

| Capture | UTC window on 2026-11-29 | Lost events | In-window health checks | Outbound HttpClient starts |
| --- | --- | ---: | --- | ---: |
| D | 04:35:17.351–04:35:44.356 (27.005 s) | 0 | 65 HTTP 200, slowest 40.86 ms | 635 |
| E | 04:37:40.715–04:38:08.727 (28.011 s) | 0 | 68 HTTP 200, slowest 42.06 ms | 830 |

| Outbound route or allocation bucket | D ticks and MB/s | E ticks and MB/s | Client |
| --- | ---: | ---: | --- |
| `localhost:17204/sessions/{id}/transcript`, session `b2f1a869-9bc5-4974-b8ae-53686448fd20` | 66 / 71.03 | 22 / 22.83 | `ObserveReceiptReadinessAsync` on the desktop server |
| Same transcript route, other sessions | 17 / 5.36 | 0 / 0 | `ObserveReceiptReadinessAsync` and `PullAndPersistAsync` |
| `localhost:17204/sessions/{id}/snapshot` | 6 / 0.07 | 12 / 0.20 | Desktop server snapshot reads |
| No request ActivityID | 6 / 11.66 | 0 / 0 | Unattributed |
| Total chunked growth | 95 / 88.12 | 34 / 23.03 | |

The transcript route is confirmed by direct ActivityID matches on all 105 attributed transcript ticks. For the affected session, D observed six HTTP 200 reads taking 416–661 ms each, with start spacings of 2.7–7.1 seconds. E observed two HTTP 200 reads, 448 ms and 529 ms, 18.6 seconds apart. All eight requests had an empty query. The initiating application frame was `AgentSessionRuntime.ObserveReceiptReadinessAsync` in all eight. `SessionMessageQueueService.ResumeReceipt.cs:27–49` calls this observation for an outstanding standing Claude resume note. `AgentSessionRuntime.ReceiptReadiness.cs:38–69,78–82` reads and validates the runner snapshot before persisting entries. The exact queue wake reason for each check is unresolved.

D reproduced the total chunked growth rate from the original B/C traces (89.38–91.20 MB/s) within 3.1 MB/s. Its six unjoined samples occurred within the first 0.473 seconds and include the same 159,907,872-byte array size as the joined transcript calls. Their route stays unassigned. The old B/C captures lacked route events. The matching stack, size and rate support the same explanation for those captures. The lower rate in E reflects fewer full reads.

### Request and allocation witness

These E rows share outbound request ActivityID `00035f1d-0000-0000-0000-00002e4aa159`. Times are milliseconds after the EventPipe trace origin.

| ms | OS thread | Event |
| ---: | ---: | --- |
| 658.521 | 104720 | `System.Net.Http Request/Start`, runner transcript path, no query, receipt-readiness stack |
| 665.719 | 131308 | 156,216-byte `Byte[]` tick, `AdmittedReadHandler → LoadIntoBufferAsync → ChunkedEncodingReadStream.CopyToAsyncCore → MemoryStream.EnsureCapacity` |
| 906.396 | 104720 | 159,907,872-byte `Byte[]` tick, same stream and capacity stack on an async continuation |
| 1106.120 | 131308 | `System.Net.Http Request/Stop`, HTTP 200 |

Only 13 of 88 joined ticks for this session ran on their request-start thread. The ActivityID follows the request across async continuations. In this witness, `ResponseContent/Start` and `ResponseContent/Stop` were both logged at 1105.943–1106.023 ms, after the observed growth. The admitted handler already read and buffered the body before returning control to the outer `HttpClient`. Its later default buffering step finds an already-buffered response. This is why the request start/stop interval is the correlation boundary. [HttpClient send and response completion](https://github.com/dotnet/runtime/blob/v9.0.23/src/libraries/System.Net.Http/src/System/Net/Http/HttpClient.cs#L447-L492) · [HttpContent buffering](https://github.com/dotnet/runtime/blob/v9.0.23/src/libraries/System.Net.Http/src/System/Net/Http/HttpContent.cs#L567-L609)

## Why the full read repeats

- The runner sends the whole snapshot when the query has no cursor and serializes it as JSON (`src/Antiphon.SessionRunner/SessionReadLaunchRoutes.cs:16–34`, `src/Antiphon.SessionRunner/SessionRunnerRuntime.cs:4531–4549`). The server uses the named admitted read client and stamps the transcript operation (`server/Infrastructure/Agents/SessionRunner/SessionRunnerHttpClient.cs:119–142,714–719`). The first large allocation stack shows `src/Antiphon.Resilience/AdmittedReadHandler.cs:69–79` loading the entire response into a buffer inside the resilience pipeline. JSON deserialization happens afterward at `SessionRunnerHttpClient.cs:160–167`.
- A size-only `curl.exe --http1.1` GET to that exact runner path returned HTTP 200, `Transfer-Encoding: chunked`, 124,071,559 body bytes, 8.6 ms to first byte and 510 ms to completion. With no content length, `HttpContent` starts with an empty memory stream. Each capacity increase allocates a larger array and copies the existing bytes. One trace recorded growth through 39,976,992, 79,953,952 and 159,907,872-byte arrays on a single request. Array capacity accounts for the difference from the 124 MB wire body. [Chunked stream copy](https://github.com/dotnet/runtime/blob/v9.0.23/src/libraries/System.Net.Http/src/System/Net/Http/SocketsHttpHandler/ChunkedEncodingReadStream.cs#L224-L254) · [Buffer creation](https://github.com/dotnet/runtime/blob/v9.0.23/src/libraries/System.Net.Http/src/System/Net/Http/HttpContent.cs#L589-L609)
- A second read streamed the response into a metadata-only decoder. It counted 124,103,878 wire bytes and 97,294 same-session entries, consecutively numbered 1 through 97,294. The stream and accepted generation were present and the runner reported readiness `Ready`. Applying the deployed hold's weighting formula to the entries gave **176,825,358 bytes** (256 bytes per row plus two bytes per UTF-16 code unit for the tracked fields). Text contributed 83,790,224 bytes and tool input another 48,127,398. The body meets the completeness checks and exceeds the 67,108,864-byte hold cap by itself. The overweight case drops the previous hold and returns without retaining the new one. Without a held body, the next read starts at zero with no stream. `server/Infrastructure/Agents/SessionRunner/TranscriptReadHold.cs:13–19,49–66,79–96,136–162,199–214`.
- A request to the same runner with that snapshot's last sequence and stream returned HTTP 200, **394 bytes**, zero entries and the same stream. This verifies that the running peer honors the cursor for the affected transcript. The eight captured production reads omitted it.

## Inbound traffic and counters

- Hosting recorded only `GET /health` in D and E, 66 and 69 starts respectively. The one-second hosting counters reported 2.44 and 2.48 requests/s. `System.Net.Http` reported 23.51 and 29.73 starts/s and no request failures. These providers expose counts. The pinned `ResponseContentStop` event has no response byte field. D's runtime allocation counter was 218.37 MB/s, versus 219.14 MB/s from all ticks. E's allocation counter returned zeros despite 103.17 MB/s in ticks. [Hosting EventSource](https://github.com/dotnet/aspnetcore/blob/v9.0.23/src/Hosting/Hosting/src/Internal/HostingEventSource.cs) · [HTTP EventSource](https://github.com/dotnet/runtime/blob/v9.0.23/src/libraries/System.Net.Http/src/System/Net/Http/HttpTelemetry.cs)
- `C:\src\Antiphon\server\logs\antiphon-20261129.log:39259–39294,39779–39789` records two clusters of task-detail GETs after D and E, beginning 04:35:46.402 and 04:38:23.543 UTC. The server's request middleware logs method, path and peer at entry (`server/Api/Middleware/CurrentUserMiddleware.cs:28–33`). The file has no routine request completion size or latency records. The capture itself had no inbound task API, browser hub or server transcript requests overlapping the buffer growth.
- Two running desktop `poll-tasks.ps1` processes supplied eight short task IDs. The script calls `delegate status` and sleeps 150 seconds per round (`poll-tasks.ps1:1–8,20`). `scripts/lib/Antiphon.Nightly/DelegateCli.cs:550–552` reads `/api/agent-tasks/{id}`. Direct size-only GETs to the desktop for those eight IDs all returned HTTP 200, **13,276–25,047 bytes** each, **163,706 bytes** total, with 63–119 ms total latencies. Even an eight-ID round every 30 seconds would average **5.46 KB/s** of response body. `/health` returned 7 bytes. The monitored task responses and the outbound runner transcript reads have separate clients and request paths.

## Reproduce the attribution

Use the guarded EventPipe collector and decoder from the original report appendix with a 256 MB circular buffer, rundown, a 27–28 second collection and the same 400 ms health check that stops on the first failed probe. Enable these EventPipe providers in one session.

| Provider | Keyword mask | Level | Arguments |
| --- | ---: | --- | --- |
| `Microsoft-Windows-DotNETRuntime` | `0x1` | Verbose (5) | |
| `Microsoft.AspNetCore.Hosting` | `0x0` | Informational (4) | `EventCounterIntervalSec=1` |
| `System.Net.Http` | `0x0` | Informational (4) | `EventCounterIntervalSec=1` |
| `System.Threading.Tasks.TplEventSource` | `0x83` | Informational (4) | Includes `0x80` for async ActivityID flow |
| `System.Runtime` | `0x0` | Informational (4) | `EventCounterIntervalSec=1` |

Decode event timestamps, OS thread, ActivityID and RelatedActivityID. For `System.Net.Http Request/Start`, retain scheme, host, port, path and a Boolean recording whether a query is present, plus the managed stack. Keep `Request/Stop`, `ResponseContent/Start` and `ResponseContent/Stop` times and the HTTP status at request stop. For counters, allow non-finite sentinel values when exporting JSON. Filter allocation events to `Byte[]` of at least 85,000 bytes with both `ChunkedEncodingReadStream.CopyToAsyncCore` and `MemoryStream.EnsureCapacity` or `set_Capacity` in the stack. Join by ActivityID within the outbound request lifetime, retain unjoined samples and group by authority plus route template. All joined rows in the two windows matched direct request IDs. Correlation used EventPipe stacks and ActivityIDs. The short recording windows preserve route attribution and leave a longer-term rate and exact historical B/C route totals unmeasured. [Network event correlation](https://learn.microsoft.com/en-us/dotnet/fundamentals/networking/telemetry/events)

## Not done, noted

Measure transcript-only streaming through both buffering layers under the existing admission, deadline and body-read failure semantics. The attributed buffer growth available to remove was 22.83–76.40 MB/s in these windows.
