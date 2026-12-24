# Working GitHub issues directly

How an agent (or a person) works GitHub issues outside the board pipeline: claim, fix, push in batches, hand to review, and
come back for follow-ups. The owner's preference that set this up is in
[agent-steering-log.md](agent-steering-log.md) (2026-12-03, "a quick first-cut pass over GitHub issues"); the label sync
with board cards is [workflow-tracker-block.md](workflow-tracker-block.md).

## The queue

```sh
scripts/antiphon github-issues            # scripts\antiphon.cmd github-issues on Windows
scripts/antiphon github-issues --since 14 --json
scripts/antiphon github-issues --mark-seen          # acknowledge every follow-up listed
scripts/antiphon github-issues --mark-seen 299,330  # or only these
```

It uses the signed-in `gh` CLI and prints:

- **FOLLOW-UP**: issues at `status:review` or `status:done`, or closed, that changed after they got there: a comment
  (Antiphon's own system comments excluded), reopened, a label added or removed, a review/done label taken off, a retitle.
  Read each one. Follow-up work goes back through the loop below (reopen or a new issue as the comment asks); then
  `--mark-seen` it so the next run shows only new activity. The acknowledgements live in `.git/github-issue-queue.json`
  (shared by the checkout's worktrees). On a first run, read the list once and mark it seen.
- **PICK UP**: open `status:backlog` issues, lowest number first, with any origin/master commit of the last 30 days that
  already names the issue.
- **UNTRIAGED**: open issues with no `status:*` label. Label them `status:backlog` before claiming one.
- **IN PROGRESS**: open `status:in-progress` issues.

## The loop

1. Run the queue. Before claiming, check the issue is not already a board card: search the board
   (`scripts/antiphon card search '<phrase>' --board <name> --all`) and recent `docs/superpowers/plans/` for the number.
2. Claim it: `gh issue edit <n> --add-label status:in-progress --remove-label status:backlog`.
3. Fix it in the current checkout, one issue after another. Aim for working functionality quickly: the change, the tests
   that directly cover it (red before, green after), the docs it touches. No wide test runs, no full review. An EF
   migration is fine when a test proves it works.
4. Commit with a plain-English subject ending `(GitHub #<n>)` and a body that says why, and what is left out.
5. Stack the commits on one local branch and push once per 5 issues, or when the queue is finished. Rebase, recheck and
   push once per batch, not in between: master moves fast, and each round costs a rebuild and a rerun.
6. Once the commit is on origin/master: `gh issue edit <n> --add-label status:review --remove-label status:in-progress`,
   and comment the commit and anything not done.
7. Review happens separately: a reviewer closes the issue (Antiphon posts "closed as Done ... Verified on origin/master at
   commit ...") and sets `status:done`. Do not close your own issues.

Someone else may be working the backlog from the highest number down; work from the lowest up.
