import type { ReviewRunDetailDto } from '../../../api/reviewEngine'
import type { RunExtras } from '../run/runExtras'

const at = (repo: string, sha: string, path: string, line?: number) => ({
  label: `${path.split('/').at(-1)}${line ? `:${line}` : ''}`,
  url: `https://github.com/${repo}/blob/${sha}/${path}${line ? `#L${line}` : ''}`,
})

const PAY = 'lumen/payments-api'

/** Story data: "What it does", which the server does not send yet, and the usual round. */
export const RUN_EXTRAS: Record<number, () => RunExtras & Pick<ReviewRunDetailDto, 'usualRoundSeconds'>> = {
  612: () => ({
    about: [
      { text: 'Merchants can refund part of a payment, not only all of it.',
        source: at(PAY, '3b81f0d', 'src/Api/Contracts/RefundRequest.cs', 23) },
      { text: 'A repeated request with the same key returns the first answer and refunds once.',
        source: at(PAY, '3b81f0d', 'src/Refunds/IdempotencyStore.cs', 41) },
      { text: 'Stored refund amounts change from pence to decimal pounds, and the old column is dropped.',
        source: at(PAY, '3b81f0d', 'db/migrations/20261118_partial_refunds.sql', 12) },
    ],
  }),
  618: () => ({
    about: [
      { text: 'A nightly job compares partial refunds with the ledger and reports differences.',
        source: at(PAY, 'e41b07c', 'src/Ledger/RefundReconciler.cs', 22) },
      { text: 'Rows it cannot match are kept aside for a person to look at.',
        source: at(PAY, 'e41b07c', 'db/migrations/20261115_refund_recon.sql', 30) },
    ],
  }),
  609: () => ({
    about: [{ text: 'Deletes the old settlement table. Reports now read the new one.',
      source: at(PAY, '77c0d5e', 'db/migrations/20261110_drop_settlement_v1.sql', 3) }],
  }),
  1842: () => ({ usualRoundSeconds: 17 * 60 }),
}

const HOUR = 60 * 60_000

/** When the viewer last had each seeded review open; the others are a first visit. */
export const LAST_OPENED: Record<number, (now: number) => string> = {
  612: (now) => new Date(now - 25 * HOUR).toISOString(),
  618: (now) => new Date(now - 30 * HOUR).toISOString(),
}
