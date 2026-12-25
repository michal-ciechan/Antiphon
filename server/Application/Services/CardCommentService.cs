using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0166 S3: stored discussion thread on a card (distinct from session-inject /comments).
/// </summary>
public sealed class CardCommentService
{
    public const int MaxBodyLength = 16_000;
    public const int MaxAuthorLength = 200;

    private readonly ICardCommentStore _store;
    private readonly IUnitOfWork _work;
    private readonly IEventBus _eventBus;
    private readonly TimeProvider _timeProvider;

    public CardCommentService(ICardCommentStore store, IUnitOfWork work, IEventBus eventBus, TimeProvider timeProvider)
    {
        _store = store;
        _work = work;
        _eventBus = eventBus;
        _timeProvider = timeProvider;
    }

    public async Task<IReadOnlyList<CardDiscussionCommentDto>> ListAsync(Guid cardId, CancellationToken ct)
    {
        await EnsureCardExistsAsync(cardId, ct);

        var rows = await _store.ListCommentsAsync(cardId, ct);
        return rows.Select(ToDto).ToList();
    }

    public async Task<CardDiscussionCommentDto> CreateAsync(
        Guid cardId,
        CreateCardDiscussionRequest request,
        CancellationToken ct) => await CreateCoreAsync(cardId, request, null, ct);

    internal Task<CardDiscussionCommentDto> CreatePickupAsync(Guid cardId, string body,
        GitHubReviewPickup pickup, CancellationToken ct) =>
        CreateCoreAsync(cardId, new(body, "Review verification"), pickup, ct);

    private async Task<CardDiscussionCommentDto> CreateCoreAsync(Guid cardId, CreateCardDiscussionRequest request,
        GitHubReviewPickup? pickup, CancellationToken ct)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Body))
            throw new ValidationException(nameof(CreateCardDiscussionRequest.Body), "Comment body is required.");

        var body = request.Body.Trim();
        if (body.Length > MaxBodyLength)
        {
            throw new ValidationException(
                nameof(CreateCardDiscussionRequest.Body),
                $"Comment body must be at most {MaxBodyLength} characters.");
        }

        var author = string.IsNullOrWhiteSpace(request.Author) ? null : request.Author.Trim();
        if (author is { Length: > MaxAuthorLength })
        {
            throw new ValidationException(
                nameof(CreateCardDiscussionRequest.Author),
                $"Author must be at most {MaxAuthorLength} characters.");
        }

        var card = await EnsureCardExistsAsync(cardId, ct);
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var comment = new CardComment
        {
            Id = Guid.NewGuid(),
            CardId = card.Id,
            Body = body,
            Author = author,
            Origin = CardCommentOrigin.Antiphon,
            CreatedAt = now,
            Card = card
        };

        if (pickup != null)
        {
            pickup.CommentId = comment.Id;
            pickup.Disposition = ReviewPickupDisposition.Reported;
        }
        _store.AddComment(comment);
        await _work.SaveAsync(ct);
        await _eventBus.PublishToAllAsync("BoardChanged", new { boardId = card.BoardId }, ct);
        return ToDto(comment);
    }

    private async Task<Card> EnsureCardExistsAsync(Guid cardId, CancellationToken ct)
    {
        return await _store.FindCardAsync(cardId, ct)
            ?? throw new NotFoundException(nameof(Card), cardId);
    }

    private static CardDiscussionCommentDto ToDto(CardComment comment) =>
        new(
            comment.Id,
            comment.CardId,
            comment.Body,
            comment.Author,
            comment.Origin,
            comment.ExternalCommentId,
            comment.ExternalUrl,
            comment.CreatedAt,
            comment.SyncedAt);
}
