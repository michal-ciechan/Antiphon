import type { Suggestion } from '../registry'

export default [
  {
    id: 'evals-reply-intent', area: 'Evals', title: 'Compare how replies were read, not only how code was reviewed',
    asked: 'From GitHub #387: before the wording of the reply classifier changes, show that the new wording reads replies better.',
    changed: [
      'A case that only tests replies shows how many it read right, in place of recall and noise, which it does not have.',
      'Red when a reply that leaves the finding open was read as closing it.',
      'Each mix-up is named with its count, for example “will_fix read as fixed ×5”.',
      'Calibration says whether its confidence means anything: 1 is best, 0.5 is a coin.',
    ],
    stories: [{ id: 'review-evals--compare-reply-cases', name: 'Two wordings on the same replies', height: 760 }],
    parts: ['Right answers per wording', 'Findings it would close wrongly', 'The mix-ups by name', 'Calibration'],
  },
] satisfies Suggestion[]
