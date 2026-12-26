# CARD-2747 follow-up: why one ended session stored the same queue records about 275,000 times

Investigate task `23b01396`, 2026-12-26. Read-only: code and git history at `origin/master`
`474fb94320772f4966f36c4d68b5dd8b8c1170f2`. No database access. Earlier evidence used here is
Investigate `7253659c` (2026-12-09), reported in CARD-2395 and in the plan
`docs/superpowers/plans/2026-12-09-card-0000-null-uuid-queue-dedupe-plan.md`.

## Answer in one paragraph

The server deduplicated a null-uuid transcript row by its **runner sequence**, but it **stores** the
row at a **rebased** sequence. A queue-operation line has no uuid. When its runner sequence `s` was
below the stored maximum and `s` was not a stored sequence (a gap), each full snapshot missed the
probe and stored another copy at `max + 1`. That raised the maximum, so the condition held again on
the next pull. Every pull of the session's transcript re-sent the whole history, so every pull
added one copy of each such line. CARD-2395 (`bdf56a110d`, master 2026-12-10) fixed this for the
three queue kinds with a content-hash identity table. Its first rc was `rc/2026-12-16`, which matches
copies stopping on 16 December. **It can still happen for any other null-uuid kind.** Claude's
`ai-title` line (`TurnTitle`) has no uuid and still uses only the sequence probe. Grok rows without
an `eventId` take the same path. Confidence: high for the mechanism (code, the CARD-2395 red witness,
and the 7253659c measurements). Medium for "ended because of the rc/2026-12-16 activation": one SQL
query settles it, see Q3. Not known: which re-read first left the gap in b2f1a869 on 2026-11-10.

## The path of one record

| Step | Where | What happens to a queue line |
|---|---|---|
| Normalize | `src/Antiphon.SessionRunner.Abstractions/TranscriptNormalizer.cs:265-294` | `queue-operation` becomes `QueueEnqueue`/`QueueDequeue`/`QueueRemove`. The wire record has no `uuid`, so `Uuid = null`. The comment there says: "No uuid on the wire records (sequence-dedupe handles persistence)". |
| Number | `src/Antiphon.SessionRunner/TranscriptTailer.cs:811` | `++_seq`, per tailer **instance**. It is not per file and not per line. |
| Re-read, same tailer | `TranscriptTailer.cs:527-546` (fork switch), `:525-528` then `:597-598` (claim revoked, relocate) | The tailer reads again from `offset = 0` while `_seq` keeps counting up. The comment at `:532-533`: "re-reading the fork from offset 0 is safe, the server dedupes by line uuid". Already-stored lines come back with **new, higher** sequences. |
| Re-read, new tailer | runner restart or re-adopt (`knownTranscriptPath`, `TranscriptTailer.cs` ctor) | A new instance starts `_seq` at 0 and numbers the file from 1 again. |
| Pull | `server/Application/Services/AgentSessionRuntime.cs:1007-1017` (`PullAndPersistAsync`), used by `CatchUpTranscriptAsync` `:954` and about 20 callers | `GetTranscriptAsync` returns the **whole** transcript. The CARD-1764 since-cursor (`server/Infrastructure/Agents/SessionRunner/TranscriptReadHold.cs`) fetches only the tail, then hands the held body plus the tail to persist as one full list. |
| Persist | `AgentSessionRuntime.cs:1449-1574` | Uuid rows are deduplicated on `(Uuid, Kind)` (`:1547-1551`). Null-uuid rows were deduplicated on `seenSeqs` (`:1568`). `seenSeqs` is the set of **stored** `Sequence` values equal to an incoming runner sequence (`server/Infrastructure/Data/TranscriptIngestPrelude.cs:73-78`). The stored value is `storedSeq = e.Sequence > maxSeq ? e.Sequence : maxSeq + 1` (`:1573`). |
| Unique key | `server/Infrastructure/Data/AppDbContext.cs:1878-1881` | `IX_TranscriptEntries_AgentSessionId_Sequence` is unique on `(AgentSessionId, Sequence)`. It never fired: every copy got a new sequence (7253659c: no sequence is stored twice). `(AgentSessionId, Uuid)` is deliberately not unique (`:1888-1893`), and a null uuid is outside it anyway. |

### The loop, step by step

1. A null-uuid row has runner sequence `s`. At insert, `s <= maxSeq`, so it is stored at `maxSeq + 1`.
   Sequence `s` stays unused.
2. On the next pull, the prelude asks "is `s` a stored sequence?". The answer is no, so the row is
   stored again at the new `maxSeq + 1`.
3. Step 2 repeats on every pull, for as long as the runner keeps serving the session. The stored
   maximum moves away from `s`, so the condition can never clear.

Only null-uuid rows loop. A uuid row with the same history is deduplicated by uuid, and a rebased
uuid row is harmless.

### How a gap below the maximum arises (the trigger)

A gap is a runner sequence that no stored row holds. Both re-read paths above create gaps:

* **Same tailer:** a fork switch or a relocate re-reads the file with continuing `_seq`. The
  re-read copies of uuid lines are skipped as duplicates, so their new runner sequences are never
  stored.
* **New tailer:** a later tailer (runner restart or re-adopt) numbers the same file from 1. Its
  numbering no longer matches the stored one. A null-uuid line whose new ordinal falls into one of
  those holes meets step 1 above.

Before CARD-2395, even a plain re-read with continuing `_seq` stored **one** extra copy of every
queue line (new runner sequence above the maximum, not yet stored). Only a line that landed in a
gap looped forever.

Unconfirmed for b2f1a869: which event left the gaps. 7253659c measured 47 gaps in stored sequences
1..3,965,186, with runner `lastSequence` 150,252. The 14 looping identities are queue operations
from 2026-11-10 16:48-16:54Z. To pin the trigger, read the runner log for session b2f1a869 from
2026-11-10 16:45Z to 18:00Z, looking for `switching tail`, `Tailing transcript` and claim
revocation. The fix does not depend on the answer.

### Why the copies came so fast, and for weeks after the session ended

3.86M queue rows / 14 identities ≈ 275,000 replays. From 2026-11-10 to 2026-12-16 is about 52,000
minutes, so about 5 replays a minute, one every ~11 s. That matches the hosted land-notification
scan:

* The scan sleeps 5 s between passes (`server/Infrastructure/Orchestration/AgentTaskLandNotificationHostedService.cs:112`).
* It pulls each destination session at most once per pass (CARD-1773, `ae5b545d9a`, 2026-11-08;
  `:173`, `:215`; `server/Application/Services/AgentTaskLandNotificationService.cs:381-387`).
* CARD-2747 lists 3,865 unconfirmed notes for b2f1a869. Those notes kept the session in every pass.

The runner kept serving the ended session because an exited session keeps its tailer until its slot
is released, "often for days" (`TranscriptTailer.cs:658-662`, CARD-2738). This rate is reconstructed
from counts, not measured per pull. Other catch-up callers may have added pulls.

## What ended it, and how sure we are

* `11f972e9bb` (red witness `NullUuidGapReplay_stores_each_queue_identity_once`, 2026-12-10) shows
  that a gap replay stores another copy. `bdf56a110d` (2026-12-10 06:53Z, Review `d30ec95a` Clean)
  added `TranscriptNullUuidIdentities`. Its primary key is `(AgentSessionId, Identity)`, and the
  identity is a SHA-256 of the sanitized event **without** the sequence
  (`server/Application/Services/TranscriptNullUuidIdentityHash.cs`). Persist checks that identity
  first (`AgentSessionRuntime.cs:1552-1566`).
* `rc/2026-12-08` does not contain `bdf56a110d` (its tip is dated 2026-11-30). `rc/2026-12-16`
  (tip `e41c1e8d1f`, 2026-12-16 21:08Z) is the first rc that does. The copies stopped on 16
  December. Per the CARD-2395 plan D-3, the first snapshot after activation stores one last copy of
  each identity, then none.
* Alternative explanation: the runner released or forgot b2f1a869 on that day. Q3 below
  distinguishes the two: compare the last `CreatedAt` with the activation time of the
  rc/2026-12-16 server.
* Not the cause, and not a fix: CARD-1888 (`0c0a65858f`, 2026-11-17, prefix memo). Its D-6 kept
  null-uuid rows on the sequence probe. CARD-1773 lowered the pull rate. CARD-1764 cut runner
  bytes but still hands persist a full list.

## Can it come back today? Yes, for every null-uuid kind except the three queue kinds

`IsNullUuidQueue` (`AgentSessionRuntime.cs:1718-1719`) admits only `QueueEnqueue`, `QueueDequeue`
and `QueueRemove`. Every other null-uuid row still goes through `seenSeqs` (`:1568`) and the
rebase (`:1573`):

* **Claude `ai-title` → `TurnTitle`.** `FromTitle` reads `uuid` from the record
  (`TranscriptNormalizer.cs:297-305`). The measured record has none:
  `tests/Antiphon.Tests/Agents/Fixtures/compact-full-manual.jsonl` contains
  `{"type":"ai-title","aiTitle":"…","sessionId":"…"}` with no uuid and no timestamp.
* **Grok rows whose ACP update has no `_meta.eventId`** (`src/Antiphon.SessionRunner/GrokTranscriptNormalizer.cs:137`).
* Codex is not exposed. `SynthesizeUuid` always yields `sid#ordinal`
  (`src/Antiphon.SessionRunner.Codex/CodexTranscriptNormalizer.cs:577-581`).
* Every condition that produced the b2f1a869 loop is still in master: re-reads at offset 0 with
  continuing or restarted `_seq`, full-list persists on every pull, and exited sessions kept
  served for days.

Simulation of the persist loop, transcribed from `AgentSessionRuntime.cs:1540-1574` before and
after `bdf56a110d`. Stored uuid rows are at sequences 1..10 with a gap at 5. The snapshot carries
one null-uuid row at runner sequence 5 and is replayed six times:

```
pre2395  QueueEnqueue rows added per replay=1,1,1,1,1,1 stored copies at seq=11,12,13,14,15,16
current  QueueEnqueue rows added per replay=1,0,0,0,0,0 stored copies at seq=11
pre2395  TurnTitle    rows added per replay=1,1,1,1,1,1 stored copies at seq=11,12,13,14,15,16
current  TurnTitle    rows added per replay=1,1,1,1,1,1 stored copies at seq=11,12,13,14,15,16
```

(The script, `sim.js` in the task scratchpad, is reproduced in the appendix. It is a model of the
loop, not a test of the binary. A real witness is the next stage's job.)

A title loop would grow more slowly than the queue loop, because a session has few `ai-title`
lines. It is still unbounded: one row per title line per pull, about 5 pulls a minute for a session
pinned by notes.

The reverse failure exists on the same probe and is silent: a null-uuid row whose runner sequence
happens to equal a *different* stored row's sequence is dropped (`:1568`). For queue kinds this
remains, because `:1559` keeps the sequence short-circuit by design (CARD-2395 D-4).

## Which records repeat by nature

* **Queue operations.** Claude writes `enqueue` and then `dequeue` or `remove` for each input
  typed while it is busy. The same text recurs with different timestamps. The identity hash
  includes the timestamp, so genuine repeats stay separate rows. Only identical text at the same
  millisecond collapses, which is harmless.
* **`ai-title`.** It can be rewritten with the same text and carries no timestamp. Equal titles are
  equal records.
* **Re-read history.** Copied history in a `--resume` fork file, and every re-read after a fork
  switch, claim revoke or runner restart, presents already-stored lines again. That is safe only
  where the row has a uuid or a content identity.

## What protects us now

| Guard | Covers | Gap |
|---|---|---|
| Unique `(AgentSessionId, Sequence)` | the same stored sequence twice | Copies take new sequences, so it can never fire for this. |
| `(Uuid, Kind)` probe | every uuid row | Null-uuid rows are outside it. |
| `TranscriptNullUuidIdentities` (CARD-2395) | null-uuid queue kinds | `TurnTitle`, Grok rows without `eventId`, any future null-uuid kind. No backfill: old gaps store one more copy and then stop. |
| One pull per session per land scan (CARD-1773) | pull rate | It is still ~5 pulls/min while a note pins the session. |
| Row-count limit or alarm per session | none exists | Nothing watches stored growth against the runner's `lastSequence`. Nothing watches rows inserted after `EndedAt`. |

## Smallest guard, and the alarm that would have caught it early

Both are under "Not done, noted". This stage designs nothing.

An early alarm needs one check: **an ended session still receiving transcript rows**. The row at
`max(Sequence)` is one index probe per session on the unique index. If its `CreatedAt` is more than
1 h after `AgentSessions.EndedAt`, alarm. b2f1a869 would have tripped this on 2026-11-10 or
2026-11-11, five weeks and ~3.8M rows before it was noticed. A second signal comes from the
runner's `lastSequence`, already in the pull: a stored maximum far above it (b2f1a869: 3,965,186
against 150,252).

## Read-only SQL for the operator (not run)

Run it on a replica, or in a quiet window. `TranscriptEntries` is about 5.9M rows and 4.7 GB.
Q1 scans the null-uuid rows once. Q2 is the same for uuid rows. Q3 is one index probe per session.

```sql
BEGIN TRANSACTION READ ONLY;
SET LOCAL statement_timeout = '600s';

-- Q1. Sessions with repeated null-uuid records (same kind, event time and body), every kind.
WITH g AS (
    SELECT "AgentSessionId", "Kind", "Timestamp",
           COALESCE(md5("Text"), '<null-text>') AS body,
           count(*)          AS copies,
           min("CreatedAt")  AS first_at,
           max("CreatedAt")  AS last_at
    FROM "TranscriptEntries"
    WHERE "Uuid" IS NULL
    GROUP BY "AgentSessionId", "Kind", "Timestamp", COALESCE(md5("Text"), '<null-text>')
    HAVING count(*) > 1
)
SELECT g."AgentSessionId",
       s."EndedAt",
       count(*)                        AS repeated_identities,
       sum(g.copies - 1)               AS extra_rows,
       max(g.copies)                   AS worst_copies,
       string_agg(DISTINCT g."Kind", ',') AS kinds,
       min(g.first_at)                 AS first_copy_at,
       max(g.last_at)                  AS last_copy_at
FROM g
LEFT JOIN "AgentSessions" s ON s."Id" = g."AgentSessionId"
GROUP BY g."AgentSessionId", s."EndedAt"
ORDER BY extra_rows DESC
LIMIT 200;

-- Q2. Uuid rows stored twice under one (Uuid, Kind). Expected: no rows.
SELECT "AgentSessionId", "Uuid", "Kind", count(*) AS copies
FROM "TranscriptEntries"
WHERE "Uuid" IS NOT NULL
GROUP BY "AgentSessionId", "Uuid", "Kind"
HAVING count(*) > 1
ORDER BY copies DESC
LIMIT 200;

-- Q3. Ended sessions whose newest row arrived more than 1 h after the end (the alarm signal).
--     For b2f1a869, last_row_at settles whether the copies stopped at the rc/2026-12-16 server start.
SELECT s."Id" AS session_id, s."EndedAt", t."Sequence" AS max_sequence, t."Kind" AS last_kind,
       t."CreatedAt" AS last_row_at, t."CreatedAt" - s."EndedAt" AS after_end
FROM "AgentSessions" s
CROSS JOIN LATERAL (
    SELECT e."Sequence", e."Kind", e."CreatedAt"
    FROM "TranscriptEntries" e
    WHERE e."AgentSessionId" = s."Id"
    ORDER BY e."Sequence" DESC
    LIMIT 1
) t
WHERE s."EndedAt" IS NOT NULL
  AND t."CreatedAt" > s."EndedAt" + interval '1 hour'
ORDER BY after_end DESC
LIMIT 200;

ROLLBACK;
```

How to read the results. Copies of any kind with `last_copy_at` after the server activation of
rc/2026-12-16 mean a loop that is still live (expected kind: `TurnTitle`). Queue kinds should show
no copies after that time except the single D-3 copy. Do not delete anything on this evidence. The
cleanup path is `docs/operations/null-uuid-queue-row-cleanup.sql`, which needs a backup, an operator
decision, and the CARD-2747 write-up first.

## Remaining uncertainties

1. Which re-read made the gaps in b2f1a869 on 2026-11-10. Settled by the runner log for that window.
2. That the stop on 16 December is the rc/2026-12-16 activation, not a runner release. Settled by
   Q3 `last_row_at` against the server start time.
3. Whether any `TurnTitle` or Grok loop is live today. Settled by Q1.
4. The pull rate is inferred from row counts, not measured.

## Not done, noted

- Fix idea: in `AgentSessionRuntime.cs` `IsNullUuidQueue` (`:1718`), apply the CARD-2395 content
  identity to every null-uuid kind, or at least to `TurnTitle`, so no null-uuid row is keyed by its
  runner sequence. Re-check D-1's synthetic `ToolResult` concern first.
- Alarm idea: on a timer, flag an ended session whose `max(Sequence)` row has `CreatedAt` more than
  1 h after `EndedAt` (Q3's predicate).
- No test or build was run. The evidence is code reading, git history and the model in the appendix.

## Appendix: the simulation

```js
// Transcription of PersistTranscriptCoreAsync's dedupe/rebase loop
// (pre-CARD-2395 = bdf56a110d^ ; current = origin/master AgentSessionRuntime.cs:1540-1574).
function persist(db, entries, mode) {
  const seenUuids = new Set(db.rows.filter(r => r.uuid).map(r => r.uuid + '|' + r.kind));
  const seenSeqs = new Set(db.rows.map(r => r.seq).filter(s => entries.some(e => e.uuid == null && e.seq === s)));
  let maxSeq = db.rows.reduce((m, r) => Math.max(m, r.seq), 0);
  let added = 0;
  for (const e of entries) {
    const isQueue = e.uuid == null && /^Queue/.test(e.kind);
    if (e.uuid != null) { const k = e.uuid + '|' + e.kind; if (seenUuids.has(k)) continue; seenUuids.add(k); }
    else if (mode === 'current' && isQueue) {
      const id = e.kind + '|' + e.ts + '|' + e.text;
      if (db.ids.has(id)) continue;
      if (seenSeqs.has(e.seq)) continue; seenSeqs.add(e.seq); db.ids.add(id);
    }
    else { if (seenSeqs.has(e.seq)) continue; seenSeqs.add(e.seq); }
    const storedSeq = e.seq > maxSeq ? e.seq : maxSeq + 1; maxSeq = storedSeq;
    db.rows.push({ ...e, seq: storedSeq }); added++;
  }
  return added;
}
function run(mode, kind) {
  const db = { rows: [], ids: new Set() };
  for (let s = 1; s <= 10; s++) if (s !== 5) db.rows.push({ seq: s, uuid: 'u' + s, kind: 'AssistantText' });
  const snapshot = [];
  for (let s = 1; s <= 10; s++) snapshot.push(s === 5
    ? { seq: 5, uuid: null, kind, ts: '2026-11-10T16:48:00Z', text: 'brief' }
    : { seq: s, uuid: 'u' + s, kind: 'AssistantText' });
  const adds = [];
  for (let i = 0; i < 6; i++) adds.push(persist(db, snapshot, mode));
  const copies = db.rows.filter(r => r.kind === kind).map(r => r.seq);
  console.log(`${mode.padEnd(8)} ${kind.padEnd(12)} rows added per replay=${adds.join(',')} stored copies at seq=${copies.join(',')}`);
}
run('pre2395', 'QueueEnqueue'); run('current', 'QueueEnqueue');
run('pre2395', 'TurnTitle');    run('current', 'TurnTitle');
```
