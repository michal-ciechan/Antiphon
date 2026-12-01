namespace Antiphon.Server.Application.Interfaces;

/// <summary>CARD-1729 Phase 9: the card identifiers <c>CardIdentifierAllocator</c> numbers a board from.</summary>
public interface ICardIdentifierReader
{
    /// <summary>Every identifier on the board, archived cards included, in no particular order.</summary>
    Task<IReadOnlyList<string>> IdentifiersForBoardAsync(Guid boardId, CancellationToken ct);
}
