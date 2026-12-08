using System.Diagnostics;
using Antiphon.Tests.TestHelpers;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Integration")]
[Category("Slow")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class CheckpointCrossShaParityTests
{
    [Test]
    [Timeout(180_000)]
    public async Task C2378_Warm_candidate_agrees_with_the_fresh_oracle(CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(OperatingSystem.IsWindows() ? 180 : 120));
        var scope = new CheckpointTestScope();
        var scratch = scope.TempDir();
        CheckpointCrossShaParityFixture.Experiment? run = null;
        var status = "incomplete";
        try
        {
            using var fixture = new CheckpointCrossShaParityFixture(scratch);
            run = fixture.Run(budget.Token);
            CheckpointCrossShaParityFixture.RequireWitnessControls(run);
        }
        finally
        {
            var teardown = Stopwatch.StartNew();
            try
            {
                using var phase = TestTiming.BeginPhase(TestPhaseKind.FixtureTeardown, "parity-scope");
                await scope.DisposeAsync();
            }
            finally
            {
                if (run is not null)
                    CheckpointCrossShaParityFixture.WriteRecord(run, status, [], scratch, teardown.ElapsedMilliseconds);
            }
        }
    }
}
