// Local-only executable contract for the actual recycle helper and resume boundary.
const fs = require('fs'), path = require('path'), cp = require('child_process'), assert = require('assert/strict');
const [mode, sourcePath] = process.argv.slice(2);
const source = fs.readFileSync(sourcePath, 'utf8');
const root = fs.mkdtempSync('/tmp/c1105-audit-');
const work = path.join(root, 'work'), repo = path.join(work, 'repo'), origin = path.join(root, 'origin.git');
const env = {...process.env, GIT_CONFIG_SYSTEM: '/dev/null', GIT_CONFIG_GLOBAL: '/dev/null', GIT_ALLOW_PROTOCOL: 'file', GIT_TERMINAL_PROMPT: '0'};
for (const key of Object.keys(env)) if (key.startsWith('GIT_') && !['GIT_CONFIG_SYSTEM', 'GIT_CONFIG_GLOBAL', 'GIT_ALLOW_PROTOCOL', 'GIT_TERMINAL_PROMPT'].includes(key)) delete env[key];
function run(exe, args, options = {}) {
    const result = cp.spawnSync(exe, args, {env, encoding: 'utf8', timeout: 45000, maxBuffer: 8e6, ...options});
    assert.equal(result.status, 0, `${exe}: ${result.stdout}\n${result.stderr}`);
    return result.stdout.trim();
}
const git = (...args) => run('git', ['-C', repo, ...args]);
function block(name) {
    const start = source.indexOf('\n' + name + '() {') + 1;
    assert.ok(start > 0, name);
    return source.slice(start, source.indexOf('\n}\n', start) + 3);
}
// Resume pastes production functions. A later call must be pasted or stubbed;
// commenting out a name is not a call. c1008_forward_host_proof is the witness.
const resumeStubs = new Set(['c1008_volume', 'c1008_save', 'c1008_refuse', 'c1008_git_program']);
const resumeRoots = ['c1008_resolve_audit_cap', 'c1008_audit', 'c1008_audit_checked'];
function stripShellComments(text) {
    return text.split('\n').map(line => {
        let quote = '';
        for (let i = 0; i < line.length; i++) {
            const c = line[i];
            if (quote) {
                if (c === quote && line[i - 1] !== '\\') quote = '';
                continue;
            }
            if (c === '"' || c === "'") { quote = c; continue; }
            if (c === '#' && (i === 0 || /\s/.test(line[i - 1]))) return line.slice(0, i).replace(/\s+$/, '');
        }
        return line;
    }).join('\n');
}
function definedFunctionNames(text) {
    return [...text.matchAll(/^([A-Za-z_][A-Za-z0-9_]*)\(\) \{$/gm)].map(match => match[1]);
}
function calledFunctions(body, universe) {
    const text = stripShellComments(body);
    const found = [];
    for (const name of universe) {
        const re = new RegExp('(?:^|[^A-Za-z0-9_])' + name + '(?![A-Za-z0-9_])', 'g');
        let match;
        while ((match = re.exec(text))) {
            const lineStart = text.lastIndexOf('\n', match.index) + 1;
            const lineEnd = text.indexOf('\n', match.index);
            const line = text.slice(lineStart, lineEnd < 0 ? text.length : lineEnd);
            if (line.startsWith(name + '() {')) continue;
            found.push(name);
            break;
        }
    }
    return found;
}
function resumeCallerSlice() {
    const start = source.indexOf('    c1008_audit_checked; audit="$C1008_AUDIT"');
    const end = source.indexOf('    while IFS= read -r id;', start);
    assert.ok(start > 0 && end > start, 'resume caller slice');
    return source.slice(start, end);
}
function resumeExtraction(slice) {
    const universe = new Set(definedFunctionNames(source));
    const queue = [...resumeRoots];
    for (const call of calledFunctions(slice, universe)) queue.push(call);
    const seen = new Set();
    const order = [];
    while (queue.length) {
        const name = queue.shift();
        if (seen.has(name) || resumeStubs.has(name)) continue;
        assert.ok(universe.has(name), 'resume extraction calls ' + name + ', which c590-remote.sh does not define');
        seen.add(name);
        order.push(name);
        for (const call of calledFunctions(block(name), universe)) queue.push(call);
    }
    order.sort((a, b) => source.indexOf('\n' + a + '() {') - source.indexOf('\n' + b + '() {'));
    const bodies = order.map(name => block(name)).join('\n');
    const defined = new Set([...resumeStubs, ...definedFunctionNames(bodies)]);
    const missing = [];
    for (const name of definedFunctionNames(bodies)) {
        for (const call of calledFunctions(block(name), universe)) {
            if (!defined.has(call)) missing.push(name + ' calls ' + call + ', which is not in the extracted set');
        }
    }
    for (const call of calledFunctions(slice, universe)) {
        if (!defined.has(call)) missing.push('resume caller calls ' + call + ', which is not in the extracted set');
    }
    assert.deepEqual(missing, [], 'resume extraction is not closed:\n' + missing.join('\n'));
    assert.ok(bodies.includes('\nc1008_forward_host_proof() {') || bodies.startsWith('c1008_forward_host_proof() {'),
        'resume extraction omitted c1008_forward_host_proof');
    return bodies;
}
function remove(target) {
    assert.ok(fs.realpathSync(target).startsWith(fs.realpathSync(root) + '/'));
    fs.rmSync(target, {recursive: true});
}
function setup() {
    fs.mkdirSync(work);
    run('git', ['init', '-q', '--bare', '--initial-branch=master', origin]);
    run('git', ['-C', origin, 'config', 'uploadpack.allowFilter', 'true']);
    run('git', ['-C', origin, 'config', 'uploadpack.allowAnySHA1InWant', 'true']);
    const src = path.join(root, 'src');
    run('git', ['init', '-q', '-b', 'master', src]);
    const s = (...args) => run('git', ['-C', src, ...args]);
    s('config', 'user.name', 'Fixture'); s('config', 'user.email', 'fixture@example.invalid');
    fs.writeFileSync(path.join(src, '.gitignore'), 'ignored\nbin-*/\nobj/\n');
    fs.writeFileSync(path.join(src, 'file'), 'A\n'); s('add', '.'); s('commit', '-qm', 'A');
    fs.writeFileSync(path.join(src, 'file'), 'B\n'); s('commit', '-qam', 'B'); s('push', '-q', origin, 'master');
    const lines = source.split('\n').filter(x => x.includes('git clone --filter=blob:none --no-checkout'));
    assert.equal(lines.length, 1);
    run('bash', ['-c', lines[0], 'antiphon-seed', 'ignored', 'file://' + origin], {env: {...env, repo}});
    git('config', 'user.name', 'Fixture'); git('config', 'user.email', 'fixture@example.invalid');
    const blob = git('rev-parse', 'HEAD:file');
    const missing = run('git', ['-C', repo, 'rev-list', '--objects', '--missing=print', 'HEAD'], {env: {...env, GIT_NO_LAZY_FETCH: '1'}});
    assert.ok(missing.split('\n').includes('?' + blob), 'seed must really lack HEAD blob');
    assert.equal(cp.spawnSync('git', ['-C', repo, 'cat-file', '-e', blob], {env: {...env, GIT_NO_LAZY_FETCH: '1'}}).status, 1, 'no blob may be fetched');
}
// The runner's /tmp is <root>/runner-tmp here; a row that mounts the runner-tmp volume
// moves it to <root>/mnt-tmp, so the recorded path itself is absent, as in the helper.
const runnerTmp = path.join(root, 'runner-tmp'), mntTmp = path.join(root, 'mnt-tmp');
let tmpMount = null, readOnly = false;
function helper(edit = x => x) {
    const match = source.match(/cat <<'C1008_GIT'\n([\s\S]*?)\nC1008_GIT/);
    assert.ok(match); assert.equal(match[1].split('readlink -e /work').length, 2); assert.equal(match[1].split('\nrunner_tmp=/tmp\n').length, 2);
    fs.writeFileSync(path.join(root, 'helper.sh'), edit(match[1].replace('readlink -e /work', 'readlink -e "$C1105_WORK"')
        .replace('\nrunner_tmp=/tmp\n', '\nrunner_tmp="$C1105_RUNNER_TMP"\n')));
}
// The origin proof fetch fails, or runs out of time: the audit falls back to present heads.
const proofFetch = 'timeout --kill-after=5s "${cap}s" git --git-dir="$proof" fetch';
function noFetch() { helper(text => { assert.equal(text.split(proofFetch).length, 2); return text.replace(proofFetch, proofFetch + ' --upload-pack=false'); }); }
// The timeout fires while the fetch waits for an origin that never answers, so no Git process is
// killed between its trace start and its parameter events.
function fetchTimeout() { helper(text => { assert.equal(text.split(proofFetch).length, 2); return text.replace(proofFetch, proofFetch.replace('"${cap}s"', '2s') + " --upload-pack='sleep 10; git-upload-pack'"); }); }
// Repair 7: every proof fetch together has a 600 s allowance besides its own 300 s cap. Each fetch is
// charged as if it took the given seconds (its real duration plus the offset), so no Git is killed.
const allowanceLine = '\nfetch_left_ms=600000\n', capLine = '    [ "$fetch_left_ms" -ge 300000 ] || cap=$(((fetch_left_ms + 999) / 1000))\n';
const fetchEnd = 'ended="$(date +%s%N)"';
function allowance(ms, chargedSeconds = 0) {
    helper(text => {
        assert.equal(text.split(allowanceLine).length, 2); assert.equal(text.split(capLine).length, 2); assert.equal(text.split(fetchEnd).length, 2);
        return text.replace(allowanceLine, `\nfetch_left_ms=${ms}\n`).replace(fetchEnd, `ended="$(date -d '+${chargedSeconds} seconds' +%s%N)"`);
    });
}
// A blobless seed clone of origin as another repository (its own common directory) in the work volume.
function seedClone(dir) {
    const line = source.split('\n').filter(x => x.includes('git clone --filter=blob:none --no-checkout'));
    assert.equal(line.length, 1);
    run('bash', ['-c', line[0], 'antiphon-seed', 'ignored', 'file://' + origin], {env: {...env, repo: dir}});
}
// Metadata of every path in the audited volume except access times.
function snapshot() {
    const out = [];
    (function walk(dir) { for (const name of fs.readdirSync(dir).sort()) {
        const p = path.join(dir, name), st = fs.lstatSync(p, {bigint: true});
        out.push([p, st.mode, st.size, st.mtimeNs, st.ctimeNs, st.ino].join(' '));
        if (st.isDirectory()) walk(p);
    } })(work);
    return out.join('\n');
}
// Every Git start carries the no-fetch, no-system/global-config and no-commit-graph values.
const required = {GIT_NO_LAZY_FETCH:'1', GIT_CONFIG_SYSTEM:'/dev/null', GIT_CONFIG_GLOBAL:'/dev/null', GIT_CONFIG_COUNT:'7',
    GIT_CONFIG_KEY_0:'core.commitGraph', GIT_CONFIG_VALUE_0:'false', GIT_CONFIG_KEY_1:'gc.writeCommitGraph', GIT_CONFIG_VALUE_1:'false'};
let events = [];
function audit(timeout = 45000) {
    const trace = path.join(root, 'trace.jsonl');
    if (fs.existsSync(trace)) fs.rmSync(trace);
    const extra = tmpMount ? {C1008_TMP_MOUNT: tmpMount} : {};
    // Read-only: the work volume is bind-mounted read-only in a private mount namespace;
    // a successful write probe exits 97 before the audit runs.
    const command = readOnly ? ['unshare', ['-Urm', 'bash', '-c', 'mount --bind "$C1105_WORK" "$C1105_WORK" && mount -o remount,ro,bind "$C1105_WORK" "$C1105_WORK" || exit 98; ' +
        'if touch "$C1105_WORK/.write-probe" 2>/dev/null; then exit 97; fi; exec bash "$0"', path.join(root, 'helper.sh')]] : ['bash', [path.join(root, 'helper.sh')]];
    const result = cp.spawnSync(command[0], command[1], {env: {...env, ...extra, C1105_WORK: work, C1105_RUNNER_TMP: runnerTmp, GIT_TRACE2_EVENT: trace,
        GIT_TRACE2_ENV_VARS: Object.keys(required).join(',')}, encoding: 'utf8', timeout, maxBuffer: 64e6});
    assert.ok(result.status !== 97 && result.status !== 98, 'the work volume must be mounted read-only: ' + result.status);
    const text = fs.existsSync(trace) ? fs.readFileSync(trace, 'utf8').trim() : '';
    events = text ? text.split('\n').map(JSON.parse) : [];
    // CARD-2771 finds a hidden repository in the evidence tree before Git starts.
    // Those refusals still have to exit 2 and name the reason and the entry.
    const preGitEvidenceRefusal = events.length === 0 && result.status === 2 && (
        mode === 'antiphon-evidence-git' || mode === 'antiphon-evidence-head' ||
        mode === 'review-evidence-repo' || mode === 'review-evidence-bare' ||
        mode === 'review-evidence-gitfile' || mode === 'review-evidence-deep' ||
        mode === 'review-evidence-head');
    assert.ok(events.length > 0 || mode === 'audit-timeout' || preGitEvidenceRefusal, 'the audit ran Git');
    // Repair 6: the only fetch is the origin proof into the scratch repository: whole heads,
    // blobless, never into the audited volume and never a lazy (--stdin) object fetch.
    for (const x of events.filter(x => x.event === 'start' && x.argv?.includes('fetch'))) {
        const gitDir = x.argv.find(a => a.startsWith('--git-dir='));
        assert.ok(x.argv.includes('+refs/heads/*:refs/c1008/origin/*') && x.argv.includes('--filter=blob:none') && !x.argv.includes('--stdin')
            && gitDir && !path.resolve(gitDir.slice(10)).startsWith(work + '/'), 'audit must never lazy-fetch: ' + x.argv.join(' '));
    }
    const params = new Set(events.filter(x => x.event === 'def_param').map(x => x.sid + '\0' + x.param + '\0' + x.value));
    // A local-transport git-upload-pack serves the origin repository, and Git clears per-repository
    // configuration variables for that other repository; it never reads the audited volume. Its own
    // children (pack-objects for the repair 6 proof fetch) run in the origin repository too.
    const originSide = events.filter(x => x.event === 'start' && /(^|\/)git-upload-pack$/.test(x.argv[0]) && x.argv[1] === path.join(root, 'origin.git')).map(x => x.sid);
    for (const start of events.filter(x => x.event === 'start')) for (const [key, value] of Object.entries(required))
        if (!(/^GIT_CONFIG_(COUNT|KEY_|VALUE_)/.test(key) && originSide.some(sid => start.sid === sid || start.sid.startsWith(sid + '/')))) assert.ok(params.has(start.sid + "\0" + key + "\0" + value), `${key} missing at git start ${start.argv.join(" ")}`);
    return result;
}
// Git starts during the last audit whose argv holds this exact argument.
const starts = arg => events.filter(x => x.event === 'start' && x.argv.includes(arg)).length;
function checkout() { git('reset', '--hard', 'HEAD'); }
function eraseIndexAndFiles() { for (const name of fs.readdirSync(repo)) if (name !== '.git') remove(path.join(repo, name)); remove(path.join(repo, '.git/index')); }
function privateCommit() { git('commit', '--allow-empty', '-qm', 'private'); return git('rev-parse', 'HEAD'); }
function expireLogs() { git('reflog', 'expire', '--expire=all', '--all'); }
function objectLoss(spec) {
    const oid = git('rev-parse', spec), packs = path.join(repo, '.git/objects/pack');
    for (const name of fs.readdirSync(packs).filter(x => x.endsWith('.pack'))) {
        const bytes = fs.readFileSync(path.join(packs, name));
        fs.renameSync(path.join(packs, name), path.join(root, name));
        run('git', ['-C', repo, 'unpack-objects', '-r'], {input: bytes});
    }
    for (const name of fs.readdirSync(packs)) remove(path.join(packs, name));
    remove(path.join(repo, '.git/objects', oid.slice(0, 2), oid.slice(2)));
}
const U = 'RecycleUnpublishedWork', K = 'RecycleGitAuditUnknown', D = 'RecycleWorktreeDirty', P = '';
const gd = (...parts) => path.join(repo, '.git', ...parts);
function put(rel, text) { fs.mkdirSync(path.dirname(gd(rel)), {recursive: true}); fs.writeFileSync(gd(rel), text); }
function add(rel, text) { fs.mkdirSync(path.dirname(gd(rel)), {recursive: true}); fs.appendFileSync(gd(rel), text); }
// A commit no ref, reflog or index names until the row stores it in one location.
function priv() { return git('commit-tree', 'HEAD^{tree}', '-p', 'HEAD', '-m', 'private'); }
const head = () => git('rev-parse', 'HEAD');
const entry = (oid, old) => `${old ?? head()} ${oid} Fixture <fixture@example.invalid> 1700000000 +0000\tprivate\n`;
function linked() { checkout(); git('worktree', 'add', '-q', '--detach', path.join(work, 'linked'), 'HEAD'); return 'worktrees/linked/'; }
const lg = (...args) => run('git', ['-C', path.join(work, 'linked'), ...args]);
const lp = rel => path.join(work, 'linked', rel);
const sorted = text => text.trim().split('\n').sort().join('\n');
// A tree as git leaves in AUTO_MERGE: the conflicted result, named by no ref.
function conflictTree() {
    const blob = run('git', ['-C', repo, 'hash-object', '-w', '--stdin'], {input: '<<<<<<< private\n'});
    return run('git', ['-C', repo, 'mktree'], {input: `100644 blob ${blob}\tfile\n`});
}
// Staged private bytes in a linked worktree's own index; only that index names them.
function stagedLinked() {
    linked(); fs.writeFileSync(path.join(work, 'linked', 'new'), 'sole staged bytes'); lg('add', 'new');
    const blob = lg('rev-parse', ':new');
    const all = run('git', ['-C', repo, 'rev-list', '--objects', '--missing=print', '--all'], {env: {...env, GIT_NO_LAZY_FETCH: '1'}});
    assert.equal(all.includes(blob), false, 'no commit, ref or reflog names the staged blob');
}
const s = (...args) => run('git', ['-C', path.join(root, 'src'), ...args]);
// Origin gains heads this clone never fetched, as for a drained runner's mirror.
function originAhead() {
    s('push', '-q', origin, 'master:refs/heads/feature'); git('fetch', '-q', 'origin');
    s('commit', '-q', '--allow-empty', '-m', 'ahead'); s('push', '-q', origin, 'master', 'master:refs/heads/new-branch');
    const ahead = s('rev-parse', 'HEAD');
    assert.equal(cp.spawnSync('git', ['-C', repo, 'cat-file', '-e', ahead], {env: {...env, GIT_NO_LAZY_FETCH: '1'}}).status, 1, 'origin head absent here');
}
function trackingOnly() {
    s('checkout', '-q', '-b', 'gone'); s('commit', '-q', '--allow-empty', '-m', 'gone'); s('push', '-q', origin, 'gone');
    git('fetch', '-q', 'origin'); s('push', '-q', origin, ':gone'); s('checkout', '-q', 'master');
    assert.ok(git('for-each-ref', 'refs/remotes/origin/gone'));
}
function fetchOther() {
    const other = path.join(root, 'other.git'); run('git', ['clone', '-q', '--bare', origin, other]);
    const oid = run('git', ['-C', other, '-c', 'user.name=Fixture', '-c', 'user.email=fixture@example.invalid', 'commit-tree', 'HEAD^{tree}', '-p', 'HEAD', '-m', 'private']);
    run('git', ['-C', other, 'update-ref', 'refs/heads/master', oid]); git('fetch', '-q', 'file://' + other, 'master');
    assert.equal(git('rev-parse', 'FETCH_HEAD'), oid); assert.equal(git('for-each-ref', '--contains', oid), '');
}
// A linked checkout the runner registered under its /tmp (CARD-1005/0983 verification
// worktrees on server2); the helper sees the runner-tmp volume only at its mount.
function tmpLinked(name = 'c1005-master') {
    checkout(); git('worktree', 'add', '-q', '--detach', path.join(runnerTmp, name), 'HEAD');
    fs.renameSync(runnerTmp, mntTmp); tmpMount = mntTmp;
    assert.equal(fs.existsSync(path.join(runnerTmp, name)), false, 'the recorded path is absent where the helper runs');
    return path.join(mntTmp, name);
}
// Repair 8: the registered checkout moved to <mount>/<target>, reached through the symlink
// <mount>/<link> -> <target> exactly as the kernel resolves the recorded runner path. A
// target with a remaining component (link/checkout) holds the checkout one level down.
function linkTarget(target, recorded, dirty = true) {
    const c = tmpLinked(), deep = recorded.includes('/'), actual = deep ? path.join(mntTmp, target, 'checkout') : path.join(mntTmp, target);
    if (deep) fs.mkdirSync(path.join(mntTmp, target));
    fs.renameSync(c, actual); fs.symlinkSync(target, path.join(mntTmp, recorded.split('/')[0]));
    put('worktrees/c1005-master/gitdir', runnerTmp + '/' + recorded + '/.git\n');
    if (dirty) fs.writeFileSync(path.join(actual, 'new'), 'sole private bytes');
    assert.equal(fs.readlinkSync(path.join(mntTmp, recorded.split('/')[0])), target, 'the link holds the exact target bytes');
    assert.equal(fs.realpathSync(path.join(mntTmp, recorded)), actual, 'the kernel resolves the recorded runner path to the checkout');
    if (target !== target.replace(/[\0-\x1f\x7f]/g, '')) assert.equal(fs.existsSync(path.join(mntTmp, target.replace(/[\0-\x1f\x7f]+$/, ''))), false, 'the stripped path is absent');
    assert.equal(run('git', ['-C', actual, 'status', '--porcelain', '--untracked-files=all']), dirty ? '?? new' : '', 'Git status of the real checkout');
}
// Replay 3a: the clone's master and origin/master are stale; origin's master moved on to
// a head the clone never fetched; the only present advertised head (side) is older.
function staleMaster() {
    s('push', '-q', origin, 'HEAD~1:refs/heads/side'); s('commit', '-q', '--allow-empty', '-m', 'moved on'); s('push', '-q', origin, 'master');
    assert.equal(cp.spawnSync('git', ['-C', repo, 'cat-file', '-e', s('rev-parse', 'HEAD')], {env: {...env, GIT_NO_LAZY_FETCH: '1'}}).status, 1, 'origin master absent here');
    assert.equal(git('rev-parse', 'origin/master'), s('rev-parse', 'HEAD~1'));
}
function bareMirror() {
    const bare = path.join(work, 'bare.git'); run('git', ['clone', '-q', '--mirror', repo, bare]);
    run('git', ['-C', bare, 'remote', 'set-url', 'origin', origin]); return bare;
}
function reftable() {
    remove(gd('logs')); git('refs', 'migrate', '--ref-format=reftable'); assert.ok(fs.existsSync(gd('reftable')));
    const was = head(), oid = priv(); git('update-ref', '-m', 'private', 'HEAD', oid); git('update-ref', '-m', 'back', 'HEAD', was);
}
function moduleDir() {
    const sub = gd('modules/sub'); run('git', ['clone', '-q', '--bare', origin, sub]);
    run('git', ['-C', sub, 'update-ref', 'refs/heads/private', run('git', ['-C', sub, '-c', 'user.name=Fixture', '-c', 'user.email=fixture@example.invalid', 'commit-tree', 'HEAD^{tree}', '-p', 'HEAD', '-m', 'private'])]);
}
function longLived() {
    // Deploy-seeded clone after normal use: filtered fetches, a remote branch that
    // is pruned after gc wrote info/refs, and the deploy's own fetch of FETCH_HEAD.
    const src = path.join(root, 'src'), s = (...args) => run('git', ['-C', src, ...args]);
    s('checkout', '-q', '-b', 'feature'); s('commit', '-q', '--allow-empty', '-m', 'feature'); s('push', '-q', origin, 'feature');
    git('fetch', '-q', '--filter=blob:none', 'origin'); git('gc', '-q');
    const feature = git('rev-parse', 'origin/feature');
    assert.ok(fs.readFileSync(gd('info/refs'), 'utf8').includes(feature), 'gc must record the soon-stale branch');
    run('git', ['-C', origin, 'update-ref', '-d', 'refs/heads/feature']); git('fetch', '-q', '--prune', 'origin');
    git('fetch', '-q', '--no-tags', 'origin', 'master');
    assert.equal(git('rev-parse', 'FETCH_HEAD'), git('rev-parse', 'origin/master'));
    for (const line of fs.readFileSync(gd('logs/HEAD'), 'utf8').trim().split('\n')) assert.match(line, /\tclone: /);
    assert.equal(cp.spawnSync('git', ['-C', repo, 'cat-file', '-e', git('rev-parse', 'HEAD:file')], {env: {...env, GIT_NO_LAZY_FETCH: '1'}}).status, 1, 'HEAD blob stays absent');
}
// A whole volume shaped like the server2 replay: one blobless mirror and many
// linked worktrees, each with a few hundred tracked files and ignored build output.
function volumeScale(count, files) {
    const src = path.join(root, 'src');
    for (let i = 0; i < files; i++) {
        const dir = path.join(src, 'd' + (i % 20)); fs.mkdirSync(dir, {recursive: true});
        fs.writeFileSync(path.join(dir, 'f' + i + '.cs'), `// line ${i}\n`.repeat(40));
    }
    s('add', '.'); s('commit', '-qm', 'tree'); s('push', '-q', origin, 'master'); git('fetch', '-q', 'origin');
    for (let i = 0; i < count; i++) {
        const name = 'task-' + String(i).padStart(4, '0'), wt = path.join(work, 'worktrees', name);
        git('worktree', 'add', '-q', '-b', name, wt, 'origin/master');
        for (const rel of ['bin-c1105/a.dll', 'bin-c1105/a.pdb', 'obj/project.assets.json']) {
            fs.mkdirSync(path.dirname(path.join(wt, rel)), {recursive: true}); fs.writeFileSync(path.join(wt, rel), 'build output ' + i);
        }
    }
    git('push', '-q', 'origin', 'refs/heads/task-*:refs/heads/task-*');
}
// CARD-1335. gitdir-entry names the admin directory being classified, relative to
// the work volume. A linked admin is worktrees/<id>; the common directory is .git.
const linkedAdmin = /^audit check=gitdir-entry status=0 repo=repo admin=repo\/\.git\/worktrees\/linked$/m;
const commonAdmin = /^audit check=gitdir-entry status=0 repo=repo admin=repo\/\.git$/m;
// Evidence-walk refusals keep check=gitdir-entry and append the entry relative to the admin.
function evidenceEntry(rel) {
    const escaped = rel.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
    return new RegExp('^audit check=gitdir-entry status=0 repo=repo admin=repo/\\.git entry=' + escaped + '$', 'm');
}
function mirrorStamp(text) {
    put(linked() + 'antiphon-mirror-owner.json', text ?? '{"taskId":"d3c62283-34af-4c7a-b79a-16e068fde52e","creationGeneration":"695a5dab-0e8d-4efb-89ae-d4deb96d8045","preparationId":"148c04fe-58ac-4f89-b082-652dd77c4eca"}\n');
}
// Holds antiphon-build-output.lock the way FileShare.None does: exclusive flock.
// Returns a release function. The audit's own probe must fail while this lives.
function holdCheckpointLock(rel) {
    const file = gd(rel);
    fs.mkdirSync(path.dirname(file), {recursive: true});
    // Linux flock stays with the open file description shared with child fd 3.
    // Acquire synchronously so the probe cannot win a race with the holder.
    const fd = fs.openSync(file, 'w+');
    try {
        run('flock', ['-n', '-x', '3'], {stdio: ['ignore', 'pipe', 'pipe', fd], timeout: 5000});
        const probe = cp.spawnSync('flock', ['-n', '-x', '--', file, 'true'], {timeout: 5000});
        assert.equal(probe.status, 1, 'checkpoint lock was not held');
        return () => fs.closeSync(fd);
    } catch (error) {
        fs.closeSync(fd);
        throw error;
    }
}
let releaseCheckpointLock = () => {};
// CARD-1594. The tree a delegate wrote under the common git directory: logs, TRX,
// HTML and timing JSONL. One file is executable. review-evidence/ does not forbid that.
function evidenceTree() {
    put('antiphon-evidence/task-x/build.log', 'build log\n');
    put('antiphon-evidence/task-x/tests.trx', '<TestRun/>\n');
    put('antiphon-evidence/task-x/report.html', '<html></html>\n');
    put('antiphon-evidence/task-x/out/timing.jsonl', '{"ms":1}\n');
    fs.chmodSync(gd('antiphon-evidence/task-x/build.log'), 0o755);
}
// Plain Final Review reports. Content is never read: a patch in the markdown
// still passes. logs is a directory of notes, not the parent reflog.
function reviewReports() {
    put('review-evidence/4a14585d/review.md', 'evidence\n--- a/file\n+++ b/file\n');
    put('review-evidence/4a14585d/notes/findings.md', 'unpublished notes\n');
    put('review-evidence/4a14585d/logs/build.log', 'log\n');
    fs.chmodSync(gd('review-evidence/4a14585d/review.md'), 0o755);
}
function otherAuditUid() {
    const bin = path.join(root, 'fake-bin');
    fs.mkdirSync(bin);
    fs.writeFileSync(path.join(bin, 'id'), "#!/bin/sh\nif [ \"$1\" = -u ]; then printf '%s\\n' 99999; exit 0; fi\nexec /usr/bin/id \"$@\"\n");
    fs.chmodSync(path.join(bin, 'id'), 0o755);
    env.PATH = bin + path.delimiter + env.PATH;
}
// HIDDEN-LOCATIONS-BEGIN: one row per Git-directory location (closure table in
// docs/investigations/2026-10-07-card-1105-git-audit-promisor.md). A private commit
// stored only in that location must refuse; a published one must pass.
const hidden = {
    'head': [U, () => put('HEAD', priv() + '\n')],
    'loose-ref': [U, () => put('refs/heads/private', priv() + '\n')],
    'packed-ref': [U, () => add('packed-refs', `${priv()} refs/heads/private\n`)],
    'reflog': [U, () => add('logs/HEAD', entry(priv()))],
    'stash': [U, () => { checkout(); fs.writeFileSync(path.join(repo, 'file'), 'private'); git('stash', 'push', '-qm', 'private'); }],
    'notes': [U, () => git('notes', 'add', '-m', 'private', priv())],
    'index': [D, () => { checkout(); fs.writeFileSync(path.join(repo, 'file'), 'private'); git('add', 'file'); }],
    'linked-head': [U, () => put(linked() + 'HEAD', priv() + '\n')],
    'linked-ref': [U, () => put(linked() + 'refs/worktree/private', priv() + '\n')],
    'linked-reflog': [U, () => add(linked() + 'logs/HEAD', entry(priv()))],
    'linked-reset': [U, () => { linked(); lg('commit', '-q', '--allow-empty', '-m', 'private'); lg('reset', '-q', '--hard', 'HEAD~1'); }],
    'linked-orig-head': [U, () => put(linked() + 'ORIG_HEAD', priv() + '\n')],
    'linked-fetch-head': [U, () => put(linked() + 'FETCH_HEAD', `${priv()}\t\tbranch 'master' of other\n`)],
    'linked-merge-head': [K, () => put(linked() + 'MERGE_HEAD', priv() + '\n'), 'check=lock-MERGE_HEAD'],
    'orig-head': [U, () => put('ORIG_HEAD', priv() + '\n')],
    'orig-head-missing': [K, () => put('ORIG_HEAD', 'f'.repeat(40) + '\n'), 'check=rev-list-objects'],
    'fetch-head': [U, fetchOther],
    'rebase-head': [U, () => put('REBASE_HEAD', priv() + '\n')],
    'bisect-head': [U, () => put('BISECT_HEAD', priv() + '\n')],
    // Git leaves AUTO_MERGE (a tree) after a conflicted merge or rebase; replayed on server2.
    'auto-merge': [P, () => put('AUTO_MERGE', conflictTree() + '\n')],
    'auto-merge-commit': [K, () => put('AUTO_MERGE', priv() + '\n'), 'check=auto-merge-type'],
    'auto-merge-sequencer': [K, () => { put('AUTO_MERGE', conflictTree() + '\n'); put('sequencer/head', head() + '\n'); }, 'check=lock-AUTO_MERGE'],
    'auto-merge-in-progress': [K, () => {
        checkout(); git('checkout', '-q', '-b', 'side', 'HEAD~1'); fs.writeFileSync(path.join(repo, 'file'), 'side\n'); git('commit', '-qam', 'side');
        git('checkout', '-q', 'master'); fs.writeFileSync(path.join(repo, 'file'), 'main\n'); git('commit', '-qam', 'main');
        assert.equal(cp.spawnSync('git', ['-C', repo, 'merge', 'side'], {env}).status, 1); assert.ok(fs.existsSync(gd('AUTO_MERGE')));
    }, 'check=lock-MERGE_HEAD'],
    'merge-autostash': [U, () => put('MERGE_AUTOSTASH', priv() + '\n')],
    'merge-head': [K, () => put('MERGE_HEAD', priv() + '\n'), 'check=lock-MERGE_HEAD'],
    'cherry-pick-head': [K, () => put('CHERRY_PICK_HEAD', priv() + '\n'), 'check=lock-CHERRY_PICK_HEAD'],
    'revert-head': [K, () => put('REVERT_HEAD', priv() + '\n'), 'check=lock-REVERT_HEAD'],
    'rebase-merge': [K, () => put('rebase-merge/orig-head', priv() + '\n'), 'check=lock-rebase-merge'],
    'rebase-apply': [K, () => put('rebase-apply/orig-head', priv() + '\n'), 'check=lock-rebase-apply'],
    'sequencer': [K, () => put('sequencer/head', priv() + '\n'), 'check=lock-sequencer'],
    'bisect-state': [K, () => put('BISECT_EXPECTED_REV', priv() + '\n'), 'check=lock-BISECT_EXPECTED_REV'],
    'notes-merge': [K, () => put('NOTES_MERGE_PARTIAL', priv() + '\n'), 'check=lock-NOTES_MERGE_PARTIAL'],
    'ref-lock': [K, () => put('refs/heads/private.lock', priv() + '\n'), 'check=lock-ref'],
    'replace': [K, () => put('refs/replace/' + priv(), head() + '\n'), 'check=replace-ref'],
    'replace-packed': [K, () => add('packed-refs', `${head()} refs/replace/${priv()}\n`), 'check=replace-ref'],
    'grafts': [K, () => put('info/grafts', `${head()} ${priv()}\n`), 'check=grafts'],
    'info-entry': [K, () => put('info/private', priv() + '\n'), 'check=gitdir-info'],
    'unknown-entry': [K, () => { const oid = priv(); put('lost-found/commit/' + oid, oid + '\n'); }, commonAdmin],
    'modules': [K, moduleDir, 'check=gitdir-modules'],
    'reftable': [K, reftable, 'check=ref-storage'],
    'bare-index': [K, () => { const bare = bareMirror(), blob = run('git', ['-C', bare, 'hash-object', '-w', '--stdin'], {input: 'private'});
        run('git', ['-C', bare, 'update-index', '--add', '--cacheinfo', `100644,${blob},private`]); }, 'check=bare-index'],
    'published-fetch-head': [P, () => git('fetch', '-q', '--no-tags', 'origin', 'master')],
    'published-orig-head': [P, () => put('ORIG_HEAD', git('rev-parse', 'HEAD~1') + '\n')],
    'published-linked': [P, () => { linked(); lg('reset', '-q', '--hard', 'HEAD~1'); lg('reset', '-q', '--hard', 'ORIG_HEAD'); }],
    'published-gc': [P, () => { git('fetch', '-q', 'origin'); git('gc', '-q'); assert.ok(fs.existsSync(gd('info/refs'))); }],
    // Origin ahead of the clone: compare only against advertised heads present here.
    'origin-ahead': [P, originAhead],
    'origin-tracking-deleted': [U, trackingOnly],
    // Repair 6: without the origin proof fetch (it failed) no present head refuses; with it, origin's
    // fetched master proves the clone's commits.
    'origin-none-present': [K, () => { noFetch(); s('commit', '-q', '--allow-empty', '-m', 'ahead'); s('push', '-q', origin, 'master'); }, 'check=origin-present'],
    'origin-none-present-fetched': [P, () => { s('commit', '-q', '--allow-empty', '-m', 'ahead'); s('push', '-q', origin, 'master'); }],
    // update-ref refuses a tree on a branch; the file is written directly.
    'origin-non-commit': [K, () => fs.writeFileSync(path.join(origin, 'refs/heads/tree'), git('rev-parse', 'HEAD^{tree}') + '\n'), 'check=origin-type'],
    // Every worktrees/<id> is audited whether or not its checkout exists or points back.
    'stale-pointer-staged': [D, () => { stagedLinked(); put('worktrees/linked/gitdir', gd() + '\n'); remove(path.join(work, 'linked')); }, 'check=stale-index'],
    'pruned-path-staged': [D, () => { stagedLinked(); remove(path.join(work, 'linked')); }, 'check=stale-index'],
    'stale-linked-published': [P, () => { linked(); remove(path.join(work, 'linked')); }],
    'linked-outside': [K, () => { checkout(); git('worktree', 'add', '-q', '--detach', path.join(root, 'outside'), 'HEAD'); }, 'check=worktree-confine'],
    // Ignored files are not protected work; tracked content stays protected.
    'ignored-build-output': [P, () => {
        checkout();
        for (const rel of ['bin-c1105/Antiphon.dll', 'obj/project.assets.json', 'ignored']) {
            fs.mkdirSync(path.dirname(path.join(repo, rel)), {recursive: true}); fs.writeFileSync(path.join(repo, rel), 'build output');
        }
        assert.equal(git('status', '--porcelain', '--untracked-files=all'), '');
    }],
    'ignored-tracked-modified': [D, () => {
        checkout(); fs.mkdirSync(path.join(repo, 'obj')); fs.writeFileSync(path.join(repo, 'obj/tracked'), 'A\n');
        git('add', '-f', 'obj/tracked'); git('commit', '-qm', 'tracked under obj'); git('push', '-q', 'origin', 'HEAD:master');
        fs.writeFileSync(path.join(repo, 'obj/tracked'), 'private\n');
    }, 'check=status'],
    // Product and agent state under the common directory.
    'antiphon-state': [P, () => {
        put('antiphon/landing.lock', ''); put('antiphon/verification/op/task/restoration.json', '{}');
        put('antiphon/reviews/task/review.md', 'notes'); fs.mkdirSync(gd('antiphon/children'));
    }],
    'antiphon-children': [K, () => put('antiphon/children/child.json', '{}'), 'check=antiphon-children'],
    'antiphon-linked': [K, () => put(linked() + 'antiphon/landing.lock', ''), linkedAdmin],
    'review-evidence': [P, () => put('review-evidence/4a14585d/review.md', 'evidence')],
    'review-evidence-linked': [K, () => put(linked() + 'review-evidence/review.md', 'evidence'), linkedAdmin],
    // Content-free layout markers pass; anything that can hold bytes refuses.
    'common-empty': [P, () => fs.mkdirSync(gd('common'))],
    'common-content': [K, () => put('common/private', priv() + '\n'), 'check=gitdir-common'],
    'daemon-export': [P, () => put('git-daemon-export-ok', '')],
    'editor-swap': [K, () => put('.COMMIT_EDITMSG.swp', 'unsaved message'), 'check=gitdir-editor'],
    // Repair 5 (D1): a recorded checkout that still exists is inspected against its admin
    // directory even when its .git pointer is gone or names another directory.
    'orphan-missing-modified': [D, () => { linked(); fs.writeFileSync(lp('file'), 'private\n'); remove(lp('.git')); }, 'check=orphan-status'],
    'orphan-missing-untracked': [D, () => { linked(); fs.writeFileSync(lp('new'), 'private\n'); remove(lp('.git')); }, 'check=orphan-status'],
    'orphan-elsewhere-modified': [D, () => {
        linked(); git('worktree', 'add', '-q', '--detach', path.join(work, 'other'), 'HEAD');
        fs.writeFileSync(lp('.git'), `gitdir: ${gd('worktrees/other')}\n`); fs.writeFileSync(lp('file'), 'private\n');
    }, 'check=status'],
    'orphan-missing-clean': [P, () => { linked(); remove(lp('.git')); }],
    'orphan-missing-ignored': [P, () => {
        linked();
        for (const rel of ['bin-c1105/Antiphon.dll', 'obj/project.assets.json', 'ignored']) {
            fs.mkdirSync(path.dirname(lp(rel)), {recursive: true}); fs.writeFileSync(lp(rel), 'build output');
        }
        remove(lp('.git'));
    }],
    // Repair 5 (D2): a tip that is not a commit is published only as that very object.
    'tag-annotated': [U, () => git('tag', '-a', 'private-note', '-m', 'private annotation'), 'check=tip-object'],
    'tag-annotated-packed': [U, () => { git('tag', '-a', 'private-note', '-m', 'private annotation'); git('pack-refs', '--all'); }, 'check=tip-object'],
    'tag-annotated-published': [P, () => { git('tag', '-a', 'release', '-m', 'published annotation'); git('push', '-q', 'origin', 'release'); }],
    'tag-of-tag': [U, () => { git('tag', '-a', 'inner', '-m', 'inner'); git('push', '-q', 'origin', 'inner'); git('tag', '-a', 'outer', '-m', 'outer', 'inner'); }, 'check=tip-object'],
    'tag-of-tag-published': [P, () => { git('tag', '-a', 'inner', '-m', 'inner'); git('tag', '-a', 'outer', '-m', 'outer', 'inner'); git('tag', '-d', 'inner'); git('push', '-q', 'origin', 'outer'); }],
    'tag-lightweight': [P, () => git('tag', 'light', 'HEAD~1')],
    'tag-tree': [U, () => git('tag', '-a', 'tree-note', '-m', 'tree', 'HEAD^{tree}'), 'check=tip-object'],
    'tree-ref-published': [P, () => git('update-ref', 'refs/private/tree', git('rev-parse', 'HEAD^{tree}'))],
    'tree-ref-unpublished': [U, () => git('update-ref', 'refs/private/tree', conflictTree()), 'check=tip-object'],
    'blob-ref': [U, () => git('update-ref', 'refs/private/blob', run('git', ['-C', repo, 'hash-object', '-w', '--stdin'], {input: 'private'})), 'check=tip-object'],
    // An advertised tag publishes its own object; its commit is still proven against the heads.
    'tag-published-off-branch': [U, () => { git('tag', '-a', 'off-branch', '-m', 'off branch', priv()); git('push', '-q', 'origin', 'off-branch'); }, 'check=rev-list'],
    // Repair 5 (D3): ignored output never refuses and never changes the receipt; symlinks
    // in a checkout are its content and are never followed.
    'ignored-head-equality': [P, () => {
        checkout(); const before = audit(); assert.equal(before.status, 0, before.stdout);
        fs.mkdirSync(path.join(repo, 'obj')); fs.writeFileSync(path.join(repo, 'obj/HEAD'), 'ref: refs/heads/master\n');
        assert.equal(git('status', '--porcelain', '--untracked-files=all'), '');
        const after = audit(); assert.equal(after.status, 0, after.stdout);
        assert.equal(sorted(after.stdout), sorted(before.stdout), 'an ignored HEAD file must not change the receipt');
    }],
    // A HEAD file in a Git directory's own subdirectory (a bare repository's logs/) is not an entry;
    // a Git-shaped directory that Git does not open refuses.
    'bare-reflog': [P, () => {
        const bare = bareMirror(), b = (...args) => run('git', ['-C', bare, ...args]);
        b('config', 'core.logAllRefUpdates', 'true'); b('update-ref', '-m', 'back', 'refs/heads/master', 'HEAD~1'); b('update-ref', '-m', 'forth', 'refs/heads/master', head());
        assert.ok(fs.existsSync(path.join(bare, 'logs/HEAD')) && fs.existsSync(path.join(bare, 'logs/refs')));
    }],
    'damaged-git-dir-ignored': [K, () => {
        checkout(); fs.mkdirSync(path.join(repo, 'obj/refs'), {recursive: true}); fs.writeFileSync(path.join(repo, 'obj/HEAD'), 'ref: refs/heads/master\n');
        assert.equal(git('status', '--porcelain', '--untracked-files=all'), '');
    }, 'check=git-dir-shape'],
    'ignored-symlink-outside': [P,() => { checkout(); fs.mkdirSync(path.join(repo, 'obj')); fs.symlinkSync(root, path.join(repo, 'obj/outside')); }],
    'ignored-symlink-dangling': [P, () => { checkout(); fs.mkdirSync(path.join(repo, 'obj')); fs.symlinkSync('gone', path.join(repo, 'obj/cache')); }],
    'orphan-symlink-ignored': [P, () => { linked(); fs.mkdirSync(lp('obj')); fs.symlinkSync('gone', lp('obj/cache')); remove(lp('.git')); }],
    'untracked-symlink': [D,() => { checkout(); fs.symlinkSync('gone', path.join(repo, 'link')); }, 'check=status'],
    'tracked-symlink-outside': [P, () => {
        checkout(); fs.symlinkSync(root, path.join(repo, 'outside')); git('add', 'outside'); git('commit', '-qm', 'link'); git('push', '-q', 'origin', 'HEAD:master');
    }],
    'metadata-symlink-outside': [K, () => fs.symlinkSync(root, gd('hooks/outside')), 'check=link-confine'],
    'loose-symlink-dangling': [K, () => fs.symlinkSync('gone', path.join(work, 'dangling')), 'check=link-resolve'],
    // Repair 5 re-scan: content Git never shows, or a work tree moved by configuration.
    'dot-git-content': [K, () => {
        checkout(); fs.mkdirSync(path.join(repo, 'sub/.git'), {recursive: true}); fs.writeFileSync(path.join(repo, 'sub/.git/notes'), 'private');
        assert.equal(git('status', '--porcelain', '--untracked-files=all'), '');
    }, 'check=dot-git'],
    'linked-core-worktree': [K, () => {
        linked(); const other = path.join(work, 'elsewhere'); fs.mkdirSync(other);
        fs.writeFileSync(path.join(other, 'file'), 'B\n'); fs.writeFileSync(path.join(other, '.gitignore'), 'ignored\nbin-*/\nobj/\n');
        git('config', 'extensions.worktreeConfig', 'true');
        run('git', ['--git-dir=' + gd('worktrees/linked'), 'config', '--worktree', 'core.worktree', other]);
        fs.writeFileSync(lp('new'), 'private');
        assert.equal(lg('status', '--porcelain', '--untracked-files=all'), '');
    }, 'check=core-worktree'],
    'bare-dot-git': [K, () => { git('config', 'core.bare', 'true'); fs.writeFileSync(path.join(repo, 'new'), 'private'); }, 'check=core-bare'],
    // Repair 6 (A): a checkout the runner registered under /tmp lives in the runner-tmp volume, mounted
    // read-only for the audit, and is inspected like any other; outside every mounted volume it refuses.
    'tmp-linked-clean': [P, () => tmpLinked()],
    'tmp-linked-untracked': [D, () => fs.writeFileSync(path.join(tmpLinked(), 'new'), 'private'), /^audit check=worktree-status status=0 repo=\/tmp\/c1005-master$/m],
    'tmp-linked-modified': [D, () => fs.writeFileSync(path.join(tmpLinked(), 'file'), 'private\n'), /^audit check=worktree-status status=0 repo=\/tmp\/c1005-master$/m],
    'tmp-linked-orphan-untracked': [D, () => { const c = tmpLinked(); fs.writeFileSync(path.join(c, 'new'), 'private'); remove(path.join(c, '.git')); }, 'check=orphan-status'],
    'tmp-linked-absent-clean': [P, () => remove(tmpLinked())],
    'tmp-linked-absent-staged': [D, () => {
        const c = tmpLinked(); fs.writeFileSync(path.join(c, 'new'), 'sole staged bytes'); run('git', ['-C', c, 'add', 'new']); remove(c);
    }, 'check=stale-index'],
    'tmp-unmounted': [K, () => { tmpLinked(); tmpMount = null; }, 'check=worktree-confine'],
    'tmp-mounted-outside': [K, () => { fs.mkdirSync(mntTmp); tmpMount = mntTmp; checkout(); git('worktree', 'add', '-q', '--detach', path.join(root, 'outside'), 'HEAD'); }, 'check=worktree-confine'],
    'tmp-escape': [K, () => {
        // runner-tmp/link points outside the volume: the recorded checkout resolves outside the mount.
        const c = tmpLinked(), elsewhere = path.join(root, 'elsewhere'); fs.mkdirSync(elsewhere); fs.renameSync(c, path.join(elsewhere, 'c1005-master'));
        fs.symlinkSync(elsewhere, path.join(mntTmp, 'link')); put('worktrees/c1005-master/gitdir', path.join(runnerTmp, 'link/c1005-master/.git') + '\n');
    }, 'check=worktree-confine'],
    // Repair 7 (Final Review e079b0d3 F1): Git never shows an entry named .git, and nothing scanned the tmp
    // volume for one. Inside a registered tmp checkout every .git entry and Git-shaped HEAD directory is
    // classified as under /work: only another registered checkout's own pointer passes.
    'tmp-nested-dot-git': [K, () => {
        const c = tmpLinked(); fs.mkdirSync(path.join(c, 'sub/.git'), {recursive: true}); fs.writeFileSync(path.join(c, 'sub/.git/notes'), 'sole private bytes');
        assert.equal(run('git', ['-C', c, 'status', '--porcelain', '--untracked-files=all']), '', 'Git does not show hidden .git content');
    }, /^audit check=dot-git status=0 repo=\/tmp\/c1005-master\/sub$/m],
    'tmp-nested-dot-git-file': [K, () => {
        const c = tmpLinked(); fs.mkdirSync(path.join(c, 'obj/sub'), {recursive: true}); fs.writeFileSync(path.join(c, 'obj/sub/.git'), 'sole private bytes\n');
        assert.equal(run('git', ['-C', c, 'status', '--porcelain', '--untracked-files=all']), '', 'ignored');
    }, /^audit check=dot-git status=0 repo=\/tmp\/c1005-master\/obj\/sub$/m],
    'tmp-nested-pointer-unregistered': [K, () => {
        const c = tmpLinked(); fs.mkdirSync(path.join(c, 'obj/sub'), {recursive: true}); fs.writeFileSync(path.join(c, 'obj/sub/.git'), 'gitdir: ' + gd() + '\n');
        fs.writeFileSync(path.join(c, 'obj/sub/new'), 'sole private bytes');
    }, /^audit check=dot-git status=0 repo=\/tmp\/c1005-master\/obj\/sub$/m],
    'tmp-nested-git-shaped': [K, () => {
        const c = tmpLinked(); fs.mkdirSync(path.join(c, 'obj/bare/refs'), {recursive: true}); fs.writeFileSync(path.join(c, 'obj/bare/HEAD'), 'ref: refs/heads/private\n');
        assert.equal(run('git', ['-C', c, 'status', '--porcelain', '--untracked-files=all']), '', 'ignored');
    }, /^audit check=git-dir-shape status=0 repo=\/tmp\/c1005-master\/obj\/bare$/m],
    // A symlinked .git would be read in the helper's namespace, not the runner's: refused even when it agrees.
    'tmp-dot-git-symlink': [K, () => {
        const c = tmpLinked(); fs.renameSync(path.join(c, '.git'), path.join(mntTmp, 'gitfile')); fs.symlinkSync('../gitfile', path.join(c, '.git'));
        assert.equal(fs.readFileSync(path.join(c, '.git'), 'utf8'), 'gitdir: ' + gd('worktrees/c1005-master') + '\n');
    }, /^audit check=dot-git status=0 repo=\/tmp\/c1005-master$/m],
    // Negative controls: ignored output, and another registered checkout nested in ignored output, pass.
    'tmp-linked-ignored': [P, () => { const c = tmpLinked(); fs.mkdirSync(path.join(c, 'obj')); fs.writeFileSync(path.join(c, 'obj/out'), 'build output'); fs.writeFileSync(path.join(c, 'ignored'), 'x'); }],
    'tmp-nested-registered': [P, () => {
        checkout(); git('worktree', 'add', '-q', '--detach', path.join(runnerTmp, 'c1005-master'), 'HEAD');
        git('worktree', 'add', '-q', '--detach', path.join(runnerTmp, 'c1005-master/obj/inner'), 'HEAD');
        fs.renameSync(runnerTmp, mntTmp); tmpMount = mntTmp;
    }],
    // Repair 7 (F2): the recorded path is translated to the mount before anything resolves it. The
    // helper's own /tmp is not the runner's: '..' after a symlink would pick another directory there.
    'tmp-symlink-dotdot': [K, () => {
        const c = tmpLinked(), actual = path.join(mntTmp, 'deep/checkout');
        fs.mkdirSync(path.join(mntTmp, 'deep/nested'), {recursive: true}); fs.renameSync(c, actual);
        fs.symlinkSync('deep/nested', path.join(mntTmp, 'link')); fs.writeFileSync(path.join(actual, 'new'), 'sole private bytes');
        put('worktrees/c1005-master/gitdir', runnerTmp + '/link/../checkout/.git\n');
        assert.equal(run('realpath', ['-e', mntTmp + '/link/../checkout']), actual, 'the runner path resolves to the dirty checkout');
    }, /^audit check=worktree-confine status=0 repo=repo\/\.git\/worktrees\/c1005-master$/m],
    'tmp-symlink-relative': [D, () => {
        const c = tmpLinked(); fs.renameSync(c, path.join(mntTmp, 'actual')); fs.symlinkSync('actual', c); fs.writeFileSync(path.join(mntTmp, 'actual/new'), 'private');
    }, /^audit check=worktree-status status=0 repo=\/tmp\/actual$/m],
    // An absolute link target under the runner's /tmp is the mount; in the helper it names its own /tmp.
    'tmp-symlink-absolute': [D, () => {
        const c = tmpLinked(); fs.renameSync(c, path.join(mntTmp, 'actual')); fs.symlinkSync(path.join(runnerTmp, 'actual'), path.join(mntTmp, 'link'));
        put('worktrees/c1005-master/gitdir', path.join(runnerTmp, 'link/.git') + '\n'); fs.writeFileSync(path.join(mntTmp, 'actual/new'), 'private');
    }, /^audit check=worktree-status status=0 repo=\/tmp\/actual$/m],
    // A relative target that climbs out of the mount and back in names, for the runner, a directory
    // beside its /tmp: here the helper would find the dirty checkout, the runner never had it there.
    'tmp-symlink-climb': [K, () => {
        const c = tmpLinked(); fs.renameSync(c, path.join(mntTmp, 'actual')); fs.writeFileSync(path.join(mntTmp, 'actual/new'), 'private');
        fs.symlinkSync('../' + path.basename(mntTmp) + '/actual', path.join(mntTmp, 'link')); put('worktrees/c1005-master/gitdir', path.join(runnerTmp, 'link/.git') + '\n');
        assert.equal(fs.realpathSync(path.join(mntTmp, 'link')), path.join(mntTmp, 'actual'));
    }, /^audit check=worktree-confine status=0 repo=repo\/\.git\/worktrees\/c1005-master$/m],
    // Repair 8 (Final Review 72434373 F1): command substitution drops a link target's trailing newline,
    // so the resolver walked to another, absent path and skipped the dirty checkout. A target or recorded
    // path holding a control character is unsupported: unknown, never normalized away.
    'tmp-link-target-newline': [K, () => linkTarget('actual\n', 'link/checkout'), /^audit check=worktree-confine status=0 repo=repo\/\.git\/worktrees\/c1005-master$/m],
    'tmp-link-target-newline-last': [K, () => linkTarget('actual\n', 'link'), /^audit check=worktree-confine status=0 repo=repo\/\.git\/worktrees\/c1005-master$/m],
    'tmp-link-target-cr': [K, () => linkTarget('actual\r', 'link'), /^audit check=worktree-confine status=0 repo=repo\/\.git\/worktrees\/c1005-master$/m],
    // A NUL in the recorded path: Git reads up to it, command substitution dropped it.
    'tmp-recorded-nul': [K, () => {
        const c = tmpLinked(); fs.writeFileSync(path.join(c, 'new'), 'sole private bytes');
        put('worktrees/c1005-master/gitdir', path.join(runnerTmp, 'c1005-master') + '\0x/.git\n');
        assert.equal(fs.existsSync(path.join(mntTmp, 'c1005-masterx')), false, 'the NUL-dropped path is absent');
    }, /^audit check=worktree-path status=2 repo=repo\/\.git\/worktrees\/c1005-master$/m],
    'tmp-recorded-cr': [K, () => {
        const c = tmpLinked(), actual = path.join(mntTmp, 'c1005-master\r'); fs.renameSync(c, actual); fs.writeFileSync(path.join(actual, 'new'), 'sole private bytes');
        put('worktrees/c1005-master/gitdir', path.join(runnerTmp, 'c1005-master\r/.git') + '\n');
    }, /^audit check=worktree-path status=2 repo=repo\/\.git\/worktrees\/c1005-master$/m],
    // The same two shapes for an orphaned checkout in the work volume (no .git, so no entry of its own).
    'linked-recorded-nul-orphan': [K, () => {
        linked(); remove(lp('.git')); fs.writeFileSync(lp('new'), 'sole private bytes');
        put('worktrees/linked/gitdir', path.join(work, 'linked') + '\0x/.git\n');
    }, /^audit check=worktree-path status=2 repo=repo\/\.git\/worktrees\/linked$/m],
    'linked-link-target-newline-orphan': [K, () => {
        linked(); const actual = path.join(work, 'actual\n'); fs.renameSync(path.join(work, 'linked'), actual);
        remove(path.join(actual, '.git')); fs.writeFileSync(path.join(actual, 'new'), 'sole private bytes');
        fs.symlinkSync('actual\n', path.join(work, 'link')); put('worktrees/linked/gitdir', path.join(work, 'link/.git') + '\n');
        assert.equal(fs.realpathSync(path.join(work, 'link')), actual); assert.equal(fs.existsSync(path.join(work, 'actual')), false);
    }, /^audit check=worktree-path status=3 repo=repo\/\.git\/worktrees\/linked$/m],
    // Negative controls: a clean relative link, and link and checkout names with spaces, a leading dash,
    // glob characters and a backslash, resolved exactly (dirty refuses, clean passes).
    'tmp-link-clean': [P, () => linkTarget('actual', 'link', false)],
    'tmp-space-path': [P, () => linkTarget(' -act*al\\ [x] ', ' l ink ', false)],
    'tmp-space-path-untracked': [D, () => linkTarget(' -act*al\\ [x] ', ' l ink '), /^audit check=worktree-status status=0 repo=\/tmp\/ -act\*al\\ \[x\] $/m],
    // Repair 6 (B): publication against origin's real heads, fetched blobless into a scratch repository.
    'origin-stale-master': [P, () => {
        staleMaster(); const before = snapshot(), result = audit(); assert.equal(result.status, 0, result.stdout);
        assert.equal(snapshot(), before, 'the audit never writes the audited volume');
    }],
    'origin-stale-master-fetch-failed': [U, () => { staleMaster(); noFetch(); },
        /^audit check=rev-list status=0 repo=repo proof=present commits=1 tips=1 gone-tracking=0 unadvertised-local=0$/m],
    'origin-stale-master-fetch-timeout': [U, () => { staleMaster(); fetchTimeout(); }, /^audit check=rev-list status=0 repo=repo proof=present /m],
    'origin-stale-master-readonly': [P, () => { staleMaster(); readOnly = true; }],
    'origin-fetched-unpublished': [U, () => { checkout(); privateCommit(); },
        /^audit check=rev-list status=0 repo=repo proof=fetched commits=1 tips=1 gone-tracking=0 unadvertised-local=0$/m],
    // Replay 3b (policy pending): a tracking ref for a branch origin deleted still refuses; the receipt counts it.
    'origin-gone-counts': [U, () => { trackingOnly(); git('branch', 'kept-local', priv()); },
        /^audit check=rev-list status=0 repo=repo proof=fetched commits=2 tips=2 gone-tracking=1 unadvertised-local=1 recovery=publish-the-original-commit-to-an-origin-archive-branch-then-preview-again$/m],
    // Repair 7: the proof fetches share one allowance. Spent, no fetch starts and the present heads decide.
    'origin-fetch-allowance-spent': [U, () => { staleMaster(); allowance(0); }, /^audit check=rev-list status=0 repo=repo proof=present /m,
        () => assert.equal(starts('+refs/heads/*:refs/c1008/origin/*'), 0, 'no fetch once the allowance is spent')],
    // Three stale common directories; each fetch is charged 301 s (a fetch at its 300 s cap plus the kill
    // grace). The 600 s allowance pays for two; the third compares its present heads and refuses.
    'origin-fetch-allowance-shared': [U, () => {
        seedClone(path.join(work, 'repo2')); seedClone(path.join(work, 'repo3')); staleMaster(); allowance(600000, 301);
    }, /^audit check=rev-list status=0 repo=repo[23]? proof=present /m,
        () => assert.equal(starts('+refs/heads/*:refs/c1008/origin/*'), 2, 'the allowance pays for two fetches')],
// HIDDEN-LOCATIONS-END
    // CARD-1335. Not a hidden object location: C1335_Mirror_owner_stamp_in_linked_admin runs these.
    'mirror-owner': [P, () => mirrorStamp()],
    'mirror-owner-bound': [P, () => mirrorStamp('x'.repeat(4096))],
    'mirror-owner-oversize': [K, () => mirrorStamp('x'.repeat(4097)), linkedAdmin],
    'mirror-owner-unknown': [K, () => { mirrorStamp(); put('worktrees/linked/antiphon-mirror-owner.json.tmp', ''); }, linkedAdmin],
    'mirror-owner-symlink': [K, () => { linked(); fs.symlinkSync('HEAD', gd('worktrees/linked/antiphon-mirror-owner.json')); }, linkedAdmin],
    'mirror-owner-directory': [K, () => { linked(); fs.mkdirSync(gd('worktrees/linked/antiphon-mirror-owner.json')); }, linkedAdmin],
    'mirror-owner-hardlink': [K, () => { mirrorStamp(); fs.linkSync(gd('worktrees/linked/antiphon-mirror-owner.json'), path.join(work, 'stamp-alias')); }, linkedAdmin],
    'mirror-owner-other-uid': [K, () => { mirrorStamp(); otherAuditUid(); }, linkedAdmin],
    'mirror-owner-common': [K, () => put('antiphon-mirror-owner.json', '{}'), commonAdmin],
    // CARD-2759. The checkpoint build lock is idle only as a regular empty file
    // that nobody holds. The accepting case mounts the volume read-only, as retire-temp does.
    'build-output-lock': [P, () => { linked(); put('worktrees/linked/antiphon-build-output.lock', ''); readOnly = true; }],
    'build-output-lock-common': [P, () => put('antiphon-build-output.lock', '')],
    'build-output-lock-link': [K, () => { linked(); fs.symlinkSync('HEAD', gd('worktrees/linked/antiphon-build-output.lock')); }, 'check=lock-antiphon-build-output.lock'],
    'build-output-lock-bytes': [K, () => { linked(); put('worktrees/linked/antiphon-build-output.lock', 'x'); }, 'check=lock-antiphon-build-output.lock'],
    'build-output-lock-held': [K, () => { releaseCheckpointLock = holdCheckpointLock(linked() + 'antiphon-build-output.lock'); }, 'check=lock-antiphon-build-output.lock', () => releaseCheckpointLock()],
    'build-output-lock-other': [K, () => { linked(); put('worktrees/linked/index.lock', ''); }, 'check=lock-index.lock'],
    // CARD-1594. Outside the hidden-location table: not an object store. The pass
    // tree is agent files. Each refusal starts from that tree and adds one defect.
    'antiphon-evidence': [P, evidenceTree],
    'antiphon-evidence-symlink': [K, () => { evidenceTree(); fs.symlinkSync('build.log', gd('antiphon-evidence/task-x/linked.log')); }, evidenceEntry('antiphon-evidence/task-x/linked.log')],
    'antiphon-evidence-symlink-root': [K, () => { evidenceTree(); fs.renameSync(gd('antiphon-evidence'), path.join(work, 'evidence-real')); fs.symlinkSync(path.join(work, 'evidence-real'), gd('antiphon-evidence')); }, evidenceEntry('antiphon-evidence')],
    'antiphon-evidence-git': [K, () => { evidenceTree(); put('antiphon-evidence/task-x/nested/.git/HEAD', 'ref: refs/heads/master\n'); }, evidenceEntry('antiphon-evidence/task-x/nested/.git')],
    'antiphon-evidence-refs': [K, () => { evidenceTree(); put('antiphon-evidence/task-x/refs/heads/master', head() + '\n'); }, evidenceEntry('antiphon-evidence/task-x/refs')],
    'antiphon-evidence-objects': [K, () => { evidenceTree(); put('antiphon-evidence/task-x/objects/pack/pack-x', 'pack'); }, evidenceEntry('antiphon-evidence/task-x/objects')],
    'antiphon-evidence-head': [K, () => { evidenceTree(); put('antiphon-evidence/task-x/HEAD', 'ref: refs/heads/master\n'); }, evidenceEntry('antiphon-evidence/task-x/HEAD')],
    'antiphon-evidence-packed-refs': [K, () => { evidenceTree(); put('antiphon-evidence/task-x/packed-refs', '# pack-refs with: peeled fully-peeled sorted\n'); }, evidenceEntry('antiphon-evidence/task-x/packed-refs')],
    'antiphon-evidence-odd': [K, () => { evidenceTree(); run('mkfifo', [gd('antiphon-evidence/task-x/pipe')]); }, evidenceEntry('antiphon-evidence/task-x/pipe')],
    'antiphon-evidence-unreadable': [K, () => { evidenceTree(); const secret = gd('antiphon-evidence/task-x/secret.log'); fs.writeFileSync(secret, 'x'); fs.chmodSync(secret, 0); }, evidenceEntry('antiphon-evidence/task-x/REDACTED')],
    'antiphon-evidence-hardlink': [K, () => { evidenceTree(); const outside = path.join(work, 'outside-evidence'); fs.writeFileSync(outside, 'outside\n'); fs.linkSync(outside, gd('antiphon-evidence/task-x/alias.log')); }, evidenceEntry('antiphon-evidence/task-x/alias.log')],
    'antiphon-evidence-dot': [P, () => { evidenceTree(); put('antiphon-evidence/task-x/.antiphon/x.md', 'notes\n'); }],
    'antiphon-evidence-linked': [K, () => put(linked() + 'antiphon-evidence/task-x/build.log', 'log'), linkedAdmin],
    // review-evidence/ is walked like antiphon-evidence/. Plain reports pass,
    // including ordinary dot-names. A repository or a non-plain entry refuses
    // gitdir-entry and names that entry. antiphon/ is not walked.
    'review-evidence-reports': [P, reviewReports],
    'review-evidence-repo': [K, () => {
        reviewReports();
        const nested = gd('review-evidence/x/repo');
        fs.mkdirSync(nested, {recursive: true});
        run('git', ['init', '-q', '-b', 'master', nested]);
        run('git', ['-C', nested, 'config', 'user.name', 'Fixture']);
        run('git', ['-C', nested, 'config', 'user.email', 'fixture@example.invalid']);
        fs.writeFileSync(path.join(nested, 'notes.md'), 'unpublished\n');
        run('git', ['-C', nested, 'add', 'notes.md']);
        run('git', ['-C', nested, 'commit', '-qm', 'unpublished']);
        const oid = run('git', ['-C', nested, 'rev-parse', 'HEAD']);
        assert.equal(cp.spawnSync('git', ['-C', repo, 'cat-file', '-e', oid], {env: {...env, GIT_NO_LAZY_FETCH: '1'}}).status, 1, 'the hidden commit is not in the audited repository');
    }, evidenceEntry('review-evidence/x/repo/.git')],
    'review-evidence-bare': [K, () => {
        reviewReports();
        const bare = gd('review-evidence/x/bare.git');
        run('git', ['init', '-q', '--bare', '--initial-branch=master', bare]);
        const tree = run('git', ['-C', bare, 'mktree'], {input: ''});
        const oid = run('git', ['-C', bare, '-c', 'user.name=Fixture', '-c', 'user.email=fixture@example.invalid', 'commit-tree', tree, '-m', 'unpublished']);
        run('git', ['-C', bare, 'update-ref', 'refs/heads/master', oid]);
        assert.equal(cp.spawnSync('git', ['-C', repo, 'cat-file', '-e', oid], {env: {...env, GIT_NO_LAZY_FETCH: '1'}}).status, 1, 'the bare commit is not in the audited repository');
    }, evidenceEntry('review-evidence/x/bare.git/HEAD')],
    'review-evidence-gitfile': [K, () => { reviewReports(); put('review-evidence/x/repo/.git', 'gitdir: /work/repo/.git\n'); }, evidenceEntry('review-evidence/x/repo/.git')],
    'review-evidence-deep': [K, () => {
        reviewReports();
        const nested = gd('review-evidence/d01/d02/d03/d04/d05/d06/d07/d08/d09/d10/d11');
        fs.mkdirSync(nested, {recursive: true});
        run('git', ['init', '-q', '-b', 'master', nested]);
    }, evidenceEntry('review-evidence/d01/d02/d03/d04/d05/d06/d07/d08/d09/d10/d11/.git')],
    'review-evidence-reftable': [K, () => { reviewReports(); put('review-evidence/x/reftable/tables.list', ''); }, evidenceEntry('review-evidence/x/reftable')],
    'review-evidence-commondir': [K, () => { reviewReports(); put('review-evidence/x/commondir', '../\n'); }, evidenceEntry('review-evidence/x/commondir')],
    'review-evidence-newline': [K, () => { reviewReports(); put('review-evidence/x/has\nnewline.md', 'x'); }, evidenceEntry('?')],
    'review-evidence-symlink': [K, () => { reviewReports(); fs.symlinkSync('review.md', gd('review-evidence/4a14585d/linked.md')); }, evidenceEntry('review-evidence/4a14585d/linked.md')],
    'review-evidence-head': [K, () => { reviewReports(); put('review-evidence/x/HEAD', 'ref: refs/heads/master\n'); }, evidenceEntry('review-evidence/x/HEAD')],
    'review-evidence-refs': [K, () => { reviewReports(); put('review-evidence/x/refs/heads/master', head() + '\n'); }, evidenceEntry('review-evidence/x/refs')],
    'review-evidence-objects': [K, () => { reviewReports(); put('review-evidence/x/objects/pack/pack-x', 'pack'); }, evidenceEntry('review-evidence/x/objects')],
    'review-evidence-packed-refs': [K, () => { reviewReports(); put('review-evidence/x/packed-refs', '# pack-refs with: peeled fully-peeled sorted\n'); }, evidenceEntry('review-evidence/x/packed-refs')],
    'review-evidence-odd': [K, () => { reviewReports(); fs.mkdirSync(gd('review-evidence/x'), {recursive: true}); run('mkfifo', [gd('review-evidence/x/pipe')]); }, evidenceEntry('review-evidence/x/pipe')],
    'review-evidence-unreadable': [K, () => { reviewReports(); const secret = gd('review-evidence/x/secret.md'); fs.mkdirSync(path.dirname(secret), {recursive: true}); fs.writeFileSync(secret, 'x'); fs.chmodSync(secret, 0); }, evidenceEntry('review-evidence/x/REDACTED')],
    'review-evidence-hardlink': [K, () => { reviewReports(); const outside = path.join(work, 'outside-review'); fs.writeFileSync(outside, 'outside\n'); fs.mkdirSync(gd('review-evidence/x'), {recursive: true}); fs.linkSync(outside, gd('review-evidence/x/alias.md')); }, evidenceEntry('review-evidence/x/alias.md')],
    'review-evidence-dot': [P, () => { reviewReports(); put('review-evidence/x/.gitignore', 'ignored\n'); }],
    'review-evidence-config': [P, () => { reviewReports(); put('review-evidence/x/config', 'plain\n'); }],
    'review-evidence-index': [P, () => { reviewReports(); put('review-evidence/x/index', 'plain\n'); }],
    'review-evidence-hooks': [P, () => { reviewReports(); put('review-evidence/x/hooks/post-commit', '#!/bin/sh\n'); }],
    'review-evidence-info': [P, () => { reviewReports(); put('review-evidence/x/info/readme.md', 'notes\n'); }],
    'review-evidence-description': [P, () => { reviewReports(); put('review-evidence/x/description', 'notes\n'); }],
    'review-evidence-modules': [P, () => { reviewReports(); put('review-evidence/x/modules/a.md', 'notes\n'); }],
    'review-evidence-lock': [P, () => { reviewReports(); put('review-evidence/x/yarn.lock', 'lock\n'); }],
    'review-evidence-antiphon': [P, () => { reviewReports(); put('review-evidence/x/.antiphon/x.md', 'notes\n'); }],
    'review-evidence-backup': [P, () => { reviewReports(); put('review-evidence/x/report.md~', 'backup\n'); }],
    'antiphon-symlink': [P, () => { put('antiphon/landing.lock', ''); fs.symlinkSync('landing.lock', gd('antiphon/linked.lock')); }],
};
try {
    if (mode === 'closure') {
        resumeExtraction(resumeCallerSlice());
        console.log('PASS closure');
        process.exitCode = 0;
    } else {
    setup(); helper();
    let expected = 'RecycleUnpublishedWork', expectedCheck, after = () => {};
    switch (mode) {
        case 'seed': expected = ''; break;
        case 'fetch-only': git('fetch', 'origin'); expected = ''; break;
        case 'empty-used': checkout(); eraseIndexAndFiles(); expected = ''; break;
        case 'seed-empty-ignored': {
            git('commit', '--allow-empty', '-qm', 'empty tree'); git('push', '-q', 'origin', 'master');
            remove(path.join(repo, '.git/index'));
            fs.appendFileSync(path.join(repo, '.git/info/exclude'), '\nignored\n');
            fs.writeFileSync(path.join(repo, 'ignored'), 'private'); expected = 'RecycleWorktreeDirty'; break;
        }
        case 'stash': checkout(); fs.writeFileSync(path.join(repo, 'file'), 'private'); git('stash', 'push', '-qm', 'private'); break;
        case 'reflog': checkout(); privateCommit(); git('reset', '--hard', 'HEAD~1'); break;
        case 'reflog-symlink': {
            checkout(); privateCommit(); git('reset', '--hard', 'HEAD~1');
            const log = path.join(repo, '.git/logs/HEAD');
            fs.renameSync(log, log + '.saved'); fs.symlinkSync('HEAD.saved', log);
            expected = 'RecycleGitAuditUnknown'; break;
        }
        case 'reflog-old': checkout(); privateCommit(); git('reset', '--hard', 'HEAD~1'); {
            // Retain only the final reset entry: its old side is the sole private root.
            for (const file of ['HEAD','refs/heads/master']) {
                const p = path.join(repo, '.git/logs', file), lines = fs.readFileSync(p,'utf8').trim().split('\n');
                fs.writeFileSync(p, lines.at(-1) + '\n');
            }
            break;
        }
        case 'recovery': case 'secondary': case 'worktree-ref': {
            checkout(); const oid = privateCommit();
            git('update-ref', mode === 'recovery' ? 'refs/antiphon/recovery' : mode === 'secondary' ? 'refs/remotes/other/private' : 'refs/worktree/recovery', oid);
            git('reset', '--hard', 'HEAD~1'); expireLogs(); break;
        }
        case 'linked-head': case 'linked-private': {
            checkout(); const linked = path.join(work, 'linked'); git('worktree', 'add', '-q', '--detach', linked, 'HEAD');
            const g = (...args) => run('git', ['-C', linked, ...args]);
            g('commit', '--allow-empty', '-qm', 'private');
            if (mode === 'linked-private') {g('update-ref', 'refs/worktree/recovery', g('rev-parse', 'HEAD')); g('reset', '--hard', 'HEAD~1');}
            expireLogs(); break;
        }
        case 'bare-head': {
            const oid = run('git', ['-C', repo, 'commit-tree', 'HEAD^{tree}', '-p', 'HEAD', '-m', 'private']);
            const bare = path.join(work, 'bare.git'); run('git', ['clone', '-q', '--mirror', repo, bare]);
            run('git', ['-C', bare, 'remote', 'set-url', 'origin', origin]);
            run('git', ['-C', bare, 'update-ref', '--no-deref', 'HEAD', oid]); break;
        }
        case 'seed-untracked': case 'seed-tracked': case 'seed-ignored': {
            const name = mode === 'seed-tracked' ? 'file' : mode === 'seed-ignored' ? 'ignored' : 'new';
            if (mode === 'seed-ignored') fs.appendFileSync(path.join(repo, '.git/info/exclude'), '\nignored\n');
            fs.writeFileSync(path.join(repo, name), 'private'); expected = 'RecycleWorktreeDirty'; break;
        }
        case 'seed-stash': checkout(); fs.writeFileSync(path.join(repo, 'file'), 'private'); git('stash', 'push', '-qm', 'private'); eraseIndexAndFiles(); expected = 'RecycleWorktreeDirty'; break;
        case 'staged': case 'modified': case 'assume': case 'skip': case 'intent': case 'sparse': case 'racy': {
            checkout();
            if (mode === 'assume') git('update-index', '--assume-unchanged', 'file');
            if (mode === 'skip') git('update-index', '--skip-worktree', 'file');
            if (mode === 'sparse') {git('sparse-checkout', 'init', '--cone'); git('sparse-checkout', 'set', 'absent'); git('update-index', '--skip-worktree', 'file');}
            const p = path.join(repo, 'file');
            fs.writeFileSync(p, 'X\n');
            if (mode === 'racy') {
                // Model an unchanged stat tuple after a same-size write, independently
                // of filesystem timestamp granularity. Preserve the original blob OID.
                const indexPath = path.join(repo, '.git/index'), bytes = fs.readFileSync(indexPath), stat = fs.statSync(p, {bigint:true});
                assert.equal(bytes.readUInt32BE(4), 2, 'fixture requires index v2');
                let offset = 12, found = false;
                for (let i = 0; i < bytes.readUInt32BE(8); i++) {
                    const end = bytes.indexOf(0, offset + 62), name = bytes.toString('utf8', offset + 62, end);
                    if (name === 'file') {
                        for (const [at, value] of [[0,stat.ctimeNs/1000000000n],[4,stat.ctimeNs%1000000000n],[8,stat.mtimeNs/1000000000n],[12,stat.mtimeNs%1000000000n]]) bytes.writeUInt32BE(Number(value & 0xffffffffn), offset + at);
                        found = true;
                    }
                    offset += Math.ceil((end - offset + 1) / 8) * 8;
                }
                assert.ok(found); require('crypto').createHash('sha1').update(bytes.subarray(0,-20)).digest().copy(bytes,bytes.length-20);
                fs.writeFileSync(indexPath,bytes); const future = new Date(Date.now()+2000); fs.utimesSync(indexPath,future,future);
                assert.equal(git('status','--porcelain'), '', 'fixture must defeat ordinary status');
            }
            if (mode === 'staged') git('add', 'file');
            if (mode === 'intent') {fs.writeFileSync(path.join(repo, 'new'), 'private'); git('add', '-N', 'new');}
            expected = 'RecycleWorktreeDirty'; break;
        }
        case 'missing-commit': objectLoss('HEAD~1'); expected = 'RecycleGitAuditUnknown'; break;
        case 'missing-ancestor-graph': {
            // A commit-graph still describes HEAD~1 after its object is gone.
            git('commit-graph', 'write', '--reachable'); assert.ok(fs.existsSync(gd('objects/info/commit-graph')));
            objectLoss('HEAD~1'); expected = K; expectedCheck = 'check=rev-list-objects'; break;
        }
        case 'audit-timeout': {
            // The overall budget, shortened: an audit that cannot finish refuses, never passes.
            const budget = 'timeout --kill-after=10s "${audit_cap}s" bash -c';
            helper(text => { assert.equal(text.split(budget).length, 2); return text.replace(budget, 'timeout --kill-after=10s 0.01s bash -c'); });
            expected = K; expectedCheck = 'check=audit-timeout'; break;
        }
        case 'volume-scale': {
            const count = 250, files = 300, budget = 240;
            volumeScale(count, files);
            const started = process.hrtime.bigint(), result = audit(2 * budget * 1000);
            const seconds = Number(process.hrtime.bigint() - started) / 1e9;
            assert.equal(result.status, 0, `${result.stdout}\n${result.stderr}`);
            assert.match(result.stdout, new RegExp(`repositories=${count + 1} partial=${count + 1}`));
            // One pass per common directory; one content check per worktree path.
            assert.equal(starts('ls-remote'), 1, 'origin is read once for the shared common directory');
            assert.equal(starts('+refs/heads/*:refs/c1008/origin/*'), 1, 'origin heads are fetched once for the shared common directory');
            assert.equal(starts('status'), count + 1, 'status runs once per worktree path');
            assert.equal(starts('--stdin-paths'), count, 'one batched hash per indexed worktree');
            assert.ok(seconds < budget, `whole-volume audit took ${seconds}s, budget ${budget}s`);
            console.log(`PASS volume-scale worktrees=${count} files=${files} seconds=${seconds.toFixed(1)}`);
            expected = null; break;
        }
        case 'missing-tree': objectLoss('HEAD~1^{tree}'); expected = 'RecycleGitAuditUnknown'; break;
        case 'missing-head-tree': objectLoss('HEAD^{tree}'); expected = 'RecycleGitAuditUnknown'; break;
        case 'resume': {
            const proof = audit(); assert.equal(proof.status, 0, proof.stdout);
            const initial = {image:'sha256:'+'a'.repeat(64), volumes:{antiphon_runner_work:{}}, phase:'preflight', audit:proof.stdout.trim().split('\n').sort().join('\n')};
            const journal = path.join(root,'journal.json'); fs.writeFileSync(journal, JSON.stringify(initial));
            const slice = resumeCallerSlice();
            // CARD-1609: c1008_audit_checked tells main from temp by the c590-remote.sh global TEMP_PROJECT.
            // Only main may reuse a saved audit, so the wrapper names temp as a different project.
            const wrapper = `set -euo pipefail\nC1008_PROJECT=antiphon-runner\nTEMP_PROJECT=antiphon-runner-temp\nC1008_RESUME=1\nC1008_RECORD="$(cat "$C1105_JOURNAL")"\nc1008_volume() { echo '{}'; }\nc1008_save() { printf '%s' "$C1008_RECORD" > "$C1105_JOURNAL"; }\nc1008_refuse() { echo "$1"; exit 2; }\nc1008_git_program() { cat "$C1105_HELPER"; }\ndocker() { case "$1 $2" in 'image inspect') echo sha256:${'a'.repeat(64)} ;; 'create --user') echo ${'b'.repeat(64)} ;; 'start -a') bash "$C1105_HELPER" ;; 'rm --') return 0 ;; *) return 2 ;; esac; }\n`;
            const script = path.join(root,'resume.sh'); fs.writeFileSync(script, wrapper + resumeExtraction(slice) + '\n' + slice);
            const opts = {env:{...env, C1105_WORK:work, C1105_HELPER:path.join(root,'helper.sh'), C1105_RUNNER_TMP:runnerTmp, C1105_JOURNAL:journal}, encoding:'utf8'};
            git('remote','set-url','origin',path.join(root,'absent'));
            const failed = cp.spawnSync('bash',[script],opts); assert.equal(failed.status,2,failed.stdout); assert.match(failed.stdout,/RecycleGitAuditUnknown/);
            const saved = JSON.parse(fs.readFileSync(journal)); assert.equal(saved.audit,initial.audit,'failure must preserve publication proof'); assert.match(saved.auditFailure,/check=ls-remote status=128/);
            git('remote','set-url','origin','file://'+origin);
            run('bash',[script],opts); console.log('PASS resume'); process.exitCode = 0; break;
        }
        case 'long-lived': longLived(); expected = ''; break;
        default: {
            if (!Object.hasOwn(hidden, mode)) throw Error('Unknown mode ' + mode);
            const [want, hide, check, then] = hidden[mode]; hide(); expected = want; expectedCheck = check; after = then ?? after; break;
        }
    }
    if (mode !== 'resume' && expected !== null) {
        const result = audit();
        assert.equal(result.status, expected ? 2 : 0, `${mode}: ${result.stdout}\n${result.stderr}`);
        if (expectedCheck instanceof RegExp) assert.match(result.stdout, expectedCheck, `${mode}: ${result.stdout}`);
        else if (expectedCheck) assert.ok(result.stdout.includes(expectedCheck + ' '), `${mode}: ${result.stdout}`);
        if (expected) assert.ok(result.stdout.includes(expected), `${mode}: ${result.stdout}`);
        else assert.match(result.stdout, /repositories=\d+ partial=\d+/);
        after();
        console.log('PASS ' + mode);
    }
    }
} finally { if (fs.existsSync(root)) { assert.ok(root.startsWith('/tmp/c1105-audit-')); fs.rmSync(root,{recursive:true}); } }
