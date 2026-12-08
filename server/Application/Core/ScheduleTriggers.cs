using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Core;

/// <summary>One trigger event as <c>GET /api/schedules/triggers</c> lists it: what it waits for, its subject and its fields.</summary>
public sealed record ScheduleTriggerInfo(
    ScheduleTriggerEvent Event,
    string Description,
    string Subject,
    string? Filter,
    IReadOnlyList<string> Fields,
    bool Live);

/// <summary>
/// GitHub #185: the event-trigger catalogue, the matcher and the prompt template. Pure: no I/O. A schedule with
/// <see cref="ScheduleRepeat.Event"/> matches an event of its <see cref="Schedule.TriggerEvent"/> whose subject is its
/// <see cref="Schedule.TriggerSubject"/> (any subject when null; for <see cref="ScheduleTriggerEvent.PrPushed"/> a bare
/// <c>owner/repo</c> matches every pull request of the repo) and whose fields pass its <see cref="Schedule.TriggerFilter"/>.
/// </summary>
public static class ScheduleTriggers
{
    public const int MaxFieldLength = 4000;

    private static readonly Regex Placeholder = new(@"\{\{\s*([A-Za-z0-9_.]+)\s*\}\}", RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IReadOnlyList<ScheduleTriggerInfo> Catalogue { get; } =
    [
        new(ScheduleTriggerEvent.CardStatusChanged, "A card's status changed.", "card (CARD-nnnn or id)", "the new status, e.g. Done",
            ["card.id", "card.identifier", "card.title", "card.status", "card.previousStatus", "card.boardId"], true),
        new(ScheduleTriggerEvent.TaskFinished, "An agent task finished: Succeeded, Failed or Canceled.", "task id", "the final status, e.g. Succeeded",
            ["task.id", "task.title", "task.role", "task.status", "task.result", "task.parentTaskId"], true),
        new(ScheduleTriggerEvent.TaskFailed, "An agent task failed.", "task id", null,
            ["task.id", "task.title", "task.role", "task.status", "task.result", "task.parentTaskId"], true),
        new(ScheduleTriggerEvent.ReviewRunFinished, "A review run finished: Merged, Closed or Failed.", "review run id", "the final status, e.g. Merged",
            ["run.id", "run.status", "run.stage", "run.pr"], true),
        new(ScheduleTriggerEvent.ReviewGateOpened, "A review run opened a gate.", "review run id", "gate.kind=<kind>",
            ["run.id", "gate.id", "gate.kind", "gate.node"], true),
        new(ScheduleTriggerEvent.AskAnswered, "An ask was answered (GitHub #183).", "ask id", "ask.kind=<kind>",
            ["ask.id", "ask.kind", "ask.question", "ask.subject", "ask.link", "ask.answer", "ask.answeredBy"], true),
        new(ScheduleTriggerEvent.AskExpired, "An ask expired unanswered (GitHub #183).", "ask id", "ask.kind=<kind>",
            ["ask.id", "ask.kind", "ask.question", "ask.subject", "ask.link"], true),
        new(ScheduleTriggerEvent.PrPushed, "A pull request got a new push.", "owner/repo#N, or owner/repo for any PR", null,
            ["pr.repo", "pr.number", "pr.head"], true),
    ];

    /// <summary>Whether <paramref name="schedule"/> waits for <paramref name="evt"/>.</summary>
    public static bool Matches(Schedule schedule, ScheduleEvent evt)
    {
        if (schedule.Repeat != ScheduleRepeat.Event || schedule.TriggerEvent != evt.Kind)
            return false;
        if (!SubjectMatches(schedule.TriggerEvent.Value, schedule.TriggerSubject, evt.Subject))
            return false;
        return FilterMatches(schedule.TriggerEvent.Value, schedule.TriggerFilter, evt.Fields);
    }

    private static bool SubjectMatches(ScheduleTriggerEvent kind, string? wanted, string subject)
    {
        if (string.IsNullOrWhiteSpace(wanted))
            return true;
        wanted = wanted.Trim();
        if (string.Equals(wanted, subject, StringComparison.OrdinalIgnoreCase))
            return true;
        return kind == ScheduleTriggerEvent.PrPushed && !wanted.Contains('#')
            && subject.StartsWith(wanted + "#", StringComparison.OrdinalIgnoreCase);
    }

    private static bool FilterMatches(ScheduleTriggerEvent kind, string? filter, IReadOnlyDictionary<string, string?> fields)
    {
        if (string.IsNullOrWhiteSpace(filter))
            return true;
        filter = filter.Trim();
        string field;
        string value;
        var equals = filter.IndexOf('=');
        if (equals > 0)
        {
            field = filter[..equals].Trim();
            value = filter[(equals + 1)..].Trim();
        }
        else
        {
            field = kind switch
            {
                ScheduleTriggerEvent.CardStatusChanged => "card.status",
                ScheduleTriggerEvent.TaskFinished or ScheduleTriggerEvent.TaskFailed => "task.status",
                ScheduleTriggerEvent.ReviewRunFinished => "run.status",
                ScheduleTriggerEvent.ReviewGateOpened => "gate.kind",
                ScheduleTriggerEvent.AskAnswered or ScheduleTriggerEvent.AskExpired => "ask.kind",
                _ => "",
            };
            value = filter;
        }

        return field.Length > 0 && fields.TryGetValue(field, out var actual)
            && string.Equals(actual?.Trim(), value, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The prompt with every <c>{{field}}</c> of the event filled in. A placeholder the event does not carry is left as it is,
    /// so the reader sees what was missing; with no event (a time fire or fire-now) the text is unchanged.
    /// </summary>
    public static string Render(string text, IReadOnlyDictionary<string, string?>? fields)
    {
        if (fields is null || fields.Count == 0 || string.IsNullOrEmpty(text))
            return text;
        return Placeholder.Replace(text, m =>
            fields.TryGetValue(m.Groups[1].Value, out var value) ? value ?? "" : m.Value);
    }

    /// <summary>The armed event as stored on the row and the fire: its kind, subject, time and fields.</summary>
    public static string Serialize(ScheduleEvent evt)
    {
        var fields = new Dictionary<string, string?>(evt.Fields, StringComparer.Ordinal)
        {
            ["event.kind"] = evt.Kind.ToString(),
            ["event.subject"] = evt.Subject,
            ["event.at"] = evt.OccurredAt.ToString("o"),
        };
        foreach (var key in fields.Keys.ToList())
        {
            if (fields[key] is { Length: > MaxFieldLength } text)
                fields[key] = text[..MaxFieldLength] + "...";
        }

        return JsonSerializer.Serialize(fields, Json);
    }

    /// <summary>The fields of a stored event; null when there is none or it does not parse.</summary>
    public static IReadOnlyDictionary<string, string?>? Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string?>>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>How the page and the CLI describe an event schedule: "on TaskFinished of 3f2a... (Succeeded), once".</summary>
    public static string Describe(Schedule schedule)
    {
        var kind = schedule.TriggerEvent?.ToString() ?? "event";
        var subject = string.IsNullOrWhiteSpace(schedule.TriggerSubject) ? "any subject" : schedule.TriggerSubject;
        var filter = string.IsNullOrWhiteSpace(schedule.TriggerFilter) ? "" : $" ({schedule.TriggerFilter})";
        return $"on {kind} of {subject}{filter}{(schedule.TriggerOnce ? ", once" : "")}";
    }
}
