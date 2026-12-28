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

    [Test]
    public void Until_dates_are_in_february_and_march_with_at_most_fifteen_a_day()
    {
        var json = File.ReadAllText(Path.Combine(DockerStackDocuments.RepoRoot, "tests", "test-execution-policy.json"));
        using var document = JsonDocument.Parse(json);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var card599 = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in document.RootElement.GetProperty("profiles").GetProperty("rc").GetProperty("exclusions").EnumerateArray())
        {
            if (!Text(row, "until", out var until)) continue;
            var date = DateOnly.ParseExact(until, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            date.ShouldBeGreaterThanOrEqualTo(new DateOnly(2027, 2, 1));
            date.ShouldBeLessThanOrEqualTo(new DateOnly(2027, 3, 31));
            counts[until] = counts.GetValueOrDefault(until) + 1;
            if (Text(row, "owner", out var owner) && owner == "CARD-0599") card599.Add(until);
        }
        counts.Values.ShouldAllBe(count => count <= 15);
        card599.Count.ShouldBeGreaterThan(1);
    }

    [Test]
    public void RunsOn_must_name_a_known_run_and_a_missing_schedule_needs_an_until()
    {
        var unknown = Sample("LinuxTests", "Linux-only by construction: sample. The case remains required on Linux.",
            "nowhere, never", until: "2036-01-01", platform: "windows");
        Violations(unknown, new DateOnly(2026, 12, 28)).ShouldBe(new[]
        {
            "LinuxTests (owner CARD-2810) until 2036-01-01 names an unknown run",
        });

        var unscheduled = Sample("LinuxTests", "Linux-only by construction: sample. The case remains required on Linux.",
            "test-linux", until: null, platform: "windows");
        Violations(unscheduled, new DateOnly(2026, 12, 28)).ShouldBe(new[]
        {
            "LinuxTests (owner CARD-2810) runs on test-linux, which has no schedule, and has no until date",
        });
    }

    [Test]
    public void Platform_decides_and_a_passed_date_names_the_owner()
    {
        var linuxOnly = Sample("WindowsTests", "The method remains required on Windows.", runsOn: null, until: null, platform: "linux");
        Violations(linuxOnly, new DateOnly(2026, 12, 28)).ShouldBeEmpty();

        var owed = Sample("OwedTests", "The timeout boundary is proven only off Windows.", runsOn: null, until: "2027-03-01", platform: "windows");
        Violations(owed, new DateOnly(2026, 12, 28)).ShouldBe(new[]
        {
            "OwedTests (owner CARD-2810) until 2027-03-01 names no run",
        });

        var passed = Sample("ParkedTests", "manual benchmark", runsOn: null, until: "2026-12-01");
        Violations(passed, new DateOnly(2026, 12, 28)).ShouldBe(new[]
        {
            "ParkedTests (owner CARD-2810) until 2026-12-01 has passed",
        });
    }

    // test-linux is the command mac-Antiphon is building. It has no schedule yet, so a row that names it still needs an until date.
    private static readonly Dictionary<string, bool> KnownRuns = new(StringComparer.Ordinal)
    {
        ["test-linux"] = false,
    };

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
                var owner = row.TryGetProperty("owner", out var ownerElement) && ownerElement.ValueKind == JsonValueKind.String
                    ? ownerElement.GetString() ?? ""
                    : "";
                var platform = row.TryGetProperty("platform", out var platformElement) && platformElement.ValueKind == JsonValueKind.String
                    ? platformElement.GetString() ?? ""
                    : "";
                if (platform == "linux")
                    continue;
                var hasRun = Text(row, "runsOn", out var run);
                DateOnly date = default;
                var hasUntil = Text(row, "until", out var untilText)
                    && DateOnly.TryParseExact(untilText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
                var until = hasUntil ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
                var owed = platform == "windows" || LinuxOwed(reason);
                if (hasRun && !KnownRuns.ContainsKey(run))
                {
                    violations.Add(Dated(name, owner, until) + " names an unknown run");
                    continue;
                }
                if (owed && !hasRun)
                {
                    violations.Add(Dated(name, owner, until) + " names no run");
                    continue;
                }
                if (hasRun && KnownRuns.TryGetValue(run, out var exists) && !exists && !hasUntil)
                {
                    violations.Add(Who(name, owner) + " runs on " + run + ", which has no schedule, and has no until date");
                    continue;
                }
                if (hasUntil && date < today)
                {
                    violations.Add(Dated(name, owner, until) + " has passed");
                    continue;
                }
                if (!hasUntil && !hasRun)
                    violations.Add(Who(name, owner) + " has no until date");
            }
        }
        return violations;
    }

    private static string Who(string name, string owner) =>
        owner.Length == 0 ? name : name + " (owner " + owner + ")";

    private static string Dated(string name, string owner, string? until) =>
        until is null ? Who(name, owner) : Who(name, owner) + " until " + until;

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

    private static string Sample(string name, string reason, string? runsOn, string? until, string? platform = null)
    {
        var extra = runsOn is null ? "" : ", \"runsOn\": " + JsonSerializer.Serialize(runsOn);
        if (until is not null)
            extra += ", \"until\": " + JsonSerializer.Serialize(until);
        if (platform is not null)
            extra += ", \"platform\": " + JsonSerializer.Serialize(platform);
        return "{\"schemaVersion\":4,\"policyHash\":\"pending\",\"profiles\":{\"rc\":{\"exclusions\":[{\"suite\":\"antiphon\",\"class\":"
            + JsonSerializer.Serialize(name) + ",\"reason\":" + JsonSerializer.Serialize(reason) + ",\"owner\":\"CARD-2810\"" + extra + "}]}}}";
    }
}
