# CARD-2799 and CARD-2784 S1 unbound mutation candidates

Code owner `be74d25d-fc70-46ab-ac7c-cf9ff4a570b0`. The [plan](../plans/2026-12-27-container-recovery.md)
at `a909213917498cc053fa7d98069ecfed0029b5bc` names mutants without PC numbers.
All variants below await a bound SourceLanding. On Linux in Antiphon.Tests use
`/*/*/<class>/<method>` for each row, require the stated failure, restore the
original bytes and run the same method green.

| Candidate | Change | Class and method | Expected failure |
|---|---|---|---|
| PC-1/helper | Use FileStream with FileShare.None for the owner | RepositoryChildAdmissionTests.C2784_A_helper_that_outlives_the_server_keeps_the_entry | The surviving writer loses its fence. |
| PC-1/close | Same replacement | RepositoryChildLockTests.C2784_Closing_the_server_copy_does_not_unlock_a_running_child | The lock reads free after the owner closes. |
| PC-2/exec | Add O_CLOEXEC to the Linux owner open | RepositoryChildAdmissionTests.C2784_A_helper_that_outlives_the_server_keeps_the_entry | Recovery frees a writer after exec. |
| PC-3/order | Take the lock after the first save | RepositoryChildLockTests.C2784_The_lock_is_held_before_the_entry_is_visible_and_closed_after_a_failed_delete | The replacement callback sees no held lock. |
| PC-4/command | Prefer PID identity over a held Linux lock | RepositoryChildRecoveryTests.C2784_Command_keeps_a_living_child_whose_pid_it_cannot_see | The command removes the live entry. |
| PC-4/admission | Consult the recorded Linux PID before releasing a free lock | RepositoryChildAdmissionTests.C2784_A_restart_in_another_namespace_frees_every_entry | A reused live identity prevents admission. |

### Checkpoints

The platform witnesses use these S1 rows from the plan. Windows repeats both before S1 lands.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-2 | S1 | tests/Antiphon.Tests | lock | `/*/*/(LandVerificationWindowTests*)\|(RepositoryChildAdmissionTests*)\|(RepositoryChildJournalInspectorTests*)\|(RepositoryChildLockTests*)\|(RepositoryChildRecoveryTests*)\|(RepositoryFenceObserverTests*)\|(RepositoryMutationLeaseDescribeTests*)\|(RepositoryMutationLeaseOwnerTests*)\|(RepositoryMutationLeaseTests*)/*` | V-1, V-2, V-3, V-4, V-5, V-6 | pass | 60 | 9 |
| CP-6 | S1 | tests/Antiphon.Tests.Scripts | command | `/*/*/(RepositoryChildRecoveryCommandTests*)/*` | V-1, V-2 | pass | 15 | 5 |
| CP-10 | S1 | tests/Antiphon.Server.LandCleanup.Tests | half-reset | `/*/*/AgentTaskLandHalfResetTests/*` | D-1 | pass | 61 | 15 |
