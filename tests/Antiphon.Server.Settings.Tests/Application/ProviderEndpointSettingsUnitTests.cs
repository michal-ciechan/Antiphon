using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="ProviderEndpointSettings.MissingKeyWarningsAsync"/> over an in-memory
/// <see cref="IProviderEndpointSettingsStore"/> (CARD-1729 Phase 9). Phase9ProviderEndpointSettingsStoreTests covers
/// the key read's global and project scoping on PostgreSQL.
/// </summary>
[Category("Unit")]
public sealed class ProviderEndpointSettingsUnitTests
{
    [Test]
    public async Task Endpoints_without_key_names_read_nothing()
    {
        var store = new FakeStore();
        var endpoints = new Dictionary<string, ProviderEndpointDto>(StringComparer.Ordinal)
        {
            ["Codex"] = new("https://proxy.local"),
            ["Grok"] = new("https://proxy.local", ""),
        };

        (await ProviderEndpointSettings.MissingKeyWarningsAsync(store, Guid.NewGuid(), endpoints, default)).ShouldBeEmpty();
        store.Reads.ShouldBeEmpty();
    }

    [Test]
    public async Task Each_distinct_name_is_read_once_and_every_endpoint_naming_a_missing_key_warns_in_kind_order()
    {
        var store = new FakeStore { Present = ["present"] };
        var projectId = Guid.NewGuid();
        var endpoints = new Dictionary<string, ProviderEndpointDto>(StringComparer.Ordinal)
        {
            ["Grok"] = new("https://a", "missing"),
            ["ClaudeCode"] = new("https://b", "present"),
            ["Codex"] = new("https://c", "missing"),
        };

        var warnings = await ProviderEndpointSettings.MissingKeyWarningsAsync(store, projectId, endpoints, default);

        var read = store.Reads.ShouldHaveSingleItem();
        read.ProjectId.ShouldBe(projectId);
        read.Names.ShouldBe(["missing", "present"]);
        warnings.Count.ShouldBe(2);
        warnings[0].ShouldStartWith(ProviderEndpointSettings.KeyNotFoundWarning + ": no API key named 'missing'");
        warnings[0].ShouldContain("for the Codex endpoint");
        warnings[1].ShouldContain("for the Grok endpoint");
    }

    private sealed class FakeStore : IProviderEndpointSettingsStore
    {
        public List<string> Present { get; init; } = [];
        public List<(Guid? ProjectId, List<string> Names)> Reads { get; } = [];

        public Task<List<string>> ReadPresentKeyNamesAsync(List<string> names, Guid? projectId, CancellationToken ct)
        {
            Reads.Add((projectId, names.ToList()));
            return Task.FromResult(names.Where(Present.Contains).ToList());
        }
    }
}
