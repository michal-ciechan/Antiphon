import { useState } from 'react'
import { FINDINGS, type Finding } from '../data'
import { Code, Face, Tag } from '../ui'

const f1 = FINDINGS[0]
type Pick = 'approve' | 'back' | 'stop' | null

const EFFECT: Record<Exclude<Pick, null>, { label: string; effect: string; button: string; ask?: string }> = {
  approve: { label: 'Approve anyway', effect: 'Alice can merge. The open blocker is recorded as a risk you accepted.', button: 'Approve and accept the risk', ask: 'Why is this safe to merge with a blocker open?' },
  back: { label: 'Send back to Alice', effect: 'Alice is told what to fix. After the next push, Antiphon reviews again.', button: 'Send back', ask: 'Anything to add for Alice or the reviewers? (optional)' },
  stop: { label: 'Stop reviewing', effect: 'Antiphon stops. Open problems stay on the pull request.', button: 'Stop reviewing' },
}

/** A: a decision card. It says what each choice does before you press it, and asks for a reason only when you override a blocker. */
export function DecideCard() {
  const [pick, setPick] = useState<Pick>('back')
  const [note, setNote] = useState('')
  const [sent, setSent] = useState(false)
  const e = pick ? EFFECT[pick] : null
  const needsNote = pick === 'approve' && !note.trim()
  if (sent && e)
    return (
      <div className="gx">
        <div className="pad" role="status">
          <h3>{e.label}: done</h3>
          <p>{e.effect}</p>
          <div>
            <button className="btn sm" onClick={() => setSent(false)}>Undo</button>
          </div>
        </div>
      </div>
    )
  return (
    <div className="gx">
      <div className="pad">
        <div className="tight">
          <h2>Approve this or send it back?</h2>
          <p className="dim">
            One problem blocks approval. {f1.short}. <button className="link">Read it</button>
          </p>
        </div>
        <Code finding={f1} />
        <div className="stack" role="radiogroup" aria-label="Decision">
          {(['back', 'approve', 'stop'] as const).map((k) => (
            <button key={k} className={`choice ${pick === k ? 'on' : ''}`} role="radio" aria-checked={pick === k} onClick={() => setPick(k)}>
              <span className="tight">
                <strong>{EFFECT[k].label}</strong>
                <span className="dim sm">{EFFECT[k].effect}</span>
              </span>
            </button>
          ))}
        </div>
        {e?.ask && <textarea rows={2} aria-label={e.ask} placeholder={e.ask} value={note} onChange={(ev) => setNote(ev.target.value)} />}
        <div className="row">
          <button className="btn main" disabled={!e || needsNote} onClick={() => setSent(true)}>
            {e?.button ?? 'Choose one'}
          </button>
          {needsNote && <span className="dim sm">Write a reason first. It is saved with the approval.</span>}
        </div>
      </div>
    </div>
  )
}

const mustSettle = FINDINGS.filter((f) => f.weight === 'blocks' || f.weight === 'fix')
type Verdict = 'fix' | 'accept' | 'wrong'
const VERDICTS: [Verdict, string][] = [['fix', 'Must fix'], ['accept', 'Accept risk'], ['wrong', 'Not a problem']]

/** B: rule on each serious problem. The overall answer works itself out, so there is no separate approve step to get wrong. */
export function DecidePerFinding() {
  const [v, setV] = useState<Record<string, Verdict>>({ F2: 'fix' })
  const left = mustSettle.filter((f) => !v[f.key]).length
  const fixes = mustSettle.filter((f) => v[f.key] === 'fix').length
  const result = left ? `${left} left to rule on` : fixes ? `Send back to Alice with ${fixes} to fix` : 'Approve'
  return (
    <div className="gx">
      <div className="pad">
        <h2>Rule on 4 problems</h2>
        <div className="rule">
          {mustSettle.map((f) => (
            <div key={f.key} className="item">
              <div className="grow stack">
                <div className="tight">
                  <span className="row">
                    <Tag tone={f.weight}>{f.severity}</Tag> <strong>{f.short}</strong>
                  </span>
                  <span className="dim sm">
                    <span className="mono">{f.file}:{f.line}</span> · {f.stateText}
                  </span>
                </div>
                <div className="row" role="group" aria-label={`Ruling on ${f.key}`}>
                  {VERDICTS.map(([k, label]) => (
                    <button key={k} className={`btn sm ${v[f.key] === k ? 'on' : ''}`} aria-pressed={v[f.key] === k} onClick={() => setV((s) => ({ ...s, [f.key]: k }))}>
                      {label}
                    </button>
                  ))}
                </div>
              </div>
            </div>
          ))}
        </div>
      </div>
      <div className="dock row">
        <span className="grow">{left ? 'The answer follows from your rulings.' : 'Your rulings add up to:'}</span>
        <button className="btn main" disabled={left > 0}>{result}</button>
      </div>
    </div>
  )
}

/** C: a bar that stays at the bottom of the page while you read. */
export function DecideBar() {
  return (
    <div className="gx">
      <div className="pad">
        <div className="tight">
          <span className="row sm">
            <Tag tone="blocks">Blocks approval</Tag> <span className="dim">{f1.stateText}</span>
          </span>
          <h2>{f1.short}</h2>
        </div>
        <p>{f1.body}</p>
        <Code finding={f1} />
        <p className="dim sm">The rest of the review scrolls here. The bar stays.</p>
      </div>
      <div className="dock row">
        <span className="grow wide-only">
          <strong>1 problem blocks approval</strong> <span className="dim">· 3 more should be fixed</span>
        </span>
        <button className="btn">Approve anyway</button>
        <button className="btn main">Send back to Alice</button>
      </div>
    </div>
  )
}

const DISPUTE = {
  claim: 'A refund that settles while the job runs is counted twice on the next run.',
  author: 'The job runs at 02:00 with settlement paused by SettlementWindowGuard.',
  answer: 'The guard has to be switched on, and the nightly job does not switch it on.',
  code: { ...FINDINGS[0], file: 'src/Jobs/Schedules/Nightly.cs', code: [['services.AddJob<RefundReconciler>("0 2 * * *");', 'new'], ['// no SettlementWindowGuard registered here', 'same']] } as Finding,
}

function Rule({ small }: { small?: boolean }) {
  const [r, setR] = useState<string | null>(null)
  if (r)
    return (
      <p role="status">
        {r === 'antiphon' ? 'Finding kept. Chen is asked to fix it.' : 'Finding dropped. Antiphon will not raise it again here.'}{' '}
        <button className="link" onClick={() => setR(null)}>Undo</button>
      </p>
    )
  return (
    <div className="row">
      <button className={`btn ${small ? 'sm' : ''}`} onClick={() => setR('antiphon')}>Antiphon is right: fix it</button>
      <button className={`btn ${small ? 'sm' : ''}`} onClick={() => setR('author')}>Chen is right: drop it</button>
      <button className="btn sm quiet">Ask them both a question</button>
    </div>
  )
}

/** A: both sides next to each other, with the code that settles it underneath. */
export function DisputeSides() {
  return (
    <div className="gx">
      <div className="pad">
        <div className="tight">
          <h2>Who is right?</h2>
          <p className="dim">{DISPUTE.claim}</p>
        </div>
        <div className="half">
          <div className="panel stack">
            <span className="row"><Face name="Chen Wei" /> <strong>Chen says it cannot happen</strong></span>
            <p>{DISPUTE.author}</p>
          </div>
          <div className="panel stack">
            <span className="row"><Face name="Antiphon" holder="antiphon" /> <strong>Antiphon says it can</strong></span>
            <p>{DISPUTE.answer}</p>
          </div>
        </div>
        <div className="tight">
          <h4>The code that settles it</h4>
          <span className="mono dim">{DISPUTE.code.file}:27</span>
        </div>
        <Code finding={DISPUTE.code} />
        <Rule />
      </div>
    </div>
  )
}

/** B: the conversation as it happened, with the ruling at the end. */
export function DisputeThread() {
  const lines: [string, string, string, string][] = [
    ['Antiphon', 'antiphon', 'Round 2', DISPUTE.claim], ['Chen Wei', 'person', 'Yesterday', DISPUTE.author], ['Antiphon', 'antiphon', 'Yesterday', `Checked again. ${DISPUTE.answer}`], ['Chen Wei', 'person', '1h ago', 'I still disagree. Asking the team.'],
  ]
  return (
    <div className="gx">
      <div className="pad">
        <h2>Refunds are read outside the ledger transaction</h2>
        <div className="rule">
          {lines.map(([who, h, at, text], i) => (
            <div key={i} className="item">
              <Face name={who} holder={h === 'antiphon' ? 'antiphon' : 'person'} />
              <div className="tight">
                <span><strong>{who}</strong> <span className="dim sm">{at}</span></span>
                <p>{text}</p>
              </div>
            </div>
          ))}
        </div>
        <Rule />
      </div>
    </div>
  )
}

/** C: settle it from the list, one line each side, without opening anything. */
export function DisputeInline() {
  return (
    <div className="gx">
      <div className="pad">
        <h2>1 dispute to settle</h2>
        <div className="panel stack">
          <strong>Refunds are read outside the ledger transaction</strong>
          <p><span className="dim">Chen:</span> {DISPUTE.author}</p>
          <p><span className="dim">Antiphon:</span> {DISPUTE.answer} <button className="link">Show the code</button></p>
          <Rule small />
        </div>
      </div>
    </div>
  )
}
