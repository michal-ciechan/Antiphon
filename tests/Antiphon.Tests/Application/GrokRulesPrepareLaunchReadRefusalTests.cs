using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2445: <see cref="Antiphon.Server.Application.Services.GrokRulesRefreshService.PrepareLaunchAsync"/>
/// treats a limiter-refused capability read as a missing grokRulesFileV1 feature.
/// </summary>
[Category("Integration")]
[NotInParallel("C2445GrokRulesLaunchRead")]
public sealed class GrokRulesPrepareLaunchReadRefusalTests
{
    [Test]
    [Timeout(180_000)]
    public Task C2445_limiter_refused_grok_rules_read_defers_and_the_queue_retries_without_kill_or_failure() =>
        GrokRulesLaunchReadAssertions.RefusedAsync(GrokRulesReadSite.PrepareLaunch);

    [Test]
    [Timeout(180_000)]
    public Task C2445_definite_missing_grok_rules_capability_is_still_a_conflict() =>
        GrokRulesLaunchReadAssertions.MissingAsync(GrokRulesReadSite.PrepareLaunch);
}
