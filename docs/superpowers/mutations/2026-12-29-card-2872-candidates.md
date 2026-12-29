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
| PC-9 | Omit unlisted root inputs from the runner context. | `/*/*/ReleaseImageProofTests/Runner_copies_unlisted_inputs_and_refuses_changed_bytes` | The NuGet.config, Directory.Packages.props and .globalconfig cases admit changed inputs. |
| PC-10 | Always apply the root ignore file to the server. | `/*/*/ReleaseImageProofTests/Each_archive_follows_its_pinned_copy_and_ignore_rules` | The server loses new/extra.cfg. |
| PC-11 | Omit --pull on a build. | `/*/*/ReleaseImageProofTests/Pulls_and_records_resolved_bases_for_each_target` | A build lacks the pull flag. |
| PC-12 | Keep the first build's bases for every target. | `/*/*/ReleaseImageProofTests/Pulls_and_records_resolved_bases_for_each_target` | The second target loses its own resolved SDK digest. |
| PC-13 | Skip tag cleanup for an interrupted slot. | `/*/*/ReleaseImageProofTests/Interrupted_second_build_removes_attempted_tags_and_unpack_directory` | The two attempted tags are missing from the removal list. |
| PC-14 | Exclude all docs from the runner projection. | `/*/*/ReleaseImageProofTests/Tests_and_index_can_move_but_a_copied_roster_cannot` | A changed copied roster reaches selection. |
| PC-15 | Skip force-removal of the probe container. | `/*/*/ReleaseImageProofTests/Interrupted_probe_removes_its_container_before_its_images` | The stand-in still holds the container and refuses the runner tag removal. |
| PC-16 | Accept a bare ignore negation. | `/*/*/ReleaseImageProofTests/Bare_ignore_negation_refuses_before_building` | Proof starts building the malformed context. |
| PC-17 | Drop the cleanup timeout or drop Ctrl+C protection, in separate runs. | `/*/*/ReleaseImageProofTests/Interrupted_probe_removes_its_container_before_its_images` | The cleanup launch fails its timeout or signal-protection assertion. |
