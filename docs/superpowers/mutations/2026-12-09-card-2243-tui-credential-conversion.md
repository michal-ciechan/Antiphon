# CARD-2243 TUI credential conversion controls

Each control has one pending variant. The [verification design](../plans/2026-12-08-card-2243-agent-tui-secret-conversion-plan.md#positive-controls) specifies its defect, prerequisites, and expected red assertion. Run each control in the commissioned SourceLanding snapshot with a method filter from this table. The method-level witnesses below are the Code bindings. The execution pack requires exact landed preimages, mutation payloads, and phase identities under the [mechanical contract](../../mechanical-pc-contract.md).

PC-37 through PC-40 require private log and artifact custody during binding and execution. Check-only and artifact oracles should report the fixed violation code without exposing planted fixture material.

| Witness | Exact method filter |
| --- | --- |
| Parity | `/*/*/AgentTuiSecretMigratorTests/conversion_preserves_the_resolved_environment_and_creates_an_immutable_revision` |
| Startup | `/*/*/AgentTuiSecretMigratorTests/startup_converts_with_import_disabled_and_reports_pending_legacy_profiles` |
| Mixed scopes | `/*/*/ApiKeyEnvResolverTests/qualified_and_ordinary_tokens_keep_distinct_values_and_redaction_inputs` |
| Global only | `/*/*/ApiKeyEnvResolverTests/qualified_token_with_only_a_project_row_fails_safely` |
| Project precedence | `/*/*/ApiKeyEnvResolverTests/a_project_key_wins_over_a_global_key_of_the_same_name` |
| Argv | `/*/*/ApiKeyEnvResolverTests/a_placeholder_in_a_launch_ARGUMENT_is_refused_rather_than_resolved` |
| Malformed | `/*/*/ApiKeyEnvResolverTests/a_malformed_placeholder_names_the_variable_it_was_typed_into` |
| Collision | `/*/*/AgentTuiSecretMigrationPolicyTests/A_global_name_collision_refuses_the_entire_profile_without_writes` |
| Refusals | `/*/*/AgentTuiSecretMigrationPolicyTests/invalid_legacy_profiles_are_refused_without_writes` |
| Spelling and replay | `/*/*/AgentTuiSecretMigrationPolicyTests/conversion_preserves_spelling_and_does_not_reconvert_a_stale_candidate` |

| Variant | Guard | Witness | Invariant | Eligibility |
| --- | --- | --- | --- | --- |
| PC-1 | G-1 | Startup | D-1, startup conversion runs with import disabled | Pending binding |
| PC-2 | G-2 | Startup | D-1, conversion does not turn on definition import | Pending binding |
| PC-3 | G-3 | Startup | D-1, managed active revision alone counts as pending | Pending binding |
| PC-4 | G-4 | Startup | D-1, stored legacy row alone counts as pending | Pending binding |
| PC-5 | G-5 | Startup | D-1, a profile matching both predicates counts once | Pending binding |
| PC-6 | G-6 | Startup | D-1, pending count tracks committed repair and later writes | Pending binding |
| PC-7 | G-7 | Parity | D-2, migration emits a global-only reference | Pending binding |
| PC-8 | G-8 | Parity | D-2, generated names are stable per legacy secret row | Pending binding |
| PC-9 | G-9 | Mixed scopes | D-2, ordinary and qualified occurrences retain independent lookup identities | Pending binding |
| PC-10 | G-10 | Global only | D-2, a project-only row cannot satisfy a global reference | Pending binding |
| PC-11 | G-11 | Project precedence | D-2, ordinary references keep project-first precedence | Pending binding |
| PC-12 | G-12 | Parity | D-2, a later explicit env override survives final substitution | Pending binding |
| PC-13 | G-13 | Mixed scopes | D-2, substitution supplies every used value for redaction | Pending binding |
| PC-14 | G-14 | Argv | D-2, argv refuses placeholder markers before substitution | Pending binding |
| PC-15 | G-15 | Argv | D-2, final launch env refuses unresolved qualified markers | Pending binding |
| PC-16 | G-16 | Malformed | D-2, malformed marker diagnostics contain safe fields | Pending binding |
| PC-17 | G-17 | Collision | D-2/D-3, a generated-name global collision refuses without replacement | Pending binding |
| PC-18 | G-18 | Refusals | D-3, missing stored row refuses the whole profile | Pending binding |
| PC-19 | G-19 | Refusals | D-3, extra stored row refuses the whole profile | Pending binding |
| PC-20 | G-20 | Refusals | D-3, ambiguous matches refuse the whole profile | Pending binding |
| PC-21 | G-21 | Refusals | D-3, invalid persisted environment shape refuses the whole profile | Pending binding |
| PC-22 | G-22 | Refusals | D-3, invalid persisted declaration shape refuses the whole profile | Pending binding |
| PC-23 | G-23 | Refusals | D-3, ordinary env with a key marker refuses the whole profile | Pending binding |
| PC-24 | G-24 | Refusals | D-3, managed plaintext with a key marker refuses the whole profile | Pending binding |
| PC-25 | G-25 | Refusals | D-3, unreadable protected value refuses without replacing it | Pending binding |
| PC-26 | G-26 | Refusals | D-3, empty managed plaintext refuses the whole profile | Pending binding |
| PC-27 | G-27 | Refusals | D-3, oversized managed plaintext refuses the whole profile | Pending binding |
| PC-28 | G-28 | Refusals | D-3, managed value expansion into argv prevents conversion | Pending binding |
| PC-29 | G-29 | Spelling and replay | D-3, a compatible declared/stored match retains stored env spelling | Pending binding |
| PC-30 | G-30 | Parity | D-3, protect under the new API-key ID and purpose | Pending binding |
| PC-31 | G-31 | Collision | D-3, the write transaction is serializable | Pending binding |
| PC-32 | G-32 | Parity | D-3, abort after flush leaves no committed conversion writes | Pending binding |
| PC-33 | G-33 | Parity | D-3, the failed attempt discards tracked work after rollback | Pending binding |
| PC-34 | G-34 | Parity | D-3, append an immutable successor and advance the pointer | Pending binding |
| PC-35 | G-35 | Parity | D-3, remove the validated converted legacy rows | Pending binding |
| PC-36 | G-36 | Spelling and replay | D-3, a stale candidate or replay leaves completed state alone | Pending binding |
| PC-37 | G-37 | Startup | D-1/D-3, refusal diagnostics carry fixed safe fields | Higher tier required |
| PC-38 | G-38 | `/*/*/ApiKeyEnvResolverTests/a_decrypt_failure_is_a_503_naming_the_key_and_not_the_ciphertext` | D-1/D-3, a propagated exception cannot expose fixture payloads | Higher tier required |
| PC-39 | G-39 | Startup | D-1, the public scrape emits no credential material | Higher tier required |
| PC-40 | G-40 | Startup | Evidence acceptance, leak detection rejects output and receipt surfaces | Higher tier required |
| PC-41 | G-41 | Parity | D-3, the persistence boundary is a single save | Pending binding |
