# CARD-2891 · Phone-home reconnect
1. Keep the successful List and existing lease, owner, watchdog and inventory rules.
2. Start the observer group after List and recover running and starting sessions first.
3. Gate each session's FIFO on its own bounded replay, including exit, transcript and incident events.
4. During recovery discard redundant pending SessionOutput per session and return its count and byte credit.
5. Publish eligibility after active replay and recover changed then unverified history alongside live work.
6. Remember only persisted TerminalComplete proof for the same runner, store, session and accepted generation.
7. List LastSequence measures screen output. A change invalidates proof, equality alone proves nothing.
8. Resume unfinished history across cuts, join the old epoch and retry missing proof after a server restart.
9. Show two consecutive failed recoveries in one existing runner outage row with the reason and keep caller grace.
10. Runner 746d22b4e9 already sends generation and terminal proof. Missing proof costs another background read.

## Verification design

V-1 drives 300 ended and six working sessions at 110 screen events/s and 250 ms/request. Check eligibility, socket, credits and exact persisted records.
V-2 holds one replay through exit while a second FIFO advances. V-3 replaces an epoch in flight, checks the next requests and rejects stale live data.
V-4 observes actual attention through three failed epochs and a recovery. R-1 covers affected callers across projects and R-2 covers the repository and policy guards.
PC-1 delays eligibility through history. PC-2 bypasses per-session replay. PC-3 forgets completed history. PC-4 suppresses early attention. Each maps to the corresponding V test for later SourceLanding Mutation.

### Cost

The four cases use the existing in-process socket host, isolated schemas from the shared PostgreSQL template and seeded rows. Zero fixture CLI starts on either OS.
One full load case, small independent fixtures otherwise. Advance the connection clock at RPC boundaries, use request signals and bounded waits for asynchronous effects. No process limiter. Estimate 1 minute of tests after build.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | S1 | tests/Antiphon.Server.PhoneHome.Tests | reconnect | `/*/*/PhoneHomeCatchUpTests/*` | V-1 V-2 V-3 V-4 | all listed, 0 failed | 4 | 5 |
