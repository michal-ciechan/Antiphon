import type { Suggestion } from '../registry'

export default [
  {
    id: 'reply-second-reading', area: 'Replies', title: 'Show both readings of a reply when a second model was asked',
    asked: 'From GitHub #388: when the first model is not sure what a reply means, a second one decides. The finding shows both and which one counts.',
    changed: [
      'One grey line under “Read as”: what the first model read, its score and the bar, then what the second one read.',
      'It says whether they agree, or that the second one counts.',
      'When the second model gives no answer, the line says why and that the first reading stands.',
      'An outcome your policy named itself is shown by that name, in brackets.',
      'A reply the first model was sure of looks as it does today.',
    ],
    stories: [{ id: 'review-finding-parts--second-readings', name: 'Replies on one finding', height: 620 }],
    parts: ['First reading and the bar', 'Second reading', 'Why there was none', 'Your own outcome names'],
  },
  {
    id: 'stats-replies-read', area: 'Replies', title: 'Team stats: how often a second reading was needed, and whether it helped',
    asked: 'From GitHub #388: make the bar tunable from data.',
    changed: [
      'A “Replies read” table at the end of a team’s stats: one row per first model and list of outcomes.',
      '“Agreed” high means the bar may be too high. “Not fixed after all” counts the mistakes the bar caught.',
      'Hover a column title for what it means.',
      'The table is absent for a team with no bar.',
    ],
    stories: [{ id: 'review-stats--team-with-second-readings', name: 'A team’s week', height: 1500 }],
    parts: ['Under the bar', 'Agreed', 'Not fixed after all', 'No second answer', 'Row per list of outcomes'],
  },
] satisfies Suggestion[]
