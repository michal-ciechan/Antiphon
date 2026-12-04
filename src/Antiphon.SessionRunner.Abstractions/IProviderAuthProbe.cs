using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

// Moved verbatim from ClaudeAuthProbe.cs (Herdr/Codex extraction slice 15): the Codex auth probe
// (src/Antiphon.SessionRunner.Codex) implements it too.

/// <summary>
/// CARD-0628 D-7. Answers "is this provider's CLI signed in inside the runner's own state?" for the
/// <see cref="PhoneHomeOperation.ProviderAuth"/> operation and the launch-time backstop.
/// </summary>
public interface IProviderAuthProbe
{
    Task<RunnerProviderAuthDto> ProbeAsync(string provider, CancellationToken ct);
}
