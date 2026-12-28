# CARD-2144 unbound controls

The brief has zero numbered controls. These candidates await caller-commissioned SourceLanding Mutation on a bound pack. Use only the named method of PhoneHomeDeferredKillTests per cycle. Require the expected assertion failure, restore the source and run the method green.

| Candidate | Method | Mutation and expected observation |
|---|---|---|
| PC-1a | C2144_Operator_closes_only_the_stopping_generation | Omit operator closure of Stopping. The matching row stays live. |
| PC-1b | C2144_Operator_closes_only_the_stopping_generation | Drop the generation condition from CloseStoppingAsync. A replacement ends. |
| PC-2a | C2144_An_unowned_launch_stop_gets_one_intent_and_keeps_all_holds_until_proved | Move cancellation retry after the inventory guard. The offline intent is absent. |
| PC-2b | C2144_An_unowned_launch_stop_gets_one_intent_and_keeps_all_holds_until_proved | Ignore launch ownership. The second sweep records an intent too early. |
| PC-2c | C2144_An_unowned_launch_stop_gets_one_intent_and_keeps_all_holds_until_proved | Reduce the threshold to nine minutes. The recent stop gets an intent. |
| PC-2d | C2144_An_unowned_launch_stop_gets_one_intent_and_keeps_all_holds_until_proved | Exclude the deferred reason from IsPending. An empty inventory loses the live row. |
| PC-2e | C2144_An_unowned_launch_stop_gets_one_intent_and_keeps_all_holds_until_proved | Skip the owner-card update on closure. The offline claim remains. |
| PC-3a | C2144_An_unowned_launch_stop_gets_one_intent_and_keeps_all_holds_until_proved | Accept sessionGenerationV1 as evidence that kill stops launches. The changed-store legacy runner receives an ordinary kill. |
| PC-3b | C2144_An_unowned_launch_stop_gets_one_intent_and_keeps_all_holds_until_proved | Omit the new advertisement. The upgraded runner fails to receive its generation kill. |
| PC-4a | C2144_Release_audit_leaves_a_later_generation_alone | Use audit time for a direct release. The later live generation ends. |
| PC-4b | C2144_Release_audit_leaves_a_later_generation_alone | Limit the request-time guard to Created and Starting. The later Running and Stopping generations end. |
