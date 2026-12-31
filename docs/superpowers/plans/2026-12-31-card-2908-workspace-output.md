# CARD-2908 workspace output and removal recovery

Base `ce1ac46fe6e6f72f88f1769260cfb260e3715445`. Linux phone-home slots only. Never perform live cleanup in verification.

## Verification design

- V-1. After publication and a clean tracked index, admit regular bytes under exact Git-ignored bin or obj directories in the metadata-only inventory. Keep every entry, no-follow identity, time, mount, nested custody and special-file guard. Other bytes still count against the same limit. Use a sparse file one byte over the 20 GiB metadata limit. The 256 MiB hash limit belongs to another path.
- V-2. A durable removal intent with registration proof can finish when the exact directory is absent, including legacy and pre-receipt cuts. Require fresh publication and the existing registration checks. Keep live directories, unknown intent, changed registration and private history locked. Verify the recorded disposition and single automatic audit.
- V-3. If the existing pool share would allow a warm release, trim eligible tests/**/bin and obj only above twice the configured estimate. Preserve equality, dependencies, linked files, unrelated warm output, dirty and unpublished work. Compare the profile's logical sizes before and after in a private fixture.
- R-1. Run the changed classes and affected readers, including adjacent custody and reset cases. Inspect fresh TRX for the selected methods and classes.
- R-2. Regenerate the derived index, check concerned repository invariants, policy, platform guidance, mechanical contract and layering. Build Antiphon.sln once with analyzers on.
- R-3. Resolve impact and Windows obligations, inspect evidence and merge-tree against fetched master.

The fixture shares the Git template and copies private roots. Sparse files and scripted ledger cuts avoid bulk writes and sleeps. Real Git, native metadata and no-follow unlink require the existing process limiter and time floors. Count starts via Git trace. Run serially with one build per project per checkpoint group. Estimates are provisional. The final rows follow the committed impact selection.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---|---|---|---|
| CP-1 | red | tests/Antiphon.SessionRunner.Tests | recovery-red | `/*/*/C2541QuarantineAutoReleaseTests/(C2908*)\|(C2744_Legacy_intent*)` | V-2 | Unconfirmed absence fails, missing proof stays locked | 19 | 3 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-2 | red | CP-1 | output-red | `/*/*/C2682WarmRetentionTests/C2908*` | V-1, V-3 | Oversized output fails, protected files stay | 11 | 2 | true | TUNIT_DISABLE_JSON_REPORT=true |
