namespace Antiphon.Server.Domain.Enums;

/// <summary>How the name on a card's history row is known (GitHub #376).</summary>
public enum CardActorKind
{
    /// <summary>The caller sent the name; nothing checked it.</summary>
    SelfReported = 0,

    /// <summary>The person was signed in when they made the change.</summary>
    SignedIn = 1,

    /// <summary>Antiphon made the change by itself.</summary>
    System = 2,
}
