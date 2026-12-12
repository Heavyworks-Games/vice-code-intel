'use strict';
// A library compiled twice: for net10 (its own project) and for netstandard (a Unity-style copy of the same files),
// with a netstandard user of the copy. The user must compile against its own .NET: bound to the net10 copy,
// ReadOnlySpan<int> would come from System.Runtime 10, not netstandard, and `Submit(new[] {...})` would not compile.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('fs');
const os = require('os');
const path = require('path');
const { execFileSync } = require('child_process');
const { ensureBuilt, CodeServer } = require('../lib/server');

const BUILD_DIR = path.join(os.tmpdir(), 'vice-roslyn-test-build');
const work = fs.mkdtempSync(path.join(os.tmpdir(), 'vice-roslyn-mirror-'));
const root = path.join(work, 'Mirror');
fs.cpSync(path.join(__dirname, 'fixture-mirror'), root, { recursive: true });

let server;
const q = (method, params = {}) => server.call(method, { wait: 300_000, ...params }, 400_000);

test.before(async () => {
  // per project: a solution without configurations restores nothing, and netstandard needs its restored reference pack
  for (const p of ['Lib/Lib.csproj', 'Lib.Unity/Lib.Unity.csproj', 'Game/Game.csproj', 'Pack/Pack.csproj']) execFileSync('dotnet', ['restore', path.join(root, p), '-v:q', '-nologo'], { windowsHide: true, stdio: 'ignore' });
  // the Unity-Editor-style project references netstandard 2.0's netstandard.dll by path, as Unity's csproj files do
  const assets = JSON.parse(fs.readFileSync(path.join(root, 'Pack', 'obj', 'project.assets.json'), 'utf8'));
  const dll20 = path.join(Object.keys(assets.packageFolders)[0], 'netstandard.library', '2.0.3', 'build', 'netstandard2.0', 'ref', 'netstandard.dll');
  const editor = path.join(root, 'Unity', 'Editor.csproj');
  fs.writeFileSync(editor, fs.readFileSync(editor, 'utf8').replace('__NETSTANDARD20__', dll20));
  const dll = await ensureBuilt(BUILD_DIR);
  server = new CodeServer({ dll, root, cacheDir: path.join(work, 'cache') });
  server.start();
}, { timeout: 15 * 60_000 });

test.after(() => {
  if (server) server.stop();
});

test('the copy is kept for its users, and its symbols are read once', { timeout: 10 * 60_000 }, async () => {
  const bus = await q('find', { query: 'Bus' });
  assert.equal(bus.total, 1, 'one Bus, not one per copy');
  assert.equal(bus.items[0].project, 'Lib');
  const st = await q('status');
  const copy = st.projects.find((p) => p.name === 'Lib.Unity');
  assert.equal(copy.shadowOf, 'Lib');
  assert.match(copy.net, /netstandard/);
  const lib = st.projects.find((p) => p.name === 'Lib');
  assert.match(lib.net, /^net\d+/);
  assert.equal(copy.files, lib.files, "the copy's stale csproj list is replaced by the library's files");
  assert.ok(st.notes.some((n) => /Lib\.Unity\.csproj .* is kept for its users/.test(n)), st.notes.join('\n'));
});

test('the user compiles against its own .NET: no false errors', async () => {
  const d = await q('diagnostics', { project: 'Game', severity: 'error' });
  assert.equal(d.total, 0, JSON.stringify(d.items));
});

test('a Unity Editor assembly (another core library folder) also uses the copy', async () => {
  const d = await q('diagnostics', { project: 'Editor', severity: 'error' });
  assert.equal(d.total, 0, JSON.stringify(d.items));
  const st = await q('status');
  assert.deepEqual(st.projects.find((p) => p.name === 'Editor').refs, ['Lib.Unity']);
  assert.ok(st.notes.some((n) => /Unity Editor: csproj is stale \(1 new, 0 deleted files\): using its package's \.asmdef folder/.test(n)), st.notes.join('\n'));
});

test("Unity's csproj keeps its own settings: the repository's Directory.Build.props does not make warnings errors", async () => {
  const d = await q('diagnostics', { project: 'Editor', severity: 'warning' });
  assert.ok(d.items.some((i) => i.code === 'CS8602' && i.severity === 'warning'), JSON.stringify(d.items));
});

test('uses from the user still reach the one symbol', async () => {
  const r = await q('refs', { symbol: 'Bus.Submit' });
  assert.ok(r.items.some((i) => i.file === 'Game/Player.cs' && i.from.startsWith('Player.Go')));
  assert.equal(r.items.find((i) => i.file === 'Game/Player.cs').use, 'returned');
  const road = await q('refs', { symbol: 'F:Lib.Road.Size' });
  assert.ok(road.items.some((i) => i.from.startsWith('Player.Size')));
});

test('info shows where an outside type comes from, per project', async () => {
  const r = await q('info', { symbol: 'System.ReadOnlySpan' });
  const span = r.items[0];
  const asm = span.from.map((f) => f.assembly).join(' | ');
  assert.match(asm, /System\.Runtime/);
  assert.match(asm, /netstandard/);
  assert.ok(span.from.length >= 2, 'net10 and netstandard give different ReadOnlySpan types');
});
