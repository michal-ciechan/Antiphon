using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>Who a card change is recorded under, and how that is known (GitHub #376).</summary>
internal readonly record struct CardActor(string? Name, CardActorKind Kind)
{
    /// <summary>Antiphon itself: a sweep, the tracker sync or the diagnoser.</summary>
    public static CardActor System(string name) => new(name, CardActorKind.System);

    /// <summary>The signed-in person when there is one, whatever name was sent; else the sent name as sent.</summary>
    public static CardActor Caller(string? signedInAs, string? sent) => string.IsNullOrWhiteSpace(signedInAs)
        ? new(string.IsNullOrWhiteSpace(sent) ? null : sent.Trim(), CardActorKind.SelfReported)
        : new(signedInAs.Trim(), CardActorKind.SignedIn);

    /// <summary>What to store beside the name: nothing when there is no name.</summary>
    public CardActorKind? StoredKind => string.IsNullOrWhiteSpace(Name) ? null : Kind;
}
