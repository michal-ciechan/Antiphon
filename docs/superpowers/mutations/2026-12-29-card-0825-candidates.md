# CARD-0825 unbound positive controls

Original Code and landing owner `525381e9-77be-4766-bf2e-dec4741633ef`.
All controls await caller-commissioned SourceLanding Mutation at the landed SHA.

| PC | Temporary defect | Test project | Method filter | Expected assertion failure |
|---|---|---|---|---|
| PC-1 | Remove the `RemoveProductionSettings(psi.Environment)` call in `ProcessDriver.RunAsync`. | `tests/Antiphon.Tests.Checkpoints` | `/*/*/ProcessDriverTests/C0825_checkpoint_children_strip_inherited_runner_configuration` | The build start contains the inherited production keys. |
| PC-2 | Remove the `RemoveProductionSettings(start.Environment)` call in `BuildSlotProcesses.StartInfo`. | `tests/Antiphon.Tests.Scripts` | `/*/*/BuildSlotScriptTests/C0825_wrapped_child_strips_inherited_runner_configuration` | The launched command reports inherited production keys. |
| PC-3 | Remove the explicit API origin and operator token-file entries from the qualification controller's `BuildSlotOptions.Environment`. | `tests/Antiphon.Tests.Release` | `/*/*/QualificationSupervisorTests/Launch_runs_build_slot_then_nightly_run_and_exits_with_its_code` | The qualification controller's launch environment lacks its reporting endpoint. |

Run each exact method on baseline, on the compiling defect, and after restoring
the source. Use fresh TRX and require one execution in each phase. The guard must
reach its inherited-key assertion during the red phase and pass after restoration.
