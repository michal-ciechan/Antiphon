# Command schedules

GitHub #257. A Command schedule runs a command that a repo declares in `.antiphon/commands.yaml`, on a timetable, on the
server or on a runner. This is how Antiphon's maintainers run their own jobs on their own instance, such as the daily herdr
upstream check (#255), without adding a server job that every installation would run. The API reference is the
`kind: Command` paragraph under Schedules in [antiphon-api.md](antiphon-api.md).

## What runs, and who decides

- **The repo declares the commands.** Only an entry of `.antiphon/commands.yaml` on the default branch can run. A schedule
  names an entry. The API never takes command text, argv or a script, so adding a command takes a reviewed commit.
- **Only an admin makes the schedule.** An admin, or a BYOA key acting for one, can create, change or fire a Command
  schedule. A task or session token cannot, and neither can a non-admin, even one who created the schedule.
- **Each machine opts in.** The server runs commands only while `Schedules:CommandsOnServer` is on. A runner runs
  commands only when its operator turns them on and lists the repos it runs commands for.
- **The machine reads the definition itself.** Each fire records the default branch head's SHA. The machine running the
  command reads the definition from its own checkout at that SHA (fetching it if missing), never from the request. It then
  runs the command in a scratch worktree at that SHA and removes the worktree afterwards. No shell is involved.

## The commands file

```yaml
commands:
  herdr-upstream-check:
    run: [scripts/antiphon.cmd, herdr-upstream-check, --repo-root, .]
    os: windows          # windows, linux, macos or any (the default)
    needs: [herdr]       # tags the machine must advertise
    timeout: 45m         # default 30m, at most 6h
    env:                 # non-secret values only; the file is committed
      HERDR_REPO: herdrdev/herdr
```

### What each key takes

- **`run`** is argv: the program first, then its arguments. A string such as `run: "make && deploy"` is refused, because
  there is no shell.
- **The program** is either a name looked up on PATH or a path inside the repo. An absolute path, or a path that uses
  `..` to leave the checkout, is refused.
- **`env`** names that look like secrets are refused. A name counts as one when it contains a word such as TOKEN, SECRET,
  PASSWORD, APIKEY, AUTH or CREDENTIAL, or a pair such as API_KEY or PRIVATE_KEY. A command that needs a secret reads it
  from the machine's own environment.
- **`ANTIPHON_COMMAND_*`** names are reserved. Every run gets `ANTIPHON_COMMAND_REPO`, `_SHA`, `_NAME` and `_WHERE`.

### Checking the file

Check the file before you push it with `POST /api/config/check`, using `{ "file": ".antiphon/commands.yaml", "text": ... }`.
The check lists each command it read and every problem it found.

## Reporting back

A command reports through its **last line of stdout**:

```json
{"status":"changed","summary":"herdr v0.10.0 released","links":["https://github.com/herdrdev/herdr/releases/tag/v0.10.0"]}
```

`status` is `ok`, `changed` or `failed`. The run is failed, whatever the line says, when:

- the command was refused;
- it timed out;
- it exited with a non-zero code.

A run that exits 0 without a report counts as ok.

**What you see.** Each fire row shows:

- the SHA the command ran at;
- where it ran;
- the exit code and duration;
- the last 60 log lines;
- the report.

**Needs me.** A changed run becomes a Needs me item of kind "Job report", and a failed run one of kind "Job failed".
The item goes to the schedule's creator. If the schedule has no creator login, it goes to operators instead. It clears
on "Got it" (`POST /api/schedules/{id}/fires/{n}/seen`), or after `Schedules:CommandNoticeDays` (14 days by default).

**No retries.** A fire is never retried. When the server restarts, the fires it was following are recorded as failed.
By default (`allowOverlap: false`), a fire is skipped while the previous fire's command is still running.

## Turning it on

### On the server (`Schedules`)

| Setting | Default | Meaning |
|---|---|---|
| `CommandsOnServer` | `true` | Allow `runner: server`. The checkout used is the server's own clone of the repo. |
| `CommandServerTags` | `[]` | The tags the server advertises for a command's `needs`. |
| `CommandScratchRoot` | temp | Where the server creates scratch worktrees. |
| `CommandWorkers` | `2` | How many runs the server follows at once (1-16). |
| `CommandNoticeDays` | `14` | How long an unseen changed or failed run stays in Needs me. |

### On a runner (`SessionRunner:ScheduledCommands`)

These settings are off by default.

```json
"SessionRunner": {
  "ScheduledCommands": {
    "Enabled": true,
    "Repos": [ { "Repo": "michal-ciechan/Antiphon", "Checkout": "C:\\src\\antiphon-commands" } ],
    "ScratchRoot": null,
    "KeepResultsHours": 24,
    "MaxConcurrent": 2
  }
}
```

**What the runner advertises.** While the setting is on and at least one repo has a checkout, the runner advertises two
things:

- the capability `scheduledCommandsV1`;
- its repos, as `scheduledCommandRepos`.

A command's `needs` are matched against the runner's capability features and session backends. A runner with herdr
sessions therefore advertises `herdr`. The runner checks `needs` again against the same tags before it runs anything,
and counts `herdr` while `SessionRunner:Herdr:Enabled` is on.

**How a run proceeds.** The server starts a run over the runner's phone-home connection (operation `RunRepoCommand`), then
polls it every 15 seconds (`RepoCommandStatus`). It polls until the run ends, or until the command's timeout plus 15
minutes has passed.

**The direct desktop runner (GitHub #256).** The server calls its own desktop runner over loopback HTTP, not over
phone-home. That runner takes the same requests on `POST /repo-commands` and `GET /repo-commands/{runId}`. It
advertises `scheduledCommandsV1` only when all of these hold:

- `SessionRunner:ScheduledCommands` is on, with a repo and its checkout, as above;
- phone-home is off on it;
- it can read its transport secret, the owner-private file named by `SessionRunner:WorkspaceSlotSecretPath` (the
  secret the direct workspace slots use).

The server's own `SessionRunner:WorkspaceSlotSecretPath` must name the same secret, and its `SessionRunner:BaseUrl`
must be a loopback address. If the server's secret is missing or different, the fire fails with that reason and
nothing runs. Name this runner `local` in a schedule. `desktop` is accepted too and is saved as `local`.

**Results and limits.** The runner keeps a finished result for `KeepResultsHours`. It refuses a start beyond
`MaxConcurrent`, and that fire fails.

**Use a dedicated checkout.** Give the runner a checkout that nothing else works in. Each run adds and removes its own
worktree there.

## Making one

With an admin's credentials:

```http
POST /api/schedules
{ "name": "herdr upstream", "kind": "Command", "repeat": "Daily", "atLocal": "06:30", "timeZoneId": "Europe/London",
  "command": { "repo": "michal-ciechan/Antiphon", "command": "herdr-upstream-check", "runner": "<runner id>" } }
```

**Choosing `runner`.**

- `server` runs the command on the server.
- A runner id runs it on that runner.
- `any` picks the first connected runner that has opted in, allows the repo, and matches the command's `os` and `needs`.

**What saving checks.** Saving checks the command at the default branch head. If the named runner is connected, saving
also checks that the runner may run the command. The preview (`POST /api/schedules/preview`) shows the command line,
`os`, `needs` and timeout, plus a warning for anything that would refuse a fire.
