using Shouldly;
using TUnit.Core;

namespace Antiphon.Agents.Pty.Tests;

/// <summary>
/// The node versions whose <c>setRawMode(true)</c> turns <c>ENABLE_VIRTUAL_TERMINAL_INPUT</c> on
/// (nodejs/node#58358: v24.2.0 and the v22.17.0 backport). Below them every console host strips the
/// paste markers, so <see cref="NodeStdinProbe.RequireVtInputRuntime"/> refuses to run a marker test.
/// </summary>
public class NodeVtInputVersionTests
{
    [Test]
    [Arguments("20.18.1", false)]
    [Arguments("22.12.0", false)]
    [Arguments("22.16.0", false)]
    [Arguments("22.17.0", true)]
    [Arguments("23.11.0", false)]
    [Arguments("24.0.2", false)]
    [Arguments("24.1.0", false)]
    [Arguments("24.2.0", true)]
    [Arguments("24.22.3", true)]
    [Arguments("25.0.0", true)]
    public void Raw_vt_input_starts_at_24_2_and_22_17(string version, bool expected) =>
        NodeStdinProbe.SetsVtInputInRawMode(Version.Parse(version)).ShouldBe(expected, version);
}
