using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// GitHub #238 (team home phase 4, D7): one screens run for a PR head. The repo's <c>.antiphon/screens.yaml</c> names the command
/// that builds Storybook at the base and the head, screenshots the stories the change affects (desktop and a phone width), diffs them
/// and checks the head for overlapping or clipped controls. The run's files (screenshots, diffs, the head Storybook build) live under
/// <see cref="ArtifactsPath"/>. Advisory: nothing waits on a run, whatever its outcome.
/// </summary>
public sealed class ScreensRun
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Done = "done";
    public const string Failed = "failed";

    /// <summary>Nothing to capture: no <c>.antiphon/screens.yaml</c>, no change under its folder, or the UI stage skipped.</summary>
    public const string Skipped = "skipped";

    public Guid Id { get; set; }
    public ReviewHost Host { get; set; } = ReviewHost.GitHub;
    public string Repo { get; set; } = "";
    public int PrNumber { get; set; }
    public string HeadSha { get; set; } = "";
    public string BaseSha { get; set; } = "";
    public string HeadRef { get; set; } = "";
    public string Status { get; set; } = Queued;

    /// <summary>Why it was skipped or failed, or a one-line summary once done.</summary>
    public string? Reason { get; set; }

    /// <summary>The agent's (or the rule's) visual check: what changed and any control it found overlapping or clipped.</summary>
    public string? Note { get; set; }

    /// <summary><c>agent</c> or <c>rules</c>.</summary>
    public string? NoteBy { get; set; }

    public int Stories { get; set; }

    /// <summary>Screenshots whose pixels differ from the base (a new story counts as changed).</summary>
    public int Changed { get; set; }

    /// <summary>Overlapping or clipped controls the head introduced.</summary>
    public int Flagged { get; set; }

    /// <summary>The run's folder (absolute), holding <c>manifest.json</c>, the screenshots and the head Storybook build.</summary>
    public string? ArtifactsPath { get; set; }

    /// <summary>The head Storybook build, relative to <see cref="ArtifactsPath"/>; null when it was not kept.</summary>
    public string? StorybookPath { get; set; }

    /// <summary>The last lines of the command's output when it failed.</summary>
    public string? Log { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
}

/// <summary>GitHub #238: one story at one viewport in a <see cref="ScreensRun"/>: before (base), after (head) and their diff.</summary>
public sealed class ScreenShot
{
    public Guid Id { get; set; }
    public Guid RunId { get; set; }
    public string StoryId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>The story file, relative to the repo root.</summary>
    public string? File { get; set; }

    /// <summary>Why it is affected: "changed story file" or "imports client/src/x.tsx".</summary>
    public string? Why { get; set; }

    /// <summary><c>desktop</c>, <c>phone</c> or a name from screens.yaml.</summary>
    public string Viewport { get; set; } = "";

    public int Width { get; set; }
    public int Height { get; set; }

    /// <summary>The base screenshot, relative to the run folder; null for a story the base did not have.</summary>
    public string? Before { get; set; }

    /// <summary>The head screenshot; null for a story the head removed.</summary>
    public string? After { get; set; }

    public string? Diff { get; set; }

    /// <summary>The share of pixels that differ (0 to 1).</summary>
    public double DiffRatio { get; set; }

    public bool IsChanged { get; set; }

    /// <summary>The head's overlapping or clipped controls as JSON (<c>ScreenFindingDto</c>), each marked whether the head introduced it.</summary>
    public string? FindingsJson { get; set; }

    /// <summary>
    /// GitHub #240: the scenario step this story shows, as JSON (<c>ScenarioStepDto</c>: job, step, person, goal), read from the story's
    /// <c>parameters.scenario</c>; null for a story that is not a scenario step.
    /// </summary>
    public string? ScenarioJson { get; set; }

    /// <summary>GitHub #240: how simple the head screenshot is for the step's goal, 1 to 5 (null: not scored).</summary>
    public int? Simple { get; set; }

    /// <summary>GitHub #240: how obvious the next action is, 1 to 5.</summary>
    public int? Obvious { get; set; }

    /// <summary>GitHub #240: the one-line reason for the scores.</summary>
    public string? ScoreWhy { get; set; }

    /// <summary>GitHub #240: who scored: <c>agent</c> (the score chain) or <c>rules</c> (the measurements).</summary>
    public string? ScoredBy { get; set; }

    /// <summary>GitHub #240: on a pull request, the base screenshot's scores, to flag a drop.</summary>
    public int? BaseSimple { get; set; }

    public int? BaseObvious { get; set; }
}

/// <summary>
/// GitHub #240: a person's own score for a scenario step at one viewport. It is kept across regenerated scenario books (keyed by the
/// story and viewport, not the run) and shown in place of the agent's score.
/// </summary>
public sealed class ScenarioScoreOverride
{
    public Guid Id { get; set; }
    public ReviewHost Host { get; set; } = ReviewHost.GitHub;
    public string Repo { get; set; } = "";
    public string StoryId { get; set; } = "";
    public string Viewport { get; set; } = "";
    public int? Simple { get; set; }
    public int? Obvious { get; set; }
    public string? Note { get; set; }
    public string By { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// GitHub #238: a comment pinned to a rectangle on a screenshot (coordinates are fractions of the image, 0 to 1), sent like a line
/// comment to the building agent (a fix on the PR branch) or to the PR's author (a PR comment).
/// </summary>
public sealed class ScreenComment
{
    public const string Open = "open";
    public const string Sent = "sent";
    public const string ToAgent = "agent";
    public const string ToAuthor = "author";

    public Guid Id { get; set; }
    public string Repo { get; set; } = "";
    public int PrNumber { get; set; }
    public Guid RunId { get; set; }
    public string StoryId { get; set; } = "";
    public string Viewport { get; set; } = "";

    /// <summary><c>after</c> (the head), <c>before</c> or <c>diff</c>.</summary>
    public string Side { get; set; } = "after";

    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public string Body { get; set; } = "";
    public string Author { get; set; } = "";
    public string State { get; set; } = Open;

    /// <summary><c>agent</c> or <c>author</c> once sent.</summary>
    public string? SentTo { get; set; }

    /// <summary>The fix (GitHub #236 <c>ChangeFix</c>) the comment went out in, when sent to the agent.</summary>
    public Guid? FixId { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
