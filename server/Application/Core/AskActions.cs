using System.Text;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Core;

/// <summary>GitHub #183: the ask kinds (each names its actions catalogue and the handler that applies an answer).</summary>
public static class AskKinds
{
    public const string ReviewGate = "review-gate";
    public const string CardQuestion = "card-question";
    public const string AgentQuestion = "agent-question";

    /// <summary>GitHub #183 phase 3: a posted review finding sent to the pull request's author.</summary>
    public const string ReviewFinding = "review-finding";
}

/// <summary>The subject kinds of asks.</summary>
public static class AskSubjectKinds
{
    /// <summary>A review gate's ask; its subject id is the gate id ("D" form). GitHub #226 reads it back.</summary>
    public const string ReviewGate = "review-gate";
}

/// <summary>One question of a card-question ask: its id, title and options (key and text); no options means a text answer.</summary>
public sealed record AskQuestionOption(string Key, string Text);

public sealed record AskQuestion(string Id, string Title, IReadOnlyList<AskQuestionOption> Options);

/// <summary>What a typed command or a pressed button means (<see cref="AskActions.Parse"/>).</summary>
public abstract record AskCommand
{
    public sealed record Help : AskCommand;

    /// <summary><c>/explain</c>, optionally with what to explain.</summary>
    public sealed record Explain(string? Text) : AskCommand;

    /// <summary>Free text: a prompt for the subject's agent.</summary>
    public sealed record Prompt(string Text) : AskCommand;

    public sealed record Defer(TimeSpan For) : AskCommand;

    /// <summary>One of the ask's answering actions, with the reason or text given.</summary>
    public sealed record Act(AskActionDto Action, string? Reason) : AskCommand;

    /// <summary>Not understood; <see cref="Message"/> says why and what would be.</summary>
    public sealed record Unknown(string Message) : AskCommand;
}

/// <summary>
/// GitHub #183 (design 2): the actions catalogue per ask kind, and the parser every channel shares. Commands are parsed by
/// Antiphon, never by gateways, so the inbox, the CLI and (phase 2) chat behave the same. Pure: no I/O.
/// </summary>
public static class AskActions
{
    public const int MaxDeferDays = 30;

    private static readonly Regex Duration = new(@"^(?<n>\d{1,4})\s*(?<u>m|min|mins|minutes?|h|hr|hrs|hours?|d|days?|w|weeks?)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static AskActionDto Explain { get; } = new("explain", "Explain", "/explain", Answers: false,
        Description: "An agent with the subject's context explains, in this thread.");

    public static AskActionDto Defer { get; } = new("defer", "Defer", "/defer <time>", NeedsReason: true, Answers: false,
        Description: "Snooze it: it comes back with a reminder (30m, 2h, 1d).");

    public static AskActionDto Help { get; } = new("help", "Help", "/help", Answers: false, Description: "List this ask's actions.");

    /// <summary>
    /// A review human gate (#90 gate kinds): accept approves and the run continues; reject closes the review with the reason. A merge
    /// gate's accept merges, so it asks for a confirmation and is UI-only for chat (provisional decision, pending the grill).
    /// </summary>
    public static IReadOnlyList<AskActionDto> ReviewGate(ReviewGateKind kind) =>
    [
        new("accept", kind == ReviewGateKind.MergeGate ? "Accept and merge" : "Accept", "/accept", "primary",
            Confirm: kind == ReviewGateKind.MergeGate, UiOnly: kind == ReviewGateKind.MergeGate,
            Description: kind == ReviewGateKind.MergeGate ? "Confirm the merge." : "Approve the gate; the run continues."),
        new("reject", "Reject", "/reject <reason>", "danger", NeedsReason: true, Description: "Close the review, with the reason."),
        Explain,
        Defer,
        Help,
    ];

    /// <summary>
    /// GitHub #183 phase 3: a posted finding sent to the PR author. Each answer is a finding response (as on the PR thread): fixed
    /// marks it fixed (a round verifies it), won't fix and dispute record a dispute with the reason, which a reviewer settles.
    /// </summary>
    public static IReadOnlyList<AskActionDto> ReviewFinding() =>
    [
        new("fixed", "Fixed", "/fixed", "primary", Description: "Mark the finding fixed; the next round verifies it."),
        new("wontfix", "Won't fix", "/wontfix <reason>", NeedsReason: true, Description: "Say why it will not be fixed; a reviewer decides."),
        new("dispute", "Dispute", "/dispute <reason>", "danger", NeedsReason: true, Description: "Say why the finding is wrong."),
        // GitHub #236: start an agent on it; the agent pushes to the PR branch and the next round verifies the fix.
        new("fix", "Send agent to fix", "/fix [note]", Description: "Start an agent on this finding: it pushes the fix to the pull request's branch and the next round verifies it."),
        Explain,
        Help,
    ];

    /// <summary>
    /// A round of card questions (#182): one action per option. With one question the options are <c>/a</c>, <c>/b</c>, ...;
    /// with several, <c>/answer &lt;question&gt; &lt;option&gt;</c>. A question without options takes a text answer.
    /// </summary>
    public static IReadOnlyList<AskActionDto> CardQuestions(IReadOnlyList<AskQuestion> questions)
    {
        var actions = new List<AskActionDto>();
        var single = questions.Count == 1;
        foreach (var q in questions)
        {
            if (q.Options.Count == 0)
            {
                actions.Add(new($"{q.Id}:text", single ? "Answer" : $"{q.Id}: answer", $"/answer {q.Id} <text>", NeedsReason: true,
                    Description: q.Title));
                continue;
            }

            foreach (var option in q.Options)
            {
                var label = $"{option.Key}: {option.Text}";
                actions.Add(new($"{q.Id}:{option.Key}", single ? label : $"{q.Id} {label}",
                    single ? "/" + option.Key.ToLowerInvariant() : $"/answer {q.Id} {option.Key}", Description: q.Title));
            }
        }

        actions.Add(Explain);
        actions.Add(Defer);
        actions.Add(Help);
        return actions;
    }

    /// <summary>An agent's question: one action per option (<c>/&lt;id&gt;</c>); with none, a free-text answer (<c>/answer</c>).</summary>
    public static IReadOnlyList<AskActionDto> AgentQuestion(IReadOnlyList<CreateAskOption>? options)
    {
        var actions = new List<AskActionDto>();
        if (options is { Count: > 0 })
        {
            foreach (var option in options)
                actions.Add(new(Slug(option.Id), option.Label, "/" + Slug(option.Id)));
        }
        else
        {
            actions.Add(new("answer", "Answer", "/answer <text>", "primary", NeedsReason: true));
        }

        actions.Add(Explain);
        actions.Add(Defer);
        actions.Add(Help);
        return actions;
    }

    /// <summary>
    /// What <paramref name="text"/> (as typed) or <paramref name="actionId"/> (a button, with <paramref name="reason"/>) means
    /// against the ask's <paramref name="actions"/>. Text not starting with <c>/</c> is a prompt.
    /// </summary>
    public static AskCommand Parse(string? text, string? actionId, string? reason, IReadOnlyList<AskActionDto> actions)
    {
        if (!string.IsNullOrWhiteSpace(actionId))
        {
            var id = actionId.Trim();
            if (id.Equals(Help.Id, StringComparison.OrdinalIgnoreCase))
                return new AskCommand.Help();
            if (id.Equals(Explain.Id, StringComparison.OrdinalIgnoreCase))
                return new AskCommand.Explain(Clean(reason));
            if (id.Equals(Defer.Id, StringComparison.OrdinalIgnoreCase))
                return DeferOf(reason);
            var action = actions.FirstOrDefault(a => a.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            return action is null ? new AskCommand.Unknown($"This ask has no action '{id}'. {HelpText(actions)}") : WithReason(action, Clean(reason));
        }

        var typed = text?.Trim() ?? "";
        if (typed.Length == 0)
            return new AskCommand.Unknown("Say what to do: " + HelpText(actions));
        if (!typed.StartsWith('/'))
            return new AskCommand.Prompt(typed);

        var space = typed.IndexOfAny([' ', '\t', '\n']);
        var name = (space < 0 ? typed[1..] : typed[1..space]).ToLowerInvariant();
        var rest = space < 0 ? null : Clean(typed[(space + 1)..]);
        switch (name)
        {
            case "help":
                return new AskCommand.Help();
            case "explain":
                return new AskCommand.Explain(rest);
            case "defer":
                return DeferOf(rest);
            case "answer" when actions.Any(a => a.Command.StartsWith("/answer ", StringComparison.Ordinal) && a.Id.Contains(':')):
                return AnswerOf(rest, actions);
        }

        var match = actions.FirstOrDefault(a => a.Answers && CommandName(a.Command).Equals(name, StringComparison.OrdinalIgnoreCase));
        return match is null
            ? new AskCommand.Unknown($"Unknown command /{name}. {HelpText(actions)}")
            : WithReason(match, rest);
    }

    /// <summary>The <c>/help</c> reply: every action with its command form, and that free text goes to an agent.</summary>
    public static string HelpText(IReadOnlyList<AskActionDto> actions, bool allowsPrompt = true)
    {
        var text = new StringBuilder("Actions: ");
        text.Append(string.Join("; ", actions.Select(a => a.Description is null ? a.Command : $"{a.Command} ({a.Description})")));
        text.Append(allowsPrompt ? ". Anything else you type goes to an agent, and the answer comes back here." : ".");
        return text.ToString();
    }

    /// <summary><c>30m</c>, <c>2h</c>, <c>1d</c>, <c>1w</c> (up to <see cref="MaxDeferDays"/> days); false otherwise.</summary>
    public static bool TryParseDuration(string? text, out TimeSpan duration)
    {
        duration = TimeSpan.Zero;
        var m = Duration.Match(text?.Trim() ?? "");
        if (!m.Success || !int.TryParse(m.Groups["n"].Value, out var n) || n <= 0)
            return false;
        duration = char.ToLowerInvariant(m.Groups["u"].Value[0]) switch
        {
            'm' => TimeSpan.FromMinutes(n),
            'h' => TimeSpan.FromHours(n),
            'd' => TimeSpan.FromDays(n),
            _ => TimeSpan.FromDays(7 * n),
        };
        return duration <= TimeSpan.FromDays(MaxDeferDays);
    }

    private static AskCommand DeferOf(string? rest) =>
        TryParseDuration(rest, out var span)
            ? new AskCommand.Defer(span)
            : new AskCommand.Unknown($"/defer needs a time, for example /defer 30m, /defer 2h or /defer 1d (at most {MaxDeferDays} days).");

    private static AskCommand AnswerOf(string? rest, IReadOnlyList<AskActionDto> actions)
    {
        var parts = (rest ?? "").Split([' ', '\t', '\n'], 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return new AskCommand.Unknown("/answer needs the question and the option: " + HelpText(actions));
        var question = parts[0];
        var after = parts.Length > 1 ? Clean(parts[1]) : null;
        if (after is not null)
        {
            var optionWords = after.Split([' ', '\t', '\n'], 2, StringSplitOptions.RemoveEmptyEntries);
            var option = actions.FirstOrDefault(a => a.Id.Equals($"{question}:{optionWords[0]}", StringComparison.OrdinalIgnoreCase));
            if (option is not null && !option.Id.EndsWith(":text", StringComparison.Ordinal))
                return new AskCommand.Act(option, optionWords.Length > 1 ? Clean(optionWords[1]) : null);
        }

        var textAction = actions.FirstOrDefault(a => a.Id.Equals($"{question}:text", StringComparison.OrdinalIgnoreCase));
        if (textAction is not null)
            return WithReason(textAction, after);
        return actions.Any(a => a.Id.StartsWith(question + ":", StringComparison.OrdinalIgnoreCase))
            ? new AskCommand.Unknown($"{question} has no option '{after}'. {HelpText(actions)}")
            : new AskCommand.Unknown($"This ask has no question '{question}'. {HelpText(actions)}");
    }

    private static AskCommand WithReason(AskActionDto action, string? reason) =>
        action.NeedsReason && reason is null
            ? new AskCommand.Unknown($"{CommandName(action.Command) switch { "" => action.Id, var c => "/" + c }} needs a reason: {action.Command}")
            : new AskCommand.Act(action, reason);

    private static string CommandName(string command)
    {
        var trimmed = command.TrimStart('/');
        var space = trimmed.IndexOf(' ');
        return space < 0 ? trimmed : trimmed[..space];
    }

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static string Slug(string id)
    {
        var slug = new string(id.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        return slug.Length == 0 ? "option" : slug;
    }
}
