using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Data.Common;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Supervision;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public partial class AgentSessionRuntimeTests
{
    [Test]
    public async Task Admission_skips_empty_api_lookups_but_checks_durable_turns_across_writers_and_restart()
    {
        var capture = new TranscriptCommandCapture();
        await using var f = await PersistFixture.CreateAsync(capture);
        var id = f.SessionId;
        var text = TranscriptEvent(id, 1, TranscriptKinds.AssistantText, "text", "reply") with { ApiCallId = "shared" };
        var end = TurnEndEvent(TranscriptKinds.StopReasons.EndTurn, id, "end") with { Sequence = 2 };
        await f.Runtime.PersistTranscriptAsync(id, [text, end]);
        await f.Runtime.PersistTranscriptAsync(id, [text, end]);
        var emptyLookups = capture.Reads.Count(c => c.Sql.Contains("SELECT t.\"ApiCallId\""));

        var turn = end with { Uuid = "first", Sequence = 3, ApiCallId = "shared" };
        await using (var other = f.NewServer())
            await other.GetRequiredService<AgentSessionRuntime>().PersistTranscriptAsync(id, [turn]);
        await f.Runtime.PersistTranscriptAsync(id, [turn, turn with { Uuid = "second", Sequence = 4 }]);
        await f.RestartAsync();
        await f.Runtime.PersistTranscriptAsync(id, [
            turn with { Uuid = "continued", Sequence = 1 },
            turn with { Uuid = "next", Sequence = 2, ApiCallId = "new" },
            turn with { Uuid = "duplicate", Sequence = 3, ApiCallId = "new" },
        ]);

        await using var db = f.Db();
        var boundaries = await db.SessionRuntimeActions.Where(a => a.AgentSessionId == id)
            .OrderBy(a => a.Sequence).Select(a => a.TurnBoundary).ToListAsync();
        boundaries.ShouldBe([false, true, true, false, false, true, false]);
        emptyLookups.ShouldBe(0);
    }

    [Test]
    public async Task C698_same_uuid_different_kinds_survive_replay_across_sessions_and_generations()
    {
        await using var first = await PersistFixture.CreateAsync();
        await using var second = await PersistFixture.CreateAsync();
        var batch = new[]
        {
            TranscriptEvent(first.SessionId, 1, TranscriptKinds.UserPrompt, "shared", "prompt"),
            TranscriptEvent(first.SessionId, 2, TranscriptKinds.AssistantText, "shared", "answer"),
            TurnEndEvent(TranscriptKinds.StopReasons.EndTurn, first.SessionId, "shared") with { Sequence = 3 }
        };
        (await first.Runtime.PersistTranscriptAsync(first.SessionId, batch)).AddedTurnBoundary.ShouldBeTrue();
        (await first.RowsAsync()).Count.ShouldBe(3);
        var generation = batch.Select(e => e with { Sequence = 1 }).Append(
            TranscriptEvent(first.SessionId, 1, TranscriptKinds.ToolCall, "shared", "new generation")).ToArray();
        var added = await first.Runtime.PersistTranscriptAsync(first.SessionId, generation);
        added.AddedTurnBoundary.ShouldBeFalse();
        added.LastStoredSeq.ShouldBe(4);
        (await first.Runtime.PersistTranscriptAsync(first.SessionId, generation)).LastStoredSeq.ShouldBeNull();
        var rows = await first.RowsAsync();
        rows.Select(r => r.Kind).ShouldBe([TranscriptKinds.UserPrompt, TranscriptKinds.AssistantText,
            TranscriptKinds.TurnEnd, TranscriptKinds.ToolCall]);
        rows.Select(r => r.Sequence).ShouldBe([1L, 2L, 3L, 4L]);
        (await second.Runtime.PersistTranscriptAsync(second.SessionId,
            batch.Select(e => e with { SessionId = second.SessionId }).ToArray())).AddedTurnBoundary.ShouldBeTrue();
        (await second.RowsAsync()).Count.ShouldBe(3);
    }

    [Test]
    public async Task C698_1025_uuid_keys_are_bounded_and_replays_preserve_every_pair_and_sequence()
    {
        var capture = new TranscriptCommandCapture();
        await using var f = await PersistFixture.CreateAsync(capture);
        await f.Runtime.PersistTranscriptAsync(f.SessionId,
            [TranscriptEvent(f.SessionId, 2000, TranscriptKinds.ToolResult, "key-0", "previous generation")]);
        var entries = Enumerable.Range(0, 1025).Select(i =>
            TranscriptEvent(f.SessionId, i + 1, TranscriptKinds.ToolResult, $"key-{i}", "synthetic")).ToList();
        entries.Insert(512, entries[0]);
        entries.Insert(513, entries[0] with { Kind = TranscriptKinds.ToolCall });
        entries.Add(entries[512]);
        entries.Add(entries[514] with { Kind = TranscriptKinds.AssistantText });
        var expected = entries.Select(e => (e.Uuid, e.Kind)).ToHashSet();
        capture.Clear();
        var result = await f.Runtime.PersistTranscriptAsync(f.SessionId, entries);
        var commands = capture.Membership.ToArray();
        commands.Length.ShouldBe(3);
        commands.SelectMany(c => c.Parameters).Where(p => p.Value is IEnumerable<string>)
            .Select(p => ((IEnumerable<string>)p.Value!).Count()).ShouldBe([512, 512, 1]);
        var rows = await f.RowsAsync();
        rows.Count.ShouldBe(expected.Count);
        rows.Select(r => (r.Uuid, r.Kind)).ToHashSet().SetEquals(expected).ShouldBeTrue();
        rows.Select(r => r.Sequence).ShouldBe(Enumerable.Range(2000, expected.Count).Select(i => (long)i));
        result.LastStoredSeq.ShouldBe(1999 + expected.Count);
        capture.Clear();
        (await f.Runtime.PersistTranscriptAsync(f.SessionId, entries)).LastStoredSeq.ShouldBeNull();
        // CARD-1888: the clean commit above recorded the prefix memo, so the identical replay
        // probes no UUID at all (it used to repeat the three chunk commands).
        capture.Membership.Count().ShouldBe(0);
        (await f.RowsAsync()).Count.ShouldBe(expected.Count);
        f.Logs.ShouldNotContain(l => l.Contains("Failed to persist"));
    }

    [Test]
    public async Task C698_null_uuid_batches_dedup_by_sequence_without_a_uuid_read()
    {
        var capture = new TranscriptCommandCapture();
        await using var f = await PersistFixture.CreateAsync(capture);
        var first = TranscriptEvent(f.SessionId, 5, TranscriptKinds.AssistantText, "unused", "original") with { Uuid = null };
        var entries = new[] { first, first with { Text = "duplicate" }, first with { Sequence = 6 } };
        capture.Clear();
        (await f.Runtime.PersistTranscriptAsync(f.SessionId, entries)).LastStoredSeq.ShouldBe(6);
        capture.Membership.ShouldBeEmpty();
        (await f.Runtime.PersistTranscriptAsync(f.SessionId, entries)).LastStoredSeq.ShouldBeNull();
        capture.Membership.ShouldBeEmpty();
        var rows = await f.RowsAsync();
        rows.Select(r => r.Sequence).ShouldBe([5L, 6L]);
        rows.ShouldAllBe(r => r.Uuid == null && r.Text == "original");
    }

    [Test]
    public async Task C561_a_NUL_in_tool_result_text_persists_as_U_FFFD()
    {
        await using var f = await PersistFixture.CreateAsync();
        var poison = "No Instance(s) Available.\r\r\n\r\0\n\0";
        await f.Runtime.ObserveTranscriptAsync(
            TranscriptEvent(f.SessionId, 1, TranscriptKinds.ToolResult, "u-nul", poison), default);
        await f.DrainAsync();

        var rows = await f.RowsAsync();
        rows.ShouldHaveSingleItem();
        rows[0].Text.ShouldBe("No Instance(s) Available.\r\r\n\r\uFFFD\n\uFFFD");
        rows[0].Text.ShouldNotContain('\0');
        f.Logs.ShouldNotContain(l => l.Contains("Failed to persist"));
        GetPayloadValue<string>(
            f.EventBus.PublishedEvents.Single(e => e.EventName == "SessionTranscript").Payload,
            "text").ShouldContain('\0');
        (await f.Runtime.PersistTranscriptAsync(f.SessionId, [
            TranscriptEvent(f.SessionId, 2, TranscriptKinds.ToolResult, "u-nul-2", poison)
        ])).LastStoredSeq.ShouldBe(2);
    }

    [Test]
    [Arguments("sanitized")]
    [Arguments("safe-stub")]
    public async Task C1259_deferred_UI_payload_preserves_original_fields_after_restart(string variant)
    {
        await using var clone = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var f = await PersistFixture.CreateAsync(connectionString: clone.ConnectionString);
        await f.Runtime.PersistTranscriptAsync(f.SessionId,
            [TranscriptEvent(f.SessionId, 40, TranscriptKinds.ToolResult, "older-history", "old")]);
        await f.DrainAsync();
        var before = f.EventBus.PublishedEvents.Count(e => e.EventName == "SessionTranscript");
        var original = new SessionRunnerTranscriptEvent(f.SessionId, 1, TranscriptKinds.ToolResult,
            "source\0uuid", "parent\0uuid", new DateTimeOffset(2026, 10, 15, 10, 2, 3, TimeSpan.FromHours(2)).AddTicks(7),
            "assistant\0", "before😀\0literal\uFFFDafter\0", variant == "safe-stub" ? new string('x', 201) : "tool\0name",
            "distinct-input\0", "tool-use\0", true, "stop\0", ApiCallId: "api\0id", InputTokens: 19,
            OutputTokens: 23, CacheReadTokens: 29, CacheCreationTokens: 31, IsApiError: true,
            ApiErrorClass: "error\0class", ApiErrorStatus: 429, ApiErrorTimeZoneId: "zone\0", Model: "model\0", ModelCalls: 3);
        await f.Runtime.ObserveTranscriptAsync(original, default);
        await using (var db = f.Db())
        {
            var row = await db.TranscriptEntries.SingleAsync(t => t.AgentSessionId == f.SessionId && t.Sequence == 41);
            row.Text.ShouldNotContain('\0');
            row.Uuid.ShouldBe("source\uFFFDuuid");
            if (variant == "safe-stub")
            {
                row.Text.ShouldBe("[transcript text not persistable: 22001]");
                row.ToolName.ShouldBe(new string('x', 199) + "…");
                row.ToolInput.ShouldBeNull();
            }
            else row.Text.ShouldBe("before😀\uFFFDliteral\uFFFDafter\uFFFD");
            var debt = await db.SessionRuntimeActions.SingleAsync(a => a.TranscriptEntryId == row.Id);
            debt.Sequence.ShouldBe(41); debt.ProducerSequence.ShouldBe(1);
            debt.UiProjectionVersion.ShouldBe(1); debt.UiProjectionDelta.ShouldNotBeEmpty();
        }
        f.EventBus.PublishedEvents.Count(e => e.EventName == "SessionTranscript").ShouldBe(before);
        await f.RestartAsync();
        await f.DiscoverAndDrainAsync();
        var received = f.EventBus.PublishedEvents.Where(e => e.EventName == "SessionTranscript").Skip(before).ShouldHaveSingleItem();
        foreach (var field in typeof(SessionRunnerTranscriptEvent).GetProperties())
        {
            var name = char.ToLowerInvariant(field.Name[0]) + field.Name[1..];
            var publishedField = received.Payload.GetType().GetProperty(name);
            publishedField.ShouldNotBeNull($"the UI must preserve {field.Name}");
            publishedField.GetValue(received.Payload).ShouldBe(field.GetValue(original), field.Name);
        }
        GetPayloadValue<string>(received.Payload, "text").ShouldContain('\0');
        var timestamp = GetPayloadValue<DateTimeOffset>(received.Payload, "timestamp");
        timestamp.Ticks.ShouldBe(original.Timestamp!.Value.Ticks);
        timestamp.Offset.ShouldBe(TimeSpan.FromHours(2));
        var stored = (await f.RowsAsync()).Single(t => t.Sequence == 41);
        stored.Text.ShouldNotContain('\0');
        await f.RestartAsync();
        await f.Runtime.ObserveTranscriptAsync(original, default);
        await f.DiscoverAndDrainAsync();
        f.EventBus.PublishedEvents.Count(e => e.EventName == "SessionTranscript").ShouldBe(before + 1);
        (await f.RowsAsync()).Count.ShouldBe(2);
    }

    [Test]
    public async Task C561_NUL_in_every_string_member_is_replaced_and_the_sanitised_uuid_dedups()
    {
        await using var f = await PersistFixture.CreateAsync();
        var raw = new SessionRunnerTranscriptEvent(
            f.SessionId, 1, TranscriptKinds.ToolCall, "u\0id", "p\0", DateTimeOffset.UtcNow,
            "us\0er", "t\0", "Ba\0sh", "{\"x\":\"\0\"}", null, null, "end\0",
            Model: "m\0");
        (await f.Runtime.PersistTranscriptAsync(f.SessionId, [raw])).LastStoredSeq.ShouldBe(1);
        var row = (await f.RowsAsync()).ShouldHaveSingleItem();
        row.Uuid.ShouldBe("u\uFFFDid");
        row.ParentUuid.ShouldBe("p\uFFFD");
        row.Role.ShouldBe("us\uFFFDer");
        row.ToolName.ShouldBe("Ba\uFFFDsh");
        row.ToolInput.ShouldBe("{\"x\":\"\uFFFD\"}");
        row.StopReason.ShouldBe("end\uFFFD");
        row.Model.ShouldBe("m\uFFFD");
        row.Text.ShouldBe("t\uFFFD");
        (await f.Runtime.PersistTranscriptAsync(f.SessionId, [raw])).LastStoredSeq.ShouldBeNull();
        (await f.RowsAsync()).ShouldHaveSingleItem();
        f.Logs.ShouldNotContain(l => l.Contains("Failed to persist"));
    }

    [Test]
    public async Task C561_a_row_that_exceeds_a_column_lands_as_a_clipped_stub_and_its_siblings_land_verbatim()
    {
        await using var f = await PersistFixture.CreateAsync();
        var result = await f.Runtime.PersistTranscriptAsync(f.SessionId, [
            TranscriptEvent(f.SessionId, 1, TranscriptKinds.UserPrompt, "u1", "hello"),
            new SessionRunnerTranscriptEvent(
                f.SessionId, 2, TranscriptKinds.ToolCall, "u2", null, DateTimeOffset.UtcNow,
                "assistant", null, new string('x', 201), "SECRET-INPUT-MARKER {...}", null, null, null),
            TurnEndEvent(TranscriptKinds.StopReasons.EndTurn, f.SessionId, "u3") with { Sequence = 3 }
        ]);
        var rows = await f.RowsAsync();
        rows.Count.ShouldBe(3);
        rows[0].Text.ShouldBe("hello");
        rows[2].Kind.ShouldBe(TranscriptKinds.TurnEnd);
        rows[2].StopReason.ShouldBe("end_turn");
        var stub = rows[1];
        stub.ShouldNotBeNull();
        stub.Uuid.ShouldBe("u2");
        stub.Kind.ShouldBe(TranscriptKinds.ToolCall);
        stub.ToolName!.Length.ShouldBe(200);
        stub.ToolName.ShouldEndWith("…");
        stub.ToolName[..199].ShouldBe(new string('x', 199));
        stub.Text.ShouldBe("[transcript text not persistable: 22001]");
        stub.ToolInput.ShouldBeNull();
        stub.Sequence.ShouldBe(2);
        result.AddedTurnBoundary.ShouldBeTrue();
        result.LastStoredSeq.ShouldBe(3);
        var warning = f.Logs.Where(l => l.StartsWith("[Warning]")).ShouldHaveSingleItem();
        warning.ShouldContain(f.SessionId.ToString());
        warning.ShouldContain("u2");
        warning.ShouldContain("ToolCall");
        warning.ShouldContain("22001");
        warning.ShouldContain(" 2");
        warning.ShouldNotContain("SECRET-INPUT-MARKER");
        warning.ShouldNotContain(new string('x', 201));
        f.Runtime.TryGetTranscriptPersistFailure(f.SessionId, out var mark).ShouldBeTrue();
        mark.Failures.ShouldBe(1);
        mark.Detail.ShouldBe("22001");
    }

    [Test]
    public async Task C561_a_row_that_fails_as_a_stub_is_skipped_and_the_result_reflects_landed_rows_only()
    {
        var fault = new RowFailure { Uuid = "u2" };
        await using var f = await PersistFixture.CreateAsync(fault);
        var result = await f.Runtime.PersistTranscriptAsync(f.SessionId, [
            TranscriptEvent(f.SessionId, 1, TranscriptKinds.UserPrompt, "u1", "hello"),
            TurnEndEvent(TranscriptKinds.StopReasons.EndTurn, f.SessionId, "u2") with { Sequence = 2 },
            TranscriptEvent(f.SessionId, 3, TranscriptKinds.AssistantText, "u3", "answer")
        ]);
        var rows = await f.RowsAsync();
        rows.Select(r => r.Uuid).ShouldBe(["u1", "u3"]);
        result.AddedTurnBoundary.ShouldBeFalse();
        result.AddedAssistantText.ShouldBeTrue();
        result.LastStoredSeq.ShouldBe(3);
        fault.Hits.ShouldBe(3);
        var warning = f.Logs.Where(l => l.StartsWith("[Warning]")).ShouldHaveSingleItem();
        warning.ShouldContain("u2");
        warning.ShouldContain("skipped");
        warning.ShouldContain("XX000");
        f.Runtime.TryGetTranscriptPersistFailure(f.SessionId, out var mark).ShouldBeTrue();
        mark.Failures.ShouldBe(1);
        mark.Detail.ShouldBe("XX000");
    }

    [Test]
    public async Task C561_a_unique_violation_from_a_concurrent_catch_up_is_skipped_without_a_stub_or_a_mark()
    {
        var fault = new RacingCatchUp { Uuid = "u2" };
        await using var f = await PersistFixture.CreateAsync(fault);
        var result = await f.Runtime.PersistTranscriptAsync(f.SessionId, [
            TranscriptEvent(f.SessionId, 1, TranscriptKinds.UserPrompt, "u1", "one"),
            TranscriptEvent(f.SessionId, 2, TranscriptKinds.UserPrompt, "u2", "ours"),
            TranscriptEvent(f.SessionId, 3, TranscriptKinds.AssistantText, "u3", "three")
        ]);
        var rows = await f.RowsAsync();
        rows.Count.ShouldBe(3);
        rows.Single(r => r.Uuid == "u2").Text.ShouldBe("racing copy");
        rows.Count(r => r.Uuid == "u2").ShouldBe(1);
        fault.SightingsOf("u2").ShouldBe(2);
        f.Runtime.TryGetTranscriptPersistFailure(f.SessionId, out _).ShouldBeFalse();
        f.Logs.ShouldNotContain(l => l.StartsWith("[Warning]"));
        f.Logs.ShouldContain(l => l.StartsWith("[Debug]") && l.Contains("u2") && l.Contains("23505"));
        result.LastStoredSeq.ShouldBe(3);
    }

    [Test]
    public async Task C561_a_transient_failure_on_the_stub_stops_the_loop_and_a_later_delivery_recovers()
    {
        var fault = new RowFailure { Uuid = "u2", TransientOnStub = true };
        await using var f = await PersistFixture.CreateAsync(fault);
        var batch = new[]
        {
            TranscriptEvent(f.SessionId, 1, TranscriptKinds.UserPrompt, "u1", "hello"),
            TurnEndEvent(TranscriptKinds.StopReasons.EndTurn, f.SessionId, "u2") with { Sequence = 2 },
            TranscriptEvent(f.SessionId, 3, TranscriptKinds.AssistantText, "u3", "answer")
        };
        var first = await f.Runtime.PersistTranscriptAsync(f.SessionId, batch);
        first.LastStoredSeq.ShouldBe(1);
        first.AddedTurnBoundary.ShouldBeFalse();
        first.AddedAssistantText.ShouldBeFalse();
        (await f.RowsAsync()).Select(r => r.Uuid).ShouldBe(["u1"]);
        f.Runtime.TryGetTranscriptPersistFailure(f.SessionId, out var mark).ShouldBeTrue();
        mark.Failures.ShouldBe(1);
        mark.Detail.ShouldContain("SyntheticTransientDbException");
        f.Logs.ShouldNotContain(l => l.Contains("skipped") && l.Contains("u2"));
        fault.Armed = false;
        var second = await f.Runtime.PersistTranscriptAsync(f.SessionId, batch);
        second.LastStoredSeq.ShouldBe(3);
        second.AddedTurnBoundary.ShouldBeTrue();
        var rows = await f.RowsAsync();
        rows.Select(r => r.Uuid).ShouldBe(["u1", "u2", "u3"]);
        rows.Single(r => r.Uuid == "u2").Text.ShouldBeNull();
        f.Runtime.TryGetTranscriptPersistFailure(f.SessionId, out _).ShouldBeFalse();
    }

    [Test]
    public async Task C561_a_non_database_persist_failure_records_the_mark()
    {
        var fault = new NonDatabaseFailure();
        await using var f = await PersistFixture.CreateAsync(fault);
        var first = await f.Runtime.PersistTranscriptAsync(
            f.SessionId, [TranscriptEvent(f.SessionId, 1, TranscriptKinds.UserPrompt, "u1", "hello")]);
        first.LastStoredSeq.ShouldBeNull();
        f.Logs.ShouldContain(l => l.Contains("Failed to persist"));
        f.Runtime.TryGetTranscriptPersistFailure(f.SessionId, out var mark).ShouldBeTrue();
        mark.Failures.ShouldBe(1);
        mark.Detail.ShouldBe("InvalidOperationException");
        var second = await f.Runtime.PersistTranscriptAsync(
            f.SessionId, [TranscriptEvent(f.SessionId, 1, TranscriptKinds.UserPrompt, "u1", "hello")]);
        second.LastStoredSeq.ShouldBe(1);
        f.Runtime.TryGetTranscriptPersistFailure(f.SessionId, out _).ShouldBeFalse();
    }

    [Test]
    public async Task C561_disposing_the_session_removes_the_persist_failure_mark()
    {
        var fault = new NonDatabaseFailure();
        await using var f = await PersistFixture.CreateAsync(fault);
        await f.Runtime.PersistTranscriptAsync(
            f.SessionId, [TranscriptEvent(f.SessionId, 1, TranscriptKinds.UserPrompt, "u1", "hello")]);
        f.Runtime.TryGetTranscriptPersistFailure(f.SessionId, out _).ShouldBeTrue();
        await f.Runtime.DisposeSessionAsync(f.SessionId);
        f.Runtime.TryGetTranscriptPersistFailure(f.SessionId, out _).ShouldBeFalse();
    }

    [Test]
    public async Task C561_a_stubbed_manual_compaction_boundary_still_reports_the_boundary()
    {
        var fault = new RowFailure { Uuid = "u2", FailOnceThenStub = true };
        await using var f = await PersistFixture.CreateAsync(fault);
        var result = await f.Runtime.PersistTranscriptAsync(f.SessionId, [
            TranscriptEvent(f.SessionId, 1, TranscriptKinds.AssistantText, "u1", "before"),
            new SessionRunnerTranscriptEvent(
                f.SessionId, 2, TranscriptKinds.CompactBoundary, "u2", null, DateTimeOffset.UtcNow,
                "system", "Compacted (manual) summary…", null, null, null, null, null)
        ]);
        var rows = await f.RowsAsync();
        rows.Count.ShouldBe(2);
        rows[1].Text.ShouldBe("[transcript text not persistable: XX000]");
        result.AddedManualCompactBoundary.ShouldBeTrue();
        result.AddedTurnBoundary.ShouldBeFalse();
    }

    [Test]
    public async Task C561_a_redelivered_unpersistable_row_dedups_against_its_stub()
    {
        await using var f = await PersistFixture.CreateAsync();
        var poison = new SessionRunnerTranscriptEvent(
            f.SessionId, 2, TranscriptKinds.ToolCall, "u2", null, DateTimeOffset.UtcNow,
            "assistant", null, new string('x', 201), "SECRET-INPUT-MARKER {...}", null, null, null);
        await f.Runtime.PersistTranscriptAsync(f.SessionId, [
            TranscriptEvent(f.SessionId, 1, TranscriptKinds.UserPrompt, "u1", "hello"),
            poison,
            TurnEndEvent(TranscriptKinds.StopReasons.EndTurn, f.SessionId, "u3") with { Sequence = 3 }
        ]);
        await f.Runtime.ObserveTranscriptAsync(poison, default);
        await f.Runtime.ObserveTranscriptAsync(poison, default);
        (await f.Runtime.PersistTranscriptAsync(f.SessionId, [poison])).LastStoredSeq.ShouldBeNull();
        var rows = await f.RowsAsync();
        rows.Count(r => r.Uuid == "u2").ShouldBe(1);
        rows.Count.ShouldBe(3);
        f.Logs.Count(l => l.StartsWith("[Warning]")).ShouldBe(1);
        f.Runtime.TryGetTranscriptPersistFailure(f.SessionId, out var mark).ShouldBeTrue();
        mark.Failures.ShouldBe(1);
    }

    [Test]
    public async Task C561_sync_over_a_runner_snapshot_with_the_poison_line_persists_once_and_never_retries()
    {
        var sid = Guid.NewGuid();
        var snapshot = new SessionRunnerTranscriptDto(sid, [
            TranscriptEvent(sid, 1, TranscriptKinds.UserPrompt, "u1", "hi"),
            TranscriptEvent(sid, 2, TranscriptKinds.ToolResult, "u2", "No Instance(s) Available.\r\r\n\r\0\n\0"),
            TurnEndEvent(TranscriptKinds.StopReasons.EndTurn, sid, "u3") with { Sequence = 3 }
        ], 3);
        await using var f = await PersistFixture.CreateAsync(runner: new SnapshotRunnerClient(snapshot), sessionId: sid);
        await f.Runtime.SyncTranscriptAsync(sid, default);
        await f.Runtime.SyncTranscriptAsync(sid, default);
        var rows = await f.RowsAsync();
        rows.Count.ShouldBe(3);
        rows.Single(r => r.Uuid == "u2").Text.ShouldBe("No Instance(s) Available.\r\r\n\r\uFFFD\n\uFFFD");
        f.Logs.ShouldNotContain(l => l.Contains("Failed to persist"));
        f.Logs.ShouldNotContain(l => l.Contains("Transcript sync skipped"));
    }

    [Test]
    public async Task C1403_persist_prelude_is_one_command()
    {
        // CARD-1403 S3 / V-7: a mixed batch on a session with prior rows used to read the session,
        // the UUID identities, the null-UUID sequences and the stored max in four commands.
        var budget = new QueryBudget(null, "rt.ingest.", "session-state.identity");
        await using var f = await PersistFixture.CreateAsync(budget);
        await f.Runtime.PersistTranscriptAsync(f.SessionId,
            [TranscriptEvent(f.SessionId, 1, TranscriptKinds.UserPrompt, "c1403-prior", "prior")]);
        var batch = Enumerable.Range(0, 10)
            .Select(i => TranscriptEvent(f.SessionId, i + 2, TranscriptKinds.AssistantText, $"c1403-{i}", "row"))
            .Concat(new[]
            {
                TranscriptEvent(f.SessionId, 20, TranscriptKinds.ToolResult, "unused", "no uuid") with { Uuid = null },
                TranscriptEvent(f.SessionId, 21, TranscriptKinds.ToolResult, "unused", "no uuid") with { Uuid = null },
            })
            .ToArray();

        using (var scope = budget.Begin())
        {
            (await f.Runtime.PersistTranscriptAsync(f.SessionId, batch)).LastStoredSeq.ShouldNotBeNull();
            scope.ShouldBeWithin(1);
            scope.Count.ShouldBe(1);
        }

        // D-3: a duplicate batch pays the same prelude; with 100 ms injected per prelude command
        // the count is the assertion and the elapsed time is evidence only.
        budget.Delay = TimeSpan.FromMilliseconds(100);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using (var scope = budget.Begin())
        {
            (await f.Runtime.PersistTranscriptAsync(f.SessionId, batch)).LastStoredSeq.ShouldBeNull();
            Console.WriteLine($"C1403 ingest prelude with 100 ms per prelude command: {scope.Count} command(s), "
                + $"{clock.ElapsedMilliseconds} ms elapsed");
            scope.Count.ShouldBe(1);
        }

        (await f.RowsAsync()).Count.ShouldBe(13);
        f.Logs.ShouldNotContain(l => l.Contains("Failed to persist"));
    }

    [Test]
    public async Task C1403_persist_prelude_keeps_dedup_and_rebase()
    {
        // CARD-1403 S3 / V-8: the one-command prelude must give the same dedup and rebase answers
        // as the four reads it replaced.
        await using var f = await PersistFixture.CreateAsync();
        var batch = new[]
        {
            TranscriptEvent(f.SessionId, 1, TranscriptKinds.UserPrompt, "c1403-a", "prompt"),
            TranscriptEvent(f.SessionId, 2, TranscriptKinds.AssistantText, "c1403-b", "answer"),
            TranscriptEvent(f.SessionId, 3, TranscriptKinds.ToolCall, "c1403-b", "same uuid, other kind"),
            TranscriptEvent(f.SessionId, 4, TranscriptKinds.ToolResult, "unused", "four") with { Uuid = null },
            TranscriptEvent(f.SessionId, 5, TranscriptKinds.ToolResult, "unused", "five") with { Uuid = null },
        };
        (await f.Runtime.PersistTranscriptAsync(f.SessionId, batch)).LastStoredSeq.ShouldBe(5);
        (await f.Runtime.PersistTranscriptAsync(f.SessionId, batch)).LastStoredSeq.ShouldBeNull("a replay adds nothing");
        (await f.RowsAsync()).Select(r => r.Sequence).ShouldBe([1L, 2L, 3L, 4L, 5L]);

        // A relaunched tailer restarts its numbering: new UUIDs are rebased past the stored max, a
        // null-UUID row whose sequence is already stored is a duplicate, and a new one is rebased.
        var relaunch = new[]
        {
            TranscriptEvent(f.SessionId, 1, TranscriptKinds.UserPrompt, "c1403-r1", "relaunch prompt"),
            TranscriptEvent(f.SessionId, 2, TranscriptKinds.AssistantText, "c1403-r2", "relaunch answer"),
            TranscriptEvent(f.SessionId, 5, TranscriptKinds.ToolResult, "unused", "stored five") with { Uuid = null },
            TranscriptEvent(f.SessionId, 6, TranscriptKinds.ToolResult, "unused", "late six") with { Uuid = null },
        };
        (await f.Runtime.PersistTranscriptAsync(f.SessionId, relaunch)).LastStoredSeq.ShouldBe(8);
        (await f.Runtime.PersistTranscriptAsync(f.SessionId, relaunch)).LastStoredSeq.ShouldBeNull();

        var rows = await f.RowsAsync();
        rows.Select(r => r.Sequence).ShouldBe([1L, 2L, 3L, 4L, 5L, 6L, 7L, 8L]);
        rows.Select(r => r.Text).ShouldBe(["prompt", "answer", "same uuid, other kind", "four", "five",
            "relaunch prompt", "relaunch answer", "late six"]);
        rows.Count(r => r.Uuid == "c1403-b").ShouldBe(2);
        f.Logs.ShouldNotContain(l => l.Contains("Failed to persist"));
    }

    [Test]
    public async Task NullUuidGapReplay_stores_each_queue_identity_once()
    {
        // CARD-2395 D-4. Sequences 1 and 10 are stored, so runner sequence 5 is a gap. A full
        // snapshot rebased that null-uuid QueueEnqueue onto a new sequence and the next snapshot
        // inserted it again. The identity is the sanitized event, so sequence 6 is the same row
        // and a different body is a second row. Every timestamp is the measured enqueue instant.
        var at = new DateTimeOffset(2026, 11, 10, 16, 48, 0, TimeSpan.Zero);
        var budget = new QueryBudget(null, "rt.ingest.", "session-state.identity");
        await using var f = await PersistFixture.CreateAsync(budget);
        var first = new SessionRunnerTranscriptEvent(
            f.SessionId, 1, TranscriptKinds.UserPrompt, "gap-1", null, at, "user", "one",
            null, null, null, null, null);
        var tenth = new SessionRunnerTranscriptEvent(
            f.SessionId, 10, TranscriptKinds.AssistantText, "gap-10", null, at, "assistant", "ten",
            null, null, null, null, null);
        (await f.Runtime.PersistTranscriptAsync(f.SessionId, [first, tenth])).LastStoredSeq.ShouldBe(10);

        var queue = new SessionRunnerTranscriptEvent(
            f.SessionId, 5, TranscriptKinds.QueueEnqueue, null, null, at, null, "brief",
            null, null, null, null, null);
        var snapshot = new[] { first, tenth, queue };
        (await f.Runtime.PersistTranscriptAsync(f.SessionId, snapshot)).LastStoredSeq.ShouldBe(11);
        var seeded = await f.RowsAsync();
        seeded.Count(r => r.Kind == TranscriptKinds.QueueEnqueue).ShouldBe(1);
        seeded.Single(r => r.Kind == TranscriptKinds.QueueEnqueue).Sequence.ShouldBe(11);

        long? replayStored;
        using (var scope = budget.Begin())
        {
            var replay = await f.Runtime.PersistTranscriptAsync(f.SessionId, snapshot);
            scope.Count.ShouldBe(1);
            replayStored = replay.LastStoredSeq;
        }

        var replayed = await f.RowsAsync();
        replayed.Count(r => r.Kind == TranscriptKinds.QueueEnqueue).ShouldBe(1);
        replayStored.ShouldBeNull();

        var shifted = queue with { Sequence = 6 };
        (await f.Runtime.PersistTranscriptAsync(f.SessionId, [first, tenth, shifted])).LastStoredSeq.ShouldBeNull();
        (await f.RowsAsync()).Count(r => r.Kind == TranscriptKinds.QueueEnqueue).ShouldBe(1);

        var other = queue with { Sequence = 7, Text = "other" };
        (await f.Runtime.PersistTranscriptAsync(f.SessionId, [first, tenth, other])).LastStoredSeq.ShouldNotBeNull();
        var rows = await f.RowsAsync();
        rows.Where(r => r.Kind == TranscriptKinds.QueueEnqueue).Select(r => r.Text).OrderBy(t => t).ShouldBe(["brief", "other"]);
        await using (var db = f.Db())
        {
            (await db.TranscriptNullUuidIdentities.CountAsync(i => i.AgentSessionId == f.SessionId)).ShouldBe(2);
        }
        rows.Count(r => r.Uuid == "gap-1").ShouldBe(1);
        rows.Count(r => r.Uuid == "gap-10").ShouldBe(1);
        f.Logs.ShouldNotContain(l => l.Contains("Failed to persist"));
    }

    [Test]
    [Arguments(TranscriptKinds.TurnTitle)]
    [Arguments(TranscriptKinds.UserPrompt)]
    [Arguments(TranscriptKinds.ToolResult)]
    public async Task C2748_gap_replay_preserves_two_equal_records_once_each(string kind)
    {
        var clock = new FakeTimeProvider();
        var budget = new QueryBudget(null, "rt.ingest.", "session-state.identity");
        await using var f = await SessionStateTestFixture.CreateAsync(budget, clock: clock);
        var first = f.Event(1);
        var tenth = f.Event(10);
        (await f.Runtime.PersistTranscriptAsync(f.SessionId, [first, tenth])).LastStoredSeq.ShouldBe(10);

        var part = kind switch
        {
            TranscriptKinds.TurnTitle => TranscriptNormalizer.Normalize(
                """{"type":"ai-title","aiTitle":"again"}""").Single(),
            TranscriptKinds.UserPrompt => new GrokTranscriptNormalizer().Normalize(
                """{"timestamp":1787002204,"params":{"update":{"sessionUpdate":"user_message_chunk","content":{"text":"again"}}}}""").Single(),
            _ => TranscriptNormalizer.Normalize(
                """{"type":"user","message":{"content":[{"type":"tool_result","content":"again"}]}}""").Single(),
        };
        part.Kind.ShouldBe(kind);
        part.Uuid.ShouldBeNull();
        var entry = new SessionRunnerTranscriptEvent(f.SessionId, 5, part.Kind, part.Uuid, part.ParentUuid,
            part.Timestamp, part.Role, part.Text, part.ToolName, part.ToolInput, part.ToolUseId, part.ToolIsError, part.StopReason);
        var snapshot = new[] { first, entry, entry with { Sequence = 6 }, tenth };
        (await f.Runtime.PersistTranscriptAsync(f.SessionId, snapshot)).LastStoredSeq.ShouldBe(12);
        var original = await f.RowsAsync();
        original.Select(r => r.Sequence).ShouldBe([1L, 10L, 11L, 12L]);
        original.Skip(2).ShouldAllBe(r => r.Kind == kind && r.Uuid == null && r.Text == "again");

        clock.Advance(TimeSpan.FromMinutes(1));
        using (var reads = budget.Begin())
        {
            var replay = await f.Runtime.PersistTranscriptAsync(f.SessionId, snapshot);
            reads.Count.ShouldBe(1);
            replay.LastStoredSeq.ShouldBeNull("both source sequences are still gaps below the stored maximum");
        }

        await using var restarted = f.NewContainer();
        var renumbered = snapshot.Select(e => e with { Sequence = e.Sequence + 100 }).ToArray();
        var runtime = restarted.GetRequiredService<AgentSessionRuntime>();
        (await runtime.PersistTranscriptAsync(f.SessionId, renumbered)).LastStoredSeq.ShouldBeNull();
        (await f.RowsAsync()).Select(r => r.Id).ShouldBe(original.Select(r => r.Id));
        await using var db = f.Db();
        (await db.TranscriptNullUuidIdentities.CountAsync(i => i.AgentSessionId == f.SessionId)).ShouldBe(2);
    }

    [Test]
    public async Task C2748_same_title_after_another_prompt_is_a_new_occurrence()
    {
        await using var f = await SessionStateTestFixture.CreateAsync(clock: new FakeTimeProvider());
        var title = f.Event(2, TranscriptKinds.TurnTitle, seconds: null, text: "again") with { Uuid = null, Role = null };
        var prompt = f.Event(1, TranscriptKinds.UserPrompt);
        var next = f.Event(3, TranscriptKinds.UserPrompt);
        (await f.Runtime.PersistTranscriptAsync(f.SessionId, [prompt, title])).LastStoredSeq.ShouldBe(2);
        (await f.Runtime.PersistTranscriptAsync(f.SessionId, [next, title with { Sequence = 4 }])).LastStoredSeq.ShouldBe(4);
        (await f.Runtime.PersistTranscriptAsync(f.SessionId, [prompt, title with { Sequence = 9 }])).LastStoredSeq.ShouldBeNull();
        (await f.RowsAsync()).Count(r => r.Kind == TranscriptKinds.TurnTitle).ShouldBe(2);
    }

    [Test]
    public async Task C2748_live_equal_titles_and_snapshot_agree_on_both_occurrences()
    {
        await using var f = await SessionStateTestFixture.CreateAsync(clock: new FakeTimeProvider());
        var title = f.Event(5, TranscriptKinds.TurnTitle, seconds: null, text: "again") with { Uuid = null, Role = null };
        var second = title with { Sequence = 6 };
        await f.Runtime.ObserveTranscriptAsync(title, default);
        await f.Runtime.ObserveTranscriptAsync(second, default);
        (await f.RowsAsync()).Select(r => r.Sequence).ShouldBe([5L, 6L]);
        (await f.Runtime.PersistTranscriptAsync(f.SessionId, [title with { Sequence = 15 }, second with { Sequence = 16 }]))
            .LastStoredSeq.ShouldBeNull();
        (await f.RowsAsync()).Count.ShouldBe(2);
    }

    [Test]
    public async Task C2748_result_time_and_call_id_each_distinguish_a_repeat()
    {
        var clock = new FakeTimeProvider();
        await using var f = await SessionStateTestFixture.CreateAsync(clock: clock);
        var result = f.Event(1, TranscriptKinds.ToolResult, text: "same") with
        {
            Uuid = null, Timestamp = clock.GetUtcNow(), ToolUseId = "a", Role = "user"
        };
        clock.Advance(TimeSpan.FromMilliseconds(1));
        var later = result with { Sequence = 2, Timestamp = clock.GetUtcNow() };
        var otherCall = later with { Sequence = 3, ToolUseId = "b" };
        foreach (var item in new[] { result, later, otherCall })
            (await f.Runtime.PersistTranscriptAsync(f.SessionId, [item])).LastStoredSeq.ShouldBe(item.Sequence);
        foreach (var item in new[] { result, later, otherCall })
            (await f.Runtime.PersistTranscriptAsync(f.SessionId, [item with { Sequence = item.Sequence + 10 }])).LastStoredSeq.ShouldBeNull();
        (await f.RowsAsync()).Select(r => r.ToolUseId).ShouldBe(["a", "a", "b"]);
    }

    [Test]
    public async Task C2748_alert_sweep_reports_only_late_transcript_tails_once_per_session()
    {
        var clock = new FakeTimeProvider();
        await using var f = await SessionStateTestFixture.CreateAsync(clock: clock, configure: services =>
        {
            services.AddScoped<IAlertStore, AlertStore>();
            services.AddScoped<IAlertService, AlertService>();
            services.AddSingleton<IAlertRouter, NullAlertRouter>();
        });
        var ended = clock.GetUtcNow().UtcDateTime;
        var oldId = Guid.NewGuid();
        await using var db = f.Db();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == f.SessionId);
        session.Status = SessionStatus.Stopped;
        session.EndedAt = ended;
        db.AgentSessions.Add(Stopped(oldId, ended.AddDays(-10)));
        void Row(Guid id, int sequence, DateTime createdAt) => db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(), AgentSessionId = id, Sequence = sequence, Kind = TranscriptKinds.TurnTitle,
            Timestamp = ended.AddDays(-1), CreatedAt = createdAt
        });
        Row(oldId, 1, ended.AddHours(-25)); // Arrived a day ago, hours after its end.
        Row(f.OtherId, 1, ended.AddHours(2)); // Still running.
        Row(f.SessionId, 1, ended.AddHours(2)); // Only the highest sequence counts.
        Row(f.SessionId, 2, ended.AddHours(1));
        await db.SaveChangesAsync();

        async Task SweepAsync()
        {
            await using var scope = f.Services.CreateAsyncScope();
            await AlertDigestFlushHostedService.SweepAsync(scope.ServiceProvider, clock.GetUtcNow().UtcDateTime.AddDays(-30), default);
        }

        clock.Advance(TimeSpan.FromHours(3));
        await SweepAsync();
        (await db.Alerts.AnyAsync()).ShouldBeFalse();
        Row(f.SessionId, 3, ended.AddHours(1).AddMilliseconds(1));
        await db.SaveChangesAsync();
        await SweepAsync();
        var alert = await db.Alerts.AsNoTracking().SingleAsync();
        alert.Id.ShouldBe(f.SessionId);
        alert.SessionId.ShouldBe(f.SessionId);
        alert.Severity.ShouldBe(AlertSeverity.Warning);

        await SweepAsync();
        (await db.Alerts.AsNoTracking().SingleAsync()).Id.ShouldBe(alert.Id);
        clock.Advance(TimeSpan.FromDays(31));
        await SweepAsync();
        await SweepAsync();
        (await db.Alerts.AsNoTracking().SingleAsync()).Id.ShouldBe(alert.Id);
        var bus = (MockEventBus)f.Services.GetRequiredService<IEventBus>();
        bus.PublishedEvents.Count(e => e.EventName == "AlertRaised").ShouldBe(1);
    }

    [Test]
    public async Task C2748_alert_sweep_summarizes_more_than_three_recent_late_tails()
    {
        var clock = new FakeTimeProvider();
        await using var f = await SessionStateTestFixture.CreateAsync(clock: clock, configure: services =>
        {
            services.AddScoped<IAlertStore, AlertStore>();
            services.AddScoped<IAlertService, AlertService>();
            services.AddSingleton<IAlertRouter, NullAlertRouter>();
        });
        var now = clock.GetUtcNow().UtcDateTime;
        var ended = now.AddHours(-2);
        var oldId = Guid.NewGuid();
        var tails = new (Guid Id, int Sequence)[]
        {
            (Guid.NewGuid(), 10), (Guid.NewGuid(), 20), (Guid.NewGuid(), 30),
            (Guid.NewGuid(), 40), (Guid.NewGuid(), 50),
        };
        await using var db = f.Db();
        db.AgentSessions.Add(Stopped(oldId, now.AddDays(-10)));
        foreach (var tail in tails)
            db.AgentSessions.Add(Stopped(tail.Id, ended));
        db.TranscriptEntries.Add(Tail(oldId, 1, now.AddHours(-25)));
        foreach (var tail in tails)
            db.TranscriptEntries.Add(Tail(tail.Id, tail.Sequence, now));
        db.TranscriptEntries.Add(Tail(f.OtherId, 1, now)); // Still running.
        await db.SaveChangesAsync();

        async Task SweepAsync()
        {
            await using var scope = f.Services.CreateAsyncScope();
            await AlertDigestFlushHostedService.SweepAsync(scope.ServiceProvider, now.AddDays(-30), default);
        }

        await SweepAsync();
        var summary = await db.Alerts.AsNoTracking().SingleAsync(a => a.SessionId == null);
        var largest = string.Join(", ", tails.OrderByDescending(tail => tail.Sequence).Take(3).Select(tail => tail.Id));
        summary.Detail.ShouldBe(
            $"5 ended sessions received a transcript row more than one hour after they ended. Largest: {largest}.");
        summary.Title.ShouldBe("Transcripts grew after sessions ended");
        summary.Severity.ShouldBe(AlertSeverity.Warning);
        summary.Source.ShouldBe("late-transcript");
        foreach (var tail in tails)
            (await db.Alerts.AsNoTracking().AnyAsync(a => a.Id == tail.Id)).ShouldBeTrue();
        (await db.Alerts.AnyAsync(a => a.Id == oldId || a.SessionId == oldId)).ShouldBeFalse();

        var bus = (MockEventBus)f.Services.GetRequiredService<IEventBus>();
        var raised = bus.PublishedEvents.Where(e => e.EventName == "AlertRaised").ToList();
        raised.Count.ShouldBe(1);
        var payload = JsonSerializer.SerializeToElement(raised[0].Payload);
        payload.GetProperty("id").GetGuid().ShouldBe(summary.Id);
        payload.GetProperty("detail").GetString().ShouldBe(summary.Detail);

        await SweepAsync();
        raised = bus.PublishedEvents.Where(e => e.EventName == "AlertRaised").ToList();
        raised.Count.ShouldBe(1);
        (await db.Alerts.AsNoTracking().CountAsync(a => a.SessionId == null)).ShouldBe(1);
    }

    private static AgentSession Stopped(Guid id, DateTime ended) => new()
    {
        Id = id, Status = SessionStatus.Stopped, EndedAt = ended,
        CreatedAt = ended, StartedAt = ended, LastSeenAt = ended
    };

    private static TranscriptEntry Tail(Guid id, int sequence, DateTime createdAt) => new()
    {
        Id = Guid.NewGuid(), AgentSessionId = id, Sequence = sequence, Kind = TranscriptKinds.TurnTitle,
        Timestamp = createdAt.AddDays(-1), CreatedAt = createdAt
    };

    // CARD-1888 witnesses. Each snapshot is 1,200 distinct UUIDs (512 + 512 + 176 probe keys at base);
    // every 100th entry from index 50 is a UserPrompt. The counter is reset immediately before the
    // replay under test, so the cold persist of the snapshot is never counted.
    private static SessionRunnerTranscriptEvent[] C1888Snapshot(Guid sessionId) =>
        Enumerable.Range(0, 1200).Select(i => TranscriptEvent(sessionId, i + 1,
            i % 100 == 50 ? TranscriptKinds.UserPrompt : i % 2 == 0 ? TranscriptKinds.AssistantText : TranscriptKinds.ToolCall,
            $"c1888-{i}", $"entry {i}")).ToArray();

    private static SessionRunnerTranscriptEvent[] C1888Tail(Guid sessionId, long firstSequence, int count, string name) =>
        Enumerable.Range(0, count).Select(i => TranscriptEvent(sessionId, firstSequence + i,
            TranscriptKinds.AssistantText, $"c1888-{name}-{i}", $"{name} {i}")).ToArray();

    // Another writer (another server's retention, a manual delete) removes rows behind this
    // process's back. SessionRuntimeActions.TranscriptEntryId restricts, so the actions go first.
    private static async Task C1888DeleteAsync(PersistFixture f, Func<TranscriptEntry, bool> which)
    {
        await using var db = f.Db();
        await using var tx = await db.Database.BeginTransactionAsync();
        var ids = (await db.TranscriptEntries.Where(t => t.AgentSessionId == f.SessionId).ToListAsync())
            .Where(which).Select(t => t.Id).ToArray();
        ids.ShouldNotBeEmpty();
        await db.SessionRuntimeActions.Where(a => a.TranscriptEntryId != null && ids.Contains(a.TranscriptEntryId.Value)).ExecuteDeleteAsync();
        (await db.TranscriptEntries.Where(t => ids.Contains(t.Id)).ExecuteDeleteAsync()).ShouldBe(ids.Length);
        await tx.CommitAsync();
    }

    [Test]
    public async Task C1888_snapshot_replay_probes_only_the_new_tail()
    {
        var probes = new IdentityProbeCounter();
        await using var f = await PersistFixture.CreateAsync(probes);
        await f.Runtime.PersistTranscriptAsync(f.SessionId,
            [TranscriptEvent(f.SessionId, 1, TranscriptKinds.AssistantText, "c1888-prior", "prior")]);
        var snapshot = C1888Snapshot(f.SessionId);
        (await f.Runtime.PersistTranscriptAsync(f.SessionId, snapshot)).LastStoredSeq.ShouldBe(1201);
        var tail = C1888Tail(f.SessionId, 1201, 5, "tail");

        probes.Reset();
        var result = await f.Runtime.PersistTranscriptAsync(f.SessionId, [.. snapshot, .. tail]);
        Console.WriteLine($"C1888 W-1 replay: {probes.Keys} probed key(s) in {probes.Commands} command(s)");
        probes.Keys.ShouldBeLessThanOrEqualTo(5, "a snapshot replay must probe only its new tail");
        probes.Commands.ShouldBe(1, "the prefix check rides in the one prelude command");

        result.LastStoredSeq.ShouldBe(1206);
        var rows = await f.RowsAsync();
        rows.Count.ShouldBe(1 + 1200 + 5);
        rows.Select(r => r.Uuid).ShouldBe(new string?[] { "c1888-prior" }.Concat(snapshot.Concat(tail).Select(e => e.Uuid)));
        f.Logs.ShouldNotContain(l => l.Contains("Failed to persist"));
    }

    [Test]
    public async Task C1888_live_entry_between_snapshots_keeps_the_prefix_memo()
    {
        var probes = new IdentityProbeCounter();
        await using var f = await PersistFixture.CreateAsync(probes);
        var snapshot = C1888Snapshot(f.SessionId);
        (await f.Runtime.PersistTranscriptAsync(f.SessionId, snapshot)).LastStoredSeq.ShouldBe(1200);
        var live = C1888Tail(f.SessionId, 1201, 1, "live").Single();
        await f.Runtime.ObserveTranscriptAsync(live, default);
        (await f.RowsAsync()).Count.ShouldBe(1201);
        var tail = C1888Tail(f.SessionId, 1202, 4, "tail");

        probes.Reset();
        var result = await f.Runtime.PersistTranscriptAsync(f.SessionId, [.. snapshot, live, .. tail]);
        Console.WriteLine($"C1888 W-2 replay: {probes.Keys} probed key(s) in {probes.Commands} command(s)");
        probes.Keys.ShouldBeLessThanOrEqualTo(5, "a one-entry live batch must not replace the snapshot memo");
        probes.Commands.ShouldBe(1);

        result.LastStoredSeq.ShouldBe(1205);
        var rows = await f.RowsAsync();
        rows.Count.ShouldBe(1201 + 4);
        rows.Count(r => r.Uuid == live.Uuid).ShouldBe(1);
        f.Logs.ShouldNotContain(l => l.Contains("Failed to persist"));
    }

    [Test]
    public async Task C1888_rows_deleted_by_another_writer_are_reinserted_on_replay()
    {
        var probes = new IdentityProbeCounter();
        await using var f = await PersistFixture.CreateAsync(probes);
        var snapshot = C1888Snapshot(f.SessionId);
        (await f.Runtime.PersistTranscriptAsync(f.SessionId, snapshot)).LastStoredSeq.ShouldBe(1200);
        await C1888DeleteAsync(f, _ => true);
        (await f.RowsAsync()).ShouldBeEmpty();

        probes.Reset();
        await f.Runtime.PersistTranscriptAsync(f.SessionId, snapshot);
        Console.WriteLine($"C1888 W-3 replay: {probes.Keys} probed key(s) in {probes.Commands} command(s)");
        var rows = await f.RowsAsync();
        rows.Count.ShouldBe(1200, "a whole-session delete by another writer must drop the prefix memo");
        rows.Where(r => r.Kind == TranscriptKinds.UserPrompt).Select(r => r.Uuid).ShouldBe(
            snapshot.Where(e => e.Kind == TranscriptKinds.UserPrompt).Select(e => e.Uuid));
        f.Logs.ShouldNotContain(l => l.Contains("Failed to persist"));
    }

    [Test]
    public async Task C1888_duplicates_in_and_across_batches_stay_deduplicated()
    {
        await using var f = await PersistFixture.CreateAsync();
        var snapshot = C1888Snapshot(f.SessionId);
        (await f.Runtime.PersistTranscriptAsync(f.SessionId, snapshot)).LastStoredSeq.ShouldBe(1200);
        var newKind = snapshot[30] with { Sequence = 1204, Kind = TranscriptKinds.ToolResult, Text = "same uuid, new kind" };
        var storedSequence = TranscriptEvent(f.SessionId, 5, TranscriptKinds.ToolResult, "unused", "stored sequence") with { Uuid = null };
        var newSequence = TranscriptEvent(f.SessionId, 1300, TranscriptKinds.ToolResult, "unused", "new sequence") with { Uuid = null };
        var batch = snapshot.Concat(new[]
        {
            snapshot[10] with { Sequence = 1201, Text = "prefix repeat" },
            snapshot[20] with { Sequence = 1202, Text = "tail repeat one" },
            snapshot[20] with { Sequence = 1203, Text = "tail repeat two" },
            newKind, storedSequence, newSequence,
        }).ToArray();

        (await f.Runtime.PersistTranscriptAsync(f.SessionId, batch)).LastStoredSeq.ShouldBe(1300);
        var rows = await f.RowsAsync();
        rows.Count.ShouldBe(1202);
        var known = snapshot.Select(e => (e.Uuid, e.Kind)).ToHashSet();
        rows.Where(r => !known.Contains((r.Uuid, r.Kind))).Select(r => (r.Uuid, r.Kind, r.Sequence, r.Text)).ShouldBe(new[]
        {
            ((string?)"c1888-30", TranscriptKinds.ToolResult, 1204L, (string?)"same uuid, new kind"),
            ((string?)null, TranscriptKinds.ToolResult, 1300L, (string?)"new sequence"),
        });

        (await f.Runtime.PersistTranscriptAsync(f.SessionId, batch)).LastStoredSeq.ShouldBeNull("a replay adds nothing");
        (await f.RowsAsync()).Count.ShouldBe(1202);
        f.Logs.ShouldNotContain(l => l.Contains("Failed to persist"));
    }

    [Test]
    public async Task C1888_middle_user_prompt_deleted_by_another_writer_is_reinserted()
    {
        var probes = new IdentityProbeCounter();
        await using var f = await PersistFixture.CreateAsync(probes);
        var snapshot = C1888Snapshot(f.SessionId);
        (await f.Runtime.PersistTranscriptAsync(f.SessionId, snapshot)).LastStoredSeq.ShouldBe(1200);
        var prompt = snapshot[650];
        prompt.Kind.ShouldBe(TranscriptKinds.UserPrompt);
        await C1888DeleteAsync(f, t => t.Uuid == prompt.Uuid && t.Kind == prompt.Kind);
        var left = await f.RowsAsync();
        left.Count.ShouldBe(1199);
        left[0].Uuid.ShouldBe("c1888-0");
        left[^1].Uuid.ShouldBe("c1888-1199");

        probes.Reset();
        await f.Runtime.PersistTranscriptAsync(f.SessionId, snapshot);
        Console.WriteLine($"C1888 W-5 replay: {probes.Keys} probed key(s) in {probes.Commands} command(s)");
        var rows = await f.RowsAsync();
        rows.ShouldContain(r => r.Uuid == prompt.Uuid && r.Kind == TranscriptKinds.UserPrompt,
            "a middle UserPrompt deleted by another writer must be stored again: it is delivery evidence");
        rows.Count.ShouldBe(1200);
        probes.Probed.ShouldContain(prompt.Uuid!);
        f.Logs.ShouldNotContain(l => l.Contains("Failed to persist"));
    }

    [Test]
    public async Task C1888_top_row_deleted_and_refilled_at_its_sequence_is_reinserted()
    {
        await using var f = await PersistFixture.CreateAsync();
        var snapshot = C1888Snapshot(f.SessionId);
        (await f.Runtime.PersistTranscriptAsync(f.SessionId, snapshot)).LastStoredSeq.ShouldBe(1200);
        var top = snapshot[^1];
        await C1888DeleteAsync(f, t => t.Sequence == 1200);

        // The refill is a product insert by another server on the same database: this process's
        // cached snapshot is not reconciled, so only the stored-prefix check can see the change.
        var refill = C1888Tail(f.SessionId, 1200, 1, "refill").Single();
        await using (var other = f.NewServer())
        {
            var runtime = other.GetRequiredService<AgentSessionRuntime>();
            await runtime.ObserveTranscriptAsync(refill, default);
            await runtime.DisposeSessionAsync(f.SessionId);
        }
        var refilled = await f.RowsAsync();
        refilled.Count.ShouldBe(1200);
        refilled[^1].Sequence.ShouldBe(1200);
        refilled[^1].Uuid.ShouldBe(refill.Uuid);

        await f.Runtime.PersistTranscriptAsync(f.SessionId, [.. snapshot, refill]);
        var rows = await f.RowsAsync();
        rows.ShouldContain(r => r.Uuid == top.Uuid && r.Kind == top.Kind,
            "a top row deleted and refilled at its sequence must be stored again");
        rows.Count.ShouldBe(1201);
        f.Logs.ShouldNotContain(l => l.Contains("Failed to persist"));
    }

    private sealed class PersistFixture(
        ServiceProvider provider,
        string logPath,
        Guid sessionId,
        MockEventBus eventBus,
        List<string> logs,
        string connectionString,
        Func<ServiceProvider> newContainer) : IAsyncDisposable
    {
        public Guid SessionId { get; } = sessionId;
        public AgentSessionRuntime Runtime => provider.GetRequiredService<AgentSessionRuntime>();
        public SessionRuntimeActionCoordinator Actions => provider.GetRequiredService<SessionRuntimeActionCoordinator>();
        public MockEventBus EventBus { get; } = eventBus;
        public List<string> Logs { get; } = logs;

        public static async Task<PersistFixture> CreateAsync(
            IInterceptor? interceptor = null,
            ISessionRunnerClient? runner = null,
            Guid? sessionId = null,
            string? connectionString = null)
        {
            connectionString ??= TestDbFixture.ConnectionString;
            var sid = sessionId ?? Guid.NewGuid();
            await using (var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options))
            {
                db.AgentSessions.Add(new AgentSession
                {
                    Id = sid,
                    DefinitionName = "claude",
                    AgentKind = AgentKind.ClaudeCode,
                    Status = SessionStatus.Running,
                    Cwd = Path.GetTempPath(),
                    Cols = 120,
                    Rows = 30,
                    CreatedAt = DateTime.UtcNow,
                    StartedAt = DateTime.UtcNow,
                    LastSeenAt = DateTime.UtcNow,
                });
                await db.SaveChangesAsync();
            }

            var logs = new List<string>();
            var eventBus = new MockEventBus();
            var logPath = Path.Combine(Path.GetTempPath(), $"antiphon-c561-{Guid.NewGuid():N}");
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton<IEventBus>(eventBus);
            services.AddSingleton<ISessionRunnerClient>(runner ?? new StaticSessionRunnerClient(new SessionRunnerBufferDto(sid, "", 0)));
            services.AddSingleton(Options.Create(new AgentSessionSettings { SessionLogPath = logPath }));
            services.AddSingleton(Options.Create(new SessionStateSettings()));
            services.AddSingleton<SessionStateCommandMetrics>();
            services.AddSingleton<ISessionStateLoader, SessionStateLoader>();
            services.AddSingleton<SessionStateStore>();
            services.TryAddScoped<ISessionRuntimeActionStore, SessionRuntimeActionStore>();
            services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
            services.AddSingleton<SessionRuntimeActionCoordinator>();
            services.AddSingleton<AgentSessionRuntime>();
            services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
            services.AddSingleton<ILogger<AgentSessionRuntime>>(new ListLogger<AgentSessionRuntime>(logs));
            services.AddDbContext<AppDbContext>(o =>
            {
                o.UseNpgsql(connectionString, npgsql =>
                {
                    npgsql.MigrationsAssembly(AppDbContext.MigrationsAssembly);
                    npgsql.SetPostgresVersion(16, 0);
                });
                if (interceptor is not null)
                    o.AddInterceptors(interceptor);
            });
            return new PersistFixture(services.BuildServiceProvider(), logPath, sid, eventBus, logs,
                connectionString, () => services.BuildServiceProvider());
        }

        // CARD-1888: another server on the same database, with its own runtime and state store.
        public ServiceProvider NewServer() => newContainer();

        public AppDbContext Db() => new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options);
        public Task DrainAsync() => Actions.DrainPageAsync(SessionId, default);

        public async Task RestartAsync()
        {
            await Runtime.DisposeSessionAsync(SessionId);
            await provider.DisposeAsync();
            provider = newContainer();
        }

        public async Task DiscoverAndDrainAsync()
        {
            using var worker = new SessionRuntimeActionHostedService(Actions);
            await worker.StartAsync(default);
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (true)
                {
                    await using var db = Db();
                    if (!await db.SessionRuntimeActions.AnyAsync(a => a.AgentSessionId == SessionId, deadline.Token)) break;
                    await Task.Delay(20, deadline.Token);
                }
            }
            finally { await worker.StopAsync(default); }
        }

        public async Task<List<TranscriptEntry>> RowsAsync()
        {
            await using var db = Db();
            return await db.TranscriptEntries
                .Where(t => t.AgentSessionId == SessionId)
                .OrderBy(t => t.Sequence)
                .ToListAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await Runtime.DisposeSessionAsync(SessionId);
            await using var db = Db();
            await db.SessionRuntimeActions.Where(a => a.AgentSessionId == SessionId).ExecuteDeleteAsync();
            await db.TranscriptNullUuidIdentities.Where(i => i.AgentSessionId == SessionId).ExecuteDeleteAsync();
            await db.TranscriptEntries.Where(t => t.AgentSessionId == SessionId).ExecuteDeleteAsync();
            await db.AgentSessions.Where(s => s.Id == SessionId).ExecuteDeleteAsync();
            await provider.DisposeAsync();
            DeleteDirectoryBestEffort(logPath);
        }
    }

    private sealed class ListLogger<T>(List<string> sink) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (sink)
                sink.Add($"[{logLevel}] {formatter(state, exception)}");
        }
    }

    private sealed class SnapshotRunnerClient(SessionRunnerTranscriptDto transcript) : ISessionRunnerClient
    {
        public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>([]);
        public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerBufferDto(sessionId, string.Empty, 0));
        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(transcript.SessionId == sessionId
                ? transcript
                : new SessionRunnerTranscriptDto(sessionId, [], 0));
        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) => Task.CompletedTask;
        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => Task.CompletedTask;
        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) => Task.CompletedTask;
        public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();
        public async IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
            Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));
        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);
        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);
        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));
    }

    private sealed class SyntheticTransientDbException : DbException
    {
        public override bool IsTransient => true;
    }

    private sealed class RowFailure : SaveChangesInterceptor
    {
        public required string Uuid { get; init; }
        public bool TransientOnStub { get; init; }
        public bool FailOnceThenStub { get; init; }
        public bool Armed { get; set; } = true;
        public int Hits { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Armed)
                return ValueTask.FromResult(result);
            var tracked = eventData.Context!.ChangeTracker.Entries<TranscriptEntry>()
                .Where(e => e.State == EntityState.Added && e.Entity.Uuid == Uuid)
                .Select(e => e.Entity)
                .FirstOrDefault();
            if (tracked is null)
                return ValueTask.FromResult(result);
            Hits++;
            var isStub = (tracked.Text ?? "").StartsWith(AgentSessionRuntime.TranscriptStubPrefix, StringComparison.Ordinal);
            if (isStub && TransientOnStub)
                throw new DbUpdateException("transient stub", new SyntheticTransientDbException());
            if (isStub && FailOnceThenStub)
                return ValueTask.FromResult(result);
            throw new DbUpdateException("row failure", new PostgresException("internal error", "ERROR", "ERROR", "XX000"));
        }
    }

    private sealed class RacingCatchUp : SaveChangesInterceptor
    {
        public required string Uuid { get; init; }
        private readonly Dictionary<string, int> _sightings = new(StringComparer.Ordinal);
        private bool _inserted;

        public int SightingsOf(string uuid) => _sightings.GetValueOrDefault(uuid);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var tracked = eventData.Context!.ChangeTracker.Entries<TranscriptEntry>()
                .Where(e => e.State == EntityState.Added && e.Entity.Uuid == Uuid)
                .Select(e => e.Entity)
                .FirstOrDefault();
            if (tracked is null)
                return result;
            _sightings[Uuid] = _sightings.GetValueOrDefault(Uuid) + 1;
            if (_inserted)
                return result;
            _inserted = true;
            await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(),
                AgentSessionId = tracked.AgentSessionId,
                Sequence = tracked.Sequence,
                Kind = tracked.Kind,
                Uuid = tracked.Uuid,
                Text = "racing copy",
                CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync(cancellationToken);
            return result;
        }
    }

    private sealed class NonDatabaseFailure : SaveChangesInterceptor
    {
        private bool _thrown;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (_thrown)
                return ValueTask.FromResult(result);
            _thrown = true;
            throw new InvalidOperationException("synthetic persist failure");
        }
    }
}
