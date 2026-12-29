# CARD-0487 / CARD-0545 / CARD-0599 Windmill definitions

Checked-in script and schedule payloads for:

- `u/lndcobra/antiphon_nightly_tests` — desktop tag, `0 30 0 * * *`, Europe/London, empty args. The
  wrapper's final stdout line is its JSON completion record, which Windmill stores as the job result
  (CARD-0545 D-10).
- `u/lndcobra/antiphon_nightly_readiness` — desktop tag, `0 */30 * * * *`, Europe/London, empty args. The
  Windows-side local readiness evaluator (`scripts/nightly-health.ps1`). It reads
  `C:\Antiphon\nightly\readiness-config.json` and folds the independent watchdog's snapshot into
  `last-monitor.json`. Running on the desktop is correct: if Windows is down the server that consumes
  readiness is down too, and if Windmill is down readiness goes stale and fails closed. Since W2-nightly S05
  the script is a Windows PowerShell 5.1 launcher over the C# evaluator (`antiphon-scripts nightly-health`,
  built warm from the checkout into `bin-launcher/`); the wrapper's command line is unchanged, and a CLI that
  cannot be built or started exits 9 and leaves `last-monitor.json` to go stale.

The former Windmill health-monitor definition was deleted by CARD-0545 (D-9). It was never registered,
could not run from a worker outside the Windows host (it depended on `host.docker.internal`), evaluated
everything on Windows, and notified through a Windmill job, so it was not independent of either failure
domain. Outage detection and notification now belong to the nightly watchdog, which runs outside
Windmill and outside the Windows host: see `docs/nightly-watchdog.md`.

- `u/lndcobra/antiphon_release_candidates` — desktop tag, `0 30 8,16 * * *`, Europe/London, empty
  args. **NOT REGISTERED and its schedule payload is `enabled: false`.** The lane tests the named
  `rc/YYYY-MM-DD` ref. The wrapper explicitly passes `-Ref rc/2026-10-18`; review and update
  this literal pin on a release-line rollover. It does not select a line from the current date
  or remote branch order. It does not cut `release/rc-<UTC stamp>` from `origin/master`. It runs
  `nightly-run.ps1 -Profile rc -Trigger rc -Ref <candidate> -ExpectedSha <sha>` against the
  candidate's own state root, and publishes a CalVer tag plus GitHub Release only on RC
  complete-green. RC green earns release credit only — it never writes the master attempt, green,
  monitor or Interim qualification receipt. Two cuts a day are attempts, not a guarantee of two
  releases. The scheduled lane is not qualified. Owner: `docs/release-gates.md`.

CARD-0599 D-7 also corrected trigger provenance: the master wrapper used to pass no args at all and
let the native `-Trigger` default to `scheduled`, including for manual invocations. Both wrappers now
derive the trigger from the runner's own `WM_SCHEDULE_PATH` matching the expected schedule path, and
otherwise pass `manual`. An API caller's trigger string cannot manufacture scheduled credit, and a
missing schedule context refuses scheduled credit rather than defaulting to it.

Registration is an operator step, and `scripts\antiphon.cmd register-release-gates --profile <json>`
(`scripts/antiphon register-release-gates` from sh; the C# that replaced `register-release-gates.ps1`)
is its front door: preview by default with zero writes, `--apply` to register with readback,
schedules always **created disabled**, and `--enable-schedule <nightly|readiness|rc>` (requires
`--apply`) to turn on exactly one.
It reads its Windmill token from an operator-placed file named by an untracked profile
(`release-gates-deploy.example.json` shows the shape) and never prints it. Do not infer live
registration from these files. Do not mint tokens here. Do not put credentials or watchdog host
details in these definitions.

Reduced dispatch verification stays **inactive** until
`docs/investigations/<date>-card-0487-nightly-qualification.md` exists and a current monitor
result is healthy.

See `docs/testing-and-build.md` (Nightly), `docs/nightly-watchdog.md` and `docs/release-gates.md`.

## Daily plain Postgres snapshot (operator 2026-11-10)

CARD-1405 planned `scripts/windmill/antiphon-postgres-snapshot.json`, the matching
schedule payload, and `scripts/register-postgres-snapshot.ps1`. Those files were
never committed. `git log --all --diff-filter=A` shows no addition of them. The
name `antiphon_postgres_snapshot` appears in the CARD-1401 plan (`719725f04`)
and not in a script commit. CARD-1405 commit `222610db8` added
`scripts/postgres-snapshot.ps1` only. CARD-1413 hardened that script. The card
closed as a script, with the schedule left disabled until a person enabled it.

Since unit 53 of `docs/superpowers/plans/2026-11-22-remaining-ps1-to-csharp.md`
the snapshot, the job, the stale check, the status line and the registration
are C# commands of `scripts\antiphon.cmd` (`scripts/lib/Antiphon.Nightly/PostgresSnapshot*.cs`,
`PostgresSnapshotJob.cs`, `RegisterPostgresSnapshot.cs`): `postgres-snapshot`,
`postgres-snapshot-job`, `postgres-snapshot-stale`, `postgres-snapshot-target`,
`job-status` and `register-postgres-snapshot`. `scripts/postgres-snapshot.ps1`,
`scripts/windmill/invoke-postgres-snapshot.ps1` and
`invoke-postgres-snapshot-stale.ps1` stay as thin launchers with the same
parameters and exit codes, because the jobs and the runbooks start them by
path. The steps, refusals, lines, records and exit codes below are unchanged.

`-Plain` on `scripts/postgres-snapshot.ps1` is off unless named. The age path is
unchanged and still fails closed without a recipient. `-Plain` writes a
compressed `pg_dump -Fc` file, with no age step, to
`C:\Users\lndco\antiphon-backups` (outside OneDrive, user-only ACL). It keeps 14
plain dumps and prunes only after `pg_restore --list` accepts the new file.
At the start of an executed plain backup, the publisher removes abandoned
`antiphon-<UTC timestamp>.dump.partial` files from the top level of its private
local destination once their last write is more than 24 hours old. A killed
run may leave one of these files unencrypted. A partial never counts as a
published backup.
`snapshot-status.json` records utc, exit, bytes, a 12-character sha256 prefix,
duration seconds, table count, `mode=plain`, `encryption=none`, and
`operatorDecision=2026-11-10`. The operator asked for unencrypted compressed
dumps on 2026-11-10 because age and a recipient are not set up.

The scheduled job also copies each verified plain dump into
`C:\Users\lndco\OneDrive\Backups\antiphon-postgres`. The operator asked for
that copy on 2026-11-10. The dump is unencrypted. It syncs to the cloud, and
the database holds tokens and transcripts. The age path stays available and
is still the default when `-Plain` is not named. The script has no age key.
`-OneDriveCopy` is off unless it is named, so an ad-hoc run does not write
into OneDrive. The scheduled invoke script names `-OneDriveCopy`. The primary
destination stays outside OneDrive; a plain destination inside the sync root
still fails closed with `destination-inside-onedrive`. The OneDrive root and
its `Backups` folder must already exist. If either is missing, the status
field is `oneDrive=missing`, nothing is written in OneDrive, and the local
dump still stands. The copy is written as a name ending in `.partial` and
renamed only when its sha256 equals the local file. OneDrive keeps 7 dumps.
The local folder keeps 14. Prune runs only after the new file is in place
and hash-verified. `snapshot-status.json` adds `oneDrive` (`ok`, `missing`,
or `failed`), `oneDriveBytes`, and `oneDriveFolder`. The Telegram line ends
with `+cloud` when the copy succeeded, and with `no cloud copy` as a warning
when the copy failed or the folder is missing.

`scripts\antiphon.cmd register-postgres-snapshot` previews both jobs by default
and contacts nothing. `--apply` registers them on server2 (the Windmill token is
minted and deleted there), `--enable-schedule` is that human enable and
`--run-once` runs the job once; both refuse without `--apply`. The checked-in
schedule payload is `enabled: true` because the operator asked for the daily job.

`u/lndcobra/antiphon_postgres_snapshot` runs at `0 50 7 * * *` Europe/London
(07:50) on the desktop worker. It SSHes to
`C:\Users\lndco\antiphon-snapshot-runner\invoke-postgres-snapshot.ps1`.

Refresh that runner directory by copying only these two launchers from the
checkout that should run: `scripts/windmill/invoke-postgres-snapshot.ps1` and
`scripts/windmill/invoke-postgres-snapshot-stale.ps1`. There is no refresh
script. A runner copy has no checkout around it, so both run the commands of
`C:\src\Antiphon` (its `scripts/lib/antiphon-cli.ps1` builds the CLI warm into
`C:\src\Antiphon\bin-launcher`). The resolver's candidates are unchanged: the
main checkout's `scripts/postgres-snapshot.ps1`, a `postgres-snapshot.ps1` in
the runner directory, then the CARD-1831 worktree's. Write SOURCE-SHA in that
directory as the sha256 of `C:\src\Antiphon\scripts\postgres-snapshot.ps1`: 64
lowercase hex digits, ASCII, no BOM, and no trailing newline. The resolver reads
SOURCE-SHA only. A candidate is used only when it holds the four source literals
and its hash matches that pin, so an older checkout is not chosen ahead of the
pinned bytes. The pin covers the launcher's bytes; what the snapshot does is the
C# of the `C:\src\Antiphon` checkout, so keep that checkout at the reviewed
commit. A copy of `postgres-snapshot.ps1` left in the runner directory also runs
`C:\src\Antiphon`'s CLI. `scripts/windmill/job-status.ps1` is gone: remove a
runner copy of it. When the CLI cannot be built or started, each launcher exits
9 with one stderr line and posts nothing. Windmill records the failed run.
Delete SOURCE-SHA.txt if it is present, and do not write SOURCE-SHA.txt again.
That stale file was a 40-hex git id. A pin left in it does not select a script.

On Windows the snapshot defaults to `<user profile>\antiphon-snapshot-staging`.
The profile path avoids the writable AppData ancestors that caused
`staging-parent` on the desktop. The existing ownership and ACL checks still
apply and an explicit `--staging-path` (PowerShell `-StagingPath`) takes priority.
The old folder is left in place. On Linux the default stays
`<LocalApplicationData>/antiphon/postgres-snapshot-staging`, using the temporary
directory as the base if local application data is unavailable.

The Windmill schedule passes no arguments. Its SSH wrapper calls the existing
desktop launcher, which loads the CLI from `C:\src\Antiphon`. Once that
checkout advances to the release containing CARD-2869, the scheduled child
omits the staging argument and uses the profile default. The job definitions,
launcher files and their source pin require no update for this change.

### Source database (snapshot-target)

The backup follows the database to server2 (backup retarget plan
`docs/superpowers/plans/2026-11-18-postgres-backup-retarget-plan.md`). The
job still runs on the desktop worker and still writes into the same desktop
folders, OneDrive copy, `snapshot-status.json` and Telegram line. The source is
the one word in `C:\Users\lndco\antiphon-snapshot-runner\snapshot-target`:

- `desktop` dumps `antiphon-postgres` on the local daemon, as before.
- `server2` runs `postgres-snapshot.ps1 -Plain -Target server2` (the
  `postgres-snapshot --plain --target server2` command). Every docker call
  goes through the Docker context `antiphon-server2`, whose endpoint must be
  `ssh://`. A `DOCKER_HOST` of any kind is refused (`docker-host`), a `tcp://`
  context is refused (`docker-context`), and the endpoint is never printed.
  Before the dump, `antiphon-server2-postgres-postgres-1` must be running,
  carry the compose project `antiphon-server2-postgres` and mount
  `antiphon-server2-postgres_pgdata` at `/var/lib/postgresql/data`, else
  `source-mismatch` (exit 9). `pg_dump` runs on server2.
- A missing file, an empty file or any other value fails closed with
  `reason=target-invalid`, and the job still posts
  `DB backup: FAIL exit 9 target-invalid src=none`.

The Telegram line names the source: `DB backup: OK 0.7 GB +cloud src=server2`,
or `DB backup: FAIL exit <n> <reason> src=<target>` with the child's reason.
`snapshot-status.json` adds `target` and `serverVersion`.

Prerequisite (operator): an SSH key for a server2 account in the `docker` group
in the `lndco` profile, and
`docker context create antiphon-server2 --docker host=ssh://<user>@<server2>`,
checked with `docker --context antiphon-server2 version`. The runner refresh
also copies the launchers, re-pins SOURCE-SHA, and writes `desktop` with
`Set-SnapshotTarget desktop`.

Change the word only through `Set-SnapshotTarget`, dot-sourced from the runner
copy so the job does not run:

    powershell -NoProfile -Command ". C:\Users\lndco\antiphon-snapshot-runner\invoke-postgres-snapshot.ps1; Set-SnapshotTarget server2"

It writes the word ASCII without a BOM, reads it back and must print
`SNAPSHOT TARGET server2`. Any other word is refused and the file is left as it
was. The function runs the `postgres-snapshot-target` command, which is the same
step from a checkout:
`scripts\antiphon.cmd postgres-snapshot-target --word server2 --runner-dir C:\Users\lndco\antiphon-snapshot-runner`.

Rollback: every cutover phase 6 rollback that returns production to the
desktop volume runs `Set-SnapshotTarget desktop` and checks it prints
`SNAPSHOT TARGET desktop`, whether or not the flip and the restore proof
succeeded. The write is idempotent, so it also runs when the flip never
happened. Without it the next 07:50 run would dump server2 while production is
the desktop volume again. If phase 6 stops before AppHost is back on the
desktop volume, leave the word and record it with the phase 6 exit.

Restore proof on server2: `postgres-snapshot.ps1 -Plain -RestoreDrill -Execute
-Target server2` copies the newest plain dump into the labelled scratch
container `antiphon-postgres-drill` (volume `antiphon-postgres-drill-pgdata`,
`--network none`, image = the production container's image id), restores it
with `pg_restore --exit-on-error` into `antiphon_drill`, prints
`drill=1 bytes=<n> tables=<n> seconds=<n>` and removes the scratch container
and volume unless `-KeepScratch`. The desktop target still refuses a plain
drill (`plain-drill-unsupported`).

`u/lndcobra/antiphon_postgres_snapshot_stale` runs at `0 0 8 * * *`
Europe/London until the desktop server watchdog takes over. This legacy job
uses a 26-hour window and shares the snapshot job's launcher.

### Desktop server snapshot watchdog

Set the desktop AppHost server's local configuration under the Windows account
that runs it. The empty default disables the watchdog. Point it at the local
backup folder holding the plain dumps.

```powershell
dotnet user-secrets set "PostgresSnapshotWatchdog:BackupDirectory" (Join-Path $env:USERPROFILE 'antiphon-backups') --id antiphon-server
```

Start the desktop server and scheduled snapshot job from the release that
contains the CARD-2876 repair. The server logs whether the watchdog is off
because the directory setting is empty or on with the configured folder. The
watchdog checks at startup and every minute from 08:00 Europe/London. It raises
one Error alert for the day if the backup is still missing at 09:30 London time.
To change the deadline, set `PostgresSnapshotWatchdog:AlertAfterLondonTime` to
the desired London wall time in `HH:mm` format, at or after 08:00. A missing or
unreadable folder is identified in the log and in the alert at the deadline.

The job publishes the final `.dump` name after the copied bytes pass the
second verification. Only the snapshot publisher should write final dump
names. The UTC timestamp in the filename must fall strictly after 07:45
London time on the day being checked. An afternoon manual backup counts
for that day. A verified local dump counts even when the cloud copy, the
status write or the job message fails.

The watchdog keeps checking after a missed-backup alert. A good dump that
appears later that day ends the check and produces one Info line, “PostgreSQL
backup is there.” Alerts remain in history. Keep `Alerts:RoutingEnabled` on
and set the intended channel's minimum alert severity to Info to receive
both notices. After confirming the watchdog is on, disable the legacy
`antiphon_postgres_snapshot_stale` schedule in Windmill. Keep it disabled
when re-registering job definitions and keep the 07:50 snapshot schedule enabled.

Handle old staging residue in a separate desktop task. Once all snapshot runs
are idle, inspect `%LOCALAPPDATA%\antiphon\postgres-snapshot-staging` under
the backup owner account. Check that the exact directory is the retired
staging root, that it and the selected children are owned by that account,
that no path traverses a link and that no live process holds a child. Report
names and sizes only. Remove the verified residue once, by exact path, as part
of that desktop cleanup task.

### Status line

`JobStatus` (`scripts/lib/Antiphon.Nightly/PostgresSnapshotJob.cs`, which replaced
`scripts/windmill/job-status.ps1`) and `job-status.schema.json`. A job writes one
JSON object with `job`, `icon`, and `status` (`ok`, `warn`, `fail`, `stale`)
and an optional `detail`. A staging refusal from the scheduled child records
the failure immediately and sends `DB backup: FAIL exit 3 staging-parent src=server2`
for the server2 target, even when `snapshot-status.json` still describes a prior
backup. Windmill also records the child's nonzero exit.
If the message fails, the job writes a notification failure to stderr and
returns the sender's nonzero exit when the snapshot itself passed. A failing
snapshot keeps its own exit.
This job writes `C:\Users\lndco\antiphon-backups\job-status\db-backup.json`.
`scripts\antiphon.cmd job-status` is the script's own entry (`--job`, `--icon`,
`--status`, `--detail`, `--record-path`, `--send`, `--stale-check`). Tests call
the renderer only. The live post uses ClaudeBot's `scripts/tg-send.cs` on the
messaging bus, to Mike's DM, and only the jobs do that; tg-send's own receipt
line is not printed in the job's output.

### How jobs notify today

These jobs are not changed here.

- `u/lndcobra/antiphon_nightly_tests` stores a JSON result. Telegram for that
  lane is the watchdog outside Windmill.
- `u/lndcobra/antiphon_nightly_readiness` writes the local monitor file. It
  does not post to Telegram.
- `u/lndcobra/antiphon_release_candidates` is not registered. Its payload stays
  disabled.
- `u/lndcobra/telegram_notify` is the shared Windmill DM helper.
- `u/lndcobra/desktop_heartbeat` runs at 08:00 and proves the desktop worker.
- `u/lndcobra/antiphon_build_junk_cleanup` is weekly and does not post from the
  script in this repo.
- `u/lndcobra/browser_overnight_close` runs at 04:00 and does not post from the
  script in this repo.

### Later digest

An 08:00 digest can read each `job-status/*.json` file and post one message of
`JobStatus.FormatLine` rows. Until that exists, the backup job scheduled at
07:50 posts its own result. The watchdog starts checking at 08:00 and reports
a miss from 09:30 by default.
