using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Services;
using Antiphon.Tests.Agents;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0292 S2: the matcher is conservative on purpose — both literals, or it is not this menu.
/// A miss degrades to today's behaviour; a false positive costs one Esc (a measured no-op on an
/// idle empty composer).
/// </summary>
[Category("Unit")]
public class RemoteControlMenuScreenTests
{
    private const string IncidentScreen =
        """
        > /remote-control

        > /rename Antiphon
          |_ Session renamed to: Antiphon

        ------------------------------------------------------------------ Antiphon -

          Remote Control

          This session is available in the Claude mobile app and at
          https://claude.ai/code/session_SYNTHETIC_C514_FIXTURE.

            Disconnect this session
            Show QR code  Scan with your phone to open this session
          > Continue

          Enter to select . Esc to continue
        """;

    [Test]
    public void Incident_screen_is_the_management_menu() =>
        RemoteControlMenuScreen.IsPresent(IncidentScreen).ShouldBeTrue();

    [Test]
    public void Fake_adapter_menu_fixture_matches() =>
        RemoteControlMenuScreen.IsPresent(FakeAgentProtocolAdapter.RemoteControlMenuScreenText)
            .ShouldBeTrue();

    [Test]
    public void Trust_dialog_is_not_the_menu() =>
        RemoteControlMenuScreen.IsPresent(
                "Is this a project you created or one you trust?\n1. Yes, I trust this folder")
            .ShouldBeFalse();

    [Test]
    public void Plain_composer_is_not_the_menu() =>
        RemoteControlMenuScreen.IsPresent("> ").ShouldBeFalse();

    [Test]
    public void Armed_marker_scrollback_is_not_the_menu() =>
        RemoteControlMenuScreen.IsPresent("remote-control is active\n> ")
            .ShouldBeFalse();

    [Test]
    public void Heading_alone_is_too_generic() =>
        RemoteControlMenuScreen.IsPresent("Remote Control\nthis session is available")
            .ShouldBeFalse();

    [Test]
    public void Disconnect_without_the_footer_is_not_enough() =>
        RemoteControlMenuScreen.IsPresent("Disconnect this session\nShow QR code")
            .ShouldBeFalse();

    [Test]
    public void Footer_without_disconnect_is_not_enough() =>
        RemoteControlMenuScreen.IsPresent("Enter to select . Esc to continue")
            .ShouldBeFalse();

    [Test]
    public void Null_or_empty_is_absent()
    {
        RemoteControlMenuScreen.IsPresent(null).ShouldBeFalse();
        RemoteControlMenuScreen.IsPresent("").ShouldBeFalse();
    }

    [Test]
    public void C514_Reordered_help_and_prose_are_not_actionable()
    {
        RemoteControlMenuScreen.IsPresent(
            "Esc to continue\nContinue\nShow QR code\nDisconnect this session\nRemote Control")
            .ShouldBeFalse();
        RemoteControlMenuScreen.IsPresent(
            "help: Remote Control disconnect this session and Esc to continue")
            .ShouldBeFalse();
        RemoteControlMenuScreen.Classify(
            "The docs mention Remote Control and Disconnect this session in passing.")
            .IsPresent.ShouldBeFalse();
    }

    [Test]
    public void C514_Partial_menu_is_only_a_remnant()
    {
        var classification = RemoteControlMenuScreen.Classify(
            "Remote Control\nDisconnect this session\nShow QR code");
        classification.IsPresent.ShouldBeFalse();
        classification.HasRemnant.ShouldBeTrue();
        classification.IsClear.ShouldBeFalse();
    }

    [Test]
    public void C514_Sanitized_menu_shapes_replay_fragmented_and_clear()
    {
        var menu0514 =
            """
                      Remote Control

                      This session is available in the Claude mobile app and at
                      https://claude.ai/code/session_SYNTHETIC_C514_FIXTURE.

                        Disconnect this session
                        Show QR code  Scan with your phone to open this session
                      > Continue

                      Enter to select . Esc to continue
            """;
        RemoteControlMenuScreen.IsPresent(menu0514).ShouldBeTrue();
        RemoteControlMenuScreen.IsPresent(IncidentScreen).ShouldBeTrue();
        RemoteControlMenuScreen.Classify("> ").IsClear.ShouldBeTrue();
        RemoteControlMenuScreen.HasRemnant("Disconnect this session").ShouldBeTrue();
        RemoteControlMenuScreen.IsPresent("Disconnect this session").ShouldBeFalse();
    }

    // Claude Code 2.1.346 (orchestrator wedge, 2026-12-14): the footer became
    // "↑/↓ to navigate · enter to select · esc to close". Reconstructed from the runner's ANSI log.
    private const string Cli2346Screen =
        """
        > /remote-control

        ──────────────────────────────────────────── Antiphon-Orchestrator ─
          Remote Control

          This session is available in the Claude mobile app and at https://claude.ai/code/session_SYNTHETIC_FIXTURE.

            Disconnect this session
            Show QR code  Scan with your phone to open this session
          > Continue

          ↑/↓ to navigate · enter to select · esc to close
        """;

    // The same menu painted before the bridge connects: a "/rc connecting…" status line and no
    // Show QR row yet.
    private const string Cli2346ConnectingScreen =
        """
        ──────────────────────────────────────────── Antiphon-Orchestrator ─
          Remote Control

          /rc connecting…

            Disconnect this session
          > Continue

          ↑/↓ to navigate · enter to select · esc to close
        """;

    [Test]
    public void Cli2346_esc_to_close_footer_is_the_menu_and_allows_dismiss()
    {
        RemoteControlMenuScreen.IsPresent(Cli2346Screen).ShouldBeTrue();
        ClaudeRemoteControlMenu.AllowsDismiss(Cli2346Screen).ShouldBeTrue();
        RemoteControlMenuScreen.IsPresent(Cli2346ConnectingScreen).ShouldBeTrue();
        ClaudeRemoteControlMenu.AllowsDismiss(Cli2346ConnectingScreen).ShouldBeTrue();
    }

    [Test]
    public void Old_footer_still_allows_dismiss()
    {
        ClaudeRemoteControlMenu.AllowsDismiss(IncidentScreen).ShouldBeTrue();
        ClaudeRemoteControlMenu.AllowsDismiss(IncidentScreen.Replace("Esc to continue", "ESC TO CONTINUE"))
            .ShouldBeTrue();
    }

    [Test]
    public void Cli2346_footer_is_case_insensitive_and_needs_no_nav_prefix()
    {
        var bare = Cli2346Screen.Replace("↑/↓ to navigate · enter to select · esc to close", "Esc to close");
        RemoteControlMenuScreen.IsPresent(bare).ShouldBeTrue();
        ClaudeRemoteControlMenu.AllowsDismiss(bare).ShouldBeTrue();
    }

    [Test]
    public void Cli2346_partial_or_reordered_menu_is_never_dismiss_authority()
    {
        // No footer painted yet: remnant only.
        var noFooter = Cli2346Screen.Replace("↑/↓ to navigate · enter to select · esc to close", "");
        var partial = RemoteControlMenuScreen.Classify(noFooter);
        partial.IsPresent.ShouldBeFalse();
        partial.HasRemnant.ShouldBeTrue();
        ClaudeRemoteControlMenu.AllowsDismiss(noFooter).ShouldBeFalse();

        // Footer not on the last line (something painted below it): not dismissable.
        ClaudeRemoteControlMenu.AllowsDismiss(Cli2346Screen + "\n> typed draft").ShouldBeFalse();

        // Reordered rows with the new footer.
        RemoteControlMenuScreen.IsPresent(
                "esc to close\nContinue\nShow QR code\nDisconnect this session\nRemote Control")
            .ShouldBeFalse();

        // Missing Show QR without the connecting status line stays incomplete.
        var noQr = Cli2346Screen.Replace("Show QR code  Scan with your phone to open this session", "");
        RemoteControlMenuScreen.IsPresent(noQr).ShouldBeFalse();
        ClaudeRemoteControlMenu.AllowsDismiss(noQr).ShouldBeFalse();
    }

    [Test]
    public void Generic_esc_to_close_chrome_alone_is_not_a_remnant()
    {
        RemoteControlMenuScreen.Classify("Select model\n↑/↓ to navigate · enter to select · esc to close")
            .IsClear.ShouldBeTrue();
    }
}
