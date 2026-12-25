using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Configuration;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// GitHub #264 slice 3: the server pushes each connected runner its set (every runner's overrides, then its own over them), once per
/// connection and set; a runner that does not take overrides is reported and asked again each pass; a disconnected runner is skipped.
/// </summary>
[Category("Unit")]
public sealed class RunnerSettingsPushTests
{
    [Test]
    public void A_runner_set_is_every_runner_overrides_then_its_own_and_the_digest_ignores_order_and_case()
    {
        SettingOverride[] rows =
        [
            Row(SettingOverride.AllRunnersScope, "SessionRunner:Herdr:MinProtocol", "20"),
            Row(SettingOverride.AllRunnersScope, "SessionRunner:MaxSessions", "2"),
            Row(SettingOverride.RunnerScope("win-1"), "sessionrunner:maxsessions", "5"),
            Row(SettingOverride.RunnerScope("linux-1"), "SessionRunner:Herdr:MinProtocol", "22"),
        ];
        var win = RunnerSettingsPushService.ValuesFor(rows, "win-1");
        (win.Count, win["SessionRunner:MaxSessions"], win["SessionRunner:Herdr:MinProtocol"]).ShouldBe((2, "5", "20"));
        RunnerSettingsPushService.ValuesFor(rows, "other").ShouldBe(new Dictionary<string, string>
        {
            ["SessionRunner:Herdr:MinProtocol"] = "20", ["SessionRunner:MaxSessions"] = "2",
        });

        var a = new Dictionary<string, string> { ["A:B"] = "1", ["C:D"] = "2" };
        var b = new Dictionary<string, string> { ["c:d"] = "2", ["a:b"] = "1" };
        RunnerSettingsPushService.DigestOf(a).ShouldBe(RunnerSettingsPushService.DigestOf(b));
        RunnerSettingsPushService.DigestOf(a).ShouldNotBe(RunnerSettingsPushService.DigestOf(new Dictionary<string, string> { ["A:B"] = "1", ["C:D"] = "3" }));
        RunnerSettingsPushService.DigestOf(a).Length.ShouldBe(16);
    }

    [Test]
    public async Task Each_connected_runner_is_pushed_once_per_connection_and_set_and_an_old_runner_is_reported(CancellationToken ct)
    {
        var store = new MemoryStore();
        store.Rows.Add(Row(SettingOverride.AllRunnersScope, "SessionRunner:Herdr:AllowUnverifiedProtocol", "false"));
        store.Rows.Add(Row(SettingOverride.RunnerScope("win-1"), "SessionRunner:MaxSessions", "3"));
        var targets = new Targets();
        targets.Connect("win-1", epoch: 1, supports: true);
        targets.Connect("old-1", epoch: 1, supports: false);
        targets.Ids.Add("gone-1");
        var push = Push(targets, store);

        var states = await push.PushAsync(ct);
        states.Select(s => s.RunnerId).ShouldBe(["win-1", "old-1"], "gone-1 is not connected");
        var win = states[0];
        (win.Supported, win.Count, win.Error).ShouldBe((true, 2, null));
        win.Applied.ShouldBe(["SessionRunner:Herdr:AllowUnverifiedProtocol", "SessionRunner:MaxSessions"]);
        targets.Pushes["win-1"].ShouldHaveSingleItem().Values.ShouldContainKeyAndValue("SessionRunner:MaxSessions", "3");
        (states[1].Supported, states[1].Error).ShouldBe((false,
            "The runner does not take setting overrides (an older runner, or Settings:DatabaseOverrides:Enabled is false there), or it did not answer."));

        await push.PushAsync(ct);
        targets.Pushes["win-1"].Count.ShouldBe(1, "same connection, same set: nothing to push");
        targets.Pushes["old-1"].Count.ShouldBe(2, "an old runner is asked again each pass (its client answers null without sending)");

        targets.Connect("win-1", epoch: 2, supports: true);
        await push.PushAsync(ct);
        targets.Pushes["win-1"].Count.ShouldBe(2, "a reconnect is pushed the whole set again");

        store.Rows.Add(Row(SettingOverride.RunnerScope("win-1"), "SessionRunner:Herdr:MinProtocol", "22"));
        await push.PushAsync(ct);
        targets.Pushes["win-1"].Count.ShouldBe(3, "a changed set is pushed");
        targets.Pushes["win-1"][^1].Values.Count.ShouldBe(3);

        targets.Disconnect("win-1");
        push.States().Select(s => (s.RunnerId, s.Connected)).ShouldBe([("old-1", true), ("win-1", false)]);
    }

    [Test]
    public void Scopes_are_the_server_every_runner_or_one_runner_by_id()
    {
        SettingOverride.IsValidScope("server").ShouldBeTrue();
        SettingOverride.IsValidScope("runner:*").ShouldBeTrue();
        SettingOverride.IsValidScope("runner:win-1").ShouldBeTrue();
        SettingOverride.IsValidScope("runner:").ShouldBeFalse();
        SettingOverride.IsValidScope("runner:win *").ShouldBeFalse();
        SettingOverride.IsValidScope("runner:win*").ShouldBeFalse();
        SettingOverride.IsValidScope("Server").ShouldBeFalse("scopes are spelled exactly");
        SettingOverride.IsValidScope("runner:" + new string('a', 101)).ShouldBeFalse();
    }

    private static RunnerSettingsPushService Push(Targets targets, MemoryStore store)
    {
        var services = new ServiceCollection();
        services.AddScoped<ISettingOverrideStore>(_ => store);
        return new RunnerSettingsPushService(targets, services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(), TimeProvider.System, NullLogger<RunnerSettingsPushService>.Instance);
    }

    private static SettingOverride Row(string scope, string key, string value) =>
        new() { Id = Guid.NewGuid(), Scope = scope, Key = key, Value = value, Revision = 1, UpdatedBy = "ops", UpdatedAt = DateTime.UtcNow };

    private sealed class Targets : IRunnerSettingsTargets
    {
        private readonly Dictionary<string, (long Epoch, bool Supports)> _live = new(StringComparer.Ordinal);

        public List<string> Ids { get; } = [];

        public Dictionary<string, List<PhoneHomeApplySettingsRequest>> Pushes { get; } = new(StringComparer.Ordinal);

        public IReadOnlyList<string> RunnerIds => Ids;

        public void Connect(string id, long epoch, bool supports)
        {
            if (!Ids.Contains(id))
                Ids.Add(id);
            _live[id] = (epoch, supports);
        }

        public void Disconnect(string id) => _live.Remove(id);

        public (long Epoch, Guid StoreId)? Connection(string runnerId) =>
            _live.TryGetValue(runnerId, out var live) ? (live.Epoch, Guid.Empty) : null;

        public Task<PhoneHomeApplySettingsResult?>? ApplyAsync(string runnerId, PhoneHomeApplySettingsRequest request, CancellationToken ct)
        {
            if (!_live.TryGetValue(runnerId, out var live))
                return null;
            if (!Pushes.TryGetValue(runnerId, out var list))
                Pushes[runnerId] = list = [];
            list.Add(request);
            return Task.FromResult(live.Supports
                ? new PhoneHomeApplySettingsResult(request.Digest, [.. request.Values.Keys.Order(StringComparer.OrdinalIgnoreCase)], [], [])
                : null);
        }
    }

    private sealed class MemoryStore : ISettingOverrideStore
    {
        public List<SettingOverride> Rows { get; } = [];

        public Task<IReadOnlyList<SettingOverride>> ListAsync(string scope, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SettingOverride>>(Rows.Where(r => r.Scope == scope && !r.Deleted).ToList());

        public Task<IReadOnlyList<SettingOverride>> ListScopesAsync(string scopePrefix, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SettingOverride>>(Rows.Where(r => r.Scope.StartsWith(scopePrefix, StringComparison.Ordinal) && !r.Deleted).ToList());

        public Task<SettingOverride?> WriteAsync(string scope, string key, string? value, string actor, string? reason, DateTime now,
            CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<SettingOverride>> WriteManyAsync(string scope, IReadOnlyList<KeyValuePair<string, string?>> values, string actor,
            string? reason, DateTime now, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<SettingOverrideRevision>> RevisionsAsync(string scope, string key, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
