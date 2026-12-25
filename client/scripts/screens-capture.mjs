// GitHub #238: screens capture for a pull request (the command in .antiphon/screens.yaml). Antiphon runs it in this folder of a
// local checkout with the path of a JSON spec as the last argument (also ANTIPHON_SCREENS_SPEC):
//
//   { baseSha, headSha, prNumber, repositoryPath, workdir, stories, maxStories, viewports: [{ name, width, height }],
//     changedFiles: [...repo-relative], outputDirectory }
//
// It fetches both commits, checks them out as detached worktrees, works out the stories the change affects (changed story files and
// stories importing changed files), builds Storybook at the head (and at the base when a story existed there), screenshots each
// story at each viewport, diffs the pairs in the browser, measures overlapping or clipped controls, and writes manifest.json:
//
//   { version: 1, stories: [{ id, title, name, file, why, atBase }], shots: [{ storyId, viewport, width, height, before, after,
//     diff, diffRatio, changed, findings: [{ kind, element, other, introduced, rect }] }], storybook: "storybook-head", truncated }
//
// GitHub #240: each shot also gets the text checks (overlapping text, text squeezed to one word per line, content under a sticky
// bar, a page wider than the screen), an `outline` (and `baseOutline`) of what it shows for the scorer, and each story its
// `scenario` (the scenario decorator's data-scenario). With `mode: "book"` it captures every story matching the spec's `book` glob
// at the head alone (the repo's scenario book): no base, no diff.
//
// The head Storybook build is kept (Antiphon serves it so a reviewer can open the head story live); the worktrees and the base
// build are removed. Browser: SCREENS_CDP_URL (an already running Chromium), else SCREENS_BROWSER (an executable), else installed
// Edge, then Chrome, launched headless by playwright-core. No browser download is needed.
//
// Locally: node scripts/screens-capture.mjs spec.json

import { execFileSync, spawn } from 'node:child_process'
import { createReadStream, existsSync, lstatSync, mkdirSync, readFileSync, readdirSync, rmSync, statSync, symlinkSync, unlinkSync, writeFileSync } from 'node:fs'
import { createServer } from 'node:http'
import { createRequire } from 'node:module'
import { dirname, extname, join, relative, resolve, sep } from 'node:path'
import { chromium } from 'playwright-core'
import {
  affectedStories,
  capStories,
  collectControls,
  collectTexts,
  diffPixels,
  globToRegExp,
  layoutFindings,
  renderErrorFinding,
  markIntroduced,
  normalise,
  pageOutline,
  textFindings,
} from './screens-lib.mjs'

const FREEZE_CSS = '*,*::before,*::after{animation:none!important;transition:none!important;caret-color:transparent!important}'
const STORY_TIMEOUT_MS = 30_000

function log(message) {
  console.log(`[screens ${new Date().toISOString().slice(11, 19)}] ${message}`)
}

function git(cwd, args, options = {}) {
  return execFileSync('git', args, { cwd, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'], ...options }).trim()
}

function hasCommit(cwd, sha) {
  try {
    git(cwd, ['cat-file', '-e', `${sha}^{commit}`])
    return true
  } catch {
    return false
  }
}

function fetchCommits(repo, spec) {
  // A scenario book (GitHub #240) has no base.
  const wanted = [spec.baseSha, spec.headSha].filter(Boolean)
  const missing = wanted.filter((sha) => !hasCommit(repo, sha))
  if (missing.length === 0) return
  log(`fetching ${missing.map((s) => s.slice(0, 12)).join(', ')}`)
  const attempts = [['fetch', '--no-tags', 'origin', ...missing]]
  if (spec.prNumber) attempts.push(['fetch', '--no-tags', 'origin', `+refs/pull/${spec.prNumber}/head:refs/antiphon/screens/${spec.prNumber}`])
  if (spec.headRef) attempts.push(['fetch', '--no-tags', 'origin', spec.headRef])
  for (const args of attempts) {
    try {
      git(repo, args, { stdio: ['ignore', 'pipe', 'pipe'], timeout: 300_000 })
    } catch (error) {
      log(`git ${args.join(' ')} failed: ${String(error.stderr ?? error.message).trim().split('\n').pop()}`)
    }
    if (wanted.every((sha) => hasCommit(repo, sha))) return
  }
  throw new Error(`could not fetch ${wanted.filter((s) => !hasCommit(repo, s)).join(', ')}`)
}

/**
 * A detached worktree at `sha` holding only the Storybook project (`workdir`) and the repo's root files: the rest of the tree is
 * never needed, and a full checkout under the run folder can pass Windows' path limit. No repo config is changed.
 */
function addWorktree(repo, path, sha, workdir) {
  rmSync(path, { recursive: true, force: true })
  const longPaths = ['-c', 'core.longpaths=true']
  if (!workdir) {
    git(repo, [...longPaths, 'worktree', 'add', '--detach', '--force', path, sha], { timeout: 300_000 })
    return
  }
  git(repo, [...longPaths, 'worktree', 'add', '--detach', '--force', '--no-checkout', path, sha], { timeout: 300_000 })
  // "<mode> <type> <object>\t<name>" per root entry; blobs are the root files.
  const rootFiles = git(path, ['ls-tree', sha])
    .split('\n')
    .map((line) => line.split('\t'))
    .filter(([meta, name]) => name && meta.split(' ')[1] === 'blob')
    .map(([, name]) => name)
  git(path, [...longPaths, 'checkout', sha, '--', workdir, ...rootFiles], { timeout: 300_000 })
}

/** Removes the node_modules junction (never its target) before a worktree is deleted. */
function unlinkDependencies(treeWorkdir) {
  const link = join(treeWorkdir, 'node_modules')
  try {
    if (lstatSync(link).isSymbolicLink()) unlinkSync(link)
  } catch {
    // not there
  }
}

function removeWorktree(repo, path) {
  try {
    git(repo, ['worktree', 'remove', '--force', path], { timeout: 120_000 })
  } catch {
    rmSync(path, { recursive: true, force: true })
    try {
      git(repo, ['worktree', 'prune'])
    } catch {
      // the next run prunes it
    }
  }
}

/** Gives a worktree's Storybook project its dependencies: the checkout's node_modules when the lock file matches, else npm ci. */
function linkDependencies(checkoutWorkdir, treeWorkdir) {
  const target = join(treeWorkdir, 'node_modules')
  if (existsSync(target)) return
  const lock = (dir) => (existsSync(join(dir, 'package-lock.json')) ? readFileSync(join(dir, 'package-lock.json'), 'utf8') : null)
  if (existsSync(join(checkoutWorkdir, 'node_modules')) && lock(checkoutWorkdir) === lock(treeWorkdir)) {
    symlinkSync(join(checkoutWorkdir, 'node_modules'), target, 'junction')
    return
  }
  log(`package-lock.json differs from the checkout's: npm ci in ${treeWorkdir}`)
  execFileSync(process.platform === 'win32' ? 'npm.cmd' : 'npm', ['ci', '--no-audit', '--no-fund'], {
    cwd: treeWorkdir,
    stdio: 'inherit',
    shell: process.platform === 'win32',
    timeout: 900_000,
  })
}

function listFiles(root, regex) {
  const out = []
  const walk = (dir) => {
    for (const entry of readdirSync(dir, { withFileTypes: true })) {
      if (entry.name === 'node_modules' || entry.name.startsWith('.git')) continue
      const full = join(dir, entry.name)
      if (entry.isDirectory()) walk(full)
      else {
        const rel = normalise(relative(root, full))
        if (regex.test(rel)) out.push(rel)
      }
    }
  }
  if (existsSync(root)) walk(root)
  return out
}

function treeReader(root) {
  return {
    readFile: (file) => {
      try {
        return readFileSync(join(root, file), 'utf8')
      } catch {
        return null
      }
    },
    exists: (file) => {
      try {
        return statSync(join(root, file)).isFile()
      } catch {
        return false
      }
    },
  }
}

/** Builds Storybook for the given story files (STORYBOOK_STORIES, read by .storybook/main.ts) into `out`. */
function buildStorybook(treeWorkdir, storyFiles, out) {
  const require = createRequire(join(treeWorkdir, 'package.json'))
  const pkgPath = require.resolve('storybook/package.json')
  const pkg = JSON.parse(readFileSync(pkgPath, 'utf8'))
  const bin = typeof pkg.bin === 'string' ? pkg.bin : (pkg.bin.storybook ?? Object.values(pkg.bin)[0])
  const entry = join(dirname(pkgPath), bin)
  rmSync(out, { recursive: true, force: true })
  return new Promise((resolvePromise, reject) => {
    const child = spawn(process.execPath, [entry, 'build', '-o', out, '--quiet', '--disable-telemetry'], {
      cwd: treeWorkdir,
      env: { ...process.env, STORYBOOK_STORIES: JSON.stringify(storyFiles.map((f) => `../${f}`)), STORYBOOK_DISABLE_TELEMETRY: '1' },
      stdio: ['ignore', 'inherit', 'inherit'],
    })
    child.on('error', reject)
    child.on('exit', (code) => (code === 0 ? resolvePromise() : reject(new Error(`storybook build exited ${code} in ${treeWorkdir}`))))
  })
}

const MIME = {
  '.html': 'text/html; charset=utf-8',
  '.js': 'text/javascript; charset=utf-8',
  '.mjs': 'text/javascript; charset=utf-8',
  '.css': 'text/css; charset=utf-8',
  '.json': 'application/json',
  '.svg': 'image/svg+xml',
  '.png': 'image/png',
  '.woff2': 'font/woff2',
  '.woff': 'font/woff',
  '.ttf': 'font/ttf',
  '.ico': 'image/x-icon',
}

function serve(root) {
  const server = createServer((req, res) => {
    const path = decodeURIComponent(new URL(req.url, 'http://x').pathname)
    let file = resolve(root, `.${path}`)
    if (!file.startsWith(resolve(root) + sep) && file !== resolve(root)) {
      res.writeHead(403).end()
      return
    }
    if (existsSync(file) && statSync(file).isDirectory()) file = join(file, 'index.html')
    if (!existsSync(file)) {
      res.writeHead(404).end()
      return
    }
    res.writeHead(200, { 'content-type': MIME[extname(file)] ?? 'application/octet-stream' })
    createReadStream(file).pipe(res)
  })
  return new Promise((resolvePromise) => server.listen(0, '127.0.0.1', () => resolvePromise(server)))
}

async function openBrowser() {
  if (process.env.SCREENS_CDP_URL) {
    const browser = await chromium.connectOverCDP(process.env.SCREENS_CDP_URL)
    return { browser, context: await browser.newContext(), close: async () => browser.close() }
  }
  const options = process.env.SCREENS_BROWSER
    ? [{ executablePath: process.env.SCREENS_BROWSER }]
    : [{ channel: 'msedge' }, { channel: 'chrome' }, {}]
  let lastError
  for (const option of options) {
    try {
      const browser = await chromium.launch({ headless: true, ...option })
      return { browser, context: await browser.newContext({ deviceScaleFactor: 1 }), close: async () => browser.close() }
    } catch (error) {
      lastError = error
    }
  }
  throw new Error(`no browser to screenshot with (set SCREENS_BROWSER or SCREENS_CDP_URL): ${lastError?.message ?? ''}`)
}

/**
 * Screenshots one story. Storybook marks the preview body once the story has settled: `sb-show-main` (rendered),
 * `sb-show-errordisplay` (it threw) or `sb-show-nopreview`; waiting for that mark instead of a selector keeps a broken story from
 * costing a timeout. Returns `{ findings, error }`: a story that threw gets one render-error finding and no layout check (the
 * controls would be Storybook's error page).
 */
async function shoot(page, baseUrl, storyId, viewport, file) {
  await page.setViewportSize({ width: viewport.width, height: viewport.height })
  await page.goto(`${baseUrl}/iframe.html?viewMode=story&id=${encodeURIComponent(storyId)}`, { waitUntil: 'load', timeout: STORY_TIMEOUT_MS })
  // The React renderer sets sb-show-main before it renders, so "rendered" also needs the root to have content.
  await page
    .waitForFunction(
      () => {
        const body = document.body.classList
        if (body.contains('sb-show-errordisplay') || body.contains('sb-show-nopreview')) return true
        return body.contains('sb-show-main') && !!document.querySelector('#storybook-root > *, #root > *')
      },
      null,
      { timeout: STORY_TIMEOUT_MS },
    )
    .catch(() => {})
  await page.waitForLoadState('networkidle', { timeout: 5_000 }).catch(() => {})
  const state = await page.evaluate(() => {
    const body = document.body.classList
    if (body.contains('sb-show-errordisplay')) return 'error'
    if (body.contains('sb-show-nopreview')) return 'empty'
    return body.contains('sb-show-main') ? 'rendered' : 'timeout'
  })
  await page.addStyleTag({ content: FREEZE_CSS })
  if (state === 'rendered' && (await page.$('.monaco-editor'))) {
    await page.waitForSelector('.monaco-editor .view-lines', { timeout: 3_000 }).catch(() => {})
  }
  await page.waitForTimeout(300)
  await page.screenshot({ path: file, fullPage: false })
  if (state === 'error') {
    const message = await page.evaluate(
      () => document.querySelector('#error-message')?.textContent || document.querySelector('.sb-errordisplay pre, #error-stack')?.textContent || '',
    )
    const finding = renderErrorFinding(message)
    return { findings: [finding], error: finding.other ?? 'the story threw', outline: null, scenario: null }
  }
  const controls = await page.evaluate(collectControls)
  const texts = await page.evaluate(collectTexts)
  const measured = await page.evaluate(pageOutline)
  return {
    findings: [...layoutFindings(controls, viewport), ...textFindings(texts, measured.page, viewport)],
    error: null,
    outline: measured.outline,
    scenario: measured.scenario,
  }
}

/** Diffs two PNG files in the browser (canvas) and writes the diff PNG. Returns { ratio, changed }. */
async function diffInBrowser(page, beforeFile, afterFile, diffFile) {
  const toData = (file) => `data:image/png;base64,${readFileSync(file).toString('base64')}`
  const result = await page.evaluate(
    async ([before, after, diffSource]) => {
      const load = (src) =>
        new Promise((ok, fail) => {
          const img = new Image()
          img.onload = () => ok(img)
          img.onerror = fail
          img.src = src
        })
      const pixels = (img) => {
        const canvas = document.createElement('canvas')
        canvas.width = img.naturalWidth
        canvas.height = img.naturalHeight
        const ctx = canvas.getContext('2d')
        ctx.drawImage(img, 0, 0)
        return { width: canvas.width, height: canvas.height, data: ctx.getImageData(0, 0, canvas.width, canvas.height).data }
      }
      const diff = new Function(`return (${diffSource})`)()
      const out = diff(pixels(await load(before)), pixels(await load(after)))
      const canvas = document.createElement('canvas')
      canvas.width = out.width
      canvas.height = out.height
      canvas.getContext('2d').putImageData(new ImageData(out.data, out.width, out.height), 0, 0)
      return { ratio: out.ratio, changed: out.changed, png: canvas.toDataURL('image/png') }
    },
    [toData(beforeFile), toData(afterFile), diffPixels.toString()],
  )
  writeFileSync(diffFile, Buffer.from(result.png.split(',')[1], 'base64'))
  return { ratio: result.ratio, changed: result.changed }
}

function readIndex(storybookDir) {
  const path = join(storybookDir, 'index.json')
  if (!existsSync(path)) return []
  const index = JSON.parse(readFileSync(path, 'utf8'))
  return Object.values(index.entries ?? {}).filter((e) => e.type === 'story')
}

function safeName(text) {
  return text.replace(/[^A-Za-z0-9._-]+/g, '_').slice(0, 120)
}

async function main() {
  const specPath = process.argv[2] ?? process.env.ANTIPHON_SCREENS_SPEC
  if (!specPath) throw new Error('usage: node scripts/screens-capture.mjs <spec.json>')
  const spec = JSON.parse(readFileSync(specPath, 'utf8'))
  const repo = resolve(spec.repositoryPath)
  const workdir = normalise(spec.workdir ?? 'client')
  const out = resolve(spec.outputDirectory)
  const work = join(out, 'work')
  const viewports = spec.viewports?.length ? spec.viewports : [{ name: 'desktop', width: 1440, height: 900 }, { name: 'phone', width: 390, height: 844 }]
  mkdirSync(out, { recursive: true })
  mkdirSync(work, { recursive: true })

  fetchCommits(repo, spec)
  if (spec.mode === 'book') {
    await captureBook({ spec, repo, workdir, out, work, viewports })
    return
  }
  const headTree = join(work, 'head')
  const baseTree = join(work, 'base')
  const trees = []
  const manifest = { version: 1, stories: [], shots: [], storybook: null, truncated: false, notes: [] }
  let browserHandle = null
  const servers = []
  try {
    trees.push(headTree)
    addWorktree(repo, headTree, spec.headSha, workdir)
    trees.push(baseTree)
    addWorktree(repo, baseTree, spec.baseSha, workdir)
    const headWorkdir = join(headTree, workdir)
    const baseWorkdir = join(baseTree, workdir)
    const storiesRegex = globToRegExp(spec.stories ?? 'src/**/*.stories.{ts,tsx,js,jsx}')
    const headStories = listFiles(headWorkdir, storiesRegex)
    const baseStories = listFiles(baseWorkdir, storiesRegex)
    const head = treeReader(headWorkdir)
    const base = treeReader(baseWorkdir)
    const previews = (reader) => ['.storybook/preview.tsx', '.storybook/preview.ts', '.storybook/preview.jsx', '.storybook/preview.js'].filter(reader.exists)

    const atHead = affectedStories({ storyFiles: headStories, changedFiles: spec.changedFiles ?? [], workdir, ...head, previewFiles: previews(head) })
    const onlyAtBase = baseStories.filter((f) => !headStories.includes(f))
    const atBase = affectedStories({ storyFiles: onlyAtBase, changedFiles: spec.changedFiles ?? [], workdir, ...base, previewFiles: previews(base) })
    const affected = [...atHead.files, ...atBase.files]
    log(`${affected.length} affected story file(s)${atHead.global ? ' (a global Storybook change)' : ''}`)
    if (affected.length === 0) {
      writeFileSync(join(out, 'manifest.json'), JSON.stringify(manifest, null, 2))
      return
    }
    const why = new Map(affected.map((a) => [a.file, a.why]))
    const headFiles = affected.map((a) => a.file).filter((f) => headStories.includes(f))
    const baseFiles = affected.map((a) => a.file).filter((f) => baseStories.includes(f))

    linkDependencies(join(repo, workdir), headWorkdir)
    const headBuild = join(out, 'storybook-head')
    const baseBuild = join(work, 'storybook-base')
    if (headFiles.length > 0) {
      log(`building Storybook at the head (${headFiles.length} story file(s))`)
      await buildStorybook(headWorkdir, headFiles, headBuild)
      manifest.storybook = 'storybook-head'
    }
    if (baseFiles.length > 0) {
      linkDependencies(join(repo, workdir), baseWorkdir)
      log(`building Storybook at the base (${baseFiles.length} story file(s))`)
      try {
        await buildStorybook(baseWorkdir, baseFiles, baseBuild)
      } catch (error) {
        manifest.notes.push(`The base Storybook did not build (${error.message}); every head screenshot is shown as new.`)
      }
    }

    const fileOf = (entry) => normalise(String(entry.importPath ?? '').replace(/^\.\//, ''))
    const headEntries = readIndex(headBuild).filter((e) => why.has(fileOf(e)))
    const baseEntries = readIndex(baseBuild).filter((e) => why.has(fileOf(e)))
    const byId = new Map()
    for (const e of baseEntries) byId.set(e.id, { entry: e, atBase: true, atHead: false })
    for (const e of headEntries) byId.set(e.id, { entry: e, atBase: byId.has(e.id), atHead: true })
    const { stories, truncated } = capStories([...byId.values()], spec.maxStories ?? 40)
    manifest.truncated = truncated

    const headServer = existsSync(headBuild) ? await serve(headBuild) : null
    const baseServer = existsSync(baseBuild) ? await serve(baseBuild) : null
    for (const s of [headServer, baseServer]) if (s) servers.push(s)
    const url = (server) => `http://127.0.0.1:${server.address().port}`
    browserHandle = await openBrowser()
    const page = await browserHandle.context.newPage()
    const shots = join(out, 'shots')
    mkdirSync(shots, { recursive: true })

    for (const { entry, atBase, atHead } of stories) {
      const file = `${workdir ? `${workdir}/` : ''}${fileOf(entry)}`
      const story = { id: entry.id, title: entry.title, name: entry.name, file, why: why.get(fileOf(entry)) ?? null, atBase, scenario: null }
      manifest.stories.push(story)
      for (const viewport of viewports) {
        const stem = join(shots, `${safeName(entry.id)}--${safeName(viewport.name)}`)
        const shot = { storyId: entry.id, viewport: viewport.name, width: viewport.width, height: viewport.height, before: null, after: null, diff: null, diffRatio: 0, changed: true, findings: [] }
        let base = null
        let head = { findings: [], error: null }
        try {
          if (atBase && baseServer) {
            base = await shoot(page, url(baseServer), entry.id, viewport, `${stem}.before.png`)
            shot.before = normalise(relative(out, `${stem}.before.png`))
          }
          if (atHead && headServer) {
            head = await shoot(page, url(headServer), entry.id, viewport, `${stem}.after.png`)
            shot.after = normalise(relative(out, `${stem}.after.png`))
          }
          if (shot.before && shot.after) {
            const diff = await diffInBrowser(page, join(out, shot.before), join(out, shot.after), `${stem}.diff.png`)
            shot.diff = normalise(relative(out, `${stem}.diff.png`))
            shot.diffRatio = diff.ratio
            // The same error page on both sides differs only in its stack trace (the server's port): not a screen change.
            shot.changed = diff.changed > 0 && !(base?.error && base.error === head.error)
          }
          shot.findings = markIntroduced(head.findings, shot.before ? base.findings : null)
          shot.outline = head.outline ?? null
          shot.baseOutline = base?.outline ?? null
          story.scenario ??= head.scenario ?? base?.scenario ?? null
        } catch (error) {
          manifest.notes.push(`${entry.id} at ${viewport.name}: ${error.message.split('\n')[0]}`)
        }
        manifest.shots.push(shot)
      }
      log(`captured ${entry.id}`)
    }
    writeFileSync(join(out, 'manifest.json'), JSON.stringify(manifest, null, 2))
    log(`done: ${manifest.stories.length} stories, ${manifest.shots.filter((s) => s.changed).length} changed shot(s)`)
  } finally {
    if (browserHandle) await browserHandle.close().catch(() => {})
    for (const server of servers) server.close()
    for (const tree of trees) {
      unlinkDependencies(join(tree, workdir))
      removeWorktree(repo, tree)
    }
    rmSync(work, { recursive: true, force: true })
  }
}

/**
 * GitHub #240: the scenario book. Checks out the head alone, builds Storybook for every story file matching `spec.book`, and
 * screenshots each story at each viewport with the layout and text checks, its outline and its scenario. Nothing is "introduced":
 * there is no base.
 */
async function captureBook({ spec, repo, workdir, out, work, viewports }) {
  const headTree = join(work, 'head')
  const manifest = { version: 1, stories: [], shots: [], storybook: null, truncated: false, notes: [] }
  let browserHandle = null
  let server = null
  try {
    addWorktree(repo, headTree, spec.headSha, workdir)
    const headWorkdir = join(headTree, workdir)
    const files = listFiles(headWorkdir, globToRegExp(spec.book ?? 'src/scenarios/**/*.stories.{ts,tsx}'))
    log(`${files.length} scenario story file(s)`)
    if (files.length === 0) {
      manifest.notes.push(`No story file matches ${spec.book}.`)
      writeFileSync(join(out, 'manifest.json'), JSON.stringify(manifest, null, 2))
      return
    }
    linkDependencies(join(repo, workdir), headWorkdir)
    const build = join(out, 'storybook-head')
    log('building the scenario book Storybook')
    await buildStorybook(headWorkdir, files, build)
    manifest.storybook = 'storybook-head'
    const fileOf = (entry) => normalise(String(entry.importPath ?? '').replace(/^\.\//, ''))
    const wanted = new Set(files)
    const entries = readIndex(build).filter((e) => wanted.has(fileOf(e)))
    const { stories, truncated } = capStories(entries, Math.max(spec.maxStories ?? 40, 200))
    manifest.truncated = truncated
    server = await serve(build)
    const url = `http://127.0.0.1:${server.address().port}`
    browserHandle = await openBrowser()
    const page = await browserHandle.context.newPage()
    const shots = join(out, 'shots')
    mkdirSync(shots, { recursive: true })
    for (const entry of stories) {
      const story = { id: entry.id, title: entry.title, name: entry.name, file: `${workdir ? `${workdir}/` : ''}${fileOf(entry)}`, why: 'scenario book', atBase: false, scenario: null }
      manifest.stories.push(story)
      for (const viewport of viewports) {
        const stem = join(shots, `${safeName(entry.id)}--${safeName(viewport.name)}`)
        const shot = { storyId: entry.id, viewport: viewport.name, width: viewport.width, height: viewport.height, before: null, after: null, diff: null, diffRatio: 0, changed: false, findings: [], outline: null, baseOutline: null }
        try {
          const head = await shoot(page, url, entry.id, viewport, `${stem}.png`)
          shot.after = normalise(relative(out, `${stem}.png`))
          shot.findings = head.findings.map((f) => ({ ...f, introduced: false }))
          shot.outline = head.outline ?? null
          story.scenario ??= head.scenario ?? null
        } catch (error) {
          manifest.notes.push(`${entry.id} at ${viewport.name}: ${error.message.split('\n')[0]}`)
        }
        manifest.shots.push(shot)
      }
      log(`captured ${entry.id}`)
    }
    writeFileSync(join(out, 'manifest.json'), JSON.stringify(manifest, null, 2))
    log(`done: ${manifest.stories.length} stories, ${manifest.stories.filter((s) => s.scenario).length} scenario steps`)
  } finally {
    if (browserHandle) await browserHandle.close().catch(() => {})
    if (server) server.close()
    unlinkDependencies(join(headTree, workdir))
    removeWorktree(repo, headTree)
    rmSync(work, { recursive: true, force: true })
  }
}

main().catch((error) => {
  console.error(`[screens] ${error.stack ?? error.message}`)
  process.exit(1)
})
