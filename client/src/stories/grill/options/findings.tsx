import { useState } from 'react'
import { FINDINGS, WEIGHTS, type Finding, type Weight } from '../data'
import { Code, Tag } from '../ui'

const ORDER: Weight[] = ['blocks', 'fix', 'consider', 'noted']
const by = (w: Weight) => FINDINGS.filter((f) => f.weight === w)

function Answer({ who = 'reviewer' }: { who?: 'reviewer' | 'author' }) {
  const [said, setSaid] = useState<string | null>(null)
  const main = who === 'author' ? ['I will fix it', 'It is fixed', 'This is wrong'] : ['Must be fixed', 'Not a problem']
  if (said)
    return (
      <p className="sm" role="status">
        You said: {said.toLowerCase()}. <button className="link" onClick={() => setSaid(null)}>Undo</button>
      </p>
    )
  return (
    <div className="row">
      {main.map((m) => (
        <button key={m} className="btn sm" onClick={() => setSaid(m)}>{m}</button>
      ))}
      <button className="btn sm quiet">Ask a question</button>
    </div>
  )
}

function Body({ f, who }: { f: Finding; who?: 'reviewer' | 'author' }) {
  return (
    <div className="stack">
      <p>{f.body}</p>
      <div className="tight">
        <span className="mono dim">{f.file}:{f.line}</span>
        <Code finding={f} />
      </div>
      <p><strong>Fix:</strong> <span className={/[;(]/.test(f.fix) ? 'mono' : ''}>{f.fix}</span></p>
      {f.why && <p className="dim sm">Why Antiphon checks this: {f.why}</p>}
      <Answer who={who} />
    </div>
  )
}

/** A: grouped by what it means for you. Blockers open, small stuff folded and counted. */
export function FindingsGrouped() {
  return (
    <div className="gx">
      <div className="pad">
        {ORDER.map((w) => (
          <details key={w} open={w === 'blocks' || w === 'fix'}>
            <summary>
              <strong style={{ fontSize: 17 }}>{WEIGHTS[w].label}</strong> <span className="dim">{by(w).length} · {WEIGHTS[w].hint}</span>
            </summary>
            <div className="panel rule" style={{ marginTop: 10 }}>
              {by(w).map((f) => (
                <details key={f.key} className="item" style={{ display: 'block' }} open={w === 'blocks'}>
                  <summary>
                    <strong>{f.short}</strong> <span className="dim sm">· {f.stateText}</span>
                  </summary>
                  <div style={{ paddingTop: 12 }}><Body f={f} /></div>
                </details>
              ))}
            </div>
          </details>
        ))}
      </div>
    </div>
  )
}

/** B: one at a time, worst first. Good on a phone and when you are tired. Use the buttons or J and K. */
export function FindingsFocus() {
  const list = FINDINGS.filter((f) => f.weight !== 'noted')
  const [i, setI] = useState(0)
  const f = list[i]
  const go = (d: number) => setI((n) => Math.min(list.length - 1, Math.max(0, n + d)))
  return (
    <div className="gx" tabIndex={-1} onKeyDown={(e) => (e.key === 'j' ? go(1) : e.key === 'k' ? go(-1) : undefined)}>
      <div className="pad">
        <div className="row">
          <span className="dim grow">{i + 1} of {list.length}</span>
          <button className="btn sm" disabled={i === 0} onClick={() => go(-1)}>Previous</button>
          <button className="btn sm" disabled={i === list.length - 1} onClick={() => go(1)}>Next</button>
        </div>
        <div className="bar" aria-hidden><i style={{ width: `${((i + 1) / list.length) * 100}%`, background: 'var(--blue)' }} /></div>
        <div className="tight">
          <span className="row sm"><Tag tone={f.weight}>{WEIGHTS[f.weight].label}</Tag> <span className="dim">{f.stateText}</span></span>
          <h2>{f.short}</h2>
        </div>
        <Body f={f} />
      </div>
    </div>
  )
}

/** C: by file, next to the code, the way GitHub shows comments. */
export function FindingsByFile() {
  const files = [...new Set(FINDINGS.filter((f) => f.weight !== 'noted').map((f) => f.file))]
  return (
    <div className="gx">
      <div className="pad">
        {files.map((file) => (
          <section key={file} className="stack">
            <h3 className="mono">{file}</h3>
            {FINDINGS.filter((f) => f.file === file && f.weight !== 'noted').map((f) => (
              <div key={f.key}>
                <Code finding={f} />
                <div className="panel tight" style={{ marginTop: 6 }}>
                  <span className="row"><Tag tone={f.weight}>{f.severity}</Tag> <strong>{f.short}</strong></span>
                  <p className="sm">{f.body}</p>
                  <Answer who="author" />
                </div>
              </div>
            ))}
          </section>
        ))}
      </div>
    </div>
  )
}
