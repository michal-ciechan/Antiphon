using Antiphon.Tests.TestHelpers;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Integration")]
[Category("Slow")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class CheckpointCrossShaParityTests : CheckpointTestBase
{
    [Test]
    [Timeout(180_000)]
    public void C2378_Warm_candidate_agrees_with_the_fresh_oracle(CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(OperatingSystem.IsWindows() ? 180 : 120));
        using var fixture = new CheckpointCrossShaParityFixture(TempDir());
        var run = fixture.Run(budget.Token);
        CheckpointCrossShaParityFixture.RequireWitnessControls(run);
    }
}
