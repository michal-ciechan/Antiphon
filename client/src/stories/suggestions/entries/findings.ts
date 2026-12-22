import type { Suggestion } from '../registry'

const TAB = 'review-findings-tab--'

export default [
  {
    id: 'findings-groups', area: 'Findings and decisions', title: 'Findings grouped by what they mean',
    asked: 'Group them by what it means, keep the amount of information on the left, and show a count and a link for the findings '
      + 'Antiphon threw away.',
    changed: [
      'Three groups: “Must fix” stops the merge, “Your call” does not, “For information” is small or was not posted.',
      'Every group says what it means and can be folded.',
      'Findings that already have an answer fold into one line with their numbers. It says when a reply did not reach GitHub.',
      'One line says how many Antiphon threw away. “See why” opens them with the reason for each.',
      'On a phone a finding opens under its own row, not at the bottom of the page.',
    ],
    needs: '“Must fix” means blockers. Teams that also stop on major ones need the server to say which findings block. The thrown-away '
      + 'count loads the whole list; the server should send the number.',
    stories: [
      { id: `${TAB}to-decide`, name: 'The Findings tab', height: 900 },
      { id: `${TAB}to-decide-on-phone`, name: 'On a phone', phone: true, with: 'phone-post', height: 900 },
    ],
    parts: ['Must fix, Your call, For information', 'What each group means, beside its name', 'Answered findings folded into one line',
      'Warning that a reply was not sent',
      'How many Antiphon threw away', 'Opens under its row on a phone'],
  },
  {
    id: 'finding-detail', area: 'Findings and decisions', title: 'A finding you can follow: what, why, the code, the change',
    asked: 'It is hard to follow with all the comments. Show what Antiphon found and why, both the harm and the code fault. The thread '
      + 'is the extended view. Keep the confidence number.',
    changed: [
      'Starts with what goes wrong for people, then what is wrong in the code, with the code.',
      'The suggested change sits beside the code when there is room.',
      '“93% sure” in place of “p 0.93”. Point at it for the other scores, the round and why it was posted.',
      'When a person disagrees, what each side says is side by side.',
      'The thread is one line with a count and the last reply. Click it for everything.',
      'Code words in titles look like code.',
    ],
    needs: 'The server sends one text for a finding. The harm and the code fault as two texts exist only in these stories; without them '
      + 'the whole text shows under “What goes wrong”.',
    stories: [
      { id: `${TAB}to-decide`, name: 'A finding nobody disputes', height: 1000 },
      { id: `${TAB}dispute-open`, name: 'A finding the author disputes', height: 1300 },
      { id: 'review-finding-detail--busy-thread', name: 'A long thread', height: 1100 },
      { id: 'review-finding-detail--on-phone', name: 'On a phone', phone: true, height: 950 },
    ],
    parts: ['What goes wrong, first', 'What is wrong in the code', 'Change beside the code', 'Why Antiphon looks for this',
      'Sure in percent', 'Both sides when somebody disagrees', 'Thread folded into one line'],
  },
  {
    id: 'decide-in-list', area: 'Findings and decisions', title: 'Rule on each finding in the list, then decide',
    asked: 'Put the decision list on the left, together with the findings list, with a quick way to hide findings that have a decision. '
      + 'Rule on each problem.',
    changed: [
      'Each row has “Fix” and “Let go”. A row you ruled on moves to “Decided”; open that line to see it or undo it.',
      'Letting a blocker go asks why: one click for the common reasons, or type your own.',
      'The decision sits on top of the list and adds up your rulings. Approve waits until every blocker has one.',
      '“To an agent” is beside “Send back”. The text says an approval also covers small later pushes.',
      'The author sees “Will fix” and “Disagree” in the same place.',
      'The right column is now one row on top: why a person is asked, checks and blast radius. The finding gets the width.',
    ],
    needs: 'Fix, Let go, Approve, Send back and Close use what the server has today, but a sent-back review starts a new bot round, and '
      + 'the rulings and the decision are two requests. New on the server: '
      + 'sending fixes to an agent, undo until merged, and keeping an approval after a small push. Those two buttons say “not built '
      + 'yet”. Letting a small finding go records “accepted risk”.',
    stories: [
      { id: `${TAB}to-decide`, name: 'Nothing ruled on yet', height: 1000 },
      { id: `${TAB}letting-blocker-go`, name: 'Letting a blocker go', height: 1000 },
      { id: `${TAB}ready-to-send-back`, name: 'Ready to send back', height: 1000 },
      { id: `${TAB}sent-back`, name: 'Sent back, with undo', height: 1000 },
      { id: `${TAB}as-author`, name: 'What the author sees', height: 1000 },
      { id: `${TAB}to-decide-on-phone`, name: 'On a phone', phone: true, with: 'phone-post', height: 900 },
    ],
    parts: ['Fix and Let go on each row', 'One-click reasons for a blocker', 'Decided findings fold away', 'Decision box that adds it up',
      'To an agent', 'Undo', 'Will fix and Disagree for the author',
      'Reasons, checks and blast radius in one row'],
  },
  {
    id: 'dispute-sides', area: 'Findings and decisions', title: 'A dispute: both sides, the code, and two answers',
    asked: 'Both sides and the code. The author may settle minor ones too. An open dispute stops the merge only if the finding blocks. '
      + 'When the author wins, suggest a rule change.',
    changed: [
      'Antiphon’s reasons and the person’s reasons are two columns above the code.',
      'It says whether the dispute stops the merge.',
      'Two answers: “Antiphon is right: fix it” or “Alice is right: drop it”.',
      'If the person is right, Antiphon offers a rule so it is not raised again. You can edit it first.',
      'The author gets the same two answers on a minor finding. On a bigger one it says who they are waiting for.',
    ],
    needs: 'Server rules: the author may settle a minor dispute (today a setting does this only for “by design” or “accepted risk”), '
      + 'and only blocking disputes stop the merge. '
      + 'Suggesting a rule from here is not saved yet; today Antiphon writes suggestions itself, after two dismissals.',
    stories: [
      { id: `${TAB}dispute-open`, name: 'A dispute, for the person who settles it', height: 1300 },
      { id: `${TAB}author-wins`, name: 'The author wins: suggest a rule', height: 1300 },
      { id: `${TAB}author-settles-minor`, name: 'A minor one, for the author', height: 1100 },
      { id: `${TAB}dispute-on-phone`, name: 'On a phone', phone: true, with: 'phone-post', height: 1000 },
    ],
    parts: ['Two columns', 'Says if it stops the merge', 'Two answers', 'Suggest a rule when the person wins', 'Author settles minor ones'],
  },
  {
    id: 'rule-changes', area: 'Findings and decisions', title: 'Rule changes: suggested, and merged over time',
    asked: 'There should be outstanding rule changes suggested for reviews. Do both: Antiphon opens the pull requests, and I can track what is '
      + 'suggested separately and see merged rule changes over time.',
    changed: [
      'Suggested, Merged and Not used are three tabs, so what is still open is never mixed with what is done.',
      'Suggested: “Needs you” first, then what Antiphon is moving by itself. It tests a change and opens the pull request without waiting. You '
        + 'can approve, edit or dismiss, or open the pull request early.',
      'Each change shows how far it is: suggested, tested, pull request, merged. Below are why, the change, and the disputes behind it.',
      'Merged: every change by month, with who merged it and how often people dismissed that check before and since.',
      'A chart shows how often people dismissed findings, week by week, with a mark where a change was merged.',
    ],
    needs: 'The server already writes the suggestions, tests them and opens the pull requests. New on the server: buttons to edit, dismiss or '
      + 'open early, the disputes with each change, when and by whom it was merged, and the dismissal counts before and since. It sends only the '
      + 'newest 100, and does not notice a pull request that somebody merges on GitHub. Also a place in the menu.',
    stories: [
      { id: 'review-suggested-rule-changes--waiting', name: 'Suggested', height: 800 },
      { id: 'review-suggested-rule-changes--merged', name: 'Merged over time', height: 720 },
      { id: 'review-suggested-rule-changes--on-phone', name: 'Suggested, on a phone', phone: true, height: 700 },
      { id: 'review-suggested-rule-changes--merged-on-phone', name: 'Merged, on a phone', phone: true, height: 800 },
    ],
    parts: ['Suggested and merged apart', 'How far each change is', 'Dismissal counts', 'Tried on old reviews', 'Disputes that led to it',
      'Before and since the merge', 'The weekly chart'],
  },
  {
    id: 'tick', area: 'Bugs', title: 'Only an approval gets the green tick',
    asked: 'Fix it: “Another round” and “Close” show the same green tick as approving.',
    changed: ['Approved keeps the green tick.', 'Another round is an orange arrow. Closed is a grey cross.',
      'The line on top of the box has the same colour.'],
    stories: [
      { id: 'review-gate-panel--decided-another-round', name: 'Another round', height: 420 },
      { id: 'review-gate-panel--decided-closed', name: 'Closed', height: 420 },
      { id: 'review-gate-panel--decided-approved', name: 'Approved: the same as before', height: 420 },
    ],
  },
  {
    id: 'phone-post', area: 'Bugs', title: 'The button that posts replies fits on a phone',
    asked: 'Fix it: the bar is 707 pixels wide on a phone 390 wide, so the button is off the screen.',
    changed: ['The button is on its own line, as wide as the phone, and says “Post 3 replies”.',
      'Your signature stays above it. On a computer nothing changes.'],
    stories: [{ id: 'review-finding-parts--submit-bar-on-phone', name: 'Three replies', phone: true, height: 320 }],
  },
  {
    id: 'retry-words', area: 'Bugs', title: 'One true answer to “is a failed reply sent again?”',
    asked: 'Fix it: one place says a failed reply is retried, another says it is not. Say what is true in both.',
    changed: [
      'Both were half right. If GitHub is down or busy, Antiphon keeps trying.',
      'If GitHub refuses a reply, Antiphon stops and you press “Retry now”. Any other error is tried three times.',
      'Both places now say this.',
    ],
    stories: [
      { id: 'review-finding-parts--submit-bar-how-it-sends', name: 'Before posting (point at the signature)', height: 420 },
      { id: 'review-finding-detail--sync-failed', name: 'After GitHub refused', height: 700 },
    ],
  },
] satisfies Suggestion[]
