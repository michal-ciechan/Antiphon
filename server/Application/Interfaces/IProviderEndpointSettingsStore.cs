namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the API-key read behind <c>ProviderEndpointSettings.MissingKeyWarningsAsync</c>.
/// </summary>
public interface IProviderEndpointSettingsStore
{
    /// <summary>
    /// The names among <paramref name="names"/> that exist as a global key or as a key of <paramref name="projectId"/>
    /// (untracked; a name appears once per row that has it).
    /// </summary>
    Task<List<string>> ReadPresentKeyNamesAsync(List<string> names, Guid? projectId, CancellationToken ct);
}
