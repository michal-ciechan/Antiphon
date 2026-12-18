using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #344: <c>Review:Queue</c>, the review queue's per-person settings. Read per request, so a database override applies at once.
/// </summary>
public sealed class ReviewQueueSettings
{
    public const string SectionName = "Review:Queue";

    public const string Forever = "forever";
    public const string Push = "push";
    public const string Gate = "gate";

    public static readonly IReadOnlyList<string> Modes = [Forever, Push, Gate];

    /// <summary>
    /// When an ignored pull request comes back to the person who ignored it: <c>forever</c> (only Un-ignore), <c>push</c> (new commits),
    /// or <c>gate</c> (the default: a gate opening after the ignore). Under <c>push</c> and <c>gate</c>, the person being assigned the open
    /// gate, or named by its ask, brings it back too.
    /// </summary>
    public string? IgnoreUntil { get; set; }

    /// <summary>The <see cref="IgnoreUntil"/> in force: the set mode, else <see cref="Gate"/>.</summary>
    public string IgnoreMode => IgnoreUntil?.Trim() is { Length: > 0 } until ? until : Gate;
}

/// <summary>GitHub #344: a <c>Review:Queue:IgnoreUntil</c> that is not forever, push or gate stops startup (and refuses an override).</summary>
public sealed class ReviewQueueSettingsValidator : IValidateOptions<ReviewQueueSettings>
{
    public ValidateOptionsResult Validate(string? name, ReviewQueueSettings options) =>
        options.IgnoreUntil is { Length: > 0 } until && !ReviewQueueSettings.Modes.Contains(until.Trim())
            ? ValidateOptionsResult.Fail($"{ReviewQueueSettings.SectionName}:IgnoreUntil '{until}' is not {string.Join(", ", ReviewQueueSettings.Modes)}.")
            : ValidateOptionsResult.Success;
}
