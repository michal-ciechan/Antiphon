using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>CARD-1729 Phase 9: the EF <see cref="CardIdentifierReader"/> reads one board's identifiers from Postgres.</summary>
[Category("Integration")]
public sealed class CardIdentifierReaderTests
{
    [Test]
    public async Task Reads_every_identifier_on_the_board_and_no_other()
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
        var (board, _) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0007");
        await Phase9Rows.AddCardAsync(db, board, "CARD-0003");
        var (other, _) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0099");

        (await new CardIdentifierReader(db).IdentifiersForBoardAsync(board, CancellationToken.None))
            .Order(StringComparer.Ordinal).ShouldBe(["CARD-0003", "CARD-0007"]);
        (await new CardIdentifierReader(db).IdentifiersForBoardAsync(other, CancellationToken.None)).ShouldBe(["CARD-0099"]);
    }
}
