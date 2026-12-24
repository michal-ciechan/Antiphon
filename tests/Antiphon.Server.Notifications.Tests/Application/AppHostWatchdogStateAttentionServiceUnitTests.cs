using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="AppHostWatchdogStateAttentionService"/> over an in-memory <see cref="IAppHostWatchdogStateAttentionStore"/>
/// (CARD-1729 Phase 9): an agent the episode already paged is skipped, the others are recorded and saved once, and a
/// pass that raises nothing never saves. AppHostWatchdogStateAttentionServiceTests covers the document handling on
/// PostgreSQL and Phase9AppHostWatchdogStateAttentionStoreTests the queries.
/// </summary>
[Category("Unit")]
public sealed class AppHostWatchdogStateAttentionServiceUnitTests
{
    [Test]
    public async Task Only_agents_the_episode_has_not_paged_are_recorded_and_the_pass_saves_once()
    {
        using var root = new TempRoot();
        var episode = Guid.NewGuid();
        root.Write(episode);
        var paged = new AppHostWatchdogEligibleAgent(Guid.NewGuid(), "paged");
        var fresh = new AppHostWatchdogEligibleAgent(Guid.NewGuid(), "fresh");
        var store = new FakeStore([paged, fresh], [paged.Id, null]);
        var (work, saves) = Work();
        var recorder = new Recorder();

        (await Service(root, store, work, recorder).TickAsync(default)).ShouldBe(1);

        recorder.Agents.ShouldBe([fresh.Id]);
        store.EpisodeKeys.ShouldBe([$"episode={episode:D}"]);
        saves().ShouldBe(1);

        var again = new FakeStore([paged], [paged.Id]);
        var (quiet, quietSaves) = Work();
        (await Service(root, again, quiet, recorder).TickAsync(default)).ShouldBe(0);
        quietSaves().ShouldBe(0);
    }

    [Test]
    public async Task No_eligible_agent_stops_before_the_incident_read()
    {
        using var root = new TempRoot();
        root.Write(Guid.NewGuid());
        var store = new FakeStore([], []);
        var (work, saves) = Work();

        (await Service(root, store, work, new Recorder()).TickAsync(default)).ShouldBe(0);

        store.EpisodeKeys.ShouldBeEmpty();
        saves().ShouldBe(0);
    }

    private static AppHostWatchdogStateAttentionService Service(
        TempRoot root, FakeStore store, IUnitOfWork work, Recorder recorder) =>
        new(store, work, recorder,
            Options.Create(new SupervisionSettings
            {
                AppHostWatchdogState = new AppHostWatchdogStateSettings { Enabled = true, StateDocumentPath = root.StatePath },
            }),
            new Env(root.Path), NullLogger<AppHostWatchdogStateAttentionService>.Instance);

    private static (IUnitOfWork Work, Func<int> Saves) Work()
    {
        var work = new InMemoryDatabase().OpenUnitOfWork();
        var saves = 0;
        work.Participate(() => saves++, () => { });
        return (work, () => saves);
    }

    private sealed class TempRoot : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("c1729-wd-unit-").FullName;
        public string StatePath => System.IO.Path.Combine(Path, "apphost-watchdog-state.json");

        public void Write(Guid episode) => File.WriteAllText(StatePath,
            $$"""
            {"observedAtUtc":"2026-12-07T04:20:00Z","state":"Disabled","healthy":false,"maintenance":false,"disabledSinceUtc":"2026-12-07T04:19:00Z","episodeId":"{{episode:D}}"}
            """);

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
        }
    }

    private sealed class FakeStore(List<AppHostWatchdogEligibleAgent> eligible, List<Guid?> paged)
        : IAppHostWatchdogStateAttentionStore
    {
        public List<string> EpisodeKeys { get; } = [];

        public Task<List<AppHostWatchdogEligibleAgent>> ListEligibleAgentsAsync(CancellationToken ct) =>
            Task.FromResult(eligible.ToList());

        public Task<List<Guid?>> ListEpisodeIncidentAgentIdsAsync(string episodeKey, CancellationToken ct)
        {
            EpisodeKeys.Add(episodeKey);
            return Task.FromResult(paged.ToList());
        }
    }

    private sealed class Recorder : IAgentIncidentRecorder
    {
        public List<Guid?> Agents { get; } = [];

        public Task RecordIncidentAsync(Guid? agentId, Guid? sessionId, AgentIncidentKind kind, AlertSeverity severity,
            string message, int? exitCode = null, string? failureReason = null, bool raiseAlert = true,
            CancellationToken ct = default)
        {
            Agents.Add(agentId);
            return Task.CompletedTask;
        }
    }

    private sealed class Env(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "Antiphon.Tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
