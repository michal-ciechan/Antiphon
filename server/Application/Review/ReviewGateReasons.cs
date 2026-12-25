using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Review.Checks;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #227: one reason a person is needed, as data next to its text. A check reason carries the check's id, title and
/// severity, so every surface (the node output, the gate panel, the queue, the run header, the runs list, the gate events) can
/// link the id and show the title without parsing the text back.
/// </summary>
/// <param name="Kind"><see cref="ReviewGateReasons.CheckRequiresHuman"/>, <see cref="ReviewGateReasons.CheckUnverified"/> or <see cref="ReviewGateReasons.Text"/>.</param>
/// <param name="Kind">
/// <see cref="ReviewGateReasons.CheckRequiresHuman"/>, <see cref="ReviewGateReasons.CheckUnverified"/>, <see cref="ReviewGateReasons.Text"/>
/// or (GitHub #228) <see cref="ReviewGateReasons.DisputedFinding"/>.
/// </param>
/// <param name="Text">The reason as it has always read (for example <c>check SOME_CHECK requires a human</c>).</param>
/// <param name="FindingKey">GitHub #228: the disputed finding a <see cref="ReviewGateReasons.DisputedFinding"/> reason is about (<c>F1</c>).</param>
/// <param name="Settled">
/// GitHub #336: how a listed disputed finding was settled, once it was: the status it left <c>Disputed</c> for (<c>dismissed</c>,
/// <c>accepted</c>, <c>fixed</c>, <c>open</c>, ...; <c>removed</c> for a finding the run no longer has), or the decision taken on it on
/// this gate (<see cref="ReviewDisputes.Upheld"/>, <see cref="ReviewDisputes.Kept"/>, <see cref="ReviewDisputes.Closed"/>). Null while it
/// waits for a decision.
/// </param>
/// <param name="SettledBy">GitHub #336: who settled it (a login; Antiphon's bot login for the fix check or a policy), when known.</param>
/// <param name="SettledAt">GitHub #336: when it was settled.</param>
public sealed record ReviewGateReason(string Kind, string Text, string? CheckId = null, string? Title = null, string? Severity = null,
    string? FindingKey = null, string? Settled = null, string? SettledBy = null, DateTime? SettledAt = null);

public static partial class ReviewGateReasons
{
    public const string CheckRequiresHuman = "check-requires-human";
    public const string CheckUnverified = "check-unverified";
    public const string Text = "text";

    /// <summary>GitHub #228: a finding whose dispute the adjudicator escalated to the run's DisputedFindings gate.</summary>
    public const string DisputedFinding = "disputed-finding";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>
    /// The reasons as data: a check reason (<c>check X requires a human</c>, <c>high-severity check X was marked unverified ...</c>)
    /// carries the id, and the title and severity when <paramref name="checks"/> (the run's selection) has the check.
    /// </summary>
    public static IReadOnlyList<ReviewGateReason> Structure(IEnumerable<string> reasons, IEnumerable<ReviewCheck>? checks = null)
    {
        var byId = new Dictionary<string, ReviewCheck>(StringComparer.OrdinalIgnoreCase);
        foreach (var check in checks ?? [])
            byId.TryAdd(check.Id, check);
        return reasons.Select(text =>
        {
            if (CheckReason().Match(text) is not { Success: true } match)
                return new ReviewGateReason(Text, text);
            var id = match.Groups["id"].Value;
            var check = byId.GetValueOrDefault(id);
            var kind = match.Groups["post"].Value.StartsWith("requires", StringComparison.Ordinal) ? CheckRequiresHuman : CheckUnverified;
            return new ReviewGateReason(kind, text, check?.Id ?? id, check?.Title, check?.Severity.ToString());
        }).ToList();
    }

    public static string? Serialize(IReadOnlyList<ReviewGateReason>? reasons) =>
        reasons is { Count: > 0 } ? JsonSerializer.Serialize(reasons, Json) : null;

    /// <summary>The stored reasons, else the text reasons parsed (ids, no titles) for a gate stored before GitHub #227.</summary>
    public static IReadOnlyList<ReviewGateReason> Read(string? json, IEnumerable<string> fallback)
    {
        if (json is { Length: > 0 })
        {
            try
            {
                if (JsonSerializer.Deserialize<List<ReviewGateReason>>(json, Json) is { } stored)
                    return stored;
            }
            catch (JsonException)
            {
            }
        }

        return Structure(fallback);
    }

    /// <summary>The <c>reasonDetails</c> an approval or gate execution stored in its output; null for any other output.</summary>
    public static IReadOnlyList<ReviewGateReason>? FromOutput(string? outputJson)
    {
        // Most outputs are not an approval or gate output: skip them without parsing.
        if (outputJson is not { Length: > 0 } || !outputJson.Contains("\"reasonDetails\"", StringComparison.Ordinal))
            return null;
        try
        {
            using var document = JsonDocument.Parse(outputJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("reasonDetails", out var details) && details.ValueKind == JsonValueKind.Array
                ? details.Deserialize<List<ReviewGateReason>>(Json)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"^(?<pre>(?:high-severity )?check) (?<id>[^\s()]+) (?<post>(?:requires a human|was marked unverified\b.*))$",
        RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    internal static partial Regex CheckReason();
}
