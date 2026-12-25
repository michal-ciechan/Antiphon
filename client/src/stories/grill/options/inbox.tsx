import { useState } from 'react'
import { Face, Tag } from '../ui'

interface Ask {
  id: string
  kind: 'Review' | 'Question' | 'Plan' | 'Decision' | 'Stuck'
  title: string
  from: string
  text: string
  wait: string
  buttons: string[]
  holds: string
}

const ASKS: Ask[] = [
  { id: 'a1', kind: 'Review', title: 'Refunds: idempotency keys and partial refunds', from: 'Antiphon', text: 'Approve this or send it back. One problem blocks approval: refund results can leak between merchants.', wait: '4h', buttons: ['Open the review'], holds: 'Alice cannot merge' },
  { id: 'a2', kind: 'Question', title: 'Rename the settlement job?', from: 'Ledger agent', text: 'It wants to rename SettleJob to LedgerSettlementJob in 14 files.', wait: '12m', buttons: ['Yes, rename it', 'No, keep the name'], holds: 'The agent is paused' },
  { id: 'a3', kind: 'Decision', title: 'Kafka or Postgres for the outbox?', from: 'Planning agent', text: 'Kafka adds a broker to run. Postgres keeps the write in one transaction.', wait: '40m', buttons: ['Postgres', 'Kafka'], holds: '2 cards are waiting' },
  { id: 'a4', kind: 'Plan', title: 'Split the ledger writer', from: 'Planning agent', text: 'The plan is ready to read: 3 steps, no data changes.', wait: '1h', buttons: ['Read the plan'], holds: 'Building has not started' },
  { id: 'a5', kind: 'Stuck', title: 'Runner doctor: check agent CLI versions', from: 'Antiphon', text: 'A reviewer lost its machine, so the review stopped.', wait: '40m', buttons: ['Start again'], holds: 'The review is stopped' },
]

function Buttons({ ask, onDone }: { ask: Ask; onDone: () => void }) {
  return (
    <div className="row">
      {ask.buttons.map((b, i) => (
        <button key={b} className={`btn sm ${i === 0 ? 'main' : ''}`} onClick={onDone}>
          {b}
        </button>
      ))}
      <button className="btn sm quiet">Ask a question back</button>
    </div>
  )
}

function useAsks() {
  const [done, setDone] = useState<string[]>([])
  return { open: ASKS.filter((a) => !done.includes(a.id)), done, finish: (id: string) => setDone((d) => [...d, id]), reset: () => setDone([]) }
}

function Undo({ n, reset }: { n: number; reset: () => void }) {
  if (n === 0) return null
  return (
    <p className="dim sm" role="status">
      {n} answered. <button className="link" onClick={reset}>Undo</button>
    </p>
  )
}

/** A: one list of everything that needs you, whatever kind it is. Answer in place. Try the buttons. */
export function InboxList() {
  const { open, done, finish, reset } = useAsks()
  return (
    <div className="gx">
      <div className="pad">
        <div className="tight">
          <h2>{open.length ? `${open.length} things need you` : 'Nothing needs you'}</h2>
          <Undo n={done.length} reset={reset} />
        </div>
        <div className="rule">
          {open.map((a) => (
            <div key={a.id} className="item">
              <div className="grow stack">
                <div className="tight">
                  <span className="row sm">
                    <Tag tone={a.kind === 'Stuck' ? 'stuck' : ''}>{a.kind}</Tag>
                    <span className="dim">
                      {a.from} · {a.wait} · {a.holds}
                    </span>
                  </span>
                  <h3>{a.title}</h3>
                  <p>{a.text}</p>
                </div>
                <Buttons ask={a} onDone={() => finish(a.id)} />
              </div>
            </div>
          ))}
        </div>
      </div>
    </div>
  )
}

/** B: list on the left, the chosen item on the right. Answering moves to the next one. */
export function InboxSplit() {
  const { open, done, finish, reset } = useAsks()
  const [picked, setPicked] = useState('a1')
  const cur = open.find((a) => a.id === picked) ?? open[0]
  const move = (d: number) => setPicked(open[Math.min(open.length - 1, Math.max(0, open.indexOf(cur) + d))]?.id ?? picked)
  return (
    <div className="gx">
      <div className="pad">
        <div className="tight">
          <h2>Needs you</h2>
          <Undo n={done.length} reset={reset} />
        </div>
        <div className="two left" tabIndex={-1} onKeyDown={(e) => (e.key === 'j' ? move(1) : e.key === 'k' ? move(-1) : undefined)}>
          <div>
            {open.map((a) => (
              <button key={a.id} className={`pick ${cur?.id === a.id ? 'on' : ''}`} aria-pressed={cur?.id === a.id} onClick={() => setPicked(a.id)}>
                <span className="grow tight">
                  <strong>{a.title}</strong>
                  <span className="dim sm">
                    {a.kind} · {a.wait}
                  </span>
                </span>
              </button>
            ))}
            <p className="dim sm wide-only" style={{ padding: '8px 12px' }}>
              Click the list, then <kbd>J</kbd> and <kbd>K</kbd> move
            </p>
          </div>
          <div className="stack">
            {cur ? (
              <div className="panel stack">
                <span className="dim sm">
                  {cur.kind} from {cur.from} · waiting {cur.wait}
                </span>
                <h2>{cur.title}</h2>
                <p>{cur.text}</p>
                <p className="dim">{cur.holds} until you answer.</p>
                <Buttons ask={cur} onDone={() => finish(cur.id)} />
              </div>
            ) : (
              <p>Nothing needs you.</p>
            )}
          </div>
        </div>
      </div>
    </div>
  )
}

/** C: separate places stay, but Home counts them all and links to each. */
export function InboxHub() {
  const rows = [['Reviews to decide', 3, 'Oldest has waited 5h'], ['Questions from agents', 2, 'Two agents are paused'], ['Plans to read', 1, 'Building has not started'], ['Stuck work', 1, 'A review stopped 40m ago']] as const
  return (
    <div className="gx">
      <div className="pad">
        <h2>7 things need you</h2>
        <div className="half">
          {rows.map(([name, n, note]) => (
            <button key={name} className="pick panel" style={{ background: 'var(--panel)' }}>
              <span style={{ fontSize: 30, fontWeight: 650, lineHeight: 1 }}>{n}</span>
              <span className="tight">
                <strong>{name}</strong>
                <span className="dim sm">{note}</span>
              </span>
            </button>
          ))}
        </div>
        <p className="row dim sm">
          <Face name="Antiphon" holder="antiphon" /> Antiphon is working on 2 reviews and needs nothing for them.
        </p>
      </div>
    </div>
  )
}
