namespace Antiphon.Server.Domain.Enums;

/// <summary>
/// GitHub #185: what an event-triggered schedule (<see cref="ScheduleRepeat.Event"/>) waits for. Numbering is the contract:
/// append, never renumber. Each event carries a subject (the card, task, run, ask or pull request) and named fields that a
/// prompt can use as <c>{{card.title}}</c>, <c>{{task.result}}</c> and so on (<c>ScheduleTriggerCatalogue</c>).
/// </summary>
public enum ScheduleTriggerEvent
{
    /// <summary>A card's status changed. Subject: the card; filter: the new status.</summary>
    CardStatusChanged = 0,

    /// <summary>An agent task reached Succeeded, Failed or Canceled. Subject: the task.</summary>
    TaskFinished = 1,

    /// <summary>An agent task Failed. Subject: the task.</summary>
    TaskFailed = 2,

    /// <summary>A review run finished (Merged, Closed or Failed). Subject: the run.</summary>
    ReviewRunFinished = 3,

    /// <summary>A review run opened a gate. Subject: the run.</summary>
    ReviewGateOpened = 4,

    /// <summary>An ask (GitHub #183) was answered. Subject: the ask. Fires once #183 raises ask events.</summary>
    AskAnswered = 5,

    /// <summary>An ask (GitHub #183) expired unanswered. Subject: the ask. Fires once #183 raises ask events.</summary>
    AskExpired = 6,

    /// <summary>A pull request got a new push (the code host's synchronize event). Subject: <c>owner/repo#N</c> or <c>owner/repo</c>.</summary>
    PrPushed = 7,
}

/// <summary>GitHub #185: who made a schedule. Rows from before the column are <see cref="Unknown"/>.</summary>
public enum ScheduleCreatorKind
{
    Unknown = 0,

    /// <summary>A person, from the UI or the CLI without a task token.</summary>
    Person = 1,

    /// <summary>An orchestrator or delegate, with its task (or standing session) token.</summary>
    Task = 2,

    /// <summary>A BYOA key acting for its owner.</summary>
    ByoaKey = 3,
}

/// <summary>GitHub #185: what happens to a schedule when the task or key that made it finishes or is revoked.</summary>
public enum ScheduleCreatorEndPolicy
{
    /// <summary>The schedule is disabled, and the page says why (the default).</summary>
    Disable = 0,

    /// <summary>
    /// The schedule passes to whoever stands behind the creator: a task's parent task or the session it reports to, a key's
    /// owner. With nobody to pass it to, it is disabled.
    /// </summary>
    HandOver = 1,
}
