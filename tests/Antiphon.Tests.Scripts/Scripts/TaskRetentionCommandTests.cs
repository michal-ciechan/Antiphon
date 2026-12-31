using System.IO.Abstractions.TestingHelpers;
using System.Text.Json.Nodes;
using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-2896 S4. The task-retention command (Antiphon.Nightly.TaskRetention) in process on a recording transport: restore is a dry
/// run unless --execute, every call sends the operator token and never prints it, a refused restore exits 1 with its status, the
/// archive run lists unless --execute, a missing token file sends nothing, and the usage errors exit 2. Nothing leaves the process.
/// </summary>
[Category("Unit")]
public sealed class TaskRetentionCommandTests
{
    private const string TokenFile = @"C:\operator\token";
    private const string Token = "operator-secret-c2896";
    private static readonly Guid Root = Guid.Parse("0b6d6c4e-1111-4b8e-9f00-000000000001");
    private static readonly Guid ArchiveId = Guid.Parse("0b6d6c4e-2222-4b8e-9f00-000000000002");

    [Test]
    public void Restore_is_a_dry_run_unless_executed_and_names_who_asked()
    {
        var http = new RecordingOperatorHttp(_ => new(200, """{"status":"WouldRestore","detail":null,"steps":[]}"""));

        var dry = Run(http, "restore", "--root", Root.ToString());

        dry.Exit.ShouldBe(0, dry.Error);
        var call = http.Calls.Single();
        (call.Method, call.Path).ShouldBe(("POST", "/api/operator/task-retention/restore"));
        call.Headers[OperatorApi.OperatorTokenHeader].ShouldBe(Token);
        var body = JsonNode.Parse(call.Body!)!;
        body["rootTaskId"]!.GetValue<string>().ShouldBe(Root.ToString("D"));
        body["dryRun"]!.GetValue<bool>().ShouldBeTrue();
        body["again"]!.GetValue<bool>().ShouldBeFalse();
        body["restoredBy"]!.GetValue<string>().ShouldBe("mc");
        body["archiveId"].ShouldBeNull();
        dry.Output.ShouldContain("Dry run: nothing was restored");
        (dry.Output + dry.Error).ShouldNotContain(Token);

        var restored = new RecordingOperatorHttp(_ => new(200, """{"status":"Restored","steps":[]}"""));
        var run = Run(restored, "restore", "--root", Root.ToString(), "--archive", ArchiveId.ToString(), "--execute", "--again", "--by", "ops");
        run.Exit.ShouldBe(0, run.Error);
        var executed = JsonNode.Parse(restored.Calls.Single().Body!)!;
        executed["dryRun"]!.GetValue<bool>().ShouldBeFalse();
        executed["again"]!.GetValue<bool>().ShouldBeTrue();
        executed["restoredBy"]!.GetValue<string>().ShouldBe("ops");
        executed["archiveId"]!.GetValue<string>().ShouldBe(ArchiveId.ToString("D"));
        run.Output.ShouldNotContain("Dry run");
    }

    [Test]
    public void A_refused_restore_exits_1_with_its_status_and_detail()
    {
        var http = new RecordingOperatorHttp(_ => new(200, """{"status":"IdsExist","detail":"rows with archived ids exist: AgentTasks: 2"}"""));

        var run = Run(http, "restore", "--root", Root.ToString(), "--execute");

        run.Exit.ShouldBe(1);
        run.Error.ShouldContain("Restore refused (IdsExist): rows with archived ids exist: AgentTasks: 2");
        run.Output.ShouldContain("\"status\": \"IdsExist\"", Case.Sensitive, "the whole answer is printed");
    }

    [Test]
    public void List_and_prune_archives_call_their_routes()
    {
        var http = new RecordingOperatorHttp(call => call.Method == "GET"
            ? new(200, "[]")
            : new(200, """{"expired":1,"deleted":0,"countedOnly":true,"skipReason":null}"""));

        Run(http, "list").Exit.ShouldBe(0);
        Run(http, "list", "--root", Root.ToString(), "--limit", "5").Exit.ShouldBe(0);
        var dry = Run(http, "prune-archives");
        Run(http, "prune-archives", "--execute").Exit.ShouldBe(0);

        dry.Exit.ShouldBe(0);
        dry.Output.ShouldContain("Dry run: no archive was deleted");
        http.Calls.Select(c => (c.Method, c.Path)).ShouldBe(
        [
            ("GET", "/api/operator/task-retention/archives?limit=100"),
            ("GET", $"/api/operator/task-retention/archives?limit=5&root={Root:D}"),
            ("POST", "/api/operator/task-retention/archives/prune"),
            ("POST", "/api/operator/task-retention/archives/prune"),
        ]);
        JsonNode.Parse(http.Calls[2].Body!)!["execute"]!.GetValue<bool>().ShouldBeFalse();
        JsonNode.Parse(http.Calls[3].Body!)!["execute"]!.GetValue<bool>().ShouldBeTrue();
        http.Calls.ShouldAllBe(c => c.Headers[OperatorApi.OperatorTokenHeader] == Token);
    }

    [Test]
    public void A_failed_call_or_a_missing_token_file_exits_1()
    {
        var failing = new RecordingOperatorHttp(_ => new(403, "operator_token_required"));
        var failed = Run(failing, "list");
        failed.Exit.ShouldBe(1);
        failed.Error.ShouldContain("task-retention list failed: HTTP 403 operator_token_required");

        var unused = new RecordingOperatorHttp(_ => new(200, "[]"));
        var missing = Run(unused, new MockFileSystem(), "list");
        missing.Exit.ShouldBe(1);
        missing.Error.ShouldContain("Operator token file not found");
        unused.Calls.ShouldBeEmpty();
    }

    [Test]
    [Arguments("")]
    [Arguments("undo")]
    [Arguments("restore")]
    [Arguments("restore --root nope")]
    [Arguments("list --execute")]
    [Arguments("prune-archives --root 0b6d6c4e-1111-4b8e-9f00-000000000001")]
    [Arguments("list --limit 0")]
    [Arguments("list --limit 1001")]
    public void Usage_errors_are_refused(string line)
    {
        var args = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Should.Throw<NightlyUsageException>(() => TaskRetentionOptions.Parse(args, null!, TokenFile, "mc"));
    }

    private static (int Exit, string Output, string Error) Run(RecordingOperatorHttp http, params string[] args) =>
        Run(http, new MockFileSystem(new Dictionary<string, MockFileData> { [TokenFile] = new(Token + "\r\n") }), args);

    private static (int Exit, string Output, string Error) Run(RecordingOperatorHttp http, MockFileSystem files, params string[] args)
    {
        var output = new StringWriter { NewLine = "\n" };
        var error = new StringWriter { NewLine = "\n" };
        var options = TaskRetentionOptions.Parse(args, "http://127.0.0.1:17202/", TokenFile, "mc");
        var exit = TaskRetention.Run(options, NightlyHost.Production(output, error), files, http.Transport);
        return (exit, output.ToString(), error.ToString());
    }
}
