# CARD-2909 unbound transcript transport controls

Original Code and landing owner `0a1f6459-90e9-45bc-8b96-c755431e7592`.
The caller commissions SourceLanding Mutation for the [transcript plan](../plans/2026-12-31-card-2909-transcripts.md).
Each candidate is pending. Use `tests/Antiphon.Server.PhoneHome.Tests` on the bound pack.
Record the indicated assertion failure, restore the source and run the same method green.

| ID | Temporary change | Exact filter | Expected red |
|---|---|---|---|
| PC-1 | In the runner event loop, send every ready transcript separately even on a negotiated socket. | `/*/*/PhoneHomeBackpressureTests/C2909_ready_burst_wire_cost_order_and_rollout` | The two small prompts before the large record travel separately. The split has four frames instead of three. |
| PC-2 | In the connect endpoint, decline the requested transcript subprotocol and its compression. | `/*/*/PhoneHomeBackpressureTests/C2909_negotiated_compressed_bundle_returns_credit_for_each_prompt` | The upgraded client sees a null subprotocol. |
| PC-3 | In the runner event loop, skip the additional credit reservation only when the batch already holds exactly one record. | `/*/*/PhoneHomeBackpressureTests/C2909_window_splits_ready_rows_before_a_barrier` | Both the count variant (3, 4096) and the byte variant (8, 1200) send three prompts in the array where only two fit. |
