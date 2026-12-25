// GitHub #238: the pure parts of the screens capture (scripts/screens-capture.mjs), kept free of git, the file system and the
// browser so vitest covers them: which stories a change affects, the layout check's findings, comparing them with the base, and
// the pixel diff (run inside the browser page from its source).

const SOURCE_EXTENSIONS = ['.tsx', '.ts', '.jsx', '.js', '.mjs', '.css']
const IMPORT_PATTERNS = [
  /\bimport\s+(?:type\s+)?(?:[\w*{}\s,$]+\s+from\s+)?['"]([^'"]+)['"]/g,
  /\bexport\s+(?:type\s+)?(?:\*|\{[^}]*\})\s*(?:as\s+\w+\s*)?from\s+['"]([^'"]+)['"]/g,
  /\bimport\(\s*['"]([^'"]+)['"]\s*\)/g,
  /\brequire\(\s*['"]([^'"]+)['"]\s*\)/g,
  /@import\s+(?:url\()?['"]([^'"]+)['"]/g,
]

/** Normalises a path to forward slashes with no leading "./" and no trailing slash. */
export function normalise(path) {
  const parts = []
  for (const part of path.replace(/\\/g, '/').split('/')) {
    if (part === '' || part === '.') continue
    if (part === '..') parts.pop()
    else parts.push(part)
  }
  return parts.join('/')
}

/** The module specifiers a source file imports (static, re-exports, dynamic, require and CSS @import). */
export function parseImports(source) {
  const found = new Set()
  const text = source.replace(/\/\*[\s\S]*?\*\//g, '').replace(/^\s*\/\/.*$/gm, '')
  for (const pattern of IMPORT_PATTERNS) {
    pattern.lastIndex = 0
    let m
    while ((m = pattern.exec(text)) !== null) found.add(m[1])
  }
  return [...found]
}

/**
 * Resolves a relative specifier from a file (both relative to the workdir) to an existing file, trying the source extensions and
 * index files. Package imports (not starting with "." or "/") resolve to null: a dependency change is not traced here.
 */
export function resolveImport(fromFile, specifier, exists) {
  if (!specifier.startsWith('.') && !specifier.startsWith('/')) return null
  const clean = specifier.split('?')[0]
  const dir = fromFile.includes('/') ? fromFile.slice(0, fromFile.lastIndexOf('/')) : ''
  const base = normalise(clean.startsWith('/') ? clean : `${dir}/${clean}`)
  const candidates = [base, ...SOURCE_EXTENSIONS.map((e) => base + e), ...SOURCE_EXTENSIONS.map((e) => `${base}/index${e}`)]
  // "./x.js" in TypeScript sources names x.ts.
  if (/\.(m?js|jsx)$/.test(base)) {
    const stem = base.replace(/\.(m?js|jsx)$/, '')
    candidates.push(stem + '.ts', stem + '.tsx')
  }
  return candidates.find((c) => exists(c)) ?? null
}

/** Every workdir file a file reaches through relative imports (itself included), with the import chain to each. */
export function importClosure(file, readFile, exists) {
  const via = new Map([[file, null]])
  const queue = [file]
  while (queue.length > 0) {
    const current = queue.shift()
    const source = readFile(current)
    if (source == null) continue
    for (const specifier of parseImports(source)) {
      const target = resolveImport(current, specifier, exists)
      if (target && !via.has(target)) {
        via.set(target, current)
        queue.push(target)
      }
    }
  }
  return via
}

/** Converts a simple glob (`**`, `*`, `{a,b}`) to a RegExp over forward-slash paths. */
export function globToRegExp(glob) {
  let out = ''
  for (let i = 0; i < glob.length; i++) {
    const c = glob[i]
    if (c === '*') {
      if (glob[i + 1] === '*') {
        i++
        if (glob[i + 1] === '/') {
          i++
          out += '(?:.*/)?'
        } else out += '.*'
      } else out += '[^/]*'
    } else if (c === '{') {
      const end = glob.indexOf('}', i)
      out += `(?:${glob.slice(i + 1, end).split(',').map(escapeRegExp).join('|')})`
      i = end
    } else if (c === '?') out += '[^/]'
    else out += escapeRegExp(c)
  }
  return new RegExp(`^${out}$`)
}

function escapeRegExp(text) {
  return text.replace(/[.+^$()|[\]\\]/g, '\\$&')
}

/**
 * The story files a change affects. `changedFiles` are repo-relative; `workdir` is the Storybook project's folder in the repo. A story
 * file is affected when it changed itself or reaches a changed file through its imports. A change to `.storybook/` or to a file the
 * preview imports affects every story (`global`). Returns `{ files: [{ file, why }], global }` with workdir-relative files.
 */
export function affectedStories({ storyFiles, changedFiles, workdir, readFile, exists, previewFiles = [] }) {
  const prefix = workdir ? `${normalise(workdir)}/` : ''
  const changed = new Set(
    changedFiles
      .map((f) => normalise(f))
      .filter((f) => f.startsWith(prefix))
      .map((f) => f.slice(prefix.length)),
  )
  const result = []
  let global = null
  for (const changedFile of changed) {
    if (changedFile.startsWith('.storybook/')) global = `changed ${prefix}${changedFile}`
  }
  if (!global) {
    for (const preview of previewFiles) {
      const closure = importClosure(preview, readFile, exists)
      const hit = [...closure.keys()].find((f) => changed.has(f) && f !== preview)
      if (hit) {
        global = `the Storybook preview imports ${prefix}${hit}`
        break
      }
    }
  }
  for (const file of [...storyFiles].sort()) {
    if (global) {
      result.push({ file, why: global })
      continue
    }
    if (changed.has(file)) {
      result.push({ file, why: 'changed story file' })
      continue
    }
    const closure = importClosure(file, readFile, exists)
    const hit = [...closure.keys()].find((f) => f !== file && changed.has(f))
    if (hit) result.push({ file, why: `imports ${prefix}${hit}` })
  }
  return { files: result, global: global !== null }
}

/** Short label for a control: `button "Save"`, `link "Docs"`, `input "Search"`. */
export function controlLabel(control) {
  const text = (control.text ?? '').replace(/\s+/g, ' ').trim()
  const shown = text.length > 40 ? `${text.slice(0, 39)}…` : text
  return shown ? `${control.role} "${shown}"` : control.role
}

function area(r) {
  return Math.max(0, r.width) * Math.max(0, r.height)
}

function intersection(a, b) {
  const x = Math.max(a.x, b.x)
  const y = Math.max(a.y, b.y)
  const right = Math.min(a.x + a.width, b.x + b.width)
  const bottom = Math.min(a.y + a.height, b.y + b.height)
  return right > x && bottom > y ? { x, y, width: right - x, height: bottom - y } : null
}

/**
 * A small control laid over a much bigger one on purpose (a card's corner menu, an input's clear button): at most a quarter of the
 * bigger one's area and at least half inside it. Returns the small one, or null.
 */
function overlaid(a, b, overlap) {
  const [small, big] = area(a.rect) <= area(b.rect) ? [a, b] : [b, a]
  return area(small.rect) <= area(big.rect) / 4 && area(overlap) >= area(small.rect) / 2 ? small : null
}

/**
 * The layout check: from the controls measured in the page (`collectControls`), each pair of unrelated controls that overlap by more
 * than `minOverlap` px² and a fifth of the smaller one (not a small reachable control laid over a much bigger one, like a card's corner
 * menu; a covered one still counts), and each control that is clipped: its text overflows a box that hides it, it
 * runs past the viewport's right edge, or an ancestor that clips overflow cuts it.
 */
export function layoutFindings(controls, viewport, { minOverlap = 16, minShare = 0.2 } = {}) {
  const findings = []
  const visible = controls.filter((c) => c.rect.width > 1 && c.rect.height > 1)
  for (let i = 0; i < visible.length; i++) {
    for (let j = i + 1; j < visible.length; j++) {
      const a = visible[i]
      const b = visible[j]
      if (a.ancestors?.includes(b.id) || b.ancestors?.includes(a.id)) continue
      const overlap = intersection(a.rect, b.rect)
      if (!overlap) continue
      // A small control laid over a much bigger one and reachable (a card's corner menu) is a design, not a defect.
      if (overlaid(a, b, overlap)?.onTop) continue
      const share = area(overlap) / Math.max(1, Math.min(area(a.rect), area(b.rect)))
      if (area(overlap) >= minOverlap && share >= minShare)
        findings.push({ kind: 'overlap', element: controlLabel(a), other: controlLabel(b), rect: overlap })
    }
  }
  for (const c of visible) {
    // GitHub #240: a control under a sticky or fixed bar (a click at its centre lands on the bar).
    if (c.coveredBy && !c.onTop) findings.push({ kind: 'covered', element: controlLabel(c), other: c.coveredBy, rect: c.rect })
    if (c.textOverflow) findings.push({ kind: 'clipped', element: controlLabel(c), other: 'its own box (text cut off)', rect: c.rect })
    else if (c.rect.x + c.rect.width > viewport.width + 1 || c.rect.x < -1)
      findings.push({ kind: 'clipped', element: controlLabel(c), other: 'the viewport edge', rect: c.rect })
    else if (c.clippedBy) findings.push({ kind: 'clipped', element: controlLabel(c), other: c.clippedBy, rect: c.rect })
  }
  const seen = new Set()
  return findings.filter((f) => {
    const key = findingKey(f)
    if (seen.has(key)) return false
    seen.add(key)
    return true
  })
}

/**
 * The finding for a story Storybook could not render (its error display was shown): one per shot, no rectangle. The same message at
 * the base is not introduced; a head that breaks a story the base rendered is.
 */
export function renderErrorFinding(message) {
  const line = String(message ?? '').trim().split('\n')[0].trim()
  return { kind: 'render-error', element: 'story', other: line ? line.slice(0, 200) : null, rect: null }
}

export function findingKey(finding) {
  return `${finding.kind}|${finding.element}|${finding.other ?? ''}`
}

/** Marks each head finding introduced when the base (same story and viewport) had no finding with the same key. */
export function markIntroduced(headFindings, baseFindings) {
  const base = baseFindings ? new Set(baseFindings.map(findingKey)) : null
  return headFindings.map((f) => ({ ...f, introduced: base === null || !base.has(findingKey(f)) }))
}

/**
 * Pixel diff of two RGBA images (`{ width, height, data }`), over the larger size (area only one image covers counts as changed).
 * Returns `{ width, height, changed, ratio, data }`: `data` is the diff image, changed pixels red over a faded copy of the head.
 * Self-contained so the capture can run it inside the browser from its source.
 */
export function diffPixels(before, after, threshold = 32) {
  const width = Math.max(before.width, after.width)
  const height = Math.max(before.height, after.height)
  const out = new Uint8ClampedArray(width * height * 4)
  let changed = 0
  for (let y = 0; y < height; y++) {
    for (let x = 0; x < width; x++) {
      const o = (y * width + x) * 4
      const inBefore = x < before.width && y < before.height
      const inAfter = x < after.width && y < after.height
      const b = inBefore ? (y * before.width + x) * 4 : -1
      const a = inAfter ? (y * after.width + x) * 4 : -1
      let differs = inBefore !== inAfter
      if (!differs && inBefore) {
        const d =
          Math.abs(before.data[b] - after.data[a]) +
          Math.abs(before.data[b + 1] - after.data[a + 1]) +
          Math.abs(before.data[b + 2] - after.data[a + 2]) +
          Math.abs(before.data[b + 3] - after.data[a + 3])
        differs = d > threshold
      }
      if (differs) {
        changed++
        out[o] = 255
        out[o + 1] = 0
        out[o + 2] = 64
        out[o + 3] = 255
      } else {
        const src = inAfter ? after.data : before.data
        const s = inAfter ? a : b
        const grey = (src[s] * 0.3 + src[s + 1] * 0.59 + src[s + 2] * 0.11) | 0
        out[o] = out[o + 1] = out[o + 2] = 40 + ((grey * 0.35) | 0)
        out[o + 3] = 255
      }
    }
  }
  return { width, height, changed, ratio: width * height === 0 ? 0 : changed / (width * height), data: out }
}

/**
 * Runs inside the story page: measures every visible control (buttons, links, inputs, tabs, menu items, labelled roles) with its
 * box, its ancestors among the controls, whether its text overflows a box that hides it, and the nearest ancestor that clips it.
 * Self-contained (no closure over module scope) because Playwright serialises it.
 */
export function collectControls() {
  const selector =
    'button, a[href], input:not([type=hidden]), select, textarea, [role=button], [role=tab], [role=menuitem], [role=checkbox], [role=switch], [role=radio], [role=link], [role=combobox]'
  const nodes = Array.from(document.querySelectorAll(selector))
  const ids = new Map(nodes.map((n, i) => [n, i]))
  const result = []
  for (const node of nodes) {
    const style = getComputedStyle(node)
    if (style.visibility === 'hidden' || style.display === 'none' || Number(style.opacity) === 0) continue
    const r = node.getBoundingClientRect()
    if (r.width <= 1 || r.height <= 1) continue
    const ancestors = []
    let clippedBy = null
    for (let p = node.parentElement; p && p !== document.body; p = p.parentElement) {
      if (ids.has(p)) ancestors.push(ids.get(p))
      if (!clippedBy) {
        const ps = getComputedStyle(p)
        if (/(hidden|clip|auto|scroll)/.test(ps.overflowX + ps.overflowY)) {
          const pr = p.getBoundingClientRect()
          const cut = r.left < pr.left - 1 || r.top < pr.top - 1 || r.right > pr.right + 1 || r.bottom > pr.bottom + 1
          const scrolls = /(auto|scroll)/.test(ps.overflowX + ps.overflowY)
          if (cut && !scrolls) {
            const tag = p.tagName.toLowerCase()
            const cls = typeof p.className === 'string' && p.className.trim() ? `.${p.className.trim().split(/\s+/)[0]}` : ''
            clippedBy = `${tag}${cls}`
          }
        }
      }
    }
    const tag = node.tagName.toLowerCase()
    const role = node.getAttribute('role') || (tag === 'a' ? 'link' : tag)
    const text = node.getAttribute('aria-label') || node.innerText || node.getAttribute('placeholder') || node.getAttribute('title') || node.value || ''
    const overflowHides = /(hidden|clip)/.test(style.overflowX) || style.textOverflow === 'ellipsis'
    const textOverflow = overflowHides && node.scrollWidth > node.clientWidth + 1 && (node.innerText || '').trim().length > 0
    // Whether a click at the control's centre reaches it (or something inside it): false when another element covers it.
    const hit = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2)
    const onTop = !!hit && (hit === node || node.contains(hit))
    // GitHub #240: what covers it, when that is a sticky or fixed bar that is not one of its own ancestors.
    let coveredBy = null
    if (hit && !onTop) {
      for (let p = hit; p && p !== document.body; p = p.parentElement) {
        const position = getComputedStyle(p).position
        if ((position === 'sticky' || position === 'fixed') && !p.contains(node)) {
          const text = (p.getAttribute('aria-label') || p.innerText || '').replace(/\s+/g, ' ').trim().slice(0, 40)
          coveredBy = `a ${position} ${p.tagName.toLowerCase()}${text ? ` "${text}"` : ''}`
          break
        }
      }
    }
    result.push({
      id: ids.get(node),
      role,
      text: String(text).slice(0, 120),
      rect: { x: r.left, y: r.top, width: r.width, height: r.height },
      ancestors,
      textOverflow,
      clippedBy,
      onTop,
      coveredBy,
    })
  }
  return result
}

/** Short label for a piece of text: `text "CARD-0003"`. */
export function textLabel(text) {
  const shown = String(text.text ?? '').replace(/\s+/g, ' ').trim()
  return `text "${shown.length > 40 ? `${shown.slice(0, 39)}…` : shown}"`
}

/**
 * GitHub #240: the text checks, from the text measured in the page (`collectTexts`) and the page size (`pageOutline`'s `page`):
 * - `overlap`: two unrelated pieces of text drawn over each other (a badge over an id) by more than `minOverlap` px² and a third
 *   of the smaller. Inline text that wraps is compared line by line (`rects`, GitHub #241), so a long link or path wrapped to the
 *   next line is not taken for text drawn over its neighbours;
 * - `squeezed`: text of three or more words wrapped to about one word per line in a narrow box (a title in a column too thin for it);
 * - `covered`: text a sticky or fixed bar hides (a click at its centre lands on the bar);
 * - `overflow`: the page is wider than the viewport (it scrolls sideways).
 */
export function textFindings(texts, page, viewport, { minOverlap = 16, minShare = 0.33 } = {}) {
  const findings = []
  const visible = (texts ?? []).filter((t) => t.rect.width > 1 && t.rect.height > 1)
  for (let i = 0; i < visible.length; i++) {
    for (let j = i + 1; j < visible.length; j++) {
      const a = visible[i]
      const b = visible[j]
      if (a.fixed || b.fixed) continue
      if (a.ancestors?.includes(b.id) || b.ancestors?.includes(a.id)) continue
      let worst = null
      for (const ra of a.rects?.length ? a.rects : [a.rect]) {
        for (const rb of b.rects?.length ? b.rects : [b.rect]) {
          const overlap = intersection(ra, rb)
          if (!overlap) continue
          const share = area(overlap) / Math.max(1, Math.min(area(ra), area(rb)))
          if (area(overlap) >= minOverlap && share >= minShare && (!worst || area(overlap) > area(worst))) worst = overlap
        }
      }
      if (worst) findings.push({ kind: 'overlap', element: textLabel(a), other: textLabel(b), rect: worst })
    }
  }
  for (const t of visible) {
    if (t.words >= 3 && t.lines >= 3 && t.words / t.lines <= 1.3 && t.rect.width < 200)
      findings.push({ kind: 'squeezed', element: textLabel(t), other: `${t.lines} lines in ${Math.round(t.rect.width)}px`, rect: t.rect })
    if (t.coveredBy) findings.push({ kind: 'covered', element: textLabel(t), other: t.coveredBy, rect: t.rect })
  }
  if (page && viewport && page.scrollWidth > viewport.width + 1)
    findings.push({ kind: 'overflow', element: 'page', other: `${page.scrollWidth}px wide at ${viewport.width}px`, rect: null })
  const seen = new Set()
  return findings.filter((f) => {
    const key = findingKey(f)
    if (seen.has(key)) return false
    seen.add(key)
    return true
  })
}

/**
 * Runs inside the story page (GitHub #240): every visible element with text of its own (a direct text node), up to 400, with its
 * box, its ancestors among them, how many lines and words it has, whether it sits in a sticky or fixed bar, and what covers it.
 * Self-contained because Playwright serialises it.
 */
export function collectTexts() {
  const nodes = []
  const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_ELEMENT)
  for (let n = walker.nextNode(); n && nodes.length < 400; n = walker.nextNode()) {
    if (['SCRIPT', 'STYLE', 'NOSCRIPT', 'svg', 'SVG'].includes(n.tagName)) continue
    const own = Array.from(n.childNodes).some((c) => c.nodeType === 3 && c.textContent.trim().length > 0)
    if (own) nodes.push(n)
  }
  const ids = new Map(nodes.map((n, i) => [n, i]))
  const stickyOf = (el) => {
    for (let p = el; p && p !== document.body; p = p.parentElement) {
      const position = getComputedStyle(p).position
      if (position === 'sticky' || position === 'fixed') return p
    }
    return null
  }
  const result = []
  for (const node of nodes) {
    const style = getComputedStyle(node)
    if (style.visibility === 'hidden' || style.display === 'none' || Number(style.opacity) === 0) continue
    const r = node.getBoundingClientRect()
    if (r.width <= 1 || r.height <= 1 || r.bottom < 0 || r.top > innerHeight) continue
    // GitHub #241: inline text that wraps has one box per line; its bounding box spans both lines and would cover its neighbours.
    const lineBoxes = style.display === 'inline' ? Array.from(node.getClientRects()).filter((b) => b.width > 1 && b.height > 1) : []
    const rects = lineBoxes.length > 1 ? lineBoxes.map((b) => ({ x: b.left, y: b.top, width: b.width, height: b.height })) : undefined
    const ancestors = []
    for (let p = node.parentElement; p && p !== document.body; p = p.parentElement) if (ids.has(p)) ancestors.push(ids.get(p))
    const text = Array.from(node.childNodes).filter((c) => c.nodeType === 3).map((c) => c.textContent).join(' ').replace(/\s+/g, ' ').trim()
    const lineHeight = parseFloat(style.lineHeight) || parseFloat(style.fontSize) * 1.2 || 16
    const own = stickyOf(node)
    let coveredBy = null
    const hit = document.elementFromPoint(r.left + Math.min(r.width / 2, 20), r.top + r.height / 2)
    if (hit && hit !== node && !node.contains(hit) && !hit.contains(node)) {
      const bar = stickyOf(hit)
      if (bar && bar !== own && !bar.contains(node)) {
        const label = (bar.getAttribute('aria-label') || bar.innerText || '').replace(/\s+/g, ' ').trim().slice(0, 40)
        coveredBy = `a ${getComputedStyle(bar).position} ${bar.tagName.toLowerCase()}${label ? ` "${label}"` : ''}`
      }
    }
    result.push({
      id: ids.get(node),
      text: text.slice(0, 120),
      rect: { x: r.left, y: r.top, width: r.width, height: r.height },
      rects,
      ancestors,
      lines: Math.max(1, Math.round(r.height / lineHeight)),
      words: text.split(' ').filter(Boolean).length,
      fixed: !!own,
      coveredBy,
    })
  }
  return result
}

/**
 * Runs inside the story page (GitHub #240): what the page shows, for the scorer: its headings, the actions above the fold (up to 20),
 * how many controls there are and how many are above the fold, how much text, the page size, and the story's scenario
 * (`data-scenario` on the scenario decorator's wrapper). Self-contained.
 */
export function pageOutline() {
  const visible = (el) => {
    const s = getComputedStyle(el)
    const r = el.getBoundingClientRect()
    return s.visibility !== 'hidden' && s.display !== 'none' && Number(s.opacity) !== 0 && r.width > 1 && r.height > 1
  }
  const label = (el) => (el.getAttribute('aria-label') || el.innerText || el.getAttribute('placeholder') || el.getAttribute('title') || '')
    .replace(/\s+/g, ' ').trim().slice(0, 50)
  const headings = Array.from(document.querySelectorAll('h1, h2, h3, [role=heading]')).filter(visible).map(label).filter(Boolean).slice(0, 8)
  const controls = Array.from(document.querySelectorAll('button, a[href], input:not([type=hidden]), select, textarea, [role=button], [role=tab], [role=link]'))
    .filter(visible)
  const above = controls.filter((c) => c.getBoundingClientRect().top < innerHeight)
  const actions = above.filter((c) => !['INPUT', 'SELECT', 'TEXTAREA'].includes(c.tagName)).map(label).filter(Boolean).slice(0, 20)
  const chars = (document.body.innerText || '').replace(/\s+/g, ' ').trim().length
  const doc = document.documentElement
  const scenarioHost = document.querySelector('[data-scenario]')
  let scenario = null
  try {
    scenario = scenarioHost ? JSON.parse(scenarioHost.getAttribute('data-scenario')) : null
  } catch {
    scenario = null
  }
  const outline = [
    `headings: ${headings.length ? headings.join(' | ') : '(none)'}`,
    `actions: ${actions.length ? actions.join(' | ') : '(none)'}`,
    `controls: ${controls.length} (${above.length} above the fold)`,
    `text: ${chars} characters`,
    `page: ${doc.scrollWidth}x${doc.scrollHeight} at ${innerWidth}x${innerHeight}`,
  ].join('\n')
  return { outline, page: { scrollWidth: doc.scrollWidth, scrollHeight: doc.scrollHeight }, scenario }
}

/** Keeps the first `max` affected story entries; `truncated` says whether any were dropped. */
export function capStories(stories, max) {
  return { stories: stories.slice(0, max), truncated: stories.length > max }
}
