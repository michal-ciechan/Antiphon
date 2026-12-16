using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #274: every lookup a reviewer made, read from its retained transcript: Reads with their line ranges, Greps with their patterns
/// and filters, Globs, the files a search returned, the turn of each call; stored with whether the pack held the file, and returned
/// per group with the lookups more than one group made.
/// </summary>
[Category("Unit")]
public class ReviewTranscriptLookupsTests
{
    private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
    {
        "src/Billing/Tax.cs", "src/Billing/Model.cs", "src/Cache/Hydrator.cs", "tests/Billing.Tests/TaxTests.cs",
    };

    private static string Line(ReviewTranscriptLookup l) =>
        $"{l.Turn}|{l.Order}|{l.Tool}|{l.Path}|{l.SearchPath}|{l.Pattern}|{l.Glob}|{l.LineStart}|{l.LineEnd}|{string.Join(",", l.Files)}";

    [Test]
    public void Claude_calls_keep_patterns_filters_line_ranges_result_files_and_turns()
    {
        var transcript = string.Join('\n',
            """{"type":"system","subtype":"init","cwd":"C:\\tmp\\r-1"}""",
            """{"type":"assistant","message":{"id":"m1","content":[{"type":"tool_use","id":"t1","name":"Read","input":{"file_path":"C:\\tmp\\r-1\\src\\Billing\\Tax.cs","offset":130,"limit":50}}]}}""",
            """{"type":"assistant","message":{"id":"m1","content":[{"type":"tool_use","id":"t2","name":"Grep","input":{"pattern":"RoundTax\\(","glob":"*.cs","output_mode":"files_with_matches"}}]}}""",
            """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"t2","content":"Found 2 files\nC:\\tmp\\r-1\\src\\Billing\\Tax.cs\ntests/Billing.Tests/TaxTests.cs"}]}}""",
            """{"type":"assistant","message":{"id":"m2","content":[{"type":"text","text":"Next."},{"type":"tool_use","id":"t3","name":"Glob","input":{"pattern":"**/*Tests.cs","path":"C:\\tmp\\r-1\\tests"}},{"type":"tool_use","id":"t4","name":"Grep","input":{"pattern":"Hydrate","path":"src/Cache/Hydrator.cs","type":"cs"}},{"type":"tool_use","id":"t5","name":"Read","input":{"file_path":"/etc/passwd"}}]}}""",
            """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"t3","content":[{"type":"text","text":"C:\\tmp\\r-1\\tests\\Billing.Tests\\TaxTests.cs"}]}]}}""",
            "not json");

        ReviewTranscriptLookups.Parse(transcript, Known).Select(Line).ShouldBe(
        [
            "1|1|read|src/Billing/Tax.cs||||130|179|",
            "1|2|grep|||RoundTax\\(|*.cs|||src/Billing/Tax.cs,tests/Billing.Tests/TaxTests.cs",
            "2|3|glob||tests|**/*Tests.cs||||tests/Billing.Tests/TaxTests.cs",
            "2|4|grep|src/Cache/Hydrator.cs||Hydrate|type:cs|||",
        ]);
    }

    [Test]
    public void Codex_shell_commands_read_ranges_and_search_with_patterns_and_their_output()
    {
        var exec = string.Join('\n',
            """{"type":"thread.started","thread_id":"t"}""",
            """{"type":"item.completed","item":{"id":"r0","type":"reasoning","text":"Look at the tax code."}}""",
            """{"type":"item.started","item":{"id":"c1","type":"command_execution","command":"bash -lc \"sed -n '10,40p' src/Billing/Tax.cs\"","status":"in_progress"}}""",
            """{"type":"item.completed","item":{"id":"c1","type":"command_execution","command":"x","aggregated_output":"namespace Billing;","exit_code":0}}""",
            """{"type":"item.started","item":{"id":"c2","type":"command_execution","command":"rg -n -C 2 \"RoundTax\" src -g '*.cs'"}}""",
            """{"type":"item.completed","item":{"id":"c2","type":"command_execution","aggregated_output":"src/Billing/Tax.cs:12:    public decimal RoundTax\nsrc/Billing/Model.cs-3-// tax\n"}}""",
            """{"type":"item.completed","item":{"id":"r1","type":"reasoning","text":"Now the tests."}}""",
            """{"type":"item.started","item":{"id":"c3","type":"command_execution","command":"rg --files tests -g '*Tests.cs'"}}""",
            """{"type":"item.completed","item":{"id":"c3","type":"command_execution","aggregated_output":"tests/Billing.Tests/TaxTests.cs\n"}}""",
            """{"type":"item.started","item":{"id":"c4","type":"command_execution","command":"head -n 30 src/Cache/Hydrator.cs && sed -n '5p' src/Billing/Model.cs"}}""");

        ReviewTranscriptLookups.Parse(exec, Known).Select(Line).ShouldBe(
        [
            "1|1|read|src/Billing/Tax.cs||||10|40|",
            "1|2|grep||src|RoundTax|*.cs|||src/Billing/Tax.cs,src/Billing/Model.cs",
            "2|3|glob||tests|*Tests.cs||||tests/Billing.Tests/TaxTests.cs",
            "2|4|read|src/Cache/Hydrator.cs||||1|30|",
            "2|5|read|src/Billing/Model.cs||||5|5|",
        ]);

        var rollout = string.Join('\n',
            """{"type":"session_meta","payload":{"cwd":"/work/r-2"}}""",
            """{"type":"response_item","payload":{"type":"reasoning","summary":[]}}""",
            """{"type":"response_item","payload":{"type":"function_call","name":"shell","call_id":"k1","arguments":"{\"command\":[\"bash\",\"-lc\",\"rg -l Hydrate /work/r-2/src/Cache\"]}"}}""",
            """{"type":"response_item","payload":{"type":"function_call_output","call_id":"k1","output":"{\"output\":\"/work/r-2/src/Cache/Hydrator.cs\\n\",\"metadata\":{\"exit_code\":0}}"}}""");

        ReviewTranscriptLookups.Parse(rollout, Known).Select(Line).ShouldBe(["1|1|grep||src/Cache|Hydrate||||src/Cache/Hydrator.cs"]);
    }

    [Test]
    public void Stored_lookups_say_whether_the_pack_held_the_file_and_the_run_lists_repeats_across_groups()
    {
        static string Claude(params string[] calls) =>
            """{"type":"assistant","message":{"id":"m1","content":[""" + string.Join(',', calls) + "]}}";
        static string Read(string id, string path) => "{\"type\":\"tool_use\",\"id\":\"" + id + "\",\"name\":\"Read\",\"input\":{\"file_path\":\"" + path + "\"}}";
        const string grep = """{"type":"tool_use","id":"g","name":"Grep","input":{"pattern":"RoundTax"}}""";
        var runId = Guid.NewGuid();
        var rows = ReviewContextReadRecorder.Lookups(runId, 1, "acme/widgets", DateTime.UtcNow,
            [
                ("deep", Claude(Read("a", "src/Billing/Tax.cs"), Read("b", "src/Billing/Model.cs"), Read("c", "src/Cache/Hydrator.cs"), grep)),
                ("shallow", Claude(Read("d", "src/Cache/Hydrator.cs"), grep)),
            ],
            Known, inDiff: new HashSet<string>(StringComparer.Ordinal) { "src/Billing/Tax.cs" },
            changed: new HashSet<string>(StringComparer.Ordinal) { "src/Billing/Tax.cs", "src/Billing/Model.cs" }, plan: null);

        rows.Select(r => (r.GroupKey, r.Sequence, r.Tool, r.Path, r.Kind)).ShouldBe(
        [
            ("deep", 1, "read", "src/Billing/Tax.cs", ReviewContextLookup.Held),
            ("deep", 2, "read", "src/Billing/Model.cs", ReviewContextLookup.Changed),
            ("deep", 3, "read", "src/Cache/Hydrator.cs", ReviewContextLookup.Unchanged),
            ("deep", 4, "grep", null, null),
            ("shallow", 1, "read", "src/Cache/Hydrator.cs", ReviewContextLookup.Unchanged),
            ("shallow", 2, "grep", null, null),
        ]);

        var dto = ReviewContextLookupQuery.Build(runId, rows);

        dto.Summary.ShouldBe(new ReviewContextLookupSummaryDto(Lookups: 6, Reads: 4, HeldReads: 1, ChangedReads: 1, UnchangedReads: 2, Greps: 2,
            Globs: 0, Repeated: 2));
        var iteration = dto.Iterations.ShouldHaveSingleItem();
        iteration.Groups.Select(g => (g.Group, g.Lookups, g.OutsidePack, g.Turns)).ShouldBe([("deep", 4, 3, 1), ("shallow", 2, 2, 1)]);
        iteration.Groups[0].Items.Select(i => (i.Path ?? i.Pattern, i.OutsidePack, string.Join(",", i.AlsoBy))).ShouldBe(
        [
            ("src/Billing/Tax.cs", false, ""), ("src/Billing/Model.cs", true, ""), ("src/Cache/Hydrator.cs", true, "shallow"), ("RoundTax", true, "shallow"),
        ]);
        iteration.Repeats.Select(r => (r.Tool, r.Path ?? r.Pattern, string.Join(",", r.Groups), r.Calls)).ShouldBe(
        [
            ("grep", "RoundTax", "deep,shallow", 2), ("read", "src/Cache/Hydrator.cs", "deep,shallow", 2),
        ]);
    }
}
