import type { Suggestion } from '../registry'

export default [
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
] satisfies Suggestion[]
