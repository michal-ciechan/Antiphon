import { useEffect, useState } from 'react'
import { useKeptAnswers } from '../keptAnswers'
import { GRILL, NO_ANSWERS, answersText, type Answers } from './answers'
import { ALL_BUGS, BUGS, FIX_CHOICES, bugKey } from './bugs'
import './grill.css'
import './pack.css'
import { SHOTS } from './shots'
import { TOPICS, type Topic } from './topics'

type Tab = 'today' | 'A' | 'B' | 'C'

function useScheme(): 'light' | 'dark' {
  const read = () => {
    const set = document.documentElement.dataset.theme
    if (set === 'light' || set === 'dark') return set
    return window.matchMedia?.('(prefers-color-scheme: light)').matches ? 'light' : 'dark'
  }
  const [scheme, setScheme] = useState<'light' | 'dark'>(read)
  useEffect(() => {
    const update = () => setScheme(read())
    const query = window.matchMedia?.('(prefers-color-scheme: light)')
    query?.addEventListener('change', update)
    const watch = new MutationObserver(update)
    watch.observe(document.documentElement, { attributes: true, attributeFilter: ['data-theme'] })
    return () => {
      query?.removeEventListener('change', update)
      watch.disconnect()
    }
  }, [])
  return scheme
}

function TopicPage({ topic, answers, set }: { topic: Topic; answers: Answers; set: (a: Answers) => void }) {
  const [tab, setTab] = useState<Tab>('today')
  const [phone, setPhone] = useState(false)
  const option = topic.options.find((o) => o.id === tab)
  const pick = answers.picks[topic.id]
  const choose = (id: string) => set({ ...answers, picks: { ...answers.picks, [topic.id]: pick === id ? '' : id } })
  const best = topic.options.find((o) => o.id === topic.pick)
  return (
    <>
      <header>
        <h2 className="q">{topic.question}</h2>
      </header>
      <section className="stack" aria-label="What is wrong today">
        <h3>What is wrong today</h3>
        <ul className="stack wrongs">
          {topic.wrong.map((w) => (
            <li key={w}>{w}</li>
          ))}
        </ul>
      </section>
      <section className="stack" aria-label="Look and try">
        <div className="tabs" role="group" aria-label="What to show">
          <button className={`btn sm ${tab === 'today' ? 'on' : ''}`} aria-pressed={tab === 'today'} onClick={() => setTab('today')}>Today</button>
          {topic.options.map((o) => (
            <button key={o.id} className={`btn sm ${tab === o.id ? 'on' : ''}`} aria-pressed={tab === o.id} onClick={() => setTab(o.id)}>
              {o.id}. {o.name}
              {pick === o.id ? ' (your pick)' : ''}
            </button>
          ))}
          {option && (
            <button className="btn sm quiet" aria-pressed={phone} onClick={() => setPhone(!phone)}>{phone ? 'Show full width' : 'Show on a phone'}</button>
          )}
        </div>
        {option && (
          <p>
            <strong>Good:</strong> {option.gain} <strong>Costs:</strong> {option.cost}
          </p>
        )}
        <div className={`stage ${option && phone ? 'phone' : ''}`}>
          {option ? (
            <option.View key={option.id} />
          ) : (
            <div className="shots">
              {topic.today.map((s) => (
                <figure key={s.shot}>
                  <img src={SHOTS[s.shot]} alt={s.caption} />
                  <figcaption className="dim sm">{s.caption}</figcaption>
                </figure>
              ))}
            </div>
          )}
        </div>
      </section>
      <section className="stack" aria-label="Your pick">
        <h3>Your pick</h3>
        <div className="tabs">
          {topic.options.map((o) => (
            <button key={o.id} className={`btn ${pick === o.id ? 'on' : ''}`} aria-pressed={pick === o.id} onClick={() => choose(o.id)}>{o.id}. {o.name}</button>
          ))}
          <button className={`btn ${pick === 'none' ? 'on' : ''}`} aria-pressed={pick === 'none'} onClick={() => choose('none')}>None of these</button>
        </div>
        <p style={{ maxWidth: '76ch' }}>
          <strong>I would pick {topic.pick}, {best?.name.toLowerCase()}.</strong> {topic.because}
        </p>
        {topic.source && (
          <p className="dim sm">
            {topic.source.text}: <a href={topic.source.url} target="_blank" rel="noreferrer">source</a>
          </p>
        )}
      </section>
      <section aria-label="Questions">
        <h3>Now defend it</h3>
        <div className="rule">
          {topic.asks.map((q) => (
            <div key={q.id} className="ask">
              <strong>{q.q}</strong>
              <div className="tabs" role="group" aria-label={q.q}>
                {q.choices.map((c) => (
                  <button key={c} className={`btn sm ${answers.replies[q.id] === c ? 'on' : ''}`} aria-pressed={answers.replies[q.id] === c}
                    onClick={() => set({ ...answers, replies: { ...answers.replies, [q.id]: answers.replies[q.id] === c ? '' : c } })}>
                    {c}
                  </button>
                ))}
              </div>
              <span className="dim sm">My answer: {q.mine}</span>
            </div>
          ))}
        </div>
        <textarea id={`note-${topic.id}`} rows={3} aria-label="Your notes" placeholder="Anything else about this one" value={answers.notes[topic.id] ?? ''}
          onChange={(e) => set({ ...answers, notes: { ...answers.notes, [topic.id]: e.target.value } })} />
      </section>
    </>
  )
}

function BugsPage({ answers, set }: { answers: Answers; set: (a: Answers) => void }) {
  const reply = (values: Record<string, string>) => set({ ...answers, replies: { ...answers.replies, ...values } })
  return (
    <>
      <header>
        <h2 className="q">Which bugs should I fix?</h2>
        <p>These are faults, not matters of taste. I found them while taking the pictures and have not fixed any.</p>
        <div className="tabs">
          <button className="btn main" onClick={() => reply(Object.fromEntries(ALL_BUGS.map((b) => [bugKey(b), FIX_CHOICES[0]])))}>Fix all {ALL_BUGS.length}</button>
        </div>
      </header>
      {BUGS.map((g) => (
        <section key={g.group} aria-label={g.group}>
          <h3>{g.group}</h3>
          <div className="rule">
            {g.bugs.map((b) => (
              <div key={b.id} className="ask">
                <strong style={{ maxWidth: '76ch' }}>{b.what}</strong>
                <span>Fix: {b.fix}</span>
                <div className="tabs" role="group" aria-label={b.what}>
                  {FIX_CHOICES.map((c) => (
                    <button key={c} className={`btn sm ${answers.replies[bugKey(b)] === c ? 'on' : ''}`} aria-pressed={answers.replies[bugKey(b)] === c}
                      onClick={() => reply({ [bugKey(b)]: answers.replies[bugKey(b)] === c ? '' : c })}>
                      {c}
                    </button>
                  ))}
                </div>
                <span className="dim sm" style={{ overflowWrap: 'anywhere' }}>{b.where}</span>
              </div>
            ))}
          </div>
        </section>
      ))}
    </>
  )
}

function Summary({ answers, set, go }: { answers: Answers; set: (a: Answers) => void; go: (i: number) => void }) {
  const [copied, setCopied] = useState('')
  const text = answersText(TOPICS, answers)
  const left = TOPICS.filter((t) => !answers.picks[t.id])
  return (
    <>
      <header>
        <h2 className="q">Your answers</h2>
        <p>{left.length ? `${left.length} of ${TOPICS.length} have no pick yet.` : 'Every question has a pick.'} Copy this and paste it to Claude to start the work.</p>
      </header>
      {left.length > 0 && (
        <div className="tabs">
          {left.map((t) => (
            <button key={t.id} className="btn sm" onClick={() => go(TOPICS.indexOf(t))}>{t.nav}</button>
          ))}
        </div>
      )}
      <div className="row">
        <button className="btn main" onClick={() => navigator.clipboard.writeText(text).then(() => setCopied('Copied.'), () => setCopied('Could not copy. Select the text below instead.'))}>Copy my answers</button>
        {left.length > 0 && (
          <button className="btn" onClick={() => set({ ...answers, picks: { ...Object.fromEntries(TOPICS.map((t) => [t.id, t.pick])), ...Object.fromEntries(Object.entries(answers.picks).filter(([, v]) => v)) } })}>
            Use the recommended pick for the rest
          </button>
        )}
        <span role="status">{copied}</span>
      </div>
      <textarea id="answers-text" className="out" readOnly aria-label="Your answers as text" value={text} />
    </>
  )
}

/** The whole pack: 13 questions, today's page and three working options for each, the bugs found, and the answers to copy at the end. */
export function GrillPack({ start = 0 }: { start?: number }) {
  const scheme = useScheme()
  const [i, setI] = useState(start)
  const { answers: kept, save, file } = useKeptAnswers(GRILL)
  const answers = kept.all ?? NO_ANSWERS
  const set = (all: Answers) => save({ all })
  const go = (n: number) => {
    setI(n)
    window.scrollTo(0, 0)
  }
  const topic = TOPICS[i]
  const names = [...TOPICS.map((t) => t.nav), 'Bugs to fix', 'Your answers']
  const last = names.length - 1
  return (
    <div className="gx gp" data-look={scheme}>
      <div className="gx-shell">
        <nav className="toc" aria-label="Questions">
          <h1>Review pages: 13 choices</h1>
          <p className="dim sm" style={{ margin: '0 12px 12px' }}>Look, try the options, pick one. {file ? 'Saved on this computer.' : 'Saved in this browser.'}</p>
          {names.map((n, k) => (
            <button key={n} className={`pick ${k === i ? 'on' : ''}`} aria-current={k === i ? 'page' : undefined} onClick={() => go(k)}>
              <span className="grow">{n}</span>
              <span className="mark">{k < TOPICS.length ? (answers.picks[TOPICS[k].id] === 'none' ? 'None' : (answers.picks[TOPICS[k].id] ?? '')) : ''}</span>
            </button>
          ))}
        </nav>
        <div>
          <div className="mobile-nav">
            <select id="topic-select" aria-label="Question" value={i} onChange={(e) => go(Number(e.target.value))}>
              {names.map((n, k) => (
                <option key={n} value={k}>{n}</option>
              ))}
            </select>
          </div>
          <main className="page">
            {topic ? <TopicPage key={topic.id} topic={topic} answers={answers} set={set} /> : i === last ? <Summary answers={answers} set={set} go={go} /> : <BugsPage answers={answers} set={set} />}
            <div className="foot">
              <button className="btn" disabled={i === 0} onClick={() => go(i - 1)}>Previous</button>
              {i < last && <button className="btn main" onClick={() => go(i + 1)}>{i === last - 1 ? 'See my answers' : `Next: ${names[i + 1]}`}</button>}
            </div>
          </main>
        </div>
      </div>
    </div>
  )
}
