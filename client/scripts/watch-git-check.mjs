// CARD-0379: does the built-mode watcher (`vite build --watch` with ANTIPHON_VITE_KEEP_OUTDIR=1, as
// client/scripts/serve.mjs spawns it) rebuild after Git replaces a source file, every time?
//
// Git writes a changed file by unlinking it and creating a new one. A native per-file watch stays on
// the dead inode, so it can see the first replacement and nothing after it. This check builds a scratch
// Git repo holding this client's real vite.config.ts (and the module it imports) plus a tiny app, starts
// the real watcher there, moves the checkout four times (alternating merge --ff-only and reset --hard),
// each time changing the same .tsx file, and requires the served bundle to carry the new content after
// each move. Without polling the watcher goes deaf at one Git move and stays deaf for the rest of its
// life in some runs only (5 of 12 base runs on the Linux host, 2026-12-24); in the others it saw every
// move. So a base run can pass the moves, and the scope guard below is the red that never misses.
// It also resolves the same config without the env var: a plain `vite build` must not watch and the dev
// server must not poll, so only the watcher pays for polling.
//
// Run: node client/scripts/watch-git-check.mjs   (exit 0 green, 1 red, 2 setup error)
// It needs client/node_modules (npm ci). It starts nothing but its own vite child and kills it at the end.
import { spawn, execFileSync } from 'node:child_process'
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, symlinkSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'

// Scope guard: the polling lives only in the ANTIPHON_VITE_KEEP_OUTDIR branch of vite.config.ts.
async function scopeFailures(root) {
  const { resolveConfig } = await import('vite')
  const load = (command) => resolveConfig({ root, configFile: join(root, 'vite.config.ts'), logLevel: 'silent' }, command)
  const saved = process.env.ANTIPHON_VITE_KEEP_OUTDIR
  const failures = []
  try {
    delete process.env.ANTIPHON_VITE_KEEP_OUTDIR
    const build = await load('build')
    if (build.build.watch) failures.push(`plain vite build has build.watch=${JSON.stringify(build.build.watch)}`)
    const serve = await load('serve')
    if (serve.server.watch?.usePolling) failures.push('the dev server polls')
    process.env.ANTIPHON_VITE_KEEP_OUTDIR = '1'
    const watcher = await load('build')
    if (watcher.build.watch?.chokidar?.usePolling !== true) failures.push(`the watcher config does not poll: build.watch=${JSON.stringify(watcher.build.watch)}`)
  } finally {
    if (saved === undefined) delete process.env.ANTIPHON_VITE_KEEP_OUTDIR
    else process.env.ANTIPHON_VITE_KEEP_OUTDIR = saved
  }
  return failures
}

const CLIENT = join(dirname(fileURLToPath(import.meta.url)), '..')
const VITE_BIN = join(CLIENT, 'node_modules', 'vite', 'bin', 'vite.js')
const STEP_TIMEOUT_MS = 30_000
// Longer than the watcher's poll interval, so each move lands after the watcher has its baseline.
const SETTLE_MS = 4_000

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms))

function git(cwd, ...args) {
  return execFileSync('git', ['-c', 'user.name=check', '-c', 'user.email=check@localhost', '-c', 'commit.gpgsign=false', '-c', 'core.autocrlf=false', ...args], {
    cwd,
    encoding: 'utf8',
    stdio: ['ignore', 'pipe', 'pipe'],
  }).trim()
}

const markerSource = (v) => `export const marker: string = 'card0379-marker-${v}'\n`

function createRepo(root) {
  mkdirSync(join(root, 'src'), { recursive: true })
  mkdirSync(join(root, 'scripts'), { recursive: true })
  copyFileSync(join(CLIENT, 'vite.config.ts'), join(root, 'vite.config.ts'))
  copyFileSync(join(CLIENT, 'scripts', 'proxy-trace.mjs'), join(root, 'scripts', 'proxy-trace.mjs'))
  symlinkSync(join(CLIENT, 'node_modules'), join(root, 'node_modules'), 'junction')
  writeFileSync(join(root, '.gitignore'), 'node_modules\ndist\n')
  writeFileSync(join(root, 'index.html'), '<!doctype html><html><body><script type="module" src="/src/main.tsx"></script></body></html>\n')
  writeFileSync(join(root, 'src', 'main.tsx'), "import { marker } from './a'\ndocument.body.textContent = marker\n")
  git(root, 'init', '-q', '-b', 'main')
  const tags = ['v1', 'v2', 'v3', 'v4', 'v5']
  for (const v of tags) {
    writeFileSync(join(root, 'src', 'a.tsx'), markerSource(v))
    git(root, 'add', '-A')
    git(root, 'commit', '-q', '-m', v)
    git(root, 'tag', v)
  }
  git(root, 'checkout', '-q', '-B', 'work', 'v1')
}

// The content the built page serves: the entry script dist/index.html points at.
function servedBundle(root) {
  try {
    const html = readFileSync(join(root, 'dist', 'index.html'), 'utf8')
    const src = /<script[^>]+src="\/?([^"]+\.js)"/.exec(html)?.[1]
    return src ? readFileSync(join(root, 'dist', src), 'utf8') : ''
  } catch {
    return ''
  }
}

async function waitForMarker(root, v, child) {
  const want = `card0379-marker-${v}`
  const deadline = Date.now() + STEP_TIMEOUT_MS
  while (Date.now() < deadline) {
    if (child.exitCode !== null) return `watcher exited ${child.exitCode}`
    if (servedBundle(root).includes(want)) return null
    await sleep(200)
  }
  return `no rebuild carrying ${want} within ${STEP_TIMEOUT_MS} ms`
}

async function main() {
  if (!existsSync(VITE_BIN)) {
    console.error(`watch-git-check: ${VITE_BIN} is missing; run npm ci in client/ first`)
    return 2
  }
  const root = mkdtempSync(join(tmpdir(), 'card0379-watch-'))
  let child
  let log = ''
  try {
    createRepo(root)
    const scope = await scopeFailures(root)
    for (const failure of scope) console.log(`RED   scope: ${failure}`)
    if (scope.length === 0) console.log('GREEN scope: plain build does not watch, dev server does not poll, the watcher polls')
    child = spawn(process.execPath, [VITE_BIN, 'build', '--watch'], {
      cwd: root,
      env: { ...process.env, ANTIPHON_VITE_KEEP_OUTDIR: '1', NODE_ENV: 'production' },
      stdio: ['ignore', 'pipe', 'pipe'],
    })
    child.stdout.on('data', (d) => (log += d))
    child.stderr.on('data', (d) => (log += d))
    const builds = () => (log.match(/built in \d+/g) ?? []).length

    const steps = [['initial build', 'v1', () => {}]]
    for (const [i, v] of ['v2', 'v3', 'v4', 'v5'].entries()) {
      const args = i % 2 === 0 ? ['merge', '-q', '--ff-only', v] : ['reset', '-q', '--hard', v]
      steps.push([`git ${args.filter((a) => a !== '-q').join(' ')}`, v, () => git(root, ...args)])
    }
    for (const [name, v, move] of steps) {
      move()
      const failure = await waitForMarker(root, v, child)
      console.log(`${failure ? 'RED  ' : 'GREEN'} ${name}: ${failure ?? `served bundle carries card0379-marker-${v}`} (builds logged so far=${builds()})`)
      if (failure) {
        console.log('--- watcher output ---\n' + log.trim())
        return 1
      }
      await sleep(SETTLE_MS)
    }
    if (scope.length > 0) return 1
    console.log('watch-git-check: GREEN (the watcher rebuilt after each Git replacement)')
    return 0
  } finally {
    if (child && child.exitCode === null) {
      const exited = new Promise((resolve) => child.once('exit', resolve))
      child.kill()
      await exited
    }
    rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 })
  }
}

process.exitCode = await main().catch((e) => {
  console.error(`watch-git-check: setup error: ${e?.stack ?? e}`)
  return 2
})
