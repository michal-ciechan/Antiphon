import type { NodeApprovalDto, NodeDecisionDto } from '../../../api/reviewEngine'

/** CARD-2180: the three candidates the run page and the side panel show. Display data, not a stored select document. */
export const candidateDecision: NodeDecisionDto = {
  changeKind: null,
  scores: null,
  categories: null,
  selectedChecks: null,
  candidates: [
    { id: 'sec-01', title: 'Validate input', selected: true, probability: 0.9, reason: 'touches parsing' },
    { id: 'perf-02', title: 'Hot loop', selected: false, probability: 0.1, reason: 'no loops' },
    {
      id: 'shadow-01',
      title: 'Shadow path',
      selected: false,
      shadow: true,
      shadowSelected: true,
      reason: '<img src=x onerror=alert(1)>',
    },
  ],
  candidatesOmitted: 1,
}

const verdictReason = 'the PR is large (size L, LargeSizes)'

/** A needs-human row whose stored `required` is false, with one reason and one not-checked item. */
export const noHumanApproval: NodeApprovalDto = {
  rationale: null,
  facts: null,
  factNotes: null,
  required: false,
  reasons: [verdictReason],
  notChecked: ['ci-green'],
}

/** The same verdict with `required` true and no rationale. */
export const humanRequiredApproval: NodeApprovalDto = {
  rationale: null,
  facts: null,
  factNotes: null,
  required: true,
}

/** A bot-approve row that stored only `notChecked`. */
export const botApproval: NodeApprovalDto = {
  rationale: null,
  facts: null,
  factNotes: null,
  notChecked: ['ci-green'],
}
