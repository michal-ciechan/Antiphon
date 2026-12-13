using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Dtos;

/// <summary>GitHub #238: an overlapping or clipped control at the head; <see cref="Introduced"/> when the base did not have it.</summary>
public sealed record ScreenFindingDto(string Kind, string Element, string? Other, bool Introduced, ScreenRectDto? Rect);

/// <summary>A rectangle in CSS pixels of the screenshot (findings) or as fractions of it (comments).</summary>
public sealed record ScreenRectDto(double X, double Y, double Width, double Height);

/// <summary>GitHub #238: one story at one viewport: before (base), after (head), their diff, and a link to the head story live.</summary>
public sealed record ScreenShotDto(
    Guid Id,
    string StoryId,
    string Title,
    string Name,
    string? File,
    string? Why,
    string Viewport,
    int Width,
    int Height,
    string? BeforeUrl,
    string? AfterUrl,
    string? DiffUrl,
    double DiffRatio,
    bool Changed,
    IReadOnlyList<ScreenFindingDto> Findings,
    string? StoryUrl,
    ScreenScoreDto? Score = null);

/// <summary>
/// GitHub #240: a scenario step's scores, 1 to 5 for simple and obvious, with the one-line reason and who scored (<c>agent</c> or
/// <c>rules</c>); on a pull request also the base's scores.
/// </summary>
public sealed record ScreenScoreDto(int? Simple, int? Obvious, string? Why, string? By, int? BaseSimple, int? BaseObvious);

/// <summary>GitHub #240: a story's <c>parameters.scenario</c>: the job (J1 to J9), the step, who it is for and what they want.</summary>
public sealed record ScenarioStepDto(string Job, string? JobTitle, int Step, string? StepTitle, string? Person, string? Goal);

/// <summary>GitHub #240: a person's own score for a step at one viewport, kept across regenerated books.</summary>
public sealed record ScenarioOverrideDto(int? Simple, int? Obvious, string? Note, string By, DateTime UpdatedAt);

/// <summary>GitHub #240: one step at one viewport in the scenario book.</summary>
public sealed record ScenarioShotDto(
    Guid Id,
    string Viewport,
    int Width,
    int Height,
    string? Url,
    ScreenScoreDto Score,
    ScenarioOverrideDto? Override,
    IReadOnlyList<ScreenFindingDto> Findings,
    string? StoryUrl);

public sealed record ScenarioStepViewDto(string StoryId, string Title, string Name, ScenarioStepDto Scenario, IReadOnlyList<ScenarioShotDto> Shots);

public sealed record ScenarioJobDto(string Job, string Title, IReadOnlyList<ScenarioStepViewDto> Steps);

/// <summary>
/// GitHub #240: <c>GET /api/scenarios?repo=</c>: the repo's newest done scenario book (every job's steps with their screenshots, scores and
/// people's overrides), and the newer book being made, if any.
/// </summary>
public sealed record ScenarioBookDto(string? Repo, IReadOnlyList<string> Repos, ScreensRunDto? Run, IReadOnlyList<ScenarioJobDto> Jobs, ScreensRunDto? Pending);

/// <summary>GitHub #240: a person's score for a step (1 to 5 each; null clears that one).</summary>
public sealed record ScenarioOverrideRequest(string Repo, string StoryId, string Viewport, int? Simple, int? Obvious, string? Note, ReviewHost? Host = null);

/// <summary>GitHub #240: make the repo's scenario book now, at its default branch head.</summary>
public sealed record StartScenarioBookRequest(string Repo, ReviewHost? Host = null);

/// <summary>GitHub #238: a screens run (queued, running, done, failed or skipped) with what it found.</summary>
public sealed record ScreensRunDto(
    Guid Id,
    string Repo,
    int PrNumber,
    string HeadSha,
    string BaseSha,
    string Status,
    string? Reason,
    string? Note,
    string? NoteBy,
    int Stories,
    int Changed,
    int Flagged,
    string? StorybookUrl,
    DateTime CreatedAt,
    DateTime? StartedAt,
    DateTime? FinishedAt,
    string? Log);

public sealed record ScreenCommentDto(
    Guid Id,
    Guid RunId,
    string StoryId,
    string Viewport,
    string Side,
    ScreenRectDto Rect,
    string Body,
    string Author,
    string State,
    string? SentTo,
    Guid? FixId,
    DateTime CreatedAt);

/// <summary>GitHub #238: <c>GET /api/screens?repo=&amp;pr=</c>: the PR's newest run, its screenshots and the comments on them.</summary>
public sealed record ScreensViewDto(
    string Repo,
    int PrNumber,
    ScreensRunDto? Run,
    IReadOnlyList<ScreenShotDto> Shots,
    IReadOnlyList<ScreenCommentDto> Comments,
    bool CanSendToAgent,
    string? CannotSendReason);

/// <summary>A comment pinned to a rectangle (fractions 0 to 1 of the image) on one screenshot of a run.</summary>
public sealed record AddScreenCommentRequest(
    string Repo,
    int PrNumber,
    Guid RunId,
    string StoryId,
    string Viewport,
    string? Side,
    ScreenRectDto Rect,
    string Body);

/// <summary>Queues a screens run for the PR's current head by hand (an author without write access, or a retry).</summary>
public sealed record StartScreensRunRequest(string Repo, int PrNumber, Antiphon.Server.Domain.Enums.ReviewHost? Host);

/// <summary>Sends the PR's open screen comments to the building agent (<c>agent</c>) or to the PR's author as a PR comment (<c>author</c>).</summary>
public sealed record SendScreenCommentsRequest(string Repo, int PrNumber, string To, string? Note);

public sealed record SendScreenCommentsResultDto(string To, int Comments, Guid? FixId, Guid? TaskId, string? CommentUrl, string Message);
