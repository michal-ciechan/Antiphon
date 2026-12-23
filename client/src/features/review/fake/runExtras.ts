import type { RunExtras } from '../run/next/runExtras'

const at = (repo: string, sha: string, path: string, line?: number) => ({
  label: `${path.split('/').at(-1)}${line ? `:${line}` : ''}`,
  url: `https://github.com/${repo}/blob/${sha}/${path}${line ? `#L${line}` : ''}`,
})

const PAY = 'lumen/payments-api'

/** Story data for suggestions the server does not send yet (src/stories/suggestions): last visit, "What it does", and the usual round. */
export const RUN_EXTRAS: Record<number, (now: number) => RunExtras> = {
  612: (now) => ({
    viewerLastOpenedAt: new Date(now - 25 * 60 * 60_000).toISOString(),
    about: [
      { text: 'Merchants can refund part of a payment, not only all of it.',
        source: at(PAY, '3b81f0d', 'src/Api/Contracts/RefundRequest.cs', 23) },
      { text: 'A repeated request with the same key returns the first answer and refunds once.',
        source: at(PAY, '3b81f0d', 'src/Refunds/IdempotencyStore.cs', 41) },
      { text: 'Stored refund amounts change from pence to decimal pounds, and the old column is dropped.',
        source: at(PAY, '3b81f0d', 'db/migrations/20261118_partial_refunds.sql', 12) },
    ],
  }),
  618: (now) => ({
    viewerLastOpenedAt: new Date(now - 30 * 60 * 60_000).toISOString(),
    about: [
      { text: 'A nightly job compares partial refunds with the ledger and reports differences.',
        source: at(PAY, 'e41b07c', 'src/Ledger/RefundReconciler.cs', 22) },
      { text: 'Rows it cannot match are kept aside for a person to look at.',
        source: at(PAY, 'e41b07c', 'db/migrations/20261115_refund_recon.sql', 30) },
    ],
  }),
  609: () => ({
    viewerLastOpenedAt: null,
    about: [{ text: 'Deletes the old settlement table. Reports now read the new one.',
      source: at(PAY, '77c0d5e', 'db/migrations/20261110_drop_settlement_v1.sql', 3) }],
  }),
  1842: () => ({ viewerLastOpenedAt: null, usualRoundSeconds: 17 * 60 }),
}
