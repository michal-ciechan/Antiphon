using System.Data;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="LlmProviderService"/> over an in-memory <see cref="ILlmProviderStore"/> (CARD-1729 Phase 9): the masked
/// key, validation before any write, the kept key on update, the routing existence checks and each save.
/// DatabaseReadResilienceTests keeps the resilient reads on PostgreSQL; Phase9LlmProviderStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class LlmProviderServiceUnitTests
{
    [Test]
    public async Task Reads_mask_the_key()
    {
        var world = new World();
        var provider = world.Store.Seed("sk-ant-1234567890");
        world.Store.Seed("short");

        var all = await world.Service.GetAllAsync(default);
        all.Select(p => p.ApiKeyMasked).ShouldBe(["sk-***********890", "s***t"]);
        (await world.Service.GetByIdAsync(provider.Id, default)).ApiKeyMasked.ShouldBe("sk-***********890");
        await Should.ThrowAsync<NotFoundException>(() => world.Service.GetByIdAsync(Guid.NewGuid(), default));
    }

    [Test]
    public async Task Create_validates_before_staging_and_saves_once()
    {
        var world = new World();
        await Should.ThrowAsync<ValidationException>(() => world.Service.CreateAsync(
            new CreateLlmProviderRequest(" ", ProviderType.OpenAI, "k", "not a url", true, "m"), default));
        world.Store.Providers.ShouldBeEmpty();
        world.Work.Saves.ShouldBe(0);

        var dto = await world.Service.CreateAsync(
            new CreateLlmProviderRequest("p", ProviderType.Ollama, "", "http://localhost:11434", true, "llama"), default);
        world.Store.Providers.ShouldHaveSingleItem().Id.ShouldBe(dto.Id);
        dto.ApiKeyMasked.ShouldBe("");
        world.Work.Saves.ShouldBe(1);
    }

    [Test]
    public async Task Update_keeps_the_key_when_none_is_given_and_delete_removes()
    {
        var world = new World();
        var provider = world.Store.Seed("sk-original-key");

        await world.Service.UpdateAsync(provider.Id,
            new UpdateLlmProviderRequest("renamed", ProviderType.Anthropic, "", "", false, "m2"), default);
        provider.Name.ShouldBe("renamed");
        provider.ApiKey.ShouldBe("sk-original-key");
        provider.IsEnabled.ShouldBeFalse();
        await world.Service.UpdateAsync(provider.Id,
            new UpdateLlmProviderRequest("renamed", ProviderType.Anthropic, "sk-new", "", false, "m2"), default);
        provider.ApiKey.ShouldBe("sk-new");

        await world.Service.DeleteAsync(provider.Id, default);
        world.Store.Providers.ShouldBeEmpty();
        world.Work.Saves.ShouldBe(3);
        await Should.ThrowAsync<NotFoundException>(() => world.Service.DeleteAsync(provider.Id, default));
        await Should.ThrowAsync<NotFoundException>(() => world.Service.UpdateAsync(provider.Id,
            new UpdateLlmProviderRequest("x", ProviderType.Anthropic, null, "", true, "m"), default));
    }

    [Test]
    public async Task Routing_checks_the_provider_then_the_template_and_saves_each_change()
    {
        var world = new World();
        var provider = world.Store.Seed("k");
        var template = Guid.NewGuid();

        await Should.ThrowAsync<ValidationException>(() => world.Service.CreateRoutingAsync(template,
            new CreateModelRoutingRequest("plan", "m", Guid.NewGuid()), default));
        await Should.ThrowAsync<NotFoundException>(() => world.Service.CreateRoutingAsync(template,
            new CreateModelRoutingRequest("plan", "m", provider.Id), default));
        world.Store.Templates.Add(template);
        var routing = await world.Service.CreateRoutingAsync(template, new CreateModelRoutingRequest("plan", "m", provider.Id), default);
        routing.WorkflowTemplateId.ShouldBe(template);
        world.Store.Routings.ShouldHaveSingleItem();

        var updated = await world.Service.UpdateRoutingAsync(routing.Id, new UpdateModelRoutingRequest("code", "m2", provider.Id), default);
        updated.StageName.ShouldBe("code");
        await Should.ThrowAsync<ValidationException>(() => world.Service.UpdateRoutingAsync(routing.Id,
            new UpdateModelRoutingRequest("code", "m2", Guid.NewGuid()), default));
        await world.Service.DeleteRoutingAsync(routing.Id, default);
        world.Store.Routings.ShouldBeEmpty();
        world.Work.Saves.ShouldBe(3);
    }

    private sealed class World
    {
        public FakeStore Store { get; } = new();
        public CountingWork Work { get; } = new();
        public LlmProviderService Service { get; }

        public World() => Service = new LlmProviderService(Store, Work, new NoHttp(), NullLogger<LlmProviderService>.Instance);
    }

    private sealed class FakeStore : ILlmProviderStore
    {
        public List<LlmProvider> Providers { get; } = [];
        public List<ModelRouting> Routings { get; } = [];
        public List<Guid> Templates { get; } = [];

        public LlmProvider Seed(string key)
        {
            var provider = new LlmProvider { Id = Guid.NewGuid(), Name = "p" + Providers.Count, ApiKey = key, BaseUrl = "", DefaultModel = "m" };
            Providers.Add(provider);
            return provider;
        }

        public Task<List<LlmProvider>> ListAsync(CancellationToken ct) => Task.FromResult(Providers.ToList());

        public Task<LlmProvider> GetAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(Providers.FirstOrDefault(p => p.Id == id) ?? throw new NotFoundException(nameof(LlmProvider), id));

        public Task<LlmProvider?> FindAsync(Guid id, CancellationToken ct) => Task.FromResult(Providers.FirstOrDefault(p => p.Id == id));

        public void Add(LlmProvider provider) => Providers.Add(provider);

        public void Remove(LlmProvider provider) => Providers.Remove(provider);

        public Task<bool> ProviderExistsAsync(Guid id, CancellationToken ct) => Task.FromResult(Providers.Any(p => p.Id == id));

        public Task<bool> TemplateExistsAsync(Guid id, CancellationToken ct) => Task.FromResult(Templates.Contains(id));

        public Task<List<ModelRoutingDto>> ListRoutingsAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<List<ModelRoutingDto>> ListRoutingsByTemplateAsync(Guid templateId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ModelRouting?> FindRoutingAsync(Guid id, CancellationToken ct) => Task.FromResult(Routings.FirstOrDefault(r => r.Id == id));

        public void AddRouting(ModelRouting routing) => Routings.Add(routing);

        public void RemoveRouting(ModelRouting routing) => Routings.Remove(routing);
    }

    private sealed class CountingWork : IUnitOfWork
    {
        public int Saves { get; private set; }
        public bool InTransaction => false;
        public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true) =>
            throw new NotSupportedException();
        public Task SaveAsync(CancellationToken ct)
        {
            Saves++;
            return Task.CompletedTask;
        }
        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            throw new NotSupportedException();
        public void Discard() => throw new NotSupportedException();
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new NotSupportedException();
    }
}
