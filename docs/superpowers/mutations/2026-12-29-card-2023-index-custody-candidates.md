# CARD-2023 unbound positive controls

Original Code and landing owner: 40d8ebbc-ad67-4054-86c3-8ba032b7ae1f.
Bind to the reviewed landed source for caller-commissioned SourceLanding Mutation.
Each method runs from tests/Antiphon.Server.LandPublication.Tests.

| PC | Temporary defect | Method filter | Expected failure |
|---|---|---|---|
| PC-1 | Bypass stopping the recorded tree during startup recovery. | `/*/*/LandIndexCustodyTests/Restart_joins_the_interrupted_driver_tree` | The owned driver or its leaf remains alive. |
| PC-2a | Leave descendants alive on caller cancellation. | `/*/*/LandIndexCustodyTests/Stop_joins_the_recorded_build_tree` | The cancel argument finds a live owned process after the stop. |
| PC-2b | Leave descendants alive when the generator deadline expires. | `/*/*/LandIndexCustodyTests/Stop_joins_the_recorded_build_tree` | The timeout argument finds a live owned process after the stop. |
| PC-3 | Omit the private lease for index children. | `/*/*/LandIndexCustodyTests/Probe_build_and_driver_share_a_private_lease` | The Linux payload cannot see its owned TMPDIR. |
| PC-4 | Trust the PID despite the mismatched start token. Only signal the fixture-owned witness. | `/*/*/LandIndexCustodyTests/Restart_spares_a_reused_pid` | Recovery stops the unrelated witness process. |
| PC-5a | Let Roslyn use shared compilation for the index build. | `/*/*/LandIndexCustodyTests/Probe_build_and_driver_share_a_private_lease` | The build payload reports shared compilation enabled. |
| PC-5b | Enable MSBuild node reuse for the index build. | `/*/*/LandIndexCustodyTests/Probe_build_and_driver_share_a_private_lease` | The build payload reports node reuse enabled. |
| PC-5c | Set the SDK build-server preference to enabled for the index driver. | `/*/*/LandIndexCustodyTests/Probe_build_and_driver_share_a_private_lease` | The driver reports the wrong build-server preference. |
| PC-5d | Remove the SDK build-server opt-out from the index probe. | `/*/*/LandIndexCustodyTests/Probe_build_and_driver_share_a_private_lease` | The probe reports the missing opt-out. |
| PC-6 | Let Roslyn share its compiler for the ordinary verifier only. | `/*/*/LandIndexCustodyTests/Verifier_build_uses_the_same_private_sdk_policy` | The ordinary verification payload reports shared compilation enabled. |

Run these controls on Linux and keep fresh TRX for each temporary defect and its restored method. For SDK setting controls, change the environment seen by the selected payload so an inherited setting cannot mask the defect. The payload substitutes the SDK command, so these controls start no real shared servers.
