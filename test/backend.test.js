'use strict';
// backend.js with mocked `vice` / `electron`: tool specs, root finding, text formatting.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('fs');
const os = require('os');
const path = require('path');
const Module = require('module');

const root = fs.mkdtempSync(path.join(os.tmpdir(), 'vice-roslyn-backend-'));
const storage = {};
const vice = {
  moduleId: 'roslyn',
  dataDir: path.join(root, 'data'),
  ui: { send: () => {} },
  storage: { get: (k, f) => (k in storage ? JSON.parse(JSON.stringify(storage[k])) : f), set: (k, v) => (storage[k] = JSON.parse(JSON.stringify(v))) },
  log: () => {},
  exports: { handle: () => {} },
  modules: { isAvailable: () => false, call: async () => {} },
  sessions: { get: async () => null },
  on: () => {},
};
const electron = { app: { on: () => {} }, ipcMain: { handle: () => {} }, dialog: {} };
const origLoad = Module._load;
Module._load = function (request, parent, isMain) {
  if (request === 'vice') return vice;
  if (request === 'electron') return electron;
  return origLoad.call(this, request, parent, isMain);
};
const { TOOLS } = require('../backend');
const fmt = require('../lib/format');
const { findRoot } = require('../lib/roots');

test('tool specs pass the Agent Tools rules and stay cheap', () => {
  const NAME_RE = /^[a-zA-Z0-9_-]{1,64}$/;
  let tokens = 0;
  for (const t of TOOLS) {
    assert.match(`roslyn_${t.name}`, NAME_RE);
    assert.equal(t.inputSchema.type, 'object');
    assert.ok(t.description.length > 40 && t.description.length <= 2000);
    assert.ok(JSON.stringify(t.inputSchema).length < 20000);
    tokens += Math.ceil(JSON.stringify({ name: `roslyn_${t.name}`, description: t.description, inputSchema: t.inputSchema }).length / 4) + 8;
  }
  assert.ok(TOOLS.length <= 18);
  assert.ok(tokens < 3600, `all tools cost about ${tokens} tokens`);
});

test('findRoot: the solution folder above or the git root', () => {
  const repo = path.join(root, 'repo');
  fs.mkdirSync(path.join(repo, '.git'), { recursive: true });
  fs.mkdirSync(path.join(repo, 'unity', 'Assets', 'Scripts'), { recursive: true });
  fs.writeFileSync(path.join(repo, 'unity', 'unity.sln'), '');
  assert.equal(findRoot(path.join(repo, 'unity', 'Assets', 'Scripts')), repo);
  const loose = path.join(root, 'loose', 'a');
  fs.mkdirSync(loose, { recursive: true });
  fs.writeFileSync(path.join(root, 'loose', 'x.sln'), '');
  assert.equal(findRoot(loose), path.join(root, 'loose'));
  assert.equal(findRoot(os.tmpdir() === root ? path.join(root, 'none') : path.join(root, 'data')), null);
});

test('refs are grouped by file and say what was left out', () => {
  const text = fmt.refs({
    display: 'Economy.TrySpend (2 overloads)',
    total: 3,
    files: 2,
    byKind: { call: 3 },
    byProject: { Shop: 3 },
    via: ['IWallet.TrySpend(long)'],
    truncated: true,
    topFiles: [{ file: 'a.cs', n: 2 }],
    items: [
      { file: 'a.cs', line: 3, kind: 'call', from: 'A.X()' },
      { file: 'a.cs', line: 9, kind: 'call', from: 'A.Y()', via: 'IWallet.TrySpend(long)' },
    ],
  });
  assert.match(text, /^Economy.TrySpend \(2 overloads\): 3 references in 2 files \(call 3\)/);
  assert.equal(text.split('\n').filter((l) => l === 'a.cs').length, 1);
  assert.match(text, /\(via IWallet.TrySpend\(long\)\)/);
  assert.match(text, /\+1 more/);
});

test('body keeps line numbers the way Read shows them', () => {
  const text = fmt.body({ display: 'A.B()', id: 'M:A.B', parts: [{ file: 'a.cs', start: 10, end: 11, more: 5, text: 'void B()\n{' }] });
  assert.match(text, /^10\tvoid B\(\)$/m);
  assert.match(text, /^11\t\{$/m);
  assert.match(text, /pass from=12/);
});

test('ambiguous answers list the ids to pick from', () => {
  const err = Object.assign(new Error('"Economy.TrySpend" matches 2 symbols'), {
    code: 'ambiguous',
    candidates: [
      { kind: 'method', display: 'Economy.TrySpend(long)', file: 'e.cs', line: 3, id: 'M:Economy.TrySpend(System.Int64)' },
      { kind: 'method', display: 'Economy.TrySpend(int, long)', file: 'e.cs', line: 9, id: 'M:Economy.TrySpend(System.Int32,System.Int64)' },
    ],
  });
  const text = fmt.ambiguous(err);
  assert.match(text, /Pass one id/);
  assert.match(text, /id M:Economy.TrySpend\(System.Int32,System.Int64\)/);
});

test('git: changed .cs files with both versions, and commits per file', async () => {
  const { gitDiffFiles, gitChurn } = require('../lib/roots');
  const { execFileSync } = require('child_process');
  const repo = path.join(root, 'gitrepo');
  fs.mkdirSync(path.join(repo, 'src'), { recursive: true });
  const git = (...a) => execFileSync('git', ['-C', repo, '-c', 'user.name=t', '-c', 'user.email=t@t', ...a], { windowsHide: true, stdio: 'pipe' });
  git('init', '-q');
  fs.writeFileSync(path.join(repo, 'src', 'A.cs'), 'class A { void F() {} }\n');
  fs.writeFileSync(path.join(repo, 'src', 'Gone.cs'), 'class Gone {}\n');
  fs.writeFileSync(path.join(repo, 'notes.txt'), 'x\n');
  git('add', '-A');
  git('commit', '-q', '-m', 'one');
  fs.writeFileSync(path.join(repo, 'src', 'A.cs'), 'class A { void F() { int x = 1; } }\n');
  fs.rmSync(path.join(repo, 'src', 'Gone.cs'));
  fs.writeFileSync(path.join(repo, 'src', 'New.cs'), 'class New {}\n');
  fs.writeFileSync(path.join(repo, 'notes.txt'), 'y\n');
  const files = await gitDiffFiles(repo, 'HEAD');
  const by = Object.fromEntries(files.map((f) => [f.path, f]));
  assert.deepEqual(Object.keys(by).sort(), ['src/A.cs', 'src/Gone.cs', 'src/New.cs']);
  assert.equal(by['src/A.cs'].status, 'M');
  assert.match(by['src/A.cs'].old, /void F\(\) \{\}/);
  assert.match(by['src/A.cs'].new, /int x = 1/);
  assert.equal(by['src/Gone.cs'].status, 'D');
  assert.equal(by['src/Gone.cs'].new, null);
  assert.equal(by['src/New.cs'].status, 'A');
  await assert.rejects(gitDiffFiles(repo, 'no-such-branch'), /does not know/);
  const churn = await gitChurn(repo, 90);
  assert.deepEqual(churn, { 'src/A.cs': 1, 'src/Gone.cs': 1 });
});
