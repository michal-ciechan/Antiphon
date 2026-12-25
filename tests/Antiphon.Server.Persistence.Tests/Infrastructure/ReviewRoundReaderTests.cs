using System.Data.Common;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: the EF <see cref="ReviewRoundReader"/> against Postgres: the card's Succeeded Review tasks,
/// oldest first, on a query tagged <see cref="ReviewRoundQuery.Tag"/>.
/// </summary>
[Category("Integration")]
public sealed class ReviewRoundReaderTests
{
    [Test]
    public async Task Reads_the_cards_succeeded_reviews_oldest_first_on_a_tagged_query()
    {
        var at = DateTime.UtcNow.AddHours(-1);
        var commands = new CommandLog();
        var options = new DbContextOptionsBuilder<AppDbContext>(TestDbFixture.CreateDbContextOptions())
            .AddInterceptors(commands).Options;
        await using var db = new AppDbContext(options);
        var (_, card) = await Phase9Rows.BoardWithCardAsync(db, "CARD-" + Guid.NewGuid().ToString("N")[..6]);
        var second = Phase9Rows.Task(at.AddMinutes(2), cardId: card, role: AgentTaskRole.Review);
        var first = Phase9Rows.Task(at, cardId: card, role: AgentTaskRole.Review);
        db.AgentTasks.AddRange(second, first,
            Phase9Rows.Task(at, cardId: card, role: AgentTaskRole.Review, status: AgentTaskStatus.Failed),
            Phase9Rows.Task(at, cardId: card, role: AgentTaskRole.Code));
        await db.SaveChangesAsync();

        (await new ReviewRoundReader(db).CompletedReviewIdsAsync(card, CancellationToken.None))
            .ShouldBe([first.Id, second.Id]);
        commands.Texts.ShouldContain(text => text.Contains(ReviewRoundQuery.Tag, StringComparison.Ordinal));
    }

    private sealed class CommandLog : DbCommandInterceptor
    {
        public List<string> Texts { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            lock (Texts)
                Texts.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }
}
