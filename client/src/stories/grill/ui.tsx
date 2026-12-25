import type { ReactNode } from 'react'
import type { Finding, Holder, Pr } from './data'

const initials = (name: string) =>
  name.split(' ').slice(0, 2).map((w) => w[0]).join('')

/** Who holds the pull request: blue is you, teal is Antiphon, red is stuck. Everyone else is plain. */
export function Face({ name, holder = 'person' }: { name: string; holder?: Holder }) {
  const text = holder === 'you' ? 'You' : holder === 'antiphon' ? 'A' : holder === 'stuck' ? '!' : initials(name)
  return (
    <span className={`face ${holder}`} title={name} aria-hidden style={holder === 'you' ? { fontSize: 10 } : undefined}>
      {text}
    </span>
  )
}

export function Tag({ tone = '', children }: { tone?: string; children: ReactNode }) {
  return <span className={`tag ${tone}`}>{children}</span>
}

export function Code({ finding }: { finding: Finding }) {
  return (
    <div className="code" tabIndex={0} aria-label={`Code in ${finding.file}`}>
      {finding.code.map(([line, kind], i) => (
        <div key={i} className={kind}>
          {kind === 'old' ? '- ' : kind === 'new' ? '+ ' : '  '}
          {line}
        </div>
      ))}
    </div>
  )
}

export function Wait({ pr }: { pr: Pr }) {
  return <span className={`sm ${pr.late ? 'late' : 'dim'}`}>{pr.late ? `Late: ${pr.wait}` : pr.wait}</span>
}

export function PrTitle({ sub = 'Alice Smith wants to merge asmith/refund-idempotency into main', id = 'payments-api#612', title = 'Refunds: idempotency keys and partial refunds' }) {
  return (
    <div className="tight">
      <h2>{title}</h2>
      <p className="dim sm">
        <span className="mono">{id}</span> · {sub}
      </p>
    </div>
  )
}
