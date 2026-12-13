import type { PlanSummaryDto } from '../../api/plans'

/** GitHub #240: a plan for the plan reader's story and the scenario book's J4 (the ledger writer split, before code exists). */
export const PLAN: PlanSummaryDto = {
  relativePath: 'docs/superpowers/plans/2026-12-10-ledger-writer-split.md',
  fileName: '2026-12-10-ledger-writer-split.md',
  kind: 'Plan',
  title: 'Split the ledger writer',
  date: '2026-12-10',
  status: 'Planned',
  cards: ['CARD-2420'],
  mentionedCards: [],
  sizeBytes: 2400,
  modifiedAt: '2026-12-10T09:00:00Z',
}

export const CONTENT = `# Split the ledger writer

## Goal

LedgerWriter appends entries and settles them in one class; settlement holds a lock that stalls appends at month end.

## Design

- \`LedgerAppender\` writes entries; no lock.
- \`LedgerSettler\` runs as a job and reads a snapshot.
- Both share \`LedgerStore\`; the outbox stays in the same transaction.

## Risks

Settlement reads a snapshot, so an entry appended during a run settles in the next one.

## Steps

1. Extract LedgerAppender behind the current interface.
2. Move settlement to a job.
3. Remove the lock.`
