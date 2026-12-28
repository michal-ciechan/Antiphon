namespace Antiphon.Tests.Scripts;

/// <summary>
/// The CARD-1199 S/T checkpoint identities both platforms require. ReleaseGatePlatformTests checks their policy and
/// coverage; CheckpointAssemblyGuardTests (Antiphon.Tests.AssemblyCensus) checks that the Checkpoints assemblies compile
/// exactly these.
/// </summary>
internal static class C1199CheckpointRoster
{
    internal static readonly string[] Required =
    [
        "Antiphon.Tests.Checkpoints.CheckpointShapeConflictTests.shape_directory_on_file",
        "Antiphon.Tests.Checkpoints.CheckpointShapeConflictTests.shape_file_on_directory",
        "Antiphon.Tests.Checkpoints.CheckpointShapeConflictTests.shape_symlink_on_file",
        "Antiphon.Tests.Checkpoints.CheckpointShapeConflictTests.shape_untracked_descendant",
        "Antiphon.Tests.Checkpoints.CheckpointShapeConflictTests.shape_ignored_descendant",
        "Antiphon.Tests.Checkpoints.CheckpointShapeConflictTests.shape_staged_untracked",
        "Antiphon.Tests.Checkpoints.CheckpointShapeConflictTests.shape_modified_tracked",
        "Antiphon.Tests.Checkpoints.CheckpointShapeConflictTests.shape_deleted_tracked",
        "Antiphon.Tests.Checkpoints.CheckpointShapeConflictTests.shape_clean_build",
        "Antiphon.Tests.Checkpoints.CheckpointShapeConflictTests.shape_regular_user_move",
        "Antiphon.Tests.Checkpoints.CheckpointShapeConflictTests.shape_deleted_untracked",
        "Antiphon.Tests.Checkpoints.CheckpointShapeConflictTests.shape_changed_untracked",
        "Antiphon.Tests.Checkpoints.CheckpointShapeConflictTests.missing_receipt_is_not_negative_success",
        "Antiphon.Tests.Checkpoints.CheckpointShapeConflictTests.shape_fixture_sdk_project_text_count",
        "Antiphon.Tests.Checkpoints.CheckpointTrackedBaselineTests.local_output_property_tampering_is_reported",
        "Antiphon.Tests.Checkpoints.CheckpointTrackedBaselineTests.intermediate_output_path_tampering_is_reported",
        "Antiphon.Tests.Checkpoints.CheckpointTrackedBaselineTests.generated_target_file_tampering_is_reported",
        "Antiphon.Tests.Checkpoints.CheckpointTrackedBaselineTests.imported_props_reference_tampering_is_reported",
        "Antiphon.Tests.Checkpoints.CheckpointTrackedBaselineBuildContractTests.transitive_reference_tampering_is_reported",
        "Antiphon.Tests.Checkpoints.CheckpointTrackedBaselineTests.dirty_tracked_tree_is_refused_and_unmodified",
        "Antiphon.Tests.Checkpoints.CheckpointTrackedBaselineTests.clean_untracked_output_build_exits_zero",
        "Antiphon.Tests.Checkpoints.CheckpointTrackedBaselineBuildContractTests.fresh_checkout_run_executes_a_test",
        "Antiphon.Tests.Checkpoints.CheckpointTrackedBaselineTests.staged_untracked_file_is_kept_and_indexed",
        "Antiphon.Tests.Checkpoints.CheckpointTrackedBaselineTests.staged_ignored_file_is_kept_and_indexed",
        "Antiphon.Tests.Checkpoints.CheckpointTrackedBaselineTests.index_added_file_is_kept_and_indexed",
        "Antiphon.Tests.Checkpoints.CheckpointTrackedBaselineTests.passing_script_requires_writable_source_receipt",
        "Antiphon.Tests.Checkpoints.CheckpointTrackedBaselineTests.baseline_staged_fixture_sdk_project_text_count",
        ];
}
