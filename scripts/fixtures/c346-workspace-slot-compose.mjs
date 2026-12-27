import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import cp from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { withComposeFixture } from './compose-fixture-root.mjs';

// Daemon-free acceptance: real Compose files, production wrappers and complete phase functions.
// Deployment side effects are replaced; seed_runner_checkout stops each phase AFTER its env write.
const repo = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
await withComposeFixture('c346-compose-', async root => {
const key = 'PhoneHome__WorkspaceSlots__Enabled';
const budgetKey = 'PhoneHome__WorkspaceSlots__PoolDiskBudgetGiB';
const source = fs.readFileSync(path.join(repo, 'scripts/c590-remote.sh'), 'utf8');
function extract(name) {
  const start = source.indexOf('\n' + name + '() {');
  assert.ok(start >= 0, 'missing production function ' + name);
  const end = source.indexOf('\n}', start);
  assert.ok(end > start);
  return source.slice(start + 1, end + 2);
}
const functions = ['stack_env_value', 'runner_workspace_slots_setting', 'runner_linux_compiler_policy', 'deployed_sha12',
  'broker_sha12', 'compose_host', 'compose_temp', 'case_deploy_parent', 'case_deploy_temp_runner']
  .map(extract).join('\n');
const env = { ...process.env, CHECKOUT: repo, CASE_DIR: root, SERVER2_ENV: root + '/stack.env',
  SERVER2_TEMP_ENV: root + '/stack.temp.env', HOST_PROJECT: 'antiphon-runner',
  TEMP_PROJECT: 'antiphon-runner-temp', SHA: 'a'.repeat(40), C604_SERVER_ORIGIN: 'http://fixture.invalid',
  DEPLOY_KEY: root + '/deploy-key', PHONE_HOME_SECRET: root + '/phone-home',
  CLAUDE_OAUTH_TOKEN_PATH: root + '/claude-token', GIT_IDENTITY_PATH: root + '/gitconfig',
  CODEX_HOME_PATH: root + '/codex', GITHUB_TOKEN_DIR_PATH: root + '/github-token',
  RUNNER_GROK_STORE_DIR: root + '/grok', RUNNER_GIT_USER_NAME: 'fixture',
  RUNNER_GIT_USER_EMAIL: 'fixture@example.invalid', FIXTURE_ROOT: root };
// Absence must be real: neither an inherited flag nor Compose's ambient file selection may mask it.
delete env[key];
delete env[budgetKey];
delete env.C1008_CONTEXT;
delete env.C1008_COMPOSE_DIR;
delete env.C1008_RESUME;
delete env.COMPOSE_FILE;
delete env.COMPOSE_ENV_FILES;
assert.equal(Object.hasOwn(env, key), false);
for (const name of ['deploy-key', 'phone-home', 'claude-token', 'gitconfig'])
  fs.writeFileSync(path.join(root, name), 'inert-fixture\n');
for (const name of ['codex', 'github-token', 'grok']) fs.mkdirSync(path.join(root, name));
const prelude = `set -euo pipefail
${functions}
write_result() { printf '%s\\n' "$2"; exit "$3"; }
`;
function bash(body, expected = 0) {
  const result = cp.spawnSync('bash', [], {input: prelude + body, env, cwd: repo,
    encoding: 'utf8', timeout: 30000});
  assert.equal(result.error, undefined);
  assert.equal(result.status, expected, result.stdout + result.stderr);
  return result.stdout;
}
const initial = 'SOURCE_SHA12=' + 'a'.repeat(12) + '\nBUILD_SLOTS_SHA12=' + 'a'.repeat(12) + '\n';
function save(file, value) {
  fs.writeFileSync(file, initial + (value === undefined ? '' : key + '=' + value + '\n'));
  assert.equal(fs.readFileSync(file, 'utf8').includes(key + '='), value !== undefined);
}
const phaseStubs = `
require_lane() { [ "$1" = host ]; }
ensure_checkout() { :; }
ensure_runner_boot_files() { :; }
retire_c590_leftovers() { :; }
build_server2_images() { :; }
c849_prepare() { :; }
c849_require_ready() { :; }
c849_budget_gate() { :; }
ensure_build_slots_broker() { :; }
c1008_record_recreated() { :; }
c1008_rollout_lock() { :; }
c849_no_temp_containers() { :; }
c1609_temp_retirement_clearable() { :; }
seed_runner_checkout() { exit 77; }
docker() {
  [ "$1:$2" = volume:inspect ] || exit 91
  printf '%s\\n' "$FIXTURE_ROOT"
}
sudo() {
  [ "$1:$2" = -n:test ] && return 0
  [ "$1:$2" = -n:df ] || exit 92
  printf 'Filesystem blocks used available capacity mount\\nfixture 99999999 0 99999999 0%% /\\n'
}
`;
let budgetCases = 0;
for (const [file, wrapper, phase, expected] of [
  [env.SERVER2_ENV, 'compose_host', 'case_deploy_parent', '200'],
  [env.SERVER2_TEMP_ENV, 'compose_temp', 'case_deploy_temp_runner', '64'],
]) {
  save(env.SERVER2_ENV, undefined);
  save(env.SERVER2_TEMP_ENV, undefined);
  fs.appendFileSync(env.SERVER2_ENV, budgetKey + '=200\n');
  for (const rewritten of [false, true]) {
    if (rewritten) {
      bash(phaseStubs + '\n' + phase + '\n', 77);
      assert.ok(fs.readFileSync(file, 'utf8').split('\n').includes(budgetKey + '=' + expected));
    }
    const model = JSON.parse(bash(wrapper + ' config --format json\n'));
    assert.equal(model.services['session-runner'].environment[budgetKey], expected);
    budgetCases++;
  }
}
console.log(`PASS budget-cases=${budgetCases}`);
let budgetRefusals = 0;
for (const value of ['0', '-1', '2147483648', '200\r', '200\n' + budgetKey + '=64']) {
  save(env.SERVER2_ENV, undefined);
  fs.appendFileSync(env.SERVER2_ENV, budgetKey + '=' + value + '\n');
  for (const action of ['compose_host', 'case_deploy_parent']) {
    const before = fs.readFileSync(env.SERVER2_ENV);
    assert.equal(bash(phaseStubs + '\n' + action + '\n', 2), 'RunnerWorkspaceSlotsSettingInvalid\n');
    assert.deepEqual(fs.readFileSync(env.SERVER2_ENV), before);
    budgetRefusals++;
  }
}
console.log(`PASS budget-refusals=${budgetRefusals}`);
// Refusals exercise the complete production phases and wrappers. Every boundary that could
// start/change anything leaves a marker and exits; checking the fixture tree catches writes too.
const malformed = [
  ['empty', key + '='],
  ['space-only', key + '= '],
  ['tab-only', key + '=\t'],
  ['leading-space-key', ' ' + key + '=true'],
  ['leading-tab-key', '\t' + key + '=true'],
  ['space-before-equals', key + ' =true'],
  ['tab-before-equals', key + '\t=true'],
  ['space-after-equals', key + '= true'],
  ['tab-after-equals', key + '=\ttrue'],
  ['trailing-space', key + '=true '],
  ['trailing-tab', key + '=false\t'],
  ['crlf', key + '=true\r'],
  ['uppercase-value', key + '=TRUE'],
  ['mixed-case-value', key + '=False'],
  ['lowercase-key', key.toLowerCase() + '=true'],
  ['mixed-case-key', 'phoneHome__WorkspaceSlots__Enabled=true'],
  ['export-prefix', 'export ' + key + '=true'],
  ['quoted-value', key + '="true"'],
  ['inline-comment', key + '=true # active assignment'],
  ['comment-without-space', key + '=true#active'],
  ['indented-duplicate', key + '=true\n ' + key + '=false'],
  ['tabbed-duplicate', key + '=true\n\t' + key + '=false'],
  ['spaced-duplicate', key + '=true\n' + key + ' =false'],
  ['comment-looking-duplicate', key + '=true\n' + key + '=false # active'],
  ['case-duplicate', key + '=true\n' + key.toUpperCase() + '=false'],
  ['same-value-duplicate', key + '=true\n' + key + '=true'],
  ['later-duplicate', key + '=true\nUNRELATED=false\n' + key + '=false'],
];
const invalid = [
  ['invalid-value', key + '=yes'],
  ['duplicate', key + '=true\n' + key + '=false'],
  ['shell-value', key + '=$(touch ' + root + '/injected)'],
  ...malformed,
];
function snapshot() {
  function entries(dir) {
    return fs.readdirSync(dir).sort().flatMap(name => {
      const file = path.join(dir, name);
      return fs.statSync(file).isDirectory() ? [[file, 'directory'], ...entries(file)] : [[file, fs.readFileSync(file)]];
    });
  }
  return entries(root);
}
const selectedShape = process.argv.find(arg => arg.startsWith('--refusal-case='))?.slice('--refusal-case='.length);
const selectedAction = process.argv.find(arg => arg.startsWith('--refusal-action='))?.slice('--refusal-action='.length);
assert.ok(!selectedShape || invalid.some(([shape]) => shape === selectedShape), 'unknown refusal case');
assert.ok(!selectedAction || ['compose_host', 'compose_temp', 'case_deploy_parent', 'case_deploy_temp_runner'].includes(selectedAction), 'unknown refusal action');
let attempts = 0;
let refusals = 0;
const failures = [];
for (const temp of [false, true]) {
  const file = temp ? env.SERVER2_TEMP_ENV : env.SERVER2_ENV;
  const other = temp ? env.SERVER2_ENV : env.SERVER2_TEMP_ENV;
  for (const [shape, assignment] of invalid) {
    if (selectedShape && shape !== selectedShape) continue;
    fs.writeFileSync(file, initial + assignment + '\n');
    save(other, 'true');
    for (const action of [temp ? 'compose_temp' : 'compose_host',
      temp ? 'case_deploy_temp_runner' : 'case_deploy_parent']) {
      if (selectedAction && action !== selectedAction) continue;
      attempts++;
      const before = snapshot();
      const effects = ['docker', 'sudo', 'ensure_checkout', 'ensure_runner_boot_files',
        'c1008_recycle', 'retire_c590_leftovers', 'build_server2_images', 'c849_prepare',
        'c849_require_ready', 'c849_budget_gate', 'ensure_build_slots_broker',
        'c1008_record_recreated', 'c1008_rollout_lock', 'c849_no_temp_containers',
        'c1609_temp_retirement_clearable', 'seed_runner_checkout']
        .map(name => `${name}() { printf '%s\\n' '${name}' >> "$FIXTURE_ROOT/side-effects"; exit 91; }`).join('\n');
      const result = cp.spawnSync('bash', [], {input: prelude +
        '\nrequire_lane() { [ "$1" = host ]; }\n' + effects + '\n' + action + ' config --format json\n',
        env, cwd: repo, encoding: 'utf8', timeout: 30000});
      try {
        assert.equal(result.error, undefined);
        assert.equal(result.status, 2, 'exact refusal exit code');
        assert.equal(result.stdout, 'RunnerWorkspaceSlotsSettingInvalid\n', 'exact refusal reason');
        assert.equal(result.stderr, '', 'no settings or diagnostics leaked');
        assert.deepEqual(snapshot(), before, 'refusal changed fixture files or started a side effect');
        refusals++;
        console.log(`PASS refusal ${action} ${shape}`);
      } catch (error) {
        failures.push(`${action} ${shape}: ${error.message}`);
        console.error(`FAIL refusal ${action} ${shape}: ${error.message}`);
        // Each diagnostic case owns its fixture state; remove only its known marker.
        if (fs.existsSync(root + '/side-effects')) fs.unlinkSync(root + '/side-effects');
      }
    }
  }
}
assert.equal(failures.length, 0, failures.join('\n'));
assert.ok(attempts > 0);
assert.equal(refusals, attempts);
console.log(selectedShape || selectedAction
  ? `PASS refusals=${refusals} selected-case=${selectedShape ?? '*'} selected-action=${selectedAction ?? '*'}`
  : `PASS refusals=${refusals} original-refusals=12 malformed-refusals=${malformed.length * 4}`);
if (process.argv.includes('--refusals-only') || selectedShape || selectedAction) return;
let matrices = 0;
for (const temp of [false, true]) {
  const file = temp ? env.SERVER2_TEMP_ENV : env.SERVER2_ENV;
  const other = temp ? env.SERVER2_ENV : env.SERVER2_TEMP_ENV;
  const wrapper = temp ? 'compose_temp' : 'compose_host';
  const phase = temp ? 'case_deploy_temp_runner' : 'case_deploy_parent';
  for (const value of [undefined, '', 'false', 'true']) {
    // Empty ambient interpolation is still false; an empty SAVED assignment is refused above.
    save(file, value === '' ? undefined : value);
    if (value === '') env[key] = ''; else delete env[key];
    fs.appendFileSync(file, '# ' + key + '=true\n  # ' + key + '=false\nUNRELATED=true\n');
    save(other, value === 'true' ? 'false' : 'true');
    const otherBytes = fs.readFileSync(other);
    const expected = value === 'true' ? 'true' : 'false';
    for (const rewritten of [false, true]) {
      if (rewritten) {
        bash(phaseStubs + '\n' + phase + '\n', 77);
        assert.match(fs.readFileSync(file, 'utf8'), new RegExp('^' + key + '=' + expected + '$', 'm'));
      }
      const model = JSON.parse(bash(wrapper + ' config --format json\n'));
      assert.equal(model.services['session-runner'].environment[key], expected);
      assert.equal(model.services['session-runner'].environment.PhoneHome__RunnerId,
        temp ? 'server2-temp' : 'server2');
      assert.deepEqual(fs.readFileSync(other), otherBytes, 'other project setting changed');
      matrices++;
      console.log(`PASS ${wrapper} input=${value === undefined ? 'absent' : JSON.stringify(value)} rewritten=${rewritten} rendered=${expected}`);
    }
  }
}
// Missing file also defaults false; no env file is sourced.
assert.equal(bash('runner_workspace_slots_setting "$FIXTURE_ROOT/nonexistent.env"\n').trim(), 'false');
save(env.SERVER2_ENV, undefined);
save(env.SERVER2_TEMP_ENV, undefined);
const current = JSON.parse(bash('compose_host config --format json\n'));
const oldPath = root + '/docker-compose.server2-runner.yml';
fs.writeFileSync(oldPath, cp.execFileSync('git', ['show',
  '303c2476acc3c26538b98717e01776d2385ca450:docker-compose.server2-runner.yml'], {cwd: repo}));
const base = JSON.parse(bash('C1008_COMPOSE_DIR="$FIXTURE_ROOT" compose_host config --format json\n'));
// CARD-1893 S1 adds the durable history path and the literal binding identity to the base
// session-runner, and CARD-1985 retired the S0 HistoryEnabled stop-gap with it. Every other
// environment line still has to match the historical render.
assert.equal(Object.hasOwn(current.services['session-runner'].environment,
  'SessionRunner__HostStats__HistoryEnabled'), false, 'CARD-1985: the S0 HistoryEnabled stop-gap is retired');
for (const [name, value] of Object.entries({
  SessionRunner__HostStats__HistoryPath: /^\/state\/host-load$/,
  SessionRunner__HostStats__PhysicalHostKey: /^server2$/,
  SessionRunner__HostStats__BindingRevision: /^1$/,
  SessionRunner__HostStats__SourceEpoch: /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/,
  SessionRunner__HostStats__AuthorityId: /^server2-build-slots$/,
})) {
  assert.match(current.services['session-runner'].environment[name] ?? '', value, 'CARD-1893 S1 ' + name);
  assert.equal(Object.hasOwn(base.services['session-runner'].environment, name), false);
  delete current.services['session-runner'].environment[name];
}
assert.equal(current.services['session-runner'].environment[key], 'false');
assert.equal(Object.hasOwn(base.services['session-runner'].environment, key), false);
delete current.services['session-runner'].environment[key];
assert.equal(current.services['session-runner'].environment[budgetKey], '64');
assert.equal(Object.hasOwn(base.services['session-runner'].environment, budgetKey), false);
delete current.services['session-runner'].environment[budgetKey];
// CARD-1906 adds a separately verified OFF setting; retain the historical slot-only comparison.
assert.equal(current.services['session-runner'].environment.ANTIPHON_LINUX_COMPILER_POLICY, '0');
delete current.services['session-runner'].environment.ANTIPHON_LINUX_COMPILER_POLICY;
// 86ca5d4de8 adds /tmp and / for per-volume disk alerts. e7c5d2f7d9 keeps scheduled
// slot execution off until stack.env opts in. The historical render has neither.
for (const [name, value] of Object.entries({
  PhoneHome__WorkspaceSlots__ScheduledExecute: 'false',
  SessionRunner__HostStats__Volumes__2: '/tmp',
  SessionRunner__HostStats__Volumes__3: '/',
})) {
  assert.equal(current.services['session-runner'].environment[name], value, name);
  assert.equal(Object.hasOwn(base.services['session-runner'].environment, name), false);
  delete current.services['session-runner'].environment[name];
}
assert.deepEqual(current, base, 'default render changed outside the new false flag');
assert.equal(matrices, 16);
console.log(`PASS matrices=16 refusals=${refusals} missing-file=1 base-equivalence=1`);

});
