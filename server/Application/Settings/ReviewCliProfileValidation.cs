using Antiphon.Server.Application.Interfaces;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #120: startup refusal of a CLI profile that is unknown or cannot keep a reviewer read-only, in
/// <c>Review:Agents</c> (instance, group, repo and per-profile rows). Registered with <c>ValidateOnStart</c>, so the
/// server does not start with one; each problem names its configuration key.
/// </summary>
public sealed class ReviewAgentCliProfileValidator : IValidateOptions<ReviewAgentSettings>
{
    // GitHub #173: and every transport route names a known transport, and an api transport in use can call.
    public ValidateOptionsResult Validate(string? name, ReviewAgentSettings options) =>
        ReviewCliProfileValidation.Result([.. options.CliProfileProblems(), .. options.TransportProblems()]);
}

/// <summary>GitHub #120: the <c>claude-cli</c> decision providers' <c>CliProfile</c> (<c>Review:Decisions:Providers:&lt;id&gt;:CliProfile</c>).</summary>
public sealed class ReviewDecisionCliProfileValidator : IValidateOptions<ReviewDecisionSettings>
{
    public ValidateOptionsResult Validate(string? name, ReviewDecisionSettings options) =>
        ReviewCliProfileValidation.Result(options.Providers
            .Select(p => ReviewCliProfiles.Problem($"{ReviewDecisionSettings.SectionName}:Providers:{p.Key}:CliProfile", p.Value.CliProfile))
            .OfType<string>().ToList());
}

/// <summary>GitHub #120: the <c>claude-cli</c> completion providers' <c>CliProfile</c> (<c>Review:Completions:Providers:&lt;id&gt;:CliProfile</c>).</summary>
public sealed class ReviewCompletionCliProfileValidator : IValidateOptions<ReviewCompletionSettings>
{
    public ValidateOptionsResult Validate(string? name, ReviewCompletionSettings options) =>
        ReviewCliProfileValidation.Result(options.Providers
            .Select(p => ReviewCliProfiles.Problem($"{ReviewCompletionSettings.SectionName}:Providers:{p.Key}:CliProfile", p.Value.CliProfile))
            .OfType<string>().ToList());
}

public static class ReviewCliProfileValidation
{
    public static ValidateOptionsResult Result(IReadOnlyList<string> problems) =>
        problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
}
