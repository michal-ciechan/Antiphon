using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Security;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Antiphon.Tests.Application;

// Component composition only. S6 owns real Program registration. All routes below are
// the production extension; no test-only endpoint or production runner is installed.
internal sealed class PilotHost : IAsyncDisposable
{
    public C544World World { get; private set; } = null!;
    public WebApplication App { get; private set; } = null!;
    public HttpClient Client { get; private set; } = null!;
    public Guid EventId { get; private set; }
    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(DateTime.UtcNow.Ticks / 10 * 10, TimeSpan.Zero));
    private List<ServiceDescriptor> Graph { get; set; } = [];
    public string Url => $"/api/agent-tasks/{World.Owner.Id:D}/handoff-actions";
    private string TokenPath { get; } = Path.Combine(Path.GetTempPath(), "c1281-operator-" + Guid.NewGuid().ToString("N"));

    public static async Task<PilotHost> CreateAsync(Action<IServiceCollection>? configure = null,
        Action<DelegationSettings>? delegation = null)
    {
        var host = new PilotHost();
        List<ServiceDescriptor> graph = [];
        host.World = await C544World.CreateAsync(configure: services =>
        { configure?.Invoke(services); graph = services.ToList(); }, delegation: delegation);
        await using (var db = host.World.CreateContext())
        {
            var owner = await db.AgentTasks.SingleAsync(t => t.Id == host.World.Owner.Id);
            owner.NextStage = PipelineHandoffKind.Code;
            owner.ParentSessionId = host.World.CallerSessionId;
            var ev = new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = owner.Id,
                Type = AgentTaskEventType.Completed, At = owner.CompletedAt!.Value };
            host.EventId = ev.Id;
            db.Add(ev);
            await db.SaveChangesAsync();
        }
        host.Graph = graph;
        await host.StartHttpAsync();
        return host;
    }

    private async Task StartHttpAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        foreach (var descriptor in Graph) builder.Services.Add(descriptor);
        builder.Services.AddSingleton<TimeProvider>(Clock);
        builder.Services.AddSingleton(Options.Create(new PhoneHomeRunnerSettings { OperatorTokenPath = TokenPath }));
        builder.Services.TryAddScoped<IPipelineHandoffActionStore, PipelineHandoffActionStore>();
        builder.Services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        builder.Services.TryAddScoped<IRowLocks, EfRowLocks>();
        builder.Services.AddScoped<PipelineHandoffActionService>();
        App = builder.Build();
        App.UseMiddleware<ExceptionMiddleware>();
        App.MapPipelineHandoffActionEndpoints();
        await App.StartAsync();
        Client = App.GetTestClient();
        Client.DefaultRequestHeaders.Add(OperatorTokenFile.Header, OperatorTokenFile.ReadOrCreate(TokenPath));
    }

    public async Task RestartHttpAsync()
    {
        Client.Dispose(); await App.DisposeAsync(); await StartHttpAsync();
    }

    public PipelineHandoffActionRequest Request(string reason, string detail, long sequence = 0) =>
        new(World.Owner.Attempt, EventId, AgentTaskRole.Code, sequence, reason, detail,
            reason is "consumed" or "eligible" ? null : Clock.GetUtcNow().UtcDateTime.AddMinutes(5));

    public async Task<PipelineHandoffActionDto> ReadAsync() =>
        (await Client.GetFromJsonAsync<List<PipelineHandoffActionDto>>(Url))!.ShouldHaveSingleItem();

    public async Task<string> CredentialAsync(string variant)
    {
        if (variant == "invalid") return "deliberately-invalid";
        var token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        await using var db = World.CreateContext();
        if (variant is "revoked" or "repository" or "board")
        {
            var board = World.Board.Id;
            if (variant == "board")
            {
                var other = new Board { Id = Guid.NewGuid(), ProjectId = World.Project.Id, Name = "foreign board" };
                db.Add(other); board = other.Id;
            }
            db.Add(new DelegationCapability { Id = Guid.NewGuid(), Name = "B2 test " + variant, ProjectId = World.Project.Id,
                BoardId = board, TokenHash = AgentTaskService.HashToken(token),
                RootsJson = JsonSerializer.Serialize(new[] { World.RepositoryPath + (variant == "repository" ? "-sibling" : "") }),
                RevokedAt = variant == "revoked" ? DateTime.UtcNow : null });
        }
        else
        {
            var project = World.Project.Id;
            if (variant == "project")
            {
                var other = new Project { Id = Guid.NewGuid(), Name = "foreign project" };
                db.Add(other); project = other.Id;
            }
            Guid? card = null;
            if (variant == "card")
            {
                var other = new Card { Id = Guid.NewGuid(), BoardId = World.Board.Id, BoardColumnId = World.Card.BoardColumnId,
                    Identifier = "CARD-9999", Title = "foreign card" };
                db.Add(other); card = other.Id;
            }
            var id = Guid.NewGuid();
            db.Add(new AgentTask { Id = id, RootTaskId = id, Title = "credential", Goal = "credential",
                ProjectId = project, CardId = card, RepoPath = World.RepositoryPath, WorkingDirectory = World.RepositoryPath,
                Kind = variant == "worker" ? AgentTaskKind.Worker : AgentTaskKind.Orchestrator,
                AgentSessionId = variant == "allowed" ? World.CallerSessionId : null,
                TokenHash = AgentTaskService.HashToken(token) });
        }
        await db.SaveChangesAsync();
        return token;
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await App.DisposeAsync();
        await World.DisposeAsync();
        File.Delete(TokenPath);
    }
}
