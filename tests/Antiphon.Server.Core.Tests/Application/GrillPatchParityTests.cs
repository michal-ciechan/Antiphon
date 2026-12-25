using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Core;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// GitHub #182: Antiphon's port of grill-with-ui's patch (GrillPatch) against upstream's own rules: SKILL.md "Patching
/// state.json" and the patch cases of test/server.test.mjs at the pinned commit, case for case (the "patch:" tests: merge one
/// level, questions by id, new questions with defaults, appends, stamped times, null deletes, terms by term, every refusal
/// leaving the state untouched, the render shapes, levels, ratings and axes). Antiphon's additive fields are checked last.
/// </summary>
[Category("Unit")]
public sealed class GrillPatchParityTests
{
    private const string T0 = "2026-09-01T10:00:00.000Z";
    private const string Now = "2026-12-07T12:00:00.000Z";

    private const string RatedOptions = """
        [{"k":"A","text":"Alpha","ratings":{"ux":"good","correct":"good","risk":"mixed","cost":"good"}},
         {"k":"B","text":"Beta","ratings":{"ux":"mixed","correct":"poor","risk":"good","cost":"na"}}]
        """;

    // upstream qn(id, round, extra): a full question, the extra fields laid over it.
    private static JsonObject Qn(string id, int round, string extra = "{}")
    {
        var q = JsonNode.Parse("""
            {"id":"@ID","round":@ROUND,"deps":[],"title":"Title @ID","body":"Body @ID","options":[{"k":"A","text":"Alpha"},{"k":"B","text":"Beta"}],
             "rec":{"option":"A","why":"Alpha is simpler."},"status":"open","durable":false,"updated":false,"thread":[]}
            """.Replace("@ID", id).Replace("@ROUND", round.ToString(System.Globalization.CultureInfo.InvariantCulture)))!.AsObject();
        foreach (var (k, v) in JsonNode.Parse(J(extra))!.AsObject().ToList())
            q[k] = v?.DeepClone();
        return q;
    }

    // upstream seeded(fields): the `new` skeleton, agent waiting since T0 with handled 0, then the fields and the questions.
    private static JsonObject Seeded(string fields = "{}", params JsonObject[] questions)
    {
        var state = JsonNode.Parse("""
            {"topic":"Patch topic","intent":"","doc":"","project":"/p","created":"@T0","agent":{"status":"waiting","since":"@T0","handled":0},"terms":[],"questions":[]}
            """.Replace("@T0", T0))!.AsObject();
        foreach (var (k, v) in JsonNode.Parse(J(fields))!.AsObject().ToList())
            state[k] = v?.DeepClone();
        if (questions.Length > 0)
            state["questions"] = new JsonArray(questions.Select(q => (JsonNode?)q.DeepClone()).ToArray());
        return state;
    }

    private static JsonObject Applied(JsonObject state, string patch) => GrillPatch.Patch(state, GrillPatch.Parse(J(patch)), Now);

    private static void Rejected(JsonObject state, string patch, string? pattern = null)
    {
        var before = state.ToJsonString();
        var error = Should.Throw<GrillPatchException>(() => GrillPatch.Patch(state, GrillPatch.Parse(J(patch)), Now));
        if (pattern is not null)
            Regex.IsMatch(error.Message, pattern).ShouldBeTrue($"/{pattern}/ against: {error.Message}");
        error.Message.ShouldNotContain("\n");
        state.ToJsonString().ShouldBe(before, "state untouched");
    }

    private static void Same(JsonNode? actual, string expected) =>
        JsonNode.DeepEquals(actual, JsonNode.Parse(J(expected))).ShouldBeTrue($"expected {expected}, got {actual?.ToJsonString()}");

    private static string Str(JsonNode? node) => GrillPatch.Str(node) ?? "";

    private const string Explore = """{"at":"@T0","rows":[{"option":"A","pros":["p"],"cons":["c"]}]}""";
    private const string Rows = """[{"option":"A","pros":["p"],"cons":["c"]}]""";
    private const string Boom = """{"toString":"x"}""";

    private static string At(int m) => $"2026-09-01T12:0{m}:00.000Z";

    // The JSON fixtures name the shared values by token, so they stay plain raw strings.
    private static string J(string json)
    {
        var text = json.Replace("@EXPLORE", Explore).Replace("@ROWS", Rows).Replace("@RATED", RatedOptions).Replace("@BOOM", Boom)
            .Replace("@T0", T0).Replace("@NOW", Now);
        for (var m = 1; m <= 5; m++)
            text = text.Replace($"@AT{m}", At(m));
        return text;
    }

    [Test]
    public void Agent_and_visual_merge_one_level_other_top_level_keys_are_replaced_whole_and_the_summary_is_short()
    {
        var state = Seeded("""
            {"note":"old note","doc":"docs/a-design.md","agent":{"status":"working","since":"@T0","handled":3},
             "visual":{"kind":"prototype","version":2,"at":"@T0","note":"v2: first","stale":true,"drawing":{"since":"@T0","seq":3},"thread":[{"who":"user","text":"bigger","at":"@T0"}]}}
            """, Qn("q1", 1), Qn("q2", 1, """{"status":"answered","answer":{"kind":"accept"}}"""));
        var st = Applied(state, """
            {"agent":{"handled":4},"visual":{"stale":false,"note":"v3: bigger","drawing":{"since":"2026-09-01T11:00:00.000Z","seq":4}},
             "note":"new note","doc":"docs/b-design.md","finished":{"doc":"docs/b-design.md","visual":"docs/b-visual.html","at":"@T0"}}
            """);
        Same(st["agent"], """{"status":"working","since":"@T0","handled":4}""");
        Same(st["visual"], """{"kind":"prototype","version":2,"at":"@T0","note":"v3: bigger","stale":false,"drawing":{"since":"2026-09-01T11:00:00.000Z","seq":4},"thread":[{"who":"user","text":"bigger","at":"@T0"}]}""");
        Str(st["note"]).ShouldBe("new note");
        Str(st["doc"]).ShouldBe("docs/b-design.md");
        Str(st["topic"]).ShouldBe("Patch topic", "untouched keys stay");
        var summary = GrillPatch.Summarize(st);
        (summary.Ok, summary.Questions, summary.Open, summary.Handled).ShouldBe((true, 2, 1, 4));

        st = Applied(st, """{"finished":{"doc":"docs/c-design.md","at":"@T0"}}""");
        Same(st["finished"], """{"doc":"docs/c-design.md","at":"@T0"}""");
    }

    [Test]
    public void Questions_merge_one_level_by_id_and_each_given_field_replaces_that_field_whole()
    {
        var explore = """{"at":"@T0","rows":[{"option":"A","pros":["p"],"cons":["c"]}]}""";
        var state = Seeded("{}", Qn("q1", 1, """
            {"updated":true,"explore":@EXPLORE,"thread":[{"who":"user","text":"hm","at":"@T0"},{"who":"agent","text":"ok","at":"@T0"}]}
            """), Qn("q2", 1));
        var before = state.DeepClone();
        var st = Applied(state, """
            {"questions":[{"id":"q1","status":"answered","answer":{"kind":"option","option":"B"},"rec":{"option":"B"},"updated":false,
              "options":[{"k":"A","text":"Alpha"},{"k":"B","text":"Beta"},{"k":"C","text":"Gamma"}]}]}
            """);
        st["questions"]!.AsArray().Select(q => Str(q!["id"])).ShouldBe(["q1", "q2"], "order kept, nothing appended");
        var q1 = st["questions"]![0]!;
        Same(q1["rec"], """{"option":"B"}""");
        Same(q1["answer"], """{"kind":"option","option":"B"}""");
        Str(q1["status"]).ShouldBe("answered");
        q1["options"]!.AsArray().Count.ShouldBe(3);
        Str(q1["title"]).ShouldBe("Title q1");
        Same(q1["explore"], explore);
        JsonNode.DeepEquals(q1["thread"], before["questions"]![0]!["thread"]).ShouldBeTrue("thread untouched when the patch has none");
        JsonNode.DeepEquals(st["questions"]![1], before["questions"]![1]).ShouldBeTrue("other questions untouched");
    }

    [Test]
    public void A_new_id_with_a_title_is_appended_with_defaults_and_an_unknown_id_without_one_is_refused()
    {
        var st = Applied(Seeded("{}", Qn("q1", 1)), """
            {"questions":[
              {"id":"q2","round":2,"deps":["q1"],"title":"Second","body":"B2","options":[{"k":"A","text":"Yes"}],"rec":{"option":"A","why":"w"},"durable":true},
              {"id":"q3","round":2,"title":"Free text","body":"B3","rec":{"text":"Something","why":"w"}}]}
            """);
        st["questions"]!.AsArray().Select(q => Str(q!["id"])).ShouldBe(["q1", "q2", "q3"]);
        Same(st["questions"]![1], """{"id":"q2","round":2,"deps":["q1"],"title":"Second","body":"B2","options":[{"k":"A","text":"Yes"}],"rec":{"option":"A","why":"w"},"durable":true,"status":"open","thread":[],"updated":false}""");
        Same(st["questions"]![2], """{"id":"q3","round":2,"title":"Free text","body":"B3","rec":{"text":"Something","why":"w"},"status":"open","deps":[],"options":[],"thread":[],"durable":false,"updated":false}""");

        Rejected(st, """{"agent":{"handled":1},"questions":[{"id":"Q1","status":"answered","answer":{"kind":"accept"}}]}""", "Q1");
        Rejected(st, """{"questions":[{"id":"q9","round":3,"title":"No rec"}]}""", "q9.*rec");
        Rejected(st, """{"questions":[{"id":"q9","title":"No round","rec":{"option":"A"}}]}""", "q9.*round");
        Rejected(st, """{"questions":[{"status":"open"}]}""", "id");
    }

    [Test]
    public void Thread_and_visual_queued_append_and_appended_messages_without_at_get_the_time()
    {
        var state = Seeded("""
            {"visual":{"kind":"diagram","version":1,"at":"@T0","thread":[{"who":"agent","text":"v1 drawn","at":"@T0"}],"drawing":{"since":"@T0","seq":1},"queued":["feedback: bigger"]}}
            """, Qn("q1", 1, """{"thread":[{"who":"user","text":"first","at":"@T0"}]}"""));
        var st = Applied(state, """
            {"questions":[{"id":"q1","thread":[{"who":"user","text":"why?","at":"2026-09-01T10:05:00.000Z"},{"who":"agent","text":"because"}]},
                          {"id":"q2","round":2,"title":"New","rec":{"text":"t","why":"w"},"thread":[{"who":"agent","text":"context"}]}],
             "visual":{"thread":[{"who":"user","text":"smaller"}],"queued":["feedback: smaller"]}}
            """);
        var thread = st["questions"]![0]!["thread"]!.AsArray();
        thread.Count.ShouldBe(3);
        Same(thread[0], """{"who":"user","text":"first","at":"@T0"}""");
        Same(thread[1], """{"who":"user","text":"why?","at":"2026-09-01T10:05:00.000Z"}""");
        Same(thread[2], """{"who":"agent","text":"because","at":"@NOW"}""");
        Str(st["questions"]![1]!["thread"]![0]!["at"]).ShouldBe(Now);
        Str(st["visual"]!["thread"]![1]!["at"]).ShouldBe(Now);
        Same(st["visual"]!["queued"], """["feedback: bigger","feedback: smaller"]""");
        Same(st["visual"]!["drawing"], """{"since":"@T0","seq":1}""");
        Rejected(st, """{"questions":[{"id":"q1","thread":{"who":"user","text":"not a list"}}]}""", "thread");
        Rejected(st, """{"visual":{"queued":"not a list"}}""", "queued");
    }

    [Test]
    public void The_server_stamps_the_times_the_agent_leaves_out_and_an_explicit_time_always_wins()
    {
        const string rows = """[{"option":"A","pros":["p"],"cons":["c"]}]""";
        var state = Seeded("""
            {"agent":{"status":"working","since":"@T0","handled":2},
             "visual":{"kind":"prototype","version":1,"at":"@T0","note":"v1","stale":false,"thread":[],"drawing":{"since":"@T0","seq":2}}}
            """, Qn("q1", 1), Qn("q2", 1));
        var st = Applied(state, """
            {"agent":{"status":"waiting","handled":3},
             "questions":[{"id":"q1","explore":{"rows":@ROWS}},{"id":"q3","round":2,"title":"New","rec":{"text":"t","why":"w"},"explore":{"rows":@ROWS}}],
             "visual":{"version":2,"note":"v2: bigger","drawing":{"seq":3}},"finished":{"doc":"docs/x-design.md"}}
            """);
        Str(st["agent"]!["since"]).ShouldBe(Now);
        Str(st["questions"]![0]!["explore"]!["at"]).ShouldBe(Now);
        Str(st["questions"]![2]!["explore"]!["at"]).ShouldBe(Now, "a new question's explore");
        Str(st["visual"]!["at"]).ShouldBe(Now, "visual.at on a version bump");
        Str(st["visual"]!["drawing"]!["since"]).ShouldBe(Now);
        Str(st["finished"]!["at"]).ShouldBe(Now);

        static string At(int m) => $"2026-09-01T12:0{m}:00.000Z";
        st = Applied(st, """
            {"agent":{"status":"working","since":"@AT1"},"questions":[{"id":"q2","explore":{"at":"@AT2","rows":@ROWS}}],
             "visual":{"version":3,"at":"@AT3","drawing":{"since":"@AT4","seq":4}},"finished":{"doc":"docs/x-design.md","visual":"docs/x-visual.html","at":"@AT5"}}
            """);
        (Str(st["agent"]!["since"]), Str(st["questions"]![1]!["explore"]!["at"]), Str(st["visual"]!["at"]), Str(st["visual"]!["drawing"]!["since"]),
            Str(st["finished"]!["at"])).ShouldBe((At(1), At(2), At(3), At(4), At(5)));

        var before = st.DeepClone();
        st = Applied(st, """{"agent":{"handled":5},"visual":{"version":3,"stale":true},"questions":[{"id":"q2","status":"deferred"}]}""");
        Str(st["agent"]!["since"]).ShouldBe(Str(before["agent"]!["since"]), "since kept without a status");
        Str(st["visual"]!["at"]).ShouldBe(Str(before["visual"]!["at"]), "at kept when the version does not change");
        JsonNode.DeepEquals(st["visual"]!["drawing"], before["visual"]!["drawing"]).ShouldBeTrue();
        JsonNode.DeepEquals(st["finished"], before["finished"]).ShouldBeTrue();

        st = Applied(st, """{"finished":{"doc":"docs/x-design.md","visual":"docs/x-visual.html"}}""");
        Str(st["finished"]!["at"]).ShouldBe(Now, "finished is replaced whole and stamped anew");
    }

    [Test]
    public void Null_deletes_a_key_at_any_level()
    {
        var state = Seeded("""
            {"note":"every branch settled",
             "visual":{"kind":"prototype","version":3,"at":"@T0","note":"v3","stale":false,"drawing":{"since":"@T0","seq":5},"queued":["a"],"thread":[]}}
            """, Qn("q1", 1, """{"status":"answered","answer":{"kind":"accept"}}"""), Qn("q2", 1));
        var st = Applied(state, """{"note":null,"questions":[{"id":"q1","status":"reopened","answer":null}],"visual":{"drawing":null,"queued":null}}""");
        st.ContainsKey("note").ShouldBeFalse();
        st["questions"]![0]!.AsObject().ContainsKey("answer").ShouldBeFalse();
        Str(st["questions"]![0]!["status"]).ShouldBe("reopened");
        Same(st["visual"], """{"kind":"prototype","version":3,"at":"@T0","note":"v3","stale":false,"thread":[]}""");
        st = Applied(st, """{"visual":null,"note":"The draw failed; click Visualize to try again."}""");
        st.ContainsKey("visual").ShouldBeFalse();
        Str(st["note"]).ShouldBe("The draw failed; click Visualize to try again.");
    }

    [Test]
    public void Terms_are_keyed_by_term_a_known_one_replaced_whole_a_new_one_appended()
    {
        var state = Seeded("""{"terms":[{"term":"round","def":"One turn of questions.","avoid":["batch"]},{"term":"send","def":"One press.","avoid":[]}]}""");
        var st = Applied(state, """{"terms":[{"term":"round","def":"The frontier of one turn."},{"term":"frontier","def":"Askable now.","avoid":["queue"]}]}""");
        Same(st["terms"], """[{"term":"round","def":"The frontier of one turn."},{"term":"send","def":"One press.","avoid":[]},{"term":"frontier","def":"Askable now.","avoid":["queue"]}]""");
        Rejected(st, """{"terms":[{"def":"no term"}]}""", "term");
    }

    [Test]
    public void Invalid_JSON_a_failed_validation_or_a_bad_shape_is_one_line_and_leaves_the_state_untouched()
    {
        var state = Seeded("{}", Qn("q1", 1));
        Rejected(state, "{ nope", "JSON");
        Rejected(state, "", "empty");
        Rejected(state, "[1,2]", "object");
        Rejected(state, "\"just a string\"", "object");
        Rejected(state, """{"agent":{"status":"sleeping"}}""", @"agent\.status");
        Rejected(state, """{"agent":{"handled":-1}}""", @"agent\.handled");
        Rejected(state, """{"agent":"waiting"}""", "agent");
        Rejected(state, """{"questions":null}""", "questions");
        Rejected(state, """{"questions":{"id":"q1"}}""", "questions");
        Rejected(state, """{"questions":[{"id":"q1","status":"done"}]}""", @"q1.*status");
        Rejected(state, """{"questions":[{"id":"q1","answer":{"kind":"maybe"}}]}""", @"q1.*answer");
        Rejected(state, """{"questions":[{"id":"q1","thread":[{"who":"bot","text":"hi"}]}]}""", @"q1.*thread");
        Rejected(state, """{"visual":{"kind":"painting"}}""", @"visual\.kind");
        Rejected(state, """{"visual":{"stale":true}}""", "visual needs kind and version");
        Rejected(state, """{"terms":"round"}""", "terms");
        Rejected(state, """{"questions":null,"__proto__":{"questions":[]}}""", "__proto__.*the patch");
        Rejected(state, """{"agent":{"status":null,"__proto__":{"status":"waiting"}}}""", "__proto__.*agent");
        Rejected(state, """{"questions":[{"id":"q1","status":null,"__proto__":{"status":"open"}}]}""", "__proto__.*q1");
        Rejected(state, """{"questions":[{"id":"q9","round":2,"title":"t","rec":{"why":"w"},"__proto__":{"status":"answered"}}]}""", "__proto__.*q9");
    }

    [Test]
    public void Every_field_the_page_renders_must_have_the_shape_the_render_reads()
    {
        var state = Seeded("""
            {"terms":[{"term":"round","def":"One turn of questions.","avoid":["batch"]}],
             "visual":{"kind":"prototype","version":1,"at":"@T0","note":"v1","stale":false,"thread":[]}}
            """, Qn("q1", 1, """{"explore":{"at":"@T0","rows":[{"option":"A","pros":["p"],"cons":["c"]}]}}"""));
        Rejected(state, """{"terms":[{"term":"round","def":"d","avoid":"batch"}]}""", "round.*avoid");
        Rejected(state, """{"terms":[{"term":"round","def":"d","avoid":[["batch"]]}]}""", "round.*avoid");
        Rejected(state, """{"terms":[{"term":"round","def":["d"]}]}""", "round.*def");
        static string Ex(string rows, string? at = null) =>
            "{\"questions\":[{\"id\":\"q1\",\"explore\":{" + (at is null ? "" : "\"at\":" + at + ",") + "\"rows\":" + rows + "}}]}";
        Rejected(state, Ex("[null]"), @"q1\.explore\.rows\[0\]");
        Rejected(state, Ex("[\"A\"]"), @"q1\.explore\.rows\[0\]");
        Rejected(state, Ex("""[{"option":"A","pros":"fast","cons":["c"]}]"""), @"q1\.explore\.rows\[0\]\.pros");
        Rejected(state, Ex("""[{"option":"A","pros":["p"],"cons":[{"text":"c"}]}]"""), @"q1\.explore\.rows\[0\]\.cons");
        Rejected(state, Ex("""[{"option":1,"pros":["p"],"cons":["c"]}]"""), @"q1\.explore\.rows\[0\]\.option");
        Rejected(state, Ex("[]", "12"), @"q1\.explore\.at");
        const string boom = """{"toString":"x"}""";
        Rejected(state, """{"questions":[{"id":"q1","options":[{"k":"A","text":@BOOM}]}]}""", @"q1\.options");
        Rejected(state, """{"questions":[{"id":"q1","rec":{"option":"A","why":@BOOM}}]}""", @"q1\.rec\.why");
        Rejected(state, """{"questions":[{"id":"q1","rec":{"option":["A"],"why":"w"}}]}""", @"q1\.rec\.option");
        Rejected(state, """{"questions":[{"id":"q1","rec":{"text":5,"why":"w"}}]}""", @"q1\.rec\.text");
        Rejected(state, """{"questions":[{"id":"q1","status":"answered","answer":{"kind":"option","option":2}}]}""", @"q1\.answer\.option");
        Rejected(state, """{"questions":[{"id":"q1","status":"answered","answer":{"kind":"text","text":@BOOM}}]}""", @"q1\.answer\.text");
        Rejected(state, """{"questions":[{"id":"q1","multi":"yes"}]}""", @"q1\.multi");
        Rejected(state, """{"questions":[{"id":"q1","rec":{"options":"A","why":"w"}}]}""", @"q1\.rec\.options");
        Rejected(state, """{"questions":[{"id":"q1","status":"answered","answer":{"kind":"option","options":["A",2]}}]}""", @"q1\.answer\.options");
        Rejected(state, """{"visual":{"note":@BOOM}}""", @"visual\.note");
        Rejected(state, """{"visual":{"version":2,"at":5}}""", @"visual\.at");
        Rejected(state, """{"visual":{"drawing":{"since":@BOOM,"seq":2}}}""", @"visual\.drawing");
        Rejected(state, """{"finished":{"doc":@BOOM}}""", @"finished\.doc");
        Rejected(state, """{"finished":{"doc":"docs/x.md","visual":1}}""", @"finished\.visual");
        Rejected(state, """{"finished":{"doc":"docs/x.md","at":@BOOM}}""", @"finished\.at");

        // Every shape SKILL.md documents still goes through, including the optional parts left out.
        Applied(state, """
            {"terms":[{"term":"round","def":"d","avoid":[]},{"term":"send","def":"One press."}],
             "questions":[
               {"id":"q1","status":"answered","answer":{"kind":"text","text":"Neither, a third way"},"rec":{"text":"t","why":"w"},
                "explore":{"rows":[{"option":"A","pros":["p"],"cons":[]},{"option":"B","pros":[],"cons":["c"]}]}},
               {"id":"q2","round":2,"title":"No options","body":"b","rec":{"why":"only a why"}},
               {"id":"q3","round":2,"title":"Multi","body":"b","multi":true,"options":[{"k":"A","text":"a"},{"k":"B","text":"b"}],
                "rec":{"options":["A","B"],"why":"w"},"status":"answered","answer":{"kind":"accept","options":["A","B"]}}],
             "visual":{"version":2,"note":"v2: bigger","drawing":{"seq":3}},
             "finished":{"doc":"docs/x-design.md","visual":"docs/x-visual.html"}}
            """);
    }

    [Test]
    public void Levels_level_reasons_and_ratings_on_the_default_axes()
    {
        var plain = Applied(Seeded("{}", Qn("q1", 1, """{"durable":true}""")),
            """{"note":"still fine","questions":[{"id":"q2","round":2,"title":"Plain","rec":{"option":"A","why":"w"},"options":[{"k":"A","text":"a"}]}]}""");
        plain.ContainsKey("axes").ShouldBeFalse();
        plain["questions"]!.AsArray().ShouldAllBe(q => !q!.AsObject().ContainsKey("level"));

        var st = Applied(Seeded("{}", Qn("q1", 1)), """
            {"questions":[
              {"id":"q1","level":"careful","levelReason":"high stakes, close call","options":@RATED},
              {"id":"q2","round":1,"title":"Skim one","rec":{"option":"A","why":"w"},"level":"skim","levelReason":"low stakes",
               "options":[{"k":"A","text":"a","ratings":{"ux":"good"}},{"k":"B","text":"b","ratings":{}}]},
              {"id":"q3","round":1,"title":"Check one","rec":{"option":"A","why":"w"},"level":"check","levelReason":"high stakes, clear answer","options":[{"k":"A","text":"a"}]},
              {"id":"q4","round":1,"title":"Taste","rec":{"option":"B","why":"calmer"},"level":"yours","levelReason":"taste; no axis separates the options",
               "options":[{"k":"A","text":"Not synced"},{"k":"B","text":"Local only"}]}]}
            """);
        st["questions"]!.AsArray().Select(q => Str(q!["level"])).ShouldBe(["careful", "skim", "check", "yours"]);
        Rejected(st, """{"questions":[{"id":"q1","level":"urgent"}]}""", @"q1\.level must be one of skim\|check\|careful\|yours");
        Rejected(st, """{"questions":[{"id":"q1","level":"Careful"}]}""", @"q1\.level");
        Rejected(st, """{"questions":[{"id":"q1","levelReason":5}]}""", @"q1\.levelReason must be a string");
        Rejected(st, """{"questions":[{"id":"q1","levelReason":null}]}""", @"q1\.levelReason");
        Rejected(st, """{"questions":[{"id":"q1","levelReason":"  "}]}""", @"q1\.levelReason");
        static string Bad(string ratings) => "{\"questions\":[{\"id\":\"q1\",\"options\":[{\"k\":\"A\",\"text\":\"Alpha\",\"ratings\":" + ratings + "}]}]}";
        Rejected(st, Bad("""{"speed":"good"}"""), @"q1\.options\[0\]\.ratings.*speed.*not an axis.*ux, correct, risk, cost");
        Rejected(st, Bad("""{"ux":"great"}"""), @"q1\.options\[0\]\.ratings\.ux must be one of good\|mixed\|poor\|na");
        Rejected(st, Bad("""["good"]"""), @"q1\.options\[0\]\.ratings must be an object");
        Rejected(st, Bad("\"good\""), @"q1\.options\[0\]\.ratings must be an object");
        Rejected(st, """{"questions":[{"id":"q4","options":[{"k":"A","text":"Not synced","ratings":{"ux":"good"}},{"k":"B","text":"Local only"}]}]}""",
            "q4 is a Your-call question.*ratings");
        Rejected(st, """{"questions":[{"id":"q1","level":"yours"}]}""", "q1 is a Your-call question.*ratings");
        st = Applied(st, """{"questions":[{"id":"q1","level":"yours","levelReason":"taste","options":[{"k":"A","text":"Alpha"},{"k":"B","text":"Beta"}]}]}""");
        Str(st["questions"]![0]!["level"]).ShouldBe("yours");
    }

    [Test]
    public void Axes_replace_the_defaults_and_keep_their_names_keys_and_order_while_ratings_remain()
    {
        var rated = Seeded("{}", Qn("q1", 1, """{"level":"check","levelReason":"high stakes, clear answer","options":@RATED}"""));
        Rejected(rated, """{"axes":[{"key":"reach","name":"Reach"},{"key":"spend","name":"Spend"}]}""", @"q1\.options\[0\]\.ratings.*ux.*not an axis.*reach, spend");

        var fresh = Applied(Seeded(), """
            {"axes":[{"key":"reach","name":"Reach"},{"key":"spend","name":"Ad spend"}],"questions":[
              {"id":"q1","round":1,"title":"Channel","rec":{"option":"A","why":"w"},"level":"careful","levelReason":"high stakes, close call",
               "options":[{"k":"A","text":"Email","ratings":{"reach":"mixed","spend":"good"}},{"k":"B","text":"Ads","ratings":{"reach":"good","spend":"poor"}}]}]}
            """);
        Same(fresh["axes"], """[{"key":"reach","name":"Reach"},{"key":"spend","name":"Ad spend"}]""");
        Rejected(fresh, """{"questions":[{"id":"q1","options":[{"k":"A","text":"Email","ratings":{"ux":"good"}}]}]}""", "ux.*not an axis.*reach, spend");
        Rejected(fresh, """{"axes":[]}""", "axes must be a non-empty array");
        Rejected(fresh, """{"axes":"ux"}""", "axes must be a non-empty array");
        Rejected(fresh, """{"axes":[{"key":"reach"},{"key":"spend","name":"Spend"}]}""", @"axes\[0\].*key.*name");
        Rejected(fresh, """{"axes":[{"key":"","name":"Blank"}]}""", @"axes\[0\]");
        Rejected(fresh, """{"axes":[{"key":"reach","name":"Reach"},{"key":"reach","name":"Reach again"}]}""", "axis key reach appears twice");
        var custom = Applied(Seeded(), """
            {"axes":[{"key":"ux","name":"Ease of use"},{"key":"reach","name":"Reach"}],
             "questions":[{"id":"q1","round":1,"title":"T","rec":{"option":"A","why":"w"},"options":[{"k":"A","text":"Alpha","ratings":{"ux":"good"}}]}]}
            """);
        Rejected(custom, """{"axes":null}""", "axes cannot change while ratings remain");
        Rejected(custom, """{"axes":[{"key":"ux","name":"Ease of use"}]}""", "axes cannot change while ratings remain");
        Applied(fresh, """{"axes":null,"questions":[{"id":"q1","options":[{"k":"A","text":"Email"},{"k":"B","text":"Ads"}]}]}""")
            .ContainsKey("axes").ShouldBeFalse("axes: null goes back to the default four");

        var withRatings = Seeded("{}", Qn("q1", 1, """{"options":@RATED}"""));
        const string stable = "axes cannot change while ratings remain";
        Rejected(withRatings, """{"axes":[{"key":"ux","name":"New User experience"},{"key":"correct","name":"Technical correctness"},{"key":"risk","name":"Risk"},{"key":"cost","name":"Cost"}]}""", stable);
        Rejected(withRatings, """{"axes":[{"key":"ux","name":"User experience"},{"key":"correct","name":"Technical correctness"},{"key":"risk","name":"Risk"},{"key":"cost","name":"Cost"},{"key":"reach","name":"Reach"}]}""", stable);
        Rejected(withRatings, """{"axes":[{"key":"cost","name":"Cost"},{"key":"risk","name":"Risk"},{"key":"correct","name":"Technical correctness"},{"key":"ux","name":"User experience"}]}""", stable);
        Applied(withRatings, """{"axes":[{"name":"User experience","key":"ux"},{"name":"Technical correctness","key":"correct"},{"name":"Risk","key":"risk"},{"name":"Cost","key":"cost"}]}""");
        Applied(withRatings, """{"axes":null}""").ContainsKey("axes").ShouldBeFalse();
    }

    // ---- Antiphon: compatibility and additive fields ----

    [Test]
    public void A_field_a_newer_upstream_adds_is_carried_through_untouched_at_every_level()
    {
        var st = Applied(Seeded("{}", Qn("q1", 1)), """
            {"mood":{"level":3,"tags":["calm"]},"questions":[{"id":"q1","confidence":0.8,"options":[{"k":"A","text":"Alpha","sketch":"<svg/>"}]}],
             "agent":{"model":"next"}}
            """);
        Same(st["mood"], """{"level":3,"tags":["calm"]}""");
        st["questions"]![0]!["confidence"]!.GetValue<double>().ShouldBe(0.8);
        Str(st["questions"]![0]!["options"]![0]!["sketch"]).ShouldBe("<svg/>");
        Str(st["agent"]!["model"]).ShouldBe("next");
    }

    [Test]
    public void Antiphon_branching_fields_are_validated_and_kept()
    {
        var st = Applied(Seeded("{}", Qn("q1", 1)), """
            {"checkpoints":[2,4],"questions":[{"id":"q2","round":2,"title":"Only for B","rec":{"option":"A","why":"w"},"showIf":{"q":"q1","in":["B"]},
              "skipIf":[{"q":"q1","answered":false}],"kind":"ranking"},{"id":"q1","removed":"ruled out by the card"}]}
            """);
        Same(st["questions"]![1]!["showIf"], """{"q":"q1","in":["B"]}""");
        Str(st["questions"]![0]!["removed"]).ShouldBe("ruled out by the card");
        Rejected(st, """{"questions":[{"id":"q2","showIf":{"q":"q1"}}]}""", @"q2\.showIf must be a condition");
        Rejected(st, """{"questions":[{"id":"q2","skipIf":[]}]}""", @"q2\.skipIf");
        Rejected(st, """{"questions":[{"id":"q2","removed":true}]}""", @"q2\.removed must be a string");
        Rejected(st, """{"questions":[{"id":"q2","kind":"slider"}]}""", @"q2\.kind must be one of");
        Rejected(st, """{"checkpoints":[0]}""", "checkpoints");
    }
}
