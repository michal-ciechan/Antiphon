/** GitHub #278 follow-up: which comment the layout is previewed as. */
export const SUMMARY_COMMENTS = ['publish', 'approval', 'gate'] as const
export type SummaryComment = (typeof SUMMARY_COMMENTS)[number]

/** A starting layout: the operator's example, with every key the docs describe. */
export const STARTER_LAYOUT = `collapsed: true
title: "{{verdict.emoji}} {{run.link}} · round {{round}} · {{verdict.label}} · {{counts.open}} open{{#if counts.blocker}} · {{counts.blocker}} blocker{{/if}}{{#if cost.total}} · {{cost.total}}{{/if}}"
sections: [humanReasons, findings, fixCheck, stillOpen, belowBar, cost]
nested:
  cost: true
  belowBar: true
approval:
  title: "{{verdict.emoji}} {{run.link}} · round {{round}} · {{verdict.label}}{{#if counts.open}} · {{counts.open}} advice{{/if}}"
gate:
  title: "{{verdict.emoji}} {{run.link}} · round {{round}} · {{verdict.label}} · {{human.reasons}}"
`

export const SUMMARY_LAYOUTS_GUIDE_URL =
  'https://github.com/michal-ciechan/Antiphon/blob/master/docs/features/012-review-engine/summary-layouts.md'
