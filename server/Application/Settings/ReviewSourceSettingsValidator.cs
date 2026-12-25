using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #119: startup refusal of a <c>Review:Sources</c> entry with an unknown mode (only <c>checks</c>,
/// <c>instructions</c> and <c>watch</c> are read; any other value used to be ignored silently), a watch source without
/// its pin and ref, a repeated source name, and a <c>Review:RepoReviewerInstructions</c> entry without a path or repos.
/// Registered with <c>ValidateOnStart</c>; each problem names its configuration key.
/// </summary>
public sealed class ReviewSourceSettingsValidator : IValidateOptions<ReviewSettings>
{
    public ValidateOptionsResult Validate(string? name, ReviewSettings options) =>
        options.SourceProblems() is { Count: > 0 } problems ? ValidateOptionsResult.Fail(problems) : ValidateOptionsResult.Success;
}
