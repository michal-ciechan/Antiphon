using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #185: one event an event-triggered schedule can wait for. <paramref name="Subject"/> is the card, task, run or ask
/// id (a guid as "D" text) or <c>owner/repo#N</c> for a pull request; <paramref name="Fields"/> are what a prompt template
/// reads as <c>{{name}}</c> (for example <c>card.title</c>, <c>task.result</c>).
/// </summary>
public sealed record ScheduleEvent(
    ScheduleTriggerEvent Kind,
    string Subject,
    IReadOnlyDictionary<string, string?> Fields,
    DateTime OccurredAt);

/// <summary>
/// GitHub #185: where event sources hand events to the schedule engine. Raising never blocks and never throws: the sweep
/// drains the events on its next tick and arms the schedules that match. A raise is in memory, so an event raised just
/// before a crash is lost, as an in-flight fire is.
/// </summary>
public interface IScheduleEventSink
{
    void Raise(ScheduleEvent evt);
}
