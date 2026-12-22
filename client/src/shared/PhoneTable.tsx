import { Table, type TableProps } from '@mantine/core'
import { useId } from 'react'
import { usePhoneSuggestion } from './usePhone'

/**
 * Where a column goes when a row is folded onto a few short lines: `fit` takes the room it needs, `grow` fills what is left of its line,
 * `rest` does too but moves to a new line rather than shrink, `half` shares a line with another, `line` has one to itself,
 * `hide` is left out (only for what another cell already says).
 */
type Fold = 'fit' | 'grow' | 'rest' | 'half' | 'line' | 'hide'
interface FoldedColumn {
  as: Fold
  /** Columns are placed by this, then left to right. Default 0. */
  order?: number
  /** Says what a bare value is, since the table's head is gone. */
  label?: string
}

export type PhoneLayout =
  | { rows: (Fold | FoldedColumn)[] }
  /** The table keeps its shape and scrolls sideways inside its own box. */
  | { scroll: number }

const FOLDED: Record<Fold, string> = {
  fit: 'flex: 0 1 auto',
  grow: 'flex: 1 1 0; min-width: 7rem',
  rest: 'flex: 1 1 auto',
  half: 'flex: 1 1 40%',
  line: 'flex: 1 1 100%',
  hide: 'display: none',
}

function rowCss(id: string, columns: (Fold | FoldedColumn)[]): string {
  const at = `[data-phone-rows="${id}"]`
  const cell = `${at} > tbody > tr > td`
  return [
    `${at} { display: block; min-width: 0 !important; }`,
    `${at} > thead { display: none; }`,
    `${at} > tbody { display: block; }`,
    `${at} > tbody > tr { display: flex; flex-wrap: wrap; align-items: center; gap: 4px 10px; padding: 8px 10px; }`,
    `${at} > tbody > tr:not(:last-child) { border-bottom: 1px solid var(--table-border-color); }`,
    `${cell} { display: block; width: auto; max-width: 100%; padding: 0; border: 0; overflow-wrap: anywhere; }`,
    `${cell}:empty { display: none; }`,
    // Buttons keep their words: a row of them goes on to the next line instead.
    `${cell} .mantine-Button-root { flex-shrink: 0; padding-inline: 8px; }`,
    `${cell} > .mantine-Group-root:has(> .mantine-Button-root) { flex-wrap: wrap; }`,
    `${cell}[colspan] { flex: 1 1 100%; }`,
    ...columns.map((column, i) => {
      const { as, order = 0, label } = typeof column === 'string' ? { as: column } : column
      const nth = `${cell}:nth-child(${i + 1}):not([colspan])`
      return [
        `${nth} { ${FOLDED[as]}; order: ${order}; }`,
        as === 'half' ? `${nth} .mantine-InputWrapper-root { width: 100% !important; }` : '',
        label
          ? `${nth}:not(:empty)::before { content: "${label} "; color: var(--mantine-color-dimmed); `
            + 'font-size: var(--mantine-font-size-xs); }'
          : '',
        label ? `${nth} > * { display: inline-flex; vertical-align: middle; }` : '',
      ].join('')
    }),
  ].join('\n')
}

/** A Mantine table that fits a phone. Anywhere wider, and while the suggestion `phone-wide` is off, it is the plain table. */
export function PhoneTable({ phone, ...props }: TableProps & { phone: PhoneLayout }) {
  const folded = usePhoneSuggestion('phone-wide')
  const id = useId()
  if (!folded) return <Table {...props} />
  if ('scroll' in phone)
    return (
      <Table.ScrollContainer minWidth={phone.scroll} type="native">
        <Table {...props} />
      </Table.ScrollContainer>
    )
  return (
    <>
      <style>{rowCss(id, phone.rows)}</style>
      <Table {...props} data-phone-rows={id} />
    </>
  )
}
