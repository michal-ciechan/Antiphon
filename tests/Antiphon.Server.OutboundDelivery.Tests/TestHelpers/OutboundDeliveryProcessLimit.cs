using TUnit.Core.Interfaces;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// Independent process tests in this assembly share one lane and run side by side up to
/// <see cref="Degree"/> (<c>ProcessorCount / 2</c>, clamped to 1–4). The shared
/// <see cref="ProcessSpawnLimit"/> stays at 1 so other assemblies do not co-schedule pty tests.
/// Queue-to-adapter tests keep their in-test scenario fan-out and do not run beside each other.
/// </summary>
public sealed class OutboundDeliveryProcessLimit : IParallelLimit
{
    public static int Degree { get; } = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);

    public int Limit => Degree;
}
