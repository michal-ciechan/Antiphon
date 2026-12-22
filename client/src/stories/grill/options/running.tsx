import { useState } from 'react'
import { REVIEWERS, STEPS, TRANSCRIPT, type Moment } from '../data'
import { Face, Tag } from '../ui'

const STATE = { done: 'Done', working: 'Working', waiting: 'Waiting', failed: 'Stopped' } as const

function Head() {
  return (
    <div className="row top">
      <div className="grow tight">
        <h2>Antiphon is reviewing. You are not needed yet.</h2>
        <p className="dim">Round 3, started 22 minutes ago. Three of four reviewers are done.</p>
      </div>
      <button className="btn sm">Pause</button>
      <button className="btn sm">Stop</button>
    </div>
  )
}

function Reviewers() {
  return (
    <div className="rule">
      {REVIEWERS.map((r) => (
        <div key={r.name} className="item">
          {r.state === 'working' ? <span className="live" style={{ margin: '8px 9px' }} /> : <Face name={r.name} />}
          <div className="grow tight">
            <span><strong>{r.name}</strong> <span className="dim sm">looks for {r.looksFor}</span></span>
            <span className={r.state === 'working' ? '' : 'dim'}>{r.now}</span>
            <span className="dim sm">{STATE[r.state]} · {r.minutes}m</span>
          </div>
          <button className="btn sm quiet">Watch</button>
        </div>
      ))}
    </div>
  )
}

/** A: five steps in plain words, then each reviewer with what it is doing right now. */
export function RunningSteps() {
  return (
    <div className="gx">
      <div className="pad">
        <Head />
        <ol className="steps">
          {STEPS.map((s) => (
            <li key={s.name} className={s.state}><strong>{s.name}</strong><br />{s.note}</li>
          ))}
        </ol>
        <div className="panel"><Reviewers /></div>
      </div>
    </div>
  )
}

/** B: one lane per reviewer on a shared clock, so the slow one stands out. */
export function RunningLanes() {
  const max = 24
  return (
    <div className="gx">
      <div className="pad">
        <Head />
        <div className="stack">
          {REVIEWERS.map((r) => (
            <div key={r.name} className="tight">
              <span className="row sm"><strong className="grow">{r.name}</strong><span className={r.minutes > 15 ? 'amber' : 'dim'}>{r.minutes}m{r.minutes > 15 ? ', slower than usual (8m)' : ''}</span></span>
              <div className="bar" style={{ height: 14 }}>
                <i style={{ width: `${(r.minutes / max) * 100}%`, background: r.state === 'working' ? 'var(--blue)' : 'var(--teal)' }} />
              </div>
              <span className="dim sm">{r.now}</span>
            </div>
          ))}
        </div>
      </div>
    </div>
  )
}

/** C: a five-box picture. Click Review to open it. The full graph moves to a link. */
export function RunningGraph() {
  const [open, setOpen] = useState(true)
  return (
    <div className="gx">
      <div className="pad">
        <Head />
        <div className="xscroll">
          <div className="row nowrap" style={{ minWidth: 640 }}>
            {STEPS.map((s, i) => (
              <div key={s.name} className="row nowrap grow">
                <button className={`btn grow ${s.state === 'now' && open ? 'on' : ''}`} style={{ flexDirection: 'column', gap: 0, borderColor: s.state === 'done' ? 'var(--green)' : undefined, opacity: s.state === 'next' ? 0.75 : 1 }} onClick={() => s.state === 'now' && setOpen((o) => !o)}>
                  <strong>{s.name}</strong>
                  <span className="dim sm">{s.state === 'done' ? 'Done' : s.state === 'now' ? '3 of 4' : 'Later'}</span>
                </button>
                {i < STEPS.length - 1 && <span className="dim" aria-hidden>→</span>}
              </div>
            ))}
          </div>
        </div>
        {open && <div className="panel"><Reviewers /></div>}
        <button className="link">Open the full workflow graph (22 steps)</button>
      </div>
    </div>
  )
}

const ICON: Record<Moment['kind'], string> = { say: '“', tool: '›', find: '!', think: '…', error: '×' }

function MomentRow({ m, full }: { m: Moment; full?: boolean }) {
  const [open, setOpen] = useState(false)
  const tone = m.kind === 'find' ? 'amber' : m.kind === 'error' ? 'red' : m.kind === 'say' ? '' : 'dim'
  return (
    <div className="item" style={{ padding: '10px 0' }}>
      <span className="dim mono" style={{ flex: '0 0 40px' }}>{m.at}</span>
      <span className={tone} style={{ width: 14 }} aria-hidden>{ICON[m.kind]}</span>
      <div className="grow tight">
        <span className={m.kind === 'think' ? 'dim' : ''} style={{ fontWeight: m.kind === 'find' ? 620 : 400 }}>{m.text}</span>
        {(open || full) && m.detail && <span className="dim mono">{m.detail}</span>}
      </div>
      {m.detail && !full && <button className="btn sm quiet" aria-expanded={open} onClick={() => setOpen(!open)}>{open ? 'Less' : 'More'}</button>}
    </div>
  )
}

const TOP = (
  <div className="tight">
    <h2>What the Concurrency reviewer did</h2>
    <p className="dim">payments-api#618, round 3 · 21 minutes · opus · about $2</p>
  </div>
)

/** A: question, answer and proof first. The full record is one click away. */
export function TranscriptSummary() {
  const [all, setAll] = useState(false)
  const shown = all ? TRANSCRIPT : TRANSCRIPT.filter((m) => m.kind === 'find' || m.kind === 'error' || m.kind === 'say')
  return (
    <div className="gx">
      <div className="pad">
        {TOP}
        <div className="panel stack">
          <p><strong>Asked:</strong> can refunds settle while the reconcile job is running?</p>
          <p><strong>Answer:</strong> yes. The nightly job never pauses settlement, so a refund can be counted twice.</p>
          <p><strong>Proof:</strong> <button className="link mono">src/Jobs/Schedules/Nightly.cs:27</button></p>
          <p className="dim sm">Read 3 files and ran 1 search. One file had moved, and it found the new place.</p>
        </div>
        <div className="row">
          <h3 className="grow">{all ? 'Everything' : 'Key moments'}</h3>
          <button className="btn sm" onClick={() => setAll(!all)}>{all ? 'Key moments only' : `Show all ${TRANSCRIPT.length} steps`}</button>
        </div>
        <div className="rule">{shown.map((m) => <MomentRow key={m.at} m={m} />)}</div>
      </div>
    </div>
  )
}

/** B: a conversation. What it said is large; the files it read are folded into one line between. */
export function TranscriptChat() {
  const groups: { say?: Moment; tools: Moment[] }[] = []
  for (const m of TRANSCRIPT) {
    if (m.kind === 'tool' || m.kind === 'error') {
      const last = groups[groups.length - 1]
      if (last && !last.say) last.tools.push(m)
      else groups.push({ tools: [m] })
    } else groups.push({ say: m, tools: [] })
  }
  return (
    <div className="gx">
      <div className="pad">
        {TOP}
        <div className="stack">
          {groups.map((g, i) =>
            g.say ? (
              <div key={i} className="row top nowrap">
                <Face name="Antiphon" holder="antiphon" />
                <p className={g.say.kind === 'think' ? 'dim' : ''}>{g.say.text}</p>
              </div>
            ) : (
              <details key={i} style={{ marginLeft: 36 }}>
                <summary className="dim sm">{g.tools.length} {g.tools.length === 1 ? 'step' : 'steps'}{g.tools.some((t) => t.kind === 'error') ? ', 1 failed' : ''}: {g.tools[0].text}{g.tools.length > 1 ? ' and more' : ''}</summary>
                {g.tools.map((t) => <p key={t.at} className={`sm ${t.kind === 'error' ? 'red' : 'dim'}`}>{t.text}: {t.detail}</p>)}
              </details>
            ),
          )}
        </div>
      </div>
    </div>
  )
}

/** C: outline on the left, the chosen step in full on the right. Best for debugging an agent. */
export function TranscriptSplit() {
  const [i, setI] = useState(7)
  const m = TRANSCRIPT[i]
  return (
    <div className="gx">
      <div className="pad">
        {TOP}
        <div className="half">
          <div>
            {TRANSCRIPT.map((t, n) => (
              <button key={t.at} className={`pick ${n === i ? 'on' : ''}`} style={{ padding: '6px 10px' }} onClick={() => setI(n)}>
                <span className="dim mono" style={{ flex: '0 0 40px' }}>{t.at}</span>
                <span className={`sm grow ${t.kind === 'error' ? 'red' : t.kind === 'find' ? 'amber' : ''}`}>{t.text}</span>
              </button>
            ))}
          </div>
          <div className="panel stack">
            <Tag>{{ say: 'Said', tool: 'Used a tool', find: 'Found something', think: 'Thinking', error: 'Failed' }[m.kind]}</Tag>
            <p>{m.text}</p>
            {m.detail && <div className="code"><div>{m.detail}</div></div>}
          </div>
        </div>
      </div>
    </div>
  )
}

interface Agent { name: string; job: string; now: string; state: 'you' | 'antiphon' | 'stuck' | 'idle'; time: string; where: string }
const AGENTS: Agent[] = [
  { name: 'Ledger agent', job: 'Rename the settlement job', now: 'Asked you: rename it in 14 files?', state: 'you', time: '12m', where: 'server2' },
  { name: 'Refunds agent', job: 'Fix 2 findings on payments-api#612', now: 'Running the refund tests, 34 of 120', state: 'antiphon', time: '8m', where: 'server2' },
  { name: 'Concurrency reviewer', job: 'Review payments-api#618', now: 'Reading SettlementWindowGuard.cs', state: 'antiphon', time: '21m', where: 'desktop' },
  { name: 'Docs agent', job: 'Rewrite the Windows install section', now: 'Its session ended. Nothing was lost', state: 'stuck', time: '40m', where: 'desktop' },
  { name: 'Spare agent', job: 'Nothing to do', now: 'Finished 2 tasks today', state: 'idle', time: '1h', where: 'server2' },
]
const AG = { you: 'Needs you', antiphon: 'Working', stuck: 'Stuck', idle: 'Idle' }

/** A: a list sorted by who needs help first. Each line says what the agent is doing now. */
export function AgentsNow() {
  return (
    <div className="gx">
      <div className="pad">
        <div className="tight"><h2>2 agents working, 1 needs you, 1 is stuck</h2></div>
        <div className="rule">
          {AGENTS.map((a) => (
            <div key={a.name} className="item">
              <div className="grow tight">
                <span className="row"><strong>{a.job}</strong><Tag tone={a.state === 'idle' ? '' : a.state}>{AG[a.state]}</Tag></span>
                <span>{a.now}</span>
                <span className="dim sm">{a.name} on {a.where} · {a.time}</span>
              </div>
              <button className={`btn sm ${a.state === 'you' || a.state === 'stuck' ? 'main' : 'quiet'}`}>{a.state === 'you' ? 'Answer' : a.state === 'stuck' ? 'Start again' : a.state === 'idle' ? 'Give work' : 'Watch'}</button>
            </div>
          ))}
        </div>
      </div>
    </div>
  )
}

/** B: a wall of cards for a screen you leave open. */
export function AgentsWall() {
  return (
    <div className="gx">
      <div className="pad">
        <h2>Agents</h2>
        <div className="three">
          {AGENTS.map((a) => (
            <div key={a.name} className="panel stack">
              <span className="row"><strong className="grow">{a.name}</strong>{a.state === 'antiphon' && <span className="live" />}<span className="dim sm">{a.time}</span></span>
              <p>{a.job}</p>
              <p className={a.state === 'stuck' ? 'red' : a.state === 'you' ? '' : 'dim'}>{a.now}</p>
            </div>
          ))}
        </div>
      </div>
    </div>
  )
}

/** C: list and live transcript side by side, as the Agents page does today, but opening on the agent that needs you. */
export function AgentsSplit() {
  const [i, setI] = useState(2)
  const a = AGENTS[i]
  return (
    <div className="gx">
      <div className="pad">
        <div className="half">
          <div>
            {AGENTS.map((x, n) => (
              <button key={x.name} className={`pick ${n === i ? 'on' : ''}`} onClick={() => setI(n)}>
                <span className="grow tight"><strong>{x.job}</strong><span className="dim sm">{x.name}</span></span>
                <Tag tone={x.state === 'idle' ? '' : x.state}>{AG[x.state]}</Tag>
              </button>
            ))}
          </div>
          <div className="stack">
            <h3>{a.job}</h3>
            <p>{a.now}</p>
            <div className="rule">{TRANSCRIPT.slice(4, 8).map((m) => <MomentRow key={m.at} m={m} />)}</div>
            <input type="text" aria-label="Message this agent" placeholder={`Message ${a.name}`} />
          </div>
        </div>
      </div>
    </div>
  )
}
