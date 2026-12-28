using TUnit.Core.Interfaces;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// CARD-2819 measured these isolated phone-home hosts at four workers.
/// Processor-width overlap times out the five-minute IHost build.
/// </summary>
public sealed class PhoneHomeQueueLimit : IParallelLimit
{
    public int Limit => 4;
}
