import { status } from '../../stories/support/stubApi'

// The answers of the server to a delivery that failed (CARD-2797, CARD-2807, CARD-2815), word for word.
const answer = (code: number, name: string, detail: string) => status(code, { status: code, code: name, detail })
const unknown = 'The message may already have reached the session, but nothing confirms it yet. Do not send it again. Check the session first.'
const notSent = 'Nothing was sent. The runner of the session could not be reached.'
const tooLong = 'The message is too long for the connection to the runner of the session. Nothing was sent, and sending it again does not help. '
  + 'If the session\'s queue shows it, remove it there.'
const notSaved = 'The comment is not saved on the card.'

export const UNKNOWN = {
  comment: answer(409, 'input_delivery_unknown', `${unknown} ${notSaved}`),
  input: answer(409, 'input_delivery_unknown', unknown),
}
export const NOT_SENT = {
  comment: answer(503, 'input_not_sent', `${notSent} ${notSaved} Send it again later.`),
  input: answer(503, 'input_not_sent', `${notSent} The message is not queued either. Send it again later.`),
}
export const TOO_LONG = {
  comment: answer(413, 'input_too_long', `${tooLong} ${notSaved}`),
  input: answer(413, 'input_too_long', tooLong),
}
