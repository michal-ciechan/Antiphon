# CARD-2942 · ServerStack plan index

The [ServerStack plan](2027-01-02-serverstack-seams.md) covers the two script classes. Its [ground truth](2027-01-02-serverstack-seams.md#ground-truth) separates the existing C# deployment wrapper from the remote host scripts.

## Decisions

[D-1 through D-6](2027-01-02-serverstack-seams.md#decisions) define the logic, seam and real-executable projects. Start the [one-day slices](2027-01-02-serverstack-seams.md#delivery-in-slices-of-at-most-one-working-day) with the fixture extraction. Keep the [old path authoritative through the first rollout](2027-01-02-serverstack-seams.md#side-by-side-and-rollback).

## Performance budget

Use the [measured budget and first Linux selection](2027-01-02-serverstack-seams.md#performance-budget) and [per-test inventory](../../investigations/2027-01-02-card-2942-serverstack-timings.md). Seven timeouts remain open. TestDesign owns the checkpoint manifest.
