using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2445: <see cref="Antiphon.Server.Infrastructure.Agents.SessionRunner.SessionRunnerHttpClient.StartAsync"/>
/// treats a limiter-refused grokRulesFileV1 read as a missing capability and posts nothing.
/// </summary>
[Category("Integration")]
[NotInParallel("C2445GrokRulesLaunchRead")]
public sealed class SessionRunnerHttpGrokRulesReadRefusalTests
{
    [Test]
    [Timeout(180_000)]
    public Task C2445_limiter_refused_grok_rules_read_defers_and_the_queue_retries_without_kill_or_failure() =>
        GrokRulesLaunchReadAssertions.RefusedAsync(GrokRulesReadSite.HttpStart);

    [Test]
    [Timeout(180_000)]
    public Task C2445_definite_missing_grok_rules_capability_is_still_a_conflict() =>
        GrokRulesLaunchReadAssertions.MissingAsync(GrokRulesReadSite.HttpStart);
}
