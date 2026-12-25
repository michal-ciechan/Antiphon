using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0824 S1c (T-D-4). One preparation's lease decision. <see cref="Recorded"/> is true when it is (or was just
/// saved as) that preparation's <see cref="AgentTaskEventType.WorkspaceSlotDecision"/> event, written at <see cref="At"/>.
/// </summary>
public sealed record WorkspaceSlotDecision(bool Slot, string Reason, bool Recorded = false, DateTime? At = null);
