'use strict';
// End to end: builds the Roslyn service, loads the fixture solution (a copy in temp) and asks it things.
// Needs the .NET 10+ SDK. The first run builds the service (about a minute); later runs reuse it.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('fs');
const os = require('os');
const path = require('path');
const { execFileSync } = require('child_process');
const { ensureBuilt, CodeServer } = require('../lib/server');

process.env.CODEINTEL_TRIM_SECONDS = '3'; // idle trim after 3 s instead of 90 (the suite also runs across trims)
const BUILD_DIR = path.join(os.tmpdir(), 'vice-roslyn-test-build');
const work = fs.mkdtempSync(path.join(os.tmpdir(), 'vice-roslyn-fixture-'));
const root = path.join(work, 'Shop');
fs.cpSync(path.join(__dirname, 'fixture'), root, { recursive: true });
const cacheDir = path.join(work, 'cache');

let server;
let dll;

function start() {
  const s = new CodeServer({ dll, root, cacheDir });
  const events = [];
  s.on('event', (e) => events.push(e));
  s.events = events;
  s.start();
  return s;
}

const q = (method, params = {}) => server.call(method, { wait: 300_000, ...params }, 400_000);
const write = (rel, text) => fs.writeFileSync(path.join(root, rel), text);
const read = (rel) => fs.readFileSync(path.join(root, rel), 'utf8');

test.before(async () => {
  execFileSync('dotnet', ['restore', path.join(root, 'Shop.sln'), '-v:q', '-nologo'], { windowsHide: true, stdio: 'ignore' });
  dll = await ensureBuilt(BUILD_DIR);
  server = start();
}, { timeout: 15 * 60_000 });

test.after(() => {
  if (server) server.stop();
});

test('loads the solution and finds symbols by name', { timeout: 10 * 60_000 }, async () => {
  const r = await q('find', { query: 'Economy' });
  assert.equal(r.items[0].id, 'T:Shop.Economy');
  assert.equal(r.items[0].file, 'src/Shop/Economy.cs');
  const humps = await q('find', { query: 'IW' });
  assert.ok(humps.items.some((s) => s.id === 'T:Shop.IWallet'));
  const st = await server.call('status');
  assert.equal(st.state, 'ready');
  assert.deepEqual(st.projects.map((p) => p.name).sort(), ['Shop', 'Shop.Tests']);
});

test('info: summary, members merged, usage counts', async () => {
  const r = await q('info', { symbol: 'Economy' });
  assert.equal(r.summary, "The player's money.");
  assert.ok(r.bases.includes('IWallet'));
  assert.ok(r.members.items.some((m) => m.display.startsWith('TrySpend(long)')));
  assert.ok(r.usedBy.create >= 2);
});

test('body returns one member only, with its line numbers', async () => {
  const r = await q('body', { symbol: 'Economy.Affords' });
  assert.equal(r.parts.length, 1);
  assert.match(r.parts[0].text, /Money >= amount/);
  assert.doesNotMatch(r.parts[0].text, /TrySpend/);
});

test('refs: a name with overloads means all of them; calls through the interface count', async () => {
  const r = await q('refs', { symbol: 'Economy.TrySpend' });
  assert.ok(r.ids && r.ids.length === 2, 'both overloads');
  const viaInterface = r.items.find((i) => i.from.startsWith('Cart.Buy'));
  assert.ok(viaInterface, 'Cart.Buy calls IWallet.TrySpend, which Economy.TrySpend implements');
  assert.equal(viaInterface.via, 'IWallet.TrySpend(long)');
});

test('refs: reads and writes of a field are told apart', async () => {
  const r = await q('refs', { symbol: 'F:Shop.Economy.Money' });
  const writes = r.items.filter((i) => i.kind === 'write').map((i) => i.from);
  const reads = r.items.filter((i) => i.kind === 'read').map((i) => i.from);
  assert.ok(writes.some((f) => f.startsWith('Economy.TrySpend(long)')), 'Money -= amount');
  assert.ok(writes.some((f) => f.startsWith('CartTests.BuyingSpends')), 'object initializer');
  assert.ok(reads.some((f) => f.startsWith('Economy.Affords')));
  assert.ok(reads.some((f) => f.startsWith('Store.Report')));
  const onlyWrites = await q('refs', { symbol: 'F:Shop.Economy.Money', kind: 'write' });
  assert.equal(onlyWrites.total, writes.length);
});

test('calls in and out', async () => {
  const up = await q('calls', { symbol: 'M:Shop.Economy.TrySpend(System.Int64)~System.Boolean', direction: 'in', depth: 3 });
  const names = up.items.map((i) => i.display);
  assert.ok(names.some((n) => n.startsWith('Cart.Buy')));
  assert.ok(names.some((n) => n.startsWith('CartTests.BuyingSpends')));
  const down = await q('calls', { symbol: 'Store.Open', direction: 'out' });
  assert.ok(down.items.some((i) => i.display.startsWith('Cart.Cart(')));
});

test('impact names the tests that cover a change', async () => {
  const r = await q('impact', { symbols: ['M:Shop.Economy.TrySpend(System.Int64)~System.Boolean'] });
  assert.equal(r.noTests, false);
  const run = r.testRuns.find((t) => t.project === 'Shop.Tests');
  assert.ok(run, 'Shop.Tests');
  assert.match(run.command, /dotnet test .*Shop\.Tests\.csproj.*BuyingSpends/);
  assert.doesNotMatch(run.command, /ReportAddsUp/);
});

test('fence: inside, border, interface dispatch', async () => {
  const r = await q('fence', { entries: ['Cart.Buy'] });
  const inside = r.insideFileList;
  assert.ok(inside.includes('src/Shop/Economy.cs'), 'reaches Economy.TrySpend through IWallet');
  assert.ok(r.borderIn.some((b) => b.file === 'tests/Shop.Tests/CartTests.cs' && b.test));
  assert.ok(r.metrics.insideSymbols >= 3);
  const scoped = await q('fence', { entries: ['Cart.Buy'], stop: ['Shop.Economy'] });
  assert.ok(!scoped.inside.some((f) => f.types.includes('Economy')), 'no Economy member inside');
  assert.ok(scoped.borderOut.some((b) => b.type === 'Economy' && /stop/.test(b.reason)));
});

test('diagnostics: compiler errors of one file', async () => {
  write('src/Shop/Broken.cs', 'namespace Shop;\npublic static class Broken { public static int X() => Missing(); }\n');
  await q('update', { files: [path.join(root, 'src/Shop/Broken.cs')] });
  const r = await q('diagnostics', { file: 'src/Shop/Broken.cs' });
  assert.ok(r.items.some((d) => d.code === 'CS0103'));
  fs.rmSync(path.join(root, 'src/Shop/Broken.cs'));
  await q('update', { files: [path.join(root, 'src/Shop/Broken.cs')] });
  const gone = await q('find', { query: 'Broken' });
  assert.equal(gone.total, 0);
});

test('outline: a file as types and members with size, branches and uses', async () => {
  const r = await q('outline', { file: 'src/Shop/Economy.cs' });
  const eco = r.types.find((t) => t.display === 'Economy');
  assert.ok(eco.bases.length === 0 || !eco.bases.includes('System.Object'));
  const spend = eco.members.find((m) => m.name === 'TrySpend(long)');
  assert.equal(spend.cx, 2);
  assert.ok(spend.uses >= 1);
  assert.match(spend.mods, /public/);
  const byType = await q('outline', { symbol: 'Ticker' });
  assert.deepEqual(byType.bases, ['UnityEngine.MonoBehaviour', 'UnityEngine.Behaviour', 'UnityEngine.Component', 'UnityEngine.Object']);
});

test('hierarchy: up through the bases, down to implementations', async () => {
  const down = await q('hierarchy', { symbol: 'IWallet' });
  assert.ok(down.down.some((d) => d.display === 'Economy' && d.how === 'implement'));
  const up = await q('hierarchy', { symbol: 'Ticker' });
  assert.deepEqual(up.up.map((u) => u.display), ['MonoBehaviour', 'Behaviour', 'Component', 'Object']);
});

test('unused: dead code, write-only fields, Unity and interface members spared', async () => {
  const r = await q('unused', { limit: 200 });
  const names = r.unused.map((u) => u.display);
  assert.ok(names.includes('Ticker.Forgotten()'), 'a private method nobody calls');
  assert.ok(names.includes('Drift'), 'a whole type nobody uses');
  assert.ok(!names.some((n) => /Update|Dispose|TrySpend\(long\)$|^Economy$|^Ticker$/.test(n)), names.join(', '));
  assert.ok(r.writeOnly.some((w) => w.display === 'Pool._written'));
  assert.ok(r.maybe.some((m) => m.display === 'Ticker.OnButton()' && /Inspector/.test(m.why)));
  assert.ok(![...r.unused, ...r.maybe, ...r.writeOnly].some((u) => u.display === 'Ticker.Speed'), 'read in a lambda: used');
});

test('hotspots: complexity, size and dependents', async () => {
  const r = await q('hotspots', { limit: 5, churn: { 'src/Shop/Economy.cs': 3 } });
  assert.ok(r.complex.some((x) => x.display.startsWith('Economy.TrySpend')));
  assert.equal(r.churnUsed, true);
  assert.equal(r.hotFiles.find((f) => f.file === 'src/Shop/Economy.cs').commits, 3);
});

test('hotpaths: what runs every frame and what it costs', async () => {
  const r = await q('hotpaths', {});
  assert.deepEqual(r.roots, ['Ticker.Update()']);
  const step = r.methods.find((m) => m.display === 'Ticker.Step()');
  assert.equal(step.chain, 'Ticker.Update() → Ticker.Step()');
  const what = step.issues.map((i) => i.what).join(' | ');
  assert.match(what, /LINQ Where/);
  assert.match(what, /closure capturing this/);
  assert.match(what, /string concatenation/);
  assert.match(what, /Component\.GetComponent/);
  assert.match(what, /logging every frame/);
  assert.doesNotMatch(what, /new List/, 'a lazy init under == null runs once');
  const custom = await q('hotpaths', { from: ['Cart.Buy'] });
  assert.deepEqual(custom.roots, ['Cart.Buy(long)']);
});

test('rules: forbidden types in a part of the code', async () => {
  const r = await q('rules', { rules: [{ name: 'no float in the game', in: ['Shop.Game'], forbid: ['float'] }, { name: 'shop stays out of the engine', in: ['src/Shop/Cart.cs'], forbid: ['UnityEngine'] }] });
  const [floats, engine] = r.rules;
  assert.equal(floats.total, 1, 'one hit per line: return type, parameter and literal are on one line');
  assert.ok(floats.items.every((i) => i.file === 'src/Shop/Game.cs' && i.used === 'System.Single'));
  assert.ok(floats.items.some((i) => i.in === 'Drift.Half(float)'));
  assert.equal(engine.total, 0);
});

test('diff: member by member, with what it reaches', async () => {
  const old = read('src/Shop/Cart.cs');
  const now = old.replace('Items++;', 'Items += 1;').replace('public static long Report(Economy e)', 'public static long Report(Economy e, int bonus)').replace('public int Items;', 'public int Items;\n\n    public void Clear() => Items = 0;');
  const r = await q('diff', { base: 'HEAD', files: [{ path: 'src/Shop/Cart.cs', status: 'M', old, new: now }] });
  const f = r.files[0];
  assert.deepEqual(f.body.map((x) => x.display), ['Shop.Cart.Buy(long)']);
  assert.deepEqual(f.added.map((x) => x.display), ['Shop.Cart.Clear()']);
  assert.equal(f.signature[0].display, 'Shop.Store.Report(Economy,int)');
  assert.ok(r.impact && r.impact.tests >= 1);
  const same = await q('diff', { base: 'HEAD', files: [{ path: 'src/Shop/Cart.cs', status: 'M', old, new: old.replace('Items++;', 'Items++;   // comment') }] });
  assert.equal(same.filesTotal, 0, 'comments and spaces are not changes');
});

test('map and neighborhood', async () => {
  const p = await q('map', { level: 'projects' });
  const shop = p.nodes.find((n) => n.key === 'Shop');
  assert.ok(shop && shop.usedBy > 0);
  assert.ok(p.edges.some((e) => e.from === 'Shop.Tests' && e.to === 'Shop'));
  const t = await q('map', { level: 'types', project: 'Shop', folder: 'src/Shop' });
  assert.ok(t.edges.some((e) => e.from === 'T:Shop.Cart' && e.to === 'T:Shop.IWallet'));
  const n = await q('neighborhood', { symbol: 'Cart.Buy' });
  assert.ok(n.nodes.some((x) => x.role === 'out' && x.display.startsWith('IWallet.TrySpend')));
  assert.ok(n.nodes.some((x) => x.role === 'in' && x.isTest));
});

test('edits on disk are picked up by the watcher', { timeout: 60_000 }, async () => {
  const before = (await q('refs', { symbol: 'Economy.Affords' })).total;
  write('src/Shop/Cart.cs', read('src/Shop/Cart.cs').replace('public static long Report', 'public static bool Rich(Economy e) => e.Affords(1000);\n\n    public static long Report'));
  let after = before;
  for (let i = 0; i < 40 && after === before; i++) {
    await new Promise((r) => setTimeout(r, 250));
    after = (await q('refs', { symbol: 'Economy.Affords' })).total;
  }
  assert.equal(after, before + 1);
});

test('rename: preview writes nothing, apply renames everywhere', async () => {
  const preview = await q('rename', { symbol: 'Economy.Affords', newName: 'CanAfford' });
  assert.equal(preview.applied, false);
  assert.ok(preview.totalEdits >= 2);
  assert.match(read('src/Shop/Economy.cs'), /Affords/);
  const done = await q('rename', { symbol: 'Economy.Affords', newName: 'CanAfford', apply: true });
  assert.equal(done.applied, true);
  assert.match(read('src/Shop/Economy.cs'), /public bool CanAfford\(long amount\)/);
  assert.match(read('src/Shop/Cart.cs'), /e\.CanAfford\(1000\)/);
  const r = await q('find', { query: 'CanAfford' });
  assert.equal(r.total, 1);
  const clash = await q('rename', { symbol: 'Economy.CanAfford', newName: 'Money' });
  assert.ok(clash.newErrors.length > 0, 'a clash with the field is reported');
});

test('unknown and ambiguous symbols are errors, never guesses', async () => {
  await assert.rejects(q('info', { symbol: 'NoSuchThing' }), /No symbol matches/);
  await assert.rejects(q('body', { symbol: 'Economy.TrySpend' }), (err) => err.code === 'ambiguous' && err.candidates.length === 2);
});

test('idle: compilations are dropped, answers stay the same, added files survive', { timeout: 60_000 }, async () => {
  write('src/Shop/Late.cs', 'namespace Shop;\npublic static class Late { public static long Half(Economy e) => e.Money / 2; }\n');
  await q('update', { files: [path.join(root, 'src/Shop/Late.cs')] });
  const before = await q('diagnostics', { file: 'src/Shop/Late.cs' });
  assert.ok((await q('status')).compiledProjects > 0);
  const t0 = Date.now();
  while ((await server.call('status')).compiledProjects > 0) {
    assert.ok(Date.now() - t0 < 20_000, 'trimmed within 20 s');
    await new Promise((r) => setTimeout(r, 500));
  }
  const after = await q('diagnostics', { file: 'src/Shop/Late.cs' });
  assert.deepEqual(after.items, before.items);
  assert.equal((await q('refs', { symbol: 'F:Shop.Economy.Money', file: 'Late.cs' })).total, 1);
  fs.rmSync(path.join(root, 'src/Shop/Late.cs'));
  await q('update', { files: [path.join(root, 'src/Shop/Late.cs')] });
});

test('a restart loads the saved index and re-reads only what changed', { timeout: 5 * 60_000 }, async () => {
  server.stop();
  await new Promise((r) => server.once('exit', r));
  write('src/Shop/Extra.cs', 'namespace Shop;\npublic static class Extra { public static long Twice(Economy e) => e.Money * 2; }\n');
  server = start();
  const r = await q('find', { query: 'Twice' });
  assert.equal(r.total, 1);
  const ready = server.events.find((e) => e.event === 'ready');
  assert.equal(ready.savedIndex, true);
  assert.equal(ready.refreshed, 1);
  const money = await q('refs', { symbol: 'F:Shop.Economy.Money', file: 'Extra.cs' });
  assert.equal(money.total, 1);
});
