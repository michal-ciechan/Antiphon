# CARD-2763 — Batch the temporary runner’s FETCH_HEAD audit

Code task `ba42972d` starts at `7bf8f5544b5f4cee3c11430e5ddea9aaaa979de4`. The Code brief supplies the design. This records the checkpoint selection used for the red witness and the final rows.

## Publication rule

The v2 reader in `scripts/c1008-content-audit.sh` is spliced into `scripts/c590-remote.sh`. Look up distinct object types in the local repository. For commits, intersect the request with one walk from the proof repository’s comparison heads. Require each head and every parent named in the children-first walk to appear. This makes a truncated walk detectable even when Git exits successfully. Keep every commit in the final publication check. Preserve the separate object rules for tags, blobs and trees. The reader owns its scratch files throughout the scan.

## Performance budget

Use the existing native Linux repository, preview, strict process limiter and deadlines. The added probe needs two commit-tree calls and one shell per reader scenario. Bound normal commit classification to two Git starts, independently of host speed. Windows excludes this existing Linux case. No extra server, database, container, sleep or clock is needed. Reuse the main build across CP-2 to CP-6. Row estimates are provisional for CARD-2763. Capture queue, build, wall and case times in the checkpoint report and TRX for this red and green run. The parallel invariant row covers the repository roster, including the derived index and the platform, mechanical and layering guards.

## Verification design

- V-1 counts Git starts in `Fetch_head_requires_proven_objects_not_fresh_names`. CP-1 on `4e535b6b4415abd187ed739681813725b38b05ef` reached 64 starts on 32 entries. CP-2 runs the same witness in its full class.
- V-2 compares ordered output and tips including an ancestor, an independent origin head, an unpublished sibling, duplicates and a missing object. Manually compare the base and candidate reader on identical objects and time about 11,000 entries with the build-slot gate.
- R-1 requires refusal on a failed walk, a cleanly truncated walk, a short type batch and malformed output. The existing preview still refuses unpublished work and malformed input.
- R-2 covers repository invariants, policy and process limits. R-3 covers the remaining impacted classes and methods.
- Regenerate the derived impact index with its tool. No mutation controls were assigned. SourceLanding Mutation belongs to the caller.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | red | tests/Antiphon.Tests | fetch-red | `/*/*/VolumeRetirementContentTests/Fetch_head_requires_proven_objects_not_fresh_names` | V-1 | Git starts exceed 2 | 1 | 3 |
| CP-2 | green | tests/Antiphon.Tests | fetch-content | `/*/*/(VolumeRetirementContentTests*)\|(VolumeRetirementWrapperTests*)/*` | V-1, V-2, R-1 | pass | 80 | 12 |
| CP-3 | green | CP-2 | parallel-invariants | `/*/*.Invariants/*/*` | R-2 | pass | 50 | 8 |
| CP-4 | green | CP-2 | fetch-impact | `/*/*/(VolumeRetirementHostProofTests*)\|(VolumeRetirementPublicationTests*)\|(VolumeRetirementReceiptTests*)/*` | R-3 | pass | 40 | 14 |
| CP-5 | green | CP-2 | guards | `/*/*/(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(TestFixtureCleanupAnalyzerTests*)\|(ProcessSpawnLimitTests*)/*` | R-2 | pass | 25 | 3 |
| CP-6 | green | CP-2 | remote | `/*/*/RemoteScriptContractTests/(C0995_Deploy_temp_checks_host_absence_before_checkout*)\|(C1105_Deploy_parent_orders_checkout_and_boot_files_before_recycle*)\|(C849_Deploy_ordering_contract_is_pinned*)\|(C849_Deploy_temp_names_saved_import_when_seed_is_missing*)\|(C849_Deploy_temp_observes_inaccessible_docker_mountpoints_with_sudo*)` | R-3 | pass | 5 | 2 |
| CP-7 | green | tests/Antiphon.Tests.Invariants | cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-3 | pass | 1 | 2 |
