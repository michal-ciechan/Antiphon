using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.TranscriptTrace;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #147: transcript content is off unless requested; when on it is redacted (the repository's redactor plus JSON
/// key redaction) before it is cut, each value is capped head plus tail with a visible marker, the trace keeps a content
/// budget (earliest and latest spans keep theirs), and the span cap drops middle chat spans before tool spans.
/// </summary>
[Category("Unit")]
public sealed class TranscriptTraceContentTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Space = Guid.Parse("0d6a4c1e-7b2f-4e8a-9c3d-5f6a7b8c9d0e");

    [Test]
    public void Content_is_off_unless_requested()
    {
        TranscriptContent.Prepare(TranscriptTraceOptions.Off, "secret plan").ShouldBeNull();
        TranscriptContent.Prepare(TranscriptTraceOptions.On, "").ShouldBeNull();
        TranscriptContent.Prepare(TranscriptTraceOptions.On, "plan")!.Value.Text.ShouldBe("plan");

        var ctx = new TranscriptTraceContext(Space, "t", TranscriptTraceOptions.Off, T0, T0);
        var span = ctx.Add("a", null, "chat m", ReviewTraceMapper.KindClient, T0);
        ctx.Content(span, TranscriptTraceKeys.InputValue, "hello");
        ctx.EventContent(TranscriptTraceKeys.PromptText, "hello").ShouldBeEmpty();
        span.Attributes.ShouldBeEmpty();
    }

    [Test]
    public void Text_and_json_are_redacted_before_they_are_cut()
    {
        var pat = "ghp_" + new string('a', 36);
        var key = "sk-" + new string('b', 40);
        var text = TranscriptContent.Prepare(TranscriptTraceOptions.On, $"token {pat} and Bearer abc.def and {key}")!.Value.Text;
        text.ShouldNotContain(pat);
        text.ShouldNotContain(key);
        text.ShouldContain("ghp_***");
        text.ShouldContain("Bearer ***");

        var json = TranscriptContent.RedactJson("""{"command":"curl","authorization":"Basic abc","nested":{"password":"hunter2","note":"use sk-0123456789abcdef"}}""");
        json.ShouldContain("\"authorization\":\"***\"");
        json.ShouldContain("\"password\":\"***\"");
        json.ShouldNotContain("hunter2");
        json.ShouldNotContain("sk-0123456789abcdef");
        TranscriptContent.RedactJson("not json ghp_" + new string('c', 30)).ShouldBe("not json ghp_***");

        // A secret straddling the cut point is redacted whole first, so neither half survives. The head keeps 40 of 60
        // characters, so the cut lands 16 characters into the token; the space ends the token (the PAT pattern is greedy
        // over letters and digits) so the redacted text stays well over the limit and is still cut.
        var options = TranscriptTraceOptions.On with { ValueLimit = 60 };
        var long_ = new string('x', 20) + pat + " " + new string('y', 200);
        var capped = TranscriptContent.Prepare(options, long_)!.Value;
        capped.Truncated.ShouldBeTrue();
        capped.Text.ShouldContain(TranscriptContent.Marker);
        capped.Text.ShouldStartWith(new string('x', 20) + "ghp_***");
        capped.Text.ShouldNotContain("ghp_a");
        capped.Text.ShouldNotContain(new string('a', 10));
        // Cutting first would leave a head fragment too short for the PAT pattern, and it would leak.
        TranscriptContent.Redact(TranscriptContent.Cap(long_, 60).Text).ShouldContain("ghp_" + new string('a', 16));
    }

    [Test]
    public void A_long_value_keeps_its_head_and_tail_with_a_visible_marker()
    {
        var text = string.Concat(Enumerable.Range(0, 1000).Select(i => (char)('a' + i % 26)));
        var (capped, truncated) = TranscriptContent.Cap(text, 300);
        truncated.ShouldBeTrue();
        capped.ShouldStartWith(text[..200]);
        capped.ShouldEndWith(text[^100..]);
        capped.ShouldContain("…[antiphon: 700 characters truncated]…");
        capped.ShouldContain(TranscriptContent.Marker);
        TranscriptContent.Cap("short", 300).ShouldBe(("short", false));

        // Never splits a surrogate pair.
        var emoji = string.Concat(Enumerable.Repeat("🚀", 100));
        var (cut, _) = TranscriptContent.Cap(emoji, 31);
        cut.ShouldNotContain("�");
        foreach (var part in cut.Split(TranscriptContent.Marker))
            char.IsHighSurrogate(part[^1]).ShouldBeFalse();

        var ctx = new TranscriptTraceContext(Space, "t", TranscriptTraceOptions.On with { ValueLimit = 300 }, T0, T0);
        var span = ctx.Add("a", null, "chat m", ReviewTraceMapper.KindClient, T0);
        ctx.Content(span, TranscriptTraceKeys.OutputValue, text);
        span.Get(TranscriptTraceKeys.ContentTruncated).ShouldBe(true);
        span.Get(TranscriptTraceKeys.OutputMimeType).ShouldBe("text/plain");
    }

    [Test]
    public void Content_budget_keeps_the_earliest_and_latest_spans_content_and_marks_the_rest()
    {
        var options = TranscriptTraceOptions.On with { ContentBudget = 200 };
        var ctx = new TranscriptTraceContext(Space, "t", options, T0, T0);
        var root = ctx.Add("root", null, "invoke_agent a", ReviewTraceMapper.KindInternal, T0);
        root.Set("gen_ai.operation.name", "invoke_agent");
        for (var i = 0; i < 10; i++)
        {
            var chat = ctx.Add($"c{i}", root.SpanId, "chat m", ReviewTraceMapper.KindClient, T0.AddSeconds(i));
            chat.Set("gen_ai.operation.name", "chat");
            ctx.Content(chat, TranscriptTraceKeys.OutputValue, new string((char)('a' + i), 40));
        }

        var spans = TranscriptTraceFinisher.Finish(ctx.Spans, root.SpanId, options);
        var chats = spans.Where(s => s.SpanId != root.SpanId).ToList();
        chats.Count.ShouldBe(10, "the content budget drops content, never spans");
        bool Kept(ReviewTraceSpan s) => s.Attributes.Any(a => a.Key == TranscriptTraceKeys.OutputValue);
        Kept(chats[0]).ShouldBeTrue();
        Kept(chats[1]).ShouldBeTrue();
        Kept(chats[^1]).ShouldBeTrue();
        Kept(chats[^2]).ShouldBeTrue();
        Kept(chats[5]).ShouldBeFalse();
        chats[5].Attributes.ShouldContain(a => a.Key == TranscriptTraceKeys.ContentOmitted && (bool)a.Value);
        chats[5].Attributes.ShouldNotContain(a => a.Key == TranscriptTraceKeys.OutputMimeType);
        var omitted = (long)spans.Single(s => s.SpanId == root.SpanId).Attributes.Single(a => a.Key == TranscriptTraceKeys.ContentSpansOmitted).Value;
        omitted.ShouldBe(chats.Count(c => !Kept(c)));
        chats.Where(Kept).Sum(c => ((string)c.Attributes.Single(a => a.Key == TranscriptTraceKeys.OutputValue).Value).Length)
            .ShouldBeLessThanOrEqualTo(200);
    }

    [Test]
    public void Span_cap_drops_middle_chat_spans_first_and_keeps_every_tool_summary()
    {
        var options = TranscriptTraceOptions.Off with { MaxSpans = 9 };
        var ctx = new TranscriptTraceContext(Space, "t", options, T0, T0);
        var root = ctx.Add("root", null, "invoke_agent a", ReviewTraceMapper.KindInternal, T0);
        for (var i = 0; i < 6; i++)
        {
            ctx.Add($"c{i}", root.SpanId, $"chat {i}", ReviewTraceMapper.KindClient, T0.AddSeconds(i)).Set("gen_ai.operation.name", "chat");
            ctx.Add($"t{i}", root.SpanId, $"execute_tool {i}", ReviewTraceMapper.KindInternal, T0.AddSeconds(i)).Set("gen_ai.operation.name", "execute_tool");
        }

        var spans = TranscriptTraceFinisher.Finish(ctx.Spans, root.SpanId, options);
        spans.Count.ShouldBe(9);
        spans.Count(s => s.Name.StartsWith("execute_tool")).ShouldBe(6, "tool summaries outlive chat spans");
        spans.Where(s => s.Name.StartsWith("chat")).Select(s => s.Name).ShouldBe(["chat 0", "chat 5"]);
        var rootSpan = spans.Single(s => s.SpanId == root.SpanId);
        rootSpan.Attributes.Single(a => a.Key == TranscriptTraceKeys.SpansOmitted).Value.ShouldBe(4L);
        rootSpan.Events.Select(e => e.Name).ShouldBe(["antiphon.trace.truncated"]);
    }

    [Test]
    public void Usage_is_counted_once_and_errors_roll_up_to_every_ancestor()
    {
        var ctx = new TranscriptTraceContext(Space, "t", TranscriptTraceOptions.Off, T0, T0);
        var root = ctx.Add("root", null, "invoke_agent a", ReviewTraceMapper.KindInternal, T0);
        root.Set("gen_ai.operation.name", "invoke_agent");
        TranscriptTraceAdapters.Usage(root, 30, 6);
        root.Set("gen_ai.usage.cost", 0.5);
        var tool = ctx.Add("tool", root.SpanId, "execute_tool Task", ReviewTraceMapper.KindInternal, T0.AddSeconds(1));
        tool.Set("gen_ai.operation.name", "execute_tool");
        var sub = ctx.Add("sub", tool.SpanId, "invoke_agent helper", ReviewTraceMapper.KindInternal, T0.AddSeconds(2));
        sub.Set("gen_ai.operation.name", "invoke_agent");
        var chat = ctx.Add("chat", sub.SpanId, "chat m", ReviewTraceMapper.KindClient, T0.AddSeconds(3));
        chat.Set("gen_ai.operation.name", "chat");
        TranscriptTraceAdapters.Usage(chat, 30, 6);
        var failed = ctx.Add("bad", sub.SpanId, "execute_tool Bash", ReviewTraceMapper.KindInternal, T0.AddSeconds(4));
        failed.Set("gen_ai.operation.name", "execute_tool");
        failed.End = T0.AddMinutes(2);
        failed.Fail("tool_error", "tool error");

        var spans = TranscriptTraceFinisher.Finish(ctx.Spans, root.SpanId, TranscriptTraceOptions.Off);
        ReviewTraceSpan Of(TraceSpanDraft draft) => spans.Single(s => s.SpanId == draft.SpanId);
        object? Value(TraceSpanDraft draft, string key) => Of(draft).Attributes.FirstOrDefault(a => a.Key == key).Value;

        Value(root, "gen_ai.usage.input_tokens").ShouldBeNull();
        Value(root, "llm.token_count.total").ShouldBeNull();
        Value(root, "antiphon.usage.input_tokens").ShouldBe(30L);
        Value(root, "gen_ai.usage.cost").ShouldBe(0.5, "no descendant carries cost");
        Value(chat, "gen_ai.usage.input_tokens").ShouldBe(30L);

        Value(root, TranscriptTraceKeys.DescendantErrors).ShouldBe(1L);
        Value(tool, TranscriptTraceKeys.DescendantErrors).ShouldBe(1L);
        Value(sub, TranscriptTraceKeys.DescendantErrors).ShouldBe(1L);
        Value(root, TranscriptTraceKeys.ToolErrors).ShouldBe(1L);
        Value(sub, TranscriptTraceKeys.ToolErrors).ShouldBe(1L);
        Value(tool, TranscriptTraceKeys.ToolErrors).ShouldBeNull("only the root and invoke_agent spans count tool errors");
        Of(root).StatusCode.ShouldBe(ReviewTraceMapper.StatusUnset, "a child's error never changes a parent's own status");

        Of(root).End.ShouldBe(T0.AddMinutes(2), "parents widen to cover their children");
        Of(tool).End.ShouldBe(T0.AddMinutes(2));
    }
}
