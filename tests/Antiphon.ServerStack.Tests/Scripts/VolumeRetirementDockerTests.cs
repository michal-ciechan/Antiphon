using System.Text.RegularExpressions;
using Antiphon.TestSupport;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

// CARD-2788: provisional busy-host sample (seconds): setup 38, N1 72,
// N2 43, N3 148 before splitting into two independent operations.
[NativeLinuxOnly(NativeLinuxReason)]
[Timeout(330_000)]
[Category("Integration")]
[Category("Slow")]
[ClassDataSource<RecycleDockerEnvironment>(Shared = SharedType.PerTestSession)]
public sealed class VolumeRetirementDockerTests(RecycleDockerEnvironment environment)
{
    internal const string NativeLinuxReason = "CARD-1609: native Docker retirement witnesses require Linux inside the owned daemon; Windows skips explicitly.";

    [Test, ParallelLimiter<ProcessSpawnLimit>]
    public async Task Read_only_namespace_and_host_proof_are_real(CancellationToken cancellationToken)
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        await environment.RunAsync("N1", cancellationToken);
    }

    [Test, ParallelLimiter<ProcessSpawnLimit>]
    public async Task Replacement_and_concurrent_reference_block_delete(CancellationToken cancellationToken)
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        await environment.RunAsync("N2", cancellationToken);
    }

    [Test, ParallelLimiter<ProcessSpawnLimit>]
    public async Task Exact_deletion_and_crash_resume_preserve_other_volumes(CancellationToken cancellationToken)
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        await environment.RunAsync("N3", cancellationToken);
    }

    // Both crash cuts already run together. Keep the assembly's shell models
    // out of the timed preview, crash and resume sequence.
    [Test, NotInParallel, ParallelLimiter<ProcessSpawnLimit>]
    public async Task Replacement_and_unattributed_absence_refuse_resume(CancellationToken cancellationToken)
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        await environment.RunAsync("N3refusals", cancellationToken);
    }
}

// Construction does no IO: Windows reaches the first-statement gate before work.
// TUnit owns/disposes this shared source after the selected native methods.
public sealed partial class RecycleDockerEnvironment
{
    private const string NativeDriver = "scripts/fixtures/c1609-retirement-real-cases.mjs";
    private string? _root;

    public async Task RunAsync(string nativeCase, CancellationToken cancellationToken)
    {
        if (_root is null)
        {
            using var setup = TestTiming.BeginPhase(TestPhaseKind.FixtureSetup, "prepare");
            var session = await PrepareAsync(cancellationToken);
            var prepared = await DockerFixtureProcess.RunAsync(NativeDriver, ["--prepare", "--session", session], "native prepare", 45, cancellationToken);
            var match = Regex.Match(prepared.Output, @"(?m)^C1609_REAL_ROOT=(/tmp/c1609-real-[A-Za-z0-9]+)$");
            if (match.Success) _root = match.Groups[1].Value;
            prepared.Exit.ShouldBe(0, "native preparation is not an assertion-red witness: " + prepared.Output);
            _root.ShouldNotBeNull(prepared.Output);
        }
        string[] operations = nativeCase switch
        {
            "N2" => ["N2", "N2refs"],
            "N3" => ["N3", "N3afterrm"],
            "N3refusals" => ["N3refusals", "N3nointent"],
            _ => [nativeCase]
        };
        var seconds = nativeCase switch { "N2" => 90, "N1" => 150, _ => 210 };
        await Task.WhenAll(operations.Select(async operation =>
        {
            var result = await DockerFixtureProcess.RunAsync(NativeDriver, ["--case", operation, "--root", _root!], operation, seconds, cancellationToken);
            Console.WriteLine(result.Output);
            result.Exit.ShouldBe(0, operation + " production retirement witness: " + result.Output);
            result.Output.ShouldContain("C1609_NATIVE " + operation + " passed cleanup=absent");
        }));
    }

    private async Task CleanupNativeAsync()
    {
        if (_root is null) return;
        var cleaned = await DockerFixtureProcess.RunAsync(NativeDriver, ["--cleanup", "--root", _root], "native cleanup", 60, CancellationToken.None);
        Console.WriteLine(cleaned.Output);
        cleaned.Exit.ShouldBe(0, "owned native cleanup: " + cleaned.Output);
        cleaned.Output.ShouldContain("C1609_NATIVE session cleanup=absent");
        Directory.Delete(_root, recursive: true);
    }
}
