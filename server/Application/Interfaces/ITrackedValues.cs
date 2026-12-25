namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9: an opaque snapshot of one tracked entity's current column values.
/// The queue captures it before a send and restores it when that send fails.
/// </summary>
public interface ITrackedValues;
