using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #116: startup refusal of a negative <c>Review:RunsList:FailedActiveDays</c>. Registered with <c>ValidateOnStart</c>
/// (the <see cref="ReviewSettings"/> options are); each problem names its configuration key.
/// </summary>
public sealed class ReviewRunsListSettingsValidator : IValidateOptions<ReviewSettings>
{
    public ValidateOptionsResult Validate(string? name, ReviewSettings options) =>
        options.RunsList.Problems() is { Count: > 0 } problems ? ValidateOptionsResult.Fail(problems) : ValidateOptionsResult.Success;
}
