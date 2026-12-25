using System.Text.Json;
using Antiphon.Checkpoints;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

// The report persists the root preflight failure or the specific entry that failed custody.
[Category("Unit")]
public sealed class CheckpointPerEntryRefusalReasonTests
{
    [Test]
    public void Git_preflight_failure_at_the_output_root_preserves_files_and_directories()
    {
        var f = new HostCleanupCheckpointFixture();
        var child = Path.Combine(f.Root, "child");
        f.Io.CreateDirectory(child);
        f.Seal();
        f.Io.GitRequests.Clear();
        f.Io.GitResult = request => new(0, "", "", request.Arguments[^1] == f.Root);

        var reason = f.Ledger.Remove(f.Root);
        reason.ShouldBe("git-timeout");
        f.Io.GitRequests.Select(request => request.Arguments[^1]).ShouldBe([f.Root]);
        f.Io.Count("unlink").ShouldBe(0);
        f.Io.Count("rmdir").ShouldBe(0);
        f.Io.Text(f.Payload).ShouldBe("original");
        f.Io.DirectoryExists(child).ShouldBeTrue();
        AssertPersisted(reason!, "CARD-1520.Git_preflight_failure.root");
    }

    [Test]
    public void Direct_removal_checks_the_entire_output_once()
    {
        var f = new HostCleanupCheckpointFixture();
        var child = Path.Combine(f.Root, "child");
        f.Io.CreateDirectory(child);
        f.Seal();
        f.Io.GitRequests.Clear();
        f.Io.Events.Clear();

        f.Ledger.Remove(f.Root).ShouldBeNull();
        f.Io.GitRequests.Select(request => request.Arguments[^1]).ShouldBe([f.Root]);
        f.Io.Count("stream", f.Payload).ShouldBe(1);
        f.Io.Count("unlink", f.Payload).ShouldBe(1);
        f.Io.Count("rmdir", child).ShouldBe(1);
        f.Io.DirectoryExists(f.Root).ShouldBeFalse();
    }

    [Test]
    public void Changed_content_refusal_names_the_mismatch_and_does_not_unlink()
    {
        var f = new HostCleanupCheckpointFixture();
        f.Seal();
        // Keep the same identity and length so only the digest distinguishes the edit.
        f.Io.Nodes[f.Payload].Bytes = "changed!"u8.ToArray();
        f.Io.Events.Clear();

        var reason = f.Ledger.Remove(f.Root);
        reason.ShouldBe("output-ledger-mismatch; left in place: " + f.Payload);
        f.Io.Count("stream", f.Payload).ShouldBe(1);
        f.Io.Count("unlink").ShouldBe(0);
        reason.ShouldNotContain("preflight=", Case.Sensitive, "CARD-1520.Changed_content.distinct");
        reason.ShouldNotContain("git-timeout", Case.Sensitive, "CARD-1520.Changed_content.distinct-git");
        f.Io.Count("unlink", f.Payload).ShouldBe(0, "CARD-1520.Changed_content.file:unlink");
        f.Io.Text(f.Payload).ShouldBe("changed!", "CARD-1520.Changed_content.file:bytes");
        AssertPersisted(reason!, "CARD-1520.Changed_content.file");
    }

    [Test]
    public void Persisted_json_round_trips_a_refusal_reason_that_contains_backslashes()
    {
        // A Windows path keeps backslashes. JSON escapes each one, so the raw
        // reason is absent from the report text on Linux as well as Windows.
        var reason = Refusal(@"C:\c987\card-1520\bin-owned\payload.txt", "file", "preflight=git-timeout");
        reason.ShouldContain(@"\", Case.Sensitive, "CARD-1520.Json_backslash.fixture");
        AssertPersisted(reason, "CARD-1520.Json_backslash");
    }

    private static string Refusal(string path, string stage, string detail) =>
        "left in place: " + path + "; stage=" + stage + "; " + detail;

    private static void AssertPersisted(string reason, string label)
    {
        var model = new ReportModel
        {
            ExitCode = 0,
            Verdict = "GREEN",
            CleanedOutputs = false,
            CleanupRefusals = [reason],
            Reason = "refused: " + reason,
        };
        ReportValidator.Validate(model, new string('a', 40)).ShouldBe("cleanup_refused", label + ":validator");
        ReportWriter.Markdown(model).ShouldContain("refused: " + reason, Case.Sensitive, label + ":markdown");
        using var document = JsonDocument.Parse(ReportWriter.JsonText(model));
        document.RootElement.GetProperty("cleanupRefusals")[0].GetString()
            .ShouldBe(reason, label + ":json");
    }
}
