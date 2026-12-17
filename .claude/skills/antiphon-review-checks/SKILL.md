---
name: antiphon-review-checks
description: Turn an external review prompt, agent skill or checklist into Antiphon review-engine check files (and the reviewer instructions layer). Use when asked to import, merge, port or adapt review guidance into Antiphon checks, or to write new review checks.
---

# Antiphon review checks

The owner is the guide [Importing an external review prompt or skill](../../../docs/features/012-review-engine/getting-started.md#importing-an-external-review-prompt-or-skill-github-70),
and the check format is in section 9 of the same file. Read both before writing a check.

**KEEP IT SIMPLE (CARD-2590).** Check each invariant once at the trust boundary, before the first
write or delete. Under [sole ownership](../../../docs/project-context.md#threat-model-operator-decision-2026-11-29),
outside writes to paths the task or run owns are **UNSUPPORTED**. Never import or request a
TOCTOU recheck for such a writer or block on its absence (NOTE at most). Flag redundant checks
as complexity, especially git calls, process starts or hashes repeated per write.

1. Read the source in full. Sort every item into one of three kinds:
   - one defect class: one check;
   - a rule for every check ("do not flag X", comment shape, writing style): the reviewer instructions
     layer (`Review:ReviewerInstructionsPath` or the repo's `.antiphon/review/prompts/reviewer.md`);
   - process (how to fetch the diff or post comments): drop it.
2. Write one Markdown check per defect class: front matter (`id` with a stable prefix, `title`,
   `severity`, `status: shadow`, `flags`, `triggers`), then `# @model: Selector` (one yes/no question
   about the change), `# @model: Prompt` (what to report and what not to), optional
   `# @model: Examples`, `# @humans: Why this check exists`, and `# @maintainers: Source` (the source
   repo, path and SHA, or URL and date).
3. Map severity down when unsure: must fix or security is `blocker` or `major`, should fix is
   `minor`, style is `nit`.
4. Use trigger `tags` only from what categorise emits: `feature`, `bugfix`, `refactor`, `test`,
   `docs`, `infra`, `dependency`, `external-contract`, `persistent-data`. Otherwise use `globs`,
   `languages` or `symbols`.
5. Place the files: instance checks under `Review:InstanceChecksPath/<category>/<id>.md`, repo checks
   under `.antiphon/review/checks/`. Keep the seeds on (`Review:IncludeSeeds`, the default) unless
   the source covers correctness and tests.
6. Prove it before activating: run a dry run (`dryRun: true`) or a regression eval suite on a few
   PRs, read the select step's summary (each check with its layer) and the findings, then change
   `status: shadow` to `active`.
7. When the source lives in a repo the code host can read, pin it as a `Review:Sources` entry with
   `mode: watch`, `sha` and `ref`, and list what you made from it under `outputs` (`checks` ids,
   `instructions` files), so an upstream move flags exactly those and opens the conversion gate
   (GitHub #119). Repo- or team-scoped rules can go to `Review:RepoReviewerInstructions`.
8. Report the check ids, what was dropped and why, and the provenance you recorded.
