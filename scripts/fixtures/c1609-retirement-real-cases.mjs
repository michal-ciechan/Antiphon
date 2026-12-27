import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import cp from 'node:child_process';
import crypto from 'node:crypto';
import assert from 'node:assert/strict';
import {fileURLToPath} from 'node:url';
import {boundedChild, ownedDaemon} from './c994-real-custody.mjs';

const repo = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
const cli = '/usr/local/bin/docker';
const label = 'io.antiphon.c1609-real';
// Production apply is ssh user mc. mc writes the proof and is not uid 1654,
// and the Docker data root is 0710 root:root. The applier is a distinct
// non-root uid in the docker socket group so the fixture sudo shim can
// nsenter, and it does not own the volume data.
const volumeOwnerUid = 1654;
const applyUid = 1916;
const applyGid = 1916;
const applyGroups = '1656';
const q = value => "'" + String(value).replaceAll("'", "'\\''") + "'";
const hash = bytes => crypto.createHash('sha256').update(bytes).digest('hex');
const argv = process.argv.slice(2);
const rootArg = () => argv[argv.indexOf('--root') + 1];
let scope;
let caseFolder = null;
function call(file, args, allowFailure = false, timeout = 90000, env = undefined) {
  const started = performance.now();
  const r = cp.spawnSync(file, args, {encoding:'utf8', timeout, maxBuffer:8 * 1024 * 1024, env});
  if (scope) fs.appendFileSync(scope.root + '/commands.jsonl', JSON.stringify({
    file, args:args.map((a,i) => i && args[i-1] === '-c' ? {bytes:Buffer.byteLength(a),sha256:hash(a)} : a),
    exit:r.status, milliseconds:performance.now()-started, stdoutBytes:Buffer.byteLength(r.stdout || ''),
    stderrBytes:Buffer.byteLength(r.stderr || ''), phase:scope.phase || 'case'
  }) + '\n');
  if (!allowFailure && (r.error || r.status !== 0)) throw Error('FixtureCLI ' + file + ' exit=' + r.status + ' ' + (r.stderr || r.error?.message || ''));
  return {code:r.status, stdout:r.stdout || '', stderr:r.stderr || ''};
}
const d = (...args) => call(cli, args).stdout.trim();
const json = (...args) => JSON.parse(d(...args));
function save() { fs.writeFileSync(scope.root + '/ownership.json', JSON.stringify(scope), {mode:0o644}); }
function load(root) {
  const world=argv[0]==='--docker-shim';
  assert.match(root || '', world ? /^\/tmp\/c1609-real-[A-Za-z0-9]+\/w[0-9a-f]{8}$/ : /^\/tmp\/c1609-real-[A-Za-z0-9]+$/);
  assert.equal(fs.realpathSync(root), root);
  const info = fs.lstatSync(root + '/ownership.json');
  assert(info.isFile() && !info.isSymbolicLink() && info.nlink === 1);
  const value = JSON.parse(fs.readFileSync(root + '/ownership.json'));
  assert.equal(value.schema, 1); assert.equal(value.root, root);
  const parent=value.prefix.slice(0,23);
  assert.match(parent,/^c1609rd[0-9a-f]{16}$/);
  assert.equal(value.prefix,world?parent+path.basename(root):parent);
  assert.match(value.source, /^[0-9a-f]{40}$/);
  assert.equal(value.hostRoot, '/tmp/' + parent + '-host');
  assert.equal(value.image,parent+':audit');
  scope = value;
  const identity=d('info','--format','{{.Name}}\t{{.ID}}').split('\t');
  assert.equal(identity.length,2);
  ownedDaemon(identity[0], os.hostname(), fs.existsSync('/.dockerenv'));
  assert.equal(identity[1], value.daemon);
}
function known(name) {
  assert(name.startsWith(scope.prefix) && !name.includes('antiphon-runner') && /^[a-zA-Z0-9_.:-]+$/.test(name), 'ProductionNameRefused');
  return name;
}
function rootRun(text, allowFailure = false) {
  return call(cli, ['exec',scope.helper,'nsenter','-t','1','-m','-u','-r','-w','--','bash','-ceu',text],allowFailure);
}
const hostTreeRe = /^\/tmp\/c1609rd[0-9a-f]{16}-host(\/[A-Za-z0-9._-]+)*$/;
function removeHostTree(target) {
  // Parallel cases share scope.hostRoot. A stopped case deletes only its own folder.
  if (caseFolder && target === scope.hostRoot) target = caseFolder;
  assert.match(target, hostTreeRe, 'HostTreeRefused');
  assert.equal(path.resolve(target), target, 'HostTreeRefused');
  rootRun(
    't=' + q(target) + '; ' +
    '[[ "$t" =~ ^/tmp/c1609rd[0-9a-f]{16}-host(/[A-Za-z0-9._-]+)*$ ]] || exit 2; ' +
    'if [ ! -e "$t" ]; then exit 0; fi; ' +
    '[ -d "$t" ] && [ ! -L "$t" ] || exit 2; ' +
    'resolved=$(readlink -e -- "$t") || exit 2; ' +
    '[[ "$resolved" =~ ^/tmp/c1609rd[0-9a-f]{16}-host(/[A-Za-z0-9._-]+)*$ ]] || exit 2; ' +
    'rm -rf -- "$t"');
}
function hostOwnerGone(dir) {
  let pid;
  try { pid = fs.readFileSync(dir + '/owner.pid', 'utf8').trim(); }
  catch { return undefined; }
  if (!/^[1-9][0-9]*$/.test(pid)) return undefined;
  try { fs.accessSync('/proc/' + pid); }
  catch { return pid; }
  try {
    const cmd = fs.readFileSync('/proc/' + pid + '/cmdline');
    if (!cmd.includes('c1609-retirement-real-cases.mjs')) return pid;
    return null;
  } catch { return null; }
}
function reapStaleHostTrees() {
  let names;
  try { names = fs.readdirSync('/tmp'); }
  catch { return; }
  for (const name of names) {
    if (!/^c1609rd[0-9a-f]{16}-host$/.test(name)) continue;
    const dir = '/tmp/' + name;
    if (dir === scope.hostRoot) continue;
    const gone = hostOwnerGone(dir);
    if (gone === null) continue;
    if (gone === undefined) {
      const prefix = name.slice(0, -'-host'.length);
      if (call(cli, ['ps', '-aq', '--filter', 'name=' + prefix + '-metadata'], true).stdout.trim()) continue;
    }
    removeHostTree(dir);
    call(cli, ['rm', '-f', name.slice(0, -'-host'.length) + '-metadata'], true);
  }
}
function rootRead(file) {
  assert(file.startsWith(scope.hostRoot + '/'));
  return rootRun('cat -- ' + q(file)).stdout;
}
function ownedVolume(name) {
  const v = json('volume','inspect', known(name))[0];
  assert.equal(v.Labels?.[label], scope.prefix);
  return v;
}
function createVolume(name, project, role) {
  known(name);
  d('volume','create','--label',label+'='+scope.prefix,'--label','com.docker.compose.project='+project,
    '--label','com.docker.compose.volume='+role,name);
}
function removeContainer(id) {
  const facts = json('inspect', id)[0];
  assert.equal(facts.Config.Labels?.[label], scope.prefix);
  d('rm','-f','--',id);
}
function ownedVolumes(names) {
  const facts=json('volume','inspect',...names.map(known));
  assert.equal(facts.length,names.length);
  for(const v of facts)assert.equal(v.Labels?.[label],scope.prefix);
  return Object.fromEntries(facts.map(v=>[v.Name,v]));
}
function cleanupObjects(names, ids) {
  const mark=['--filter','label='+label+'='+scope.prefix];
  const attached=new Set(d('ps','-aq','--no-trunc',...mark).split('\n'));
  const remove=ids.filter(id=>attached.has(id));
  if(remove.length)d('rm','-f','--',...remove);
  const present=new Set(d('volume','ls','-q',...mark).split('\n'));
  const volumes=names.filter(n=>present.has(n)).map(known);
  if(volumes.length)d('volume','rm','--',...volumes);
  const after=new Set(d('volume','ls','-q').split('\n'));
  for(const name of names)assert(!after.has(name),'FixtureVolumeResidue');
}
// CARD-2788: cancelling during create can leave a Created helper that was
// never running. Wait for Docker's start acknowledgement, withhold the CID,
// then block in docker wait. The production audit timeout is the only deadline.
function writeDockerShim() {
  const mark = label + '=' + scope.prefix;
  const lines = [
    '#!/bin/bash',
    'set -u',
    'ROOT=' + q(scope.root),
    'MJS=' + q(fileURLToPath(import.meta.url)),
    'PREFIX=' + q(scope.prefix),
    'MARK=' + q(mark),
    'REAL=/usr/local/bin/docker',
    'JQ=/usr/local/bin/jq',
    'if [ "${1:-}" = volume ] && [ "${2:-}" = rm ]; then',
    '  exec /usr/local/bin/node "$MJS" --docker-shim --root "$ROOT" -- "$@"',
    'fi',
    'args=("$@")',
    'if [ "${args[0]:-}" = kill ] || [ "${args[0]:-}" = rm ]; then',
    '  "$JQ" -nc \'{args:$ARGS.positional}\' --args "$@" >> "$ROOT/docker-calls.jsonl" || exit 2',
    'fi',
    'if [ "${args[0]:-}" = ps ]; then args+=(--filter "label=$MARK"); fi',
    'if [ "${args[0]:-}" = run ]; then args=(run --label "$MARK" "${args[@]:1}"); fi',
    'if [ "${args[0]:-}" = run ] && [ "${C1609_NATIVE_HIDE_CID:-}" = 1 ]; then',
    '  found=0',
    '  for i in "${!args[@]}"; do',
    '    if [ "${args[$i]}" = --cidfile ]; then args[$((i+1))]="${args[$((i+1))]}.native-withheld"; found=1; break; fi',
    '  done',
    '  [ "$found" = 1 ] || exit 2',
    '  id=$("$REAL" run --detach "${args[@]:1}") || exit 2',
    '  [[ "$id" =~ ^[0-9a-f]{64}$ ]] || exit 2',
    '  "$JQ" -nc --arg id "$id" \'{args:["native-cid-cut"],withheldCid:true,started:$id}\' >> "$ROOT/docker-calls.jsonl" || exit 2',
    '  exec "$REAL" wait "$id"',
    'fi',
    'cid=""',
    'if [ "${args[0]:-}" = run ]; then',
    '  for i in "${!args[@]}"; do',
    '    if [ "${args[$i]}" = --cidfile ]; then cid="${args[$((i+1))]}"; break; fi',
    '  done',
    'fi',
    'if [ -n "$cid" ]; then',
    '  (',
    '    for _n in $(seq 1 200); do',
    '      if [ -f "$cid" ]; then',
    '        id="$(tr -d \'[:space:]\' < "$cid" 2>/dev/null || true)"',
    '        if [[ "$id" =~ ^[0-9a-f]{64}$ ]]; then',
    '          if "$REAL" inspect "$id" | "$JQ" -e --arg p "$PREFIX" \'.[0].Config.Labels["io.antiphon.c1609-real"]==$p\' >/dev/null 2>&1; then',
    '            tmp="$ROOT/inspects/$id.json.tmp"',
    '            "$REAL" inspect "$id" | "$JQ" \'.[0]\' > "$tmp" && mv -f "$tmp" "$ROOT/inspects/$id.json"',
    '            "$REAL" exec --user 1654:1654 "$id" touch /audit-scratch/n1-release >/dev/null 2>&1 || true',
    '            exit 0',
    '          fi',
    '        fi',
    '      fi',
    '      sleep 0.02',
    '    done',
    '  ) >/dev/null 2>&1 &',
    'fi',
    'exec "$REAL" "${args[@]}"',
    ''
  ];
  fs.writeFileSync(scope.root + '/bin/docker', lines.join('\n'), {mode:0o755});
}
async function prepare() {
  const [name,daemon]=d('info','--format','{{.Name}} {{.ID}}').split(' ');
  ownedDaemon(name, os.hostname(), fs.existsSync('/.dockerenv'));
  let base='FROM debian:trixie-slim\nRUN apt-get update && apt-get install -y --no-install-recommends bash git coreutils findutils util-linux ca-certificates jq && rm -r /var/lib/apt/lists/*\n';
  if(argv[1]==='--session'){
    const session=argv[2];
    assert.match(session,/^\/tmp\/c1008-real-[A-Za-z0-9]+$/);
    assert.equal(fs.realpathSync(session),session);
    const shared=JSON.parse(fs.readFileSync(session+'/session.json'));
    assert.equal(shared.daemon,daemon);
    assert.match(shared.prefix,/^c1008rd[0-9a-f]{16}$/);
    // Reuse the installed packages, but keep the native copy-up probe and
    // ownership label separate from the rolling runner's.
    base='FROM '+shared.prefix+':fixture\nLABEL io.antiphon.c1008-real=""\nRUN rm /tmp/antiphon-pty-hosts/fixture && rmdir /tmp/antiphon-pty-hosts\n';
  }
  const root = fs.mkdtempSync('/tmp/c1609-real-');
  // The applier is not this process. It must traverse the fixture root to read
  // the generated script and the docker shim. The proof itself stays 0700.
  fs.chmodSync(root,0o755);
  const prefix = 'c1609rd' + crypto.randomBytes(8).toString('hex');
  scope = {schema:1,root,prefix,source:call('git',['rev-parse','HEAD']).stdout.trim(),
    daemon,hostRoot:'/tmp/'+prefix+'-host',image:prefix+':audit',phase:'prepare'};
  save(); console.log('C1609_REAL_ROOT=' + root);
  fs.writeFileSync(root+'/Dockerfile',
    base+'LABEL '+label+'='+prefix+'\nRUN printf image-copy-sentinel > /tmp/c1609-image-asset\n');
  call(cli,['build','-t',scope.image,root],false,120000);
  scope.digest=json('image','inspect',scope.image)[0].Id;
  scope.helper=d('run','-d','--privileged','--pid','host','--network','none','--name',prefix+'-metadata',
    '--label',label+'='+prefix,scope.image,'sleep','infinity');
  save();
  fs.mkdirSync(scope.hostRoot);
  scope.ownsHostRoot=true;
  save();
  rootRun('chmod 0755 ' + q(scope.hostRoot) + '; chown ' + applyUid + ':' + applyGid + ' ' + q(scope.hostRoot));
  // Leave /var/lib/docker at its production mode. The shared runner data root
  // is 0710 root:root; widening it hides the mountpoint scan this fixture
  // exists to witness. The applier reaches it only through the sudo shim.
  const origin=root+'/origin.git', seed=root+'/seed';
  seedRepositories(origin,seed,root);
}
// Keep the operation ledger, shims, inspection captures and crash cut private.
// The parent directory supplies only the published Git graph and helper.
function startWorld() {
  const world='w'+crypto.randomBytes(4).toString('hex');
  const root=scope.root+'/'+world;
  fs.mkdirSync(root);fs.chmodSync(root,0o755);
  scope={...scope,session:scope.root,root,prefix:scope.prefix+world,phase:'case'};
  save();
  fs.mkdirSync(root+'/bin'); fs.mkdirSync(root+'/inspects', {mode:0o777});
  fs.writeFileSync(root+'/docker-calls.jsonl','', {mode:0o666});
  writeDockerShim();
}
function seedRepositories(origin,seed,root){
  call('git',['init','-q','--bare',origin]); call('git',['-C',origin,'symbolic-ref','HEAD','refs/heads/main']);
  call('git',['init','-q','-b','main',seed]);
  call('git',['-C',seed,'config','user.name','Fixture']); call('git',['-C',seed,'config','user.email','fixture@example.invalid']);
  fs.writeFileSync(seed+'/file','published A\n');
  call('git',['-C',seed,'add','file']); call('git',['-C',seed,'-c','commit.gpgsign=false','commit','-qm','A']);
  call('git',['-C',seed,'push','-q',origin,'HEAD:refs/heads/main']);
  scope.a=call('git',['-C',seed,'rev-parse','HEAD']).stdout.trim();
  call('git',['-C',seed,'remote','add','origin','https://fixture.invalid/card-1609/native.git']);
  const publisher=root+'/publisher';
  call('git',['clone','-q',origin,publisher]);
  fs.writeFileSync(publisher+'/file','published B\n');
  call('git',['-C',publisher,'-c','user.name=Fixture','-c','user.email=fixture@example.invalid','-c','commit.gpgsign=false','commit','-qam','B']);
  call('git',['-C',publisher,'push','-q','origin','HEAD:refs/heads/main']);
  scope.b=call('git',['-C',publisher,'rev-parse','HEAD']).stdout.trim();
  call('git',['-C',publisher,'merge-base','--is-ancestor',scope.a,scope.b]);
  assert.notEqual(call('git',['-C',seed,'cat-file','-e',scope.b+'^{commit}'],true).code,0);
  save();
}
function fixture(id) {
  const stem=scope.prefix+'-'+id.toLowerCase()+'-'+crypto.randomBytes(4).toString('hex');
  const f={stem,live:id.startsWith('N3'),large:id==='N3',project:stem+'temp',main:stem+'main',op:'c1008'+crypto.randomBytes(16).toString('hex'),host:scope.hostRoot+'/'+stem,ids:[]};
  f.roles=['runner-state','dind-data','runner-tmp','work'];
  f.targets=f.roles.map(r=>f.project+'_'+r);
  f.kept=['work','runner-tmp','dind-data','runner-state'].map(r=>f.main+'_'+r)
    .concat(['nuget-packages','nuget-scratch','npm-content'].map(r=>stem+'cache-'+r),[stem+'sentinel']);
  f.names=f.targets.concat(f.kept);
  for(let i=0;i<f.names.length;i++)createVolume(f.names[i],i<4?f.project:f.main,i<4?f.roles[i]:'preserved');
  d('run','--rm','--network','none','--label',label+'='+scope.prefix,
    '--mount','type=bind,source='+scope.session+'/seed,target=/seed,readonly',
    ...f.names.flatMap((n,i)=>['--mount','type=volume,source='+n+',target=/v'+i+',volume-nocopy']),
    scope.image,'bash','-ceu',
    f.names.map((n,i)=>'chmod 0777 /v'+i+'; chown '+volumeOwnerUid+':'+volumeOwnerUid+' /v'+i+(i===2?'':'; printf '+q(n)+' > /v'+i+'/sentinel')).join('; ') +
    '; mkdir -m 0700 /v0/private; chown '+volumeOwnerUid+':'+volumeOwnerUid+' /v0/private' +
    '; mkdir -p /v3/repos; cp -a /seed /v3/repos/outer; chown -R '+volumeOwnerUid+':'+volumeOwnerUid+' /v3/repos');
  rootRun('umask 077; mkdir -p '+q(f.host+'/server/retirement')+' '+q(f.host+'/evidence')+'; chmod 0700 '+q(f.host+'/server'));
  rootRun('chown -R '+applyUid+':'+applyGid+' '+q(f.host));
  f.before=ownedVolumes(f.kept);
  return f;
}
const originURL='https://fixture.invalid/card-1609/native.git';
function proof(f) {
  // Custody requires the applying uid to own the proof and every ancestor
  // that is not root. Stage the files as this process, then hand them over.
  const dir=f.host+'/'+f.stem+'-proof';
  rootRun('mkdir -p '+q(dir)+' && chmod 0777 '+q(f.host)+' '+q(dir));
  fs.mkdirSync(dir, {recursive:true});
  const bin=dir+'/bin';fs.mkdirSync(bin);
  fs.writeFileSync(bin+'/git','#!/bin/bash\nargs=(); for a in "$@"; do if [ "$a" = '+q(originURL)+' ]; then args+=('+q(scope.session+'/origin.git')+'); else args+=("$a"); fi; done\nexec /usr/local/bin/git -c protocol.file.allow=always "$'+'{args[@]}"\n',{mode:0o755});
  f.proof=dir+'/proof';fs.mkdirSync(f.proof);
  f.nonce=crypto.randomBytes(16).toString('hex');
  const originHash=crypto.createHash('sha256').update(originURL).digest('hex');
  const proofName=crypto.createHash('sha256').update('repos/outer\n'+originURL).digest('hex');
  f.inventory=crypto.createHash('sha256').update('C1008_PRIVATE_ORIGIN repo=repos/outer origin='+originURL+' originHash='+originHash+' proofName='+proofName+'\n').digest('hex');
  // Unit 66: the desktop proof writer is the c1609-host-proof command (C1609HostProof), with the git shim first on its PATH.
  const psi=call(repo+'/scripts/antiphon',['c1609-host-proof','write','--origin-url',originURL,'--repo-relative','repos/outer','--operation-id',f.op,
    '--phase-nonce',f.nonce,'--inventory-digest',f.inventory,'--approved-origins',originURL,'--proof-directory',f.proof,
    '--created-unix',String(Math.floor(Date.now()/1000)),'--log-path',dir+'/proof.log'],false,90000,{...process.env,PATH:bin+':'+process.env.PATH});
  assert.equal(psi.code,0);
  // Custody requires the applier to own the proof and forbids group/world write.
  // The audit helper is uid 1654 and sees the proof through a read-only bind,
  // so the proof is other-readable. The applier home stays private.
  rootRun('chown -R '+applyUid+':'+applyGid+' '+q(dir)+' && chmod 0700 '+q(f.host)+' && chmod -R u=rwX,go=rX '+q(dir));
  f.started=Math.floor(Date.now()/1000)-5;
}
function shell(f, body, suffix='run') {
  // The docker shim runs as the applier and has to read the scope and append the
  // command log. Those files are written by this process, which does not own that uid.
  const calls=scope.root+'/commands.jsonl';
  if (!fs.existsSync(calls)) fs.writeFileSync(calls, '', {mode:0o666});
  fs.chmodSync(calls, 0o666);
  fs.chmodSync(scope.root+'/ownership.json', 0o644);
  fs.writeFileSync(scope.root+'/current-operation.json',JSON.stringify({op:f.op,receipt:f.host+'/server/retirement/'+f.op+'/receipt.json'}), {mode:0o644});
  let retirement=repo+'/scripts/c1008-retirement.sh';
  if(process.env.C1609_NATIVE_PC==='N2-name-only' && suffix==='replacement'){
    const original=fs.readFileSync(retirement,'utf8');
    const guard='    [ "$current" = "$(jq -cS .fingerprints "$file")" ] || return 1';
    assert.equal(original.split(guard).length,2,'method-scoped incarnation PC');
    retirement=scope.root+'/'+f.stem+'-pc-retirement.sh';
    const mutated=original.replace(guard,'    : # N2 PC deliberately ignores the incarnation tuple');
    fs.writeFileSync(retirement,mutated,{mode:0o644});
    fs.writeFileSync(retirement+'.provenance.json',JSON.stringify({source:scope.source,original:hash(original),mutated:hash(mutated),method:'Replacement_and_concurrent_reference_block_delete'}));
  }
  let src=fs.readFileSync(repo+'/scripts/c590-remote.sh','utf8');
  const marker="\ntrap 'ec=$?; if [ \"$WROTE\" != 1 ]";
  assert.equal(src.split(marker).length,2,'unique real entrypoint injection');
  const lifecycle=['preview','apply','crash','resume'].includes(suffix);
  const begin=lifecycle
    ? 'C1008_DRY_RUN='+(suffix==='preview'?'1':'0')+'; C1008_RESUME='+(suffix==='resume'?'1':'0')+'\nc1609_phase_begin || exit 2\n'
    : '';
  if(f.live){
    const control=f.host+'/control-'+suffix;
    const registry=JSON.stringify({schema:1,projects:{'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaa1':{origins:[originURL]}}});
    rootRun('printf %s '+q(registry)+' | jq -cS . > '+q(f.host+'/server/retirement-origins.json')+'; chown '+applyUid+':'+applyGid+' '+q(f.host+'/server/retirement-origins.json')+'; chmod 0600 '+q(f.host+'/server/retirement-origins.json'));
    const setup=[
      begin,
      'C1008_PROJECT_ID=aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaa1',
      'C1609_EXCHANGE=1','C1008_HOST_PROOF=',
      'C1609_EXCHANGE_PROOF_ROOT='+q(control),'mkdir -m 0700 '+q(control),
      'mkdir -p -m 0700 "$(c1609_retirement_root)"',
      'c1609_prepare_exchange || exit 2',
      suffix==='preview'?'C1008_DRY_RUN=1':'c1008_audit_readonly > "$CASE_DIR/apply-audit.out" || exit 2',
      'eval "$(declare -f c1609_publication_gate | sed \'1s/c1609_publication_gate/c1955_native_gate/\')"',
      'c1609_publication_gate() { local start=$(c1609_monotonic_ms) rc=0; c1955_native_gate "$@" || rc=$?; printf "NATIVE_GATE purpose=%s totalMs=%s proofStage=%s exit=%s\\n" "$1" "$(( $(c1609_monotonic_ms)-start ))" "${C1609_PROOF_STAGE:-complete}" "$rc" >&2; return "$rc"; }',
      'eval "$(declare -f c1609_effect_publication_fresh | sed \'1s/c1609_effect_publication_fresh/c1955_native_fresh/\')"',
      'c1609_effect_publication_fresh() { local rc=0; c1955_native_fresh "$@" || rc=$?; printf "NATIVE_FENCE stage=%s elapsedMs=%s limitMs=11000 exit=%s\\n" "${1:-effect}" "$(( $(c1609_monotonic_ms)-C1609_CONTROL_STARTED ))" "$rc" >&2; return "$rc"; }'
    ].join('\n');
    assert(/^c1008_lock[;\n]/.test(body),'native live invocation acquires the real lock first');
    body=body.replace(/^c1008_lock[;\n]/,'c1008_lock\n'+setup+'\n');
    if(suffix==='preview'){
      let before='';
      if(f.large){
        before='awk \'BEGIN {for(i=0;i<10417;i++){if(i%100==0) print "{\\"kind\\":\\"fixture\\",\\"path\\":\\"retained-evidence\\",\\"commit\\":null}"; else {printf "fixture-audit-row=%05d ",i; for(j=0;j<100;j++) printf "x"; print ""}}}\' >> "$CASE_DIR/preview-audit.out"\n'+
          'eval "$(declare -f c1609_copy_preview_rows | sed \'1s/c1609_copy_preview_rows/c1955_native_render/\')"\n'+
          'c1609_copy_preview_rows() { local start=$(c1609_monotonic_ms); sleep 12; c1955_native_render "$@" || return 1; printf "NATIVE_RENDER elapsedMs=%s bindingClockStarted=%s\\n" "$(( $(c1609_monotonic_ms)-start ))" "${C1609_CONTROL_STARTED:-unstarted}" >&2; }\n';
      }
      body=body.replace('c1609_write_ready_receipt || exit 2',before+'c1609_publication_gate ready || exit 2\nc1609_write_ready_receipt || exit 2\nc1609_effect_publication_fresh ready-published || exit 2');
    }
    f.liveCall={phase:null,control,suffix};
  } else if(lifecycle) body=body.replace(/^c1008_lock[;\n]/,'c1008_lock\n'+begin);
  if(lifecycle) body+='\nc1609_phase_end || exit 2';
  const lines=[
    'LANE=host','HOST_PROJECT='+q(f.main),'TEMP_PROJECT='+q(f.project),'C1008_PROJECT='+q(f.project),
    'SERVER2_ROOT='+q(f.host+'/server'),'CASE_DIR='+q(f.host+'/evidence'),
    'C1008_OPERATION='+q(f.op),'C1008_RETIRED_AT=2026-10-03T09:30:00Z',
    'C1008_TARGETS=('+f.targets.map(q).join(' ')+')',
    'C1008_RECORD='+q(JSON.stringify({image:scope.digest,project:f.project,volumes:{}})),
    'C1609_CONTENT_AUDIT_FILE='+q(repo+'/scripts/c1008-content-audit.sh'),
    'C1609_VOLUME_METADATA_FILE='+q(repo+'/scripts/c1008-volume-metadata.sh'),
    'source '+q(retirement),
    process.env.C1609_NATIVE_PC==='N3-no-intent' && suffix==='apply' ? 'c1609_target_intent() { :; }' : '',
    'sudo() { [ "$1" = -n ] && shift; if [ "$1" = install ]; then for last; do :; done; mkdir -p -- "$last"; chmod 0700 "$last"; else docker exec ' + q(scope.helper) + ' nsenter -t 1 -m -u -r -w -- "$@"; fi; }',
    'write_result() { WROTE=1; if [ -f "$CASE_DIR/c1609-publication-diagnostic.json" ]; then printf "NATIVE_PUBLICATION_DIAGNOSTIC "; cat "$CASE_DIR/c1609-publication-diagnostic.json"; fi; printf "NATIVE_RESULT %s %s %s\\n" "$1" "$2" "$3"; exit "$3"; }',
    'c1008_status_proof() { C1008_CENSUS="$(c1008_container_census)" || c1008_refuse RecycleVolumeCensusUnknown; }',
    'export PATH='+q(scope.root+'/bin')+':"$PATH"',
    'export C1609_CUT_PID=$$',
    f.proof?'C1008_HOST_PROOF='+q(f.proof)+'; C1008_OPERATION_STARTED='+f.started+'; C1609_PROOF_NONCE='+f.nonce+'; C1609_PROOF_INVENTORY='+f.inventory:'',
    'export C1609_NATIVE_HIDE_CID='+(suffix==='cancel'?'1':'0'),
    body,'exit 0'
  ].join('\n');
  src=src.replace(marker,()=>'\n'+lines+'\n'+marker);
  const filename=scope.root+'/'+f.stem+'-'+suffix+'.sh';
  fs.writeFileSync(filename,'export C590_CASE=retire-temp-runner C590_SHA='+q(scope.source)+' C590_RUN=native C590_REEXEC=1\n'+src,{mode:0o644});
  fs.chmodSync(scope.root+'/inspects', 0o777);
  fs.chmodSync(scope.root+'/docker-calls.jsonl', 0o666);
  if (fs.existsSync(scope.root+'/fault.json')) fs.chmodSync(scope.root+'/fault.json', 0o644);
  // The helper image's HOME is /root. After the uid drop, docker warns on
  // stdout-merged inspect and jq rejects the warning. Production's home is
  // the applying account's own directory.
  const args=['exec',...(f.live?['-i']:[]),scope.helper,'nsenter','-t','1','-m','-u','-r','-w','--',
    'setpriv','--reuid='+applyUid,'--regid='+applyGid,'--groups',applyGroups,'--inh-caps=-all','--',
    'env','HOME='+f.host,'bash',filename];
  const started=performance.now();
  return (f.live?liveChild(f,args):boundedChild(cli,args,{},60000,f.stem+' '+suffix)).finally(()=>{
    if(process.env.ANTIPHON_TEST_PHASE_ROOT)fs.appendFileSync(process.env.ANTIPHON_TEST_PHASE_ROOT+'/native-commands.jsonl',
      JSON.stringify({source:scope.source,case:argv[1],operation:f.op,step:suffix,milliseconds:Math.round(performance.now()-started)})+'\n');
  });
}

// The native deletion witness used to feed only a sealed proof to an effect
// gate. Drive the real bidirectional protocol, real writer and live assertion.
async function liveChild(f,args){
  const config=f.liveCall;
  const local=fs.mkdtempSync(scope.root+'/live-proof-');
  const bin=local+'/bin';fs.mkdirSync(bin);
  fs.writeFileSync(bin+'/git','#!/bin/bash\nargs=(); for a in "$@"; do if [ "$a" = '+q(originURL)+' ]; then args+=('+q(scope.session+'/origin.git')+'); else args+=("$a"); fi; done\nexec /usr/local/bin/git -c protocol.file.allow=always "$'+'{args[@]}"\n',{mode:0o755});
  let previous='',pending='',stdout='',stderr='',failure,proofs=0,controls=0;
  // Unit 66: the desktop writer and live check are the c1609-host-proof command's write and live-check verbs.
  const host=(args)=>call(repo+'/scripts/antiphon',['c1609-host-proof',...args],true,60000,{...process.env,PATH:bin+':'+process.env.PATH});
  const respond=line=>{
    if(line.startsWith('C1609_PROOF_REQUEST ')){
      const fields=line.split(' ');assert.equal(fields.length,6);assert.match(fields[2],/^[0-9a-f]{32}$/);
      config.phase ??= fields[2];assert.equal(fields[2],config.phase);
      const required=fields[3]==='renew'?rootRead(f.host+'/server/retirement/'+f.op+'/inventory-'+config.phase+'/published-objects.txt').trim().split('\n').filter(Boolean).map(l=>{
        const match=l.match(/^C1609_PROVED_OBJECT repo=repos\/outer object=([0-9a-f]{40}) type=(commit|tag|tree|blob)$/);assert(match);return match[1]+':'+match[2];
      }):[];
      const nonce=crypto.randomBytes(16).toString('hex'),started=Math.floor(Date.now()/1000),directory=local+'/proof-'+proofs++;
      fs.mkdirSync(directory);
      const r=host(['write','--origin-url',originURL,'--repo-relative','repos/outer','--operation-id',f.op,'--phase-nonce',nonce,'--inventory-digest',f.inventory,
        '--approved-origins',originURL,'--proof-directory',directory,'--created-unix',String(started),'--log-path',local+'/proof.log']
        .concat(required.length?['--required-objects',required.join(',')]:[]).concat(previous?['--previous-proof-file',previous,'--fresh-graph']:[]));
      assert.equal(r.code,0,'native real proof writer: '+r.stdout+r.stderr);
      const name='c1008-proof-'+f.op+'-'+started+'-'+nonce,destination=config.control+'/'+name;
      const files=fs.readdirSync(directory).sort();assert.equal(files.length,2);
      rootRun('mkdir -m 0755 '+q(destination)+'; cp '+files.map(n=>q(directory+'/'+n)).join(' ')+' '+q(destination)+'/; chown -R '+applyUid+':'+applyGid+' '+q(destination)+'; chmod 0644 '+q(destination)+'/*');
      const digest=hash(files.map(n=>n+' '+hash(fs.readFileSync(directory+'/'+n))+'\n').join(''));
      previous=directory+'/'+files.find(n=>!n.endsWith('.bundle'));
      return 'C1609_PROOF_RESPONSE '+fields[1]+' '+name+' '+started+' '+nonce+' '+f.inventory+' '+digest+' '+fields[4]+' '+fields[5];
    }
    if(line.startsWith('C1609_CONTROL_REQUEST ')){
      assert(previous);const r=host(['live-check','--origin-url',originURL,'--repo-relative','repos/outer','--operation-id',f.op,'--proof-file',previous,
        '--approved-origins',originURL,'--network-budget-ms','5000']);
      assert.equal(r.code,0,'native real live control: '+r.stdout+r.stderr);controls++;
      return line.replace('C1609_CONTROL_REQUEST ','C1609_CONTROL_RESPONSE ');
    }
  };
  const child=cp.spawn(cli,args,{stdio:['pipe','pipe','pipe'],detached:true});
  child.stdin.on('error',()=>{});
  child.stdout.on('data',chunk=>{
    stdout+=chunk;pending+=chunk;
    while(pending.includes('\n')){const at=pending.indexOf('\n'),line=pending.slice(0,at);pending=pending.slice(at+1);
      try{const response=respond(line);if(response)child.stdin.write(response+'\n');}catch(e){failure=e;child.stdin.write('C1609_REFUSED\n');}
    }
  });
  child.stderr.on('data',chunk=>stderr+=chunk);
  const timer=setTimeout(()=>{failure=Error(f.stem+' '+config.suffix+' exceeded 105s');try{process.kill(-child.pid,'SIGKILL');}catch(e){if(e.code!=='ESRCH')throw e;}},105000);
  try{const code=await new Promise((resolve,reject)=>{child.once('error',reject);child.once('close',resolve);});
    if(failure)throw failure;
    stdout+='\nNATIVE_PROTOCOL proofs='+proofs+' controls='+controls+'\n';
    if(process.env.ANTIPHON_TEST_PHASE_ROOT){
      fs.appendFileSync(process.env.ANTIPHON_TEST_PHASE_ROOT+'/native-stages.jsonl',JSON.stringify({source:scope.source,case:argv[1],operation:f.op,call:config.suffix,exit:failure?2:code,proofs,controls,stages:stderr.split('\n').filter(l=>/^NATIVE_(FENCE|RENDER|GATE) /.test(l))})+'\n');
    }
    console.log(stdout.split('\n').filter(l=>l.startsWith('NATIVE_')).join('\n')+'\n'+stderr);
    return {code:failure?2:code,stdout,stderr};
  }finally{clearTimeout(timer);child.stdin.destroy();}
}
function receipt(f) {return JSON.parse(rootRead(f.host+'/server/retirement/'+f.op+'/receipt.json'));}
const auditReady=[
  'c1008_lock',
  'c1609_state_credential_scan || c1008_refuse RecycleGitAuditUnknown',
  'c1609_load_volume_metadata; c1609_role_metadata || c1008_refuse RecycleGitAuditUnknown',
  'c1008_audit_readonly > "$CASE_DIR/preview-audit.out" || { cat "$CASE_DIR/preview-audit.out"; exit 2; }',
  'c1609_write_ready_receipt || exit 2'
].join('\n');
async function ready(f) {
  const r=await shell(f,auditReady,'preview');assert.equal(r.code,0,'real preview: '+r.stdout+r.stderr);
  if(f.live){assert.match(r.stdout,/NATIVE_PROTOCOL proofs=[2-9][0-9]* controls=1/,'fresh graph renewal and real live-origin control precede Ready');}
  if(f.large){
    const directory=f.host+'/server/retirement/'+f.op;
    assert(Number(rootRun('stat -c %s '+q(directory+'/audit.txt')).stdout)>1131573);
    assert(Number(rootRun('wc -l < '+q(directory+'/audit.txt')).stdout)>=10417);
    assert(Number(rootRun('wc -l < '+q(directory+'/findings.jsonl')).stdout)>=105);
    assert.match(rootRead(directory+'/proof.md'),/state: Ready/);
    const render=r.stderr.match(/NATIVE_RENDER elapsedMs=([0-9]+) bindingClockStarted=unstarted/);
    assert(render&&Number(render[1])>=12000,'loaded rendering completes before the binding clock starts');
    assert.match(r.stderr,/NATIVE_FENCE stage=ready-published elapsedMs=[0-9]+ limitMs=11000 exit=0/);
  }
}
function preserve(f) {
  assert.deepEqual(ownedVolumes(f.kept),f.before,'preserved incarnations');
  const out=d('run','--rm','--network','none','--user','1654:1654','--label',label+'='+scope.prefix,
    ...f.kept.flatMap((n,i)=>['--mount','type=volume,source='+n+',target=/v'+i+',readonly,volume-nocopy']),
    scope.image,'bash','-ceu',f.kept.map((n,i)=>'cat /v'+i+'/sentinel; printf "\\n"').join('; '));
  assert.deepEqual(out.split('\n'),f.kept,'main/all three caches/sentinel bytes');
}
function targetBytes(f) {
  return d('run','--rm','--network','none','--user','1654:1654','--label',label+'='+scope.prefix,
    '--mount','type=volume,source='+f.targets[3]+',target=/work,readonly,volume-nocopy',
    '--mount','type=volume,source='+f.targets[2]+',target=/tmp,readonly,volume-nocopy',scope.image,
    'bash','-ceu','find /work /tmp -xdev -type f -print0 | sort -z | xargs -0 -r sha256sum');
}
async function n1(f) {
  proof(f);
  const probe=[
    'set -euo pipefail',
    'printf "N1_KERNEL_PROBE\\n"',
    '[ "$(id -u):$(id -g)" = 1654:1654 ] || { echo N1_UID; exit 70; }',
    'for n in /sys/class/net/*; do [ "$'+'{n##*/}" = lo ] || { echo N1_OFFLINE; exit 70; }; done',
    'grep -Eq " / [^ ]* ro[, ]" /proc/mounts || { echo N1_ROOTFS; exit 70; }',
    'for p in /work /tmp; do if touch "$p/n1-write" 2>/audit-scratch/write-error; then echo N1_WRITABLE; exit 70; fi; grep -q "Read-only file system" /audit-scratch/write-error; done',
    '[ ! -S /var/run/docker.sock ]',
    '! env | cut -d= -f1 | grep -Ei "(TOKEN|PASSWORD|SECRET|API_KEY|SSH_AUTH)"',
    'for n in $(seq 1 100); do [ ! -e /audit-scratch/n1-release ] || break; sleep 0.02; done',
    '[ -e /audit-scratch/n1-release ]'
  ].join('\n');
  const original='orig_program="$(declare -f c1008_git_program)"; eval "$(printf "%s" "$orig_program" | sed "1s/c1008_git_program/native_original/")"\nc1008_git_program() { printf "%s\\n" '+q(probe)+'; native_original; }\n';
  const beforeBytes=targetBytes(f);
  const r=await shell(f,original+'c1008_audit_readonly','kernel');
  assert.equal(r.code,0,'N1 kernel namespace and real host proof: '+r.stdout+r.stderr);
  assert(r.stdout.includes('repositories=1'),'real scanner reached the real published repository');
  assert.equal(targetBytes(f),beforeBytes,'N1 audited bytes unchanged');
  const facts=fs.readdirSync(scope.root+'/inspects').map(n=>JSON.parse(fs.readFileSync(scope.root+'/inspects/'+n)))
    .filter(c=>c.Config.Labels['io.antiphon.preview-audit']?.startsWith(f.op+':'));
  assert(facts.length>0,'captured actual owned helper inspect');
  const fact=facts[0];
  assert.equal(fact.HostConfig.NetworkMode,'none');assert.equal(fact.HostConfig.ReadonlyRootfs,true);
  assert.equal(fact.Config.User,'1654:1654');assert.equal(fact.HostConfig.Privileged,false);
  assert.equal(fact.HostConfig.Init,true);assert(fact.HostConfig.CapDrop.includes('ALL'));
  assert(fact.HostConfig.SecurityOpt.some(s=>s.startsWith('no-new-privileges')));
  assert(!fact.Mounts.some(m=>m.Destination==='/var/run/docker.sock'||m.Destination==='/state'));
  for(const target of ['/work','/tmp']){
    const m=fact.Mounts.find(m=>m.Destination===target);assert(m && !m.RW,'kernel read-only '+target);
    const declaration=fact.HostConfig.Mounts.find(m=>m.Target===target);assert.equal(declaration.VolumeOptions.NoCopy,true);
  }
  assert.equal(d('run','--rm','--network','none','--label',label+'='+scope.prefix,'--mount','type=volume,source='+f.targets[2]+',target=/check,readonly,volume-nocopy',scope.image,'find','/check','-mindepth','1'),'', 'initial empty tmp stays empty');
  // Real absolute linked pointer. No helper-side path rewriting is used here.
  d('run','--rm','--network','none','--user','1654:1654','--label',label+'='+scope.prefix,
    '--mount','type=volume,source='+f.targets[3]+',target=/work,volume-nocopy',
    '--mount','type=volume,source='+f.targets[2]+',target=/tmp,volume-nocopy',scope.image,
    'git','-C','/work/repos/outer','worktree','add','--detach','/tmp/linked','HEAD');
  const linked=await shell(f,'c1008_audit_readonly','linked');
  assert.equal(linked.code,0,'native /tmp linked worktree: '+linked.stdout+linked.stderr);
  const linkedBytes=targetBytes(f);
  const change=(script)=>d('run','--rm','--network','none','--user','1654:1654','--label',label+'='+scope.prefix,
    '--mount','type=volume,source='+f.targets[3]+',target=/work,volume-nocopy',
    '--mount','type=volume,source='+f.targets[2]+',target=/tmp,volume-nocopy',scope.image,'bash','-ceu',script);
  change('printf dirty >> /tmp/linked/file');
  const dirty=await shell(f,'c1008_audit_readonly','linked-dirty');
  assert.notEqual(dirty.code,0,'dirty absolute /tmp checkout must refuse');
  assert(dirty.stdout.includes('RecycleWorktreeDirty'),'N1 linked refusal is content, not a fixture error');
  change('printf "published A\\n" > /tmp/linked/file');
  assert.equal(targetBytes(f),linkedBytes,'linked negative changes no bytes during the audit');
  change('printf "#!/bin/sh\\nprintf N1_HOOK_EXECUTED\\n" > /work/repos/outer/.git/hooks/post-checkout; chmod 0755 /work/repos/outer/.git/hooks/post-checkout');
  const hookBytes=targetBytes(f);
  const hook=await shell(f,'c1008_audit_readonly','hook');
  assert.notEqual(hook.code,0,'N1 repository hook refuses');
  assert(hook.stdout.includes('reason=hook'));assert(!hook.stdout.includes('N1_HOOK_EXECUTED'));
  assert.equal(targetBytes(f),hookBytes,'hook refusal leaves every byte intact');
  const foreignNonce=crypto.randomBytes(8).toString('hex');
  const foreign=d('run','-d','--network','none','--label',label+'='+scope.prefix,'--label','io.antiphon.preview-audit='+f.op+':'+foreignNonce,'--name','c1008-preview-'+f.op+'-'+foreignNonce,scope.image,'sleep','infinity');f.ids.push(foreign);
  const cancelOffset=fs.statSync(scope.root+'/docker-calls.jsonl').size;
  const timed=await shell(f,'c1008_git_program() { printf "exec sleep 30\\n"; }\nC1008_AUDIT_TIMEOUT_SECONDS=20\nif c1008_audit_readonly; then exit 71; fi','cancel');
  assert.equal(timed.code,0,'owned helper timeout refuses and joins: '+timed.stdout+timed.stderr);
  assert.match(timed.stdout,/audit check=preview-helper status=124 /,'N1 real client timed out after start');
  const cancelCalls=fs.readFileSync(scope.root+'/docker-calls.jsonl','utf8').slice(cancelOffset).trim().split('\n').filter(Boolean).map(JSON.parse);
  const started=cancelCalls.find(c=>c.withheldCid)?.started;
  assert.match(started,/^[0-9a-f]{64}$/,'N1 timeout deliberately withholds the production CID');
  assert(cancelCalls.some(c=>c.args[0]==='kill' && c.args[1]===started && started!==foreign),'N1 real owned helper was killed despite missing CID');
  assert.equal(json('inspect',foreign)[0].State.Running,true,'foreign helper not killed');
  const attached=d('ps','-aq','--no-trunc','--filter','label=io.antiphon.preview-audit','--filter','name=c1008-preview-'+f.op).split('\n').filter(Boolean).filter(id=>id!==foreign);
  assert.deepEqual(attached,[],'N1 owned helper absent after timeout; same-prefix foreign helper survives');
  preserve(f);
}
async function n2(f) {
  proof(f);await ready(f);
  const old=receipt(f);
  ownedVolume(f.targets[0]);d('volume','rm','--',f.targets[0]);createVolume(f.targets[0],f.project,f.roles[0]);
  const replaced=await shell(f,'c1008_lock; c1609_require_ready_preview','replacement');
  assert.notEqual(replaced.code,0,'N2 same name is not the same incarnation');
  assert.deepEqual(receipt(f),old,'replacement cannot consume receipt');ownedVolume(f.targets[0]);
  preserve(f);
}
// A fresh operation supplies independent named and bind-reference controls.
async function n2refs(g) {
  proof(g);await ready(g);
  for(const type of ['volume','bind']){
    const source=type==='volume'?g.targets[3]:ownedVolume(g.targets[3]).Mountpoint;
    const id=d('run','-d','--network','none','--label',label+'='+scope.prefix,'--mount','type='+type+',source='+source+',target=/foreign,readonly'+(type==='volume'?',volume-nocopy':''),scope.image,'sleep','infinity');
    g.ids.push(id);
    const blocked=await shell(g,'c1008_lock; c1008_status_proof; c1008_references "$C1008_CENSUS" "[]"','ref-'+type);
    assert.notEqual(blocked.code,0,'N2 real '+type+' reference blocks');assert(blocked.stdout.includes('RecycleVolumeInUse'));
    removeContainer(id);
  }
  const clean=await shell(g,'c1008_lock; c1008_status_proof; c1008_references "$C1008_CENSUS" "[]"; c1609_require_ready_preview','no-reference');
  assert.equal(clean.code,0,'N2 unreferenced control: '+clean.stdout+clean.stderr);
  // Real kernel flock, with a real Docker create after the supported lock.
  const held=g.host+'/held',release=g.host+'/release',entered=g.host+'/entered';
  const holder=shell(g,'c1008_rollout_lock; touch '+q(held)+'; for n in $(seq 1 1000); do [ ! -e '+q(release)+' ] || exit 0; sleep 0.02; done; exit 72','holder');
  await barrier(()=>rootRun('test -f '+q(held),true).code===0,holder);
  const created=g.stem+'-writer-created'; g.names.push(created);
  const writer=shell(g,'printf "%s\\n" "$$" > '+q(g.host+'/writer-pid')+'; c1008_rollout_lock; docker volume create --label '+q(label+'='+scope.prefix)+' '+q(created)+'; touch '+q(entered),'writer');
  try {
    // The lock is a real kernel lock on the production-selected file.
    assert.notEqual(rootRun('flock -n '+q(g.host+'/server/locks/rollout.lock')+' true',true).code,0);
    const inode=rootRun('stat -c %i '+q(g.host+'/server/locks/rollout.lock')).stdout.trim();
    // /proc/locks hides nested PID-namespace owners on some hosts. Bind the
    // actual flock child's kernel wait channel and FD 8 to the exact inode.
    const probe='p=$(cat '+q(g.host+'/writer-pid')+'); for c in $(cat /proc/$p/task/$p/children); do '
      +'[ "$(cat /proc/$c/wchan)" = locks_lock_inode_wait ] && [ "$(stat -Lc %i /proc/$c/fd/8)" = '+q(inode)+' ] && exit 0; done; exit 1';
    let waiting=false,settled=false;writer.finally(()=>{settled=true;});
    for(let n=0;n<100 && !settled;n++){if(rootRun(probe,true).code===0){waiting=true;break;}await new Promise(r=>setTimeout(r,20));}
    assert(waiting,'N2 supported writer is blocked in kernel flock before any Docker create');
    assert.notEqual(rootRun('test -e '+q(entered),true).code,0);
  } finally {rootRun('touch '+q(release));await holder;const w=await writer;assert.equal(w.code,0,'supported writer resumes');}
  preserve(g);
}
async function barrier(predicate, running) {
  let settled=false;running.finally(()=>{settled=true;});
  const start=performance.now();
  while(!settled && performance.now()-start<10000){try{if(predicate())return;}catch{}await new Promise(r=>setTimeout(r,20));}
  assert.fail('owned barrier not reached');
}
const sourceText=fs.readFileSync(repo+'/scripts/c590-remote.sh','utf8');
const effectStart='    for name in "$'+'{C1008_TARGETS[@]}"; do\n        c1008_status_proof; c1008_references "$C1008_CENSUS" \'[]\'';
const effectEnd='    after="$(c1008_disk)" || { after=null; code=2; }';
function effectBody() {
  const start=sourceText.indexOf(effectStart),end=sourceText.indexOf(effectEnd,start);
  assert(start>=0 && end>start && sourceText.indexOf(effectStart,start+1)<0,'exact real removal-loop extraction');
  return sourceText.slice(start,end);
}
const legacySeed=[
  'mkdir -p "$SERVER2_ROOT/recycle"',
  'C1008_JOURNAL="$SERVER2_ROOT/recycle/$C1008_OPERATION.json"',
  'volumes="{}"; for name in "$'+'{C1008_TARGETS[@]}"; do facts="$(c1008_volume "$name")"; volumes="$(printf "%s" "$volumes" | jq -c --arg name "$name" --argjson facts "$facts" \'.[$name]={original:$facts,outcome:"pending"}\')"; done',
  'C1008_RECORD="$(jq -cn --argjson context "$C1008_RECORD" --arg project "$C1008_PROJECT" --argjson volumes "$volumes" \'$context+{schema:1,project:$project,phase:"removing",volumes:$volumes}\')"',
  'C1008_ACTIVE=1; C1609_APPLY_ACTIVE=1; c1008_save'
].join('\n');
async function n3(f, cut) {
  const callOffset=fs.statSync(scope.root+'/docker-calls.jsonl').size;
  if(!cut){
    proof(f);await ready(f);
    const applied=await shell(f,'c1008_lock; c1609_require_ready_preview || exit 2\n'+legacySeed+'\n'+effectBody(),'apply');
    const firstCalls=fs.readFileSync(scope.root+'/docker-calls.jsonl','utf8').slice(callOffset).trim().split('\n').filter(Boolean).map(l=>JSON.parse(l));
    assert(firstCalls.filter(c=>c.args[0]==='volume'&&c.args[1]==='rm').every(c=>c.intentBeforeRm),'N3 every real delete has a durable intent before the effect');
    assert.equal(applied.code,0,'N3 exact real delete loop: '+applied.stdout+applied.stderr);
    assert.equal(receipt(f).state,'Completed');for(const n of f.targets)assert.equal(call(cli,['volume','inspect',n],true).code,1);
    preserve(f);
  } else {
    const g=f;proof(g);await ready(g);
    const fault={operation:g.op,name:g.targets[0],cut:cut==='no-intent'?'none':'kill-after-rm'};
    fs.writeFileSync(scope.root+'/fault.json',JSON.stringify(fault));
    const body='c1008_lock; c1609_require_ready_preview || exit 2\n'+legacySeed+'\n'+
      (cut==='no-intent'?'command '+q(cli)+' volume rm -- '+q(g.targets[0])+'; exit 0':effectBody());
    const first=await shell(g,body,'crash');
    fs.writeFileSync(scope.root+'/fault.json','{}');
    if(cut==='no-intent')assert.equal(first.code,0,'N3 unattributed removal reached the cut');
    else assert.notEqual(first.code,0,'N3 crash occurred after real rm');
    assert(!d('volume','ls','-q').split('\n').includes(g.targets[0]),'N3 target absent at the interruption');
    if(cut==='replacement')createVolume(g.targets[0],g.project,g.roles[0]);
    const resumeBody='c1008_lock; c1008_audit_readonly > "$CASE_DIR/preview-audit.out" || exit 2; c1609_load_volume_metadata; c1609_role_metadata || exit 2; c1609_state_credential_scan || exit 2; c1609_prepare_resume || exit 2; C1609_RESUME_VALIDATED=1\n'+
      'C1008_JOURNAL="$SERVER2_ROOT/recycle/$C1008_OPERATION.json"; C1008_RECORD="$(cat "$C1008_JOURNAL")"; C1008_ACTIVE=1; C1609_APPLY_ACTIVE=1\n'+effectBody();
    const resumed=await shell(g,resumeBody,'resume');
    if(cut==='after-rm'){
      assert.equal(resumed.code,0,'N3 resumes actual durable intent: '+resumed.stdout+resumed.stderr);
      const r=receipt(g);assert.equal(r.state,'Completed');assert.equal(r.effects.find(e=>e.name===g.targets[0]).result,'removed-observed');
    } else {
      assert.notEqual(resumed.code,0,'N3 replacement/unattributed absence refuse');
      for(const n of g.targets.slice(1))ownedVolume(n);
      if(cut==='replacement')ownedVolume(g.targets[0]);
    }
    preserve(g);
  }
  const calls=fs.readFileSync(scope.root+'/docker-calls.jsonl','utf8').slice(callOffset).trim().split('\n').filter(Boolean).map(l=>JSON.parse(l));
  const removes=calls.filter(c=>c.args[0]==='volume'&&c.args[1]==='rm');
  assert.equal(removes.length,cut==='no-intent'?0:cut==='replacement'?1:4);assert(removes.every(c=>c.args.length===4&&c.args[2]==='--'),'N3 only exact non-force deletion');
  assert(removes.every(c=>c.intentBeforeRm),'N3 every real delete has a durable intent');
}
async function shim() {
  load(rootArg());
  const args=argv.slice(argv.indexOf('--')+1),original=[...args];
  if(args[0]==='ps')args.push('--filter','label='+label+'='+scope.prefix);
  if(args[0]==='run')args.splice(1,0,'--label',label+'='+scope.prefix);
  let intentBeforeRm=null;
  if(args[0]==='volume'&&args[1]==='rm'){
    assert.equal(args[2],'--');for(const name of args.slice(3))ownedVolume(name);
    const factFile=scope.root+'/fault.json';
    const fault=fs.existsSync(factFile)?JSON.parse(fs.readFileSync(factFile)):{};
    const opFile=scope.root+'/current-operation.json';
    const operation=JSON.parse(fs.readFileSync(opFile));
    const record=JSON.parse(fs.readFileSync(operation.receipt));
    intentBeforeRm=record.intents?.some(i=>i.name===args[3]&&i.intent==='remove'&&i.result==='pending')===true;
    fs.appendFileSync(scope.root+'/docker-calls.jsonl',JSON.stringify({args:original,intentBeforeRm,operation:operation.op})+'\n');
    const r=call(cli,args,true);
    process.stdout.write(r.stdout);process.stderr.write(r.stderr);
    if(r.code===0&&fault.cut==='kill-after-rm'&&fault.operation===operation.op&&fault.name===args[3])process.kill(Number(process.env.C1609_CUT_PID),'SIGKILL');
    process.exit(r.code ?? 2);
  }
  if(args[0]==='run' && process.env.C1609_NATIVE_HIDE_CID==='1'){
    const at=args.indexOf('--cidfile');assert(at>0);args[at+1]+='.native-withheld';
    // Model client loss before CID publication; no signal proxy may perform
    // the production release's job on this adversarial path.
    args.splice(1,0,'--sig-proxy=false');
    fs.appendFileSync(scope.root+'/docker-calls.jsonl',JSON.stringify({args:['native-cid-cut'],withheldCid:true})+'\n');
  }
  if(['kill','rm'].includes(args[0]))fs.appendFileSync(scope.root+'/docker-calls.jsonl',JSON.stringify({args:original})+'\n');
  const child=cp.spawn(cli,args,{stdio:['inherit','inherit','inherit']});
  // Keep the owned CLI joined when GNU timeout signals this shim's process group.
  for (const signal of ['SIGTERM','SIGINT','SIGHUP']) process.on(signal,()=>{if(child.exitCode===null)child.kill(signal);});
  let captured=false;
  const cidAt=args.indexOf('--cidfile');
  const timer=setInterval(()=>{
    if(captured||cidAt<0)return;
    const file=args[cidAt+1];
    try {
      const id=fs.readFileSync(file,'utf8').trim();if(!/^[0-9a-f]{64}$/.test(id))return;
      const c=json('inspect',id)[0];assert.equal(c.Config.Labels[label],scope.prefix);
      fs.writeFileSync(scope.root+'/inspects/'+id+'.json',JSON.stringify(c));captured=true;
      call(cli,['exec','--user','1654:1654',id,'touch','/audit-scratch/n1-release'],true);
    } catch {}
  },20);
  const code=await new Promise((resolve,reject)=>{child.once('error',reject);child.once('close',resolve);});
  clearInterval(timer);process.exit(code ?? 2);
}
if(argv[0]==='--docker-shim')await shim();
else {
  for (const signal of ['SIGTERM','SIGINT','SIGHUP']) process.on(signal, () => {
    if (scope?.hostRoot && scope?.helper) { try { removeHostTree(scope.hostRoot); } catch {} }
    process.exit(143);
  });
  if(argv[0]==='--prepare'){
    try { await prepare(); }
    catch (e) {
      if (scope?.hostRoot && scope?.helper) { try { removeHostTree(scope.hostRoot); } catch {} }
      throw e;
    }
  } else {
  load(rootArg());
  if(argv[0]==='--cleanup'){
    scope.phase='teardown';
    // Each directory is created before the first Docker object in its world.
    const parent=scope.prefix;
    for(const world of fs.readdirSync(scope.root).filter(n=>/^w[0-9a-f]{8}$/.test(n))){
      scope.prefix=parent+world;
      const mark=['--filter','label='+label+'='+scope.prefix];
      const ids=d('ps','-aq','--no-trunc',...mark).split('\n').filter(Boolean);
      const names=d('volume','ls','-q',...mark).split('\n').filter(Boolean);
      if(ids.length||names.length)cleanupObjects(names,ids);
    }
    scope.prefix=parent;
    const mark=['--filter','label='+label+'='+parent];
    const ids=d('ps','-aq','--no-trunc',...mark).split('\n').filter(Boolean);
    if(scope.ownsHostRoot)rootRun('find '+q(scope.hostRoot)+' -xdev -depth -delete');
    if(ids.length)d('rm','-f','--',...ids);
    const images=()=>d('image','ls','--format','{{.Repository}}:{{.Tag}}',...mark).split('\n');
    if(images().includes(scope.image)){
      const image=json('image','inspect',scope.image)[0];if(scope.digest)assert.equal(image.Id,scope.digest);
      d('image','rm',scope.image);
    }
    assert(!images().includes(scope.image));
    assert.equal(d('ps','-aq',...mark),'');
    assert.equal(d('volume','ls','-q',...mark),'');
    console.log('C1609_NATIVE session cleanup=absent root='+scope.root);
  } else {
    assert.equal(argv[0],'--case');const id=argv[1];
    const cases={N1:n1,N2:n2,N2refs:n2refs,N3:n3,N3afterrm:f=>n3(f,'after-rm'),N3refusals:f=>n3(f,'replacement'),N3nointent:f=>n3(f,'no-intent')};
    assert(Object.hasOwn(cases,id));
    startWorld();
    scope.imageSource=scope.source;
    const f=fixture(id);let failure;
    caseFolder = f.host;
    // Update the shim's operation binding for every exact real source invocation.
    try {await cases[id](f);}
    catch(e){failure=e;console.error(e.stack);}
    finally {
      try { removeHostTree(f.host); }
      catch (e) { failure = failure || e; console.error(e.stack || e); }
      const leftovers=d('ps','-aq','--no-trunc','--filter','label='+label+'='+scope.prefix,'--filter','name=c1008-preview-'+f.op).split('\n').filter(Boolean);
      for(const id of leftovers){const c=json('inspect',id)[0];assert(c.Config.Labels['io.antiphon.preview-audit']?.startsWith(f.op+':'));fs.writeFileSync(scope.root+'/leftover-'+id+'.json',JSON.stringify(c));removeContainer(id);}
      cleanupObjects(f.names,f.ids);
    }
    fs.writeFileSync(scope.root+'/'+id+'-'+scope.source.slice(0,12)+'-'+f.stem+'.json',JSON.stringify({source:scope.source,imageSource:scope.imageSource,pc:process.env.C1609_NATIVE_PC||null,id,failure:failure?.message||null,phase:'case',cleanup:'absent',shims:['private project names','fixture-scoped complete Docker census','deterministic live status; Docker references real','owned root metadata namespace']},null,2));
    if(failure)process.exitCode=1;else console.log('C1609_NATIVE '+id+' passed cleanup=absent evidence='+scope.root+'/'+id+'-'+scope.source.slice(0,12)+'-'+f.stem+'.json');
  }
  }
}
