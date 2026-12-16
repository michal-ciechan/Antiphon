namespace Antiphon.Server.Application.Review;

/// <summary>Non-nullable usage totals must stay in range even when a provider or stored execution supplied bad counts.</summary>
internal static class ReviewTokenCount
{
    internal static long Add(long total, long count) =>
        count <= 0 ? total : count > long.MaxValue - total ? long.MaxValue : total + count;
}
