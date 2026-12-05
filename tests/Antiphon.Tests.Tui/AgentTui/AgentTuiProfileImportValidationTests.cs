using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests;

[Category("Unit")]
public sealed class AgentTuiProfileImportValidationTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 8, 12, 13, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Import_rejects_unclassified_environment_without_exposing_its_value()
    {
        var store = new InMemoryImportStore();
        const string canary = "synthetic-import-unclassified-canary";
        var settings = new AgentRegistrySettings
        {
            DefaultDefinition = "claude",
            Definitions =
            {
                ["claude"] = new AgentDefinition
                {
                    Kind = "ClaudeCode",
                    Exe = "synthetic-wrapper",
                    Env = new Dictionary<string, string> { ["NORMAL_SETTING"] = canary }
                }
            }
        };

        var exception = await Should.ThrowAsync<ValidationException>(() =>
            CreateImporter(settings)
                .ImportAsync(CancellationToken.None));

        var validationText = string.Join(
            "\n",
            exception.Errors.SelectMany(error => error.Value));
        validationText.ShouldContain("NORMAL_SETTING");
        validationText.ShouldNotContain(canary);
        exception.Message.ShouldNotContain(canary);
        store.Profiles.Snapshot().ShouldBeEmpty();

        var maximumDefinitionName = new string('n', 200);
        var boundedSettings = new AgentRegistrySettings
        {
            DefaultDefinition = maximumDefinitionName,
            Definitions =
            {
                [maximumDefinitionName] = new AgentDefinition
                {
                    Kind = "ClaudeCode",
                    Exe = "synthetic-wrapper"
                }
            }
        };
        var boundedResult = await CreateImporter(boundedSettings)
            .ImportAsync(CancellationToken.None);
        boundedResult.ProfilesCreated.ShouldBe(1);
        store.Profiles.Snapshot().ShouldHaveSingleItem()
            .SourceDefinitionName.ShouldBe(maximumDefinitionName);

        var overlongDefinitionName = new string('x', 201);
        var overlongSettings = new AgentRegistrySettings
        {
            DefaultDefinition = overlongDefinitionName,
            Definitions =
            {
                [overlongDefinitionName] = new AgentDefinition
                {
                    Kind = "ClaudeCode",
                    Exe = "synthetic-wrapper"
                }
            }
        };
        var overlongException = await Should.ThrowAsync<ValidationException>(() =>
            CreateImporter(overlongSettings)
                .ImportAsync(CancellationToken.None));
        var overlongValidationText = string.Join(
            "\n",
            overlongException.Errors.SelectMany(error => error.Value));
        overlongValidationText.ShouldContain("200");
        overlongValidationText.ShouldNotContain(overlongDefinitionName);
        overlongException.Message.ShouldNotContain(overlongDefinitionName);
        store.Profiles.Snapshot().Count.ShouldBe(1);

        AgentTuiProfileImporter CreateImporter(AgentRegistrySettings definitions) =>
            new(store, store.UnitOfWork, Options.Create(definitions), new ReversibleApiKeyProtector(),
                new AgentTuiRunnerCatalog(), new FakeTimeProvider(FixedNow));
    }

    // Single-writer profile import with no agents or configured API keys.
    private sealed class InMemoryImportStore : IAgentTuiProfileImportStore
    {
        private readonly List<AgentTuiProfile> _trackedProfiles = [];
        private readonly List<AgentTuiProfileRevision> _pendingRevisions = [];
        private readonly InMemoryRows<AgentTuiProfileRevision> _revisions;
        public InMemoryRows<AgentTuiProfile> Profiles { get; }
        public InMemoryUnitOfWork UnitOfWork { get; }

        public InMemoryImportStore()
        {
            var database = new InMemoryDatabase();
            Profiles = database.Table(new InMemoryRows<AgentTuiProfile>(p => p.Id), p => p.Id);
            _revisions = database.Table(new InMemoryRows<AgentTuiProfileRevision>(r => r.Id), r => r.Id);
            UnitOfWork = database.OpenUnitOfWork();
            UnitOfWork.Participate(Flush, Discard);
        }

        public Task<bool> ProfilesExistAsync(CancellationToken ct) =>
            Task.FromResult(Profiles.Any(_ => true));

        public Task<AgentTuiProfile?> LoadDefaultAsync(CancellationToken ct) =>
            Task.FromResult(Profiles.Snapshot().SingleOrDefault(p => p.IsDefault));

        public Task<List<Agent>> LoadUnassignedAgentsAsync(CancellationToken ct) =>
            Task.FromResult<List<Agent>>([]);

        public Task<Dictionary<string, ApiKey>> LoadGlobalKeysAsync(string[] names, CancellationToken ct) =>
            throw new NotSupportedException();

        public AgentTuiProfile GetTrackedProfile(Guid id) => _trackedProfiles.Single(p => p.Id == id);
        public void AddProfile(AgentTuiProfile profile) => _trackedProfiles.Add(profile);
        public void AddRevision(AgentTuiProfileRevision revision) => _pendingRevisions.Add(revision);
        public void AddKey(ApiKey key) => throw new NotSupportedException();
        public AgentTuiImportFailure ClassifyFailure(Exception exception) => AgentTuiImportFailure.Other;

        private void Flush()
        {
            foreach (var profile in _trackedProfiles)
            {
                if (!Profiles.Update(profile))
                    Profiles.Insert(profile);
            }
            foreach (var revision in _pendingRevisions)
                _revisions.Insert(revision);
            _pendingRevisions.Clear();
        }

        private void Discard()
        {
            _trackedProfiles.Clear();
            _pendingRevisions.Clear();
        }
    }
}
