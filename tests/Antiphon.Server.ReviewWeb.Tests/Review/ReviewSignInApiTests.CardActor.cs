using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewSignInApiTests
{
    /// <summary>
    /// GitHub #376: the history names the signed-in person whatever name was sent; an agent keeps its own, unchecked. Since
    /// CARD-2867 a write carrying a task token needs a live one, so the agent here is a running session's delegation token.
    /// </summary>
    [Test]
    public async Task A_card_move_is_recorded_under_the_signed_in_person()
    {
        var (card, ready, backlog) = await SeedCardAsync();
        var (agentToken, agentSessionId) = await SeedLiveAgentSessionAsync();
        try
        {
            await MoveAsTheBossThenAnAgentAsync(card, ready, backlog, agentToken);
        }
        finally
        {
            using var scope = factory.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().AgentSessions
                .Where(s => s.Id == agentSessionId).ExecuteDeleteAsync();
        }
    }

    private async Task MoveAsTheBossThenAnAgentAsync(CardDto card, Guid ready, Guid backlog, string liveAgentToken)
    {
        using var boss = NewClient();
        await SignInAsync(boss, "boss-code", "/reviews");
        var login = (await boss.GetFromJsonAsync<JsonElement>("/api/review-me")).GetProperty("login").GetString();

        async Task<JsonElement> MoveAsync(Guid column, Guid token, string? agentToken = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Patch, $"/api/cards/{card.Id}")
            {
                Content = JsonContent.Create(new { boardColumnId = column, concurrencyToken = token, movedBy = "someone-else" }),
            };
            if (agentToken is not null)
                request.Headers.Add(AgentTaskEndpoints.TokenHeader, agentToken);
            using var moved = await boss.SendAsync(request);
            moved.StatusCode.ShouldBe(HttpStatusCode.OK, await moved.Content.ReadAsStringAsync());
            return (await moved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("card");
        }

        var afterPerson = await MoveAsync(ready, card.ConcurrencyToken);
        await MoveAsync(backlog, afterPerson.GetProperty("concurrencyToken").GetGuid(), liveAgentToken);

        var history = (await boss.GetFromJsonAsync<JsonElement>($"/api/cards/{card.Id}/revisions")).EnumerateArray().ToList();
        history.Select(r => (r.GetProperty("editedBy").GetString(), r.GetProperty("editedByKind").GetString()))
            .ShouldBe([("someone-else", "SelfReported"), (login, "SignedIn")]);
        login.ShouldNotBeNullOrEmpty();
    }

    private async Task<(string Token, Guid SessionId)> SeedLiveAgentSessionAsync()
    {
        var (token, hash) = AgentTaskService.NewToken();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var session = new AgentSession
        {
            Id = Guid.NewGuid(), Status = SessionStatus.Running, DelegationTokenHash = hash,
            DefinitionName = "test-raw", Cwd = Path.GetTempPath(), StartedAt = DateTime.UtcNow,
        };
        db.AgentSessions.Add(session);
        await db.SaveChangesAsync();
        return (token, session.Id);
    }

    private async Task<(CardDto Card, Guid Ready, Guid Backlog)> SeedCardAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;
        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = $"Card actor {Guid.NewGuid():N}",
            GitRepositoryUrl = "https://example.test/repo.git",
            LocalRepositoryPath = Path.Combine(Path.GetTempPath(), $"antiphon-card-actor-{Guid.NewGuid():N}"),
            BaseBranch = "main",
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        var board = await scope.ServiceProvider.GetRequiredService<BoardService>()
            .CreateAsync(new CreateBoardRequest(project.Id, "Card actor"), CancellationToken.None);
        var card = await scope.ServiceProvider.GetRequiredService<CardService>()
            .CreateAsync(board.Id, new CreateCardRequest(null, "Who moved it", "body"), CancellationToken.None);
        var other = board.Columns.First(c => c.Id != card.BoardColumnId && !c.IsActive && !c.IsTerminal);
        return (card, other.Id, card.BoardColumnId);
    }
}
