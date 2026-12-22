import { Face, PrTitle, Tag } from '../ui'

/** A: one sentence that names the holder, what they have to do and why. Nothing else says the state. */
export function StatusSentence() {
  return (
    <div className="gx">
      <div className="pad">
        <PrTitle />
        <div className="row top nowrap">
          <Face name="You" holder="you" />
          <div className="tight">
            <h3>Your move: approve this or send it back.</h3>
            <p className="dim">Antiphon has used its three automatic rounds and one problem still blocks approval. Waiting for you for 4 hours.</p>
          </div>
        </div>
      </div>
    </div>
  )
}

/** B: the same sentence with a five-step track above it, so you also see how far along it is. */
export function StatusTrack() {
  const steps = [
    ['Reviewed', 'done', '3 rounds'], ['Fixes', 'done', '1 of 9 fixed'], ['Your decision', 'now', 'Waiting 4h'], ['Checks', '', 'Not run on this commit'], ['Merge', '', 'Alice does this'],
  ]
  return (
    <div className="gx">
      <div className="pad">
        <PrTitle />
        <ol className="steps">
          {steps.map(([name, state, note]) => (
            <li key={name} className={state}>
              <strong>{name}</strong>
              <br />
              {note}
            </li>
          ))}
        </ol>
        <p>
          <strong>Your move:</strong> approve this or send it back. One problem still blocks approval.
        </p>
      </div>
    </div>
  )
}

/** C: closest to today, with the four state labels cut to one coloured label. */
export function StatusBadge() {
  return (
    <div className="gx">
      <div className="pad">
        <PrTitle />
        <div className="row">
          <Tag tone="you">Needs your decision</Tag>
          <span className="dim sm">Round 3 of 3 · 1 blocker · waiting 4h</span>
        </div>
      </div>
    </div>
  )
}
