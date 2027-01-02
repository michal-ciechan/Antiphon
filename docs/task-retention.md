# Task retention: removing old task history, and bringing it back

Antiphon keeps every delegated task, its events, its notes and the messages it sent. Over months that becomes most of the
database. Task retention removes old task trees (a root task and every task under it) that nothing uses any more. It keeps a
compressed copy of each removed tree (an archive), so a tree can be put back.

It is **off** until you switch it on. Nothing is removed unless you take each of the steps below.

## Archiving stopped workers

`Retention:WorkerArchiveMode` ships **Off**. Only the operator should enable it. The worker pass runs at startup and
every `Retention:SweepHours` (default 6), before task marking. It changes visibility in place, keeps IDs, slugs, detail,
sessions and history, and frees no disk space. Task deletion has its own switch.

1. Choose **DryRun** first. In the server log, `Worker archive DryRun` counts eligible workers, existing marks, due
   archives and holds by reason. Each `Worker archive preview` names an agent and shows `mark`, `review`, `archive` or
   the first hold. This pass writes nothing. A held worker with an existing mark would lose that mark.
2. Only after reviewing the list, choose **Execute** to apply up to `Retention:WorkerArchiveBatchSize` changes per sweep
   (positive, default 200). Workers are taken in ID order, skipping locked rows. A first mark stays visible for seven
   days. A later sweep archives it only while still eligible. Going back to **Off** stops changes and leaves marks aging.
3. Use **Show stopped task workers** on Agents or `GET /api/agents?includeArchived=true` for the full list.
   To undo a mark or archive, preview with operator-authenticated `POST /api/operator/worker-archive/{id}/restore`.
   Add `?execute=true` to clear both dates and start a new quiet period once. This starts no process.
   Restoring a task tree alone leaves its worker’s visibility unchanged.

Only stopped, unreserved pool delegates qualify. The latest agent update, task completion and session activity or exit
must all be at least 60 days old. Assignments, active pins, recovery, open tasks or questions, pending input, uncertain
exits, release debt and unproved work keep the worker visible. The pass uses database evidence only. Read-only work,
completed retirement or a current publication with cleanup can clear a task. A pin committed after the snapshot may
still point to an archived worker. Its ID still resolves and the operator can restore it.

The separate `WorkerTaskEnds` pass preserves evidence even with worker archiving off. It verifies up to 16 older
task archives per sweep. Unreadable trees are flagged and logged by ID. Live tasks take precedence over deletion
evidence. Missing task or session history without matching proof keeps the worker visible.

## The settings

Change them under **Settings → Configuration** (`/settings?tab=configuration`), or with `PUT /api/settings/overrides`
(`{ "key": "Retention:TaskRetentionMode", "value": "DryRun", "reason": "..." }`). A change applies at once; there is no restart.

| Setting | Default | What it does |
|---|---|---|
| `Retention:TaskRetentionDays` | 0 | How old a tree must be. A tree is as old as its newest task. 0 means never. |
| `Retention:TaskRetentionMode` | Off | `Off`, `DryRun`, `Mark` or `Delete`. See below. |
| `Retention:TaskRetentionGraceDays` | 30 | How long a marked tree must stay unchanged before it may be removed. A longer value set later applies to the marks that exist too, counted from when each was marked. |
| `Retention:TaskRetentionArchiveDays` | 365 | How long archives are kept. 0 keeps them forever. |

The sweep runs every `Retention:SweepHours` (6). Each run writes one log line per step, starting `Task retention`.

## Switching it on, in this order

**1. DryRun: look before anything happens.** Set `TaskRetentionDays` (for example 90) and the mode `DryRun`. Nothing is
written. After the next sweep, the log line reads like:

    Task retention DryRun: 412 tree(s) with 3810 task(s) past the window, 377 free (52428800 bytes), ...; kept most for SessionQueuedMessages=20/12, live_member=9/9

- *past the window*: trees older than `TaskRetentionDays`.
- *free*: the ones nothing points at any more. Only these can ever be removed. The bytes are an estimate.
- *kept most for*: why the others stay. `name=A/B` means A trees are kept for that reason, and B of them only for that
  reason. The name is the table that still points at the tree, or `live_member` (a task in it is still running),
  `legacy_rule` (a rule kept from the old cleanup), or `restored` (it was put back recently, see below).

If the numbers look wrong, set the mode back to `Off` and ask. Nothing has changed.

**2. Mark: start the clock.** Set the mode `Mark`. Each free tree gets a mark. A mark is a promise: if the tree is still
unchanged and still free after `TaskRetentionGraceDays`, it may go. If anything in the tree changes, or something starts
pointing at it, the mark is removed or restarted. Still nothing is deleted. The log line now also says *marks new / restarted /
removed / due*. *due* is how many trees have waited long enough.

The clock keeps running while the mode is `Mark`, and also while it is `Off` or `DryRun` (the marks stay). So after weeks in
`Mark`, the first sweep in `Delete` removes **every** tree that is due at once, which can be many. Before switching to `Delete`,
read *due* in the last `Mark` line: that is how many trees the first `Delete` sweep will remove.

**3. Delete: remove what has waited.** Set the mode `Delete`. Each sweep marks as in step 2, then removes the due trees in small
batches, each batch in its own short transaction. Just before removing a tree it checks again that nothing points at it,
and keeps it when something does. The log line:

    Task retention delete: 12 due mark(s), 3 transaction(s), deleted 11 tree(s) with 96 task(s) and 2210 row(s) (812345 archived bytes), kept 1, ...

- *deleted*: removed, each with an archive.
- *kept*: something started pointing at it since it was marked. Its mark is removed, and it starts again from step 2.
- *gave way*: someone was writing to one of its rows. The batch is then tried tree by tree, so only the busy tree waits; the
  line names it (*trees ...*), and it is tried again next sweep.
- *timed out*: the transaction ran out of time. Its batch is not split; it is tried again whole next sweep.
- *refused*: a safety check failed or an unexpected error happened. Nothing of that tree was removed; the warning above the line
  says which (an error by its type only). A tree refused by a link the plan does not know (a foreign key) stays out until
  something in it changes; one whose archive did not match what was removed loses its mark and starts again from step 2; any
  other refused tree is tried again next sweep.
- *stopped by errors*: the connection to the database failed for three trees in a row, so the pass stopped. The next sweep tries again; if it
  keeps happening, set the mode to `Off` and ask.

## Stopping

Set `Retention:TaskRetentionMode` to `Off`. It takes effect at once, also in the middle of a sweep: the sweep stops before its
next transaction. Nothing is half removed: each tree goes completely, or not at all. Marks stay in place, and archives stay too; they are
not touched while the mode is `Off`.

## Bringing a tree back

Use the command (on Windows `scripts\antiphon.cmd`, elsewhere `scripts/antiphon`). It needs the operator token, so run it as the
account the server runs under.

    scripts\antiphon.cmd task-retention list                          the archives, newest first
    scripts\antiphon.cmd task-retention list --root <task-id>         the archives of one tree
    scripts\antiphon.cmd task-retention restore --root <task-id>      what would come back (changes nothing)
    scripts\antiphon.cmd task-retention restore --root <task-id> --execute

The root task id is the id of the top task of the tree. `list` shows it for every archive.

Without `--execute`, restore does the whole restore and then undoes it, so what it says is exactly what would happen. With
`--execute` it puts every row back as it was, with the same ids, in one transaction. The answer lists, for each table, how many
rows were archived and how many came back.

- Values that were cleared when the tree went (another row pointing at one of its tasks) are put back only if they are still
  empty. If something has filled them since, the newer value stays; the answer counts those as *kept*.
- A column added since the archive gets its default and is listed under *addedColumns*. A column removed since is listed under
  *droppedColumns*.
- Rows that point at something removed since the tree went are handled the way the database would have handled them had that
  thing been removed while the tree was there: a link that would have been cleared (for example to a card or a project) is
  cleared, and a row that cannot exist without it (for example a decision question or a queued message of a session that is
  gone) is left out. The dry run and the answer list each under *adjustments*, with the table, the link, the count and
  *cleared* or *left-out*. Nothing is lost from the archive: it keeps every row.
- The archive stays, marked with when and by whom it was used (`--by <name>`, default your account name). Using it a second
  time needs `--again`.

It refuses, and changes nothing, when:

- *AlreadyRestored*: this archive was used before. Add `--again` if that is really what you want.
- *IdsExist*: one of the rows already exists again. The answer names the tables.
- *NewerMigration*: the archive was made by a newer version of Antiphon than the database has. Upgrade first.
- *MissingReference*: one of the tree's own tasks points at something that no longer exists. A tree does not come back without
  its tasks.
- *Mismatch* / *UnknownStep*: the archive cannot be read, does not match what it says it holds, or holds a table this version
  does not know.
- *IncompatibleColumn*: an archived value does not fit its column any more (its type changed since). The answer and the log
  name the table, never the value.

**How soon things disappear, and what a restore then cannot bring back.** Sessions are removed by their own retention
(`Retention:SessionRetentionDays`, 90 days after the session was last seen) as soon as no task names them any more, and a
removed tree names none. So a few hours after a tree goes, the next sweep can remove the ended sessions that only its tasks
named. A restore after that brings the tasks back, but not the rows that belong to those sessions (decision questions, queued
messages): they are left out and listed. The same goes for cards and projects deleted since: the links to them are cleared. To
get a tree back complete, restore it soon after it went.

**Trees that point at each other.** A row archived with one tree can point at a task of another tree. For example, a diagnosis
is archived with the tree it is about and points at the task that wrote it, which may be in another tree. If that other tree is
not back yet, the restore clears the link, and it stays cleared. So:

- The tree that was removed last comes back first.
- If both went in the same sweep, first restore the tree that is pointed at.
- If the dry run lists a cleared link to a task, restore that task's tree first.

A tree that was put back is not marked again straight away. It counts as `restored` for one whole `TaskRetentionDays` window
from the restore, and after that it goes through the usual mark and grace again. Its archive is kept at least that long after
the restore, even when `TaskRetentionArchiveDays` is shorter, because the archive is what says the tree was restored.

## Archives

Archives are removed after `TaskRetentionArchiveDays`, counted from the restore when there was one (and never within a
`TaskRetentionDays` window of a restore, see above). This follows the mode: in
`Off` nothing happens, in `DryRun` and `Mark` the sweep only counts them, in `Delete` it removes them. The log line:

    Task retention archives Mark: 4 older than 365 day(s), 0 deleted (counted only)

To look or remove them yourself:

    scripts\antiphon.cmd task-retention prune-archives               lists the archives past their days
    scripts\antiphon.cmd task-retention prune-archives --execute     removes them (refused while the mode is Off)

One run (sweep or command) handles at most 1,000 archives, oldest first; the rest wait for the next run.

An archive that is removed cannot be used to bring its tree back.
