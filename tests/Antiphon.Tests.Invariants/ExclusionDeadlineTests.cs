using System.Globalization;
using System.Text.Json;
using Antiphon.Nightly;
using Antiphon.Tests.Infrastructure;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// CARD-2810: a Linux-only exclusion names where it is run. Every other exclusion names an until date.
/// A date that has passed fails this invariant.
/// </summary>
[Category("Unit")]
[Category("RepositoryInvariant")]
public sealed class ExclusionDeadlineTests
{
    [Test]
    public void A_passed_until_date_is_a_failure()
    {
        var json = Sample("ParkedTests", "manual benchmark", runsOn: null, until: "2026-12-01");
        var violations = Violations(json, new DateOnly(2026, 12, 28));
        violations.ShouldContain(item => item.Contains("ParkedTests", StringComparison.Ordinal) && item.Contains("passed", StringComparison.Ordinal));
    }

    [Test]
    public void Readers_accept_runsOn_and_until()
    {
        var json = Sample("LinuxTests", "Linux-only by construction: sample. The case remains required on Linux.",
            "weekly Linux run (being prepared)", until: null);
        var parked = Sample("ParkedTests", "opt-in canary", runsOn: null, until: "2027-02-08");
        var policy = ExecutionPolicy.Parse(json);
        policy.Profiles.ShouldNotBeNull();
        policy.Profiles["rc"].Exclusions.Single().Class.ShouldBe("LinuxTests");
        ExecutionPolicy.Parse(parked).Profiles!["rc"].Exclusions.Single().Class.ShouldBe("ParkedTests");
        NightlyPolicy.HashText(json).Length.ShouldBe(64);
        NightlyPolicy.HashText(parked).Length.ShouldBe(64);
    }

    [Test]
    public void Live_exclusion_rows_name_a_linux_run_or_a_future_until()
    {
        var json = File.ReadAllText(Path.Combine(DockerStackDocuments.RepoRoot, "tests", "test-execution-policy.json"));
        Violations(json, DateOnly.FromDateTime(DateTime.UtcNow)).ShouldBeEmpty();
    }

    internal static List<string> Violations(string json, DateOnly today)
    {
        var violations = new List<string>();
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("profiles", out var profiles) || profiles.ValueKind != JsonValueKind.Object)
            return violations;
        foreach (var profile in profiles.EnumerateObject())
        {
            if (!profile.Value.TryGetProperty("exclusions", out var rows) || rows.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var row in rows.EnumerateArray())
            {
                var name = row.TryGetProperty("class", out var klass) ? klass.GetString() ?? "" : "";
                var reason = row.TryGetProperty("reason", out var reasonElement) ? reasonElement.GetString() ?? "" : "";
                if (LinuxOwed(reason))
                {
                    if (!Text(row, "runsOn", out _))
                        violations.Add(name + " names no run");
                    continue;
                }
                if (!Text(row, "until", out var until) || !DateOnly.TryParseExact(until, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    violations.Add(name + " has no until date");
                else if (date < today)
                    violations.Add(name + " until " + date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " has passed");
            }
        }
        return violations;
    }

    private static bool LinuxOwed(string reason) =>
        reason.Contains("remains required on Linux", StringComparison.Ordinal) || reason.Contains("Linux-only", StringComparison.Ordinal);

    private static bool Text(JsonElement row, string name, out string value)
    {
        value = "";
        if (!row.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
            return false;
        value = element.GetString() ?? "";
        return value.Trim().Length > 0;
    }

    private static string Sample(string name, string reason, string? runsOn, string? until)
    {
        var extra = runsOn is null ? "" : ", \"runsOn\": " + JsonSerializer.Serialize(runsOn);
        if (until is not null)
            extra += ", \"until\": " + JsonSerializer.Serialize(until);
        return "{\"schemaVersion\":4,\"policyHash\":\"pending\",\"profiles\":{\"rc\":{\"exclusions\":[{\"suite\":\"antiphon\",\"class\":"
            + JsonSerializer.Serialize(name) + ",\"reason\":" + JsonSerializer.Serialize(reason) + ",\"owner\":\"CARD-2810\"" + extra + "}]}}}";
    }
}
