using System.IO.Abstractions.TestingHelpers;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="SlashCommandCatalogService.GetCommandsAsync"/> over an in-memory <see cref="ISlashCommandCatalogStore"/>
/// resolved from a scope (CARD-1729 Phase 9): the session's cwd picks the project scope. The directory enumeration
/// cases are in <see cref="SlashCommandCatalogServiceTests"/>.
/// </summary>
[Category("Unit")]
public sealed class SlashCommandCatalogServiceUnitTests
{
    private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\" : "/";

    [Test]
    public async Task The_session_cwd_adds_its_project_commands()
    {
        var cwd = Path.Combine(Root, "proj");
        var fs = new MockFileSystem();
        fs.AddFile(Path.Combine(cwd, ".claude", "commands", "ship-it.md"), new MockFileData("Ship it."));
        var session = Session(cwd);
        var service = Build(fs, new Store(session));

        var commands = await service.GetCommandsAsync(session.Id, CancellationToken.None);

        commands.ShouldContain(c => c.Name == "/ship-it" && c.Scope == "project");
    }

    [Test]
    public async Task A_blank_cwd_has_no_project_scope()
    {
        var session = Session(" ");
        var commands = await Build(new MockFileSystem(), new Store(session)).GetCommandsAsync(session.Id, CancellationToken.None);

        commands.ShouldNotBeEmpty();
        commands.ShouldAllBe(c => c.Scope != "project");
    }

    [Test]
    public async Task An_unknown_session_is_not_found()
    {
        var service = Build(new MockFileSystem(), new Store(null));

        await Should.ThrowAsync<NotFoundException>(() => service.GetCommandsAsync(Guid.NewGuid(), CancellationToken.None));
    }

    private static SlashCommandCatalogService Build(MockFileSystem fs, ISlashCommandCatalogStore store)
    {
        var provider = new ServiceCollection().AddScoped(_ => store).BuildServiceProvider();
        return new SlashCommandCatalogService(provider.GetRequiredService<IServiceScopeFactory>(),
            new ConfigDir(Path.Combine(Root, "home", ".claude")), fs, new FakeTimeProvider(),
            NullLogger<SlashCommandCatalogService>.Instance);
    }

    private static AgentSession Session(string cwd) => new() { Id = Guid.NewGuid(), DefinitionName = "claude", Cwd = cwd };

    private sealed class Store(AgentSession? session) : ISlashCommandCatalogStore
    {
        public Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(session?.Id == sessionId ? session : null);
    }

    private sealed class ConfigDir(string dir) : IClaudeConfigDirProvider
    {
        public string Resolve() => dir;
    }
}
