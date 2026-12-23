import { useState } from 'react'
import { FINDINGS, PRS } from '../data'
import { Code, Face, PrTitle, Tag } from '../ui'

const f1 = FINDINGS[0]
const rest = FINDINGS.filter((f) => f.weight === 'fix')

function Tabs({ names }: { names: string[] }) {
  const [on, setOn] = useState(names[0])
  return (
    <div className="row" role="tablist" style={{ borderBottom: '1px solid var(--line)', gap: 4 }}>
      {names.map((n) => (
        <button key={n} role="tab" aria-selected={on === n} className="btn sm quiet" style={on === n ? { color: 'var(--ink)', borderBottom: '2px solid var(--blue)', borderRadius: 0 } : { borderRadius: 0 }} onClick={() => setOn(n)}>{n}</button>
      ))}
    </div>
  )
}

/** A: a brief. State, blocker and decision come first, everything else is below or in Details. */
export function RunBrief() {
  return (
    <div className="gx">
      <div className="pad">
        <div className="row top"><div className="grow"><PrTitle /></div><button className="btn sm">More</button></div>
        <div className="two">
          <div className="stack" style={{ gap: 20 }}>
            <Tabs names={['Findings 9', 'What happened', 'Details']} />
            <div className="stack">
              <span className="row sm"><Tag tone="blocks">Blocks approval</Tag><span className="dim">{f1.stateText}</span></span>
              <h3>{f1.short}</h3>
              <p>{f1.body}</p>
              <Code finding={f1} />
              <p><strong>Fix:</strong> <span className="mono">{f1.fix}</span></p>
            </div>
            <div className="tight">
              <h4 className="dim">Should be fixed</h4>
              <div className="rule">
                {rest.map((f) => <div key={f.key} className="item"><div className="grow tight"><strong>{f.short}</strong><span className="dim sm">{f.stateText}</span></div></div>)}
              </div>
              <button className="link sm">3 worth a look, 2 kept back</button>
            </div>
          </div>
          <aside className="panel stack">
            <span className="row"><Face name="You" holder="you" /><strong>Your move</strong></span>
            <p>Approve this or send it back. Antiphon has used its three automatic rounds.</p>
            <button className="btn main">Send back to Alice</button>
            <button className="btn">Approve anyway</button>
            <div className="tight sm" style={{ borderTop: '1px solid var(--line)', paddingTop: 12 }}>
              <span><strong>Risky because</strong> it changes a public API and the database change cannot be undone.</span>
              <span className="dim">3 rounds · about $6 · started 2 days ago</span>
            </div>
          </aside>
        </div>
      </div>
    </div>
  )
}

/** B: a single column with no tabs, read from top to bottom, with the decision fixed at the foot. */
export function RunStory() {
  return (
    <div className="gx">
      <div className="pad" style={{ maxWidth: 780, margin: '0 auto' }}>
        <PrTitle />
        <p style={{ fontSize: 17 }}>Lets merchants refund part of a payment. Antiphon reviewed it three times. <strong>One problem blocks approval</strong>, and three more should be fixed.</p>
        <div className="stack">
          <h3 className="red">{f1.short}</h3>
          <p>{f1.body}</p>
          <Code finding={f1} />
        </div>
        <div className="rule">{rest.map((f) => <div key={f.key} className="item"><div className="tight"><strong>{f.short}</strong><span className="dim sm">{f.stateText}</span></div></div>)}</div>
        {['Smaller things (5)', 'What happened so far', 'How it was reviewed: models, cost, workflow, settings'].map((s) => <details key={s}><summary>{s}</summary><p className="dim" style={{ paddingTop: 8 }}>Opens here, on the same page.</p></details>)}
      </div>
      <div className="dock row"><span className="grow wide-only">Your move. Waiting 4 hours.</span><button className="btn">Approve anyway</button><button className="btn main">Send back to Alice</button></div>
    </div>
  )
}

/** C: a workspace. List, finding and decision in three panes, like today, with the header cut to two lines. */
export function RunWorkspace() {
  const [k, setK] = useState('F1')
  const f = FINDINGS.find((x) => x.key === k) ?? f1
  return (
    <div className="gx">
      <div className="pad">
        <div className="row top"><div className="grow"><PrTitle /></div><Tag tone="you">Your move</Tag><button className="btn sm">More</button></div>
        <div style={{ display: 'grid', gap: 16 }} className="ws">
          <div>{FINDINGS.map((x) => <button key={x.key} className={`pick ${x.key === k ? 'on' : ''}`} style={{ padding: '8px 10px' }} onClick={() => setK(x.key)}><span className="tight"><span>{x.short}</span><span className={`sm ${x.weight === 'blocks' ? 'red' : 'dim'}`}>{x.severity}</span></span></button>)}</div>
          <div className="stack"><h3>{f.short}</h3><p>{f.body}</p><Code finding={f} /><p><strong>Fix:</strong> {f.fix}</p></div>
          <div className="panel stack"><strong>Decide</strong><button className="btn main">Send back to Alice</button><button className="btn">Approve anyway</button><p className="dim sm">Three automatic rounds used. One blocker open.</p></div>
        </div>
        <style>{'@container (min-width: 900px) { .gx .ws { grid-template-columns: 260px minmax(0, 1fr) 240px; } }'}</style>
      </div>
    </div>
  )
}

const mine = PRS.filter((p) => p.holder === 'you')
function NavBody() {
  return (
    <div className="pad">
      <h2>3 things need you</h2>
      <div className="rule">{mine.map((p) => <div key={p.id} className="item"><div className="tight"><strong>{p.title}</strong><span className="dim sm">{p.move} · {p.wait}</span></div></div>)}</div>
    </div>
  )
}
function Side({ items }: { items: [string, string, number?][] }) {
  const [on, setOn] = useState(items[0][0])
  const cur = items.find(([n]) => n === on)
  return (
    <div className="gx">
      <div className="side">
        <nav aria-label="Main">
          {items.map(([n, , c]) => <button key={n} className={`pick ${on === n ? 'on' : ''}`} onClick={() => setOn(n)}><span className="grow">{n}</span>{c ? <Tag tone="you">{c}</Tag> : null}</button>)}
        </nav>
        {on === items[0][0] ? <NavBody /> : <div className="pad" style={{ alignContent: 'start' }}><h2>{on}</h2><p>{cur?.[1]}</p></div>}
      </div>
    </div>
  )
}

/** A: five places. Click each to see what moves into it. */
export function NavFive() {
  return <Side items={[['Needs you', '', 3], ['Reviews', 'Takes in Reviews, Review queue, Changes, and review statistics and costs.'], ['Work', 'Takes in Cockpit, Boards, Workflows, Plans and Orchestrator.'], ['Agents', 'Takes in Agents, Delegations, Schedules and Hosts.'], ['Settings', 'Takes in Settings, Channels, Credentials, Review policy, Rules and Guides.']]} />
}

/** B: three places and a search box that jumps anywhere. */
export function NavThree() {
  return <Side items={[['Needs you', '', 3], ['Everything', 'One list of pull requests, cards and agent tasks, with saved filters.'], ['Settings', 'All set-up. Press Ctrl K anywhere to jump to a pull request, card, agent or setting by name.']]} />
}

/** C: keep today's 14 links, but in named groups. */
export function NavGroups() {
  const groups: [string, string[]][] = [['For you', ['Home', 'Inbox', 'Review queue']], ['Work', ['Cockpit', 'Boards', 'Workflows', 'Reviews', 'Scenarios']], ['Machines', ['Agents', 'Orchestrator', 'Schedules', 'Hosts', 'Channels']], ['', ['Settings']]]
  return (
    <div className="gx">
      <div className="side">
        <nav aria-label="Main" style={{ gridAutoFlow: 'row', gridAutoColumns: 'auto' }}>
          {groups.map(([g, links]) => <div key={g} style={{ paddingBottom: 10 }}>{g && <span className="dim sm" style={{ padding: '0 12px' }}>{g}</span>}{links.map((l) => <button key={l} className={`pick ${l === 'Home' ? 'on' : ''}`} style={{ padding: '6px 12px' }}>{l}</button>)}</div>)}
        </nav>
        <NavBody />
      </div>
    </div>
  )
}

function LookSample({ look }: { look?: string }) {
  return (
    <div className="gx" data-look={look}>
      <div className="pad">
        <PrTitle />
        <div className="half">
          <div className="stack">
            <span className="row sm"><Tag tone="blocks">Blocks approval</Tag></span>
            <h3>{f1.short}</h3>
            <p>{f1.body}</p>
            <Code finding={f1} />
          </div>
          <div className="panel stack">
            <span className="row"><Face name="You" holder="you" /><strong>Your move</strong></span>
            <p>Approve this or send it back.</p>
            <button className="btn main">Send back to Alice</button>
            <button className="btn">Approve anyway</button>
            <span className="row"><Tag tone="fix">Should be fixed</Tag><Tag tone="antiphon">Antiphon</Tag><Tag tone="done">Done</Tag></span>
          </div>
        </div>
      </div>
    </div>
  )
}
/** A: dark and calm. Colour only marks whose move it is and what is wrong. */
export const LookDark = () => <LookSample />
/** B: light, for daytime and for screens you share. */
export const LookLight = () => <LookSample look="light" />
/** C: both, following the computer's own setting. */
export const LookBoth = () => <div style={{ display: 'grid' }}><LookSample look="light" /><LookSample /></div>
