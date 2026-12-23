export interface Bug {
  id: string
  /** What a person sees go wrong. */
  what: string
  /** What the fix would do. */
  fix: string
  /** Where, for whoever fixes it. */
  where: string
}

/** Faults found while taking the pictures. Each was checked in the code, or measured, on 2026-12-22. None is fixed yet. */
export const BUGS: { group: string; bugs: Bug[] }[] = [
  {
    group: 'On a phone',
    bugs: [
      { id: 'phone-menu', what: 'You cannot open the menu. Its button is past the right edge of the screen, and so is your user menu.', fix: 'Keep the menu button on screen; move “Report bug” into the menu.', where: 'shared/Layout.tsx' },
      { id: 'phone-approve', what: 'On a workflow waiting for approval, “Send to Agent” and “Add Comment” are off screen.', fix: 'Stack the bar on small screens.', where: 'features/gate/GateActionBar.tsx, PromptBar.tsx' },
      { id: 'phone-post', what: 'The bar that posts your replies to findings is 707px wide on a 390px screen, so part of it is out of reach.', fix: 'Wrap the bar.', where: 'features/review/run/findings/SubmitBar.tsx' },
      { id: 'phone-wide', what: '22 of the 59 phone stories run off the edge, among them the review runs list, Agents, Channels, Schedules, Settings, People and Costs.', fix: 'Scroll wide tables inside their own box, or show rows as cards.', where: 'one table on each page' },
    ],
  },
  {
    group: 'On any screen',
    bugs: [
      { id: 'menu-cut', what: 'The top menu wraps to two rows and both are cut off on most laptops.', fix: 'Group the links until the new menu is chosen.', where: 'shared/Layout.tsx' },
      { id: 'agent-names', what: 'Agent names are cut to “pay...” or vanish, because the labels beside them do not shrink.', fix: 'Put the name on its own line.', where: 'features/agents/AgentsPage.tsx' },
      { id: 'initials', what: 'In the review runs list, “via @release-train” is drawn over the author’s initials.', fix: 'Give them separate space.', where: 'features/review/runs/RunSections.tsx' },
      { id: 'tick', what: 'Sending a review back or closing it shows the same green tick as approving it.', fix: 'Use a different icon for each decision.', where: 'features/review/run/GatePanel.tsx' },
      { id: 'overdue', what: 'A card that is days late says only “due”.', fix: 'Say “overdue 2d”.', where: 'features/board/boardVisuals.ts' },
    ],
  },
  {
    group: 'Buttons and links that mislead',
    bugs: [
      { id: 'silent', what: 'If Cancel, Escalate or Retry fails on a blocked question, nothing tells you.', fix: 'Show the reason on the card.', where: 'features/delegations/BlockedQuestionCard.tsx' },
      { id: 'lost-text', what: 'The move window closes before the server answers. If the move fails, the reason you typed is gone.', fix: 'Close it only when the move worked.', where: 'features/board/MoveMenu.tsx' },
      { id: 'revoke', what: 'One click on Revoke kills an API key, with no “are you sure”.', fix: 'Ask first, and name the key.', where: 'features/credentials/CredentialsPage.tsx, features/byoa/ByoaKeysPage.tsx' },
      { id: 'dead-links', what: '“See incidents” and “Open conversation” on an agent lead to addresses the app does not have, and an unknown address shows an empty page.', fix: 'Point them at real pages, and add a “not found” page.', where: 'features/agents/SessionTranscriptPanel.tsx, StandingSessionRecovery.tsx, App.tsx' },
      { id: 'operator', what: 'Reordering a card records the editor as “operator”, whoever did it.', fix: 'Record the signed-in person.', where: 'features/board/MoveMenu.tsx' },
    ],
  },
  {
    group: 'Messages that are wrong',
    bugs: [
      { id: 'no-channels', what: 'When Channels fails to load, it says there are no channels.', fix: 'Say it failed, with a Retry button.', where: 'features/channels/ChannelsPage.tsx' },
      { id: 'retry-words', what: 'One place says a failed reply “is retried”; another says it “is not retried on its own”.', fix: 'Find out which is true and say it in both.', where: 'features/review/run/findings/SubmitBar.tsx, FindingDetail.tsx' },
      { id: 'object', what: 'The history of a trigger rule prints “[object Object]” for the notify setting.', fix: 'Show the setting in words.', where: 'features/review/triggers/useTriggerPolicy.ts' },
    ],
  },
]

export const ALL_BUGS = BUGS.flatMap((g) => g.bugs)
export const bugKey = (b: Bug) => `fix-${b.id}`
export const FIX_CHOICES = ['Fix it', 'Leave it']
