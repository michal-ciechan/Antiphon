import { useState } from 'react'
import { HISTORY } from '../data'
import { Face } from '../ui'

const FACTS: [string, string][] = [
  ['What it does', 'Lets merchants refund part of a payment, and stops a repeated request from refunding twice.'],
  ['Where it stands', 'Reviewed three times. 1 problem blocks approval, 3 more should be fixed. Alice has fixed 1 and promised 1.'],
  ['Why a person is needed', 'The automatic rounds are used up, and it changes a public API and stored data.'],
  ['What is risky', 'The database change cannot be undone, and partners depend on the refund format.'],
  ['What you do', 'Read the blocker, then approve or send it back. Most people take about 5 minutes.'],
]

/** A: five plain facts at the top for anyone who opens it for the first time. */
export function CatchUpFacts() {
  return (
    <div className="gx">
      <div className="pad">
        <h2>New to this one? Start here</h2>
        <dl className="rule">
          {FACTS.map(([k, v]) => (
            <div key={k} className="item">
              <dt className="dim" style={{ flex: '0 0 170px' }}>{k}</dt>
              <dd className="grow">{v}</dd>
            </div>
          ))}
        </dl>
        <div className="row">
          <button className="btn main">Read the blocker</button>
          <button className="btn quiet">I know this one, hide it</button>
        </div>
      </div>
    </div>
  )
}

/** B: only what changed since you last had it open. */
export function CatchUpSince() {
  const news: [string, string, string][] = [
    ['Alice Smith', 'Yesterday 14:10', 'Pushed 3b81f0d. It says the key lifetime is fixed. Nobody has checked that yet.'],
    ['Antiphon', 'Yesterday 14:32', 'Round 3 found 2 more things. Neither blocks approval.'],
    ['Antiphon', '4 hours ago', 'Used its last automatic round and passed the decision to you.'],
  ]
  return (
    <div className="gx">
      <div className="pad">
        <div className="tight">
          <h2>3 things happened since you were here</h2>
          <p className="dim">You last opened this on Sunday, during round 2.</p>
        </div>
        <div className="rule">
          {news.map(([who, at, text]) => (
            <div key={at} className="item">
              <Face name={who} holder={who === 'Antiphon' ? 'antiphon' : 'person'} />
              <div className="tight">
                <span><strong>{who}</strong> <span className="dim sm">{at}</span></span>
                <p>{text}</p>
              </div>
              </div>
          ))}
        </div>
        <p><strong>Still true from before:</strong> refund results can leak between merchants. That blocks approval.</p>
        <button className="link">Show everything from the start</button>
      </div>
    </div>
  )
}

/** C: the whole story, round by round. Click a step to read it. */
export function CatchUpStory() {
  const [open, setOpen] = useState(HISTORY.length - 1)
  return (
    <div className="gx">
      <div className="pad">
        <h2>The story so far</h2>
        <ol className="tight">
          {HISTORY.map((h, i) => (
            <li key={h.title}>
              <button className={`pick ${open === i ? 'on' : ''}`} aria-expanded={open === i} onClick={() => setOpen(i)}>
                <span className="dim sm" style={{ flex: '0 0 92px' }}>{h.when}</span>
                <span className="tight"><strong>{h.title}</strong>{open === i && <span>{h.text}</span>}</span>
              </button>
            </li>
          ))}
        </ol>
      </div>
    </div>
  )
}
