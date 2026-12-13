// GitHub #238: the screens capture's pure helpers (scripts/screens-lib.mjs).
import { describe, expect, it } from 'vitest'
// @ts-expect-error -- a plain ESM script without type declarations
import * as lib from './screens-lib.mjs'

const files: Record<string, string> = {
  'src/features/home/HomePage.stories.tsx': "import { HomePage } from './HomePage'\nexport default {}\n",
  'src/features/home/HomePage.tsx': "import { Badge } from '../../components/Badge'\nimport './home.css'\n",
  'src/features/home/home.css': '.home {}',
  'src/components/Badge.tsx': "export { tone } from './tone.js'\nexport const Badge = () => null\n",
  'src/components/tone.ts': 'export const tone = 1',
  'src/components/Badge.stories.tsx': "import { Badge } from './Badge'\n",
  'src/other/Other.stories.tsx': "import { thing } from 'some-package'\n",
  '.storybook/preview.tsx': "import { theme } from '../src/theme'\n",
  'src/theme.ts': 'export const theme = {}',
}
const reader = {
  readFile: (f: string) => files[f] ?? null,
  exists: (f: string) => f in files,
}
const storyFiles = Object.keys(files).filter((f) => f.endsWith('.stories.tsx'))

describe('screens-lib', () => {
  it('parses static, re-export, dynamic, require and CSS imports, ignoring comments', () => {
    const imports = lib.parseImports(
      "import a from './a'\nimport type { B } from \"./b\"\nexport * from './c'\nexport { d } from './d'\nconst e = import('./e')\n"
        + "// import x from './commented'\n/* import y from './block' */\nrequire('./f')\n@import './g.css';\nimport './side-effect'\n",
    )
    expect(imports.sort()).toEqual(['./a', './b', './c', './d', './e', './f', './g.css', './side-effect'].sort())
  })

  it('resolves relative imports with extensions, index files and .js naming a .ts file; packages resolve to null', () => {
    const exists = (f: string) => ['src/a/x.tsx', 'src/b/index.ts', 'src/c/tone.ts'].includes(f)
    expect(lib.resolveImport('src/a/y.tsx', './x', exists)).toBe('src/a/x.tsx')
    expect(lib.resolveImport('src/a/y.tsx', '../b', exists)).toBe('src/b/index.ts')
    expect(lib.resolveImport('src/c/z.ts', './tone.js', exists)).toBe('src/c/tone.ts')
    expect(lib.resolveImport('src/a/y.tsx', 'react', exists)).toBeNull()
    expect(lib.resolveImport('src/a/y.tsx', './missing', exists)).toBeNull()
  })

  it('matches story globs', () => {
    const re = lib.globToRegExp('src/**/*.stories.{ts,tsx}')
    expect(re.test('src/a/b/C.stories.tsx')).toBe(true)
    expect(re.test('src/C.stories.ts')).toBe(true)
    expect(re.test('src/C.test.tsx')).toBe(false)
    expect(re.test('other/C.stories.tsx')).toBe(false)
  })

  it('finds stories that changed or import a changed file, transitively, with why', () => {
    const result = lib.affectedStories({
      storyFiles,
      changedFiles: ['client/src/components/tone.ts', 'server/Program.cs'],
      workdir: 'client',
      ...reader,
      previewFiles: ['.storybook/preview.tsx'],
    })
    expect(result.global).toBe(false)
    expect(result.files).toEqual([
      { file: 'src/components/Badge.stories.tsx', why: 'imports client/src/components/tone.ts' },
      { file: 'src/features/home/HomePage.stories.tsx', why: 'imports client/src/components/tone.ts' },
    ])
  })

  it('counts a changed story file and a changed stylesheet', () => {
    const result = lib.affectedStories({
      storyFiles,
      changedFiles: ['client/src/other/Other.stories.tsx', 'client/src/features/home/home.css'],
      workdir: 'client',
      ...reader,
    })
    expect(result.files).toEqual([
      { file: 'src/features/home/HomePage.stories.tsx', why: 'imports client/src/features/home/home.css' },
      { file: 'src/other/Other.stories.tsx', why: 'changed story file' },
    ])
  })

  it('treats a .storybook change or a file the preview imports as affecting every story', () => {
    const viaPreview = lib.affectedStories({
      storyFiles,
      changedFiles: ['client/src/theme.ts'],
      workdir: 'client',
      ...reader,
      previewFiles: ['.storybook/preview.tsx'],
    })
    expect(viaPreview.global).toBe(true)
    expect(viaPreview.files).toHaveLength(storyFiles.length)
    expect(viaPreview.files[0].why).toBe('the Storybook preview imports client/src/theme.ts')
    const direct = lib.affectedStories({ storyFiles, changedFiles: ['client/.storybook/preview.tsx'], workdir: 'client', ...reader })
    expect(direct.global).toBe(true)
  })

  it('affects nothing when no change is under the workdir', () => {
    expect(lib.affectedStories({ storyFiles, changedFiles: ['server/A.cs'], workdir: 'client', ...reader }).files).toEqual([])
  })

  it('flags overlapping unrelated controls, but not a control inside another', () => {
    const findings = lib.layoutFindings(
      [
        { id: 0, role: 'button', text: 'Save', rect: { x: 10, y: 10, width: 80, height: 30 }, ancestors: [] },
        { id: 1, role: 'button', text: 'Cancel', rect: { x: 60, y: 12, width: 80, height: 30 }, ancestors: [] },
        { id: 2, role: 'link', text: 'Card', rect: { x: 300, y: 10, width: 200, height: 100 }, ancestors: [] },
        { id: 3, role: 'button', text: 'Menu', rect: { x: 310, y: 20, width: 30, height: 30 }, ancestors: [2] },
      ],
      { width: 1440, height: 900 },
    )
    expect(findings).toEqual([
      { kind: 'overlap', element: 'button "Save"', other: 'button "Cancel"', rect: { x: 60, y: 12, width: 30, height: 28 } },
    ])
  })

  it('lets a small reachable control sit over a much bigger sibling (a corner menu), but flags one the bigger control covers', () => {
    // Measured on Home/TasksSection: the menu pokes 3 px out of the card's corner.
    const card = { id: 0, role: 'button', text: 'Open CARD-1', rect: { x: 72, y: 116, width: 254, height: 63 }, ancestors: [], onTop: true }
    const menu = { id: 1, role: 'button', text: 'Task menu', rect: { x: 301, y: 113, width: 28, height: 28 }, ancestors: [] }
    const viewport = { width: 1440, height: 900 }
    expect(lib.layoutFindings([card, { ...menu, onTop: true }], viewport)).toEqual([])
    expect(lib.layoutFindings([card, { ...menu, onTop: false }], viewport)).toEqual([
      { kind: 'overlap', element: 'button "Open CARD-1"', other: 'button "Task menu"', rect: { x: 301, y: 116, width: 25, height: 25 } },
    ])
    // Two controls of a size are never a design overlay, whichever is on top.
    const save = { id: 2, role: 'button', text: 'Save', rect: { x: 10, y: 10, width: 80, height: 30 }, ancestors: [], onTop: true }
    const cancel = { id: 3, role: 'button', text: 'Cancel', rect: { x: 60, y: 12, width: 80, height: 30 }, ancestors: [], onTop: true }
    expect(lib.layoutFindings([save, cancel], viewport)).toHaveLength(1)
  })

  it('flags clipped controls: text cut off, past the viewport edge, or cut by a clipping ancestor', () => {
    const findings = lib.layoutFindings(
      [
        { id: 0, role: 'button', text: 'A very long label', rect: { x: 0, y: 0, width: 50, height: 20 }, ancestors: [], textOverflow: true },
        { id: 1, role: 'button', text: 'Edge', rect: { x: 360, y: 0, width: 60, height: 20 }, ancestors: [] },
        { id: 2, role: 'tab', text: 'Hidden', rect: { x: 100, y: 100, width: 60, height: 20 }, ancestors: [], clippedBy: 'div.tabs' },
      ],
      { width: 390, height: 844 },
    )
    expect(findings.map((f: { kind: string; element: string; other: string }) => `${f.kind}: ${f.element} / ${f.other}`)).toEqual([
      'clipped: button "A very long label" / its own box (text cut off)',
      'clipped: button "Edge" / the viewport edge',
      'clipped: tab "Hidden" / div.tabs',
    ])
  })

  it('marks findings introduced when the base did not have them; a new story has all introduced', () => {
    const head = [
      { kind: 'overlap', element: 'button "A"', other: 'button "B"' },
      { kind: 'clipped', element: 'button "C"', other: 'the viewport edge' },
    ]
    const base = [{ kind: 'overlap', element: 'button "A"', other: 'button "B"' }]
    expect(lib.markIntroduced(head, base).map((f: { introduced: boolean }) => f.introduced)).toEqual([false, true])
    expect(lib.markIntroduced(head, null).every((f: { introduced: boolean }) => f.introduced)).toBe(true)
  })

  it('diffs pixels, counting area only one image covers as changed', () => {
    const image = (width: number, height: number, rgba: number[]) => ({
      width,
      height,
      data: new Uint8ClampedArray(Array.from({ length: width * height }, () => rgba).flat()),
    })
    const same = lib.diffPixels(image(2, 2, [10, 10, 10, 255]), image(2, 2, [12, 10, 10, 255]))
    expect(same.changed).toBe(0)
    expect(same.ratio).toBe(0)
    const after = image(2, 2, [10, 10, 10, 255])
    after.data.set([200, 0, 0, 255], 0)
    const one = lib.diffPixels(image(2, 2, [10, 10, 10, 255]), after)
    expect(one.changed).toBe(1)
    expect(one.ratio).toBe(0.25)
    expect(Array.from(one.data.slice(0, 4))).toEqual([255, 0, 64, 255])
    const taller = lib.diffPixels(image(2, 1, [0, 0, 0, 255]), image(2, 2, [0, 0, 0, 255]))
    expect(taller.changed).toBe(2)
    expect(taller.height).toBe(2)
  })

  it('records a story that failed to render; only a head that breaks a working base story is introduced', () => {
    const broken = lib.renderErrorFinding('  useLocation() may be used only in the context of a <Router> component.\n  at s (assets/x.js:1:2)')
    expect(broken).toEqual({ kind: 'render-error', element: 'story', other: 'useLocation() may be used only in the context of a <Router> component.', rect: null })
    expect(lib.renderErrorFinding('').other).toBeNull()
    expect(lib.markIntroduced([broken], [])[0].introduced).toBe(true)
    expect(lib.markIntroduced([broken], [lib.renderErrorFinding('useLocation() may be used only in the context of a <Router> component.')])[0].introduced).toBe(false)
  })

  // GitHub #240: the four defects the scenario book must catch, as the text checks see them.
  it('flags text drawn over unrelated text (the home tasks rail id under its badge), but not text inside its parent or in a sticky bar', () => {
    const texts = [
      { id: 0, text: 'CARD-0003', rect: { x: 80, y: 120, width: 70, height: 16 }, ancestors: [], lines: 1, words: 1 },
      { id: 1, text: 'Needs review', rect: { x: 120, y: 118, width: 90, height: 18 }, ancestors: [], lines: 1, words: 2 },
      { id: 2, text: 'Title', rect: { x: 80, y: 140, width: 200, height: 20 }, ancestors: [], lines: 1, words: 1 },
      { id: 3, text: 'inner', rect: { x: 90, y: 142, width: 40, height: 16 }, ancestors: [2], lines: 1, words: 1 },
      { id: 4, text: 'Sticky', rect: { x: 80, y: 140, width: 200, height: 20 }, ancestors: [], lines: 1, words: 1, fixed: true },
    ]
    expect(lib.textFindings(texts, { scrollWidth: 1440 }, { width: 1440, height: 900 })).toEqual([
      { kind: 'overlap', element: 'text "CARD-0003"', other: 'text "Needs review"', rect: { x: 120, y: 120, width: 30, height: 16 } },
    ])
  })

  it('compares wrapped inline text line by line, so a link wrapped to the next line is not text drawn over its neighbours (GitHub #241)', () => {
    // A link that ends one line and wraps to the start of the next: its bounding box spans both lines and covers "Seen".
    const link = {
      id: 0, text: 'https://antiphon.example/reviews/repos', rect: { x: 80, y: 100, width: 240, height: 40 }, ancestors: [], lines: 2, words: 1,
      rects: [{ x: 200, y: 100, width: 120, height: 20 }, { x: 80, y: 120, width: 60, height: 20 }],
    }
    const seen = { id: 1, text: 'Seen', rect: { x: 160, y: 120, width: 40, height: 20 }, ancestors: [], lines: 1, words: 1 }
    expect(lib.textFindings([link, seen], null, { width: 390, height: 844 })).toEqual([])
    // Drawn over a line of it, it is still an overlap.
    const badge = { id: 2, text: 'New', rect: { x: 90, y: 121, width: 40, height: 18 }, ancestors: [], lines: 1, words: 1 }
    expect(lib.textFindings([link, badge], null, { width: 390, height: 844 }).map((f: { kind: string }) => f.kind)).toEqual(['overlap'])
  })

  it('flags a title squeezed to one word per line (the review run title), not a short wrapped label', () => {
    const findings = lib.textFindings(
      [
        { id: 0, text: 'Add the scenario book', rect: { x: 0, y: 0, width: 60, height: 80 }, ancestors: [], lines: 4, words: 4 },
        { id: 1, text: 'Save draft', rect: { x: 0, y: 100, width: 40, height: 40 }, ancestors: [], lines: 2, words: 2 },
        { id: 2, text: 'A paragraph that wraps over three lines normally', rect: { x: 0, y: 200, width: 180, height: 60 }, ancestors: [], lines: 3, words: 8 },
      ],
      null,
      { width: 1440, height: 900 },
    )
    expect(findings.map((f: { kind: string; element: string; other: string }) => `${f.kind}: ${f.element} / ${f.other}`)).toEqual([
      'squeezed: text "Add the scenario book" / 4 lines in 60px',
    ])
  })

  it('flags text and controls under a sticky bar (the review run draft bar over findings)', () => {
    const texts = [{ id: 0, text: 'Null check missing', rect: { x: 0, y: 800, width: 300, height: 20 }, ancestors: [], lines: 1, words: 3, coveredBy: 'a sticky div "Draft review"' }]
    expect(lib.textFindings(texts, null, { width: 1440, height: 900 })).toEqual([
      { kind: 'covered', element: 'text "Null check missing"', other: 'a sticky div "Draft review"', rect: { x: 0, y: 800, width: 300, height: 20 } },
    ])
    const controls = [{ id: 0, role: 'button', text: 'Accept', rect: { x: 0, y: 820, width: 60, height: 24 }, ancestors: [], onTop: false, coveredBy: 'a sticky div "Draft review"' }]
    expect(lib.layoutFindings(controls, { width: 1440, height: 900 })).toEqual([
      { kind: 'covered', element: 'button "Accept"', other: 'a sticky div "Draft review"', rect: { x: 0, y: 820, width: 60, height: 24 } },
    ])
  })

  it('flags a page wider than the screen and a clipped Actions column (the review queue on a phone)', () => {
    const viewport = { width: 390, height: 844 }
    expect(lib.textFindings([], { scrollWidth: 620 }, viewport)).toEqual([
      { kind: 'overflow', element: 'page', other: '620px wide at 390px', rect: null },
    ])
    expect(lib.textFindings([], { scrollWidth: 390 }, viewport)).toEqual([])
    const actions = [{ id: 0, role: 'button', text: 'Actions', rect: { x: 350, y: 200, width: 80, height: 24 }, ancestors: [], clippedBy: 'div.queue-table' }]
    expect(lib.layoutFindings(actions, viewport).map((f: { kind: string }) => f.kind)).toContain('clipped')
  })

  it('caps the stories and says when it dropped some', () => {
    expect(lib.capStories([1, 2, 3], 2)).toEqual({ stories: [1, 2], truncated: true })
    expect(lib.capStories([1], 2)).toEqual({ stories: [1], truncated: false })
  })
})
