namespace Antiphon.Server.Domain.Enums;

/// <summary>GitHub #183: where an ask is. Only an open ask can be answered; the others are history.</summary>
public enum AskState
{
    Open,
    Answered,
    Expired,
    Cancelled,
}
