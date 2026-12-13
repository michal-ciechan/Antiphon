import { describe, expect, it } from 'vitest'
import { JOBS, type JobId } from './scenario'

/**
 * Storybook indexes each story file without running it, and refuses a default export that is not an object literal
 * ("CSF: default export must be an object"), which fails the whole scenario book build. So every scenario file exports
 * `{ ...scenarioMeta(job), title: '<the literal title>' }`, and the literal must say what scenarioMeta says.
 */
const sources = import.meta.glob<string>('./J*.stories.tsx', { eager: true, query: '?raw', import: 'default' })

describe('GitHub #240/#241: the scenario files are indexable', () => {
  it('has one file per job', () => {
    const jobs = Object.keys(sources).map((path) => /\.\/(J\d+)-/.exec(path)?.[1]).sort()
    expect(jobs).toEqual(Object.keys(JOBS).sort())
  })

  it.each(Object.entries(sources))('%s exports an object literal with the job title', (path, source) => {
    const job = /\.\/(J\d+)-/.exec(path)![1] as JobId
    expect(source).not.toMatch(/export default scenarioMeta\(/)
    const title = /export default \{[\s\S]*?title: '((?:[^'\\]|\\.)*)'/.exec(source)?.[1]
    expect(title).toBe(`Scenarios/${job} ${JOBS[job]}`)
  })
})
