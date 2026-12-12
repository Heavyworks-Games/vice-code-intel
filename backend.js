'use strict';
// Roslyn C# for Vice: C# code questions answered by the compiler (Roslyn), for agents and in a tab.
// The Roslyn service starts on first use, one per code base, and stops after a while without use.

const vice = require('vice');
const { app, ipcMain, dialog } = require('electron');
const fs = require('fs');
const path = require('path');
const { ensureBuilt, CodeServer } = require('./lib/server');
const { findRoot, key, gitChanges, gitChurn, gitDiffFiles } = require('./lib/roots');
const fmt = require('./lib/format');
const fmt2 = require('./lib/format2');

const send = (ch, payload) => {
  try {
    vice.ui.send(ch, payload);
  } catch {
    /* no tab open */
  }
};

const avail = (id) => {
  try {
    return !!(vice.modules && vice.modules.isAvailable(id));
  } catch {
    return false;
  }
};

const DEFAULTS = { idleMinutes: 20, maxServers: 2 };
const settings = () => ({ ...DEFAULTS, ...(vice.storage.get('settings', {}) || {}) });
const CACHE_DIR = path.join(vice.dataDir, 'cache');

// ------------------------------------------------------------------ servers

const servers = new Map(); // root key -> { server, root, status, error }
const build = { busy: false, message: '', error: null };
let idleTimer = null;

let pushTimer = null;
function pushState() {
  if (pushTimer) return;
  pushTimer = setTimeout(() => {
    pushTimer = null;
    send('state', publicState());
  }, 300);
}

function publicState() {
  return {
    build,
    settings: settings(),
    recent: vice.storage.get('recentRoots', []),
    servers: [...servers.values()].map((e) => ({
      root: e.root,
      state: e.server.state,
      progress: e.server.progress,
      error: e.error || null,
      lastUse: e.server.lastUse,
      startedAt: e.startedAt,
      ready: e.ready || null,
    })),
  };
}

function remember(root) {
  const list = vice.storage.get('recentRoots', []).filter((r) => key(r) !== key(root));
  list.unshift(root);
  vice.storage.set('recentRoots', list.slice(0, 8));
}

const running = () => [...servers.values()].filter((e) => e.server.state !== 'stopped');

async function serverFor(root) {
  const k = key(root);
  const existing = servers.get(k);
  if (existing && existing.server.state !== 'stopped') return existing.server;
  let dll;
  build.busy = true;
  build.error = null;
  pushState();
  try {
    dll = await ensureBuilt(vice.dataDir, (msg) => {
      build.message = msg;
      pushState();
    });
  } catch (err) {
    build.error = err.message;
    throw err;
  } finally {
    build.busy = false;
    build.message = '';
    pushState();
  }
  // keep at most maxServers code bases loaded: stop the one used longest ago
  const live = running().sort((a, b) => a.server.lastUse - b.server.lastUse);
  while (live.length >= Math.max(1, settings().maxServers)) live.shift().server.stop();

  const server = new CodeServer({ dll, root, cacheDir: CACHE_DIR });
  const entry = { server, root, startedAt: Date.now(), error: null, ready: null };
  server.on('event', (ev) => {
    if (ev.event === 'ready') entry.ready = { files: ev.files, symbols: ev.symbols, edges: ev.edges, readMs: ev.readMs, indexMs: ev.indexMs, savedIndex: ev.savedIndex };
    if (ev.event === 'error') entry.error = ev.message;
    if (ev.event === 'log') vice.log(`[${path.basename(root)}] ${ev.message}`);
    if (ev.event === 'updated') send('updated', { root, ...ev });
    pushState();
  });
  server.on('exit', (code) => {
    if (code && !entry.error && server.state !== 'ready') entry.error = server.stderr.slice(-4).join('\n') || `exited with ${code}`;
    pushState();
  });
  server.start();
  servers.set(k, entry);
  remember(root);
  ensureIdleTimer();
  pushState();
  return server;
}

function stopServer(root) {
  const e = servers.get(key(root));
  if (e) e.server.stop();
  pushState();
}

function ensureIdleTimer() {
  if (idleTimer) return;
  idleTimer = setInterval(() => {
    const live = running();
    if (!live.length) {
      clearInterval(idleTimer);
      idleTimer = null;
      return;
    }
    const mins = Number(settings().idleMinutes) || 0;
    if (mins <= 0) return;
    for (const e of live) if (Date.now() - e.server.lastUse > mins * 60_000 && e.server.state === 'ready') {
      vice.log(`stopping the Roslyn service for ${e.root}: idle for ${mins} min`);
      e.server.stop();
    }
    pushState();
  }, 60_000);
  idleTimer.unref?.();
}

/** One question to the service of `root`, started if needed; restarts once if it died. */
async function query(root, method, params = {}, { wait = 120_000 } = {}) {
  for (let attempt = 0; ; attempt++) {
    const server = await serverFor(root);
    try {
      return await server.call(method, { wait, ...params }, wait + 120_000);
    } catch (err) {
      if (err.code === 'EXITED' && attempt === 0) continue;
      throw err;
    }
  }
}

const stopAll = () => {
  for (const e of servers.values()) e.server.stop();
};
if (app && typeof app.on === 'function') app.on('before-quit', stopAll);
process.on('exit', stopAll);

// ------------------------------------------------------------------ agent tools

async function withCwd(meta = {}) {
  if (meta.cwd || !meta.sessionId || !vice.sessions || typeof vice.sessions.get !== 'function') return meta;
  try {
    const s = await vice.sessions.get(meta.sessionId);
    return s && s.cwd ? { ...meta, cwd: s.cwd } : meta;
  } catch {
    return meta;
  }
}

async function rootOf(args, meta) {
  if (args.root) {
    if (!fs.existsSync(args.root)) throw new Error(`No folder ${args.root}.`);
    return findRoot(args.root) || path.resolve(args.root);
  }
  const m = await withCwd(meta);
  const root = m.cwd ? findRoot(m.cwd) : null;
  if (!root) throw new Error(`No C# solution (.sln) found for ${m.cwd || 'this session'}. Pass root: the folder of the code base.`);
  return root;
}

const arr = (v) => (Array.isArray(v) ? v : v === undefined || v === null || v === '' ? [] : String(v).split(',').map((s) => s.trim()).filter(Boolean));
const ROOT = { type: 'string', description: "The code base folder. Default: the session's project." };
const SYMBOL = { type: 'string', description: 'A symbol id (from an earlier answer) or a name: Type, Type.Member, Namespace.Type.Member.' };

// One line every agent session gets (Agent Tools adds it to the session instructions).
const HINT =
  'C# code (a folder with a .sln or .slnx): use the roslyn_* tools instead of grep, find or reading whole .cs files: roslyn_find / roslyn_refs / roslyn_calls to locate and trace, roslyn_outline or roslyn_body to read, roslyn_impact before a change, roslyn_diagnostics after it.';

const TOOLS = [
  {
    name: 'find',
    description:
      'C# code: find types and members by name, exactly as the compiler sees them (no text search, no comments or strings). Returns kind, file:line and a stable id to pass to the other roslyn tools. Use instead of grep to locate a C# symbol.',
    inputSchema: {
      type: 'object',
      properties: {
        query: { type: 'string', description: 'Name or part of it; Type.Member; CamelCase initials (RMB).' },
        kind: { type: 'string', description: 'type, member, method, class, struct, interface, enum, property, field, event.' },
        project: { type: 'string' },
        limit: { type: 'number' },
        root: ROOT,
      },
      required: ['query'],
    },
  },
  {
    name: 'info',
    description:
      'C# code: one symbol without its body: signature, doc summary, where it is declared (all partial files), bases / implementations, how often and how it is used. For a type: its members (merged across partial files) with line numbers and use counts. Outside types (BCL, packages, Unity): signature and which assembly and version each project gets it from.',
    inputSchema: { type: 'object', properties: { symbol: SYMBOL, members: { type: 'number', description: 'Max members listed (default 60).' }, root: ROOT }, required: ['symbol'] },
  },
  {
    name: 'body',
    description: 'C# code: the source of exactly one member (with its doc comment), with line numbers, instead of reading the whole file. Types longer than maxLines are refused: read their members.',
    inputSchema: {
      type: 'object',
      properties: { symbol: SYMBOL, maxLines: { type: 'number', description: 'Default 150.' }, from: { type: 'number', description: 'Start at this line (paging).' }, root: ROOT },
      required: ['symbol'],
    },
  },
  {
    name: 'refs',
    description:
      'C# code: every place that uses a symbol, from the compiler, grouped by file, each with how (call, read, write, create, type, ref), from which member, and what is done with the value (result ignored, in a condition, assigned, returned, passed on). Includes uses through the interface / base member it implements. Overloads count together when you give a name. Use instead of grep for "who uses / who writes X".',
    inputSchema: {
      type: 'object',
      properties: {
        symbol: SYMBOL,
        kind: { type: 'string', description: 'Only this use: call, read, write, access (read+write), create, type, ref.' },
        use: { type: 'string', enum: ['ignored', 'condition', 'assigned', 'returned', 'argument', 'used'], description: 'Only calls / reads whose value is: ignored (dropped, or _ =), tested in a condition, ...' },
        file: { type: 'string', description: 'Only in files whose path contains this.' },
        project: { type: 'string' },
        limit: { type: 'number', description: 'Default 40.' },
        root: ROOT,
      },
      required: ['symbol'],
    },
  },
  {
    name: 'calls',
    description: 'C# code: call hierarchy. direction "in" = who calls it (and who reads/writes a property or field), "out" = what it calls. depth up to 6.',
    inputSchema: {
      type: 'object',
      properties: { symbol: SYMBOL, direction: { type: 'string', enum: ['in', 'out'] }, depth: { type: 'number', description: 'Default 1.' }, limit: { type: 'number' }, root: ROOT },
      required: ['symbol'],
    },
  },
  {
    name: 'fence',
    description:
      'C# code: draw the boundary of a topic from its entry points (or from a memory node\'s symbols). Follows calls and field use outward and reports INSIDE (the files to work in), SURFACE (inside symbols outside code uses most), BORDER IN (outside code touching it), BORDER OUT (dependencies) and the STATIC STATE it shares. Stops at widely shared code. save: name keeps it; check: name lists changed files outside a saved fence; list: true shows saved fences and their size over time.',
    inputSchema: {
      type: 'object',
      properties: {
        entries: { type: 'array', items: { type: 'string' }, description: 'Entry symbols (ids or names). A type means all its members.' },
        node: { type: 'string', description: 'An Agent Memory Graph node: its symbols are the entries (if none given) and are checked against the fence.' },
        full: { type: 'boolean', description: 'Write every row to a file (outside the repo) and return its path.' },
        depth: { type: 'number', description: 'Default 4.' },
        hubLimit: { type: 'number', description: 'Symbols used by more members than this are treated as shared (default 30).' },
        scope: { type: 'array', items: { type: 'string' }, description: 'Only grow into these namespaces or folders.' },
        stop: { type: 'array', items: { type: 'string' }, description: 'Never enter these symbols, namespaces or folders.' },
        tests: { type: 'boolean', description: 'Let the fence grow into test code.' },
        limit: { type: 'number', description: 'Rows per section (default 25).' },
        save: { type: 'string', description: 'Save the fence under this name.' },
        check: { type: 'string', description: 'Name of a saved fence: compare the uncommitted changes with it.' },
        list: { type: 'boolean' },
        root: ROOT,
      },
    },
  },
  {
    name: 'impact',
    description:
      'C# code: what changing these symbols reaches (users, their users, … through interfaces and overrides) and which tests cover it, with the dotnet test / Unity filter to run only those tests.',
    inputSchema: {
      type: 'object',
      properties: { symbols: { type: 'array', items: { type: 'string' } }, depth: { type: 'number', description: 'Default 4.' }, limit: { type: 'number' }, root: ROOT },
      required: ['symbols'],
    },
  },
  {
    name: 'diagnostics',
    description: "C# code: compiler and analyzer errors / warnings (including the project's own analyzers) for a file or a project. Without file and project: the .cs files changed in git. Faster than a build.",
    inputSchema: {
      type: 'object',
      properties: {
        file: { type: 'string' },
        project: { type: 'string' },
        severity: { type: 'string', enum: ['error', 'warning', 'info'], description: 'Lowest severity shown (default warning).' },
        analyzers: { type: 'boolean', description: 'Run analyzers too (default true).' },
        limit: { type: 'number' },
        root: ROOT,
      },
    },
  },
  {
    name: 'rename',
    description: 'C# code: rename a symbol everywhere through the compiler (the only roslyn tool that writes). First call previews the files and any compile errors it would cause; apply: true writes.',
    inputSchema: {
      type: 'object',
      properties: { symbol: SYMBOL, newName: { type: 'string' }, apply: { type: 'boolean' }, force: { type: 'boolean', description: 'Apply even if it adds compile errors.' }, root: ROOT },
      required: ['symbol', 'newName'],
    },
    timeoutMs: 10 * 60_000,
  },
  {
    name: 'outline',
    description: 'C# code: the map of a file (or of a type across its partial files): types, members with line, modifiers, attributes, size, complexity and use count. Read this before opening a big file.',
    inputSchema: { type: 'object', properties: { file: { type: 'string' }, symbol: { type: 'string', description: 'A type, instead of file.' }, root: ROOT } },
  },
  {
    name: 'hierarchy',
    description: 'C# code: what a type or member derives from / overrides / implements (up, including outside bases like MonoBehaviour) and everything that derives from, overrides or implements it (down, as a tree).',
    inputSchema: { type: 'object', properties: { symbol: SYMBOL, limit: { type: 'number' }, root: ROOT }, required: ['symbol'] },
  },
  {
    name: 'unused',
    description: 'C# code: dead code by compiler references: unused types and members, fields written but never read. Unity aware: messages (Update, OnTrigger…), serialized fields and Inspector-callable methods are listed apart as "probably used".',
    inputSchema: { type: 'object', properties: { project: { type: 'string' }, path: { type: 'string', description: 'Only under this folder.' }, tests: { type: 'boolean', description: 'Include test code.' }, limit: { type: 'number' }, root: ROOT } },
  },
  {
    name: 'hotspots',
    description: 'C# code: where the risk is: most complex and longest members, members used from the most types, biggest types, and the files that are both complex and often changed (git, last 90 days).',
    inputSchema: { type: 'object', properties: { project: { type: 'string' }, path: { type: 'string' }, limit: { type: 'number', description: 'Rows per list (default 8).' }, root: ROOT } },
  },
  {
    name: 'hotpaths',
    description: 'C# code: per-frame cost. Follows calls from Unity Update / LateUpdate / FixedUpdate / OnGUI (or the members in from) and lists what costs in the code that runs: allocations, LINQ, string building, closures, GetComponent / Find / Camera.main, logging; each with the call chain.',
    inputSchema: {
      type: 'object',
      properties: { from: { type: 'array', items: { type: 'string' }, description: 'Roots instead of the Unity frame methods (e.g. your tick).' }, depth: { type: 'number', description: 'Call depth (default 6).' }, limit: { type: 'number' }, root: ROOT },
    },
  },
  {
    name: 'rules',
    description: 'C# code: check the project\'s rules ("Sim must not use UnityEngine", "no float in the simulation"), kept in vice-roslyn/rules.json in the code base. add saves and checks a rule; remove deletes one; no arguments checks all.',
    inputSchema: {
      type: 'object',
      properties: {
        add: {
          type: 'object',
          description: 'in: projects, namespaces or folders/ it covers; forbid: namespaces, types, members (UnityEngine, float, System.Random); except: allowed names or folders.',
          properties: { name: { type: 'string' }, in: { type: 'array', items: { type: 'string' } }, forbid: { type: 'array', items: { type: 'string' } }, except: { type: 'array', items: { type: 'string' } }, why: { type: 'string' } },
          required: ['name', 'forbid'],
        },
        remove: { type: 'string', description: 'Name of a rule to delete.' },
        try: { type: 'object', description: 'A rule like add, only checked: nothing is saved.' },
        only: { type: 'string', description: 'Check only this rule.' },
        limit: { type: 'number', description: 'Uses listed per rule (default 30).' },
        root: ROOT,
      },
    },
    timeoutMs: 10 * 60_000,
  },
  {
    name: 'diff',
    description: 'C# code: what changed since a commit, member by member (added, removed, signature changed, body changed; not formatting or comments), what those changes reach and which tests to run. For reviewing a branch or your own work.',
    inputSchema: { type: 'object', properties: { base: { type: 'string', description: 'Commit, branch or tag (default HEAD: the uncommitted changes).' }, limit: { type: 'number' }, root: ROOT } },
  },
  {
    name: 'deps',
    description: 'C# code: what a part of the code (projects, folders, namespaces or types) uses outside itself, grouped by namespace / project / folder / type, with counts and example sites; incoming: who outside uses it. Read-only. For outside libraries (UnityEngine...) use rules with try.',
    inputSchema: {
      type: 'object',
      properties: {
        from: { type: 'array', items: { type: 'string' }, description: 'The part: project names, folders/ (with a /), namespaces or types.' },
        to: { type: 'array', items: { type: 'string' }, description: 'Only uses of this part.' },
        by: { type: 'string', enum: ['namespace', 'project', 'folder', 'type'] },
        incoming: { type: 'boolean' },
        tests: { type: 'boolean', description: 'Count test code too.' },
        limit: { type: 'number' },
        root: ROOT,
      },
      required: ['from'],
    },
  },
  {
    name: 'status',
    description: 'C# code: how the code base was loaded: each project with its project file and the .NET it compiles against, Unity copies, load errors, index time and version, and whether edits or a reload are still pending. Check it when an answer looks wrong.',
    inputSchema: { type: 'object', properties: { root: ROOT } },
  },
].map((t) => ({ timeoutMs: 5 * 60_000, ...t }));

function explain(err) {
  if (err.code === 'ambiguous') return new Error(fmt.ambiguous(err));
  if (err.code === 'loading') return new Error(`${err.message} (Roslyn C# answers from the compiler only; it does not fall back to text search.)`);
  return err;
}

// ---- the Agent Memory Graph (optional): a node's linked symbols as fence entries

async function memoryNode(root, ref) {
  if (!avail('agent-memory')) throw new Error('node needs the Agent Memory Graph module.');
  const n = await vice.modules.call('agent-memory', 'nodeSymbols', [root, ref], { timeoutMs: 30_000 });
  if (!n) throw new Error(`No memory node "${ref}".`);
  return n;
}

// ---- fences (saved per code base)

const fenceStore = () => vice.storage.get('fences', {}) || {};
function saveFence(root, name, data) {
  const all = fenceStore();
  const k = key(root);
  all[k] = all[k] || {};
  const prev = all[k][name];
  const history = (prev && prev.history) || [];
  history.push({ at: Date.now(), insideFiles: data.metrics.insideFiles, insideSymbols: data.metrics.insideSymbols, borderInFiles: data.metrics.borderInFiles });
  all[k][name] = { ...data, root, savedAt: Date.now(), history: history.slice(-60) };
  vice.storage.set('fences', all);
  send('fences', null);
}
function getFence(root, name) {
  const f = (fenceStore()[key(root)] || {})[name];
  if (!f) throw new Error(`No saved fence "${name}". Saved: ${Object.keys(fenceStore()[key(root)] || {}).join(', ') || 'none'}.`);
  return f;
}

const fenceParams = (a) => ({
  entries: arr(a.entries),
  // stored with the values used, so a saved fence keeps its shape when a default changes
  depth: Number(a.depth) || 4,
  hubLimit: Number(a.hubLimit) || 30,
  scope: arr(a.scope),
  stop: arr(a.stop),
  tests: !!a.tests,
});

async function checkFence(root, name) {
  const saved = getFence(root, name);
  const r = await query(root, 'fence', { ...saved.params, limit: 5 });
  const inside = new Set(r.insideFileList.map((f) => f.toLowerCase()));
  const changes = await gitChanges(root);
  if (changes === null) throw new Error(`${root} is not a git work tree: cannot see what changed.`);
  const rel = (f) => path.relative(root, f).split(path.sep).join('/');
  const cs = changes.filter((c) => /\.cs$/i.test(c.file)).map((c) => rel(c.file)).filter((f) => !f.startsWith('..'));
  const result = { name, changed: cs.length, inside: cs.filter((f) => inside.has(f.toLowerCase())), outside: cs.filter((f) => !inside.has(f.toLowerCase())) };
  saveFence(root, name, { params: saved.params, metrics: r.metrics, files: r.insideFileList });
  const h = getFence(root, name).history;
  if (h.length > 1) result.trend = h.slice(-6).map((x) => `${x.insideFiles} files`).join(' → ');
  return result;
}

// ---- rules (kept in the code base, so they travel with it)

const rulesFile = (root) => path.join(root, 'vice-roslyn', 'rules.json');
function readRules(root) {
  try {
    const j = JSON.parse(fs.readFileSync(rulesFile(root), 'utf8'));
    return Array.isArray(j.rules) ? j.rules : [];
  } catch {
    return [];
  }
}
function writeRules(root, list) {
  fs.mkdirSync(path.dirname(rulesFile(root)), { recursive: true });
  const text = JSON.stringify({ version: 1, rules: list }, null, 2) + '\n';
  fs.writeFileSync(rulesFile(root), text);
  send('rules', { root });
}
function cleanRule(r) {
  if (!r || !String(r.name || '').trim()) throw new Error('A rule needs a name.');
  const out = { name: String(r.name).trim(), in: arr(r.in), forbid: arr(r.forbid), except: arr(r.except) };
  if (!out.forbid.length) throw new Error('A rule needs forbid: what must not be used (namespaces, types, members, float...).');
  if (r.why) out.why = String(r.why);
  return out;
}
function addRule(root, rule) {
  const r = cleanRule(rule);
  const list = readRules(root).filter((x) => x.name !== r.name);
  list.push(r);
  writeRules(root, list);
  return r;
}
function removeRule(root, name) {
  const list = readRules(root);
  const next = list.filter((x) => x.name !== name);
  if (next.length === list.length) throw new Error(`No rule named "${name}". Rules: ${list.map((x) => x.name).join(', ') || 'none'}.`);
  writeRules(root, next);
}

async function hotspotsOf(root, args) {
  const churn = (await gitChurn(root, 90)) || undefined;
  return query(root, 'hotspots', { project: args.project, path: args.path, churn, limit: args.limit || 8 });
}

async function diffOf(root, base, limit) {
  const files = await gitDiffFiles(root, base || 'HEAD');
  if (files === null) throw new Error(`${root} is not a git work tree.`);
  return query(root, 'diff', { base: base || 'HEAD', files, limit: limit || 40 });
}

const tools = {
  async find(args, meta) {
    const root = await rootOf(args, meta);
    return fmt.find(await query(root, 'find', { query: String(args.query || ''), kind: args.kind, project: args.project, limit: args.limit || 20 }), args.query);
  },
  async info(args, meta) {
    const root = await rootOf(args, meta);
    return fmt.info(await query(root, 'info', { symbol: args.symbol, members: args.members || 60 }));
  },
  async body(args, meta) {
    const root = await rootOf(args, meta);
    return fmt.body(await query(root, 'body', { symbol: args.symbol, maxLines: args.maxLines || 150, from: args.from || 0 }));
  },
  async refs(args, meta) {
    const root = await rootOf(args, meta);
    return fmt.refs(await query(root, 'refs', { symbol: args.symbol, kind: args.kind, use: args.use, file: args.file, project: args.project, limit: args.limit || 40 }));
  },
  async calls(args, meta) {
    const root = await rootOf(args, meta);
    return fmt.calls(await query(root, 'calls', { symbol: args.symbol, direction: args.direction || 'in', depth: args.depth || 1, limit: args.limit || 60 }));
  },
  async fence(args, meta) {
    const root = await rootOf(args, meta);
    if (args.list) {
      const saved = fenceStore()[key(root)] || {};
      const names = Object.keys(saved);
      if (!names.length) return 'No saved fences for this code base. Draw one with entries and save: "<name>".';
      return names
        .map((n) => {
          const f = saved[n];
          const h = f.history || [];
          return `${n}: from ${f.params.entries.join(', ')}; ${f.metrics.insideFiles} files inside, ${f.metrics.borderInFiles} files on the border; size over time: ${h.slice(-8).map((x) => x.insideFiles).join(' → ')}`;
        })
        .join('\n');
    }
    if (args.check) return fmt.fenceCheck(await checkFence(root, String(args.check)));
    const params = fenceParams(args);
    let node = null;
    if (args.node) {
      node = await memoryNode(root, String(args.node));
      if (!params.entries.length) params.entries = node.symbols;
    }
    if (!params.entries.length) throw new Error(node ? `Memory node "${node.path}" links no code: give entries.` : 'Give entries (the symbols where the topic starts), a memory node, or check / list.');
    const r = await query(root, 'fence', { ...params, limit: args.limit || 25, full: !!args.full, check: node ? node.symbols : [] });
    if (args.save) saveFence(root, String(args.save), { params, metrics: r.metrics, files: r.insideFileList });
    let file = null;
    if (args.full) {
      file = path.join(vice.dataDir, 'out', `fence-${String(args.save || (node && node.path) || 'last').replace(/[^\w.-]+/g, '_').slice(0, 60)}.txt`);
      fs.mkdirSync(path.dirname(file), { recursive: true });
      fs.writeFileSync(file, `${fmt.fence(r, args.save, { node: node && node.path })}\n\nINSIDE FILES (all):\n${r.insideFileList.join('\n')}\n`);
      // the answer itself stays short: first rows only
      const short = { ...r, inside: r.inside.slice(0, 10), borderIn: r.borderIn.slice(0, 10), borderOut: r.borderOut.slice(0, 10), state: (r.state || []).slice(0, 10), surface: (r.surface || []).slice(0, 10) };
      return fmt.fence(short, args.save, { node: node && node.path, file });
    }
    return fmt.fence(r, args.save, { node: node && node.path });
  },
  async impact(args, meta) {
    const root = await rootOf(args, meta);
    return fmt.impact(await query(root, 'impact', { symbols: arr(args.symbols), depth: args.depth || 4, limit: args.limit || 30 }));
  },
  async diagnostics(args, meta) {
    const root = await rootOf(args, meta);
    const base = { severity: args.severity || 'warning', analyzers: args.analyzers !== false, limit: args.limit || 50 };
    if (args.file || args.project) {
      const label = args.file || `project ${args.project}`;
      return fmt.diagnostics(await query(root, 'diagnostics', { ...base, file: args.file, project: args.project }), { label, severity: base.severity });
    }
    const changes = await gitChanges(root);
    if (changes === null) throw new Error('Give file or project (no git here to find the changed files).');
    const files = changes.filter((c) => /\.cs$/i.test(c.file) && c.status !== 'D' && fs.existsSync(c.file)).map((c) => c.file);
    if (!files.length) return 'No changed .cs files in git. Give file or project.';
    const out = [];
    let clean = 0;
    for (const f of files.slice(0, 20)) {
      try {
        const r = await query(root, 'diagnostics', { ...base, file: f });
        if (r.total) out.push(fmt.diagnostics(r, { label: path.relative(root, f).split(path.sep).join('/'), severity: base.severity }));
        else clean++;
      } catch (err) {
        out.push(`${path.relative(root, f)}: ${err.message}`);
      }
    }
    if (files.length > 20) out.push(`(${files.length - 20} more changed files not checked: pass file)`);
    return `${files.length} changed .cs file${files.length === 1 ? '' : 's'}, ${clean} clean.${out.length ? `\n\n${out.join('\n\n')}` : ''}`;
  },
  async rename(args, meta) {
    const root = await rootOf(args, meta);
    return fmt.rename(await query(root, 'rename', { symbol: args.symbol, newName: args.newName, apply: !!args.apply, force: !!args.force }, { wait: 300_000 }));
  },
  async outline(args, meta) {
    const root = await rootOf(args, meta);
    return fmt2.outline(await query(root, 'outline', { file: args.file, symbol: args.symbol }));
  },
  async hierarchy(args, meta) {
    const root = await rootOf(args, meta);
    return fmt2.hierarchy(await query(root, 'hierarchy', { symbol: args.symbol, limit: args.limit || 60 }));
  },
  async unused(args, meta) {
    const root = await rootOf(args, meta);
    return fmt2.unused(await query(root, 'unused', { project: args.project, path: args.path, tests: !!args.tests, limit: args.limit || 40 }));
  },
  async hotspots(args, meta) {
    const root = await rootOf(args, meta);
    return fmt2.hotspots(await hotspotsOf(root, args));
  },
  async hotpaths(args, meta) {
    const root = await rootOf(args, meta);
    return fmt2.hotpaths(await query(root, 'hotpaths', { from: arr(args.from), depth: args.depth || 6, limit: args.limit || 20 }, { wait: 300_000 }));
  },
  async rules(args, meta) {
    const root = await rootOf(args, meta);
    if (args.remove) {
      removeRule(root, String(args.remove));
      return `Removed the rule "${args.remove}". ${readRules(root).length} left.`;
    }
    if (args.try) {
      const r = await query(root, 'rules', { rules: [cleanRule({ name: 'try', ...args.try })], limit: args.limit || 30 }, { wait: 300_000 });
      return fmt2.rules(r, '(not saved)');
    }
    let only = args.only ? String(args.only) : null;
    if (args.add) only = addRule(root, args.add).name;
    let list = readRules(root);
    if (only) list = list.filter((r) => r.name === only);
    if (!list.length) return only ? `No rule named "${only}".` : `No rules yet (${path.relative(root, rulesFile(root))}). Add one with add: { name, in, forbid }.`;
    const r = await query(root, 'rules', { rules: list, limit: args.limit || 30 }, { wait: 300_000 });
    return fmt2.rules(r, path.relative(root, rulesFile(root)).split(path.sep).join('/'));
  },
  async diff(args, meta) {
    const root = await rootOf(args, meta);
    return fmt2.diff(await diffOf(root, args.base, args.limit));
  },
  async deps(args, meta) {
    const root = await rootOf(args, meta);
    return fmt2.deps(await query(root, 'deps', { from: arr(args.from), to: arr(args.to), by: args.by || 'namespace', incoming: !!args.incoming, tests: !!args.tests, limit: args.limit || 15 }));
  },
  async status(args, meta) {
    const root = await rootOf(args, meta);
    const server = await serverFor(root);
    return fmt2.status(await server.call('status', {}, 30_000));
  },
};

for (const t of TOOLS) {
  vice.exports.handle(`tool:${t.name}`, async (_ctx, args = {}, meta = {}) => {
    try {
      return await tools[t.name](args || {}, meta || {});
    } catch (err) {
      throw explain(err);
    }
  });
}

// ---- for other modules (Agent Memory Graph): symbols, hashes, roots

vice.exports.handle('rootFor', (_ctx, folder) => (folder ? findRoot(String(folder)) : null));
vice.exports.handle('resolve', async (_ctx, root, symbols) => query(String(root), 'resolve', { symbols: arr(symbols) }));
vice.exports.handle('mentions', async (_ctx, root, names) => query(String(root), 'mentions', { names: arr(names) }));
vice.exports.handle('hashes', async (_ctx, root, ids) => query(String(root), 'hashes', { ids: arr(ids) }));
vice.exports.handle('info', async (_ctx, root, symbol) => query(String(root), 'info', { symbol, members: 30 }));
vice.exports.handle('recentRoots', () => vice.storage.get('recentRoots', []));
vice.exports.handle('status', (_ctx, root) => {
  const e = root ? servers.get(key(root)) : null;
  return e ? { state: e.server.state, progress: e.server.progress } : { state: 'stopped' };
});

async function registerTools() {
  try {
    if (!avail('agent-tools')) return;
    await vice.modules.call('agent-tools', 'registerTools', [TOOLS, { hint: HINT }]);
  } catch (err) {
    vice.log('agent-tools registration skipped:', err && (err.code || err.message));
  }
}
if (typeof vice.on === 'function') {
  vice.on('modules-change', () => {
    registerTools();
    pushState();
  });
}

// ------------------------------------------------------------------ the tab

const api = {
  state: () => publicState(),
  fences(root) {
    const all = fenceStore()[key(root)] || {};
    return Object.entries(all).map(([name, f]) => ({ name, entries: f.params.entries, metrics: f.metrics, savedAt: f.savedAt, history: f.history || [] }));
  },
  async status(root) {
    const e = servers.get(key(root));
    if (!e || e.server.state === 'stopped') return { state: 'stopped' };
    try {
      return await e.server.call('status', {}, 10_000);
    } catch (err) {
      return { state: e.server.state, error: err.message };
    }
  },
  async start(root) {
    await serverFor(root);
    return true;
  },
  stop: (root) => (stopServer(root), true),
  async reload(root, force) {
    await query(root, 'reload', { force: !!force }, { wait: 0 });
    return true;
  },
  async pickFolder() {
    const r = await dialog.showOpenDialog({ title: 'Open a C# code base (the folder with the .sln)', properties: ['openDirectory'] });
    if (r.canceled || !r.filePaths || !r.filePaths[0]) return null;
    const root = findRoot(r.filePaths[0]);
    if (!root) throw new Error(`No .sln or .slnx in ${r.filePaths[0]} or two levels below it.`);
    remember(root);
    pushState();
    return root;
  },
  forget(root) {
    vice.storage.set('recentRoots', vice.storage.get('recentRoots', []).filter((r) => key(r) !== key(root)));
    stopServer(root);
    return true;
  },
  setSettings(patch) {
    const next = { ...settings(), ...(patch || {}) };
    next.idleMinutes = Math.max(0, Math.min(24 * 60, Number(next.idleMinutes) || 0));
    next.maxServers = Math.max(1, Math.min(4, Number(next.maxServers) || 2));
    vice.storage.set('settings', next);
    pushState();
    return next;
  },
  query: (root, method, params) => query(root, method, params || {}, { wait: 1_000 }),
  async fenceSave(root, name, params) {
    const r = await query(root, 'fence', { ...params, limit: 5 });
    saveFence(root, name, { params: fenceParams(params || {}), metrics: r.metrics, files: r.insideFileList });
    return true;
  },
  fenceDelete(root, name) {
    const all = fenceStore();
    if (all[key(root)]) delete all[key(root)][name];
    vice.storage.set('fences', all);
    return true;
  },
  fenceCheck: (root, name) => checkFence(root, name),
  rules: (root) => ({ file: rulesFile(root), rules: readRules(root) }),
  ruleSave(root, rule, oldName) {
    const r = cleanRule(rule);
    const list = readRules(root).filter((x) => x.name !== r.name && x.name !== oldName);
    list.push(r);
    writeRules(root, list);
    return r;
  },
  ruleDelete: (root, name) => (removeRule(root, name), true),
  async rulesCheck(root, name) {
    const list = readRules(root).filter((r) => !name || r.name === name);
    if (!list.length) return { rules: [] };
    return query(root, 'rules', { rules: list, limit: 200 }, { wait: 1_000 });
  },
  hotspots: (root) => hotspotsOf(root, { limit: 12 }),
  diff: (root, base) => diffOf(root, base, 200),
  tools: () => TOOLS.map((t) => ({ name: t.name, description: t.description })),
  agentTools: () => avail('agent-tools'),
};

ipcMain.handle('api', async (_event, method, ...args) => {
  const fn = api[method];
  if (typeof fn !== 'function') throw new Error(`Unknown method ${method}`);
  try {
    return await fn(...args);
  } catch (err) {
    throw explain(err);
  }
});

registerTools();

module.exports = { api, tools, TOOLS, servers }; // for tests
