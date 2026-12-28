using Antiphon.Checkpoints;
using Antiphon.TestSupport;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

public sealed partial class TimeoutProcessContractTests
{
    [Test]
    [Timeout(60_000)]
    public async Task windows_quoted_command_row_reports_the_inner_failure(CancellationToken cancellationToken)
    {
        NativeWindowsGate.Require("The command row must go through native cmd.exe.");
        const string command = "pwsh -NoProfile -NonInteractive -Command \"[Console]::WriteLine('two words'); exit 23\"";
        var directory = TempDir();
        var result = await new RowRunner(new ProcessDriver(), new RuntimePlatform()).RunAsync(new RowRequest
        {
            Name = "CP-quoted",
            Command = command,
            WorkingDirectory = directory,
            ResultsDirectory = directory,
        }, TextWriter.Null, cancellationToken);

        File.ReadAllLines(Path.Combine(directory, "console.log")).ShouldContain("two words");
        result.Line.ShouldContain(" exit=23 ");
        result.ExitCode.ShouldBe(ExitCodes.FailedTests);
    }
}
