# CARD-2946 Specialist seats

## Verification design

The dispatch brief and card supply the acceptance criteria. Reuse the dispatcher transaction, dead-session maintenance and attention feed. No change to runner input, session stopping, schema or ordinary Reply.

- V-1. Exhausted dispatch debt fails Check, Distill and Diagnose by task role. The next Check on the same seat delivers a whole prompt and its caller gets a reading.
- V-2. The first dead-session sweep closes Blocked specialists on failed or stopped sessions. Preserve live work, runner disagreement, completed readings and ordinary blocks.
- V-3. A specialist blocked longer than ten minutes or three consecutive checks without a reading yield a single actionable feed item naming the task. Recovery clears the item.
- V-4. Preserve ordinary retained input and delivery attempts. A second sweep cannot type, kill or create another terminal event.
- R-1. Run the affected delivery, specialist, reply, check and attention classes.
- R-2. Run the repository invariant namespaces and policy guards. The repository scans need all declarations but no full test assembly.
- R-3. Resolve the final task range after refreshing the impact index. Include matching rows, an analyzer-enabled build, evidence-diff and merge-tree.

Use the existing PostgreSQL fixture, test clock or seeded timestamps and fake terminal. No real interpreter, CLI children or timeout changes. Budget 15 minutes per cold project build and short in-process cases. Run serially in groups of at most 12. The red selection is CP-1 through CP-3. Expand the final table once the changed classes and refreshed index establish R-1 through R-3.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | red | tests/Antiphon.Tests | hold | `/*/*/CheckNoteDeliveryHandoffTests/C2946_*` | V-1, V-4 | pass | 4 | 6 |
| CP-2 | red | tests/Antiphon.Server.TaskReply.Tests | dead | `/*/*/AgentTaskDeadSessionReconciliationTests/C2946_*` | V-2 | pass | 3 | 3 |
| CP-3 | red | tests/Antiphon.Server.Attention.Tests | feed | `/*/*/SpecialistSeatAttentionTests/C2946_*` | V-3 | pass | 4 | 3 |
