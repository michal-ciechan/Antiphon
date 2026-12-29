# CARD-2872 unbound release image controls

Code owner `3d83f522-b116-4cbf-b5c0-030c896d1bf5`. Use `tests/Antiphon.Tests.Release`
on the caller's bound SourceLanding snapshot. Record an assertion failure for
each change, restore it and run the same method green. Keep both TRX files.

| Control | Temporary change | Method filter | Expected red |
|---|---|---|---|
| PC-1 | Skip image admission for Impact. | `/*/*/ReleaseImageProofTests/Refuses_before_start_and_preserves_previous_run` | The malformed Impact row reaches selection. |
| PC-2 | Use the checkout as the Docker working directory. | `/*/*/ReleaseImageProofTests/Builds_only_archived_inputs_and_checks_both_apphosts_in_one_disconnected_container` | The stand-in sees dirty bytes and checkout files. |
| PC-3 | Drop the network restriction. | `/*/*/ReleaseImageProofTests/Builds_only_archived_inputs_and_checks_both_apphosts_in_one_disconnected_container` | The container lacks network isolation. |
| PC-4 | Omit the digest comparison. | `/*/*/ReleaseImageProofTests/Rejects_tampering_and_incomplete_resealed_evidence` | Changed size reaches selection. |
| PC-5 | Compare only the input keys. | `/*/*/ReleaseImageProofTests/Reuses_a_different_pin_only_for_an_identical_build_tree` | A changed shared source reaches selection. |
| PC-6 | Require the built SHA to equal the pin. | `/*/*/ReleaseImageProofTests/Reuses_a_different_pin_only_for_an_identical_build_tree` | A docs-only pin fails to reach selection. |
| PC-7 | Ignore a failed tag removal. | `/*/*/ReleaseImageProofTests/Failed_proof_removes_only_its_tags_and_cannot_launch` | The cleanup case returns success. |
| PC-8 | Skip the Codex pin comparison in the probe. | `/*/*/ReleaseImageProofTests/Failed_proof_removes_only_its_tags_and_cannot_launch` | The wrong version returns success. |
