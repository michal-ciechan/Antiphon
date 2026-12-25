using System.Globalization;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Screens;

/// <summary>
/// GitHub #240 (decision D14): scores a scenario step's screenshot 1 to 5 for <em>simple</em> (how little there is to take in for the
/// step's goal) and <em>obvious</em> (how clear the next action is), against one rubric: where do I look, what do I do, how many clicks.
/// The score chain gets the screenshot (when its dialect takes pictures), the step's person and goal, the page outline and the layout
/// problems; without a chain, or when it fails, a rule scores from the outline and the problems. A drop between a pull request's base and
/// head is a <c>score-drop</c> finding.
/// </summary>
public static class ScenarioScores
{
    public const string ByAgent = "agent";
    public const string ByRules = "rules";
    public const string ScoreDrop = "score-drop";

    /// <summary>The scorer's instructions: the rubric and the three-line answer.</summary>
    public const string Instructions =
        "You score one step of a user scenario in a web app from its screenshot. The person and what they are trying to do are given, with "
        + "an outline of the page (headings, actions, counts) and the layout problems a check found (overlapping or clipped controls, text "
        + "squeezed to one word per line, content covered by a sticky bar, a page wider than the screen).\n"
        + "Rubric, from the person's point of view, for this goal only:\n"
        + "- simple (1-5): where do I look? 5 = the one thing I need is all there is to read; 3 = I must scan past unrelated content; "
        + "1 = cluttered, broken or I cannot tell what the page is for.\n"
        + "- obvious (1-5): what do I do, in how many clicks? 5 = the next action is the most prominent control and takes one click; "
        + "3 = it is there but not prominent or takes a few clicks; 1 = I cannot see how to do it.\n"
        + "Each layout problem that touches what the person needs costs at least one point.\n"
        + "Answer with exactly three lines and nothing else:\nsimple: <1-5>\nobvious: <1-5>\nwhy: <one short sentence naming what helps or hurts>";

    /// <summary>The request for one screenshot: the step, the outline, the problems and the picture.</summary>
    public static CompletionRequest Request(ScenarioStepDto step, string? outline, IReadOnlyList<ScreenFindingDto> findings, byte[]? png,
        string correlationId)
    {
        var problems = findings.Where(f => f.Kind != ScoreDrop).Select(f => $"- {ScreensDescribe(f)}").ToList();
        var inputs = new List<CompletionInput>
        {
            new("step", $"Job {step.Job}{(step.JobTitle is { Length: > 0 } t ? $" ({t})" : "")}, step {step.Step}"
                + $"{(step.StepTitle is { Length: > 0 } s ? $": {s}" : "")}\nPerson: {step.Person ?? "a team member"}\nGoal: {step.Goal ?? "(not stated)"}",
                "The step"),
            new("outline", string.IsNullOrWhiteSpace(outline) ? "(no outline)" : outline.Trim(), "The page"),
            new("problems", problems.Count == 0 ? "none" : string.Join("\n", problems.Take(20)), "Layout problems"),
        };
        return new CompletionRequest(Instructions, inputs, "text")
        {
            CorrelationId = correlationId,
            TimeoutSeconds = 120,
            Images = png is { Length: > 0 } ? [new CompletionImage("image/png", png)] : [],
        };
    }

    /// <summary>The chain's answer as scores, or null when it does not say both in range.</summary>
    public static (int Simple, int Obvious, string Why)? Parse(string? answer)
    {
        if (string.IsNullOrWhiteSpace(answer))
            return null;
        var simple = Number(answer, "simple");
        var obvious = Number(answer, "obvious");
        if (simple is null || obvious is null)
            return null;
        var why = Regex.Match(answer, @"(?im)^\s*why\s*:\s*(.+)$") is { Success: true } m ? m.Groups[1].Value.Trim() : "";
        return (simple.Value, obvious.Value, Cap(why.Length == 0 ? "no reason given" : why, 300));
    }

    private static int? Number(string answer, string name) =>
        Regex.Match(answer, $@"(?im)^\s*\**{name}\**\s*:\s*\**\s*([1-5])\b") is { Success: true } m
            ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)
            : null;

    /// <summary>
    /// The rule's scores from the outline (<c>controls: N (M above the fold)</c>, <c>headings:</c>, <c>actions:</c>, <c>text: N characters</c>)
    /// and the layout problems. Simple loses a point past 20 controls above the fold (two past 35), one for more than 3000 characters and
    /// one per layout problem (at most two); obvious loses one with no heading, two with no action, one for more than 15 actions above
    /// the fold and one with any layout problem.
    /// </summary>
    public static (int Simple, int Obvious, string Why) Rules(string? outline, IReadOnlyList<ScreenFindingDto> findings)
    {
        var text = outline ?? "";
        var aboveFold = Regex.Match(text, @"controls:\s*\d+\s*\((\d+) above the fold\)") is { Success: true } c ? int.Parse(c.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
        var chars = Regex.Match(text, @"text:\s*(\d+) characters") is { Success: true } t ? int.Parse(t.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
        var headings = Items(text, "headings");
        var actions = Items(text, "actions");
        var problems = findings.Count(f => f.Kind != ScoreDrop);

        var simple = 5 - (aboveFold > 35 ? 2 : aboveFold > 20 ? 1 : 0) - (chars > 3000 ? 1 : 0) - Math.Min(2, problems);
        var obvious = 5 - (headings == 0 ? 1 : 0) - (actions == 0 ? 2 : 0) - (aboveFold > 15 && actions > 15 ? 1 : 0) - (problems > 0 ? 1 : 0);
        var why = $"rules: {aboveFold} controls above the fold, {headings} heading{(headings == 1 ? "" : "s")}, {actions} action{(actions == 1 ? "" : "s")}, "
            + $"{problems} layout problem{(problems == 1 ? "" : "s")}";
        return (Math.Clamp(simple, 1, 5), Math.Clamp(obvious, 1, 5), why);
    }

    private static int Items(string outline, string label) =>
        Regex.Match(outline, $@"(?im)^{label}:\s*(.*)$") is { Success: true } m
            ? m.Groups[1].Value.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Count(i => i is not "(none)")
            : 0;

    /// <summary>A drop on either score from the base to the head, as an introduced finding; null when neither dropped.</summary>
    public static ScreenFindingDto? Drop(int? baseSimple, int? baseObvious, int? simple, int? obvious)
    {
        var parts = new List<string>();
        if (baseSimple is { } bs && simple is { } s && s < bs)
            parts.Add($"simple {bs} -> {s}");
        if (baseObvious is { } bo && obvious is { } o && o < bo)
            parts.Add($"obvious {bo} -> {o}");
        return parts.Count == 0 ? null : new ScreenFindingDto(ScoreDrop, "scenario step", string.Join(", ", parts), true, null);
    }

    private static string ScreensDescribe(ScreenFindingDto f) => ScreensService.Describe(f);

    private static string Cap(string text, int max) => text.Length <= max ? text : text[..max];
}
