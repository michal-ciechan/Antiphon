import { Code } from '@mantine/core'
import { Fragment } from 'react'

/** A title with its `code` shown as code: titles are one line of text, not Markdown. */
export function PlainCode({ children }: { children: string }) {
  const parts = children.split('`')
  if (parts.length % 2 === 0) return <>{children}</>
  return <>{parts.map((p, i) => (i % 2 === 1 ? <Code key={i} fz="0.92em">{p}</Code> : <Fragment key={i}>{p}</Fragment>))}</>
}
