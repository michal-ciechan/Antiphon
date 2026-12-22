/**
 * What happens to a reply the code host did not take (ReviewFindingSync): unreachable or busy is retried until it works, a refusal is not
 * retried, anything else is tried three times.
 */
export const retryWords = (host: string) =>
  `if ${host} is down or busy, Antiphon keeps trying. If ${host} refuses it, Antiphon stops and the finding shows Retry now.`

/** The same rule on a finding whose reply was refused. */
export const STOPPED_WORDS =
  'Antiphon has stopped trying, so press Retry now. It keeps trying by itself only while the code host is down or busy. '
  + 'The finding is not settled until the code host has taken it.'
