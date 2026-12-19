import assert from 'node:assert/strict';
import {spawnSync} from 'node:child_process';
import {readFileSync} from 'node:fs';
import test from 'node:test';
import {fileURLToPath} from 'node:url';

test('the host renders the literal audit independently of caller variables', () => {
  const scripts = new URL('../', import.meta.url);
  const source = readFileSync(new URL('c590-remote.sh', scripts), 'utf8');
  const content = readFileSync(new URL('c1008-content-audit.sh', scripts), 'utf8').replace(/\n+$/, '');
  // Extract just the renderer. Never run the host entry or the rendered audit.
  const [renderer, template] = source.match(/^c1008_git_program\(\) \{.*?<<'C1008_GIT'\n([\s\S]*?)^C1008_GIT\n[\s\S]*?^\}/ms);
  const stub = template.match(/^# C1609_CONTENT_AUDIT_INSERT\n(?:.+\n){3}.+$/m)[0];
  const expected = template.replace(stub, () => content);
  const result = spawnSync('bash', ['-s'], {
    cwd: fileURLToPath(scripts), encoding: 'utf8', timeout: 30000,
    input: `set -euo pipefail
${renderer}
C1609_CONTENT_AUDIT_FILE=./c1008-content-audit.sh
declare -u before after
c1008_git_program
`
  });
  assert.ifError(result.error);
  assert.equal(result.status, 0, result.stderr);
  assert.ok(result.stdout === expected, 'the complete helper must match the literal splice byte for byte');
});
