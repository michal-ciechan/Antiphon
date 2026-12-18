using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #346: <c>Review:Authors</c>, author resolution for pull requests a service account opened (design 11.5). Read per use, so a
/// database override applies at once. Lists left unset take their defaults; a set list replaces the default.
/// </summary>
public sealed class ReviewAuthorSettings
{
    public const string SectionName = "Review:Authors";

    /// <summary>
    /// The default <see cref="RequestedByPatterns"/>: the rest of a <c>Requested by:</c> or <c>On behalf of:</c> line. The person is read
    /// from the start of the first group: a known display name or login, else an <c>@login</c>.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultRequestedByPatterns =
    [
        @"(?i)(?:requested by|on behalf of)\s*:\s*([^\r\n]+)",
    ];

    /// <summary>
    /// The default <see cref="IgnoreIdentities"/>: AI tools' and the code host's own identities, which are never the person behind a
    /// change (globs over a login, an email or a name; <c>*</c> is any run of characters).
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultIgnoreIdentities =
    [
        "*[bot]", "noreply@anthropic.com", "claude", "claude code", "*+copilot@users.noreply.github.com", "copilot",
        "cursoragent@cursor.com", "cursor agent", "codex", "*@openai.com", "web-flow", "noreply@github.com", "github",
    ];

    /// <summary>Off: every pull request keeps the account that opened it as its author. On by default.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// The logins whose pull requests are resolved (globs). Unset: <c>Review:RunsList:ServiceAccounts</c>, so the accounts the
    /// <c>bot:</c> filter treats as service accounts (GitHub apps, <c>*[bot]</c>, by default).
    /// </summary>
    public List<string>? ServiceAccounts { get; set; }

    /// <summary>Regexes over the pull request body whose first group names the person who asked for the change.</summary>
    public List<string>? RequestedByPatterns { get; set; }

    /// <summary>Logins, emails and names that never resolve as the author (globs); unset: <see cref="DefaultIgnoreIdentities"/>.</summary>
    public List<string>? IgnoreIdentities { get; set; }

    /// <summary>
    /// The decision chain that chooses between people when the signals name more than one (<c>Review:Decisions:Chains</c>);
    /// unset: <c>decisions-default</c>. Blank: no model is asked, and the first signal in order decides.
    /// </summary>
    public string? Chain { get; set; }

    public IReadOnlyList<string> EffectiveRequestedByPatterns => RequestedByPatterns ?? DefaultRequestedByPatterns;

    public IReadOnlyList<string> EffectiveIgnoreIdentities => IgnoreIdentities ?? DefaultIgnoreIdentities;

    /// <summary>The chain to ask, or null for none.</summary>
    public string? EffectiveChain => Chain is null ? "decisions-default" : Chain.Trim() is { Length: > 0 } chain ? chain : null;
}

/// <summary>GitHub #346: a blank list entry or a pattern that does not compile (or has no group) stops startup and refuses an override.</summary>
public sealed class ReviewAuthorSettingsValidator : IValidateOptions<ReviewAuthorSettings>
{
    public ValidateOptionsResult Validate(string? name, ReviewAuthorSettings options)
    {
        var problems = new List<string>();
        Blank(options.ServiceAccounts, "ServiceAccounts");
        Blank(options.IgnoreIdentities, "IgnoreIdentities");
        for (var i = 0; i < (options.RequestedByPatterns?.Count ?? 0); i++)
        {
            var pattern = options.RequestedByPatterns![i];
            var key = $"{ReviewAuthorSettings.SectionName}:RequestedByPatterns:{i}";
            if (string.IsNullOrWhiteSpace(pattern))
            {
                problems.Add($"{key} is blank.");
                continue;
            }

            try
            {
                if (new Regex(pattern, RegexOptions.None, TimeSpan.FromSeconds(1)).GetGroupNumbers().Length < 2)
                    problems.Add($"{key} has no group: the first group is the person.");
            }
            catch (ArgumentException ex)
            {
                problems.Add($"{key} is not a valid regex: {ex.Message}");
            }
        }

        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);

        void Blank(List<string>? list, string field)
        {
            for (var i = 0; i < (list?.Count ?? 0); i++)
                if (string.IsNullOrWhiteSpace(list![i]))
                    problems.Add($"{ReviewAuthorSettings.SectionName}:{field}:{i} is blank; give a login, an email or a glob.");
        }
    }
}
