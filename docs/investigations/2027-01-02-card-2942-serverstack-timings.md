# CARD-2942 · ServerStack process and time inventory

On 2027-01-02 the two-class Linux Debug slice took **1,289.520 s of test-host wall time**. Of 586 cases, 579 passed and seven hit the 120 s LinuxShell timeout. No skips. Tests overlapped. Adding their TUnit case intervals gives 10,186.006 s. The separate TRX duration field sums to 10,172.164 s. Load and profiler overhead limit comparison with release runs.

The best first experiment is in the test fixture. In 108 invocations across 104 cases the interval from the extraction `awk` to the next executable inside `c1192-workspace-contract.sh` totalled **2,388.643 case seconds**, or 680.461 s covered on the clock before considering other work. Median 21.800 s, nearest-rank p95 29.978 s, max 33.435 s. Even passing cases alone account for 2,187.650 s. The interval includes the Bash line-copy loop, sourcing and any scheduling delay. It bounds the opportunity. Only a paired change can establish the saving.

## How to read this inventory

- Source `e3ff9cf02df7af091a1028150d77172c7bd4edbb`, Linux x64 runner mirror `ws-43-d2`, 24 reported CPUs, slot cap 6. One-minute load 27.35 at submission and 18.40 at exit. Build admission 22 s, native build 125.44 s, execution admission 5 s. Test platform 1,287.564 s. TRX run `3fbe181e-e3b3-486d-b24a-9584ba18fc08`.
- Ignored local evidence under `.antiphon/2942/` includes `build.log`, `host.log`, `exec.log` and `run/` with TRX, phase journal and test trace. Phase run 32687214, group c2942, attempt 1, suite serverstack. Matched all 586 distinct TRX `ANTIPHON_TEST_PHASE_ID` values to completed journal entries and `tunit.test.node_uid`, with zero incomplete cases or dropped phases. The table uses TUnit case spans so setup and nested work stay inside the same clock.
- R means `RemoteScriptContractTests`, V means `RollingVolumeRecycleScriptTests` in `Antiphon.Tests.Scripts`. The key after each method is the final three UID numbers. This preserves individual argument rows even for repeated display names. **Timeout** means the run ended before the assertions completed. Times are seconds rounded to milliseconds. A displayed 0.000 may be sub-millisecond.
- Roots are direct child PIDs of the test process. Starts count all successful non-thread forks, vforks and clones in their trees including subshells. Execs count successful executable loads, including replacements. Excludes the launcher and test process. `jq`, `node` and `git` count those exact executable names. Summed starts are 634,331 and execs 329,820. They count different events.
- Join each successful creation to its parent in timestamp order, closing PID lifetimes before reuse. Match the 952 process spans to roots by enclosing times and program, use fixture phases for installs, and assign the remaining roots from source and case boundaries. A tilde flags inferred splits for concurrent installs, first Git seeds and the four overlapping census probes. For the probes, align the serial calls by completion to next start and the emitted 8, 46 and 55 vector counts plus boundary calls and the count-drift sequence. Those splits are estimates. All 1,572 roots are accounted for. The seven killed roots use the harness span end.
- Start is a **Bash startup proxy** through the first `getpgrp` in each of 8,953 Bash images, from child creation for direct Bash and exec entry for descendants. Sleep is observed successful `sleep` nanosleep time outside startup. Work is the rest of the union of child intervals, including tools, model setup, IO, lock or pipe stalls and scheduler time. It is an upper bound on active script work. Sleep can overlap other work and is a lower bound on deliberate waits. Neither the 120 s harness deadline nor a parent waiting on the child is itself sleep.
- Other time is case minus those three columns. It includes C# work, shared fixture waits and unobserved delays. For instance, the finalization transcript is shared and a reader can spend 61 s with no children. No individual attribution of arbitrary blocked reads, file counts or CPU is possible from these spans. Gap is the extraction interval above, already inside Work. All unions are per case. One lock holder overlaps a shell by 4.672 s.
- For reproduction use [the trace runbook](../test-tracing.md) on `tests/Antiphon.ServerStack.Tests`, two sequential leased invocations, one for the build and one for the built executable with `--treenode-filter '/*/*/(RemoteScriptContractTests*)|(RollingVolumeRecycleScriptTests*)/*'`. Set `ANTIPHON_TEST_TRACE_DIR` and all five `ANTIPHON_TEST_PHASE_*` fields on the child. Use a fresh directory and select TRX. Inside the run lease the additional profiler was strace 6.1, `-f -q -s 0 -ttt -T --seccomp-bpf -e trace=execve,execveat,clone,clone3,fork,vfork,getpgrp,clock_nanosleep,nanosleep -e status=successful -e signal=none -o <private-log>`. No argument strings or environment contents were requested. Tracing adds overhead and may affect signal timing. Attribute no failure solely to load, tracing or a product defect from this sample.

## Cost by area

The area is an accounting group for the [implementation plan](../superpowers/plans/2027-01-02-serverstack-seams.md). Each case appears once. For a later slice, subtract the gap already assigned to fixture extraction. The remaining seconds include work that must stay real.

| Area | Cases | Case s | Gap s | Remaining s | Starts | Execs |
|---|---:|---:|---:|---:|---:|---:|
| Audit | 5 | 773.431 | 0.000 | 773.431 | 56257 | 25092 |
| Cache | 47 | 450.924 | 0.000 | 450.924 | 66526 | 34462 |
| Census | 27 | 828.125 | 0.000 | 828.125 | 90899 | 37445 |
| Cleanup | 14 | 1119.721 | 346.016 | 773.705 | 69519 | 46337 |
| Git | 215 | 438.385 | 0.000 | 438.385 | 32570 | 25118 |
| Images | 4 | 953.574 | 0.000 | 953.574 | 47883 | 24126 |
| Main | 40 | 910.815 | 0.000 | 910.815 | 59774 | 28016 |
| Metadata | 38 | 790.529 | 739.126 | 51.403 | 5346 | 4329 |
| Other | 91 | 74.841 | 0.000 | 74.841 | 2561 | 1728 |
| OtherFixture | 32 | 684.791 | 340.594 | 344.197 | 25787 | 15145 |
| Ownership | 26 | 853.322 | 732.028 | 121.294 | 11224 | 7977 |
| Proof | 1 | 193.306 | 0.000 | 193.306 | 14570 | 8273 |
| Reference | 1 | 497.880 | 0.000 | 497.880 | 33993 | 14704 |
| Resume | 12 | 882.938 | 0.000 | 882.938 | 77891 | 32836 |
| Scale | 2 | 240.888 | 0.000 | 240.888 | 15725 | 10185 |
| Signal | 13 | 485.818 | 230.879 | 254.939 | 23806 | 14047 |
| Wrapper | 18 | 6.716 | 0.000 | 6.716 | 0 | 0 |

## R · RemoteScriptContractTests

| Method and row | Area | Case | Roots | Starts | Execs | jq | node | git | Start | Work | Sleep | Other | Gap |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `C0746_Both_deploy_gates_allow_one_drop_and_refuse_a_register_drop_loop 1.1.0` | Other | 0.142 | 1 | 16 | 10 | 0 | 0 | 0 | 0.019 | 0.119 | 0.000 | 0.004 | 0.000 |
| `C0995_Cold_ready_seed_refuses_a_temp_container 1.1.0` | Other | 0.356 | 1 | 61 | 36 | 0 | 0 | 0 | 0.008 | 0.342 | 0.000 | 0.006 | 0.000 |
| `C0995_Deploy_temp_checks_host_absence_before_checkout 1.1.0` | Other | 0.662 | 1 | 84 | 33 | 0 | 0 | 0 | 0.007 | 0.650 | 0.000 | 0.005 | 0.000 |
| `C1008_Recycle_audits_promisor_checkout 1.1.0` | Audit | 84.858 | 21 | 8610 | 3992 | 2579 | 61 | 398 | 0.452 | 83.515 | 0.000 | 0.890 | 0.000 |
| `C1008_Recycle_audits_work_as_1654 1.1.0` | Audit | 27.278 | 3 | 3036 | 1509 | 779 | 19 | 232 | 0.142 | 27.048 | 0.000 | 0.088 | 0.000 |
| `C1008_Recycle_dry_run_never_mutates 1.1.0` | Main | 17.482 | 8 | 1561 | 801 | 460 | 12 | 0 | 0.125 | 16.831 | 0.392 | 0.133 | 0.000 |
| `C1008_Recycle_exact_default_volumes 1.1.0` ~ | Main | 240.057 | 66 | 14488 | 6104 | 4838 | 99 | 0 | 1.419 | 230.119 | 0.000 | 8.519 | 0.000 |
| `C1008_Recycle_preserves_tmp_copyup 1.1.0` ~ | Main | 44.122 | 6 | 2348 | 986 | 779 | 22 | 0 | 0.402 | 40.631 | 0.000 | 3.088 | 0.000 |
| `C1008_Recycle_reaps_dirty_scratch 1.1.0` | Audit | 33.381 | 3 | 4567 | 1158 | 779 | 19 | 82 | 0.139 | 33.061 | 0.000 | 0.181 | 0.000 |
| `C1008_Recycle_receipt_records_disk_and_partial_failure 1.1.0` | Resume | 310.358 | 32 | 29434 | 12369 | 9825 | 255 | 0 | 1.622 | 307.690 | 0.000 | 1.046 | 0.000 |
| `C1008_Recycle_refuses_references_and_unknown_census 1.1.0` ~ | Reference | 497.880 | 123 | 33993 | 14704 | 11076 | 462 | 0 | 4.205 | 482.550 | 1.000 | 10.125 | 0.000 |
| `C1008_Recycle_refuses_uninspectable_git 1.1.0` ~ | Audit | 387.070 | 66 | 25956 | 11891 | 7916 | 192 | 1011 | 2.129 | 381.480 | 0.000 | 3.461 | 0.000 |
| `C1008_Recycle_refuses_unpublished_and_dirty_work 1.1.0` ~ | Audit | 240.843 | 36 | 14088 | 6542 | 4104 | 119 | 616 | 2.118 | 231.368 | 0.000 | 7.357 | 0.000 |
| `C1008_Recycle_resume_requires_matching_receipt 1.1.0` | Resume | 226.532 | 24 | 22769 | 9516 | 7549 | 239 | 0 | 1.366 | 224.842 | 0.000 | 0.324 | 0.000 |
| `C1008_Recycle_resume_requires_matching_receipt_drift 1.1.0` | Resume | 34.357 | 18 | 3067 | 1366 | 967 | 48 | 0 | 0.385 | 33.286 | 0.000 | 0.686 | 0.000 |
| `C1008_Recycle_resume_requires_matching_receipt_recreated 1.1.0` | Resume | 80.320 | 8 | 6587 | 2742 | 2238 | 46 | 0 | 0.390 | 79.766 | 0.000 | 0.165 | 0.000 |
| `C1008_Retire_temp_rechecks_absence_and_retirement 1.1.0` | Main | 129.447 | 36 | 10173 | 5280 | 2960 | 73 | 0 | 0.646 | 126.673 | 1.376 | 0.752 | 0.000 |
| `C1008_Retire_temp_reclaims_below_cache_disk_gate 1.1.0` | Main | 48.330 | 4 | 4647 | 2304 | 1416 | 25 | 0 | 0.174 | 47.521 | 0.589 | 0.046 | 0.000 |
| `C1066_Fixture_npm_install_uses_argument_log_under_nounset 1.1.0` | Other | 0.097 | 1 | 21 | 7 | 0 | 0 | 0 | 0.008 | 0.086 | 0.000 | 0.003 | 0.000 |
| `C1066_Fixture_npm_install_uses_argument_log_under_nounset 2.1.0` | Other | 0.088 | 1 | 20 | 7 | 0 | 0 | 0 | 0.007 | 0.078 | 0.000 | 0.003 | 0.000 |
| `C1066_Fixture_tree_fault_reaches_validator_under_nounset 1.1.0` | Other | 0.111 | 1 | 20 | 13 | 0 | 0 | 0 | 0.009 | 0.101 | 0.000 | 0.001 | 0.000 |
| `C1066_Fixture_tree_fault_reaches_validator_under_nounset 2.1.0` | Other | 0.120 | 1 | 20 | 13 | 0 | 0 | 0 | 0.012 | 0.105 | 0.000 | 0.003 | 0.000 |
| `C1066_Fixture_tree_fault_reaches_validator_under_nounset 3.1.0` | Other | 0.104 | 1 | 19 | 12 | 0 | 0 | 0 | 0.008 | 0.094 | 0.000 | 0.001 | 0.000 |
| `C1066_Fixture_tree_fault_reaches_validator_under_nounset 4.1.0` | Other | 0.097 | 1 | 17 | 10 | 0 | 0 | 0 | 0.007 | 0.089 | 0.000 | 0.001 | 0.000 |
| `C1066_Fixture_tree_fault_reaches_validator_under_nounset 5.1.0` | Other | 0.091 | 1 | 17 | 10 | 0 | 0 | 0 | 0.007 | 0.082 | 0.000 | 0.002 | 0.000 |
| `C1066_Fixture_tree_fault_reaches_validator_under_nounset 6.1.0` | Other | 0.080 | 1 | 17 | 10 | 0 | 0 | 0 | 0.007 | 0.072 | 0.000 | 0.002 | 0.000 |
| `C1066_Fixture_warm_probe_uses_argument_log_under_nounset 1.1.0` | Other | 0.040 | 1 | 7 | 6 | 0 | 0 | 0 | 0.009 | 0.029 | 0.000 | 0.002 | 0.000 |
| `C1066_Fixture_warm_probe_uses_argument_log_under_nounset 2.1.0` | Other | 0.043 | 1 | 7 | 6 | 0 | 0 | 0 | 0.007 | 0.033 | 0.000 | 0.003 | 0.000 |
| `C1066_Fixture_warm_probe_uses_argument_log_under_nounset 3.1.0` | Other | 0.058 | 1 | 7 | 6 | 0 | 0 | 0 | 0.008 | 0.048 | 0.000 | 0.002 | 0.000 |
| `C1067_Nested_lane_sudo_guard_is_sensitive 1.1.0` | Other | 6.311 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 6.311 | 0.000 |
| `C1067_Nested_lane_sudo_guard_is_sensitive 2.1.0` | Other | 6.006 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 6.006 | 0.000 |
| `C1067_Nested_lane_sudo_guard_is_sensitive 3.1.0` | Other | 5.612 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 5.612 | 0.000 |
| `C1067_Nested_lane_sudo_guard_is_sensitive 4.1.0` | Other | 5.628 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 5.628 | 0.000 |
| `C1087_Host_census_filters_and_names_cause 1.1.0` | Census | 79.050 | 36 | 8463 | 3469 | 3050 | 21 | 0 | 0.316 | 74.803 | 3.013 | 0.919 | 0.000 |
| `C1105_Compose_cmp_refuses_before_removal 1.1.0` | Main | 0.739 | 2 | 45 | 27 | 9 | 1 | 0 | 0.023 | 0.681 | 0.000 | 0.035 | 0.000 |
| `C1105_Deploy_parent_orders_checkout_and_boot_files_before_recycle 1.1.0` | Main | 0.868 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.868 | 0.000 |
| `C1105_Dry_run_previews_a_generation_change_without_moving_the_checkout 1.1.0` | Main | 7.610 | 4 | 430 | 190 | 142 | 4 | 0 | 0.114 | 7.320 | 0.000 | 0.176 | 0.000 |
| `C1105_Generation_identity_refuses_mismatch 1.1.0` | Main | 32.547 | 16 | 3369 | 1417 | 1123 | 24 | 0 | 0.247 | 31.881 | 0.000 | 0.419 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.1.0` | Git | 1.483 | 1 | 151 | 119 | 0 | 1 | 58 | 0.023 | 1.459 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.2.0` | Git | 1.573 | 1 | 151 | 119 | 0 | 1 | 58 | 0.022 | 1.550 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.3.0` | Git | 1.429 | 1 | 151 | 119 | 0 | 1 | 58 | 0.019 | 1.410 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.4.0` | Git | 2.161 | 1 | 164 | 131 | 0 | 1 | 68 | 0.041 | 2.118 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.5.0` | Git | 2.807 | 1 | 162 | 130 | 0 | 1 | 67 | 0.030 | 2.773 | 0.000 | 0.004 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.6.0` | Git | 2.428 | 1 | 152 | 120 | 0 | 1 | 59 | 0.038 | 2.387 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.7.0` | Git | 1.004 | 1 | 90 | 67 | 0 | 1 | 39 | 0.028 | 0.974 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.8.0` | Git | 1.423 | 1 | 227 | 172 | 0 | 1 | 83 | 0.018 | 1.404 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.9.0` | Git | 2.293 | 1 | 224 | 170 | 0 | 1 | 81 | 0.032 | 2.260 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.10.0` | Git | 4.067 | 1 | 225 | 171 | 0 | 1 | 82 | 0.038 | 4.028 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.11.0` | Git | 2.340 | 1 | 227 | 172 | 0 | 1 | 83 | 0.044 | 2.295 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.12.0` | Git | 2.268 | 1 | 224 | 170 | 0 | 1 | 81 | 0.040 | 2.226 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.13.0` | Git | 2.255 | 1 | 224 | 170 | 0 | 1 | 81 | 0.021 | 2.228 | 0.000 | 0.006 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.14.0` | Git | 1.030 | 1 | 103 | 76 | 0 | 1 | 46 | 0.018 | 1.002 | 0.000 | 0.010 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.15.0` | Git | 1.382 | 1 | 151 | 119 | 0 | 1 | 58 | 0.018 | 1.361 | 0.000 | 0.003 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.16.0` | Git | 0.999 | 1 | 130 | 101 | 0 | 1 | 52 | 0.020 | 0.978 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.17.0` | Git | 1.182 | 1 | 165 | 132 | 0 | 1 | 67 | 0.020 | 1.161 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.18.0` | Git | 1.076 | 1 | 151 | 119 | 0 | 1 | 58 | 0.019 | 1.055 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.19.0` | Git | 1.089 | 1 | 151 | 119 | 0 | 1 | 58 | 0.020 | 1.066 | 0.000 | 0.003 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.20.0` | Git | 1.087 | 1 | 155 | 120 | 0 | 1 | 58 | 0.017 | 1.070 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.21.0` | Git | 0.896 | 1 | 120 | 91 | 0 | 1 | 50 | 0.017 | 0.877 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.22.0` | Git | 0.899 | 1 | 117 | 91 | 0 | 1 | 51 | 0.015 | 0.881 | 0.000 | 0.003 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.23.0` | Git | 0.814 | 1 | 83 | 67 | 0 | 1 | 44 | 0.019 | 0.794 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.24.0` | Git | 1.107 | 1 | 151 | 119 | 0 | 1 | 58 | 0.021 | 1.084 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.25.0` | Git | 0.608 | 1 | 59 | 47 | 0 | 1 | 28 | 0.018 | 0.589 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.26.0` | Git | 0.620 | 1 | 59 | 47 | 0 | 1 | 28 | 0.019 | 0.600 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.27.0` | Git | 0.673 | 1 | 59 | 47 | 0 | 1 | 28 | 0.020 | 0.652 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.28.0` | Git | 0.738 | 1 | 59 | 47 | 0 | 1 | 28 | 0.025 | 0.712 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.29.0` | Git | 0.791 | 1 | 59 | 47 | 0 | 1 | 28 | 0.035 | 0.752 | 0.000 | 0.003 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.30.0` | Git | 1.160 | 1 | 122 | 94 | 0 | 1 | 49 | 0.022 | 1.136 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.31.0` | Git | 1.339 | 1 | 115 | 89 | 0 | 1 | 49 | 0.026 | 1.312 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.32.0` | Git | 1.399 | 1 | 115 | 89 | 0 | 1 | 49 | 0.034 | 1.364 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.33.0` | Git | 1.484 | 1 | 122 | 94 | 0 | 1 | 49 | 0.040 | 1.443 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.34.0` | Git | 1.263 | 1 | 123 | 95 | 0 | 1 | 50 | 0.030 | 1.231 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.35.0` | Git | 1.218 | 1 | 120 | 93 | 0 | 1 | 50 | 0.019 | 1.197 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.36.0` | Git | 0.711 | 1 | 60 | 48 | 0 | 1 | 29 | 0.024 | 0.686 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.37.0` | Git | 0.952 | 1 | 116 | 90 | 0 | 1 | 49 | 0.020 | 0.930 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.38.0` | Git | 1.221 | 1 | 120 | 92 | 0 | 1 | 49 | 0.046 | 1.173 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.39.0` | Git | 1.237 | 1 | 123 | 96 | 0 | 1 | 51 | 0.021 | 1.215 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.40.0` | Git | 1.297 | 1 | 117 | 91 | 0 | 1 | 53 | 0.022 | 1.274 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.41.0` | Git | 1.476 | 1 | 141 | 105 | 0 | 1 | 57 | 0.022 | 1.453 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.42.0` | Git | 1.749 | 1 | 153 | 120 | 0 | 1 | 57 | 0.034 | 1.714 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.43.0` | Git | 1.893 | 1 | 149 | 117 | 0 | 1 | 56 | 0.023 | 1.868 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.44.0` | Git | 2.093 | 1 | 230 | 175 | 0 | 1 | 84 | 0.021 | 2.071 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.45.0` | Git | 2.022 | 1 | 163 | 130 | 0 | 1 | 67 | 0.036 | 1.985 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.46.0` | Git | 2.255 | 1 | 179 | 143 | 0 | 1 | 75 | 0.024 | 2.230 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.47.0` | Git | 2.140 | 1 | 177 | 141 | 0 | 1 | 74 | 0.038 | 2.100 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.48.0` | Git | 1.706 | 1 | 120 | 93 | 0 | 1 | 54 | 0.050 | 1.655 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.49.0` | Git | 2.234 | 1 | 163 | 129 | 0 | 1 | 65 | 0.036 | 2.197 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.50.0` | Git | 1.131 | 1 | 92 | 69 | 0 | 1 | 37 | 0.023 | 1.106 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.51.0` | Git | 2.053 | 1 | 163 | 128 | 0 | 1 | 67 | 0.029 | 2.022 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.52.0` | Git | 2.020 | 1 | 163 | 128 | 0 | 1 | 67 | 0.047 | 1.971 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.53.0` | Git | 2.297 | 1 | 182 | 144 | 0 | 1 | 68 | 0.041 | 2.255 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.54.0` | Git | 3.088 | 1 | 159 | 124 | 0 | 1 | 63 | 0.049 | 3.037 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.55.0` | Git | 1.862 | 1 | 158 | 126 | 0 | 1 | 63 | 0.027 | 1.834 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.56.0` | Git | 2.227 | 1 | 102 | 77 | 0 | 1 | 47 | 0.029 | 2.197 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.57.0` | Git | 2.925 | 1 | 150 | 117 | 0 | 1 | 55 | 0.040 | 2.883 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.58.0` | Git | 2.143 | 1 | 116 | 89 | 0 | 1 | 48 | 0.031 | 2.111 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.59.0` | Git | 2.751 | 1 | 171 | 128 | 0 | 1 | 68 | 0.052 | 2.699 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.60.0` | Git | 2.691 | 1 | 152 | 119 | 0 | 1 | 55 | 0.042 | 2.648 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.61.0` | Git | 3.132 | 1 | 177 | 132 | 0 | 1 | 68 | 0.033 | 3.097 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.62.0` | Git | 3.234 | 1 | 150 | 117 | 0 | 1 | 55 | 0.071 | 3.161 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.63.0` | Git | 2.605 | 1 | 117 | 90 | 0 | 1 | 49 | 0.041 | 2.562 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.64.0` | Git | 2.875 | 1 | 148 | 116 | 0 | 1 | 55 | 0.047 | 2.826 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.65.0` | Git | 1.719 | 1 | 114 | 88 | 0 | 1 | 48 | 0.023 | 1.695 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.66.0` | Git | 2.843 | 1 | 193 | 150 | 0 | 1 | 71 | 0.023 | 2.818 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.67.0` | Git | 1.605 | 1 | 193 | 150 | 0 | 1 | 71 | 0.022 | 1.582 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.68.0` | Git | 1.228 | 1 | 163 | 112 | 0 | 1 | 64 | 0.022 | 1.205 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.69.0` | Git | 1.696 | 1 | 196 | 154 | 0 | 1 | 74 | 0.027 | 1.668 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.70.0` | Git | 1.956 | 1 | 196 | 154 | 0 | 1 | 74 | 0.010 | 1.944 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.71.0` | Git | 1.089 | 1 | 141 | 111 | 0 | 1 | 54 | 0.019 | 1.069 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.72.0` | Git | 1.355 | 1 | 142 | 112 | 0 | 1 | 55 | 0.012 | 1.342 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.73.0` | Git | 2.218 | 1 | 158 | 125 | 0 | 1 | 62 | 0.016 | 2.201 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.74.0` | Git | 1.592 | 1 | 151 | 120 | 0 | 1 | 61 | 0.016 | 1.575 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.75.0` | Git | 1.858 | 1 | 160 | 127 | 0 | 1 | 64 | 0.017 | 1.840 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.76.0` | Git | 2.087 | 1 | 149 | 117 | 0 | 1 | 56 | 0.021 | 2.066 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.77.0` | Git | 1.311 | 1 | 141 | 111 | 0 | 1 | 54 | 0.018 | 1.292 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.78.0` | Git | 1.256 | 1 | 155 | 122 | 0 | 1 | 58 | 0.019 | 1.235 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.79.0` | Git | 1.389 | 1 | 148 | 117 | 0 | 1 | 57 | 0.027 | 1.361 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.80.0` | Git | 1.579 | 1 | 142 | 112 | 0 | 1 | 55 | 0.037 | 1.540 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.81.0` | Git | 1.549 | 1 | 161 | 128 | 0 | 1 | 65 | 0.022 | 1.527 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.82.0` | Git | 2.759 | 1 | 384 | 296 | 0 | 1 | 127 | 0.036 | 2.722 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.83.0` | Git | 2.035 | 1 | 247 | 192 | 0 | 1 | 88 | 0.019 | 2.015 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.84.0` | Git | 0.746 | 1 | 65 | 53 | 0 | 1 | 33 | 0.026 | 0.719 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.85.0` | Git | 1.168 | 1 | 160 | 126 | 0 | 1 | 62 | 0.017 | 1.149 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.86.0` | Git | 1.106 | 1 | 160 | 126 | 0 | 1 | 62 | 0.015 | 1.089 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.87.0` | Git | 1.947 | 1 | 199 | 155 | 0 | 1 | 74 | 0.028 | 1.918 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.88.0` | Git | 0.757 | 1 | 89 | 66 | 0 | 1 | 38 | 0.018 | 0.738 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.89.0` | Git | 1.274 | 1 | 178 | 141 | 0 | 1 | 73 | 0.016 | 1.256 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.90.0` | Git | 1.052 | 1 | 152 | 117 | 0 | 1 | 55 | 0.017 | 1.027 | 0.000 | 0.007 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.91.0` | Git | 1.043 | 1 | 152 | 117 | 0 | 1 | 55 | 0.018 | 1.023 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.92.0` | Git | 0.815 | 1 | 103 | 75 | 0 | 1 | 44 | 0.017 | 0.797 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.93.0` | Git | 1.249 | 1 | 191 | 144 | 0 | 1 | 76 | 0.019 | 1.229 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.94.0` | Git | 0.932 | 1 | 111 | 88 | 0 | 1 | 47 | 0.016 | 0.914 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.95.0` | Git | 1.469 | 1 | 207 | 160 | 0 | 1 | 73 | 0.019 | 1.449 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.96.0` | Git | 2.277 | 1 | 204 | 156 | 0 | 1 | 70 | 0.018 | 2.256 | 0.000 | 0.003 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.97.0` | Git | 2.795 | 1 | 204 | 156 | 0 | 1 | 70 | 0.044 | 2.750 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.98.0` | Git | 2.647 | 1 | 195 | 151 | 0 | 1 | 71 | 0.034 | 2.611 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.99.0` | Git | 2.415 | 1 | 183 | 144 | 0 | 1 | 68 | 0.044 | 2.369 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.100.0` | Git | 2.011 | 1 | 162 | 126 | 0 | 1 | 65 | 0.028 | 1.981 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.101.0` | Git | 2.284 | 1 | 157 | 123 | 0 | 1 | 63 | 0.036 | 2.246 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.102.0` | Git | 1.230 | 1 | 161 | 125 | 0 | 1 | 63 | 0.022 | 1.206 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.103.0` | Git | 1.701 | 1 | 162 | 125 | 0 | 1 | 63 | 0.020 | 1.676 | 0.000 | 0.004 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.104.0` | Git | 2.197 | 1 | 172 | 132 | 0 | 1 | 64 | 0.029 | 2.167 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.105.0` | Git | 1.967 | 1 | 170 | 131 | 0 | 1 | 64 | 0.034 | 1.932 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.106.0` | Git | 2.374 | 1 | 212 | 162 | 0 | 1 | 73 | 0.011 | 2.361 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.107.0` | Git | 3.075 | 1 | 167 | 129 | 0 | 1 | 64 | 0.030 | 3.044 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.108.0` | Git | 2.816 | 1 | 161 | 125 | 0 | 1 | 63 | 0.039 | 2.775 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.109.0` | Git | 3.673 | 1 | 207 | 160 | 0 | 1 | 73 | 0.061 | 3.611 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.110.0` | Git | 4.319 | 1 | 257 | 194 | 0 | 1 | 84 | 0.037 | 4.281 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.111.0` | Git | 3.350 | 1 | 161 | 125 | 0 | 1 | 63 | 0.057 | 3.292 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.112.0` | Git | 3.169 | 1 | 206 | 157 | 0 | 1 | 70 | 0.024 | 3.144 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.113.0` | Git | 3.270 | 1 | 206 | 157 | 0 | 1 | 70 | 0.025 | 3.244 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.114.0` | Git | 2.590 | 1 | 162 | 125 | 0 | 1 | 63 | 0.021 | 2.567 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.115.0` | Git | 1.493 | 1 | 163 | 126 | 0 | 1 | 64 | 0.029 | 1.463 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.116.0` | Git | 1.641 | 1 | 163 | 126 | 0 | 1 | 64 | 0.029 | 1.611 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.117.0` | Git | 1.608 | 1 | 163 | 126 | 0 | 1 | 64 | 0.021 | 1.581 | 0.000 | 0.006 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.118.0` | Git | 1.494 | 1 | 159 | 124 | 0 | 1 | 63 | 0.033 | 1.460 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.119.0` | Git | 1.535 | 1 | 159 | 124 | 0 | 1 | 63 | 0.022 | 1.511 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.120.0` | Git | 1.578 | 1 | 157 | 123 | 0 | 1 | 63 | 0.023 | 1.553 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.121.0` | Git | 1.627 | 1 | 159 | 124 | 0 | 1 | 63 | 0.022 | 1.603 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.122.0` | Git | 1.961 | 1 | 210 | 162 | 0 | 1 | 74 | 0.019 | 1.940 | 0.000 | 0.003 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.123.0` | Git | 1.866 | 1 | 210 | 162 | 0 | 1 | 74 | 0.027 | 1.837 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.124.0` | Git | 1.895 | 1 | 207 | 158 | 0 | 1 | 71 | 0.020 | 1.873 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.125.0` | Git | 2.453 | 1 | 291 | 227 | 0 | 1 | 107 | 0.031 | 2.420 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.126.0` | Git | 1.478 | 1 | 173 | 138 | 0 | 1 | 74 | 0.020 | 1.457 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.127.0` | Git | 4.263 | 1 | 174 | 139 | 0 | 1 | 74 | 0.038 | 4.224 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.128.0` | Git | 2.326 | 1 | 179 | 146 | 0 | 1 | 75 | 0.041 | 2.282 | 0.000 | 0.004 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.129.0` | Git | 2.148 | 1 | 163 | 130 | 0 | 1 | 67 | 0.017 | 2.129 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.130.0` | Git | 1.797 | 1 | 179 | 143 | 0 | 1 | 76 | 0.020 | 1.776 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.131.0` | Git | 1.602 | 1 | 158 | 124 | 0 | 1 | 64 | 0.028 | 1.572 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_hidden_locations 1.132.0` | Git | 2.788 | 1 | 380 | 294 | 0 | 1 | 134 | 0.026 | 2.759 | 0.000 | 0.003 | 0.000 |
| `C1105_Git_audit_index_content 1.1.0` | Git | 0.877 | 1 | 91 | 68 | 0 | 1 | 40 | 0.031 | 0.844 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_index_content 2.1.0` | Git | 0.840 | 1 | 91 | 68 | 0 | 1 | 40 | 0.023 | 0.816 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_index_content 3.1.0` | Git | 0.781 | 1 | 90 | 67 | 0 | 1 | 39 | 0.018 | 0.762 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_index_content 4.1.0` | Git | 0.937 | 1 | 92 | 69 | 0 | 1 | 41 | 0.016 | 0.920 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_index_content 5.1.0` | Git | 1.132 | 1 | 94 | 71 | 0 | 1 | 42 | 0.026 | 1.105 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_object_completeness 1.1.0` | Git | 1.270 | 1 | 134 | 105 | 0 | 1 | 55 | 0.021 | 1.248 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_object_completeness 2.1.0` | Git | 1.277 | 1 | 134 | 105 | 0 | 1 | 55 | 0.024 | 1.252 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_object_completeness 3.1.0` | Git | 0.851 | 1 | 84 | 61 | 0 | 1 | 35 | 0.020 | 0.830 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_object_completeness 4.1.0` | Git | 1.276 | 1 | 135 | 106 | 0 | 1 | 56 | 0.021 | 1.254 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_overall_timeout 1.1.0` | Scale | 0.544 | 1 | 39 | 36 | 0 | 1 | 25 | 0.019 | 0.523 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_recovery_tips 1.1.0` | Git | 1.655 | 1 | 162 | 130 | 0 | 1 | 67 | 0.024 | 1.630 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_recovery_tips 2.1.0` | Git | 1.591 | 1 | 164 | 131 | 0 | 1 | 68 | 0.026 | 1.564 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_recovery_tips 3.1.0` | Git | 1.769 | 1 | 164 | 131 | 0 | 1 | 68 | 0.030 | 1.738 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_recovery_tips 4.1.0` | Git | 1.575 | 1 | 131 | 103 | 0 | 1 | 59 | 0.038 | 1.535 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_recovery_tips 5.1.0` | Git | 2.091 | 1 | 166 | 133 | 0 | 1 | 70 | 0.051 | 2.039 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_recovery_tips 6.1.0` | Git | 2.154 | 1 | 166 | 133 | 0 | 1 | 70 | 0.021 | 2.132 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_recovery_tips 7.1.0` | Git | 2.056 | 1 | 166 | 133 | 0 | 1 | 70 | 0.027 | 2.027 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_recovery_tips 8.1.0` | Git | 2.404 | 1 | 227 | 172 | 0 | 1 | 83 | 0.024 | 2.378 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_recovery_tips 9.1.0` | Git | 1.378 | 1 | 230 | 175 | 0 | 1 | 86 | 0.016 | 1.361 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_recovery_tips 10.1.0` | Git | 1.391 | 1 | 171 | 131 | 0 | 1 | 65 | 0.021 | 1.370 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_resume_preserves_proof 1.1.0` | Git | 2.970 | 1 | 358 | 249 | 6 | 1 | 97 | 0.046 | 2.922 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_seed_content 1.1.0` | Git | 3.541 | 1 | 148 | 116 | 0 | 1 | 55 | 0.065 | 3.454 | 0.000 | 0.022 | 0.000 |
| `C1105_Git_audit_seed_content 2.1.0` | Git | 2.003 | 1 | 153 | 120 | 0 | 1 | 57 | 0.031 | 1.970 | 0.000 | 0.003 | 0.000 |
| `C1105_Git_audit_seed_content 3.1.0` | Git | 1.390 | 1 | 194 | 157 | 0 | 1 | 88 | 0.019 | 1.370 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_seed_content 4.1.0` | Git | 1.376 | 1 | 156 | 123 | 0 | 1 | 60 | 0.032 | 1.342 | 0.000 | 0.002 | 0.000 |
| `C1105_Git_audit_seed_content 5.1.0` | Git | 0.778 | 1 | 81 | 59 | 0 | 1 | 33 | 0.020 | 0.757 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_seed_content 6.1.0` | Git | 1.029 | 1 | 81 | 59 | 0 | 1 | 33 | 0.022 | 1.006 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_seed_content 7.1.0` | Git | 0.897 | 1 | 83 | 60 | 0 | 1 | 33 | 0.020 | 0.876 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_seed_content 8.1.0` | Git | 1.174 | 1 | 95 | 70 | 0 | 1 | 41 | 0.022 | 1.151 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_seed_content 9.1.0` | Git | 0.990 | 1 | 95 | 71 | 0 | 1 | 42 | 0.027 | 0.962 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_seed_content 10.1.0` | Git | 0.867 | 1 | 90 | 67 | 0 | 1 | 39 | 0.018 | 0.849 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_seed_content 11.1.0` | Git | 0.947 | 1 | 89 | 66 | 0 | 1 | 38 | 0.023 | 0.923 | 0.000 | 0.001 | 0.000 |
| `C1105_Git_audit_volume_scale 1.1.0` | Scale | 240.344 | 1 | 15686 | 10149 | 0 | 1 | 4328 | 0.028 | 240.009 | 0.000 | 0.306 | 0.000 |
| `C1105_Jq_argv_forms_are_absent 1.1.0` | Main | 0.863 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.863 | 0.000 |
| `C1105_Jq_argv_forms_are_absent 2.1.0` | Main | 0.870 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.870 | 0.000 |
| `C1105_Jq_argv_limit 1.1.0` | Main | 1.574 | 1 | 10 | 8 | 2 | 0 | 0 | 0.021 | 0.338 | 0.000 | 1.215 | 0.000 |
| `C1105_Jq_argv_limit 2.1.0` | Main | 0.327 | 1 | 5 | 3 | 0 | 0 | 0 | 0.066 | 0.209 | 0.000 | 0.053 | 0.000 |
| `C1105_Jq_argv_limit 3.1.0` | Main | 1.264 | 1 | 20 | 15 | 2 | 0 | 0 | 0.089 | 1.134 | 0.000 | 0.041 | 0.000 |
| `C1105_Jq_file_forms_are_present 1.1.0` | Main | 0.867 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.867 | 0.000 |
| `C1105_Jq_file_forms_are_present 2.1.0` | Main | 0.864 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.864 | 0.000 |
| `C1105_Jq_file_forms_are_present 3.1.0` | Main | 0.864 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.864 | 0.000 |
| `C1105_Jq_file_forms_are_present 4.1.0` | Main | 0.866 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.866 | 0.000 |
| `C1105_Jq_file_forms_are_present 5.1.0` | Main | 0.868 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.868 | 0.000 |
| `C1105_Jq_file_forms_are_present 6.1.0` | Main | 0.864 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.864 | 0.000 |
| `C1105_Jq_file_forms_are_present 7.1.0` | Main | 0.862 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.862 | 0.000 |
| `C1105_Jq_file_forms_are_present 8.1.0` | Main | 0.862 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.862 | 0.000 |
| `C1105_Main_state_init_without_session_runner_refuses 1.1.0` | Main | 2.667 | 2 | 265 | 111 | 88 | 1 | 0 | 0.010 | 2.620 | 0.000 | 0.037 | 0.000 |
| `C1105_Redeploy_accepts_previous_generation_and_requires_new_bind 1.1.0` | Main | 127.755 | 6 | 6595 | 2962 | 1762 | 353 | 0 | 2.214 | 125.070 | 0.000 | 0.471 | 0.000 |
| `C1105_Relative_dry_run_refuses_before_removal 1.1.0` | Main | 4.774 | 4 | 316 | 136 | 96 | 1 | 0 | 0.021 | 4.702 | 0.000 | 0.051 | 0.000 |
| `C1105_Resume_digest_pins_previous_sha12 1.1.0` | Resume | 39.872 | 2 | 2545 | 1056 | 807 | 8 | 0 | 0.063 | 39.752 | 0.000 | 0.057 | 0.000 |
| `C1105_Resume_digest_pins_previous_sha12 2.1.0` | Resume | 1.132 | 2 | 59 | 34 | 13 | 1 | 0 | 0.017 | 1.072 | 0.000 | 0.043 | 0.000 |
| `C1105_Resume_digest_pins_previous_sha12 3.1.0` | Resume | 1.321 | 2 | 63 | 37 | 13 | 1 | 0 | 0.017 | 1.273 | 0.000 | 0.031 | 0.000 |
| `C1105_Resume_digest_pins_previous_sha12 4.1.0` | Resume | 47.988 | 4 | 2395 | 1011 | 794 | 20 | 0 | 0.222 | 47.698 | 0.000 | 0.067 | 0.000 |
| `C1105_Resume_extraction_is_closed 1.1.0` | Resume | 0.399 | 1 | 2 | 2 | 0 | 1 | 0 | 0.021 | 0.376 | 0.000 | 0.002 | 0.000 |
| `C1105_Resume_foreign_leftover_is_not_an_image_mismatch 1.1.0` | Resume | 34.178 | 4 | 1890 | 804 | 634 | 11 | 0 | 0.106 | 33.886 | 0.000 | 0.186 | 0.000 |
| `C1105_Resume_identity_refusals 1.1.0` | Resume | 84.326 | 24 | 7649 | 3277 | 2544 | 59 | 0 | 0.534 | 83.165 | 0.000 | 0.628 | 0.000 |
| `C1105_Resume_post_removal_census_tracks_open_work 1.1.0` | Census | 17.499 | 2 | 1202 | 504 | 400 | 4 | 0 | 0.061 | 17.351 | 0.000 | 0.088 | 0.000 |
| `C1105_Resume_post_removal_census_tracks_open_work 2.1.0` | Census | 15.475 | 2 | 1014 | 428 | 324 | 4 | 0 | 0.059 | 15.279 | 0.000 | 0.137 | 0.000 |
| `C1105_Resume_post_removal_census_tracks_open_work 3.1.0` ~ | Census | 84.093 | 4 | 4694 | 1967 | 1591 | 27 | 0 | 0.233 | 77.458 | 0.000 | 6.402 | 0.000 |
| `C1105_Resume_post_removal_census_tracks_open_work 4.1.0` | Census | 17.578 | 2 | 1390 | 580 | 476 | 4 | 0 | 0.030 | 17.496 | 0.000 | 0.052 | 0.000 |
| `C1105_Resume_post_removal_census_tracks_open_work_binding 1.1.0` | Census | 3.738 | 2 | 201 | 92 | 71 | 1 | 0 | 0.024 | 3.606 | 0.000 | 0.108 | 0.000 |
| `C1105_Resume_post_removal_census_tracks_open_work_binding 2.1.0` | Census | 11.888 | 2 | 1202 | 504 | 400 | 4 | 0 | 0.059 | 11.765 | 0.000 | 0.064 | 0.000 |
| `C1105_Resume_post_removal_census_tracks_open_work_binding 3.1.0` | Census | 1.431 | 2 | 154 | 73 | 52 | 1 | 0 | 0.019 | 1.367 | 0.000 | 0.046 | 0.000 |
| `C1105_Resume_post_removal_census_tracks_open_work_binding 4.1.0` | Census | 2.754 | 2 | 267 | 112 | 91 | 1 | 0 | 0.023 | 2.688 | 0.000 | 0.043 | 0.000 |
| `C1105_Resume_post_removal_census_tracks_open_work_binding 5.1.0` | Census | 3.377 | 2 | 355 | 148 | 127 | 1 | 0 | 0.024 | 3.297 | 0.000 | 0.057 | 0.000 |
| `C1105_Resume_post_removal_census_tracks_open_work_landing 1.1.0` | Census | 3.942 | 2 | 353 | 147 | 126 | 1 | 0 | 0.016 | 3.874 | 0.000 | 0.052 | 0.000 |
| `C1105_Resume_post_removal_census_tracks_open_work_landing 2.1.0` | Census | 14.208 | 2 | 1014 | 428 | 324 | 4 | 0 | 0.039 | 14.111 | 0.000 | 0.058 | 0.000 |
| `C1105_Resume_post_removal_census_tracks_open_work_landing 3.1.0` | Census | 6.873 | 2 | 371 | 156 | 134 | 1 | 0 | 0.022 | 5.793 | 1.000 | 0.057 | 0.000 |
| `C1105_Resume_post_removal_census_tracks_open_work_landing 4.1.0` | Census | 20.499 | 2 | 1306 | 544 | 440 | 4 | 0 | 0.034 | 20.402 | 0.000 | 0.063 | 0.000 |
| `C1105_Resume_post_removal_census_tracks_open_work_landing 5.1.0` | Census | 18.141 | 2 | 1255 | 529 | 419 | 4 | 0 | 0.026 | 18.066 | 0.000 | 0.049 | 0.000 |
| `C1105_Resume_state_init_image_follows_the_journal 1.1.0` | Resume | 22.156 | 4 | 1431 | 622 | 466 | 11 | 0 | 0.171 | 21.411 | 0.000 | 0.574 | 0.000 |
| `C1105_V218_dry_run_reaches_the_generation_line 1.1.0` | Main | 4.566 | 2 | 338 | 143 | 115 | 1 | 0 | 0.012 | 4.519 | 0.000 | 0.035 | 0.000 |
| `C1105_Verify_tmp_accepts_an_absent_pty_host 1.1.0` | Main | 1.199 | 2 | 18 | 12 | 0 | 2 | 0 | 0.094 | 1.059 | 0.000 | 0.046 | 0.000 |
| `C1105_Verify_tmp_accepts_an_absent_pty_host 2.1.0` | Main | 0.867 | 2 | 19 | 13 | 0 | 2 | 0 | 0.086 | 0.705 | 0.000 | 0.076 | 0.000 |
| `C1105_Verify_tmp_accepts_an_absent_pty_host 3.1.0` | Main | 1.066 | 2 | 19 | 13 | 0 | 2 | 0 | 0.057 | 0.971 | 0.000 | 0.038 | 0.000 |
| `C1105_Verify_tmp_accepts_an_absent_pty_host 4.1.0` | Main | 1.065 | 2 | 18 | 12 | 0 | 2 | 0 | 0.095 | 0.927 | 0.000 | 0.042 | 0.000 |
| `C1105_Verify_tmp_accepts_an_absent_pty_host 5.1.0` | Main | 0.898 | 2 | 18 | 12 | 0 | 2 | 0 | 0.045 | 0.697 | 0.000 | 0.157 | 0.000 |
| `C1105_Verify_tmp_accepts_an_absent_pty_host 6.1.0` | Main | 0.855 | 2 | 18 | 12 | 0 | 2 | 0 | 0.037 | 0.771 | 0.000 | 0.047 | 0.000 |
| `C1105_Verify_tmp_accepts_an_absent_pty_host 7.1.0` | Main | 0.691 | 2 | 18 | 12 | 0 | 2 | 0 | 0.060 | 0.600 | 0.000 | 0.031 | 0.000 |
| `C1105_Verify_tmp_accepts_an_absent_pty_host 8.1.0` | Main | 0.801 | 2 | 15 | 9 | 0 | 1 | 0 | 0.050 | 0.719 | 0.000 | 0.032 | 0.000 |
| `C1105_Verify_tmp_accepts_an_absent_pty_host 9.1.0` | Main | 0.527 | 2 | 17 | 11 | 0 | 2 | 0 | 0.018 | 0.483 | 0.000 | 0.026 | 0.000 |
| `C1105_Verify_tmp_accepts_an_absent_pty_host 10.1.0` | Main | 0.614 | 2 | 19 | 13 | 0 | 2 | 0 | 0.039 | 0.548 | 0.000 | 0.027 | 0.000 |
| `C1168_Rollout_docs_keep_redeploy_while_temp_holds_the_shared_store 1.1.0` | Other | 0.745 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.745 | 0.000 |
| `C1168_State_init_owns_a_dangling_symlink 1.1.0` | Other | 0.639 | 1 | 80 | 79 | 0 | 0 | 0 | 0.018 | 0.619 | 0.000 | 0.003 | 0.000 |
| `C1168_State_init_refuses_a_persistent_chown_error 1.1.0` | Other | 0.517 | 1 | 78 | 78 | 0 | 0 | 0 | 0.015 | 0.500 | 0.000 | 0.002 | 0.000 |
| `C1168_State_init_tolerates_a_file_deleted_mid_walk 1.1.0` | Other | 0.643 | 1 | 93 | 93 | 0 | 0 | 0 | 0.012 | 0.629 | 0.000 | 0.002 | 0.000 |
| `C1189_Fixture_escape_link_is_removed_after_pc08_and_on_exit 1.1.0` | OtherFixture | 51.330 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 51.330 | 0.000 |
| `C1189_Fixture_npm_integrity_does_not_call_host_pwsh 1.1.0` | OtherFixture | 0.018 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.018 | 0.000 |
| `C1189_Fixture_package_zip_does_not_call_host_pwsh 1.1.0` | OtherFixture | 0.186 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.186 | 0.000 |
| `C1191_Fixture_exit_removes_owned_workspace_without_host_sudo 1.1.0` | OtherFixture | 61.191 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 61.191 | 0.000 |
| `C1191_Fixture_failure_records_unhandled_exit_without_seed_receipt 1.1.0` | OtherFixture | 0.211 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.211 | 0.000 |
| `C1191_Lock_probe_is_created_before_uid_handoff 1.1.0` | OtherFixture | 19.160 | 1 | 339 | 204 | 0 | 0 | 0 | 0.018 | 19.087 | 0.051 | 0.005 | 17.012 |
| `C1192_Acquisition_unknown_ownership_retains_registration_and_residue 1.1.0` | Ownership | 29.052 | 1 | 845 | 647 | 4 | 0 | 0 | 0.028 | 29.022 | 0.000 | 0.002 | 19.372 |
| `C1192_Apphost_mask_is_an_empty_exact_volume_mount 1.1.0` | OtherFixture | 39.715 | 1 | 1350 | 710 | 0 | 0 | 0 | 0.124 | 39.023 | 0.565 | 0.003 | 17.778 |
| `C1192_Cleanup_cache_requires_positive_absence 1.1.0` **Timeout** | Cleanup | 120.792 | 1 | 7683 | 5053 | 11 | 0 | 0 | 0.064 | 118.852 | 1.868 | 0.008 | 29.898 |
| `C1192_Cleanup_consumer_requires_positive_absence 1.1.0` **Timeout** | Cleanup | 120.690 | 1 | 8116 | 5673 | 9 | 0 | 0 | 0.064 | 119.402 | 1.219 | 0.005 | 26.989 |
| `C1192_Cleanup_helper_requires_positive_absence 1.1.0` **Timeout** | Cleanup | 120.657 | 1 | 7874 | 5243 | 11 | 0 | 0 | 0.090 | 119.006 | 1.554 | 0.006 | 28.665 |
| `C1192_Cleanup_mask_requires_positive_absence 1.1.0` **Timeout** | Cleanup | 120.655 | 1 | 7384 | 4848 | 10 | 0 | 0 | 0.078 | 119.051 | 1.511 | 0.015 | 32.065 |
| `C1192_Cleanup_masked_requires_positive_absence 1.1.0` **Timeout** | Cleanup | 120.540 | 1 | 7522 | 5079 | 9 | 0 | 0 | 0.048 | 119.312 | 1.159 | 0.021 | 29.950 |
| `C1192_Cleanup_network_requires_positive_absence 1.1.0` | Cleanup | 106.288 | 1 | 9197 | 5943 | 14 | 0 | 0 | 0.073 | 104.759 | 1.453 | 0.003 | 15.200 |
| `C1192_Cleanup_releases_only_registered_current_run_resources 1.1.0` | Ownership | 39.446 | 1 | 752 | 566 | 0 | 0 | 0 | 0.033 | 39.409 | 0.000 | 0.004 | 31.105 |
| `C1192_Cleanup_work_requires_positive_absence 1.1.0` **Timeout** | Cleanup | 120.592 | 1 | 7459 | 4893 | 10 | 0 | 0 | 0.069 | 118.645 | 1.874 | 0.004 | 31.420 |
| `C1192_Daemon_loss_after_compose_refuses_success 1.1.0` | Cleanup | 27.203 | 1 | 1068 | 876 | 1 | 0 | 0 | 0.014 | 27.036 | 0.150 | 0.002 | 18.386 |
| `C1192_Evidence_export_preserves_fixture_roster_without_payloads 1.1.0` | OtherFixture | 31.476 | 1 | 1042 | 823 | 0 | 0 | 0 | 0.047 | 31.376 | 0.050 | 0.003 | 24.487 |
| `C1192_Finalization_precedes_success_and_preserves_primary_failure 1.1.0` | Cleanup | 62.452 | 1 | 5383 | 3312 | 0 | 0 | 0 | 0.084 | 61.150 | 1.203 | 0.014 | 20.222 |
| `C1192_Fixture_has_no_host_payload_tree_or_payload_bind 1.1.0` | OtherFixture | 61.847 | 2 | 8113 | 4225 | 115 | 0 | 0 | 1.180 | 46.506 | 0.000 | 14.161 | 0.000 |
| `C1192_Fixture_seed_and_rerun_keep_payloads_in_volume 1.1.0` | OtherFixture | 23.355 | 1 | 262 | 167 | 0 | 0 | 0 | 0.041 | 23.212 | 0.100 | 0.002 | 20.371 |
| `C1192_Foreign_volume_is_refused_after_create 1.1.0` | Ownership | 30.880 | 1 | 182 | 138 | 0 | 0 | 0 | 0.011 | 30.865 | 0.000 | 0.004 | 28.280 |
| `C1192_Harness_cleanup_refuses_ancestor_swap 1.1.0` | OtherFixture | 0.218 | 1 | 34 | 28 | 0 | 0 | 0 | 0.023 | 0.192 | 0.000 | 0.003 | 0.000 |
| `C1192_Harness_cleanup_stays_inside_its_private_directory 1.1.0` | OtherFixture | 37.087 | 1 | 785 | 438 | 0 | 0 | 0 | 0.133 | 36.897 | 0.053 | 0.005 | 24.770 |
| `C1192_Helper_argv_keeps_discarded_env_file_visible 1.1.0` | OtherFixture | 28.001 | 1 | 234 | 148 | 0 | 0 | 0 | 0.033 | 27.712 | 0.255 | 0.002 | 23.362 |
| `C1192_Lock_probe_distinguishes_shared_and_private_scratch 1.1.0` | OtherFixture | 28.684 | 1 | 1203 | 741 | 0 | 0 | 0 | 0.013 | 27.698 | 0.970 | 0.003 | 22.059 |
| `C1192_Npm_seed_install_and_refill_use_work_volume 1.1.0` | OtherFixture | 29.617 | 1 | 828 | 442 | 0 | 0 | 0 | 0.038 | 29.396 | 0.179 | 0.005 | 22.698 |
| `C1192_Npm_volume_sentinel_and_empty_cache_miss_are_observed 1.1.0` | OtherFixture | 22.549 | 1 | 605 | 351 | 0 | 0 | 0 | 0.014 | 21.881 | 0.652 | 0.002 | 16.433 |
| `C1192_Partial_workspace_acquisition_is_cleaned 1.1.0` | Ownership | 58.374 | 1 | 2148 | 1335 | 0 | 0 | 0 | 0.049 | 57.767 | 0.552 | 0.006 | 33.435 |
| `C1192_Race_barriers_observe_volume_state 1.1.0` | OtherFixture | 40.889 | 1 | 2587 | 1662 | 0 | 0 | 0 | 0.012 | 38.441 | 2.421 | 0.015 | 21.532 |
| `C1192_Race_programs_and_feed_share_the_work_volume 1.1.0` | OtherFixture | 42.721 | 1 | 1484 | 829 | 0 | 0 | 0 | 0.131 | 41.467 | 1.121 | 0.002 | 23.296 |
| `C1192_Real_cache_cases_keep_the_host_payload_backend 1.1.0` | OtherFixture | 22.617 | 1 | 426 | 245 | 0 | 0 | 0 | 0.014 | 22.501 | 0.100 | 0.002 | 19.591 |
| `C1192_Recovery_controls_validate_volume_bytes_modes_and_manifest 1.1.0` | OtherFixture | 33.490 | 1 | 4136 | 2635 | 21 | 0 | 0 | 0.161 | 33.327 | 0.000 | 0.002 | 0.000 |
| `C1192_Summary_validator_runs_under_the_production_interpreter 1.1.0` | OtherFixture | 0.084 | 1 | 19 | 13 | 0 | 0 | 0 | 0.011 | 0.072 | 0.000 | 0.002 | 0.000 |
| `C1192_Toxic_probe_stays_in_work_volume 1.1.0` | OtherFixture | 30.461 | 1 | 310 | 200 | 0 | 0 | 0 | 0.025 | 30.150 | 0.280 | 0.006 | 25.840 |
| `C1192_Volume_transfer_preserves_metadata_and_refuses_partial_copy 1.1.0` | OtherFixture | 31.183 | 1 | 614 | 388 | 0 | 0 | 0 | 0.034 | 30.581 | 0.566 | 0.001 | 23.265 |
| `C1192_Workspace_registration_is_absent_only_and_survives_prepare 1.1.0` | Ownership | 38.600 | 1 | 764 | 417 | 0 | 0 | 0 | 0.130 | 38.217 | 0.252 | 0.002 | 29.331 |
| `C1193_Fixture_exit_trap_copies_race_logs_before_tree_removal 1.1.0` | OtherFixture | 0.001 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.001 | 0.000 |
| `C1193_Fixture_log_copy_skips_symlinks_and_copies_regular_files 1.1.0` | OtherFixture | 1.678 | 1 | 298 | 254 | 0 | 0 | 0 | 0.028 | 1.647 | 0.000 | 0.002 | 0.000 |
| `C1193_Lock_probe_passes_home_and_nuget_scratch 1.1.0` | OtherFixture | 0.196 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.196 | 0.000 |
| `C1194_Fixture_budget_scale_refuses_empty_observation 1.1.0` | OtherFixture | 0.123 | 1 | 35 | 11 | 0 | 0 | 0 | 0.018 | 0.103 | 0.000 | 0.002 | 0.000 |
| `C1194_Fixture_prune_scales_budget_outside_arithmetic_substitution 1.1.0` | OtherFixture | 0.052 | 1 | 6 | 5 | 0 | 0 | 0 | 0.013 | 0.036 | 0.000 | 0.004 | 0.000 |
| `C1195_Fixture_import_chmod_restores_volume_root 1.1.0` | OtherFixture | 0.150 | 1 | 16 | 16 | 0 | 0 | 0 | 0.026 | 0.122 | 0.000 | 0.002 | 0.000 |
| `C1195_Retention_probe_is_app_uid_and_does_not_copy_image_content 1.1.0` | OtherFixture | 22.491 | 1 | 575 | 342 | 0 | 0 | 0 | 0.010 | 22.478 | 0.000 | 0.003 | 19.209 |
| `C1195_Seed_import_chmod_restores_volume_root 1.1.0` | OtherFixture | 0.163 | 1 | 20 | 20 | 0 | 0 | 0 | 0.022 | 0.138 | 0.000 | 0.003 | 0.000 |
| `C1197_Post_removal_compare_accepts_temp_churn_and_refuses_bound_work 1.1.0` | Census | 1.321 | 1 | 214 | 111 | 82 | 0 | 0 | 0.007 | 1.306 | 0.000 | 0.008 | 0.000 |
| `C1207_Compose_teardown_requires_recorded_positive_absence 1.1.0` | Cleanup | 30.127 | 1 | 1607 | 1128 | 1 | 0 | 0 | 0.016 | 30.008 | 0.100 | 0.003 | 17.314 |
| `C1207_Compose_teardown_requires_recorded_positive_absence 2.1.0` | Cleanup | 43.376 | 1 | 1760 | 1266 | 1 | 0 | 0 | 0.018 | 43.205 | 0.150 | 0.002 | 23.824 |
| `C1207_Compose_teardown_requires_recorded_positive_absence 3.1.0` | Cleanup | 41.700 | 1 | 1522 | 1049 | 1 | 0 | 0 | 0.019 | 41.477 | 0.203 | 0.001 | 22.391 |
| `C1207_Compose_teardown_requires_recorded_positive_absence 4.1.0` | Cleanup | 42.349 | 1 | 1538 | 1054 | 1 | 0 | 0 | 0.016 | 42.128 | 0.200 | 0.004 | 24.303 |
| `C1207_Compose_teardown_requires_recorded_positive_absence 5.1.0` | Cleanup | 42.300 | 1 | 1406 | 920 | 1 | 0 | 0 | 0.019 | 42.228 | 0.050 | 0.002 | 25.389 |
| `C1208_Acquired_objects_are_removed 1.1.0` | Ownership | 30.481 | 1 | 584 | 327 | 0 | 0 | 0 | 0.024 | 30.305 | 0.150 | 0.002 | 26.792 |
| `C1208_Confirmed_absent_network_record_is_cleared 1.1.0` | Ownership | 20.201 | 1 | 121 | 95 | 0 | 0 | 0 | 0.012 | 20.187 | 0.000 | 0.002 | 19.387 |
| `C1208_Create_publication_refuses_link_without_writing_victim 1.1.0` | Metadata | 18.760 | 1 | 77 | 56 | 0 | 0 | 0 | 0.011 | 18.698 | 0.050 | 0.001 | 18.440 |
| `C1208_Create_publication_refuses_link_without_writing_victim 2.1.0` | Metadata | 19.244 | 1 | 71 | 49 | 0 | 0 | 0 | 0.010 | 19.231 | 0.000 | 0.003 | 18.884 |
| `C1208_Create_publication_refuses_link_without_writing_victim 3.1.0` | Metadata | 19.401 | 1 | 66 | 49 | 0 | 0 | 0 | 0.021 | 19.379 | 0.000 | 0.001 | 18.938 |
| `C1208_Create_publication_refuses_link_without_writing_victim 4.1.0` | Metadata | 19.076 | 1 | 68 | 51 | 0 | 0 | 0 | 0.036 | 19.039 | 0.000 | 0.001 | 18.692 |
| `C1208_Dangling_network_record_retains_residue 1.1.0` | Ownership | 32.251 | 1 | 175 | 145 | 0 | 0 | 0 | 0.018 | 32.230 | 0.000 | 0.003 | 28.241 |
| `C1208_Deadline_fixture_keeps_required_logs_and_omits_unrelated_setup 1.1.0` | Ownership | 24.024 | 1 | 750 | 468 | 0 | 0 | 0 | 0.024 | 23.497 | 0.501 | 0.002 | 16.524 |
| `C1208_Fingerprint_acquisition_refuses_unowned_paths 1.1.0` | Metadata | 21.155 | 1 | 104 | 82 | 0 | 0 | 0 | 0.011 | 21.142 | 0.000 | 0.002 | 20.328 |
| `C1208_Fingerprint_acquisition_refuses_unowned_paths 2.1.0` | Metadata | 19.921 | 1 | 104 | 82 | 0 | 0 | 0 | 0.012 | 19.908 | 0.000 | 0.001 | 18.965 |
| `C1208_Fingerprint_acquisition_refuses_unowned_paths 3.1.0` | Metadata | 18.521 | 1 | 103 | 81 | 0 | 0 | 0 | 0.012 | 18.508 | 0.000 | 0.001 | 17.060 |
| `C1208_Fingerprint_acquisition_refuses_unowned_paths 4.1.0` | Metadata | 20.236 | 1 | 103 | 81 | 0 | 0 | 0 | 0.012 | 20.222 | 0.000 | 0.002 | 19.610 |
| `C1208_Fingerprint_acquisition_refuses_unowned_paths 5.1.0` | Metadata | 20.513 | 1 | 133 | 101 | 0 | 0 | 0 | 0.027 | 20.434 | 0.050 | 0.001 | 19.662 |
| `C1208_Fingerprint_acquisition_refuses_unowned_paths 6.1.0` | Metadata | 29.738 | 1 | 141 | 109 | 0 | 0 | 0 | 0.026 | 29.660 | 0.050 | 0.002 | 27.969 |
| `C1208_Fingerprint_acquisition_refuses_unowned_paths 7.1.0` | Metadata | 30.579 | 1 | 133 | 101 | 0 | 0 | 0 | 0.014 | 30.513 | 0.050 | 0.001 | 28.940 |
| `C1208_Fingerprint_acquisition_refuses_unowned_paths 8.1.0` | Metadata | 29.314 | 1 | 104 | 82 | 0 | 0 | 0 | 0.010 | 29.302 | 0.000 | 0.002 | 28.238 |
| `C1208_Fingerprint_acquisition_refuses_unowned_paths 9.1.0` | Metadata | 22.071 | 1 | 104 | 82 | 0 | 0 | 0 | 0.010 | 22.058 | 0.000 | 0.004 | 21.213 |
| `C1208_Fingerprint_acquisition_refuses_unowned_paths 10.1.0` | Metadata | 21.147 | 1 | 103 | 81 | 0 | 0 | 0 | 0.015 | 21.131 | 0.000 | 0.001 | 20.680 |
| `C1208_Fingerprint_acquisition_refuses_unowned_paths 11.1.0` | Metadata | 19.949 | 1 | 103 | 81 | 0 | 0 | 0 | 0.007 | 19.939 | 0.000 | 0.003 | 19.553 |
| `C1208_Fingerprint_acquisition_refuses_unowned_paths 12.1.0` | Metadata | 20.346 | 1 | 95 | 69 | 0 | 0 | 0 | 0.007 | 20.337 | 0.000 | 0.002 | 19.902 |
| `C1208_Foreign_cache_is_dropped_and_untouched 1.1.0` | Ownership | 24.893 | 1 | 143 | 113 | 0 | 0 | 0 | 0.026 | 24.865 | 0.000 | 0.002 | 23.859 |
| `C1208_Invalid_network_record_retains_text 1.1.0` | Ownership | 24.154 | 1 | 177 | 146 | 0 | 0 | 0 | 0.010 | 24.142 | 0.000 | 0.001 | 22.755 |
| `C1208_Legacy_container_replacement_is_untouched 1.1.0` | Ownership | 27.273 | 1 | 355 | 290 | 0 | 0 | 0 | 0.018 | 27.254 | 0.000 | 0.001 | 24.922 |
| `C1208_Legacy_network_replacement_is_untouched 1.1.0` | Ownership | 27.859 | 1 | 331 | 272 | 0 | 0 | 0 | 0.020 | 27.837 | 0.000 | 0.002 | 25.631 |
| `C1208_Legacy_owned_markers_are_migrated 1.1.0` | Ownership | 20.395 | 1 | 195 | 138 | 0 | 0 | 0 | 0.006 | 20.387 | 0.000 | 0.002 | 18.669 |
| `C1208_Metadata_writers_refuse_file_type_changes 1.1.0` | Metadata | 14.432 | 1 | 162 | 139 | 0 | 0 | 0 | 0.012 | 14.419 | 0.000 | 0.001 | 12.550 |
| `C1208_Metadata_writers_refuse_file_type_changes 2.1.0` | Metadata | 15.251 | 1 | 233 | 186 | 0 | 0 | 0 | 0.007 | 15.240 | 0.000 | 0.003 | 12.740 |
| `C1208_Metadata_writers_refuse_file_type_changes 3.1.0` | Metadata | 18.192 | 1 | 679 | 588 | 0 | 0 | 0 | 0.011 | 18.180 | 0.000 | 0.001 | 11.165 |
| `C1208_Metadata_writers_refuse_file_type_changes 4.1.0` | Metadata | 13.842 | 1 | 192 | 159 | 0 | 0 | 0 | 0.012 | 13.828 | 0.000 | 0.002 | 11.744 |
| `C1208_Metadata_writers_refuse_file_type_changes 5.1.0` | Metadata | 14.894 | 1 | 199 | 175 | 0 | 0 | 0 | 0.016 | 14.877 | 0.000 | 0.001 | 13.581 |
| `C1208_Metadata_writers_refuse_file_type_changes 6.1.0` | Metadata | 16.321 | 1 | 364 | 313 | 0 | 0 | 0 | 0.016 | 16.303 | 0.000 | 0.001 | 14.038 |
| `C1208_Metadata_writers_refuse_file_type_changes 7.1.0` | Metadata | 16.004 | 1 | 207 | 172 | 0 | 0 | 0 | 0.007 | 15.996 | 0.000 | 0.001 | 14.635 |
| `C1208_Metadata_writers_refuse_file_type_changes 8.1.0` | Metadata | 16.885 | 1 | 203 | 170 | 0 | 0 | 0 | 0.012 | 16.871 | 0.000 | 0.001 | 15.501 |
| `C1208_Metadata_writers_refuse_file_type_changes 9.1.0` | Metadata | 19.521 | 1 | 198 | 165 | 0 | 0 | 0 | 0.013 | 19.507 | 0.000 | 0.001 | 17.626 |
| `C1208_Metadata_writers_refuse_file_type_changes 10.1.0` | Metadata | 19.619 | 1 | 203 | 170 | 0 | 0 | 0 | 0.013 | 19.604 | 0.000 | 0.002 | 17.299 |
| `C1208_Metadata_writers_refuse_file_type_changes 11.1.0` | Metadata | 19.697 | 1 | 198 | 164 | 0 | 0 | 0 | 0.020 | 19.675 | 0.000 | 0.002 | 15.840 |
| `C1208_Model_inspection_reads_live_fields_without_external_reader_processes 1.1.0` | Ownership | 17.761 | 1 | 64 | 42 | 0 | 0 | 0 | 0.024 | 17.735 | 0.000 | 0.002 | 17.395 |
| `C1208_Owned_packages_registration_survives_production_controls 1.1.0` | Ownership | 34.785 | 1 | 329 | 220 | 0 | 0 | 0 | 0.025 | 34.758 | 0.000 | 0.002 | 30.500 |
| `C1208_Recorded_container_id_does_not_delete_replacement 1.1.0` | Ownership | 30.079 | 1 | 144 | 105 | 0 | 0 | 0 | 0.021 | 30.057 | 0.000 | 0.001 | 28.955 |
| `C1208_Recorded_container_inspect_failure_refuses_cleanup 1.1.0` | Ownership | 25.085 | 1 | 402 | 327 | 0 | 0 | 0 | 0.038 | 24.994 | 0.050 | 0.002 | 20.648 |
| `C1208_Recorded_creation_fingerprint_is_reverified 1.1.0` | Ownership | 75.569 | 3 | 612 | 454 | 0 | 0 | 0 | 0.043 | 75.422 | 0.100 | 0.003 | 69.492 |
| `C1208_Recorded_id_with_changed_labels_is_untouched 1.1.0` | Ownership | 81.138 | 3 | 601 | 454 | 0 | 0 | 0 | 0.046 | 80.785 | 0.301 | 0.005 | 74.157 |
| `C1208_Recorded_network_inspect_failure_refuses_cleanup 1.1.0` | Ownership | 29.993 | 1 | 177 | 144 | 0 | 0 | 0 | 0.011 | 29.980 | 0.000 | 0.002 | 27.733 |
| `C1208_Unacquired_roster_is_untouched 1.1.0` | Ownership | 26.953 | 1 | 126 | 101 | 0 | 0 | 0 | 0.026 | 26.925 | 0.000 | 0.002 | 26.180 |
| `C1208_Unknown_identity_retains_residue 1.1.0` | Ownership | 25.407 | 1 | 714 | 620 | 0 | 0 | 0 | 0.015 | 25.390 | 0.000 | 0.002 | 16.281 |
| `C1208_Update_publication_replaces_link_without_writing_victim 1.1.0` | Metadata | 18.164 | 1 | 82 | 59 | 0 | 0 | 0 | 0.014 | 18.147 | 0.000 | 0.003 | 16.669 |
| `C1208_Update_publication_replaces_link_without_writing_victim 2.1.0` | Metadata | 18.075 | 1 | 109 | 85 | 0 | 0 | 0 | 0.015 | 18.059 | 0.000 | 0.001 | 17.152 |
| `C1208_Update_publication_replaces_link_without_writing_victim 3.1.0` | Metadata | 18.752 | 1 | 75 | 58 | 0 | 0 | 0 | 0.023 | 18.728 | 0.000 | 0.001 | 18.054 |
| `C1208_Update_publication_replaces_link_without_writing_victim 4.1.0` | Metadata | 25.943 | 1 | 89 | 70 | 0 | 0 | 0 | 0.021 | 25.919 | 0.000 | 0.002 | 24.889 |
| `C1208_Update_publication_replaces_link_without_writing_victim 5.1.0` | Metadata | 26.314 | 1 | 89 | 70 | 0 | 0 | 0 | 0.026 | 26.287 | 0.000 | 0.001 | 25.278 |
| `C1208_Update_publication_replaces_link_without_writing_victim 6.1.0` | Metadata | 28.391 | 1 | 75 | 58 | 0 | 0 | 0 | 0.018 | 28.372 | 0.000 | 0.001 | 27.617 |
| `C1208_Update_publication_replaces_link_without_writing_victim 7.1.0` | Metadata | 29.543 | 1 | 79 | 61 | 0 | 0 | 0 | 0.018 | 29.523 | 0.000 | 0.002 | 28.895 |
| `C1208_Update_publication_replaces_link_without_writing_victim 8.1.0` | Metadata | 23.026 | 1 | 75 | 58 | 0 | 0 | 0 | 0.010 | 23.015 | 0.000 | 0.001 | 21.800 |
| `C1208_Update_publication_replaces_link_without_writing_victim 9.1.0` | Metadata | 23.724 | 1 | 75 | 58 | 0 | 0 | 0 | 0.006 | 23.717 | 0.000 | 0.001 | 22.525 |
| `C1208_Update_publication_replaces_link_without_writing_victim 10.1.0` | Metadata | 20.390 | 1 | 74 | 57 | 0 | 0 | 0 | 0.020 | 20.368 | 0.000 | 0.002 | 19.662 |
| `C1208_Update_publication_replaces_link_without_writing_victim 11.1.0` | Metadata | 23.578 | 1 | 74 | 57 | 0 | 0 | 0 | 0.015 | 23.561 | 0.000 | 0.002 | 22.792 |
| `C1208_Wrong_cidfile_preserves_foreign_container 1.1.0` | Ownership | 20.143 | 1 | 207 | 155 | 0 | 0 | 0 | 0.014 | 20.127 | 0.000 | 0.003 | 16.804 |
| `C1208_Wrong_helper_id_preserves_foreign_container 1.1.0` | Ownership | 29.856 | 1 | 184 | 147 | 0 | 0 | 0 | 0.013 | 29.842 | 0.000 | 0.001 | 28.694 |
| `C1208_Wrong_network_id_is_untouched 1.1.0` | Ownership | 28.667 | 1 | 142 | 111 | 0 | 0 | 0 | 0.017 | 28.649 | 0.000 | 0.001 | 26.886 |
| `C1316_Recycle_audit_cap_clears_the_standing_volume 1.1.0` | Other | 0.058 | 1 | 11 | 1 | 0 | 0 | 0 | 0.011 | 0.032 | 0.000 | 0.015 | 0.000 |
| `C1331_State_init_chowns_a_populated_tree_in_find_batches 1.1.0` | Other | 5.599 | 1 | 595 | 593 | 0 | 0 | 0 | 0.010 | 5.583 | 0.000 | 0.006 | 0.000 |
| `C1333_Npm_network_create_failure_reports_FixtureNpmNetworkFailed 1.1.0` | OtherFixture | 23.851 | 1 | 466 | 248 | 0 | 0 | 0 | 0.053 | 23.741 | 0.052 | 0.005 | 18.891 |
| `C1335_Mirror_owner_stamp_in_linked_admin 1.1.0` | Git | 1.426 | 1 | 223 | 169 | 0 | 1 | 78 | 0.020 | 1.404 | 0.000 | 0.002 | 0.000 |
| `C1335_Mirror_owner_stamp_in_linked_admin 2.1.0` | Git | 1.386 | 1 | 223 | 169 | 0 | 1 | 78 | 0.018 | 1.367 | 0.000 | 0.001 | 0.000 |
| `C1335_Mirror_owner_stamp_in_linked_admin 3.1.0` | Git | 1.867 | 1 | 173 | 130 | 0 | 1 | 68 | 0.031 | 1.834 | 0.000 | 0.002 | 0.000 |
| `C1335_Mirror_owner_stamp_in_linked_admin 4.1.0` | Git | 2.404 | 1 | 173 | 130 | 0 | 1 | 68 | 0.025 | 2.377 | 0.000 | 0.001 | 0.000 |
| `C1335_Mirror_owner_stamp_in_linked_admin 5.1.0` | Git | 1.888 | 1 | 171 | 128 | 0 | 1 | 68 | 0.025 | 1.861 | 0.000 | 0.001 | 0.000 |
| `C1335_Mirror_owner_stamp_in_linked_admin 6.1.0` | Git | 1.764 | 1 | 171 | 128 | 0 | 1 | 68 | 0.023 | 1.739 | 0.000 | 0.002 | 0.000 |
| `C1335_Mirror_owner_stamp_in_linked_admin 7.1.0` | Git | 2.814 | 1 | 172 | 129 | 0 | 1 | 68 | 0.041 | 2.767 | 0.000 | 0.006 | 0.000 |
| `C1335_Mirror_owner_stamp_in_linked_admin 8.1.0` | Git | 2.640 | 1 | 173 | 130 | 0 | 1 | 68 | 0.044 | 2.593 | 0.000 | 0.002 | 0.000 |
| `C1335_Mirror_owner_stamp_in_linked_admin 9.1.0` | Git | 1.798 | 1 | 115 | 88 | 0 | 1 | 48 | 0.015 | 1.780 | 0.000 | 0.003 | 0.000 |
| `C1335_Mirror_owner_stamp_in_linked_admin 10.1.0` | Git | 1.903 | 1 | 120 | 92 | 0 | 1 | 49 | 0.023 | 1.878 | 0.000 | 0.002 | 0.000 |
| `C1335_Mirror_owner_stamp_in_linked_admin 11.1.0` | Git | 4.275 | 1 | 171 | 128 | 0 | 1 | 68 | 0.068 | 4.184 | 0.000 | 0.023 | 0.000 |
| `C1335_Mirror_owner_stamp_in_linked_admin 12.1.0` | Git | 3.945 | 1 | 177 | 132 | 0 | 1 | 68 | 0.047 | 3.892 | 0.000 | 0.006 | 0.000 |
| `C1338_Retire_temp_dry_run_lists_exactly_the_temp_volumes 1.1.0` | Main | 12.116 | 4 | 1015 | 529 | 284 | 7 | 0 | 0.191 | 11.660 | 0.196 | 0.068 | 0.000 |
| `C1361_Host_census_tolerates_open_status_changes_between_list_and_detail 1.1.0` ~ | Census | 40.145 | 48 | 6974 | 2879 | 2831 | 0 | 0 | 0.401 | 39.365 | 0.000 | 0.380 | 0.000 |
| `C1361_Host_census_tolerates_open_status_changes_between_passes 1.1.0` ~ | Census | 73.204 | 58 | 13113 | 5337 | 5279 | 0 | 0 | 0.512 | 72.114 | 0.000 | 0.578 | 0.000 |
| `C1374_Host_census_recovers_transient_reads 1.1.0` | Census | 101.464 | 64 | 6551 | 2897 | 2256 | 0 | 0 | 0.816 | 98.545 | 0.000 | 2.103 | 0.000 |
| `C1514_Late_second_slot_still_observes_volume_go 1.1.0` | Signal | 38.647 | 1 | 1550 | 1123 | 0 | 0 | 0 | 0.025 | 35.549 | 3.071 | 0.003 | 26.951 |
| `C1697_Host_standing_census_compares_only_rows_bound_to_server2 1.1.0` ~ | Census | 7.073 | 8 | 1501 | 599 | 591 | 0 | 0 | 0.055 | 6.950 | 0.000 | 0.068 | 0.000 |
| `C1952_Temp_settings_preflight_uses_saved_readers_without_deploying 1.1.0` | Other | 0.222 | 1 | 23 | 14 | 0 | 0 | 0 | 0.013 | 0.201 | 0.000 | 0.008 | 0.000 |
| `C2803_State_init_skips_already_owned_paths 1.1.0` | Other | 0.460 | 1 | 51 | 50 | 0 | 0 | 0 | 0.011 | 0.448 | 0.000 | 0.002 | 0.000 |
| `C849_Build_slot_exit_is_FixtureBuildSlotTimeout 1.1.0` | Signal | 32.120 | 1 | 494 | 284 | 0 | 0 | 0 | 0.010 | 31.774 | 0.335 | 0.001 | 27.645 |
| `C849_Cache_cases_use_only_the_validated_host_lane 1.1.0` | Cache | 0.009 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.009 | 0.000 |
| `C849_Cache_prepare_is_idempotent_and_preserves_payloads 1.1.0` | Cache | 1.052 | 1 | 102 | 43 | 0 | 0 | 0 | 0.022 | 1.029 | 0.000 | 0.002 | 0.000 |
| `C849_Cache_prepare_refuses_foreign_or_unsafe_roots 1.1.0` | Cache | 0.646 | 2 | 118 | 42 | 0 | 0 | 0 | 0.038 | 0.603 | 0.000 | 0.005 | 0.000 |
| `C849_Cache_receipts_exclude_credentials_and_payloads 1.1.0` | Cache | 0.049 | 1 | 5 | 4 | 0 | 0 | 0 | 0.019 | 0.029 | 0.000 | 0.001 | 0.000 |
| `C849_Closure_preflight_names_a_missing_dependency 1.1.0` | Other | 1.815 | 14 | 231 | 105 | 0 | 0 | 0 | 0.159 | 1.627 | 0.000 | 0.029 | 0.000 |
| `C849_Cold_marker_reuse_writes_gate_receipts 1.1.0` | Cache | 1.575 | 2 | 93 | 50 | 14 | 0 | 0 | 0.043 | 1.522 | 0.000 | 0.010 | 0.000 |
| `C849_Delayed_slot_grant_still_starts_both_restores 1.1.0` | Signal | 56.386 | 1 | 7157 | 5052 | 0 | 0 | 0 | 0.020 | 37.765 | 18.598 | 0.002 | 26.315 |
| `C849_Deploy_ordering_contract_is_pinned 1.1.0` | Other | 0.756 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.756 | 0.000 |
| `C849_Deploy_prepares_and_verifies_before_acceptance 1.1.0` | Main | 56.895 | 13 | 5762 | 2864 | 1720 | 30 | 0 | 0.267 | 55.860 | 0.573 | 0.195 | 0.000 |
| `C849_Deploy_temp_names_saved_import_when_seed_is_missing 1.1.0` | Other | 0.571 | 1 | 37 | 13 | 0 | 0 | 0 | 0.019 | 0.551 | 0.000 | 0.002 | 0.000 |
| `C849_Deploy_temp_observes_inaccessible_docker_mountpoints_with_sudo 1.1.0` | Other | 2.198 | 1 | 113 | 37 | 0 | 0 | 0 | 0.008 | 2.156 | 0.000 | 0.034 | 0.000 |
| `C849_Docker_volume_paths_have_no_bare_host_reads 1.1.0` | Other | 5.432 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 5.432 | 0.000 |
| `C849_Driver_deadline_witness_does_not_require_mount_namespaces 1.1.0` | Signal | 26.911 | 1 | 374 | 235 | 0 | 0 | 0 | 0.046 | 26.782 | 0.081 | 0.002 | 22.543 |
| `C849_Driver_deadline_witness_does_not_require_mount_namespaces 2.1.0` | Signal | 33.328 | 1 | 404 | 265 | 0 | 0 | 0 | 0.019 | 31.426 | 1.882 | 0.002 | 24.515 |
| `C849_front_door_passes_every_full_case_name_to_the_invoker 1.1.0` | Other | 2.391 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 2.391 | 0.000 |
| `C849_Group_signal_contract_requires_the_handler_to_exit 1.1.0` | Signal | 0.581 | 1 | 16 | 3 | 0 | 0 | 0 | 0.012 | 0.566 | 0.000 | 0.003 | 0.000 |
| `C849_Group_signal_contract_requires_the_handler_to_exit 2.1.0` | Signal | 0.452 | 1 | 15 | 3 | 0 | 0 | 0 | 0.008 | 0.442 | 0.000 | 0.002 | 0.000 |
| `C849_Late_container_id_is_released_and_its_lease_deleted 1.1.0` | Signal | 26.956 | 1 | 978 | 572 | 0 | 0 | 0 | 0.037 | 25.896 | 1.021 | 0.002 | 22.170 |
| `C849_Prune_and_rollback_retain_roots_and_recovery 1.1.0` | Cache | 0.783 | 1 | 129 | 95 | 0 | 0 | 0 | 0.013 | 0.767 | 0.000 | 0.003 | 0.000 |
| `C849_Prune_preview_is_read_only_and_bounded 1.1.0` | Cache | 0.085 | 1 | 8 | 1 | 0 | 0 | 0 | 0.025 | 0.058 | 0.000 | 0.003 | 0.000 |
| `C849_Prune_refuses_stale_or_busy_authority 1.1.0` | Cache | 29.092 | 3 | 4161 | 2548 | 21 | 0 | 0 | 0.051 | 29.022 | 0.000 | 0.019 | 0.000 |
| `C849_Prune_routes_refuse_cold_marker_with_full_seed_reason 1.1.0` | Cache | 0.458 | 1 | 21 | 18 | 0 | 0 | 0 | 0.009 | 0.446 | 0.000 | 0.002 | 0.000 |
| `C849_Prune_routes_refuse_cold_marker_with_full_seed_reason 2.1.0` | Cache | 0.303 | 1 | 20 | 17 | 0 | 0 | 0 | 0.148 | 0.152 | 0.000 | 0.003 | 0.000 |
| `C849_Refused_fixture_releases_probes_without_waiting 1.1.0` | Signal | 28.883 | 1 | 1014 | 565 | 0 | 0 | 0 | 0.012 | 27.439 | 1.430 | 0.002 | 22.005 |
| `C849_Refused_launch_keeps_a_foreign_container_and_signals_release_proven_cids 1.1.0` **Timeout** | Signal | 120.295 | 1 | 6828 | 3483 | 0 | 0 | 0 | 0.088 | 109.270 | 10.929 | 0.009 | 22.006 |
| `C849_Retired_guard_refuses_docker_ps_errors 1.1.0` | Other | 0.067 | 1 | 5 | 3 | 0 | 0 | 0 | 0.016 | 0.049 | 0.000 | 0.002 | 0.000 |
| `C849_Saved_donor_archive_is_checked_and_imported_without_a_container 1.1.0` | Cache | 3.038 | 1 | 378 | 199 | 0 | 0 | 0 | 0.087 | 2.942 | 0.000 | 0.009 | 0.000 |
| `C849_Saved_donor_rejects_unsafe_archives_empty_payload_and_busy_counters 1.1.0` | Cache | 0.861 | 1 | 113 | 45 | 15 | 0 | 0 | 0.014 | 0.838 | 0.000 | 0.009 | 0.000 |
| `C849_Seed_publishes_complete_payloads_before_its_marker 1.1.0` | Cache | 1.084 | 5 | 106 | 44 | 0 | 0 | 0 | 0.088 | 0.819 | 0.000 | 0.178 | 0.000 |
| `C849_Seed_refuses_invalid_donors_and_partial_payloads 1.1.0` | Cache | 1.574 | 4 | 170 | 75 | 0 | 0 | 0 | 0.083 | 1.464 | 0.000 | 0.027 | 0.000 |
| `C849_Signal_during_exit_finishes_custody_cleanup 1.1.0` | Signal | 23.162 | 1 | 1012 | 483 | 0 | 0 | 0 | 0.018 | 22.270 | 0.872 | 0.002 | 17.662 |
| `C849_Signal_during_exit_finishes_custody_cleanup 2.1.0` | Signal | 25.990 | 1 | 1055 | 510 | 0 | 0 | 0 | 0.030 | 24.766 | 1.190 | 0.004 | 19.067 |
| `C875_Seed_removes_only_its_stage_on_exit 1.1.0` | Other | 0.285 | 1 | 38 | 15 | 0 | 0 | 0 | 0.021 | 0.244 | 0.000 | 0.019 | 0.000 |
| `C875_Seed_removes_only_its_stage_on_exit 2.1.0` | Other | 0.319 | 1 | 38 | 15 | 0 | 0 | 0 | 0.023 | 0.287 | 0.000 | 0.009 | 0.000 |
| `C875_Seed_removes_only_its_stage_on_exit 3.1.0` | Other | 0.285 | 1 | 38 | 15 | 0 | 0 | 0 | 0.022 | 0.257 | 0.000 | 0.006 | 0.000 |
| `C875_Seed_removes_only_its_stage_on_exit 4.1.0` | Other | 0.293 | 1 | 38 | 15 | 0 | 0 | 0 | 0.021 | 0.259 | 0.000 | 0.013 | 0.000 |
| `C875_Seed_removes_only_its_stage_on_exit 5.1.0` | Other | 0.304 | 1 | 38 | 15 | 0 | 0 | 0 | 0.023 | 0.271 | 0.000 | 0.010 | 0.000 |
| `C905_Linux_shell_finds_pwsh_when_installed 1.1.0` | Other | 0.001 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.001 | 0.000 |
| `C905_Missing_linux_pwsh_skips_the_pwsh_cases_before_a_script_block 1.1.0` | Other | 0.002 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.002 | 0.000 |
| `C912_Cold_cache_probe_requires_uid_writes_cleanup_and_bounded_exit 1.1.0` | Cache | 31.994 | 9 | 5672 | 2498 | 959 | 0 | 0 | 0.112 | 31.856 | 0.000 | 0.026 | 0.000 |
| `C912_Cold_exception_never_weakens_maintenance_or_donor_gates 1.1.0` | Cache | 0.010 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.010 | 0.000 |
| `C912_Cold_marker_has_distinct_validation_and_full_context_refusal 1.1.0` | Cache | 12.996 | 1 | 1891 | 895 | 282 | 0 | 0 | 0.032 | 12.956 | 0.000 | 0.008 | 0.000 |
| `C912_Cold_runner_verification_uses_mounts_and_writability_not_payloads 1.1.0` | Cache | 0.021 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.021 | 0.000 |
| `C912_Cold_seed_refuses_when_created_volume_disappears_before_init 1.1.0` | Cache | 0.744 | 1 | 138 | 60 | 22 | 0 | 0 | 0.009 | 0.730 | 0.000 | 0.005 | 0.000 |
| `C912_Cold_seed_with_unrelated_bind_initializes_only_three_labelled_roots 1.1.0` | Cache | 7.766 | 1 | 1619 | 712 | 284 | 0 | 0 | 0.018 | 7.746 | 0.000 | 0.002 | 0.000 |
| `C912_Cold_volumes_seed_accepts_busy_main_without_packages 1.1.0` | Cache | 55.537 | 8 | 11060 | 4916 | 1892 | 0 | 0 | 0.152 | 55.371 | 0.000 | 0.015 | 0.000 |
| `C912_Cold_volumes_seed_rechecks_initialization_and_probe_boundaries 1.1.0` | Cache | 38.602 | 9 | 7702 | 3384 | 1314 | 0 | 0 | 0.122 | 38.469 | 0.000 | 0.010 | 0.000 |
| `C912_Cold_volumes_seed_refuses_unknown_mounted_or_populated_targets 1.1.0` | Cache | 2.379 | 1 | 478 | 179 | 100 | 0 | 0 | 0.012 | 2.365 | 0.000 | 0.001 | 0.000 |
| `C913_Fixture_uses_owned_payloads_and_proven_absent_temp 1.1.0` | Cache | 39.737 | 1 | 2307 | 993 | 45 | 0 | 0 | 0.088 | 39.146 | 0.501 | 0.002 | 0.000 |
| `C913_Full_marker_binds_verified_recovery_before_publication 1.1.0` | Cache | 67.167 | 1 | 9198 | 4544 | 247 | 0 | 0 | 2.138 | 65.010 | 0.000 | 0.018 | 0.000 |
| `C913_Marker_versions_keep_legacy_full_and_cold_contracts_distinct 1.1.0` | Cache | 11.237 | 1 | 1543 | 1041 | 6 | 0 | 0 | 0.029 | 11.206 | 0.000 | 0.002 | 0.000 |
| `C913_Prune_validates_recovery_without_refilling_image_packs 1.1.0` | Cache | 74.195 | 1 | 14220 | 8466 | 102 | 0 | 0 | 0.222 | 73.951 | 0.000 | 0.022 | 0.000 |
| `C913_Receipts_reject_mixed_digest_types_and_false_smoke_claims 1.1.0` | Cache | 5.012 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 5.012 | 0.000 |
| `C913_Seed_accepts_complete_ordinary_packages_without_framework_packs 1.1.0` | Cache | 1.582 | 1 | 157 | 138 | 0 | 0 | 0 | 0.024 | 1.556 | 0.000 | 0.002 | 0.000 |
| `C944_All_cache_loop_variables_are_local 1.1.0` | Other | 6.698 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 6.698 | 0.000 |
| `C951_Cache_paths_refuse_symlinked_mountpoints_and_refusing_sudo 1.1.0` | Other | 0.107 | 1 | 16 | 7 | 0 | 0 | 0 | 0.014 | 0.092 | 0.000 | 0.001 | 0.000 |
| `C951_Cache_paths_refuse_symlinked_mountpoints_and_refusing_sudo 2.1.0` | Other | 0.068 | 1 | 7 | 6 | 0 | 0 | 0 | 0.013 | 0.053 | 0.000 | 0.002 | 0.000 |
| `C951_Cache_paths_refuse_symlinked_mountpoints_and_refusing_sudo 3.1.0` | Other | 0.119 | 1 | 14 | 5 | 0 | 0 | 0 | 0.022 | 0.095 | 0.000 | 0.002 | 0.000 |
| `C951_Cache_paths_refuse_symlinked_mountpoints_and_refusing_sudo 4.1.0` | Other | 0.080 | 1 | 6 | 5 | 0 | 0 | 0 | 0.007 | 0.071 | 0.000 | 0.002 | 0.000 |
| `C951_Cache_paths_refuse_symlinked_mountpoints_and_refusing_sudo 5.1.0` | Other | 0.126 | 1 | 15 | 6 | 0 | 0 | 0 | 0.015 | 0.110 | 0.000 | 0.002 | 0.000 |
| `C951_Cache_paths_refuse_symlinked_mountpoints_and_refusing_sudo 6.1.0` | Other | 0.114 | 1 | 6 | 5 | 0 | 0 | 0 | 0.025 | 0.088 | 0.000 | 0.001 | 0.000 |
| `C951_Cache_paths_refuse_symlinked_mountpoints_and_refusing_sudo 7.1.0` | Other | 0.138 | 1 | 16 | 7 | 0 | 0 | 0 | 0.021 | 0.113 | 0.000 | 0.004 | 0.000 |
| `C951_Cache_paths_refuse_symlinked_mountpoints_and_refusing_sudo 8.1.0` | Other | 0.067 | 1 | 7 | 6 | 0 | 0 | 0 | 0.014 | 0.050 | 0.000 | 0.002 | 0.000 |
| `C957_Scratch_mutation_controls_go_red_and_restore 1.1.0` | Other | 3.057 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 3.057 | 0.000 |
| `C957_Scratch_mutation_controls_go_red_and_restore 2.1.0` | Other | 0.324 | 2 | 35 | 14 | 0 | 0 | 0 | 0.025 | 0.182 | 0.000 | 0.117 | 0.000 |
| `C957_Scratch_mutation_controls_go_red_and_restore 3.1.0` | Other | 0.589 | 2 | 41 | 22 | 0 | 0 | 0 | 0.016 | 0.352 | 0.000 | 0.222 | 0.000 |
| `C973_Cold_helper_readers_resolve_current_main_after_seed_image_prune 1.1.0` | Cache | 2.607 | 1 | 178 | 155 | 0 | 0 | 0 | 0.032 | 2.564 | 0.000 | 0.011 | 0.000 |
| `C973_Cold_helper_readers_resolve_current_main_after_seed_image_prune 2.1.0` | Cache | 3.485 | 1 | 178 | 155 | 0 | 0 | 0 | 0.031 | 3.439 | 0.000 | 0.015 | 0.000 |
| `C973_Cold_helper_readers_resolve_current_main_after_seed_image_prune 3.1.0` | Cache | 3.324 | 1 | 178 | 155 | 0 | 0 | 0 | 0.026 | 3.285 | 0.000 | 0.013 | 0.000 |
| `C973_Cold_helper_readers_resolve_current_main_after_seed_image_prune 4.1.0` | Cache | 2.399 | 1 | 178 | 155 | 0 | 0 | 0 | 0.037 | 2.330 | 0.000 | 0.032 | 0.000 |
| `C973_Cold_helper_readers_resolve_current_main_after_seed_image_prune 5.1.0` | Cache | 3.809 | 1 | 178 | 155 | 0 | 0 | 0 | 0.078 | 3.676 | 0.000 | 0.054 | 0.000 |
| `C973_Cold_marker_readers_accept_pruned_seed_image_and_refuse_invalid_markers 1.1.0` | Cache | 7.491 | 1 | 657 | 410 | 6 | 0 | 0 | 0.153 | 7.329 | 0.000 | 0.009 | 0.000 |
| `C973_Cold_marker_readers_accept_pruned_seed_image_and_refuse_invalid_markers 2.1.0` | Cache | 7.597 | 1 | 661 | 423 | 6 | 0 | 0 | 0.176 | 7.410 | 0.000 | 0.011 | 0.000 |
| `C973_Cold_marker_readers_accept_pruned_seed_image_and_refuse_invalid_markers 3.1.0` | Cache | 6.207 | 1 | 661 | 423 | 6 | 0 | 0 | 0.142 | 6.053 | 0.000 | 0.013 | 0.000 |
| `C973_Cold_marker_readers_accept_pruned_seed_image_and_refuse_invalid_markers 4.1.0` | Cache | 5.936 | 1 | 654 | 395 | 98 | 0 | 0 | 0.066 | 5.854 | 0.000 | 0.017 | 0.000 |
| `C973_Cold_marker_readers_accept_pruned_seed_image_and_refuse_invalid_markers 5.1.0` | Cache | 6.240 | 1 | 663 | 421 | 8 | 0 | 0 | 0.138 | 6.087 | 0.000 | 0.016 | 0.000 |
| `C973_Cold_marker_readers_accept_pruned_seed_image_and_refuse_invalid_markers 6.1.0` | Cache | 6.736 | 1 | 673 | 422 | 8 | 0 | 0 | 0.553 | 6.161 | 0.000 | 0.022 | 0.000 |
| `C973_Prune_and_saved_donor_still_require_full_after_seed_image_prune 1.1.0` | Cache | 4.231 | 1 | 193 | 146 | 0 | 0 | 0 | 0.075 | 4.073 | 0.000 | 0.084 | 0.000 |
| `C976_Missing_helper_image_preserves_final_receipt_diagnosis 1.1.0` | Other | 0.176 | 1 | 18 | 10 | 0 | 0 | 0 | 0.012 | 0.156 | 0.000 | 0.008 | 0.000 |
| `C980_Linux_shell_rejects_unconverted_repo_root 1.1.0` | Other | 0.013 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.013 | 0.000 |
| `C980_Repo_root_assignment_converts_windows_paths 1.1.0` | Other | 1.476 | 16 | 256 | 128 | 0 | 0 | 0 | 0.133 | 1.317 | 0.000 | 0.027 | 0.000 |
| `C980_Repo_root_assignment_preserves_linux_bytes 1.1.0` | Other | 0.259 | 4 | 16 | 8 | 0 | 0 | 0 | 0.100 | 0.138 | 0.000 | 0.021 | 0.000 |
| `C980_Repo_root_conversion_failure_stops_before_body 1.1.0` | Other | 0.118 | 1 | 29 | 1 | 0 | 0 | 0 | 0.008 | 0.083 | 0.000 | 0.028 | 0.000 |
| `C997_Cache_budget_gate_uses_controlled_disk_readings 1.1.0` | Cache | 0.132 | 1 | 13 | 8 | 0 | 0 | 0 | 0.028 | 0.103 | 0.000 | 0.001 | 0.000 |
| `C997_Cache_budget_gate_uses_controlled_disk_readings 2.1.0` | Cache | 0.114 | 1 | 13 | 8 | 0 | 0 | 0 | 0.016 | 0.095 | 0.000 | 0.002 | 0.000 |
| `C997_Cache_budget_gate_uses_controlled_disk_readings 3.1.0` | Cache | 0.123 | 1 | 13 | 8 | 0 | 0 | 0 | 0.030 | 0.092 | 0.000 | 0.001 | 0.000 |
| `C997_Cache_budget_gate_uses_controlled_disk_readings 4.1.0` | Cache | 0.072 | 1 | 13 | 8 | 0 | 0 | 0 | 0.010 | 0.057 | 0.000 | 0.005 | 0.000 |
| `C997_Cache_budget_gate_uses_controlled_disk_readings 5.1.0` | Cache | 0.078 | 1 | 13 | 8 | 0 | 0 | 0 | 0.012 | 0.061 | 0.000 | 0.005 | 0.000 |
| `C997_Saved_donor_default_probe_remains_real 1.1.0` | Cache | 0.752 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.752 | 0.000 |
| `Child_project_is_run_scoped_and_distinct 1.1.0` | Other | 0.179 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.179 | 0.000 |
| `Custody_containment_case_measures_the_v1_path_as_the_app_uid 1.1.0` | Other | 0.052 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.052 | 0.000 |
| `Custody_containment_is_routed_to_the_remote_and_not_left_pending 1.1.0` | Other | 0.088 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.088 | 0.000 |
| `Custody_residue_counts_subdirectories_only 1.1.0` | Other | 0.047 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.047 | 0.000 |
| `Deploy_parent_codex_home_refuses_a_symlink_or_file_and_keeps_contents 1.1.0` | Other | 0.329 | 1 | 41 | 35 | 0 | 0 | 0 | 0.012 | 0.308 | 0.000 | 0.009 | 0.000 |
| `Deploy_parent_creates_the_codex_home_directory_without_reading_it 1.1.0` | Other | 0.434 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.434 | 0.000 |
| `Deploy_parent_creates_the_git_identity_file_without_overwriting 1.1.0` | Other | 0.799 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.799 | 0.000 |
| `Deploy_parent_creates_the_github_token_directory_without_reading_it 1.1.0` | Other | 0.386 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.386 | 0.000 |
| `Deploy_parent_phone_home_grep_matches_the_runners_registration_failure_template 1.1.0` | Other | 0.480 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.480 | 0.000 |
| `Deploy_parent_probes_the_phone_home_secret_as_the_app_uid 1.1.0` | Other | 0.456 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.456 | 0.000 |
| `Deploy_parent_refuses_a_git_identity_symlink_and_leaves_its_target_mode 1.1.0` | Other | 0.323 | 1 | 30 | 23 | 0 | 0 | 6 | 0.007 | 0.307 | 0.000 | 0.009 | 0.000 |
| `Deploy_parent_refuses_a_runner_whose_phone_home_keeps_failing 1.1.0` | Other | 0.565 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.565 | 0.000 |
| `Deploy_parent_retires_its_own_superseded_images 1.1.0` | Other | 0.561 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.561 | 0.000 |
| `Deploy_parent_seeds_a_fresh_runner_checkout_before_starting_the_runner 1.1.0` | Other | 0.366 | 1 | 42 | 32 | 0 | 0 | 6 | 0.009 | 0.351 | 0.000 | 0.005 | 0.000 |
| `Deploy_parent_seeds_or_verifies_runner_checkout 1.1.0` | Other | 0.672 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.672 | 0.000 |
| `Every_case_declares_a_lane 1.1.0` | Other | 0.406 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.406 | 0.000 |
| `Host_compose_uses_the_deployed_tag_not_this_runs_sha 1.1.0` | Other | 0.068 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.068 | 0.000 |
| `Host_daemon_is_never_pruned 1.1.0` | Other | 0.986 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.986 | 0.000 |
| `Host_lane_ownership_reset_never_enters_the_codex_home 1.1.0` | Other | 0.121 | 1 | 8 | 8 | 0 | 0 | 0 | 0.009 | 0.085 | 0.000 | 0.027 | 0.000 |
| `Lane_detection_separates_a_bare_host_from_the_runner 1.1.0` | Other | 0.371 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.371 | 0.000 |
| `Linux_custody_case_requires_the_linux_backend 1.1.0` | Other | 0.089 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.089 | 0.000 |
| `Nested_lane_never_uses_sudo_or_python 1.1.0` | Other | 0.908 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.908 | 0.000 |
| `Npm_cache_budget_is_4_GiB_at_every_observation 1.1.0` | Other | 0.142 | 1 | 12 | 7 | 0 | 0 | 0 | 0.023 | 0.115 | 0.000 | 0.004 | 0.000 |
| `Npm_cache_budget_is_4_GiB_at_every_observation 2.1.0` | Other | 0.119 | 1 | 12 | 7 | 0 | 0 | 0 | 0.009 | 0.107 | 0.000 | 0.003 | 0.000 |
| `Npm_cache_budget_is_4_GiB_at_every_observation 3.1.0` | Other | 0.072 | 1 | 8 | 6 | 0 | 0 | 0 | 0.015 | 0.054 | 0.000 | 0.003 | 0.000 |
| `Persistent_restart_ensures_the_identity_file_before_stopping_an_older_runner 1.1.0` | Other | 0.616 | 1 | 56 | 41 | 0 | 0 | 5 | 0.028 | 0.558 | 0.000 | 0.030 | 0.000 |
| `Retirement_is_anchored_on_the_run_scoped_prefix 1.1.0` | Other | 0.030 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.030 | 0.000 |
| `Scrub_covers_github_token_prefixes 1.1.0` | Other | 0.029 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.029 | 0.000 |
| `Smoke_deletes_its_branch 1.1.0` | Other | 0.056 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.056 | 0.000 |
| `Temp_deploy_uses_its_own_project_and_the_inspected_grok_store 1.1.0` | Other | 0.588 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.588 | 0.000 |
| `Temp_retire_requires_the_retired_receipt_and_downs_only_temp_volumes 1.1.0` | Other | 0.610 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.610 | 0.000 |
| `Testing_payload_expects_linux_backend_never_windows 1.1.0` | Other | 0.037 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.037 | 0.000 |

## V · RollingVolumeRecycleScriptTests

| Method and row | Area | Case | Roots | Starts | Execs | jq | node | git | Start | Work | Sleep | Other | Gap |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `C1008_Busy_routed_and_land_in_flight_refuse 1.1.0` | Wrapper | 1.170 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 1.170 | 0.000 |
| `C1008_Documentation_and_transport_pins_match 1.1.0` | Other | 0.452 | 2 | 12 | 7 | 0 | 0 | 0 | 0.020 | 0.328 | 0.000 | 0.105 | 0.000 |
| `C1008_Dry_run_preview_binds_a_dry_run_cleanup_receipt 1.1.0` | Images | 330.901 | 50 | 17683 | 8869 | 4260 | 683 | 319 | 4.752 | 317.146 | 4.350 | 4.653 | 0.000 |
| `C1008_Host_proof_admits_only_an_authenticated_private_origin 1.1.0` | Proof | 193.306 | 52 | 14570 | 8273 | 3049 | 470 | 477 | 2.831 | 186.141 | 3.898 | 0.437 | 0.000 |
| `C1008_Option_manifest_is_strict 1.1.0` | Other | 0.630 | 2 | 18 | 12 | 0 | 0 | 0 | 0.025 | 0.514 | 0.000 | 0.091 | 0.000 |
| `C1008_Present_or_unknown_temp_keeps_null_refusal 1.1.0` | Wrapper | 0.286 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.286 | 0.000 |
| `C1008_Preview_helper_removal_is_owned 1.1.0` | Signal | 72.108 | 10 | 2909 | 1469 | 725 | 101 | 0 | 0.868 | 54.642 | 16.388 | 0.209 | 0.000 |
| `C1008_Refusal_receipts_do_not_leak_secrets 1.1.0` | Main | 85.672 | 4 | 3379 | 1506 | 927 | 178 | 1 | 1.381 | 84.179 | 0.000 | 0.112 | 0.000 |
| `C1008_Retired_absent_null_is_accepted 1.1.0` | Main | 74.771 | 4 | 4829 | 2511 | 1208 | 233 | 0 | 1.227 | 72.881 | 0.587 | 0.076 | 0.000 |
| `C1008_Same_sha_and_partial_retries_are_safe 1.1.0` | Wrapper | 0.130 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.130 | 0.000 |
| `C1008_Transport_scripts_are_ascii 1.1.0` | Wrapper | 0.118 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.118 | 0.000 |
| `C1008_Wrapper_option_manifest_is_strict 1.1.0` | Wrapper | 0.062 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.062 | 0.000 |
| `C1008_Wrapper_refusal_receipts_do_not_leak_secrets 1.1.0` | Wrapper | 0.007 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.007 | 0.000 |
| `C1008_Wrapper_retired_absent_null_is_accepted 1.1.0` | Wrapper | 0.027 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.027 | 0.000 |
| `C1087_Census_filters_open_work_and_pending_lands 1.1.0` | Wrapper | 0.371 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.371 | 0.000 |
| `C1087_Check_census_phase_is_read_only 1.1.0` | Wrapper | 0.044 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.044 | 0.000 |
| `C1087_Project_resolves_by_repository_identity 1.1.0` | Wrapper | 0.206 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.206 | 0.000 |
| `C1087_Read_failures_name_their_cause 1.1.0` | Wrapper | 0.245 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.245 | 0.000 |
| `C1317_Census_tolerates_a_task_that_settles_without_a_land 1.1.0` | Census | 4.682 | 1 | 367 | 147 | 141 | 0 | 0 | 0.025 | 4.509 | 0.000 | 0.148 | 0.000 |
| `C1319_Census_tolerates_a_pass0_settled_task_that_leaves_before_pass1 1.1.0` | Census | 6.311 | 1 | 965 | 380 | 376 | 0 | 0 | 0.010 | 6.212 | 0.000 | 0.089 | 0.000 |
| `C1324_Census_tolerates_a_no_land_task_that_appears_in_pass1 1.1.0` | Census | 5.064 | 1 | 793 | 311 | 307 | 0 | 0 | 0.009 | 4.996 | 0.000 | 0.059 | 0.000 |
| `C1326_Census_refuses_a_land_timestamp_or_land_pending_appearance 1.1.0` | Census | 8.107 | 2 | 1026 | 406 | 401 | 0 | 0 | 0.022 | 8.000 | 0.000 | 0.085 | 0.000 |
| `C1353_Host_census_passes_off_runner_lands_and_waits_for_bound_lands 1.1.0` | Census | 14.310 | 1 | 1230 | 463 | 450 | 0 | 0 | 0.018 | 14.213 | 0.000 | 0.078 | 0.000 |
| `C1353_Wrapper_waits_for_a_bound_land_then_proceeds 1.1.0` | Wrapper | 0.067 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.067 | 0.000 |
| `C1361_Wrapper_census_tolerates_open_status_changes_between_list_and_detail 1.1.0` | Wrapper | 3.225 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 3.225 | 0.000 |
| `C1361_Wrapper_census_tolerates_open_status_changes_between_passes 1.1.0` | Wrapper | 0.415 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.415 | 0.000 |
| `C1371_Census_distinguishes_cross_read_count_drift_from_malformed_counts 1.1.0` ~ | Census | 167.586 | 44 | 27263 | 11034 | 10990 | 0 | 0 | 0.409 | 164.116 | 0.000 | 3.061 | 0.000 |
| `C1371_Post_removal_count_drift_does_not_abort 1.1.0` | Census | 98.313 | 7 | 7661 | 3200 | 3188 | 0 | 0 | 0.209 | 97.715 | 0.000 | 0.389 | 0.000 |
| `C1374_Wrapper_census_recovers_transient_reads 1.1.0` | Wrapper | 0.264 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.264 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 1.1.0` | Git | 5.648 | 1 | 158 | 122 | 0 | 1 | 55 | 0.042 | 5.604 | 0.000 | 0.002 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 2.1.0` | Git | 4.772 | 1 | 122 | 91 | 0 | 1 | 48 | 0.031 | 4.740 | 0.000 | 0.001 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 3.1.0` | Git | 3.741 | 1 | 118 | 88 | 0 | 1 | 48 | 0.145 | 3.594 | 0.000 | 0.002 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 4.1.0` | Git | 1.479 | 1 | 52 | 41 | 0 | 1 | 25 | 0.044 | 1.431 | 0.000 | 0.004 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 5.1.0` | Git | 4.927 | 1 | 125 | 93 | 0 | 1 | 49 | 0.047 | 4.877 | 0.000 | 0.002 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 6.1.0` | Git | 3.857 | 1 | 122 | 91 | 0 | 1 | 48 | 0.122 | 3.734 | 0.000 | 0.002 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 7.1.0` | Git | 1.231 | 1 | 52 | 41 | 0 | 1 | 25 | 0.047 | 1.183 | 0.000 | 0.001 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 8.1.0` | Git | 3.233 | 1 | 124 | 92 | 0 | 1 | 48 | 0.067 | 3.149 | 0.000 | 0.017 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 9.1.0` | Git | 2.258 | 1 | 125 | 93 | 0 | 1 | 48 | 0.039 | 2.217 | 0.000 | 0.002 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 10.1.0` | Git | 2.300 | 1 | 126 | 93 | 0 | 1 | 48 | 0.036 | 2.262 | 0.000 | 0.001 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 11.1.0` | Git | 1.921 | 1 | 122 | 91 | 0 | 1 | 48 | 0.045 | 1.873 | 0.000 | 0.002 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 12.1.0` | Git | 2.353 | 1 | 160 | 123 | 0 | 1 | 55 | 0.070 | 2.281 | 0.000 | 0.002 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 13.1.0` | Git | 2.801 | 1 | 171 | 128 | 0 | 1 | 68 | 0.035 | 2.763 | 0.000 | 0.003 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 14.1.0` | Git | 4.286 | 1 | 156 | 121 | 0 | 1 | 55 | 0.036 | 4.247 | 0.000 | 0.003 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 15.1.0` | Git | 1.318 | 1 | 61 | 49 | 0 | 1 | 33 | 0.024 | 1.291 | 0.000 | 0.002 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 16.1.0` | Git | 1.157 | 1 | 57 | 46 | 0 | 1 | 30 | 0.039 | 1.114 | 0.000 | 0.005 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 17.1.0` | Git | 1.991 | 1 | 52 | 41 | 0 | 1 | 25 | 0.060 | 1.929 | 0.000 | 0.001 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 18.1.0` | Git | 3.177 | 1 | 53 | 42 | 0 | 1 | 26 | 0.040 | 2.807 | 0.000 | 0.330 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 19.1.0` | Git | 2.721 | 1 | 133 | 98 | 0 | 1 | 48 | 0.034 | 2.686 | 0.000 | 0.002 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 20.1.0` | Git | 3.095 | 1 | 133 | 98 | 0 | 1 | 48 | 0.048 | 3.045 | 0.000 | 0.003 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 21.1.0` | Git | 2.491 | 1 | 131 | 98 | 0 | 1 | 48 | 0.028 | 2.460 | 0.000 | 0.002 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 22.1.0` | Git | 2.523 | 1 | 127 | 95 | 0 | 1 | 48 | 0.037 | 2.483 | 0.000 | 0.002 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 23.1.0` | Git | 2.010 | 1 | 52 | 41 | 0 | 1 | 25 | 0.052 | 1.956 | 0.000 | 0.002 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 24.1.0` | Git | 2.544 | 1 | 134 | 99 | 0 | 1 | 49 | 0.046 | 2.495 | 0.000 | 0.003 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 25.1.0` | Git | 3.401 | 1 | 133 | 98 | 0 | 1 | 48 | 0.035 | 3.356 | 0.000 | 0.010 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 26.1.0` | Git | 4.690 | 1 | 133 | 98 | 0 | 1 | 48 | 0.036 | 4.335 | 0.000 | 0.319 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 27.1.0` | Git | 4.937 | 1 | 135 | 99 | 0 | 1 | 48 | 0.039 | 4.464 | 0.000 | 0.434 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 28.1.0` | Git | 4.998 | 1 | 133 | 98 | 0 | 1 | 48 | 0.035 | 4.619 | 0.000 | 0.344 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 29.1.0` | Git | 4.998 | 1 | 134 | 99 | 0 | 1 | 48 | 0.085 | 4.437 | 0.000 | 0.476 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 30.1.0` | Git | 3.848 | 1 | 158 | 122 | 0 | 1 | 55 | 0.129 | 3.703 | 0.000 | 0.015 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 31.1.0` | Git | 5.347 | 1 | 158 | 122 | 0 | 1 | 55 | 0.054 | 4.904 | 0.000 | 0.390 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 32.1.0` | Git | 2.885 | 1 | 158 | 122 | 0 | 1 | 55 | 0.032 | 2.851 | 0.000 | 0.002 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 33.1.0` | Git | 2.697 | 1 | 158 | 122 | 0 | 1 | 55 | 0.072 | 2.623 | 0.000 | 0.002 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 34.1.0` | Git | 2.765 | 1 | 158 | 122 | 0 | 1 | 55 | 0.044 | 2.720 | 0.000 | 0.001 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 35.1.0` | Git | 2.682 | 1 | 158 | 122 | 0 | 1 | 55 | 0.045 | 2.634 | 0.000 | 0.003 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 36.1.0` | Git | 2.688 | 1 | 158 | 122 | 0 | 1 | 55 | 0.037 | 2.647 | 0.000 | 0.004 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 37.1.0` | Git | 2.231 | 1 | 158 | 122 | 0 | 1 | 55 | 0.031 | 2.198 | 0.000 | 0.002 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 38.1.0` | Git | 2.072 | 1 | 158 | 122 | 0 | 1 | 55 | 0.032 | 2.037 | 0.000 | 0.002 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 39.1.0` | Git | 2.050 | 1 | 158 | 122 | 0 | 1 | 55 | 0.023 | 2.025 | 0.000 | 0.002 | 0.000 |
| `C1594_Antiphon_evidence_gitdir 40.1.0` | Git | 2.080 | 1 | 150 | 117 | 0 | 1 | 55 | 0.040 | 2.038 | 0.000 | 0.002 | 0.000 |
| `C1594_Cross_sha_cleanup_image_binds_the_retired_temp 1.1.0` | Images | 374.089 | 41 | 19070 | 9627 | 4621 | 749 | 230 | 5.453 | 364.365 | 2.934 | 1.336 | 0.000 |
| `C1594_Disagreeing_cross_sha_images_refuse 1.1.0` | Images | 49.465 | 6 | 2056 | 1004 | 512 | 82 | 0 | 0.654 | 48.189 | 0.195 | 0.427 | 0.000 |
| `C1594_Older_retirement_receipt_is_ignored 1.1.0` | Images | 199.119 | 28 | 9074 | 4626 | 2048 | 328 | 268 | 2.897 | 193.437 | 2.179 | 0.605 | 0.000 |
| `C1693_Retire_temp_census_ignores_standing_runner_churn_between_passes 1.1.0` | Wrapper | 0.023 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.023 | 0.000 |
| `C1693_Retire_temp_census_ignores_standing_runner_churn_between_passes 2.1.0` | Wrapper | 0.020 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.020 | 0.000 |
| `C1697_Wrapper_standing_census_compares_only_rows_bound_to_server2 1.1.0` | Wrapper | 0.038 | 0 | 0 | 0 | 0 | 0 | 0 | 0.000 | 0.000 | 0.000 | 0.038 | 0.000 |
