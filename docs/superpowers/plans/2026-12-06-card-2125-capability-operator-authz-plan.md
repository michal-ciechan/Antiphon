# CARD-2125 - Operator authorization for Delegation Capability writes

Base `acc6d847bc9fb795b4782db5bb3e72252ea043e4`. CARD-2125 on board `8988ca03-7414-47ad-b0b6-51556c701703` requires 403 before unauthorized credential or audit changes, preserves issuance, rotation and revocation for the operator, and preserves bearer custody. The capability endpoint group currently allows admitted callers to issue a dispatch credential, replace its bearer, or revoke it without checking who called. Issuance grants dispatch within the chosen roots and any optional board/project scope. Rotation invalidates the current bearer and returns its replacement, and revocation disables the grant. These are credential and integrity boundaries. [High-trust policy](../../project-context.md#threat-model-operator-decision-2026-11-29) | [Capability operator guide](../../ops-http.md#chatgpt--codex-as-an-external-orchestrator-card-0398)

## Ground truth at the base

`C` below is `/api/delegation-capabilities`. The first table assumes a request passes the existing global middleware, as requests without a BYOA key do in `Review:Auth:Mode=None`, and uses valid inputs, an unused issue name and an active capability ID where applicable. The results are from reading the handlers and service, with live writes excluded from this Plan.

| Route | Operator token | Delegate task token | External capability token, including its own ID | Anonymous | Task token from another board |
| --- | --- | --- | --- | --- | --- | --- |
| `POST C` | 201 issued DTO and new bearer | 201, same | 201, same | 201, same | 201, same |
| `POST C/{id}/rotate` | 200 issued DTO and replacement bearer | 200, same | 200, even for its own grant | 200, same | 200, same |
| `POST C/{id}/revoke` | 200 metadata DTO | 200, same | 200, even for its own grant | 200, same | 200, same |
| `GET C` | 200 metadata array | 200, same | 200, same | 200, same | 200, same |
| `GET C/{id}` | 200 metadata DTO | 200, same | 200, same | 200, same | 200, same |

The current handlers do not read either credential. Missing IDs are 404 on detail, rotate and revoke. Rotation of a revoked grant returns 409 and repeated revocation returns 200 without a second event. A duplicate active issue name returns 409. In GitHub sign-in mode all five routes first require fleet-access sign-in. With only any of the headers in the table, or no header, the global gate returns 401 `sign_in_required`. A repository-only cookie is masked by the existing global 404. The BYOA scope table separately denies this route family and the BYOA middleware checks its own key before the sign-in gate.

| Brief assumption | What the pinned source does |
| --- | --- |
| The three mutations are operator administration. | `server/Api/Endpoints/DelegationCapabilityEndpoints.cs` delegates to `DelegationCapabilityService` with no authorization. The service owns validation, token hashing and atomic capability/event saves. `AuditMiddleware` adds request context in memory. The persisted capability audit events are written by the service. |
| A known operator check can be reused from host budgets, model availability or routing pins. | `HostEndpoints.cs` and `ModelAvailabilityEndpoints.cs` do not check the operator token. `RoutingPinEndpoints.cs` uses `ResolvePollingCallerAsync` on PUT for audit attribution and takes caller-asserted provenance. The actual credential seam is `OperatorCredential.Require` with `PhoneHomeRunnerSettings` in `SessionRunnerEndpoints.cs` (drain and clear) and `OperatorEndpoints.cs` (shutdown). It compares the operator header to the server's owner-only file and throws `ForbiddenException` with `operator_token_required`. |
| Delegate and external bearer credentials have scoped authority. | `AgentTaskEndpoints.ResolveCallerAsync` and `AgentTaskService.AuthenticateAsync` resolve task, session and capability bearers on task routes. A worker token cannot fan out. An eligible orchestrator can delegate within existing rules. A valid capability has `MayDelegate`, its own roots and optional board/project restrictions. Capability authentication updates `LastUsedAt`. None of these checks runs in the administration handlers today. The global GitHub sign-in gate's special cases for delegation credentials do not include capability administration or the general task-create route. |
| The documented Windows `capability.ps1 issue` workflow must work. | The PowerShell file was removed in `8e68436a86` when `scripts/antiphon capability` and `scripts\antiphon.cmd capability` took over. `BoardCommands.RunCapability` currently supplies an empty request-header set through `CapabilityCli`. That CLI protects the returned bearer with Windows CurrentUser DPAPI. `DelegateCli` opens the named blob and sends the raw value only in `X-Antiphon-Task-Token`. |
| Existing API fixtures can seed capability grants. | `DelegationCapabilityApiTests` and `AgentPinnedInstructionEndpointTests.SeedCapabilityTokenAsync` currently issue without an operator header. `AntiphonWebAppFactory` already binds an isolated `Operator:TokenPath` and refuses real runner access. The service-level `DelegationCapabilityTests` calls the service directly. |

## Decisions

- **D-1. Require the operator credential on issue, rotate and revoke.** Use the three POST mappings as the write boundary. Preserve existing GET metadata access and scoping, including the lookup used by `rotate --name` and `revoke --name`. The card's acceptance is about credentials and integrity, and upgrading the read-only metadata policy for signed-in colleagues would widen the card. An operator-only metadata policy would also change existing `list` callers.
- **D-2. Reuse `OperatorCredential` and authorize at the routed request boundary.** Attach endpoint metadata only to the three writes and check it through a small API middleware after the existing BYOA/sign-in gates and before audit context and endpoint execution. `ExceptionMiddleware` should format the existing operator refusal. Reuse `OperatorTokenFile`'s constant-time comparison and server settings. Use a read-existing option on that seam for the three writes, so a denied request cannot lazily create an operator credential when the startup file is absent. Deny with the same fixed refusal if the file is unavailable. Keep startup provisioning and existing operator callers' first-use behavior. A handler-level check would permit malformed issue input to reach endpoint body binding first, and a service-level check would conflate HTTP authority with trusted in-process callers. Board identity, caller-asserted Human provenance, task or capability bearer validity and loopback/network address do not establish operator authority.
- **D-3. Keep the sign-in boundary and current statuses.** Existing global GitHub/BYOA outcomes take precedence. An admitted caller with the correct operator header gets the existing 201/200 responses and ordinary validation, 404 and conflict errors. An admitted caller missing the operator credential, or presenting the wrong one, gets the same 403 before any body binding, capability lookup, event write or bearer authentication. Adding a special GitHub bypass or requiring a new CLI login would change the existing sign-in model.
- **D-4. Use the existing operator file for writes and DPAPI for the issued bearer.** Read the operator file only for a mutating command, after the existing platform/usage checks and before any name lookup or POST. Reuse `OperatorCommands.OperatorTokenFile()` and `OperatorApi.ReadToken`. Send `OperatorApi.OperatorTokenHeader` on the mutation only. Send neither token on the list/name-lookup GET. Retain the named DPAPI file format, name resolution, output and verb syntax. A command-line secret, environment variable carrying a secret value, or fallback to the delegate/capability credential would widen exposure or grant the wrong authority.
- **D-5. Keep credential-bearing HTTP failure output local and bounded.** Scope the transport change to capability administration. Do not follow redirects when sending the operator header, since it is a custom header, and use the final configured API origin. Use local status/verb messages and a fixed recovery hint for `operator_token_required`. Avoid passing raw bodies, exception messages, headers or URLs with user-controlled components to `BoardCli.Refuse` for this command. A server credential may have been changed when its success body or the local DPAPI write fails. Return nonzero with a safe recovery message and no automatic replay. An ordinary successful operation still reports the capability name and, for issue/rotate, its store path and the existing issue roots output.

## Target request behavior

| Route | Correct operator credential | Delegate task token | External capability token | Anonymous | Other-board task token |
| --- | --- | --- | --- | --- | --- | --- |
| `POST C` | 201 with `Location` and issued DTO, including one-time `token` and `storePath` | 403 | 403 | 403 | 403 |
| `POST C/{id}/rotate` | 200 issued DTO with new one-time `token`, old bearer invalid | 403 | 403, including self-rotation | 403 | 403 |
| `POST C/{id}/revoke` | 200 metadata DTO, bearer invalid | 403 | 403, including own grant | 403 | 403 |
| `GET C` | 200 metadata array | 200 metadata array | 200 metadata array | 200 metadata array | 200 metadata array |
| `GET C/{id}` | 200 metadata DTO for existing ID, 404 for unknown ID | Same | Same | Same | Same |

The table applies after global admission. With GitHub sign-in required, all five matched routes return 401 `{"error":"sign_in_required","title":"Sign in to Antiphon","signInUrl":"/api/review-auth/login"}` for an unsigned request with any of the listed credentials or none. With fleet sign-in, apply the table. A correct operator credential is independent of any task header. A caller bearing only a delegate/capability token, including one sent in the operator header, has no credential administration authority.

For admitted non-operators the 403 is `application/problem+json` with `status: 403`, `title: Forbidden`, `code: operator_token_required`, `detail: An operator token is required.` and the standard `type` and `traceId`. Existing, revoked and unknown IDs and duplicate versus unused issue names produce the same refusal fields, apart from request correlation. The refusal contains no capability ID, name, state, root, token, hash or submitted value. For authorized callers the service can still return ordinary validation, 404 and 409 results. Revoke and both GET responses contain no bearer or token hash. Service and request diagnostics may retain ordinary metadata and correlation IDs and must omit credential material.

## Slices

This is one migration-free landing. S1 can be applied first, since the old server ignores the new header. S2 closes the server boundary. Publish the red witness commit before its run and the fix commit before its green row for each slice. Deploy the updated operator CLI with or before the server change.

| Slice | Files and behavior | Direct test owner |
| --- | --- | --- |
| S1 CLI | `scripts/lib/Antiphon.Scripts/BoardCommands.cs` wires the existing operator path and a no-redirect administration transport. `scripts/lib/Antiphon.Nightly/CapabilityCli.cs` reads the file only for writes, sets the operator header, preserves DPAPI custody, and keeps credential-bearing errors out of output. `docs/ops-http.md` documents the CLI path and credential handoff. | `tests/Antiphon.Tests/Scripts/CapabilityScriptTests.cs` |
| S2 server | `server/Api/Endpoints/DelegationCapabilityEndpoints.cs` marks the POSTs, `server/Api/Middleware/DelegationCapabilityAuthorizationMiddleware.cs` enforces the marker before binding, and `server/Program.cs` orders the check. `server/Infrastructure/Security/OperatorCredential.cs` and `OperatorTokenFile.cs` reuse comparison and provide read-only file verification. Update `docs/antiphon-api.md` and the capability section/table in `docs/ops-http.md`. Give `AgentPinnedInstructionEndpointTests.SeedCapabilityTokenAsync` a request-local operator header from its existing factory file. | `tests/Antiphon.Tests/ApiKeys/DelegationCapabilityApiTests.cs` |

**Existing tests affected.** The [CARD-1782 lookup](../../testing-and-build.md#impacted-classes-card-1782) and its [table](../../../tests/impacted-classes.json) map endpoint changes to `contracts` (`ContractSnapshotTests` in `Antiphon.E2E`), C# test changes to `test-lane-category` and `test-fixture-cleanup`, and `CapabilityCli.cs` to the native Windows `dpapi-protected-data` row (`CapabilityScriptTests`, `DelegateScriptCapabilityTests`). Keep the existing DTO fields and successful response codes. Update the direct classes and the pinned-instruction seed helper as above. Existing `DelegationCapabilityContractTests`, `DelegationCapabilityTests` and `DelegateScriptCapabilityTests` cover metadata, dispatch scope, and the unchanged consumer. Their broader executions, the contract snapshot and pinned-instruction class belong to rc qualification per the 2026-11-30 policy. No migration, statement-budget, timing-operation-label or remote-script-function row applies.

## Witnesses to write first

Use the real HTTP route pipeline and isolated database for the API, and the existing in-process recording transport and temporary store for the CLI. Use fixture-generated credentials exclusively. Compare status before reading any successful issue/rotate response in negative cases, and use boolean secret-containment comparisons with fixed assertion messages. Do not serialize requests, headers or bodies into receipts or failing assertions.

| ID | Proposed method and assertion |
| --- | --- |
| V-1 | `CapabilityScriptTests.Mutations_send_only_the_operator_file_credential` is the S1 red witness. Run issue, rotate by name and revoke by ID using the recording transport. Assert the supplied test operator credential appears only in each POST header, with no task header and no header on name lookup. The old CLI sends no operator header. Extend the eight existing cases, including `issue_does_not_print_the_token_and_dpapi_round_trips` on Windows, to preserve output, Windows-only issue/rotate, CurrentUser round trip, active-name selection and list behavior. |
| V-2 | `CapabilityScriptTests.Missing_operator_file_refuses_before_lookup_or_mutation` covers missing, empty and unreadable files with zero HTTP for supported mutation verbs and a one-line recovery hint. `CapabilityScriptTests.Credential_bearing_failures_omit_bearers` supplies generated canaries in refusal, redirect, invalid success-body, exception and store-failure fixtures. Assert nonzero, safe diagnostics and no additional request or plaintext file. Exercise redirect refusal through the production transport configuration using a fixture-owned HTTP origin and target, or inspect the handler configuration through the existing transport seam and check the refusal with a recorded 3xx. |
| V-3 | `DelegationCapabilityApiTests.Capability_holder_cannot_rotate_itself_or_administer_grants` is the S2 red witness. Start with its own rotation against an isolated active row. Expect 403 where the baseline returns 200. Exercise issue and revoke with the same bearer, check both GET metadata shapes, and prove no capability row/hash/timestamps or capability events changed, including `LastUsedAt`. |
| V-4 | `DelegationCapabilityApiTests.Anonymous_cannot_administer_grants` and `DelegationCapabilityApiTests.Task_token_cannot_administer_grants` exercise POST/GET list, GET detail, rotate and revoke against real fixture principals. Parameterize the task method with two task/card rows on distinct boards, one matching the target grant. On the three writes expect 403, even when the issue name already exists or a GUID names a revoked or missing row. Assert fixed refusal fields, no capability or capability-audit change and no lookup-driven errors for denied writes. GET verifies metadata only. |
| V-5 | `DelegationCapabilityApiTests.Refusals_omit_bearer_material_and_do_not_bind_issue_body` exercises invalid operator header, a non-operator bearer in the operator-header slot, and malformed issue payload using generated canaries. Assert fixed refusal, sanitized logs, no persisted changes and no capability metadata in the refusal. `DelegationCapabilityApiTests.Missing_operator_file_fails_closed_without_creating_a_credential` uses only the factory's owned token path, restores the test credential in teardown, and asserts no lazy credential creation by a denied request. |
| V-6 | Extend the four existing `DelegationCapabilityApiTests` cases to give only successful mutations the isolated operator header. Keep the issuance 201/Location, 200 rotate/revoke, bearer-free reads and attention, and no server DPAPI writes. Verify issued/rotated bearer works through the real task create/authentication path under its scope, replaced and revoked bearer fails immediately, and revoke repetition produces one revoke event. Use the real `AgentTaskService.AuthenticateAsync` in the same fixture if dispatch orchestration would need a live runner. The existing dispatch CLI and service witnesses retain the scoped creation contract. |

### Checkpoints

Code's closed list selects the portable portions of the two changed classes. Round one selected 10 portable CLI cases and 10 API cases. Round two adds 14 CLI cases and 4 API cases. The existing DPAPI method stays on native Windows rc. CP-5 directly exercises the shared reader and startup provisioning, and CP-6 covers exact installed-name resolution on the portable consumer path.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| CP-1 | S1-witness | `tests/Antiphon.OperatorCli.Tests -> bin-c2125-cli-red/` | cli-red | `/*/Antiphon.Tests.Scripts/CapabilityScriptTests/Mutations_send_only_the_operator_file_credential` | V-1, R-5 | 1 executed, 1 failed at the operator-file header assertion | 1 | 15 | true |
| CP-2 | S1 | `tests/Antiphon.OperatorCli.Tests -> bin-c2125-r2-cli/` | r2-green | `/*/Antiphon.Tests.Scripts/CapabilityScriptTests/(Mutations_send_only_the_operator_file_credential*)\|(Missing_operator_file_refuses_before_lookup_or_mutation*)\|(Credential_bearing_failures_omit_bearers*)\|(error_paths_never_contain_the_token*)\|(C1811_Dpapi_case_is_windows_required_and_linux_excluded*)\|(Without_a_protector_issue_and_rotate_refuse_before_any_request*)\|(List_prints_each_capability_with_its_state_and_roots*)\|(Rotate_by_name_resolves_the_unrevoked_one_and_rewrites_the_blob*)\|(Revoke_by_id_posts_once_and_an_unknown_or_ambiguous_name_is_refused*)\|(A_malformed_command_line_is_a_usage_error*)\|(Unsafe_operator_file_refuses_before_any_request*)\|(Untrusted_mutation_response_preserves_the_existing_blob*)\|(Issue_refuses_a_mismatched_location_or_malformed_roots*)\|(Revoke_requires_a_plausible_revocation_timestamp*)\|(Issue_refuses_a_returned_root_containing_the_bearer*)\|(Issue_accepts_server_normalized_roots_but_prints_the_submitted_roots*)\|(Rotate_refuses_a_non_hex_bearer_without_replacing_the_blob*)\|(Overlapping_rotations_install_the_newer_bearer*)` | V-1, V-2, R-5, R-6, round two CLI | 32 pass, 0 fail, 0 skip | 32 | 15 | true |
| CP-3 | S2-witness | `tests/Antiphon.Tests -> bin-c2125-api-red/` | api-red | `/*/Antiphon.Tests.ApiKeys/DelegationCapabilityApiTests/Capability_holder_cannot_rotate_itself_or_administer_grants` | V-3, R-1 | 1 executed, 1 failed at the HTTP 403 assertion | 1 | 15 | true |
| CP-4 | S2 | `tests/Antiphon.Tests -> bin-c2125-r2-verified/` | r2-green | `/*/Antiphon.Tests.ApiKeys/DelegationCapabilityApiTests/*` | V-3–V-6, R-1–R-4, R-8, round two API | 14 pass, 0 fail, 0 skip on Linux | 14 | 15 | true |
| CP-5 | Round two | `tests/Antiphon.Tests -> bin-c2125-r2-verified/` | r2-green | `/*/Antiphon.Tests.Infrastructure/OperatorTokenFileTests/(First_use_creates_one_owner_only_random_token_and_later_reads_return_it*)\|(Concurrent_first_use_readers_all_get_the_one_token_and_none_throw*)\|(Existing_operator_file_has_a_byte_bound_and_requires_private_permissions*)\|(Operator_paths_must_be_local_and_fully_qualified*)\|(Startup_reuses_a_preexisting_owner_private_credential*)\|(Windows_resolved_handle_path_requires_a_fixed_volume_guid*)\|(Operator_TokenPath_is_the_setting_and_the_PhoneHomeRunner_key_is_its_alias*)\|(Only_the_exact_token_matches*)` | Round two private read, local path and startup provisioning | 8 pass, 0 fail, 0 skip | 8 | 15 | true |
| CP-6 | Round two | `tests/Antiphon.OperatorCli.Tests -> bin-c2125-r2-delegate-cli/` | r2-green | `/*/Antiphon.Tests.Application/DelegateScriptCapabilityTests/(missing_capability_file_does_not_advise_AllowedRoots)\|(C1814_Dpapi_cases_are_windows_required_and_linux_excluded)` | Round two consumer exact-name lookup | 2 pass, 0 fail, 0 skip on Linux | 2 | 15 | true |

Use the single-row `scripts/antiphon checkpoints row ...` form for the brief's plan-launcher HTTP 422 case. Each row needs its own committed SHA, isolated output and fresh result directory. Run only rows belonging to the current committed slice, and do not broaden the filter or rerun a rejected lease outside the slot gate. A red row requires the named assertion in fresh TRX. Green requires exact roster and counts, the unedited `CHECKPOINT` line, source SHA and verified provenance. Example for S2 green, after timing refinement if needed:

```sh
scripts/antiphon checkpoints row --name CP-4 --project tests/Antiphon.Tests \
  --output-path bin-c2125-api-green/ --filter '/*/Antiphon.Tests.ApiKeys/DelegationCapabilityApiTests/*' \
  --min-executed 10 --expect DelegationCapabilityApiTests --row-timeout 30m --slot-wait-minutes 10 \
  --results-root .antiphon/c2125-checkpoints/api-green --expected-source-sha "$(git rev-parse HEAD)"
```

Both `GET /api/runner-defaults` and `GET /api/session-runners` answered successfully during planning. Default placement was dispatch eligible on Linux, and a native Windows lane was available. Recheck both at dispatch. Omit `--runner` unless pinning a specific host. Omit `--platform` for portable rows and use `--platform Windows` for the native DPAPI lane (`--platform Any` removes an OS pin). Use fresh worktree source and the host build-slot gate. The host/runner names are chosen from live settings.

### Qualification guard rows

The brief requests these guards by name. Record them here for rc qualification. The later testing policy excludes guard rows from this Code/Review manifest. Each selector was checked against the pinned declared class/method roster. All selections use exact class names or exact single methods. There are no OR operands and no suffix matches. If TestDesign combines alternatives, each class or method operand must have its own parentheses and trailing `*`, with pipes escaped in Markdown. Check the resulting source roster for collisions and confirm exact executed identities in TRX.

| Lane | Project | Exact filter | Expected results | Provisional estimate |
| --- | --- | --- | --- | --- |
| Portable lane classification | `tests/Antiphon.Tests` | `/*/Antiphon.Tests.Invariants/TestLaneCategoryGuardTests/*` | 2 pass | 10 min with build, <=30 s test host |
| Portable fixture cleanup | `tests/Antiphon.Tests.Invariants` | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/Git_fixtures_use_read_only_safe_directory_cleanup` | 1 pass | 3 min with build, <=30 s test host |
| Portable C2082 reader census | `tests/Antiphon.Tests` | `/*/Antiphon.Tests.Invariants/PlanCheckpointClassSelectionGuardTests/C2082_Repository_readers_belong_to_the_invariant_namespace` | 1 pass | 11 min with build, <=1 min test host |
| Portable plan selection | `tests/Antiphon.Tests` | `/*/Antiphon.Tests.Invariants/PlanCheckpointClassSelectionGuardTests/Plan_checkpoint_rows_select_declared_test_classes_or_are_retired` | 1 pass | 10 min with build, <=30 s test host |
| Native Windows rc DPAPI | `tests/Antiphon.Tests` | `/*/Antiphon.Tests.Scripts/CapabilityScriptTests/issue_does_not_print_the_token_and_dpapi_round_trips` | 1 pass in the Windows `antiphon` suite, platform-required by CARD-1811 | Run within the native qualification build |

## Performance budget

Apply the [performance standards](../../testing-and-build.md#performance-standards). No build or test is commissioned in Plan. Ordinary Code scope is the four direct red/green rows above, in two independently verified slice groups. Each slice has two separately committed checkpoints at a provisional 15 minutes per invocation, excluding separate admission and finalization. Target execution excludes broad guards and platform-independent reruns of the Windows DPAPI class. Review reads the diff and runs at most one new direct class. Qualification owns broader cases. If a selection, batch or run is expected or observed over 30 min, preserve its exact timings and send it for Debug under CARD-2125 before repeating it.

- **Measurement basis.** `tests/Shared/expected-duration-roster.json` records 5 s for `DelegationCapabilityApiTests`, 2 s for `CapabilityScriptTests`, and 1 s for `TestLaneCategoryGuardTests`. Those historical whole-class figures have no run ID, SHA, platform, load or percentiles. The [Nov 30 build investigation](../../investigations/2026-11-30-dev-loop-speed.md) records one 491 s cold desktop build at `14f6931eb` (4 cores / 8 threads, `maxcpucount=4`, no slot wait), and server receipt history of 507 s median, 784 s p90, n=105 builds. The reported independent slot-wait figures are 45 s median and 421 s p90. These are estimates for this workload, not measured p95s at the card SHA.
- **API phase estimates.** Per invocation allow 15 s for shared PostgreSQL startup/readiness if required, 5 s for initial seed preparation, 10 s for TestServer startup, 10 s for schema/migrations and snapshot preparation, 10 s total for per-test reset/clone, 10 s for test bodies (roughly <=2 s per case), and 5 s for cleanup. These are planning estimates. Reuse the shared PostgreSQL fixture and one `AntiphonWebAppFactory`/host for the selected class in each invocation. Retain `ResetAsync` and isolated schema/test rows, and reuse one fixture state snapshot per case. Do not add per-case web hosts or migrations. Record which setup occurred in each run.
- **CLI phase estimates.** Allow 12 s for test discovery/host startup, 5 s for test bodies (roughly <=1 s per case), and 3 s for temporary files and teardown. This row uses one in-process class selection, a recording transport and scoped fixture paths. It starts no CLI children or database containers. The Windows case uses the real platform DPAPI protect/unprotect calls. For both projects report actual uncovered time as remainder, with unavailable phases marked unknown.
- **Timeouts and admission.** The 30 min row and 10 min slot cap are provisional CARD-2125 ceilings, with the execution ceiling about 2x the 15 min expected invocation including its isolated build. Target per-case body budgets of 4 s API and 2 s CLI are diagnostic estimates, not wall-time assertions or new timeouts. Keep existing cancellation for in-process calls and existing bounded CLI HTTP transport (2 min per request). Separate restore/build, slot wait, discovery, fixture phases, body, teardown and finalization. Time local HTTP, data access, filesystem and DPAPI independently without credential payloads. Set any new test/call timeout and final row timeout to about 2x measured p95 and record the reason and card for exceptions. Report slot exit 4 as not run.
- **Refinement.** TestDesign should first use comparable SHA-bound receipts, separately for Windows and portable work and with host/load/sample count. Under CARD-2125 retain the ordinary red and green samples, and use the next qualification evidence for additional samples (up to five comparable receipts per lane before revisiting the budget). With too few observations retain provisional limits, record missing phases and the observed sample range, and avoid repeats of the Code rows solely for timing. Record actual run/test/method IDs, source SHA, host/platform/load, category, per-test and phase timings, slot wait and exact group membership beside the ignored `.antiphon/c2125-checkpoints/` TRX and row receipts. Keep prior outcomes and costs.
- **Dependencies.** The portable server HTTP Integration class selects the `Antiphon.Server` downstream `Antiphon.Tests` graph. The CLI Integration class selects `Antiphon.Nightly` (command) and `Antiphon.Scripts` (wiring) in that same build graph. The fixture cleanup guard lives in the server-free `Antiphon.Tests.Invariants` project and needs no DB. Record direct project references and transitive graph with the build evidence. Messaging, runner binaries, pty, git operations and frontend behavior have no changed implementation here. End-to-end API snapshots and other affected callers run at qualification.

## Compatibility, recovery and activation

The operator uses `scripts\antiphon.cmd capability issue --name <name> --roots <checkout>` from the updated checkout, with the existing API base and an owner-only copy of the current server's operator-token file. `ANTIPHON_OPERATOR_TOKEN_FILE` supplies a path override. Default Windows location is `%LOCALAPPDATA%\Antiphon\operator-token`. The existing Unix default is `$XDG_DATA_HOME/antiphon/operator-token` (otherwise `~/.local/share/antiphon/operator-token`) for commands supported on Unix. `ANTIPHON_CAPABILITY_STORE` still selects the DPAPI store, defaulting on Windows to `%LOCALAPPDATA%\Antiphon\capabilities`. The operator command writes `<name>.dpapi` under the same Windows user as before. Issue/rotate remain Windows-only. `capability list` and name resolution keep their read behavior. The documented `capability.ps1` workflow is delivered by its existing CLI successor. Update the active docs with that mapping. A historical wrapper or older CLI lacking the operator header will get a refusal against the upgraded server. [Operator token custody](../../agent-credentials.md#operator-token-card-0653-card-0658)

Use fixed diagnostics such as `Operator credential file is missing or unreadable. Set ANTIPHON_OPERATOR_TOKEN_FILE to the owner-only file for this server.` and `Operator credential was refused. Verify ANTIPHON_API and refresh the operator credential file from the server.` Distinguish an HTTP problem from an unsuccessful local store write. For a lost response or store write failure, inspect capability metadata using the operator workflow and recover through an explicit operator rotation or revoke. Recovery of a stale local operator credential uses the existing secured copy procedure, without display, from the active server's configured token path into the operator account's local owner-only file. If the server credential itself is lost, the operator owns the documented server-token re-provisioning and distribution procedure. Test the new CLI with an isolated server and fixture credential before enabling the server change. Do not create or revoke a live grant as a Plan or Build check.

`delegate create --capability <name>` still opens the existing DPAPI file and presents the capability bearer to `/api/agent-tasks`. Preserve roots, optional board/project scope, caller kind and provider policies, reply routing and explicit CLI credential selection. Existing capability records and blobs continue through activation. The card adds no schema, token format, auth scheme, client UI, provider/runners change, other operator-route repairs, read-scope hardening, or session parking/wait behavior.

Restart designation **SERVER on activation**. Master publication requires no restart. Activate through the current rc server procedure, with the updated operator CLI available and correct owner-only credential present. Confirm the active `/api/version` SHA after activation. [Post-land server activation check](../../orchestration-loop.md#standing-operating-rules)

## Operator decisions and TestDesign handoff

- No operator decision is required to design the tests for D-1 through D-5. The operator owns activation sequencing and custody of the current credential copy.
- If an operator still has external automation invoking a historical `capability.ps1` or credential-less raw HTTP, it must adopt the supported command or existing operator-header contract before activation. Direct PowerShell filename compatibility would be a separate operator decision. The tracked checkout and current docs use the CLI successor.
- TestDesign should bind V-1 and V-3 as the two exact red witnesses, then bind V-2 and V-4 through V-6 to the two narrow green classes. Confirm factory setup/read-only guard placement, verify roster counts against the pinned class definitions, refine the timing budget, and preserve native Windows DPAPI evidence. Existing GitHub sign-in and BYOA gate behavior remains the upstream contract. This card's new direct API matrix is for requests admitted by those gates.

## Verification design

### Round three repair

The repair base is `bf63f6b984499359be40f9b9b9b22ee495cdfc5f`. CP-1 and CP-3 select the original red witnesses as green regressions at this repair tip. The original red results and round-two counts remain historical. The five new CP-2 methods supply the eight round-three portable red/green cases. CP-5 adds a real startup reuse case and a portable resolved-volume decision test. CP-1 through CP-6 may reuse one fresh, source-bound `bin-c2125-r3-verified/` build through separate slot-gated rows.

- A successful revoke response must identify the target and carry a plausible revocation timestamp. The active, future, past and before-creation cases refuse. The existing by-ID and staged by-name cases now receive a revoked response.
- Issue compares returned roots with the server-normalized form of the submitted absolute roots, then displays the submitted spelling. A different absolute root containing a generated canary fails before protection or publication.
- Issue and rotate accept only 64 lowercase hexadecimal bearer characters. A second rotation sharing the store and grant must wait until the first publishes. The overlap witness uses name and ID resolution against the same store.
- CP-5 verifies real first use, reuse, and Linux owner-private custody. In the Windows rc suite, `OperatorTokenFileTests.Windows_credential_reader_requires_a_fixed_local_volume` exercises the actual fixed-volume file and native preflight for a nonfixed drive. `CapabilityScriptTests.issue_does_not_print_the_token_and_dpapi_round_trips` remains required there. A native mapped share is outside the portable fixture. The macOS native obligation runs the first-use, concurrent publication and reuse cases on a macOS host.
- Native budgets are 30 minutes including a cold checkpoint build with a separate 10-minute slot wait. The OS witness declaration names the pinned commands. The server restart rehearsal and Windows DPAPI and handle checks remain native obligations.

### Revoke receipt follow-up

The repair for Review `e83adbab` starts at `40cbae7e0095996cc008be8e2533653738e6d941`. The POST receipt and a separate credential-free GET must each confirm the target ID and canonical name with a revocation timestamp at or after 2020-01-01 UTC and all known creation times. The GET confirmation also applies to already-revoked grants. Validate each timestamp against its response's HTTP Date, using the other response's Date if needed, with a five-minute tolerance. When both response dates are absent, require a timestamp before 2100-01-01 UTC. Either invalid response produces a nonzero exit with a suggestion to run `capability list`.

`CapabilityScriptTests.Revoke_requires_a_plausible_revocation_timestamp` and `CapabilityScriptTests.Revoke_confirmation_uses_persisted_state_with_clock_skew` exercise the staged command with separate POST and GET responses and wire-format HTTP Date headers. The green CP-2 follow-up explicitly selects all portable methods in the class. The native DPAPI case remains on Windows rc.

### Round two repair

Round-two base `6a15ffcc8578017eb8fec5e29d21071b94e550f8`. The original CP-1 and CP-3 red receipts retain their round-one meaning. Round two runs those two methods green and records its own fixture-only pre-fix failures separately.

- The CLI and server use `RunnerHttpCredentials.Read` for capability administration. The reader enforces a 4096-byte limit before trimming and verifies the opened handle's type, owner, permissions and link count. The server uses Linux no-replace rename for first use so concurrent readers see a single-link file at the published name.
- Issue binds the returned name to the submitted name and its ID to the created resource's Location. Rotate and revoke bind ID and canonical name to a credential-free metadata lookup. The CLI validates typed metadata before storing or printing. It preserves existing named DPAPI blobs and refuses a case-colliding destination. The delegate consumer opens only the exact filename.
- Round two's CLI witnesses are `Unsafe_operator_file_refuses_before_any_request`, `Untrusted_mutation_response_preserves_the_existing_blob`, and `Issue_refuses_a_mismatched_location_or_malformed_roots`. The real HTTP API witness is `Unsafe_operator_file_does_not_authorize_capability_administration`. They supplement V-1, V-2 and V-5 and R-5 and R-6.
- Native Windows ACL, link, DPAPI and startup rehearsal remain on the rc qualification path. The startup dependency is the server's operator-file provisioning and the CLI's shared reader. Activation requires the updated CLI and current owner-private file before the server restarts.

### Inspection

| Bodies read | Boundaries and coverage |
| --- | --- |
| `DelegationCapabilityEndpoints.MapDelegationCapabilityEndpoints`, `DelegationCapabilityService`, `OperatorCredential`, `OperatorTokenFile`, `ExceptionMiddleware` | Three writes through the real routed pipeline, read-existing credential, problem response, and EF capability/audit state (V-3–V-6, R-1–R-4). |
| `DelegationCapabilityApiTests`, `AntiphonWebAppFactory.ConfigureWebHost` and `ResetAsync`, nearby `C0747ExpireSeed` and `CardFilePolicyApiTests` | One in-process host, one cloned PostgreSQL schema, per-case cache reset, separately named fixture rows, and a refusing runner. Read the factory-owned token file only. Authenticate real seeded credentials where the test depends on their validity. |
| `BoardCommands.RunCapability`, `CapabilityCli.Run`, `OperatorApi.ReadToken`, `CapabilityScriptTests`, `RecordingOperatorHttp`, `BoardCommandRun`, `LoopbackHttpStub` | Staged command env/header/redirect wiring, recorded command behavior, gated native DPAPI readback and cleanup (V-1, V-2, R-5–R-8). |
| `AgentTaskService.AuthenticateAsync`, `AgentPinnedInstructionEndpointTests.SeedCapabilityTokenAsync`, existing `DelegationCapabilityTests` and `DelegateScriptCapabilityTests` | Real authentication entry point and the seed caller that needs a request-local operator header. Existing dispatch/board-scope integration and unchanged DPAPI consumer run at qualification. |

### Delivery inventory

There are zero new or changed asynchronous delivery paths. API administration returns synchronously after the database save. CLI issue/rotate return synchronously after the store write, with a native current-user reader checking the persisted blob by the capability name. Dispatch, queues, recipient sessions, and recovery workers retain their existing contracts. V-6 substitutes the real `AgentTaskService.AuthenticateAsync` using the same database for starting any dispatch. It proves token validity, scope as resolved by that service, and invalidation, with no claimed dispatch or recipient delivery.

### Proves it works now

Both direct classes remain Integration. The API runs on Linux or Windows. The staged CLI runs with a private work directory, loopback-only HTTP and a process limiter. The baseline tests use only generated credentials and never put an HTTP body, header value, or unredacted output in a failing assertion.

| ID | Behavior | Recipe and decisive observation |
| --- | --- | --- |
| V-1 | The operator file supplies the only mutation credential | `CapabilityScriptTests.Mutations_send_only_the_operator_file_credential` drives the staged command on Linux and Windows. Revoke by ID and name sends the trimmed fixture-file value in the sole Antiphon header. Name resolution and standalone list send no credentials. Remove the file before standalone list. Request header matching uses booleans and a fixed assertion. The portable pre-fix witness reaches POST and fails on the header. `issue_does_not_print_the_token_and_dpapi_round_trips` applies the same oracle to native issue and rotate. |
| V-2 | Missing credentials and transport/store failures refuse safely | `Missing_operator_file_refuses_before_lookup_or_mutation` runs portable revoke with missing, empty and locked files, and native issue/rotate with a missing file. Assert zero HTTP and a one-line recovery hint without the private path. `Credential_bearing_failures_omit_bearers` reaches the actual configured transport with a fixture-owned 307 destination, 403 body, malformed 2xx and failed name lookup. Assert no redirected request, no retry, safe output and only the initial fixture blob. The native DPAPI case makes the store path a regular file after a successful server response and verifies an explicit recovery hint with no second mutation. The in-process `error_paths_never_contain_the_token` case supplies the operator file and captures a transport exception. It requires one attempted POST with the operator header, fixed recovery guidance and no credential or file path in output. |
| V-3 | A valid capability cannot administer its own grant | `DelegationCapabilityApiTests.Capability_holder_cannot_rotate_itself_or_administer_grants` first resolves ownership through real `AuthenticateAsync`. Its first denial oracle expects 403 on self-rotation of an active ID before inspecting the response body. It then exercises all remaining POST and GET variants through the same client. The isolated database snapshot includes hash, all timestamps including `LastUsedAt`, and every capability event. |
| V-4 | Anonymous, same-board and other-board principals receive the same policy | `Anonymous_cannot_administer_grants` and both arguments of `Task_token_cannot_administer_grants` use the same HTTP oracle as V-3. Both task variants persist a real card and task and resolve the token to that task before sending it. Each covers issue with duplicate/fresh name, rotate and revoke for active/revoked/missing ID, and GET list and detail including missing detail. Assert the same six response fields with per-request correlation, 200 metadata on allowed reads, 404 on missing detail, and no database differences. |
| V-5 | The route guard precedes JSON binding and never provisions a credential | `Refusals_omit_bearer_material_and_do_not_bind_issue_body` checks 403 on a malformed body and wrong header, and on a valid issue with a capability bearer in the operator header. Authorized malformed input still returns 400. A fixture-owned Serilog sink checks the real exception warning and captured log fields. `Missing_operator_file_fails_closed_without_creating_a_credential` moves the factory file after startup, submits its former value, verifies the path remains absent and sees the fixed 403. Restore the original file in `finally`. |
| V-6 | Authorized administration preserves the public lifecycle | The four existing API methods issue with the factory credential on the request only, preserve Location, token shape, metadata, Attention severity and no server-side DPAPI writes. The lifecycle case rotates with both credentials present, authenticates the first and replacement bearers through the real service in separate DI scopes, rejects the old and revoked bearers, and repeats revoke with exactly one revoke event. Operator GET list and detail use the same metadata oracle as the non-operator matrix. |

### Guards the regression

- R-1. A request admitted by the upstream middleware cannot use a task or capability bearer to mint, rotate or revoke. V-3 and V-4 assert 403 first on each denied POST before checking its body.
- R-2. A denied request cannot disclose grant existence, state or submitted values. V-3 through V-5 pin the fixed ProblemDetails shape and compare the database snapshot before and after denial. The authorized malformed-body case proves the route and validation seam are reachable.
- R-3. Refusal cannot lazily create the operator file. The missing-file witness asserts filesystem state separately from 403.
- R-4. GET, revoke and Attention are metadata-only. V-4 and V-6 inspect raw bodies for key names, canaries and hashes. V-5 verifies the captured warning excludes submitted values.
- R-5. Mutation credentials come exclusively from the operator file. V-1 asserts a credential-free GET and exactly one application credential on POST while a fake task value and named blob are present.
- R-6. Failure during file read or transport must leave the origin, redirect target and recipient store in the expected state. V-2 checks zero requests for preflight failures, zero requests to a redirect target, and one request for each post-send failure.
- R-7. Successful issue and rotation leave a readable CurrentUser DPAPI blob. The original Windows method is still the only native DPAPI witness in this class. It opens both new blobs with `ProtectedData.Unprotect` and the existing consumer and checks that output excludes the raw value and operator file path. The successful CLI output still includes the DPAPI **destination** path per D-5.
- R-8. The token can be used once issued, survives only until its grant is rotated or revoked, and repeat revoke adds no event. V-6 authenticates each asserted bearer in a separate real service scope.

### Guard inventory

| Guard | Plan ref and assertion boundary | Control |
| --- | --- | --- |
| G-1 | D-1, issue POST requires the operator | PC-1 |
| G-2 | D-1, rotate POST requires the operator | PC-2 |
| G-3 | D-1, revoke POST requires the operator | PC-3 |
| G-4 | D-2, read-existing path fails closed without provisioning | PC-4 |
| G-5 | D-2/D-3, valid non-operator credentials still fail the operator comparison | PC-5 |
| G-6 | D-2/D-3, authorized check executes before JSON binding | PC-6 |
| G-7 | D-3, generic refusal omits looked-up state and raw submitted values | PC-7 |
| G-8 | D-3, request diagnostics omit raw credentials | PC-8 |
| G-9 | D-1/D-3, public metadata omits the bearer hash and token | PC-9 |
| G-10 | D-4, mutation reads the supplied file and sends only its operator value | PC-10 |
| G-11 | D-4, lookups and list are credential-free | PC-11 |
| G-12 | D-4, unreadable operator file stops the mutation before lookup | PC-12 |
| G-13 | D-5, credential-bearing HTTP transport refuses redirects | PC-13 |
| G-14 | D-5, failure diagnostics omit the remote payload and private operator path | PC-14 |
| G-15 | D-4, Windows store protects the bearer under CurrentUser | PC-15 |
| G-16 | D-5, a successful mutation with failed local store writes is not retried | PC-16 |
| G-17 | D-1/D-3 lifecycle, rotation replaces the hash and invalidates the first bearer | PC-17 |
| G-18 | D-1/D-3 lifecycle, revocation invalidates the current bearer | PC-18 |
| G-19 | D-1/D-3 lifecycle, repeated revoke does not duplicate the audit event | PC-19 |
| G-20 | D-2, refusal does not authenticate or stamp the capability's use time | PC-20 |
| G-21 | D-5, transport exceptions cannot emit raw diagnostic values | PC-21 |
| G-22 | D-5, malformed success data enters safe recovery instead of reporting success | PC-22 |
| G-23 | D-4/D-5, successful Windows output omits the issued bearer | PC-23 |

`CapabilityScriptTests` keeps its original owner and both platforms. The new staged command cases need the real CLI entry point to check environment and redirect handling without changing the test host's environment. They start at most ten short CLI children on Linux and fifteen on Windows across the class, sequentially under its process limiter. Existing recording-transport cases remain in process.

### Positive controls

Each row names the exact test method. All controls are designed for a separately authorized post-land runner, which binds the production statements after Code and runs each control break/red/restore/green with a method-scoped filter. TestDesign, Code and Review run ordinary checks for this card under the no-mutants brief.

| PC | Compiling defect, exact witness, and expected red |
| --- | --- |
| PC-1 | Omit only the issue route's required marker. `DelegationCapabilityApiTests.Anonymous_cannot_administer_grants` reaches issue and reports 409 versus 403 for the duplicate name. |
| PC-2 | Omit only rotate's marker. `DelegationCapabilityApiTests.Capability_holder_cannot_rotate_itself_or_administer_grants` reports 200 versus 403 on self-rotation. |
| PC-3 | Omit only revoke's marker. `DelegationCapabilityApiTests.Anonymous_cannot_administer_grants` reports 200 versus 403 for active revoke. |
| PC-4 | Use the existing read-or-create credential verification in administration. `DelegationCapabilityApiTests.Missing_operator_file_fails_closed_without_creating_a_credential` reports that the credential file exists. |
| PC-5 | Admit a nonempty value as a match in the operator-header check, keeping missing headers denied. `DelegationCapabilityApiTests.Refusals_omit_bearer_material_and_do_not_bind_issue_body` reports 400 versus 403 for the malformed issue. |
| PC-6 | Move only the issue guard to an endpoint filter after binding. `DelegationCapabilityApiTests.Refusals_omit_bearer_material_and_do_not_bind_issue_body` reports 400 versus 403. |
| PC-7 | Add the submitted operator header to an otherwise identical refusal detail. `DelegationCapabilityApiTests.Refusals_omit_bearer_material_and_do_not_bind_issue_body` fails `credential or fixture canary leaked`. |
| PC-8 | Add the incorrect operator header as a structured warning property in the refusal branch. `DelegationCapabilityApiTests.Refusals_omit_bearer_material_and_do_not_bind_issue_body` fails `credential or fixture canary leaked` on the captured log. |
| PC-9 | Add the persisted token hash to GET metadata, preserving successful status and other fields. `DelegationCapabilityApiTests.get_list_and_detail_keep_canary_and_hash_out_of_the_json` fails its raw-body containment check. |
| PC-10 | Send an empty header collection on POST after the operator file is read. `CapabilityScriptTests.Mutations_send_only_the_operator_file_credential` fails `POST must send only the credential read from the operator file`. |
| PC-11 | Pass mutation headers through the name lookup GET. `CapabilityScriptTests.Mutations_send_only_the_operator_file_credential` fails `metadata requests must be credential-free`. |
| PC-12 | Resolve mutation names over HTTP before reading the file. `CapabilityScriptTests.Missing_operator_file_refuses_before_lookup_or_mutation` fails the zero-request assertion. |
| PC-13 | Enable redirect following on the production capability HTTP transport. `CapabilityScriptTests.Credential_bearing_failures_omit_bearers` sees a request at the fixture redirect target. |
| PC-14 | Pass the 403 remote problem detail through to stderr. `CapabilityScriptTests.Credential_bearing_failures_omit_bearers` fails the safe-output containment assertion. |
| PC-15 | Write UTF-8 bearer bytes instead of sealed bytes to the DPAPI destination. Native Windows `CapabilityScriptTests.issue_does_not_print_the_token_and_dpapi_round_trips` fails its plaintext blob assertion. |
| PC-16 | Replay issue once before returning the local store error. Native Windows `CapabilityScriptTests.issue_does_not_print_the_token_and_dpapi_round_trips` sees a second POST on the store-failure path. |
| PC-17 | Keep the old hash on rotation but still return the new bearer. `DelegationCapabilityApiTests.issue_and_rotate_http_include_token_revoke_and_gets_do_not` is red when authenticating the new bearer with the service. |
| PC-18 | Remove the revoked-row check from the capability authentication arm. `DelegationCapabilityApiTests.issue_and_rotate_http_include_token_revoke_and_gets_do_not` reports that authenticating the revoked bearer did not throw `ForbiddenException`. |
| PC-19 | Persist a second revoke event for an already revoked row. `DelegationCapabilityApiTests.issue_and_rotate_http_include_token_revoke_and_gets_do_not` reports two revoke events versus one. |
| PC-20 | Resolve the capability bearer through the real auth service before returning 403. `DelegationCapabilityApiTests.Capability_holder_cannot_rotate_itself_or_administer_grants` fails its unchanged credential snapshot on `LastUsedAt`. |
| PC-21 | Echo the transport exception message on stderr after catching it. The bound exception-canary case in `CapabilityScriptTests.error_paths_never_contain_the_token` requires red at the output containment assertion. |
| PC-22 | Treat the malformed 2xx response as successful. `CapabilityScriptTests.Credential_bearing_failures_omit_bearers` reports exit 0 versus 1 on that response. |
| PC-23 | Print the issued bearer after storing the encrypted blob. Native Windows `CapabilityScriptTests.issue_does_not_print_the_token_and_dpapi_round_trips` fails the safe-output containment assertion. |

Guards=23, mapped=23, missing=0, duplicate PC maps=0. All 23 controls are specified. Post-land execution is outside the current no-mutants authorization.

### Out of scope

- GitHub sign-in and BYOA gate changes, scoped dispatch delivery, production credentials and live mutation calls. Existing upstream and dispatch tests own those unchanged paths.
- Additional Windows-only tests or policy exclusions. The existing CARD-1811 runtime gate and `rc` Linux exclusion cover the one native method. The `antiphon` suite on native Windows runs that exact method under the `dpapi-protected-data` row.
- E2E snapshots, migration and broad service suites. See the existing impacted-class inventory. Neither public DTO shape nor route texts change.

### Existing tests affected

`CapabilityScriptTests`, `DelegationCapabilityApiTests` and shared test fixture `LoopbackHttpStub` changed in TestDesign. Code also updates only the seed helper in `AgentPinnedInstructionEndpointTests`. Qualification selections include `DelegateScriptCapabilityTests`, `DelegationCapabilityContractTests`, `DelegationCapabilityTests`, `ContractSnapshotTests`, `TestLaneCategoryGuardTests`, `TestFixtureCleanupGuardTests` `ProcessSpawnLimitTests`, and `PlanCheckpointClassSelectionGuardTests` including its C2082 method. Existing loopback fixture consumers are `RunnerRestartOsTests`, `NightlyReportTests`, `NightlyHealthTests` and `AntiphonCliLauncherTests`. No migration, new public DTO/route, operation label, remote script function or statement budget change.

### Code handoff

1. Preserve the published witness-only commit as pre-fix provenance. Apply S1 and S2 in the order above. Add the planned explicit operator path input to the CLI and make the existing in-process `CapabilityScriptTests.Run` helper supply a fixture file for supported mutations. Update `error_paths_never_contain_the_token` to assert the new safe diagnostics, including the existing tokenless response. Inject a recording transport exception with canaries and assert refusal and no output echo. Keep the list and unsupported-platform cases independent of the file.
2. Wire only the capability CLI's transport to disable redirects. Preserve the established successful DPAPI destination output and test current-user custody on the existing native Windows qualification row. Confirm the test carries no real credential or shared production setting.
3. Add the post-routing operator guard for the three POSTs after the existing global gates and before audit/body binding. The API witnesses and fixture already use request-local operator headers for authorized writes. Update the pinned-instruction seed and the specified CLI/API docs.
4. Run CP-1 before the CLI fix and CP-3 before the server fix. Run CP-2 and CP-4 after their respective fixes. Bind each row to the current committed HEAD. Use the single-row launcher when the plan launcher fails with current-assignment HTTP 422. Keep every fresh TRX and unedited checkpoint trailer under the ignored evidence root. Run no PC cycles in Code. On activation the updated CLI and current operator file must be present before the SERVER change.

### Baseline evidence and timing

The server2 Linux baseline row ran the two changed classes and two repository invariant classes from one isolated build. It used test PostgreSQL and the staged CLI with fixture-only credentials. The expected failures establish the pre-fix boundary. They do not qualify Code's green rows.

| Selection | Passed | Expected failed | Skipped |
| --- | ---: | ---: | ---: |
| `CapabilityScriptTests` | 7 | 3 | 1, native DPAPI |
| `DelegationCapabilityApiTests` | 4 | 6 | 0 |
| `TestLaneCategoryGuardTests` | 2 | 0 | 0 |
| `PlanCheckpointClassSelectionGuardTests` | 6, including C2082 | 0 | 0 |

- The CLI POST witness failed at `POST must send only the credential read from the operator file` (expected true, actual false). The two sibling failures were a request arriving at the fixture redirect target and requests sent with the local operator file absent.
- The API self-rotation witness failed at `response.StatusCode should be HttpStatusCode.Forbidden but was HttpStatusCode.OK`. The same 200-for-403 failure occurred for anonymous, same-board task and other-board task callers. Missing operator file produced 201 instead of 403. Malformed issue without a correct operator credential produced 400 instead of 403.
- The Linux row started on Debian 12 with a reported 24 cores, load average 16.95 / 22.88 / 27.07, and a six-node slot with no wait. Wall time was 15m 53s, including MSBuild's 10m 16s and TUnit's 2m 14s. The remaining 3m 23s includes preflight, discovery outside the TUnit summary, and receipt work. The CLI launcher separately built the checkpoint tool in 41s on first use. The warm-image PostgreSQL bootstrap reported 4.011s for the cache image path. Per-case phases, test IDs and exact outcomes are in the phase journals and TRX alongside the receipt. Direct dependencies are `Antiphon.Server`, `Antiphon.Nightly` and the staged `Antiphon.Scripts` CLI. The build log records the transitive graph, including server, persistence, runner contracts, and the staged invariant and test helpers.
- One cold Linux sample with four classes establishes the build cost, not per-platform p95 or post-fix body cost. The provisional per-row estimate is 15 minutes including its isolated build, with a 30-minute row allowance. The two Code slices are each two separate invocations. This retains comparable evidence for the next qualification and leaves the native Windows body/DPAPI timing open. Record up to five comparable receipts per lane, including Windows rc. Use the signed-off row phases when available to revisit the budget.

```text
CHECKPOINT TD-2125 commit=cd1b3eb1884a1a6dea1a651ee6a0c2086e4bd0e6 build=ok filter=/*/*/(CapabilityScriptTests*)|(DelegationCapabilityApiTests*)|(TestLaneCategoryGuardTests*)|(PlanCheckpointClassSelectionGuardTests*)/* executed=28 passed=19 failed=9 skipped=1 trx=/work/worktrees/ws-03-d6/.antiphon/c2125-checkpoints/baseline/TD-2125-20261206-093045-28a5/run.trx slot=granted waited=0s dirty=0 source=cd1b3eb1884a1a6dea1a651ee6a0c2086e4bd0e6 sourceState=clean buildSource=verified sourceMode=head
```

The follow-up four-case run verified the Serilog sink against actual authorized lifecycle logs. The log-capture case passed. The three expected reds reproduced the missing operator header, self-rotation 200 and malformed-body 400. Wall time was 12m 46s with 7m 55s of build and 54s in the TUnit summary. This narrower selection is a separate sample and establishes log reachability on the revised fixture.

```text
CHECKPOINT TD-2125-log-sink commit=497fbfed33eb8f20e5233cae5272bf11ecc54faf build=ok filter=/*/*/(CapabilityScriptTests*)|(DelegationCapabilityApiTests*)/(Mutations_send_only_the_operator_file_credential*)|(Capability_holder_cannot_rotate_itself_or_administer_grants*)|(attention_issue_info_revoke_warning_without_secret*)|(Refusals_omit_bearer_material_and_do_not_bind_issue_body*) executed=4 passed=1 failed=3 skipped=0 trx=/work/worktrees/ws-03-d6/.antiphon/c2125-checkpoints/log-sink/TD-2125-log-sink-20261206-094713-8131/run.trx slot=granted waited=0s dirty=0 source=497fbfed33eb8f20e5233cae5272bf11ecc54faf sourceState=clean buildSource=verified sourceMode=head
```

The separate server-free fixture cleanup row passed its one case in 64 seconds wall time.

```text
CHECKPOINT TD-2125-fixture-cleanup commit=497fbfed33eb8f20e5233cae5272bf11ecc54faf build=ok filter=/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/Git_fixtures_use_read_only_safe_directory_cleanup executed=1 passed=1 failed=0 skipped=0 trx=/work/worktrees/ws-03-d6/.antiphon/c2125-checkpoints/fixture-cleanup/TD-2125-fixture-cleanup-20261206-100004-6f83/run.trx slot=granted waited=0s dirty=0 source=497fbfed33eb8f20e5233cae5272bf11ecc54faf sourceState=clean buildSource=verified sourceMode=head
```

The class-cost owner command `refresh-nightly-class-costs` recorded the pre-fix Linux TRX as `otherSample` for the two capability classes and lane classification. It measured 1.1s for the CLI class and 10.3s for the API class as sums of TRX case durations. The CLI sample includes the recorded skip. Both samples contain expected reds and stop at their first failing assertions. The Windows cost entries and the exported expected-duration roster retain their prior values pending native green evidence.

### Cost

- **Ordinary Code V/R floor.** Allow 15 minutes each for CP-1 exact CLI red, CP-2 portable CLI roster, CP-3 exact API red and CP-4 full API roster. Total 60m including builds. Default full manifest execution allowance is `max(30, 2 * 60 + 10) = 130` minutes. Each row is limited to 30 minutes through the single-row launcher or an explicit row timeout.
- **Estimated post-land PC floor with separate authorization.** 20 portable controls and 3 native Windows controls. At an initial 5m each for a method-scoped warm build and red/restore/green pair, budget 115m, plus 10m for setup and evidence, in batches of at most four controls. A combined planning floor for ordinary checks and post-land PCs is 185m. There is no measured PC time on the no-mutants brief.
- **Build reuse.** The baseline selected both direct classes and both same-project invariant classes with one build. Three avoided cold builds equate to about 31 minutes at the observed 10m 16s compiler time. The fixtures use one test host and schema per API invocation, cache reset per case, and no real dispatch or external runner. Windows DPAPI coverage shares the native rc build.
