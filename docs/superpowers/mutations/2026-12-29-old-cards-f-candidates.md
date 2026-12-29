# CARD-1973, CARD-1952 and CARD-1966 Mutation candidates

Original Code task and landing owner `ea8754a6`. Bind these candidates to the actual landed source and use the external evidence root issued by SourceLanding. Each variant awaits a compiling mutation, the intended assertion failure with nonzero execution, restoration and a fresh green result. [Verification plan](../plans/2026-12-29-old-cards-f-repairs.md)

| Control | Separate variant | Witness |
|---|---|---|
| PC-1a | Treat the operand `--` of a standalone short option as the terminator | `/*/*/PostgresJitPolicyTests/option_argument_that_looks_like_a_terminator_keeps_startup_working` with the `-d` arm red |
| PC-1b | Miss the argument-taking switch at the end of a short cluster | The same method with the `-ed` arm red |
| PC-1c | Reject the long-option introducer within a short switch cluster | The same method with the `-e-application_name=label` arm red |
| PC-2 | Rewrite a string containing an unknown short switch | `/*/*/PostgresJitPolicyTestsSetup/suppress_leaves_unrecognized_switches_unchanged` |
| PC-3a | Skip the wrapper's saved-settings preflight | `/*/*/Server2RollingDriverTests/Invalid_temp_settings_refuse_before_drain_and_cache_seed` |
| PC-3b | Move preflight after retirement clear | The same method with a retired-slot arm red |
| PC-3c | Move preflight after the deployment hold | The same method with an ordinary-slot arm red |
| PC-3d | Let the successful settings-only host case reach rollout | `/*/*/RemoteScriptContractTests/C1952_Temp_settings_preflight_uses_saved_readers_without_deploying` |
| PC-3e | Remove the preflight from the live bridge's case roster | `/*/*/C590BridgeTests/A_live_case_without_the_stub_runs_the_bridge` with the settings case red |
| PC-4a | Count Critical parked messages using the body page | `/*/*/AttentionServiceTests/Parked_census_includes_channel_replies_beyond_the_loaded_page` |
| PC-4b | Count a channel-bound abandoned rules row as Critical | The same method and its Error control |
| PC-5a | Drop the server's Critical subtotal in the home count | `attentionVisuals.test.ts` test `counts parked critical rows once across loaded and undisplayed rows` |
| PC-5b | Drop the server's Critical subtotal in the panel counts | The same Vitest case and its `now` and `broken` badge assertions |
