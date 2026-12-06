// Run from the repository root against the unchanged planner sources of the recorded master.
import { execFileSync, spawnSync } from 'node:child_process';
import { mkdtempSync, mkdirSync, readFileSync, rmSync, utimesSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';

const master = 'dc173a27f9022d51ac95846c06a72d5132aa2a0d';
const plannerInputs = ['scripts/lib/Antiphon.Nightly', 'scripts/lib/Antiphon.Scripts'];
execFileSync('git', ['diff', '--exit-code', master, '--', ...plannerInputs], { stdio: 'inherit' });
const oldSha = execFileSync('git', ['rev-parse', `${master}^`], { encoding: 'utf8' }).trim();
const passedSha = execFileSync('git', ['rev-parse', `${oldSha}^`], { encoding: 'utf8' }).trim();
const root = mkdtempSync(join(tmpdir(), 'c2301-master-'));
const output = join(root, 'plan');
const time = '2026-12-05T10:00:00Z';
const json = JSON.stringify;
const clazz = 'Fixture.ReaderTests';
const groups = ['g-failed', 'g-passed', 'g-carried'].map(chunk => ({
    chunk, classes: [chunk === 'g-carried' ? 'Fixture.CarryTests' : clazz], plannedTestIds: [chunk],
}));
const trx = (id, outcome, finish) => `<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
<Times start="${time}" finish="${finish}"/>
<ResultSummary outcome="${outcome === 'Passed' ? 'Completed' : 'Failed'}"><Counters total="1" executed="1"/></ResultSummary>
<TestDefinitions><UnitTest id="${id}"><TestMethod className="${clazz}" name="Read"/></UnitTest></TestDefinitions>
<Results><UnitTestResult testId="${id}" outcome="${outcome}"/></Results></TestRun>`;
const inputs = {
    'run/owner.json': json({ runId: 'rc-stopped', candidateId: 'rc-fixture', sha: oldSha, startedAt: time }),
    'run/groups-planned-antiphon.json': json({ version: 1, runId: 'rc-stopped', attempt: '2', suite: 'antiphon', sourceDigest: oldSha, groups }),
    'run/antiphon-g-failed.trx': trx('g-failed', 'Failed', '2026-12-05T10:01:00Z'),
    'run/antiphon-g-passed.trx': trx('g-passed', 'Passed', '2026-12-05T10:02:00Z'),
    'impact.json': json({ ok: true, mode: 'release-uncapped', schema: 1, complete: true, classes: [], filters: [], owed: [] }),
    'carry.json': json({ format: 'antiphon-qualification-restart-carry-v1', sha: oldSha, sourceRunId: 'rc-earlier',
        chunks: [{ suite: 'antiphon', chunk: 'g-earlier', classes: ['CarryTests'], passedSha }] }),
};

try {
    mkdirSync(join(root, 'run'));
    for (const [name, contents] of Object.entries(inputs)) {
        const path = join(root, name);
        writeFileSync(path, contents);
        utimesSync(path, new Date(time), new Date(time));
    }
    const result = spawnSync('scripts/antiphon', ['qualification-plan-restart', '--stopped-run-directory', join(root, 'run'),
        '--old-sha', oldSha, '--new-sha', master, '--repo', resolve('.'), '--impacted', join(root, 'impact.json'),
        '--carry', join(root, 'carry.json'), '--output-directory', output], { encoding: 'utf8' });
    if (result.error || result.status !== 0 || result.stderr || !result.stdout.startsWith('RESTART stopped=rc-stopped ')) {
        throw new Error(`planner capture failed (${result.status}): ${result.error ?? ''}\n${result.stdout}\n${result.stderr}`);
    }
    const files = Object.fromEntries(['restart-summary.txt', 'restart-selection.json', 'restart-carry.json', 'prior-failures-seed.json']
        .map(name => [name, readFileSync(join(output, name), 'utf8')]));
    const golden = { master, oldSha, inputMtime: time, output, inputs, exitCode: result.status, stdout: result.stdout, stderr: result.stderr, files };
    writeFileSync('scripts/fixtures/nightly/restart-planner/master.json', json(golden, null, 2) + '\n');
} finally {
    rmSync(root, { recursive: true });
}
