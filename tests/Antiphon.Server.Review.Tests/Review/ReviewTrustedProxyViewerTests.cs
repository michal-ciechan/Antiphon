using System.Security.Claims;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #96 (CARD-2196): the trusted-proxy viewer settings fail closed, the permission ranking keeps maintain above write,
/// and the proxy's display-name and e-mail headers count only for a header-named viewer with sign-in off.
/// </summary>
[Category("Unit")]
public class ReviewTrustedProxyViewerTests
{
    private sealed class Monitor(ReviewSettings value) : IOptionsMonitor<ReviewSettings>
    {
        public ReviewSettings CurrentValue => value;
        public ReviewSettings Get(string? name) => value;
        public IDisposable? OnChange(Action<ReviewSettings, string?> listener) => null;
    }

    [Test]
    [Arguments("wirte")]
    [Arguments("none")]
    [Arguments("owner")]
    public void An_unknown_required_header_permission_is_a_settings_problem(string value)
    {
        var settings = new ReviewSettings { HeaderViewerRequiredRepoPermission = value };

        settings.Problem().ShouldNotBeNull().ShouldContain($"'{value}'");
    }

    [Test]
    public void A_known_or_absent_required_header_permission_is_no_problem()
    {
        foreach (var value in new[] { null, "", "read", "triage", "write", "maintain", "admin", " Write " })
            new ReviewSettings { HeaderViewerRequiredRepoPermission = value }.Problem().ShouldBeNull(value);
    }

    [Test]
    public void Maintain_ranks_above_write_and_triage_above_read()
    {
        ReviewAuthSettings.Rank("maintain").ShouldBeGreaterThan(ReviewAuthSettings.Rank("write"));
        ReviewAuthSettings.Rank("admin").ShouldBeGreaterThan(ReviewAuthSettings.Rank("maintain"));
        ReviewAuthSettings.Rank("triage").ShouldBeGreaterThan(ReviewAuthSettings.Rank("read"));
        ReviewAuthSettings.Rank("write").ShouldBeGreaterThan(ReviewAuthSettings.Rank("triage"));
        ReviewAuthSettings.Rank("push").ShouldBe(ReviewAuthSettings.Rank("write"));
        ReviewAuthSettings.Rank("pull").ShouldBe(ReviewAuthSettings.Rank("read"));
        ReviewAuthSettings.Rank("none").ShouldBe(0);
        ReviewAuthSettings.Rank("wirte").ShouldBe(0);
    }

    [Test]
    public void Display_name_and_email_headers_count_only_for_a_header_named_viewer()
    {
        var settings = new ReviewSettings { AllowViewerHeader = true, DefaultViewerLogin = "ops" };

        var named = ReviewViewer.Resolve(settings, "jo", "fallback", displayNameHeader: " Jo Bloggs ", emailHeader: " jo@example.test ");
        (named.Login, named.DisplayName, named.Email).ShouldBe(("jo", "Jo Bloggs", "jo@example.test"));

        var defaulted = ReviewViewer.Resolve(settings, null, "fallback", displayNameHeader: "Jo Bloggs", emailHeader: "jo@example.test");
        (defaulted.Login, defaulted.DisplayName, defaulted.Email).ShouldBe(("ops", null, null), "the default viewer ignores the proxy headers");

        settings.AllowViewerHeader = false;
        var headerOff = ReviewViewer.Resolve(settings, "jo", "fallback", displayNameHeader: "Jo Bloggs", emailHeader: "jo@example.test");
        (headerOff.Login, headerOff.DisplayName, headerOff.Email).ShouldBe(("ops", null, null), "with the header off nothing from it counts");

        settings.AllowViewerHeader = true;
        settings.Viewers["jo"] = new ReviewViewerSettings { DisplayName = "Jo From Settings" };
        ReviewViewer.Resolve(settings, "jo", "fallback", displayNameHeader: "Jo Bloggs").DisplayName
            .ShouldBe("Jo From Settings", "a Viewers entry wins over the header");
    }

    [Test]
    public void GitHub_sign_in_ignores_the_proxy_headers_and_is_never_mapped()
    {
        var settings = new ReviewSettings { AllowViewerHeader = true };
        settings.Auth.Mode = ReviewAuthModes.GitHub;
        settings.Identity.Rule = new ReviewIdentityRule { Lowercase = true, Suffix = "-mapped" };
        var mapper = new ReviewIdentityMapper(new Monitor(settings), NullLogger<ReviewIdentityMapper>.Instance);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "Dev"), new Claim(ReviewViewer.AllReposClaim, "true")], ReviewViewer.AuthScheme));

        var viewer = ReviewViewer.Resolve(settings, "proxy.user", "fallback", principal, mapper, "Proxy Name", "proxy@example.test");

        viewer.Login.ShouldBe("Dev", "the signed-in login is the code-host login");
        viewer.LoginSource.ShouldBe("code-host sign-in");
        viewer.DisplayName.ShouldBeNull();
        viewer.Email.ShouldBeNull();
    }

    [Test]
    public void The_viewers_entry_is_found_by_the_unmapped_name_when_the_mapped_login_has_none()
    {
        var settings = new ReviewSettings { AllowViewerHeader = true };
        settings.Identity.Rule = new ReviewIdentityRule { Replace = { ["."] = "-" } };
        settings.Viewers["first.last"] = new ReviewViewerSettings { DisplayName = "First Last", Teams = ["core"] };
        var mapper = new ReviewIdentityMapper(new Monitor(settings), NullLogger<ReviewIdentityMapper>.Instance);

        var viewer = ReviewViewer.Resolve(settings, "first.last", "fallback", mapper: mapper);

        viewer.Login.ShouldBe("first-last");
        viewer.DisplayName.ShouldBe("First Last");
        viewer.Teams.ShouldBe(["core"]);
    }
}
