import { useEffect, useState } from 'react'

/** Anything answered in Storybook. `at` says when, so the newest version of an answer wins. */
export interface Kept {
  at?: number
}
export type KeptAnswers<T extends Kept> = Record<string, T>

/**
 * Answers given in Storybook. Storybook's server writes them to a file (scripts/storybook-answers.mjs); this browser keeps a copy, which is
 * all there is when Storybook is a built page without a server.
 */
export interface AnswerStore<T extends Kept> {
  name: string
  /** The localStorage key of this browser's copy. */
  key: string
  /** An older copy in this browser, from before answers had a file. */
  upgrade?: (saved: unknown) => KeptAnswers<T>
}

export function loadKept<T extends Kept>({ key, upgrade }: AnswerStore<T>): KeptAnswers<T> {
  try {
    const saved: unknown = JSON.parse(localStorage.getItem(key) ?? 'null')
    if (!saved || typeof saved !== 'object') return {}
    return upgrade ? upgrade(saved) : (saved as KeptAnswers<T>)
  } catch {
    return {}
  }
}

function keepHere<T extends Kept>({ key }: AnswerStore<T>, answers: KeptAnswers<T>) {
  try {
    localStorage.setItem(key, JSON.stringify(answers))
  } catch {
    // The file still has them.
  }
}

/** The newest of each answer. The file wins a tie. */
export function newest<T extends Kept>(here: KeptAnswers<T>, file: KeptAnswers<T>): KeptAnswers<T> {
  const all = { ...here }
  for (const [id, answer] of Object.entries(file)) if ((answer.at ?? 0) >= (here[id]?.at ?? 0)) all[id] = answer
  return all
}

async function ask<T extends Kept>({ name }: AnswerStore<T>, changes?: KeptAnswers<T>): Promise<{ file: string; answers: KeptAnswers<T> }> {
  const response = await fetch(`/__answers/${name}`, changes
    ? { method: 'PATCH', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(changes), keepalive: true }
    : undefined)
  if (!response.ok) throw new Error(`${response.status}`)
  return (await response.json()) as { file: string; answers: KeptAnswers<T> }
}

export function useKeptAnswers<T extends Kept>(store: AnswerStore<T>) {
  const [answers, setAnswers] = useState(() => loadKept(store))
  /** Where they are written: a file, only this browser, or not known yet. */
  const [file, setFile] = useState<string | null>()

  useEffect(() => {
    let here = true
    ask(store).then((saved) => {
      if (!here) return
      const mine = loadKept(store)
      const all = newest(mine, saved.answers)
      keepHere(store, all)
      setAnswers(all)
      setFile(saved.file)
      const missing = Object.fromEntries(Object.entries(mine).filter(([id]) => all[id] === mine[id]))
      if (Object.keys(missing).length) return ask(store, missing).then(() => {})
    }).catch(() => here && setFile(null))
    return () => { here = false }
  }, [store])

  const save = (changes: KeptAnswers<T>) => {
    const at = Date.now()
    const stamped = Object.fromEntries(Object.entries(changes).map(([id, answer]) => [id, { ...answer, at }])) as KeptAnswers<T>
    // Read first, so two open stories do not wipe each other's answers.
    const all = { ...newest(loadKept(store), answers), ...stamped }
    keepHere(store, all)
    setAnswers(all)
    ask(store, stamped).then((saved) => setFile(saved.file), () => setFile(null))
  }
  return { answers, save, file }
}

/** Says where the answers are, since losing them is worse than reading one more line. */
export const keptWhere = (file: string | null | undefined) =>
  file === undefined ? '' : file ? `Saved in ${file}` : 'Saved in this browser only: Storybook’s server did not take them. Copy them before you close it.'
