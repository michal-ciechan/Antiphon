# CARD-2440 · Cold reset quarantines server2 workspace slots and stalls all dispatch

**Confirmed on 2026-12-23.** The rc29 CLI selected a retired runner by its cached slot capability. The server threw `Antiphon.Server.Application.Exceptions.ServiceUnavailableException` during runner lookup and returned **503 `phone_home_unavailable`**. The request never reached the temporary runner. On the standing runner, three earlier clean refusals and two release refusals independently took the pool to **5 open directories against a limit of 4**. The fifth arrived 23 minutes after the 503.

Antiphon card `f8b69b91-dda4-44cb-9567-c4019d6ea281`, revision 13, and the CARD-2440 row in `b5f87da2eb58b14467b301a965df2962b09ace17` identify this trace. Source lines below use `origin/master` at `a721851e425b6f35092941b9b89dfba787aadd02` unless specified. The relevant files match the assigned base `4196c25c967a26767fcb0342b777d68f976f9953`. Only the investigation was written. No live reset, release, configuration change, build or test.

## The two POSTs on December 13

Times are UTC. Each sequence is a stored tool result from `GET /api/sessions/{id}/transcript?since=0`. The task IDs resolve through `GET /api/agent-tasks/{id}`.

| Time | Record | Evidence |
|---|---|---|
| 13:11:34 | be22dea9 · `28b909f4-dcf8-460d-857a-d156d5b99646` #31, #34 | Temp last disconnected at 09:10:12.9962748 (`transport_abort`). After re-retirement, `retiredAt=13:11:33.9095518`, `available=false`, `dispatchEligible=false`, null epoch and heartbeat, zero sessions. |
| 14:32:06.930 | 10b949fa · `6743b25a-8a81-4724-a49f-30204068f6a9` #34–35 | The desktop server's `antiphon-20261213.log` records POST to server2, trace suffix `:00000002`, reset `d8ca8761-a0c1-46f1-8a83-a7e0a10bc9d9`, task ac100d4a, rc/2026-12-07.29. |
| 14:36:57.176 | `/state/runner-logs/session-runner-20261213.log:35682` | Standing runner finished its `WorkspaceSlotColdReset` lock interval, wait 0 ms, hold 290309 ms. Its transport request ID differs from the reset ID (`src/Antiphon.SessionRunner/PhoneHomeCommandDispatcher.cs:544–548,1309–1310`). |
| 14:36:57.252–.253 | 10b949fa #35 | POST to server2-temp, reset `f24d3271-96d1-4d7d-9f68-a61f958421b1`, same caller. The next server line reads `[ERR] Unhandled exception. TraceId: 0HNQMGG09D9ME:00000003`. |
| Same invocation | ac100d4a · `e3ae2946-ae83-4742-9be0-97fe8cba32f3` #31, #111–112 | `workspace-slots cold-reset --all-runners` exited 1. The saved CLI output below matches both the standing reset ID and the temp trace. The extraction filtered lines, so it omits per-slot `quarantined` and `pending` outcomes. |
| 21:37 and 21:49 | 6d27d75f · `6d3fc8b4-a1a2-480b-940c-77615726e4da` #119, #146 | Temp still offline with the same retirement timestamp. |

```text
runner=server2 request=d8ca8761-a0c1-46f1-8a83-a7e0a10bc9d9
runner=server2-temp failed: HTTP 503 {"type":"https://tools.ietf.org/html/rfc9110#section-15.6.4","title":"Service Unavailable","status":503,"detail":"Phone-home runner is unavailable.","traceId":"0HNQMGG09D9ME:00000003","code":"phone_home_unavailable"}
```

## Exception path still on master

1. Registration stores capabilities. Disconnect clears `Live`, and retirement blocks registration. `DescribeAsync` still obtains features through `live?.Capabilities ?? slot.Capabilities` (`server/Infrastructure/Agents/SessionRunner/PhoneHomeRunnerDirectory.cs:357–360,415,625–635,993–1006,1179–1192`). `server/Application/Services/SessionRunnerCatalogue.cs:26–30,95–107,120–140` keeps configured rows and their features even when unavailable with reason `retired`.
2. `scripts/lib/Antiphon.Nightly/WorkspaceSlots.cs:211–235,243–269,357–360` lists once, selects every `workspaceSlotV1` row regardless of availability and POSTs serially. A non-success becomes a CLI failure. The rc29 cut `63a383cebb41e3ec7b8d856159012c00d86e0e1d` has this selector and loop at lines 183–237.
3. `server/Api/Endpoints/SessionRunnerEndpoints.cs:203–223` logs intent before calling `directory.Resolve` at 221. The directory binding is `server/Composition/AntiphonComposition.cs:667–668`. `PhoneHomeRunnerDirectory.cs:189–191,221–242,1219–1224,1234–1258` gives the exact detail above only for a null live snapshot. A recovering connection or closed socket has different text. The exception precedes both the type check's 409 and the call to `PhoneHomeRunnerClient.ColdResetWorkspaceSlotsAsync` at `server/Infrastructure/Agents/SessionRunner/PhoneHomeRunnerClient.cs:764–768`.
4. `server/Application/Exceptions/ServiceUnavailableException.cs:3–10` sets 503 without a retry delay. `src/Antiphon.SessionRunner.Contracts/PhoneHomeContracts.cs:652` supplies the code. `server/Api/Middleware/ExceptionMiddleware.cs:29–57,64–77,91–96,106–111` logs any such 5xx as “Unhandled exception” and serializes the typed response. A generic 500 would have different detail.

The original stack and catalogue JSON were absent from the filtered log. This reconstruction uses the unique detail, code, trace and bracketing status reads. The precise December 13 server binary is unverified. The same throw and log conditions appear in the rc29 cut and the older rc24 source `2657344218a2402456c7b37f0eb5fea6742b76a1` (directory 187–188, 215–226 and middleware 49–51, 102 on rc24).

Temp returned 503 again in task c200022f, session `d6903ad3-e9aa-4b34-bd47-34b1dfed248b` #89 on December 22. The body is truncated. That transcript also shows a **separate server2 HTTP 500**. At 02:26 UTC on December 23, `GET /api/session-runners` showed temp retired, stale and **without** `workspaceSlotV1`. That sample selects only server2. The failure remains possible after registration and disconnect while the server retains capabilities.

## What stalled server2

The runner's `/work/workspace-slots/ledger.json` retains reset `d8ca8761-a0c1-46f1-8a83-a7e0a10bc9d9` in `coldResetRequests` and these zero-based `quarantinedDirectories` rows. All five record `filesystem`, `clean: protected_repository` and eventual `Pushed` closure. Task 10b949fa's stored result independently identifies the same five directories.

| Row and dirId | Directory | Opened UTC | Reason | Refused parent |
|---|---|---|---|---|
| 26 · `2b19e7e6480e` | ws-07-d2 | Dec 12 17:08:04 | reset | Debug/net9.0 |
| 27 · `886a3e5d7473` | ws-03-d7 | Dec 13 14:32:32 | cold-reset | ajv/lib |
| 28 · `4983fe1c1610` | ws-06-d4 | Dec 13 14:33:09 | cold-reset | Debug/net9.0 |
| 29 · `55944d0e28f6` | ws-09-d2 | Dec 13 14:34:26 | cold-reset | Debug/net9.0 |
| 30 · `9339084e2190` | ws-11-d2 | Dec 13 15:00:12 | reset | ajv/lib |

The historical runner build `45a97f99ef4438523e20cafa1e1e716235cf133a` (be22dea9 #31) called the Linux name guard during inventory. A child called `refs` alone refused its parent (`src/Antiphon.SessionRunner.Abstractions/RunnerWorkspaceNoFollowDelete.cs:232–236,277–279,292–293`). In `src/Antiphon.SessionRunner/RunnerWorkspaceSlotPool.cs` on that build, lines 913–916, 947–949 turn this into a clean refusal, 1771–1779 and 1910–1922 quarantine a free slot and 543–560 quarantine on release. A leased slot can carry a pending cold reset into release. The `reset` label alone cannot establish which clean ws-11 ran.

Four passed the count gate. The fifth blocked new leases (historical pool lines 125–130). The December 13 runner log has **113** matching warnings from 19:50:19 to 21:42:30, lines 49086–54425. Task `e2bb8fe3-6645-4489-8026-fd925dd999cc` has 12 `Held` events with `workspace_slot_pool_degraded` between 19:50:19 and 21:40:16 (`server/Application/Services/RemoteWorkspacePreparer.cs:354–365`). Rows 28 and 29 closed at 21:46:38 and 21:46:51. The next hold at 21:55:17 concerned host capacity. Dispatch followed at 22:15:43.

## Which causes remain

- **CARD-2420's package and SDK paths are covered.** CARD-2505 `8c4f24fed76272c3bb395827980437886ae9dd56` restricted the name guard to registration walks and added positive repository signatures (`RunnerWorkspaceNoFollowDelete.cs:187–190,275–277,428–431`, `src/Antiphon.SessionRunner/WorkspaceSlotNestedRepositories.cs:37–55`). Warm, free cold and pending cold examples are in `tests/Antiphon.SessionRunner.Tests/C0824WorkspaceSlotResetTests.cs:631–656,702–765`. Zero of the 57 ledger rows after row 99 through row 156 repeated `protected_repository`.
- **CARD-2451 releases leases.** The episode-change exception landed in `07fdd8ece83d6d6563b84969cdeeff439ea7b06c`. Since `66604848f98d35029b76fa37d7426d86871a1483`, only Pending debt holds a terminal task's slot (`server/Application/Services/WorkspaceSlotReleaseService.cs:337–354`). All five cited tasks still showed Held debt but none owned its old slot. Four produced December 18 quarantine warnings (22a5524a, 6b77bb66, ad2981cf, 11268aff, ledger rows 96–99). Release still preserves a failed clean.
- **Clean refusals still happen.** December 21–22 rows 145–156 include four cold resets and two releases with `changed_since_inventory` on `esbuild/bin/esbuild`, one non-regular CLR pipe and five custody rows. The December 21 cold resets preceded five warnings at 7 open against 4 (`session-runner-20261221.log:20186–20434`). Task 3bb16cf6 confirmed the esbuild binaries in rows 148 and 151 matched the lockfile-verified package. The inventory checks identity, size and write stamp (`RunnerWorkspaceNoFollowDelete.cs:471–483,524–526`). The records do not identify which comparison changed.
- **Rechecks are active, removal is conditional.** CARD-2440 `d1e8fb4a4906bf7774125e7c2fb6f6962e8a7915` admitted clean refusals. CARD-2541 `766366ec2e679b3f69209aa651cbedd4e6ee6619` separated verified removal from `ScheduledExecute`. See `RunnerWorkspaceSlotPool.cs:1889–1932,1950–1989,2004–2064,2496–2498`. Row 145 logged `scheduled_execution_disabled` on December 21 (line 18891). Row 151 logged `origin_unavailable` on December 22 (lines 22632, 23107). Task 3bb16cf6 records the subsequent verified release. The latter refusal covers a failed fetch, cancellation under the 15-second budget or admission exception. The logs do not distinguish them.
- **Current exposure.** Server and server2 both reported `f7201d37f7ac3a994164026e3bc4c2aa92e5abd0`. The catalogue showed **5/100, degraded=false**. Open rows 152–154 were one unpushed and two nested-unpushed custody holds. Rows 155–156 were the pipe and esbuild release refusals. The December 22–23 runner logs for `dacfb50d19ea` and `0977c8f1eb7d` show 17 and 16 automatic `origin_unavailable` results respectively through 02:18 UTC (latest at `session-runner-20261223.log:6514,6509`). No cold-reset row remained open. With any open rows the volume floor can still block leases. `df -B1 /work/worktrees` showed 167,194,898,432 bytes available against a 96,801,251,737-byte floor (`RunnerWorkspaceSlotPool.cs:281–300,316,404`).
- **Visibility and exit status landed.** CARD-2440 `b1962489d32a80012797a25ca3c41a211cccfd05` and `32d32c81fd7e8b8263f73d3908489187306977a2` expose the count breach in the catalogue, pipeline and attention (`server/Application/Services/SessionRunnerCatalogue.cs:143`, `AgentTaskPipelineStatusService.cs:271`, `AttentionService.Alarms.cs:26–29`). CARD-2503 `834ad01c227754d7e378c24213c3db288cd1f339` added the quarantine and degraded exit checks (`WorkspaceSlots.cs:256–294`). These run after target selection.

## Not done, noted

1. Exclude explicitly retired rows from `--all-runners` (red first in `tests/Antiphon.Tests/Scripts/C1960WorkspaceSlotsScriptTests.cs:120–146` with two slot-capable rows, expecting only the live POST and preserving explicit-runner failures). 2. Investigate esbuild inventory changes and origin refresh failures separately.
