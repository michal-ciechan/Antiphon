using System.Runtime.InteropServices;
using Shouldly;
using TUnit.Core;
using TUnit.Core.Exceptions;

namespace Antiphon.Agents.Pty.Tests;

/// <summary>
/// CARD-0030's CI-runnable half: the platform fact the whole diagnosis rests on, pinned against a
/// real JS peer on the real ConPTY path, with no Claude and no model turns.
///
/// <para><b>The fact.</b> A pseudoconsole is served by a conhost, and which conhost decides whether
/// <c>ESC[200~</c>/<c>ESC[201~</c> reach the child at all. The inbox
/// <c>%SystemRoot%\System32\conhost.exe</c> (10.0.19041.1 on this machine) <b>strips them</b>; the
/// redistributable ConPTY that ships with VS Code, the JetBrains IDEs and Windows Terminal
/// (conpty.dll + OpenConsole.exe) <b>delivers them</b>. Same write, same body, same peer.</para>
///
/// <para><b>Why it matters.</b> CARD-0027 concluded "bracketed paste is not the discriminator"
/// because a wrapped body and an unwrapped one lost identically — but both arms ran on the inbox
/// conhost, where the wrapped arm was silently unwrapped before the TUI saw it. It compared
/// unwrapped against unwrapped. With the markers actually delivered, real Claude takes 86 KB in one
/// write without losing a byte (<see cref="PtyPasteMarkerExperiments"/>, headed).</para>
///
/// <para><b>If the first test here goes RED</b>, the inbox conhost has learned to forward the
/// markers — which means the shipped spill-and-pointer ceilings are now costing us nothing but are
/// also no longer necessary, and the inline limits should be re-measured rather than left at 900
/// bytes. That is a good failure; read it, do not delete it.</para>
///
/// See <c>docs/investigations/2026-08-12-bracketed-paste-conhost-CARD-0030.md</c>.
///
/// <para><b>2026-11-29 correction.</b> What decides delivery is the CHILD's input mode: every host
/// forwards the markers to a client with <c>ENABLE_VIRTUAL_TERMINAL_INPUT</c> set and strips them
/// otherwise, and the inbox conhost on build 26300 forwards them too. Node sets the mode in raw mode
/// only from v24.2.0 / v22.17.0, so these tests refuse an older node rather than measure it.
/// See <c>docs/investigations/2026-11-29-paste-markers-follow-vt-input.md</c>.</para>
/// </summary>
[NotInParallel("Headed")]
[Category("Pty")]
[ParallelLimiter<ProcessSpawnLimit>]
public class PtyBracketedPasteContractTests
{
    private static void SkipIfUnavailable()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            throw new SkipTestException("ConPTY only on Windows");
        if (!NodeStdinProbe.NodeAvailable)
            throw new SkipTestException("no JS runtime (node.exe) on PATH");
        if (!File.Exists(NodeStdinProbe.ProbePath))
            throw new SkipTestException($"probe not staged at {NodeStdinProbe.ProbePath}");
        NodeStdinProbe.RequireVtInputRuntime();
    }

    internal const string InboxForwardsMarkersReason =
        "Inbox conhost on Windows build 26300+ forwards bracketed-paste markers to a VT-input client; this pins the older stripping conhost.";

    /// <summary>
    /// The inbox path (Porta.Pty → kernel32 <c>CreatePseudoConsole</c> → <c>%SystemRoot%\System32\
    /// conhost.exe</c>): what we write as a paste reaches the child as plain typing. Asserted on the
    /// child's own first bytes, because a line count cannot tell a delivered marker from a stripped
    /// one.
    ///
    /// <para>Was <c>The_production_pty_delivers_no_bracketed_paste_markers</c>, and the rename is the
    /// point (CARD-0045): since CARD-0037 step 3 "production" on this deployment is the <em>modern</em>
    /// backend, which delivers the markers — so a test named for production, inheriting
    /// <c>ANTIPHON_PTY_BACKEND</c>, asserted the opposite of the thing it was measuring the moment
    /// anyone launched the suite from an Antiphon-spawned shell. It pins the fallback, and now says
    /// so and declares it.</para>
    /// </summary>
    [Test]
    public async Task The_inbox_conhost_delivers_no_bracketed_paste_markers()
    {
        SkipIfUnavailable();
        if (Environment.OSVersion.Version.Build >= FakeClaudeContractTests.InboxConhostChangedBuild)
            throw new SkipTestException(InboxForwardsMarkersReason);
        await using var probe = await NodeStdinProbe.StartAsync(
            chunkLog: false, decset2004: true, backend: "inbox");
        probe.Runner.Backend!.Backend.ShouldBe(
            PtyBackend.InboxConhost,
            "this test pins the marker-stripping fallback and must declare it, not inherit it");

        var result = await probe.DeliverAsync(NodeStdinProbe.MarkedBodyOfBytes(300));

        result.MissingCount.ShouldBe(0, "the body itself must still arrive whole");
        result.HasPasteStart.ShouldBeFalse(
            "the inbox conhost strips ESC[200~ from written input. If this is now FALSE-failing, the "
            + "platform has changed: re-measure the inline ceilings, they were sized for a TUI that "
            + "never sees a paste. Body head was: " + result.HeadHex);
        result.HasPasteEnd.ShouldBeFalse("ESC[201~ is stripped by the same parser");
        result.HeadHex.ShouldNotStartWith("1b5b3230307e", customMessage:
            "1b5b3230307e is ESC[200~ — it must not be at the head of what the child received");
    }

    /// <summary>
    /// The inbox conhost on current Windows (measured on build 26300, conhost 10.0.26100.10068)
    /// treats the markers like OpenConsole does: a client with <c>ENABLE_VIRTUAL_TERMINAL_INPUT</c>
    /// set receives them unchanged (microsoft/terminal#15155, #18094). Paste delivery no longer
    /// depends on the backend, only on the child's input mode; the inbox inline ceilings were sized
    /// for the stripping conhost and are worth re-measuring here.
    /// See <c>docs/investigations/2026-11-29-paste-markers-follow-vt-input.md</c>.
    /// </summary>
    [Test]
    public async Task The_inbox_conhost_on_current_windows_delivers_the_markers_to_a_vt_input_client()
    {
        SkipIfUnavailable();
        if (Environment.OSVersion.Version.Build < FakeClaudeContractTests.InboxConhostChangedBuild)
            throw new SkipTestException("older inbox conhost strips the markers; the test above pins that");
        await using var probe = await NodeStdinProbe.StartAsync(
            chunkLog: false, decset2004: true, backend: "inbox");
        probe.Runner.Backend!.Backend.ShouldBe(PtyBackend.InboxConhost, "this test pins the inbox backend");

        var result = await probe.DeliverAsync(NodeStdinProbe.MarkedBodyOfBytes(300));

        result.MissingCount.ShouldBe(0, "the body must arrive whole");
        result.HasPasteStart.ShouldBeTrue(
            "the current inbox conhost forwards ESC[200~ to a VT-input client. Head was: " + result.HeadHex);
        result.HasPasteEnd.ShouldBeTrue("and ESC[201~ closes it");
        result.HeadHex.ShouldStartWith("1b5b3230307e", customMessage: "the delivery must START with ESC[200~");
    }

    /// <summary>
    /// The transport half of re-measuring the inbox ceilings on build 26300+: bodies from just past
    /// one read chunk up to the modern single-write envelope, through the production write path, on
    /// both backends. Each must arrive whole and inside its markers, so the inbox conhost now hands
    /// a VT-input TUI the same paste the modern backend does. What the receiving TUI then keeps was
    /// measured against real Claude only on the modern backend (<see cref="PtyPasteMarkerExperiments"/>);
    /// the inbox ceilings in DelegationSettings stay until that run is repeated on the inbox backend.
    /// </summary>
    [Test]
    [Arguments("inbox")]
    [Arguments("modern")]
    public async Task Envelope_sized_pastes_arrive_whole_and_marked_on_current_windows(string backend)
    {
        SkipIfUnavailable();
        if (Environment.OSVersion.Version.Build < FakeClaudeContractTests.InboxConhostChangedBuild)
            throw new SkipTestException("older inbox conhost strips the markers; the test above pins that");
        if (backend == "modern" && !ConPtyRedistributable.TryLocate(out _, out var why))
            throw new SkipTestException("no shipped modern pair: " + why);

        await using var probe = await NodeStdinProbe.StartAsync(chunkLog: false, decset2004: true, backend: backend);
        probe.Runner.Backend!.Backend.ShouldBe(backend == "inbox" ? PtyBackend.InboxConhost : PtyBackend.ModernConPty);

        foreach (var size in new[] { 1_350, 4_096, 16_384, 43_200, 86_400 })
        {
            var lines = size / 27; // MarkedBodyOfBytes writes 27-byte lines
            var result = await probe.DeliverAsync(NodeStdinProbe.MarkedBodyOfBytes(size), timeout: TimeSpan.FromSeconds(60));
            Console.WriteLine($"ENVELOPE backend={backend} size={size} chunks={result.Chunks} turns={result.Turns} {result}");
            result.MissingCount.ShouldBe(0, $"{size} bytes on {backend}: {result}");
            result.LinesSeen.ShouldBe(lines, $"{size} bytes on {backend}: the tail must arrive too. {result}");
            result.HasPasteStart.ShouldBeTrue($"{size} bytes on {backend}: ESC[200~ must open the paste. Head: {result.HeadHex}");
            result.HasPasteEnd.ShouldBeTrue($"{size} bytes on {backend}: ESC[201~ must close it");
        }
    }

    /// <summary>
    /// The same write through a modern pseudoconsole: the markers arrive, unchanged, wrapping the
    /// body. This is the whole difference between our delivery and a terminal's paste, and it is
    /// one binary away — not a property of ConPTY, Windows, or the body.
    /// </summary>
    [Test]
    public async Task A_modern_conpty_delivers_the_markers_unchanged()
    {
        SkipIfUnavailable();
        var redist = ConPtyHost.FindRedistConPty();
        if (redist is null)
            throw new SkipTestException(
                "no redistributable conpty.dll on this machine (VS Code / JetBrains IDEs ship one "
                + "next to OpenConsole.exe)");

        var result = await ConPtyProbe.RunAsync(
            redist, PtyInputEncoding.EncodeBody(NodeStdinProbe.MarkedBodyOfBytes(300)));

        result.MissingCount.ShouldBe(0, "the body must arrive whole here too");
        result.HasPasteStart.ShouldBeTrue(
            "a modern OpenConsole forwards ESC[200~ to the client. Head was: " + result.HeadHex);
        result.HasPasteEnd.ShouldBeTrue("and ESC[201~ closes it");
        result.HeadHex.ShouldStartWith("1b5b3230307e", customMessage: "the delivery must START with ESC[200~");
        result.TailHex.ShouldEndWith("1b5b3230317e", customMessage: "and END with ESC[201~");
    }
}
