using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Application.AttentionServiceFixture;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class SilentRunnerPageTests
{
    private readonly FakeTimeProvider _clock = new();
    private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Task Hold()
    {
        _asked.TrySetResult();
        return _release.Task;
    }

    // The runner is held indefinitely. Charge the request the whole budget if it reaches the wire,
    // then release and join it. Host load and database setup consume no runner time.
    private async Task<T> AnswerAsync<T>(Task<T> page)
    {
        var start = _clock.GetTimestamp();
        await Task.WhenAny(page, _asked.Task);
        if (_asked.Task.IsCompleted)
            _clock.Advance(TimeSpan.FromMilliseconds(200));
        _release.SetResult();
        var answer = await page;
        _clock.GetElapsedTime(start).ShouldBeLessThan(TimeSpan.FromMilliseconds(200));
        _asked.Task.IsCompleted.ShouldBeFalse("a page must never ask the runner");
        return answer;
    }

    [Test]
    public async Task Attention_answers_while_the_desktop_list_is_silent()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        await using var services = new ServiceCollection().BuildServiceProvider();
        var local = new FakeRunnerClient { Listed = Hold };
        var directory = new PhoneHomeRunnerDirectory(local, Options.Create(new PhoneHomeRunnerSettings()),
            services.GetRequiredService<IServiceScopeFactory>(), _clock);
        var service = BuildService(new RoutingSessionRunnerClient(directory, _clock), timeProvider: _clock, db: db);

        var feed = await AnswerAsync(service.GetAsync(default));

        feed.RunnerConsulted.ShouldBeFalse();
        feed.Items.ShouldContain(i => i.Kind == AttentionKind.RunnerUnavailable && i.ConditionKey == "runner-unavailable:desktop");
        feed.Items.ShouldNotContain(i => i.Kind == AttentionKind.SessionDisagreement);
    }

    [Test]
    public async Task Pipeline_answers_while_the_desktop_capabilities_are_silent()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        await using var services = new ServiceCollection().BuildServiceProvider();
        var local = new PhoneHomeTestHost.RecordingLocalClient { ReadCapabilitiesAsync = async _ => { await Hold(); return null; } };
        var directory = new PhoneHomeRunnerDirectory(local, Options.Create(new PhoneHomeRunnerSettings()),
            services.GetRequiredService<IServiceScopeFactory>(), _clock);
        var options = Options.Create(new DelegationSettings());
        var service = new AgentTaskPipelineStatusService(new AgentTaskPipelineStatusStore(db), options,
            new AreaMapLoader(options, NullLogger<AreaMapLoader>.Instance), _clock, directory: directory);

        var pipeline = await AnswerAsync(service.GetAsync(default));

        var desktop = pipeline.Runners.Single(r => r.RunnerId == "desktop");
        desktop.Available.ShouldBeFalse();
        desktop.DispatchEligible.ShouldBeFalse();
        desktop.Stale.ShouldBeTrue();
        desktop.UnavailableReason.ShouldBe("unreachable");
    }
}
