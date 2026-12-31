# CARD-2900 JSON and MessagePack verification

V-1 compares all 194 solution assets and the online transitive NuGet audit before and after the three pins. Compare Windows package conditions separately. V-2 captures PostgreSQL invocation and argument data on Hangfire.Core 1.8.25 with Newtonsoft.Json 11.0.1. Execute the same rows through Hangfire with both serializers and require matching writes for rollback. Keep the vulnerable DLL out of the final graph. V-3 exercises the JSON consumers, A2A, MCP, HTTP contracts and persisted receipts. V-4 builds the solution once with analyzers enabled and inspects framework-dependent linux-x64 Release publishes. V-5 checks the land graph and regenerates the derived index. R-1 covers the policy, mechanical, platform, layering and RepositoryInvariant rows. R-2 covers the diff-selected classes. No migration or new OS branch. Zero designed PCs. The baseline audit and loaded DLL version are the red witnesses.

## Performance budget

One isolated clone from the shared test PostgreSQL template for three jobs, no extra worker, child CLI, sleeps or polling. The PostgreSQL round trip and Hangfire performer are the behavior under test. The serializer version check needs no database. Allow several seconds plus shared cold setup. Serialize the storage test because configuration uses process-wide state. Reuse each project's native build within a run. Keep the repository checks to the resolved Invariants namespaces. File and assembly censuses span the checkout, so a package-name search cannot bound those classes. Allow roughly 20–30 minutes across the serial project builds and contracts, subject to queueing. Report any run over 30 minutes for R1 follow-up.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Environment |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | Baseline | tests/Antiphon.Tests | storage | `/*/*/HangfireJsonCompatibilityTests/*` | V-2 | Legacy read and write, version below floor | 2 | 8 | TUNIT_DISABLE_JSON_REPORT=true |
