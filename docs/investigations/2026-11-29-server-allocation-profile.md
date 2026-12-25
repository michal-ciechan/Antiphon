# CARD-2127 desktop server allocation profile

On 2026-11-29 two loss-free captures reproduced the same three largest recurring allocation paths: HTTP chunked-body buffers at 89–91 MB/s, runner transcript deserialization at 53 MB/s and phone-home WebSocket receive buffers at 25–28 MB/s. Guarded worktree removal added 48 MB/s in one capture. OpenTelemetry console export and the phone-home diagnostics gate were the most contended locks. A discrete file/Git burst took first-chance exceptions from 4.6/s to 55.6/s.

## Evidence windows

The capture target was the existing Windows AppHost server, PID 111332, started 2026-11-27 19:07:43 local. Its version endpoint reported **5c0883bf203d122fdc7d4556e79087af2a683669**. Every repository source line below is at that SHA. The report branch started at the remotely verified master tip **f6eb9fc71b26026bd7008df0c95cae7b1a5e0137**.

| UTC start–stop on 2026-11-29 | Recording / buffer | Allocation ticks / weight | Runtime alloc rate | Exceptions / managed contentions | Health during recording |
| --- | --- | --- | --- | --- | --- |
| A 04:15:39.257–04:16:04.276 | 25.019 s / 64 MB | 26,649 / 190.13 MB/s | 183.39 MB/s | 104 / 294 | 61 HTTP 200, slowest 123 ms |
| B 04:17:56.767–04:18:17.771 | 21.004 s / 256 MB | 24,264 / 226.05 MB/s | Counter emitted zeros | 1,168 / 291 | 52 HTTP 200, slowest 26 ms |
| C 04:19:42.661–04:20:03.663 | 21.002 s / 256 MB | 29,722 / 270.48 MB/s | 269.51 MB/s | 97 / 253 | 51 HTTP 200, slowest 104 ms |

Each attach ran in series with HTTP 200 before and after. Capture A had 138,826 lost events across the file, so its stack ranking is supplemental. B and C each had zero reported lost events and neither was truncated. Stack symbol rundown finished about 8.0, 4.2 and 4.9 seconds after the respective recording stops. Before B and C, the runner inventory showed six occupied server2 seats and one desktop seat. B captured a git and worktree exception burst, while C captured sustained worktree receipt hashing. A specific Review could not be verified. The windows describe the live service under observed load, with no synthetic requests except diagnostics and health probes.

The collection used the runtime AllocationTick keyword at Verbose, Exception and Contention, and one-second System.Runtime EventCounters. AllocationTick weights represent approximate allocated bytes between samples, commonly about 100 KB, assigned to the sampled object's type and nearest Antiphon frame. MB is decimal. Runtime allocation counters supply an independent total, and C agreed with the tick estimate within 0.4%. B's all-zero allocation counter conflicts with its allocation ticks and is unusable. Event counts and allocation weights below exclude rundown. [Runtime allocation event fields](https://learn.microsoft.com/en-us/dotnet/fundamentals/diagnostics/runtime-garbage-collection-events)

## Top allocating stacks

The largest single pair had **no Antiphon frame**. A chunked HTTP response read grew a `MemoryStream` through `ChunkedEncodingReadStream.CopyToAsyncCore → MemoryStream.WriteAsync → EnsureCapacity → set_Capacity`. This allocated `Byte[]` at **89.38 / 91.20 MB/s** in B / C, and the maximum sampled array was **159,907,872 bytes** in both. The async I/O continuation lost the calling request. `SessionRunnerHttpClient.SendReadAsync` at `server/Infrastructure/Agents/SessionRunner/SessionRunnerHttpClient.cs:119–142` uses an HTTP overload whose default is `ResponseContentRead`, and the transcript caller at lines 714–719 is a candidate for that buffering. It cannot be assigned the 89–91 MB/s based on this stack. [HTTP response completion behavior in .NET 9](https://github.com/dotnet/runtime/blob/v9.0.0/src/libraries/System.Net.Http/src/System/Net/Http/HttpClient.cs)

The ten rows below rank the nearest resolved Antiphon frame in C. They are disjoint and the rates include all sampled types at each frame. A dash means zero observed attributed ticks in that window.

| # | First Antiphon frame | Main sampled type(s) | B MB/s | C MB/s | Sampled chain and allocation mechanism |
| --- | --- | --- | ---: | ---: | --- |
| 1 | `SessionRunnerHttpClient.ReadGeneratedAsync` | `String`, `ArgumentState`, boxed values | 53.32 | 52.93 | `GetTranscriptAsync → SendReadAsync → ReadGeneratedAsync → ReadFromJsonAsync → Utf8JsonReader.GetString` transcodes strings and stages constructor arguments for the transcript read. Strings alone are 47.38 / 47.07 MB/s. `server/Infrastructure/Agents/SessionRunner/SessionRunnerHttpClient.cs:160–167,714–719`. |
| 2 | `WorktreeNoFollowDelete.DigestOf` | `Byte[]` | — | 47.90 | `BindContentAsync → EntryManifest → ReadReceipt → WindowsReadReceipt → DigestOf` creates an 81,920-byte scratch array per file to feed both hashes. The array is below the LOH cutoff. A also sampled 40.17 MB/s here. `server/Infrastructure/Git/GuardedWorktreeRemoval.cs:660–675,815–837`, `server/Infrastructure/Git/WorktreeNoFollowDelete.cs:611,626–640`. |
| 3 | `PhoneHomeFraming.ReadFrameAsync` | `Byte[]` | 28.23 | 25.36 | `ReceiveLoopCoreAsync → ReadFrameAsync → MemoryStream..ctor/Write/ToArray`. A rented receive buffer feeds a new stream per message, initially 64 KiB at the observed limit, and the stream is copied into an array to deserialize. Initial stream allocations dominate this site. `server/Infrastructure/Agents/SessionRunner/PhoneHomeLiveConnection.cs:504`, `src/Antiphon.SessionRunner.Contracts/PhoneHomeFraming.cs:34–59`. |
| 4 | `RunnerReadJsonContext.Create_RunnerTranscriptEvent` factory | `RunnerTranscriptEvent` | 6.02 | 6.06 | `JsonTypeInfo → parameterized constructor converter → generated factory` allocates a wire record for each parsed event. The generated context already supplies JSON metadata. `src/Antiphon.SessionRunner.Contracts/RunnerReadJsonContext.cs:16–18`, `src/Antiphon.SessionRunner.Contracts/SessionRunnerContracts.cs:355`. |
| 5 | `SessionRunnerHttpClient.MapTranscript` | `SessionRunnerTranscriptEvent` | 6.22 | 5.18 | `MapTranscriptDto → Select(MapTranscript).ToList → MapTranscript` constructs a server DTO per wire entry and materializes the list. The row counts the DTO constructor samples. `server/Infrastructure/Agents/SessionRunner/SessionRunnerHttpClient.cs:721–729,1181–1200`. |
| 6 | `AppDbContext.RequireImmutablePipelineEvidence` | EF closure, boxed `Guid` and enum values | 2.98 | 2.86 | `SaveChangesAsync → RequireImmutablePipelineEvidence → ChangeTracker.Entries → DetectChanges` repeatedly enumerates tracked properties, including from `WorkspaceReservationJournal.TryAdmitConsumerAsync`. `server/Infrastructure/Data/AppDbContext.cs:170,220–233`. |
| 7 | `TranscriptIngestPrefix.Field` | `Byte[]` | 2.48 | 2.08 | `PersistTranscriptCoreAsync → Compute → Field → UTF8Encoding.GetBytes` materializes fresh byte arrays for the nonempty UUID and kind fields in the prefix digest loop. `server/Application/Services/AgentSessionRuntime.cs:1495–1497`, `server/Application/Services/TranscriptIngestPrefix.cs:49–74`. |
| 8 | `AppDbContext.SnapshotHostLoadEvents` | EF closure, boxed `Guid` and enum values | 2.03 | 1.92 | `SaveChangesAsync → SnapshotHostLoadEvents → ChangeTracker.Entries` initiates change detection and materializes a dictionary of tracked tasks for event rows. `server/Infrastructure/Data/AppDbContext.cs:171`, `server/Infrastructure/Data/HostLoadModel.cs:65–77`. |
| 9 | `AgentSessionRuntime.PersistTranscriptCoreAsync` | Hash-set entry arrays and `Int32[]` | 1.51 | 1.67 | `PersistTranscriptCoreAsync → HashSet.Add/Resize` grows the identity set, including adding the verified prefix by UUID and kind. The same method materializes incoming UUID and sequence sets and batches. `server/Application/Services/AgentSessionRuntime.cs:1500–1505,1528–1538`. |
| 10 | `InProcessGitReads.Canonical` | `String`, `Char[]`, `Byte[]` | — | 1.43 | `LsTree → Walk → Canonical → LibGit2Sharp.Tree.GetEnumerator`; the proof walks entries, constructs strings and encodes the names, modes and object IDs to rebuild a tree payload. `src/Antiphon.GitInProcess/InProcessGitReads.More.cs:332,355–374`. |

Other stacks matter when interpreting the original thread-time trace. `NpgsqlDataReader.GetFieldValueCore` appeared anywhere in 5.68 / 7.77 MB/s of allocation stacks, often EF materializing DB text in continuations with no product frame. `AgentTaskLandNotificationService` appeared anywhere in 4.73 MB/s of B stacks, including such work as reconciler reads (`server/Application/Services/AgentTaskLandNotificationService.cs:73`). Inclusive values can overlap the ranked rows. `DbCallSiteMetrics.Capture` appeared in 0.08 / 0.07 MB/s, and the deployed interceptor captures on a configurable sample interval (`server/Infrastructure/Data/DbCallSiteMetrics.cs:85–104`). `WorktreeManager.LoadMetadataRecordsAsync` was 2.15 MB/s in A and fell outside the clean windows' top ten. B also sampled one 33.55 MB `Char[]` at `WorktreeSetAside.Record`, where the JSON manifest is written (`server/Infrastructure/Git/WorktreeSetAside.cs:37–45`).

### Top allocated types across all stacks

| Type | B MB/s | C MB/s |
| --- | ---: | ---: |
| `System.Byte[]` | 121.48 | 167.71 |
| `System.String` | 58.47 | 60.32 |
| `RunnerTranscriptEvent` (wire) | 6.02 | 6.06 |
| `SessionRunnerTranscriptEvent` (server) | 6.22 | 5.18 |
| `System.Guid` | 2.92 | 2.81 |
| `<>c__DisplayClass13_0` | 2.33 | 2.26 |
| `System.Int32` | 1.94 | 2.15 |
| `System.Text.Json.ArgumentState` | 1.60 | 1.62 |
| `System.Char[]` | 2.46 | 1.28 |
| `Row` | 0.95 | 0.95 |

### LOH

- B and C sampled 98.00 / 98.22 MB/s of large-heap tick weight. Chunked HTTP `MemoryStream` growth accounts for 89.38 / 91.20 MB/s of that, in 53 / 56 samples respectively. The summed actual object sizes are 89.37 / 91.18 MB/s. Phone-home receive buffers add 1.85 / 1.71 MB/s of large-heap weight, including arrays just over 1 MB. The 64 KiB initial buffer sits on the small heap.
- Transcript ingest identity arrays account for 0.88 MB/s of large-heap weight in each clean capture. In C, generated transcript wire arrays contributed 0.57 MB/s and individual strings up to 1.03 MB contributed 0.43 MB/s at `RunnerReadJson.ReadElement`. These are direct transcript LOH samples.
- The runtime LOH size averaged 266.15 / 334.11 MB (peaks 651.71 / 678.53 MB) in B / C. The counters measured whole-heap fragmentation at 30.19% / 37.31%. The earlier 61 MB figure in the brief came from a previous LOH-specific measurement. Allocation ticks give churn and object size. Retained objects and the lifetime of the 160 MB buffers remain unmeasured.

## First-chance exceptions

Outside the burst, capture C observed **97 throws in 21.002 s (4.62/s)**, including rethrows as awaits unwind. An independent runtime counter reported 4.67/s. A observed 4.16/s with the file-wide loss caveat.

| Class in C | Count and rate | Throw path and classification |
| --- | ---: | --- |
| `OperationCanceledException` | 45 / 2.14/s | 21 rethrow at `SessionRuntimeActionCoordinator.DiscoverAsync` and 23 were framework Task/ValueTask continuations. The coordinator races a one-second backstop against a channel read, cancels the losing arm, then catches the exception from `WhenAll`. The two stacks recur together. Expected cancellation control flow. `server/Application/Services/SessionRuntimeActionCoordinator.cs:118–124`. |
| `ProviderDialogInputRefusedException` | 24 / 1.14/s | Three sets of eight frames include `ProviderDialogObservationService.Request`, the composer probe, Claude readiness, runner adapter and dispatch recovery. The refusal has explicit branches for unsafe or unknown dialog input. It is a typed input gate and propagates through awaits. `server/Application/Services/ProviderDialogObservationService.cs:33–54`, `src/Antiphon.Agents.Pty/ClaudeStartupReadiness.cs:91–97`. |
| `ServiceUnavailableException` | 15 / 0.71/s | Ten throws in `PhoneHomeRunnerDirectory.Resolve` on host stats and host-load history polls, plus five propagated in `HostLoadIngestPump.ProduceAsync`. Runner unavailable, unrecovered or closed are explicit guards. Availability is an expected poll outcome, while command callers still need the failure. `server/Infrastructure/Agents/SessionRunner/PhoneHomeRunnerDirectory.cs:145–168`, `server/Infrastructure/HostLoad/HostLoadIngestPump.cs:38–47,68–80`. |
| `TaskCanceledException` | 11 / 0.52/s | Five at the dispatcher admission timer/readiness race and six through the runner-exit watcher during Claude readiness. Both paths have intentional cancellation. Async unwind can count the same canceled operation more than once. `server/Infrastructure/Orchestration/AgentTaskDispatcherHostedService.cs:63–73`, `server/Infrastructure/Agents/SessionRunner/RunnerTerminalSession.cs:463`, `src/Antiphon.Agents.Pty/ClaudeStartupReadiness.cs:34–39`. |
| Other file/Git errors | 2 / 0.10/s | One guarded-removal absence check at `server/Infrastructure/Git/GuardedWorktreeRemoval.cs:1008`, one generic LibGit2Sharp failure on a worktree health scan via `src/Antiphon.GitInProcess/InProcessGitReads.cs:63–69`. |

B reproduced the original git-related exception family, and also exposed a larger worktree-removal source. **1,100 of the 1,168 captured throws occurred in the last six seconds**. Over the full 21.004 s, the four dominant file/Git groups were:

| Count | First-chance source | Observed path |
| ---: | --- | --- |
| 747 | `FileNotFoundException` from `WorktreeNestedRepositories.Attributes` | `LegacyReleaseAdmissionAsync → RemoveDirectoryAsync → CustodyOf → Find → HasGitMarker → File.GetAttributes` probes for a nested `.git` entry and treats genuine absence as normal. Other metadata failures preserve the cleanup guard's error semantics. `server/Infrastructure/Git/WorktreeNestedRepositories.cs:46–52,93–98`. |
| 146 | `FileNotFoundException` from `CardFileRepository.ValidatePath` | 73 each via `EnterProjectAsync` and `InspectBoardAsync`. An absent path component is an expected result inside the reparse check. `server/Infrastructure/Git/CardFileRepository.cs:19–35`, `server/Application/Services/CardTaskFilePolicy.cs:32–45,188–200`. |
| 89 | `RepositoryNotFoundException` from libgit2 open | 81 via `EnterProjectAsync → GetRepoToplevelAsync` and eight via `InspectBoardAsync → IsRepositoryAsync`. Both enter `GitWorkspaceService.RunCoreAsync → TryAnswerSilently → TryAnswer`, which catches failed opens and hands the read to git. `server/Application/Services/GitWorkspaceService.cs:100–132,1231`, `src/Antiphon.GitInProcess/InProcessGitReads.cs:56–70,133`. |
| 73 | `Win32Exception` from git process start | `EnterProjectAsync → GetRepoToplevelAsync → RunCoreAsync → Process.StartWithCreateProcess`, after the attempted in-process read. The capture records the throwing path. It leaves the native error code and the remote/stale-path distribution unverified. `server/Application/Services/GitWorkspaceService.cs:1263`. |

B's independent exception counter reported 63.32/s in its one-second intervals. The event rate of 55.61/s is specific to the decoded collection window. The 4–5/s level describes the periods between bursts. The trace also carried small numbers of the C classes and eight `SessionQueueBusyException` events.

## Contended locks

B had 291 managed starts (13.85/s) and C had 253 (12.05/s), matching their runtime counters to two decimal places. These are wait events; their reported durations are paired by OS thread within each window. Multiple worker waits can overlap.

| Lock and source | B starts / median | C starts / median | Evidence |
| --- | ---: | ---: | --- |
| OpenTelemetry `SimpleExportProcessor<T>.syncObject` | 66 / 0.043 ms | 115 / 0.061 ms | Same runtime lock ID and associated object across all three traces. `Activity.Stop → SimpleExportProcessor.OnExport → System.Threading.Lock.TryEnterSlow` is mostly outbound HttpClient spans. The server wires HTTP and ASP.NET tracing to the console exporter at `server/Program.cs:1198–1207`. [Console exporter registration](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.15.0/src/OpenTelemetry.Exporter.Console/ConsoleExporterHelperExtensions.cs#L46-L51) · [Processor lock](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.15.0/src/OpenTelemetry/SimpleExportProcessor.cs#L14-L30) |
| `PhoneHomeEventDiagnostics._gate` | 103 / 0.039 ms | 47 / 0.058 ms | Shared by diagnostics `Phase`, `Admitted`, `Producer`, `End` and other recording calls on one live connection. Max 1.22 ms in C. `server/Infrastructure/Agents/SessionRunner/PhoneHomeEventDiagnostics.cs:49–104`, `server/Infrastructure/Agents/SessionRunner/PhoneHomeLiveConnection.cs:85`. |
| Internal `Channel<Guid>` lock for scheduler `_ready` | 32 / 0.047 ms | 20 / 0.022 ms | Framework `WaitToReadAsync` and `TryWrite` share an object; scheduler workers consume `_ready`. Max 7.28 ms in B. `server/Infrastructure/Agents/SessionRunner/PhoneHomeEventScheduler.cs:15,83–93`. |
| `PhoneHomeLiveConnection._accountGate` | 27 / 0.040 ms | 23 / 0.037 ms | Receive admission, `ReleaseEvent` and `AccountingSnapshot` have the same observed lock. `server/Infrastructure/Agents/SessionRunner/PhoneHomeLiveConnection.cs:545,642,650–652`. |
| `PhoneHomeEventScheduler._gate` | 19 / 0.025 ms | 16 / 0.029 ms | Same gate at dispatch and worker lock sites, distinct from the channel's internal lock. Max 5.39 ms in B. `server/Infrastructure/Agents/SessionRunner/PhoneHomeEventScheduler.cs:60,83,97,109`. |

The observed lock rate exceeds the card's 2/s goal. Ownership is established for the five groups above, 247 of 291 starts in B and 221 of 253 in C. [Runtime contention event fields](https://learn.microsoft.com/en-us/dotnet/fundamentals/diagnostics/runtime-contention-events)

## Not done, noted

Correlate the chunked-body growth with the HTTP endpoint, then measure response streaming, smaller transcript reads, receive buffer reuse and digest scratch-buffer reuse against the same workload before assigning savings or risk.

## Reproduce the measurement

Use an operator-approved, short, exclusive attach. Keep all generated data in a private scratch directory outside the checkout. The original collector used the same EventPipe client distributed with dotnet-trace 10.0.745401 and a health loop that called `EventPipeSession.Stop()` on the first failed probe. It enabled CLR mask `0xC001` at Verbose, the union of GC `0x1`, Contention `0x4000` and Exception `0x8000`. This is the narrower keyword-based alternative to the gc-verbose profile. Rundown resolves managed frame names. Use one attach at a time and stop collection when `/health` stops returning HTTP 200. [dotnet-trace collect options](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/dotnet-trace)

The appendix contains the collector configured with a 256 MB buffer and the offline converter used for B and C, plus the Python aggregator. The commands below extract the helper project, its source and the aggregator to scratch, where a new trace and its decoded output are generated. With a compatible installed dotnet-trace version, set `AntiphonTraceToolDir` to the tool directory containing `Microsoft.Diagnostics.Tracing.TraceEvent.dll`. Run from the Antiphon worktree with `$scratch` set to the private directory.

```powershell
$report = Get-Content -Raw 'docs/investigations/2026-11-29-server-allocation-profile.md'
function Copy-Example($language, $path) {
    $sample = [regex]::Match($report, '(?ms)^```' + $language + '\r?\n(.*?)^```[ \t]*\r?$')
    if (!$sample.Success) { throw "Missing $language example" }
    $sample.Groups[1].Value | Set-Content -LiteralPath $path -Encoding utf8NoBOM
}
Copy-Example xml (Join-Path $scratch RuntimeTrace.csproj)
Copy-Example csharp (Join-Path $scratch Program.cs)
Copy-Example python (Join-Path $scratch aggregate.py)
$server = @(Get-Process Antiphon.Server)
if ($server.Count -ne 1) { throw 'Expected a single server process' }
Invoke-RestMethod http://localhost:17202/api/version
scripts/antiphon build-slot --label card-2127-eventpipe-helper -- dotnet build (Join-Path $scratch RuntimeTrace.csproj)
if ($LASTEXITCODE -ne 0) { throw 'Helper build failed' }
$helper = Join-Path $scratch 'bin/Debug/net9.0/RuntimeTrace.dll'
$trace = Join-Path $scratch capture.nettrace
$events = Join-Path $scratch capture.jsonl
dotnet $helper capture $server[0].Id $trace 21
if ($LASTEXITCODE -ne 0) { throw 'Capture failed' }
dotnet $helper decode $trace $events
if ($LASTEXITCODE -ne 0) { throw 'Decode failed' }
python -I (Join-Path $scratch aggregate.py) $events --offset 0.003 --seconds 21.004
```

Calculate `--offset` from collector start minus trace start and `--seconds` from collector stop minus collector start. The example uses the actual values for B; compute both from each new run. Compare allocations with the runtime counter and check `EventsLost` before using rankings. ETLX conversion retains both trace code addresses and event stacks. The JSONL selection excludes request data, exception messages and transcript content.

<details>
<summary>RuntimeTrace.csproj, Program.cs and aggregate.py</summary>

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net9.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="Microsoft.Diagnostics.NETCore.Client" HintPath="$(AntiphonTraceToolDir)/Microsoft.Diagnostics.NETCore.Client.dll" />
    <Reference Include="Microsoft.Diagnostics.Tracing.TraceEvent" HintPath="$(AntiphonTraceToolDir)/Microsoft.Diagnostics.Tracing.TraceEvent.dll" />
    <Reference Include="Microsoft.Diagnostics.FastSerialization" HintPath="$(AntiphonTraceToolDir)/Microsoft.Diagnostics.FastSerialization.dll" />
    <Reference Include="Microsoft.Extensions.Logging.Abstractions" HintPath="$(AntiphonTraceToolDir)/Microsoft.Extensions.Logging.Abstractions.dll" />
  </ItemGroup>
</Project>

```

```csharp
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;

switch (args)
{
    case ["capture", var pid, var tracePath, var seconds]:
        await Capture(int.Parse(pid, CultureInfo.InvariantCulture), tracePath, int.Parse(seconds, CultureInfo.InvariantCulture));
        break;
    case ["decode", var tracePath, var jsonPath]:
        Decode(tracePath, jsonPath);
        break;
    default:
        throw new ArgumentException("capture <pid> <new.nettrace> <seconds, 20-25> | decode <trace.nettrace> <new.jsonl>");
}

static async Task Capture(int pid, string tracePath, int seconds)
{
    ArgumentOutOfRangeException.ThrowIfLessThan(seconds, 20);
    ArgumentOutOfRangeException.ThrowIfGreaterThan(seconds, 25);
    using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(850) };
    async Task CheckHealth()
    {
        using var response = await http.GetAsync("http://localhost:17202/health");
        if (response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException($"Health returned {(int)response.StatusCode}");
    }

    var providers = new[]
    {
        new EventPipeProvider("Microsoft-Windows-DotNETRuntime", EventLevel.Verbose, 0xC001),
        new EventPipeProvider("System.Runtime", EventLevel.Informational, 0,
            new Dictionary<string, string> { ["EventCounterIntervalSec"] = "1" }),
    };

    await CheckHealth();
    Console.WriteLine($"{DateTime.UtcNow:O} pre-attach HTTP 200 pid={pid}");
    await using var stream = new FileStream(tracePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
    var diagnostics = new DiagnosticsClient(pid);
    using var session = diagnostics.StartEventPipeSession(providers, requestRundown: true, circularBufferMB: 256);
    var started = DateTime.UtcNow;
    var elapsed = Stopwatch.StartNew();
    var copy = session.EventStream.CopyToAsync(stream);
    var checks = 0;
    double slowestMs = 0;
    try
    {
        var duration = TimeSpan.FromSeconds(seconds);
        while (elapsed.Elapsed < duration)
        {
            var probe = Stopwatch.StartNew();
            await CheckHealth();
            checks++;
            slowestMs = Math.Max(slowestMs, probe.Elapsed.TotalMilliseconds);
            var remaining = duration - elapsed.Elapsed;
            if (remaining > TimeSpan.Zero)
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(400, remaining.TotalMilliseconds)));
        }
    }
    catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
    {
        Console.Error.WriteLine($"Health probe failed at {elapsed.Elapsed.TotalSeconds:F3}s; stopping session.");
        throw;
    }
    finally
    {
        var stopped = DateTime.UtcNow;
        session.Stop();
        await copy;
        Console.WriteLine($"start={started:O} stop={stopped:O} in-flight 200 checks={checks} max_ms={slowestMs:F2}");
    }
    await CheckHealth();
    Console.WriteLine($"{DateTime.UtcNow:O} post-attach HTTP 200");
}

static void Decode(string tracePath, string jsonPath)
{
    using var output = new StreamWriter(new FileStream(jsonPath, FileMode.CreateNew));
    void Write(object row) => output.WriteLine(JsonSerializer.Serialize(row));

    var etlxPath = TraceLog.CreateFromEventPipeDataFile(tracePath, Path.ChangeExtension(tracePath, ".etlx"), new TraceLogOptions());
    using var log = new TraceLog(etlxPath);
    using var source = log.Events.GetSource();
    Write(new { kind = "meta", log.EventsLost, log.Truncated, log.HasCallStacks,
        durationMs = log.SessionEndTimeRelativeMSec, start = log.SessionStartTime.ToUniversalTime() });

    source.Clr.GCAllocationTick += e => Write(new { kind = "allocation", ms = e.TimeStampRelativeMSec,
        type = e.TypeName, weight = e.AllocationAmount64, size = e.ObjectSize,
        heap = e.AllocationKind.ToString(), stack = Stack(e) });
    source.Clr.ExceptionStart += e => Write(new { kind = "exception", ms = e.TimeStampRelativeMSec,
        type = e.ExceptionType, stack = Stack(e) });
    source.Clr.ContentionStart += e => Write(new { kind = "contention", ms = e.TimeStampRelativeMSec,
        flag = e.ContentionFlags.ToString(), thread = e.ThreadID, lockId = e.LockID.ToString("x"),
        objectId = e.AssociatedObjectID.ToString("x"), owner = e.LockOwnerThreadID, stack = Stack(e) });
    source.Clr.ContentionStop += e => Write(new { kind = "contentionStop", ms = e.TimeStampRelativeMSec,
        thread = e.ThreadID, ns = e.DurationNs });
    source.Dynamic.All += e =>
    {
        if (e.ProviderName == "System.Runtime" && e.EventName == "EventCounters" &&
            e.PayloadValue(0) is IDictionary<string, object> wrapper &&
            wrapper["Payload"] is IDictionary<string, object> counter)
        {
            Write(new { kind = "counter", ms = e.TimeStampRelativeMSec, counter });
        }
    };
    source.Process();
}

static string[] Stack(TraceEvent e)
{
    var result = new List<string>();
    for (var frame = e.CallStack(); frame is not null; frame = frame.Caller)
    {
        var address = frame.CodeAddress;
        var method = address.FullMethodName;
        result.Add(string.IsNullOrEmpty(method) ? $"[unresolved:{address.ModuleName}]" : method);
    }
    return result.ToArray();
}

```

```python
"""Summarize CARD-2127 TraceEvent JSONL with collection time, excluding rundown."""

import argparse
from collections import Counter, defaultdict
import json
from pathlib import Path
import re
from statistics import mean, median

ASYNC_FRAME = re.compile(r"^([^\[<>]+)\+<([^<>]+)>[dg]__\d+(?:\x60\d+\[[^\]]+\])?\.MoveNext$")
PREFIXES = ("Antiphon.",)
LOH_SIZE = 85_000


def method(frame):
    return ASYNC_FRAME.sub(r"\1.\2", frame.split("(", 1)[0])


def caller(stack):
    return next((method(frame) for frame in stack if frame.startswith(PREFIXES)), "(no Antiphon frame)")


def chain(stack):
    return " <- ".join(method(frame) for frame in stack if not frame.startswith("[unresolved:"))[:1400]


def show_counter(title, counts, limit, scale=1):
    print(f"\n{title}")
    for key, count in counts.most_common(limit):
        print(f"{count / scale:10.3f} {key}")


def report(path, seconds, limit, offset):
    weighted = Counter()
    by_type, by_site, by_pair = Counter(), Counter(), Counter()
    site_types = defaultdict(Counter)
    allocation_chains, exception_chains, lock_sites = (defaultdict(Counter) for _ in range(3))
    loh, loh_objects, loh_samples, loh_sizes = (Counter() for _ in range(4))
    exceptions, locks, flags, rows = (Counter() for _ in range(4))
    pending, wait_times, counters = (defaultdict(list) for _ in range(3))
    measure_counts = defaultdict(Counter)

    with path.open(encoding="utf-8") as events:
        metadata = json.loads(next(events))
        print(path.name, metadata, f"window=[{offset},{offset + seconds}) s")
        for line in events:
            event = json.loads(line)
            timestamp = event["ms"] / 1000
            if not offset <= timestamp < offset + seconds:
                continue
            kind = event["kind"]
            rows[kind] += 1
            if kind == "counter":
                counter = event["counter"]
                counters[counter["Name"]].append(counter)
                continue
            if kind == "contentionStop":
                waits = pending[event["thread"]]
                if waits:
                    lock = waits.pop()
                    wait_times[lock].append(event["ns"] / 1e6)
                continue
            stack = event["stack"]
            site = caller(stack)
            if kind == "allocation":
                typ, weight, size = event["type"], event["weight"], event["size"]
                weighted[event["heap"]] += weight
                by_type[typ] += weight
                by_site[site] += weight
                by_pair[(typ, site)] += weight
                site_types[site][typ] += weight
                allocation_chains[site][chain(stack)] += weight
                if event["heap"] == "Large":
                    key = (typ, site)
                    loh[key] += weight
                    loh_objects[key] += size
                    loh_samples[key] += 1
                    loh_sizes[key] = max(loh_sizes[key], size)
                    measure_counts["LOH actual object size"][">=85,000" if size >= LOH_SIZE else "<85,000"] += 1
            if kind == "exception":
                exceptions[(event["type"], site)] += 1
                exception_chains[(event["type"], site)][chain(stack)] += 1
                measure_counts["exceptions by type"][event["type"]] += 1
            if kind == "contention":
                lock = (event["flag"], event["lockId"])
                locks[lock] += 1
                flags[event["flag"]] += 1
                lock_sites[lock][site] += 1
                pending[event["thread"]].append(lock)

    print("Event counts", dict(rows))
    for name in ("alloc-rate", "loh-size", "gc-fragmentation", "gen-2-size", "exception-count",
                 "monitor-lock-contention-count", "cpu-usage", "total-pause-time-by-gc"):
        intervals = counters[name]
        if intervals:
            if "Increment" in intervals[0]:
                increments = sum(entry["Increment"] for entry in intervals)
                delay = sum(entry["IntervalSec"] for entry in intervals)
                print(f"{name}: {increments / delay:.4f}/s over {delay:.3f}s ({len(intervals)} counter intervals), "
                      f"peak {max(entry['Increment'] / entry['IntervalSec'] for entry in intervals):.4f}/s")
            else:
                values = [entry["Mean"] for entry in intervals]
                print(f"{name}: mean {mean(values):.4f}; min {min(values):.4f}; max {max(values):.4f}")
    scale = seconds * 1e6
    show_counter("Tick weight by heap (MB/s)", weighted, limit, scale)
    show_counter("Tick weight by type (MB/s)", by_type, limit, scale)
    show_counter("Tick weight by type and first Antiphon frame (MB/s)", by_pair, limit, scale)
    print("\nTick weight by first Antiphon frame (MB/s) and sampled call chains")
    for site, weight in by_site.most_common(limit):
        print(f"{weight / scale:10.3f} {site}")
        print("  types", [(typ, round(n / scale, 3)) for typ, n in site_types[site].most_common(4)])
        for sample, n in allocation_chains[site].most_common(3):
            print(f"  {n / scale:8.3f} {sample}")
    print("\nLarge-heap tick weight and sampled objects (MB/s)")
    for key, weight in loh.most_common(limit):
        print(f"{weight / scale:10.3f} {loh_objects[key] / scale:10.3f} "
              f"n={loh_samples[key]:4} max={loh_sizes[key]:9} {key}")
    print("Large-heap object-size sample counts", dict(measure_counts["LOH actual object size"]))
    show_counter("Exceptions by type (count/s)", measure_counts["exceptions by type"], limit, seconds)
    print("\nExceptions by type and first Antiphon frame (count/s)")
    for key, count in exceptions.most_common(limit):
        print(f"{count / seconds:8.3f} n={count:4} {key}")
        for sample, n in exception_chains[key].most_common(2):
            print(f"  n={n:4} {sample}")
    print("\nContention flags", dict(flags))
    print("Contention starts by flag and lock ID (count/s) and paired runtime durations (ms)")
    for lock, count in locks.most_common(limit):
        waits = wait_times[lock]
        latency = f" paired={len(waits)} median={median(waits):.3f} max={max(waits):.3f}" if waits else ""
        print(f"{count / seconds:8.3f} n={count:4} {lock}{latency}")
        for site, n in lock_sites[lock].most_common(5):
            print(f"  n={n:4} {site}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("jsonl", type=Path)
    parser.add_argument("--seconds", type=float, required=True, help="recording duration before Stop")
    parser.add_argument("--offset", type=float, default=0, help="start after trace origin, in seconds")
    parser.add_argument("--limit", type=int, default=10)
    args = parser.parse_args()
    if args.seconds <= 0 or args.offset < 0 or args.limit < 1:
        parser.error("seconds and limit must be positive and offset must be nonnegative")
    report(args.jsonl, args.seconds, args.limit, args.offset)


if __name__ == "__main__":
    main()
```

</details>
