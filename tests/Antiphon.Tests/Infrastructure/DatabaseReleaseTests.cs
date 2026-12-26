using Antiphon.Server.Infrastructure.Data;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Unit")]
public sealed class DatabaseReleaseTests
{
    private const string Minimum = "v1.20270310.10";
    private static readonly DatabaseRelease NextMajor = new("v2.20270311.0", Minimum);

    [Test]
    [Arguments("v1.20270310.9")]
    [Arguments("v1.20270309.100")]
    [Arguments("v1.20270310.10-rc.2")]
    [Arguments("v2026.10.15.1")]
    [Arguments(null)]
    public void Older_release_names_the_exact_step_to_run_first(string? stored)
    {
        var error = Should.Throw<InvalidOperationException>(() => NextMajor.EnsureCompatible(() => stored));
        error.Message.ShouldContain("Start " + Minimum + " first");
        error.Message.ShouldContain(stored ?? "major 0");
    }

    [Test]
    public void Unfinished_install_is_not_a_completed_upgrade_prerequisite()
    {
        var error = Should.Throw<InvalidOperationException>(() =>
            NextMajor.EnsureCompatible(() => "installing " + Minimum));
        error.Message.ShouldContain("Finish installing " + Minimum);
    }

    [Test]
    [Arguments(Minimum)]
    [Arguments("v1.20270310.11")]
    [Arguments("v1.20270311.0")]
    [Arguments("v2.20260101.0")]
    [Arguments("v3.20270312.0")]
    public void Minimum_or_newer_including_rollback_is_admitted(string stored) =>
        Should.NotThrow(() => NextMajor.EnsureCompatible(() => stored));

    [Test]
    [Arguments("v1.20261225.0+0123456789abcdef0123456789abcdef01234567", "v1.20261225.0")]
    [Arguments("1.20261225.1-rc.3+unknown", "v1.20261225.1-rc.3")]
    public void First_major_preserves_the_release_and_admits_unstamped_installations(string informational, string expected)
    {
        var current = DatabaseRelease.FromBuild(informational);
        current.Running.ShouldBe(expected);
        current.Minimum.ShouldBeNull();
        Should.NotThrow(() => current.EnsureCompatible(() => throw new InvalidOperationException("no minimum needs no stamp read")));
    }

    [Test]
    [Arguments("1.0.0+unknown")]
    [Arguments("1.0.0+0123456789abcdef0123456789abcdef01234567")]
    [Arguments("v1.20261225")]
    [Arguments("v1.20260229.0")]
    [Arguments("v2.20261225.0")]
    [Arguments("unknown")]
    public void No_release_for_this_source_major_means_no_gate_or_stamp(string informational)
    {
        var release = DatabaseRelease.FromBuild(informational);
        release.Running.ShouldBeNull();
        release.Minimum.ShouldBeNull();
        Should.NotThrow(() => release.EnsureCompatible(() => throw new InvalidOperationException("checkout queried stamp")));
    }
}
