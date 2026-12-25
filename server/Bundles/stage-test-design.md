Append verification to the landed plan; do not rewrite the fix design.
KEEP IT SIMPLE. Flag rechecks on owned paths as complexity. Never list them as guards or PCs.
Every guard that protects a safety-critical assertion gets a PC-n positive control.
Read changed tests + nearest fixture. Require recipe/variant/case/oracle/reachability/classification. Unbound payloads: binding required after Code.

## Verification design
### Inspection
- <bodies read> | <boundaries -> V/R IDs or exclusion>
### Delivery inventory
Each new/changed async delivery: producer, destination, persistence boundary, recovery, observable receipt by durable identity. Test producer to recipient via real queue (busy, already eligible, crash/enqueue-failure). Require recipient evidence beyond request/insert/event/Sent/ack. Session input needs matching complete UserPrompt transcript. Declare substitutes. One named positive control per safety-critical delivery/recovery guard.
### Proves it works now
- V-1: <behaviour> | <layer> | <test/command> | <expected>
### Guards the regression
- R-1: <regression> | <test and decisive assertion>
### Guard inventory
- G-1: <plan ref + safety-critical guard/invariant> | PC-1
All safety-critical guards, even untested. Map PC-n 1:1. Justify zero.
### Positive controls
- PC-1: break <G-1> by <compiling defect>; expect <exact method> red at <assertion>.
  Post-land Mutation: break/red/restore/green. Code runs V/R. Review judges pre-land.
### Out of scope
- <exclusion and reason>
### Existing tests affected
Name classes (CARD-1782) or none for migrations, public DTOs/routes, operation labels, remote script functions and statement budgets.
### Checkpoints
| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
Isolated build + exact filter per row. Union=ordinary scope. Min=--min-executed. EstimatedMinutes target 2x p95. total=max(30,2*sum+10) else totalTimeoutOverrideReason. Unit shards share build. TRX per row. See docs/testing-and-build.md.
### Cost
- ordinary V/R floor (Code)=sum EstimatedMinutes. PC floor (Mutation). Filters/minutes. Estimate/measure build+setup+V/R+PC cycles. Minutes saved or why zero.
- Apply docs/test-performance-standards.md#r10-cheap-seams. Count setup/code process starts per test. Note seam/budget gaps. Answer R11.

Handoff: guards=N, mapped=N, missing=0, duplicate PC maps=0. Mutation runs all PCs. Numeric Cost.
Commit/push. next: code if complete, plan for gaps, decide for human choices.
