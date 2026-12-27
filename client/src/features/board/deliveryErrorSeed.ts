import { status } from '../../stories/support/stubApi'

// The two answers of the server to a delivery that failed (CARD-2797, CARD-2807), word for word.
const answer = (code: number, name: string, detail: string) => status(code, { status: code, code: name, detail })
const unknown = 'The message may already have reached the session, but nothing confirms it yet. Do not send it again. Check the session first.'
const notSent = 'Nothing was sent. The runner of the session could not be reached.'
const notSaved = 'The comment is not saved on the card.'

export const UNKNOWN = {
  comment: answer(409, 'input_delivery_unknown', `${unknown} ${notSaved}`),
  input: answer(409, 'input_delivery_unknown', unknown),
}
export const NOT_SENT = {
  comment: answer(503, 'input_not_sent', `${notSent} ${notSaved} Send it again later.`),
  input: answer(503, 'input_not_sent', `${notSent} The message is not queued either. Send it again later.`),
}
