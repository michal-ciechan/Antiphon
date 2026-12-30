# CARD-1852 unbound positive controls

Code and landing owner b97a43ff-9c3e-4215-a3f3-60f38fc5ca03. Bind to the reviewed landed source. Use tests/Antiphon.Server.Git.Tests on Linux, one exact method per red, restoration and green. Change only the fixture-owned signal decision in each control. Use fake procfs only for unsafe identity variants.

| PC | Temporary defect | Filter | Expected failure |
|---|---|---|---|
| PC-1a/b/c | Omit the Linux sweep in LandingGit, CardFileRepository or WorktreeManager respectively. | `/*/*/LinuxOwnedGitProcessTests/Cancelled_git_joins_the_double_forked_hook` | The matching caller leaves the orphan alive before rescue. |
| PC-2 | Release the journal after EOF despite a surviving member. | `/*/*/LinuxOwnedGitProcessTests/Cancelled_git_joins_the_double_forked_hook` | The unconfirmed argument loses the record or lock. |
| PC-3a/b/c | Remove the exception for the fixture's cache daemon, fsmonitor daemon or detached SSH session leader respectively. | `/*/*/LinuxOwnedGitProcessTests/Shared_helpers_survive_cancellation` | The matching shared fixture exits. |
| PC-4 | Allow a different user to pass the fake UID check. | `/*/*/LinuxOwnedGitProcessTests/A_readable_exact_marker_cannot_authorize_a_foreign_user` | The fake records a signal. |
| PC-5a/b | Suppress the final identity check or allow ancestry to authorize an unmarked child in the fake census. | `/*/*/LinuxOwnedGitProcessTests/Marker_sweep_spares_a_reused_pid_and_an_unmarked_direct_child` | The replacement or unmarked direct child receives a fake signal. |
| PC-6 | Bypass the batch cleanup on cancellation. | `/*/*/LandingGitTests/C1076_UpdateRefsCancellationJoinsTheDetachedStdoutHolder` | The batch stdout writer survives. |
| PC-7 | Restore the foreground SSH exemption and omit the handle tree kill for the fixture push. | `/*/*/LinuxOwnedGitProcessTests/Cancelled_push_cannot_send_its_buffered_pack` | The delayed ref appears when the link resumes. |
| PC-8 | Kill the Git root alone in the hook case. | `/*/*/LinuxOwnedGitProcessTests/Cancellation_distinguishes_foreground_children_from_agents` | The env-i child remains alive. |
| PC-9 | Discard the partial census at expiry. | `/*/*/LinuxOwnedGitProcessTests/Interrupted_census_signals_members_already_found` | PID 100 gets no signal. |
| PC-10a/b | Read the real agent environment before the name check. | `/*/*/LinuxOwnedGitProcessTests/Cancellation_distinguishes_foreground_children_from_agents` | The hook or unrelated agent retains a record respectively. |
| PC-11 | Release the card-file gate before terminating the command. | `/*/*/LinuxOwnedGitProcessTests/Card_gate_waits_for_the_cancelled_root` | The queued entrant finds a live root. |
| PC-12 | Suppress termination of a fixture-owned Git root through the handle and marker paths. | `/*/*/LinuxOwnedGitProcessTests/Concurrent_cancellation_stops_all_git_roots` | The live count is positive before independent rescue. |
