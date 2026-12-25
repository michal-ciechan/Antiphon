using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

public sealed partial class CodexSubscriptionUsageProbeTests
{
    [Test]
    public async Task Missing_auth_json_refuses_launch_and_logs_the_reason(CancellationToken ct)
    {
        await using var fixture = new Replay("verified");
        var auth = Path.Combine(fixture.Home, "auth.json");
        File.Delete(auth);
        File.Exists(auth).ShouldBeFalse();

        var answer = await fixture.DispatchAsync(fixture.Request, ct);

        fixture.Child.ShouldBeNull("a quota home without auth.json must not start a child");
        answer.Status.ShouldBe(CodexQuotaReadStatus.Unavailable);
        answer.Primary.ShouldBeNull();
        fixture.Logs.Count(line => line.StartsWith("[Information]", StringComparison.Ordinal)
            && line.Contains("auth.json is missing", StringComparison.Ordinal)).ShouldBe(1);
    }

    [Test]
    public async Task Distinct_homes_sharing_a_credential_file_cannot_start_a_quota_child(CancellationToken ct)
    {
        await using var fixture = new Replay("verified");
        var interactiveHome = Directory.CreateDirectory(fixture.Settings.CodexHome).FullName;
        var interactiveAuth = Path.Combine(interactiveHome, "auth.json");
        var quotaAuth = Path.Combine(fixture.Home, "auth.json");
        File.Delete(quotaAuth);
        File.WriteAllText(interactiveAuth, "inert test file");
        NativeHardLink.Create(quotaAuth, interactiveAuth);
        var file = NativeHardLink.Observe(quotaAuth);
        file.Links.ShouldBe(2u);
        file.ShouldBe(NativeHardLink.Observe(interactiveAuth));
        RunnerWorkspaceNoFollowDelete.Identity(fixture.Home, directStore: true)
            .ShouldNotBe(RunnerWorkspaceNoFollowDelete.Identity(interactiveHome, directStore: true));

        var answer = await fixture.DispatchAsync(fixture.Request, ct);

        fixture.Child.ShouldBeNull("shared credential files must be rejected before process launch");
        answer.Status.ShouldBe(CodexQuotaReadStatus.Unavailable);
        answer.Primary.ShouldBeNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Interactive_home_alias_cannot_start_a_quota_child(bool linkIsAncestor, CancellationToken ct)
    {
        await using var fixture = new Replay("verified");
        var configuredHome = fixture.Settings.CodexHome;
        var target = linkIsAncestor ? Path.GetDirectoryName(fixture.Home)! : fixture.Home;
        using var link = DirectoryLink.TryCreate(configuredHome, target)
            .ShouldNotBeNull("the fixture must create a real symlink or Windows junction");
        DirectoryLink.IsLink(configuredHome).ShouldBeTrue();
        if (linkIsAncestor)
            fixture.Settings.CodexHome = Path.Combine(configuredHome, Path.GetFileName(fixture.Home));

        var answer = await fixture.DispatchAsync(fixture.Request, ct);

        fixture.Child.ShouldBeNull("an interactive home alias must be rejected before process launch");
        answer.Status.ShouldBe(CodexQuotaReadStatus.Unavailable);
        answer.Primary.ShouldBeNull();
        var refusal = Should.Throw<InvalidOperationException>(() => CodexSubscriptionUsageProbe.CreateStartInfo(
            fixture.Settings, fixture.Settings.CodexQuota.Bindings.Single(), null, out _, fixture.AdditionalInteractiveHomes));
        refusal.Message.ShouldContain("overlaps an interactive home");
    }
}
