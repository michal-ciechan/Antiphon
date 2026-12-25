using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9OrchestratorStoreTests
{
    [Test]
    public async Task Committed_claim_counts_toward_its_board_and_column_and_excludes_the_card()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var (boardId, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-3900");
        var work = new EfUnitOfWork(db);
        var settings = Options.Create(new OrchestratorSettings());
        var store = new OrchestratorStore(db, settings);
        await using var transaction = await work.BeginAsync(default, joinExisting: false);
        var card = (await store.FindUnclaimedCardAsync(cardId, default)).ShouldNotBeNull();
        await db.Entry(card).Reference(c => c.BoardColumn).LoadAsync();
        card.BoardColumn.IsActive = true;
        card.BoardColumn.CardStatus = CardStatus.InProgress;
        await work.SaveAsync(default);
        (await store.ReadEligibleCandidatesAsync(DateTime.UtcNow, [SessionStatus.Starting], default))
            .ShouldHaveSingleItem().CardId.ShouldBe(cardId);

        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Starting, DateTime.UtcNow);
        session.CardId = cardId;
        store.AddSession(session);
        await work.SaveAsync(default);
        card.OwnerSessionId = session.Id;
        card.ConcurrencyToken = Guid.NewGuid();
        (await store.SaveClaimAsync(default)).ShouldBeTrue();

        await using var reader = new AppDbContext(options);
        var observed = new OrchestratorStore(reader, settings);
        (await observed.CountActiveSessionsByBoardAsync([SessionStatus.Starting], default)).ShouldBeEmpty();
        await transaction.CommitAsync(default);

        (await observed.FindUnclaimedCardAsync(cardId, default)).ShouldBeNull();
        (await observed.ReadEligibleCandidatesAsync(DateTime.UtcNow, [SessionStatus.Starting], default)).ShouldBeEmpty();
        (await observed.CountActiveSessionsByBoardAsync([SessionStatus.Starting], default))[boardId].ShouldBe(1);
        (await observed.CountActiveSessionsByColumnAsync([SessionStatus.Starting], default))[card.BoardColumnId].ShouldBe(1);
    }
}
