import type { ReaderState, ReaderTokens } from './readerModel'
import { formatTokens } from './traceFormat'

const n = (value: number) => value.toLocaleString('en-US')
export const tokensTitle = (t: ReaderTokens) =>
  `${n(t.input)} tokens in, ${n(t.output)} out${t.cacheRead || t.cacheWrite ? `; ${n(t.cacheRead)} read from cache,
    ${n(t.cacheWrite)} written to it` : ''}`
export const tokensText = (t: ReaderTokens) => `${formatTokens(t.input)} in / ${formatTokens(t.output)} out`

export const STATE: Record<ReaderState, { label: string; color: string }> = {
  done: { label: 'Done', color: 'green' }, failed: { label: 'Failed', color: 'red' }, running: { label: 'Working', color: 'yellow' },
  stopped: { label: 'Stopped by a person', color: 'orange' },
}

/** Brings a step to the middle of the list that scrolls it. `scrollIntoView` would move every page around it as well. */
export function scrollToStep(root: HTMLElement | null, id: string) {
  requestAnimationFrame(() => {
    const step = root?.querySelector(`[data-step="${CSS.escape(id)}"]`)
    if (!step) return
    let box = step.parentElement
    while (box && !(box.scrollHeight > box.clientHeight && /auto|scroll/.test(getComputedStyle(box).overflowY))) box = box.parentElement
    const page = box ?? document.scrollingElement
    if (!page) return
    const top = box && box !== document.scrollingElement ? box.getBoundingClientRect().top : 0
    page.scrollTop += step.getBoundingClientRect().top - top - page.clientHeight / 2
  })
}
