import { useState } from 'react'
import { PRS, type Holder, type Pr } from '../data'
import { Face, Tag, Wait } from '../ui'

const GROUPS: { holder: Holder; title: string; hint: string }[] = [
  { holder: 'you', title: 'Your move', hint: 'Nothing happens to these until you act' },
  { holder: 'stuck', title: 'Stuck', hint: 'Something broke and nobody has picked it up' },
  { holder: 'person', title: 'Waiting for someone else', hint: '' },
  { holder: 'antiphon', title: 'Antiphon is working', hint: '' },
  { holder: 'done', title: 'Ready to merge', hint: '' },
]
const of = (h: Holder) => PRS.filter((p) => p.holder === h)
const ACTION: Record<Holder, string> = { you: 'Decide', stuck: 'Start again', person: 'Remind', antiphon: 'Watch', done: 'Open' }

function Line({ pr, act = true }: { pr: Pr; act?: boolean }) {
  return (
    <div className="item">
      <Face name={pr.who} holder={pr.holder} />
      <div className="grow tight">
        <strong>{pr.title}</strong>
        <span className="sm">
          {pr.holder === 'you' ? '' : `${pr.who}: `}
          {pr.move}. <span className="dim">{pr.why}.</span>
        </span>
        <span className="dim sm">
          <span className="mono">{pr.id}</span> · {pr.author} · <Wait pr={pr} />
        </span>
      </div>
      {act && <button className={`btn sm ${pr.holder === 'you' || pr.holder === 'stuck' ? 'main' : 'quiet'}`}>{ACTION[pr.holder]}</button>}
    </div>
  )
}

/** A: one page for review runs and the review queue, grouped by whose move it is. */
export function ListByMove() {
  return (
    <div className="gx">
      <div className="pad">
        <div className="row">
          <h2 className="grow">Reviews</h2>
          <button className="btn sm">Filter</button>
          <button className="btn sm">New review</button>
        </div>
        {GROUPS.map((g) => (
          <section key={g.holder} className="stack">
            <div className="row">
              <h3>
                {g.title} <span className="dim">{of(g.holder).length}</span>
              </h3>
              <span className="dim sm">{g.hint}</span>
            </div>
            <div className="panel rule">
              {of(g.holder).map((p) => (
                <Line key={p.id} pr={p} />
              ))}
            </div>
          </section>
        ))}
      </div>
    </div>
  )
}

/** B: the same groups as board columns. */
export function ListBoard() {
  const cols: Holder[][] = [['you', 'stuck'], ['person'], ['antiphon', 'done']]
  const titles = ['Your move', 'Waiting for someone else', 'Antiphon, or ready to merge']
  return (
    <div className="gx">
      <div className="pad">
        <h2>Reviews</h2>
        <div className="three">
          {cols.map((c, i) => (
            <section key={titles[i]} className="stack">
              <h3>
                {titles[i]} <span className="dim">{c.flatMap(of).length}</span>
              </h3>
              {c.flatMap(of).map((p) => (
                <div key={p.id} className="panel tight">
                  <strong>{p.title}</strong>
                  <span className="sm">{p.move}</span>
                  <span className="row dim sm">
                    <Face name={p.who} holder={p.holder} /> {p.who} · <Wait pr={p} />
                  </span>
                </div>
              ))}
            </section>
          ))}
        </div>
      </div>
    </div>
  )
}

/** C: a dense table with saved views, for people who watch many repos. */
export function ListTable() {
  const [view, setView] = useState<'you' | 'all' | 'late'>('all')
  const rows = PRS.filter((p) => view === 'all' || (view === 'you' ? p.holder === 'you' : p.late))
  const views = [['you', 'Your move'], ['late', 'Late'], ['all', 'Everything']] as const
  return (
    <div className="gx">
      <div className="pad">
        <div className="row">
          <h2 className="grow">Reviews</h2>
          {views.map(([k, label]) => (
            <button key={k} className={`btn sm ${view === k ? 'on' : ''}`} aria-pressed={view === k} onClick={() => setView(k)}>
              {label}
            </button>
          ))}
        </div>
        <div className="xscroll">
          <table style={{ minWidth: 720 }}>
            <thead>
              <tr>
                <th>Pull request</th>
                <th>Whose move</th>
                <th>What they do</th>
                <th>Open</th>
                <th>Waiting</th>
              </tr>
            </thead>
            <tbody>
              {rows.map((p) => (
                <tr key={p.id}>
                  <td>
                    <strong>{p.title}</strong>
                    <br />
                    <span className="mono dim">{p.id}</span>
                  </td>
                  <td>
                    <Tag tone={p.holder === 'person' ? '' : p.holder}>{p.who}</Tag>
                  </td>
                  <td>{p.move}</td>
                  <td>{p.blockers > 0 ? <span className="red">{p.blockers} blocks</span> : p.open}</td>
                  <td>
                    <Wait pr={p} />
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      </div>
    </div>
  )
}
