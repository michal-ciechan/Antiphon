# CARD-2742 S1 overflow controls

Unbound candidates for [S1](../plans/2026-12-25-card-2742-typed-brief-recovery-plan.md#verification-design).
Original Code owner `b39636fe-8f20-491c-8b22-b8f44c1e9a7d`, repair `62bd6f9c-622b-4627-9523-577a4cb66b6f`.
The plan assigns no PC IDs. All candidates await binding to a confirmed SourceLanding.
Use the exact method below with `/*/*/Class/Method`. Each needs an assertion failure,
exact restoration and a clean pass. Ordinary checkpoint results give no mutation credit.

| Change to bind | Exact method in C2742OverflowedComposerTests (Antiphon.Agents.Pty.Tests) | Expected failure |
|---|---|---|
| Omit the overflow arm in Observe | C2742_Final_d88c021e_screen_reads_clear_with_an_occupied_box | Unknown on frame 12 |
| Omit the known-dialog veto in that arm | C2742_Overflowed_body_under_a_dialog_is_not_clear | Clear on an indented warning |
| Omit the indentation test or, separately, the prompt-glyph test | C2742_Rows_without_the_composer_indent_stay_unknown | Accepts conversation or a prompt |
| Omit the upper-rule veto | C2742_Rows_without_the_composer_indent_stay_unknown | Accepts the indented rule |
| Omit the slash suggestion veto | C2742_Overflowed_body_above_a_slash_palette_is_not_clear | Clear over highlighted /clear |
| Omit the three-row minimum | C2742_Overflow_requires_three_non_blank_indented_rows | Accepts two rows |

| Change to bind | Exact class and method | Expected failure |
|---|---|---|
| Omit the overflow fallback in TryReadComposerRegion | C2742OverflowRecoveryTests.C2742_Interrupted_overflowed_composer_presses_enter_only | No Enter |
| Omit the overflow refusal in CheckDialogInput | ClaudeDialogInputGuardTests.C2742_Overflowed_composer_admits_only_a_single_enter | Body written |
| Allow two carriage returns in RefusesOverflowInput | ClaudeDialogInputGuardTests.C2742_Overflowed_composer_admits_only_a_single_enter | Double Enter written |
| Omit the overflow marker on the Clear observation | ClaudeDialogInputGuardTests.C2742_Overflowed_composer_admits_only_a_single_enter | Body written |
| Omit the queue overflow hold | C2742OverflowRecoveryTests.C2742_Never_typed_row_cannot_append_to_an_overflowed_draft | WithholdCount zero |
| Ignore overflow at send-now admission | C2742OverflowRecoveryTests.C2742_Send_now_reports_an_overflowed_draft_as_screen_unknown | Raw observation-unknown |
| Include the waiting note in recovery | C2742OverflowRecoveryTests.C2742_Only_the_typed_draft_is_confirmed_when_a_new_note_waits_in_the_same_batch | Extra Enters or waiting note loses Pending |

The recovery methods belong to `Antiphon.Server.SessionQueue.Tests`. The guard methods belong
to `Antiphon.SessionRunner.Tests`.
