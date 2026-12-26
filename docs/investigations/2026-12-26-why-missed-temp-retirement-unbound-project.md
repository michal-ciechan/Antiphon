# Why missed: unbound TEMP_PROJECT on the temp-retirement accept-loss check

## Introducing commit/card

introducing commit/card: b77fe6679e09cb1170e55017b03c5568281655be (CARD-2436 S2)

`c1609_accept_loss_enabled` compares `C1008_PROJECT` with bare `$TEMP_PROJECT`.
`c590-remote.sh` assigns `TEMP_PROJECT` before `retire-temp`. The exchange
refusal test sources `scripts/c1008-retirement.sh` alone under `set -u` and
does not. Inventory exit 3 or 4 reaches the new check and the shell aborts
before `c1008_refuse`.

## Approving reviews

The checkout has no CARD-2436 review task id. The plan's closed selection is
the checkpoint table plus Review's deferred `contracts` and
`input-delivery-uncertainty` rows (`ContractSnapshotTests`,
`AttentionServiceTests`). S2's volume witness is CP-4, scope the five
`VolumeRetirementApplyGateTests` methods, not `VolumeRetirementContentTests`:

`/*/*/VolumeRetirementApplyGateTests/(Protected_targets_refuse_postgres_volumes*)|(Accept_listed_loss_still_refuses_an_unknown_audit*)|(Scripted_apply_refuses_until_the_operation_token_matches*)|(State_volume_named_in_the_plan_is_refused_before_delete*)|(Valid_token_refuses_protected_names_and_keeps_host_state*)`

That fixture runs the full remote script, which has already assigned
`TEMP_PROJECT`.

## Outside the selection

`VolumeRetirementContentTests` is the impacted-classes row for
`scripts/c1008-retirement.sh`. It is not a merge row: the class is about 21
minutes and the merge session cap is 570s. Nightly's profile exclusions are
empty, and the class is in suite `antiphon`, but the overnight nightly is the
Windows checkout and `[NativeLinuxOnly]` skips every method there. The Windows
rc profile leaves the class out:

`tests/test-execution-policy.json` `profiles.rc.exclusions` platform `windows`,
suite `antiphon`, class `VolumeRetirementContentTests`.

The row it belongs to is that impacted-classes row. The method that fails is
`Exchange_inventory_refusal_names_its_check_and_detail_file`.

## Cheapest pre-land check

`scripts/c1008-retirement.sh` -> `/*/*/VolumeRetirementContentTests/Exchange_inventory_refusal_names_its_check_and_detail_file`

## Exemption

none
