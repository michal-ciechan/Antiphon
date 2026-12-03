using Antiphon.Server.Application.Settings;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class TrackerSettingsValidationTests
{
    [Test]
    public void The_default_and_bare_Enterprise_hostnames_are_valid()
    {
        var validator = new TrackerSettingsValidator();
        var settings = new TrackerSettings();

        settings.GitHubEnterpriseHosts.ShouldBeEmpty();
        validator.Validate(null, settings).Succeeded.ShouldBeTrue();

        settings.GitHubEnterpriseHosts = ["ghe.example", "GHE.internal.example"];
        validator.Validate(null, settings).Succeeded.ShouldBeTrue();
    }

    [Test]
    [Arguments("https://ghe.example/api/v3")]
    [Arguments("ghe.example:443")]
    [Arguments("*.example")]
    [Arguments("user@ghe.example")]
    public void Enterprise_hosts_reject_values_other_than_bare_hostnames(string value)
    {
        var settings = new TrackerSettings { GitHubEnterpriseHosts = [value] };

        var result = new TrackerSettingsValidator().Validate(null, settings);

        result.Failed.ShouldBeTrue();
        result.FailureMessage.ShouldNotBeNull().ShouldContain("Tracker:GitHubEnterpriseHosts");
    }
}
