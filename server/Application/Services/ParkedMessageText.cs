using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>What "Send now" would answer at this moment. Only <see cref="Accepts"/> lets the text advise it.</summary>
internal enum SendNowState
{
    /// <summary>Nobody asked, or the terminal gave no answer in time. The text must not guess.</summary>
    Unknown,
    Accepts,
    NotRunning,
    DialogOpen,
    GrokInTurn,
    SomebodysText,
    NoInputBox,
    CompactTyped,

    /// <summary>The whole text is in the transcript. "Send now" would only mark it as sent.</summary>
    Arrived,

    /// <summary>As <see cref="Arrived"/>, but another message of the session has the same text, and the prompt can be that one.</summary>
    MaybeArrived,

    /// <summary>Refused for something that a person sees only in the session.</summary>
    Refused,
}

/// <param name="Why">The refusal in a few words, for the page of a lost message. Null if it accepts.</param>
internal readonly record struct SendNowAnswer(SendNowState State, string? Why = null);

internal sealed record ParkedMessageView(string Text, bool CanSend);

/// <summary>
/// CARD-2837: why a message is parked and what a person can do now. The queue and the attention list show the same sentence.
/// It names no number of tries: several ways to park a row fill its count up, a cycle that only presses Enter is counted too,
/// and an attempt that failed before the first byte keeps its charge, so no row proves how often it was typed.
/// </summary>
internal static class ParkedMessageText
{
    /// <summary>The text without a look at the terminal.</summary>
    internal static ParkedMessageView Write(ParkedRow row) =>
        Write(row.Verdict, row.Session == SessionStatus.Running ? SendNowState.Unknown : SendNowState.NotRunning);

    internal static ParkedMessageView Write(DeliveryVerdict? verdict, SendNowState state) => verdict switch
    {
        _ when state == SendNowState.Arrived => new("It arrived after all. You can delete it here.", false),
        _ when state == SendNowState.MaybeArrived => new(Unproven(verdict, "the agent") + LookFirst, false),
        // A submitted or forbidden body must not be typed again.
        DeliveryVerdict.Mismatched => new("It arrived with extra or different text. Check the session before deleting it here.", false),
        DeliveryVerdict.Truncated => new("Only a part of it arrived. Delete it, and send what is missing as a new message.", false),
        DeliveryVerdict.ForbiddenBody => new("The queue does not type this into the agent. Delete it.", false),
        _ => new(state switch
        {
            SendNowState.Accepts => Unproven(verdict, "the agent") + "It will not be sent again by itself. Send it now, or delete it.",
            SendNowState.NoInputBox =>
                "Held back: no input box in the terminal. Send it when the box is back, or delete it if it already arrived.",
            SendNowState.DialogOpen =>
                "Held back: a menu or a dialog is open in the terminal. Send it when that is closed, or delete it if it already arrived.",
            SendNowState.SomebodysText =>
                "Held back: other text stands in the terminal. Send it when the box is empty, or delete it if it already arrived.",
            SendNowState.GrokInTurn =>
                Unproven(verdict, "Grok") + "Grok is busy: wait, then send it, or delete it if it arrived.",
            SendNowState.NotRunning =>
                Unproven(verdict, "the agent") + "The session is not running: send it when it runs again, or delete it if it arrived.",
            SendNowState.CompactTyped =>
                Unproven(verdict, "the agent") + "It cannot be sent twice: look at the session, then delete it.",
            _ => Unproven(verdict, "the agent") + LookFirst,
        }, state == SendNowState.Accepts),
    };

    private const string LookFirst = "It will not be sent again by itself. Look at the session first.";

    // Without a verdict the last attempt was interrupted, or the way to the terminal failed: maybe nothing was typed.
    private static string Unproven(DeliveryVerdict? verdict, string who) =>
        verdict is null ? $"Nothing shows that {who} got it. " : $"Typed, but nothing shows that {who} got it. ";
}
