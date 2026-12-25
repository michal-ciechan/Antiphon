namespace Antiphon.Server.Application.Services;

internal static class DelegationReportIdentity
{
    internal static string Short(Guid id) => id.ToString("N")[..8];
}
