using System.Diagnostics;
using Antiphon.Tests.Scripts.Nightly;
using Antiphon.Tests.TestHelpers;
using Antiphon.TestSupport;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class BuildSlotHistoryCommandTests
{
    [Test]
    public async Task Csv_aligns_events_with_their_minute_and_leaves_missing_host_values_blank()
    {
        var (output, error) = await ExportAsync(csv: true);
        var rows = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        rows.Length.ShouldBe(4);
        rows[0].ShouldBe("minute_utc,at_utc,event,request_id,lease_id,label,wait_s,held_s,load1,cpu_pct,mem_available_mib");
        rows[1].ShouldEndWith(",99,98,97");
        rows[1].ShouldStartWith("2026-12-30T07:00:");
        rows[2].ShouldEndWith("\"granted, \"\"A\"\"\",91000000-0000-0000-0000-000000000001,92000000-0000-0000-0000-000000000001,other,7.5,,8,60,1024");
        rows[3].ShouldEndWith(",build,,64,,,");
        output.ShouldNotContain("private-argument");
        error.ShouldContain("dropped events: 17");
    }

    [Test]
    public async Task Table_hides_legacy_command_arguments_and_reports_loss()
    {
        var (output, error) = await ExportAsync(csv: false);
        output.ShouldNotContain("private-argument");
        output.ShouldNotContain("Disk");
        output.ShouldNotContain("Device");
        output.ShouldContain("other");
        output.ShouldContain("build");
        error.ShouldContain("dropped events: 17");
    }

    private static async Task<(string Output, string Error)> ExportAsync(bool csv)
    {
        using var broker = LoopbackHttpStub.Start(("/build-slots/history", """
            {"startedAtUtc":"2026-12-30T07:00:00Z","retainedFromUtc":"2026-12-30T07:00:00Z","eventsTruncated":true,"droppedEvents":17,
             "events":[
                 {"atUtc":"2026-12-30T07:01:05Z","kind":"granted, \"A\"","requestId":"91000000-0000-0000-0000-000000000001","leaseId":"92000000-0000-0000-0000-000000000001","label":"tool private-argument","waitSeconds":7.5},
                 {"atUtc":"2026-12-30T07:02:09Z","kind":"released","requestId":"91000000-0000-0000-0000-000000000001","leaseId":"92000000-0000-0000-0000-000000000001","label":"build","heldSeconds":64}],
             "samples":[
                 {"atUtc":"2026-12-30T07:00:58Z","load1":99,"cpuPercent":98,"memoryAvailableMiB":97},
                 {"atUtc":"2026-12-30T07:01:10Z","load1":8,"cpuPercent":60,"memoryAvailableMiB":1024}]}
            """));
        var command = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        command.ArgumentList.Add(TestHelperOutput.PathOf("Antiphon.Scripts"));
        command.ArgumentList.Add("build-slot-history");
        if (csv) command.ArgumentList.Add("--csv");
        foreach (var arg in new[] { "--from", "2026-12-30T07:00:00Z", "--to", "2026-12-30T08:00:00Z" })
            command.ArgumentList.Add(arg);
        command.Environment.Remove("ANTIPHON_CLI_CHECK");
        command.Environment["ANTIPHON_BUILD_SLOTS_URL"] = broker.BaseUrl + "/build-slots";
        command.Environment["NO_PROXY"] = "127.0.0.1";
        using var cli = Process.Start(command)!;
        var output = cli.StandardOutput.ReadToEndAsync();
        var error = cli.StandardError.ReadToEndAsync();
        try { await cli.WaitForExitAsync(TestContext.Current!.Execution.CancellationToken); }
        finally
        {
            if (!cli.HasExited)
            {
                cli.Kill(entireProcessTree: true);
                await cli.WaitForExitAsync();
            }
        }

        cli.ExitCode.ShouldBe(0, await error);
        broker.Stop().ShouldBe([ "GET /build-slots/history?from=2026-12-30T07%3A00%3A00Z&to=2026-12-30T08%3A00%3A00Z HTTP/1.1" ]);
        return (await output, await error);
    }
}
