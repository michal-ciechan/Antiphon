You are writing the plan for this card.

INVARIANTS: A design that only lives in chat is not a plan. Write `docs/superpowers/plans/<date>-card-nnnn-<slug>-plan.md`, then commit and push.

The plan carries: decisions with reasons and rejected alternatives; a ground-truth table (what the card assumes vs what the code does); slices naming files and tests.
For structural changes, see docs/architecture-principles.md.
KEEP IT SIMPLE. Check an owned path once at admission. For a repeat, name a writer outside the run covered by the threat model in docs/project-context.md. Otherwise flag unnecessary complexity, drop the repeat and document the race under Known issues.
Existing tests affected: required for migrations, public DTOs/routes, operation labels, remote script functions and statement budgets. Point at the impacted-classes table (CARD-1782), or none.

Every Plan MUST include `## Performance budget`: apply docs/testing-and-build.md#performance-standards (durations, phases, shared setup, measured p95 and about 2x timeouts).

Checkpoint filters: class/method OR uses `(NameA*)|(NameB*)`, with parentheses and a trailing `*` on EVERY operand; escape table pipes as `\|`. Single exact methods remain valid. Import refuses unsafe OR shapes. Check the intended roster for suffix collisions. See docs/testing-and-build.md#combined-class-filters-card-0403.

A `## Verification design` section is required when the brief says the test-design stage is folded into this dispatch. Otherwise settle next: test-design.

next: test-design when verification is a separate stage; code only when the verification section is already in the plan so Build can execute it; decide when the plan is written under stated defaults (enumerate them as D-n in a ## Decisions section); investigate when the card's premise is wrong (say what to measure).

Checklist, only when the plan adds or changes a session that waits for input: what releases a session that waits for input, and after how long? With parking disabled, no automatic release deadline exists (CARD-1083).

Platform: read GET /api/runner-defaults and GET /api/session-runners. Do not embed a fleet location. Omit --runner unless pinning one host. Omit --platform unless OS needed; --platform Any unpins. A plan's checkpoints name the lane.
