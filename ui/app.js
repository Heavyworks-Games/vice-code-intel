'use strict';
// replaceChildren / append write null as the text "null": skip empty slots everywhere
for (const name of ['replaceChildren', 'append']) {
  const orig = Element.prototype[name];
  Element.prototype[name] = function (...kids) {
    return orig.apply(this, kids.filter((k) => k !== null && k !== undefined && k !== false));
  };
}
// Roslyn C# tab: a map of the code (projects → folders → types → the neighbors of one symbol), code health,
// fences, and the details of the selected symbol on the right. No polling: the backend pushes 'state' and 'updated'.

/* global CodeGraph, GRAPH_PALETTE */
const $ = (id) => document.getElementById(id);
const inVice = !!window.vice;

function h(tag, props, ...kids) {
  const el = document.createElement(tag);
  for (const [k, v] of Object.entries(props || {})) {
    if (v === undefined || v === null || v === false) continue;
    if (k === 'class') el.className = v;
    else if (k.startsWith('on')) el.addEventListener(k.slice(2), v);
    else if (k === 'text') el.textContent = v;
    else if (k === 'style') el.style.cssText = v;
    else el.setAttribute(k, v === true ? '' : v);
  }
  for (const kid of kids.flat()) if (kid !== null && kid !== undefined && kid !== false) el.append(kid instanceof Node ? kid : String(kid));
  return el;
}

async function api(method, ...args) {
  if (!inVice) throw new Error('Open this tab inside Vice.');
  try {
    return await window.vice.invoke('api', method, ...args);
  } catch (err) {
    throw new Error(String((err && err.message) || err).replace(/^Error invoking remote method 'api': (Error: )?/, ''));
  }
}

let noticeTimer = null;
function say(text, bad = false) {
  const n = $('notice');
  if (!text) {
    n.hidden = true;
    return;
  }
  n.hidden = false;
  n.textContent = text;
  n.classList.toggle('bad', bad);
  clearTimeout(noticeTimer);
  if (!bad) noticeTimer = setTimeout(() => (n.hidden = true), 6000);
}

const ui = {
  state: null,
  root: localStorage.getItem('root') || '',
  status: null,
  view: localStorage.getItem('view') || 'map',
  stack: [], // map history: { level, project, folder, symbol, title }
  selected: null,
  detailTab: 'overview',
  healthTab: localStorage.getItem('healthTab') || 'hotspots',
  health: {}, // tab -> rendered element (until the code changes)
  changed: false,
  mark: null, // { id, line }: a line to point at in Source
};
const q = (method, params) => api('query', ui.root, method, params);
const plural = (k) => (/(s|ss|x)$/.test(k) ? `${k}es` : /[^aeiou]y$/.test(k) ? `${k.slice(0, -1)}ies` : `${k}s`);
const fmtNum = (n) => (typeof n === 'number' ? n.toLocaleString() : n);
const ready = () => {
  const s = serverOf(ui.root);
  return !!s && s.state === 'ready';
};
const projName = (p) => String(p || '').replace(/\(.*\)$/, '');
const copy = (text) => navigator.clipboard && navigator.clipboard.writeText(text).then(() => say(`Copied ${text}`));

// ------------------------------------------------------------------ header

function serverOf(root) {
  return ui.state && ui.state.servers.find((s) => s.root.toLowerCase() === (root || '').toLowerCase());
}

function renderBar() {
  const st = ui.state;
  if (!st) return;
  const sel = $('root');
  const roots = [...st.recent];
  if (ui.root && !roots.some((r) => r.toLowerCase() === ui.root.toLowerCase())) roots.unshift(ui.root);
  if (!ui.root && roots.length) ui.root = roots[0];
  sel.replaceChildren(...(roots.length ? roots.map((r) => h('option', { value: r, selected: r === ui.root }, r)) : [h('option', { value: '' }, 'No code base yet: Open folder…')]));
  const s = serverOf(ui.root);
  const pill = $('pill');
  let text = 'stopped';
  let cls = '';
  if (st.build.busy) {
    text = st.build.message || 'building the service';
    cls = 'busy';
  } else if (s && s.state === 'ready') {
    text = 'ready';
    cls = 'ready';
  } else if (s && s.state === 'error') {
    text = 'error';
    cls = 'error';
  } else if (s && s.state !== 'stopped') {
    text = s.progress || s.state;
    cls = 'busy';
  }
  pill.className = `pill ${cls}`;
  pill.replaceChildren(...(cls === 'busy' ? [h('span', { class: 'spin' }), text] : [text]));
  pill.title = text;
  const running = s && s.state !== 'stopped';
  $('start').disabled = !ui.root || running || st.build.busy;
  $('stop').disabled = !running;
  $('reload').disabled = !ui.root;
  const facts = [];
  if (s && s.ready) facts.push(`${fmtNum(s.ready.files)} files`, `${fmtNum(s.ready.symbols)} symbols`);
  if (running && ui.status && ui.status.memoryMB) facts.push(`${ui.status.memoryMB} MB`);
  $('facts').textContent = facts.join(' · ');
  const err = (s && s.error) || st.build.error;
  if (err) say(err, true);
  $('idle').value = st.settings.idleMinutes;
  $('maxServers').value = st.settings.maxServers;
}

let lastServerState = '';
async function onState(st) {
  ui.state = st;
  const s = serverOf(ui.root);
  const now = s ? s.state : 'stopped';
  renderBar();
  if (now !== lastServerState) {
    lastServerState = now;
    if (now === 'ready') {
      ui.status = await api('status', ui.root).catch(() => null);
      renderBar();
      renderWelcomeNotes();
      if (!ui.stack.length) ui.stack = [{ level: 'projects', title: 'All projects' }];
      ui.health = {};
      showView(ui.view);
    } else if (now === 'stopped' || now === 'error') {
      mapMessage(now === 'error' ? 'The Roslyn service stopped with an error (see above).' : 'Load the code base to see its map.', true);
    } else mapMessage('Loading the code base…');
  }
}

// ------------------------------------------------------------------ views

function showView(view) {
  ui.view = view;
  localStorage.setItem('view', view);
  document.body.dataset.view = view;
  for (const b of $('views').children) b.classList.toggle('on', b.dataset.view === view);
  renderCrumbs();
  if (view === 'map') drawMap();
  else if (view === 'health') showHealth(ui.healthTab);
  else renderFences();
}

// ------------------------------------------------------------------ map

const graph = new CodeGraph($('graph'), {
  onClick: (n) => mapClick(n),
  onOpen: (n) => mapOpen(n),
  onBackground: () => graph.setSelected(null),
});

const KIND_BADGE = { class: 'C', interface: 'I', struct: 'S', enum: 'E', record: 'R', 'record struct': 'R', delegate: 'D' };
const KIND_COLOR = { class: GRAPH_PALETTE[0], interface: GRAPH_PALETTE[3], struct: GRAPH_PALETTE[1], enum: GRAPH_PALETTE[2], record: GRAPH_PALETTE[6], 'record struct': GRAPH_PALETTE[6], delegate: GRAPH_PALETTE[7] };
const ROLE = {
  center: { color: 'var(--accent)', title: 'selected' },
  in: { color: GRAPH_PALETTE[1], title: 'uses it' },
  out: { color: GRAPH_PALETTE[0], title: 'it uses' },
  both: { color: GRAPH_PALETTE[2], title: 'both ways' },
  base: { color: GRAPH_PALETTE[3], title: 'it derives from / implements' },
  derived: { color: GRAPH_PALETTE[8], title: 'derives from / implements it' },
};
const hashColor = (s) => {
  let x = 0;
  for (const c of String(s)) x = (x * 31 + c.charCodeAt(0)) >>> 0;
  return GRAPH_PALETTE[x % GRAPH_PALETTE.length];
};

function mapMessage(text, center = false) {
  const m = $('mapMsg');
  m.hidden = !text;
  m.textContent = text || '';
  m.classList.toggle('center', center);
}

function renderCrumbs() {
  const c = $('crumbs');
  if (ui.view !== 'map' || !ui.stack.length) {
    c.replaceChildren();
    return;
  }
  const parts = [];
  ui.stack.forEach((e, i) => {
    if (i) parts.push(h('span', { class: 'sep' }, '›'));
    const last = i === ui.stack.length - 1;
    parts.push(h('a', { href: '#', class: last ? 'here' : '', title: e.tip || e.title, onclick: (ev) => { ev.preventDefault(); if (!last) { ui.stack = ui.stack.slice(0, i + 1); drawMap(); } } }, e.title));
  });
  c.replaceChildren(...parts);
  $('back').disabled = ui.stack.length < 2;
}

function pushMap(entry) {
  // a neighborhood after a neighborhood replaces nothing: keep the trail, but not too long
  ui.stack.push(entry);
  if (ui.stack.length > 12) ui.stack.splice(1, ui.stack.length - 12);
  drawMap();
}

let mapToken = 0;
async function drawMap() {
  renderCrumbs();
  if (!ready()) {
    const s = serverOf(ui.root);
    mapMessage(!ui.root ? 'Open a C# code base (the folder with the .sln).' : s && s.state !== 'stopped' ? 'Loading the code base…' : 'Load the code base to see its map.', true);
    graph.setData([], []);
    renderLegend(null);
    return;
  }
  if (!ui.stack.length) ui.stack = [{ level: 'projects', title: 'All projects' }];
  const e = ui.stack[ui.stack.length - 1];
  const token = ++mapToken;
  mapMessage('Drawing…');
  ui.changed = false;
  $('changed').hidden = true;
  try {
    if (e.level === 'neighborhood') await drawNeighborhood(e, token);
    else await drawLevel(e, token);
  } catch (err) {
    if (token === mapToken) mapMessage(err.message, true);
  }
}

async function drawLevel(e, token) {
  const r = await q('map', { level: e.level, project: e.project, folder: e.folder, limit: e.level === 'types' ? 60 : 200 });
  if (token !== mapToken) return;
  // a project with a single folder: go straight to its types
  if (e.level === 'folders' && r.nodes.length === 1) {
    e.level = 'types';
    e.folder = r.nodes[0].key;
    return drawLevel(e, token);
  }
  const maxSize = Math.max(1, ...r.nodes.map((n) => n.symbols || n.lines || 1));
  // folders: the part under the common root names and colors them ("Hud/Views" when two are called "Views")
  let common = '';
  const short = new Map();
  if (e.level === 'folders' && r.nodes.length) {
    const split = r.nodes.map((n) => n.key.split('/'));
    let i = 0;
    while (split.every((p) => p.length > i + 1 && p[i] === split[0][i])) i++;
    common = split[0].slice(0, i).join('/');
    const last = new Map();
    for (const n of r.nodes) last.set(n.label, (last.get(n.label) || 0) + 1);
    for (const n of r.nodes) {
      const parts = n.key.split('/');
      short.set(n.key, last.get(n.label) > 1 && parts.length > 1 ? parts.slice(-2).join('/') : n.label);
    }
  }
  const group = (key) => (key.slice(common.length).replace(/^\//, '').split('/')[0] || key);
  const nodes = r.nodes.map((n, i) => {
    const size = n.symbols || n.lines || 1;
    const r0 = e.level === 'types' ? 7 + 26 * Math.sqrt(size / maxSize) : 12 + 34 * Math.sqrt(size / maxSize);
    const base = {
      id: n.key,
      r: r0,
      raw: n,
      big: r0 > 22 || r.nodes.length <= 30,
      tip: '',
    };
    if (e.level === 'projects') {
      return {
        ...base,
        label: projName(n.label),
        sub: `${fmtNum(n.files)} files`,
        color: n.group === 'tests' ? '#8a93a6' : GRAPH_PALETTE[i % GRAPH_PALETTE.length],
        badge: n.group === 'tests' ? 'T' : null,
        tip: `${n.key}\n${fmtNum(n.files)} files · ${fmtNum(n.symbols)} symbols\nused ${fmtNum(n.usedBy)}× from other projects · uses others ${fmtNum(n.uses)}×\nclick: its folders`,
      };
    }
    if (e.level === 'folders') {
      return {
        ...base,
        label: short.get(n.key) || n.label,
        sub: `${fmtNum(n.files)} files`,
        color: hashColor(group(n.key)),
        tip: `${n.key}\n${fmtNum(n.files)} files · ${fmtNum(n.symbols)} symbols\nused ${fmtNum(n.usedBy)}× from other folders · uses others ${fmtNum(n.uses)}×\nclick: its types`,
      };
    }
    return {
      ...base,
      label: n.label,
      sub: n.lines ? `${fmtNum(n.lines)} lines` : null,
      color: KIND_COLOR[n.kind] || GRAPH_PALETTE[5],
      badge: KIND_BADGE[n.kind] || null,
      symbol: n.id,
      tip: `${n.kind} ${n.label}\n${n.group}\n${fmtNum(n.lines)} lines${n.files > 1 ? ` in ${n.files} files` : ''}\nused ${fmtNum(n.usedBy)}× from other types here · uses them ${fmtNum(n.uses)}×\nclick: details · double-click: what is around it`,
    };
  });
  const label = (k) => (e.level === 'projects' ? projName(k) : e.level === 'folders' ? k.split('/').pop() : (r.nodes.find((n) => n.key === k) || {}).label || k);
  const edges = r.edges.map((x) => ({ a: x.from, b: x.to, w: x.n, kind: x.inherit && x.inherit * 2 >= x.n ? 'inherit' : '', tip: `${label(x.from)} → ${label(x.to)}: ${fmtNum(x.n)} uses${x.inherit ? ` (${x.inherit} inherit / implement)` : ''}` }));
  graph.setData(nodes, edges, { layout: 'force' });
  graph.setSelected(ui.selected);
  const notes = [];
  if (r.truncated) notes.push(`showing the ${nodes.length} most connected of ${fmtNum(r.total)}`);
  if (r.edgesTotal > r.edges.length) notes.push(`${r.edges.length} strongest of ${fmtNum(r.edgesTotal)} links`);
  mapMessage(nodes.length ? notes.join(' · ') : 'Nothing here.', !nodes.length);
  renderLegend(e.level);
}

async function drawNeighborhood(e, token) {
  const r = await q('neighborhood', { symbol: e.symbol, limit: 22 });
  if (token !== mapToken) return;
  const groups = { in: [], out: [], both: [], base: [], derived: [] };
  let center = null;
  for (const n of r.nodes) {
    if (n.role === 'center') center = n;
    else (groups[n.role] || groups.in).push(n);
  }
  for (const g of Object.values(groups)) g.sort((a, b) => b.n - a.n);
  const maxN = Math.max(1, ...r.nodes.map((n) => n.n));
  const nodes = [];
  const place = (list, x0, y0, dir, role) => {
    // a column (dir 'v') or a row (dir 'h'), wrapping into a second column / row when long
    const per = dir === 'v' ? 14 : 5;
    list.forEach((n, i) => {
      const col = Math.floor(i / per);
      const k = i % per;
      const count = Math.min(per, list.length - col * per);
      const off = (k - (count - 1) / 2) * (dir === 'v' ? 46 : 180);
      nodes.push({
        id: n.id,
        symbol: n.id,
        label: n.label,
        sub: n.owner || null,
        r: 7 + 11 * Math.sqrt(n.n / maxN),
        color: n.isTest ? '#8a93a6' : ROLE[role].color,
        badge: KIND_BADGE[n.kind] || null,
        big: true,
        x: dir === 'v' ? x0 + col * (x0 < 0 ? -250 : 250) : x0 + off,
        y: dir === 'v' ? y0 + off : y0 + col * (y0 < 0 ? -70 : 70),
        tip: `${n.kind} ${n.display}\n${n.file}:${n.line}\n${ROLE[role].title}${n.n ? ` (${n.n}×)` : ''}${n.isTest ? ' · test' : ''}\nclick: details · double-click: center on it`,
      });
    });
  };
  const sideH = Math.max(groups.in.length + groups.both.length, groups.out.length, 4);
  const top = -Math.min(14, sideH) * 23 - 90;
  place([...groups.in, ...groups.both.map((n) => ({ ...n }))], -300, 0, 'v', 'in');
  // color "both" separately
  for (const n of nodes) if (groups.both.some((b) => b.id === n.id)) n.color = ROLE.both.color;
  place(groups.out, 300, 0, 'v', 'out');
  place(groups.base, 0, top, 'h', 'base');
  place(groups.derived, 0, -top, 'h', 'derived');
  if (center)
    nodes.push({
      id: center.id,
      symbol: center.id,
      label: center.label,
      sub: center.owner || `${center.file}:${center.line}`,
      r: 26,
      color: 'var(--accent)',
      badge: KIND_BADGE[center.kind] || null,
      big: true,
      cls: 'center',
      x: 0,
      y: 0,
      tip: `${center.kind} ${center.display}\n${center.file}:${center.line}`,
    });
  const edges = r.edges.map((x) => ({
    a: x.from,
    b: x.to,
    w: x.n,
    kind: x.kinds.inherit || x.kinds.implement || x.kinds.override ? 'inherit' : '',
    tip: `${r.nodes.find((n) => n.id === x.from).label} → ${r.nodes.find((n) => n.id === x.to).label}: ${Object.entries(x.kinds).map(([k, v]) => `${k} ${v}`).join(', ')}`,
  }));
  const columns = [];
  if (groups.in.length || groups.both.length) columns.push({ x: -300, y: -Math.min(14, groups.in.length + groups.both.length) * 23 - 30, title: center && center.kind.match(/class|struct|interface|record|enum/) ? 'types that use it' : 'callers / users' });
  if (groups.out.length) columns.push({ x: 300, y: -Math.min(14, groups.out.length) * 23 - 30, title: center && center.kind.match(/class|struct|interface|record|enum/) ? 'types it uses' : 'what it calls / uses' });
  if (groups.base.length) columns.push({ x: 0, y: top - 40, title: 'derives from / implements' });
  if (groups.derived.length) columns.push({ x: 0, y: -top + 50, title: 'derived / implementations' });
  graph.setData(nodes, edges, { layout: 'columns', columns });
  graph.setSelected(ui.selected || e.symbol);
  mapMessage(nodes.length > 1 ? '' : 'Nothing in the code uses it or is used by it.', nodes.length <= 1);
  renderLegend('neighborhood');
}

function renderLegend(level) {
  const L = $('legend');
  if (!level) return L.replaceChildren();
  const dot = (color, text, badge) => h('span', null, h('i', { class: 'dot', style: `background:${color}` }, badge || ''), text);
  const items = [];
  if (level === 'types') items.push(dot(KIND_COLOR.class, 'class', 'C'), dot(KIND_COLOR.interface, 'interface', 'I'), dot(KIND_COLOR.struct, 'struct', 'S'), dot(KIND_COLOR.enum, 'enum', 'E'));
  if (level === 'neighborhood') for (const k of ['in', 'out', 'both', 'base', 'derived']) items.push(dot(ROLE[k].color, ROLE[k].title));
  items.push(h('span', null, h('i', { class: 'line' }), 'uses (thicker = more)'), h('span', null, h('i', { class: 'line inherit' }), 'inherits / implements'));
  const hint = level === 'projects' ? 'click a project: its folders' : level === 'folders' ? 'click a folder: its types' : 'click: details · double-click: what is around it';
  L.replaceChildren(...items, h('span', { class: 'muted' }, hint));
}

function mapClick(n) {
  const e = ui.stack[ui.stack.length - 1];
  if (e.level === 'projects') return pushMap({ level: 'folders', project: n.raw.key, title: projName(n.raw.key), tip: n.raw.key });
  if (e.level === 'folders') return pushMap({ level: 'types', project: e.project, folder: n.raw.key, title: n.raw.key.split('/').pop(), tip: n.raw.key });
  if (n.symbol) select(n.symbol);
}

function mapOpen(n) {
  if (n.symbol) openNeighborhood(n.symbol, n.label);
  else mapClick(n);
}

function openNeighborhood(id, label) {
  const top = ui.stack[ui.stack.length - 1];
  if (top && top.level === 'neighborhood' && top.symbol === id) return;
  ui.selected = id;
  if (ui.view !== 'map') showView('map');
  pushMap({ level: 'neighborhood', symbol: id, title: `◎ ${label || id.replace(/^.:/, '').split('(')[0].split('.').slice(-2).join('.')}`, tip: id });
  select(id);
}

// ------------------------------------------------------------------ search

let searchTimer = null;
async function search() {
  const text = $('search').value.trim();
  const box = $('results');
  if (!text) {
    box.hidden = true;
    return;
  }
  box.hidden = false;
  if (!ready()) {
    box.replaceChildren(h('div', { class: 'row muted' }, serverOf(ui.root) ? 'Loading the code base…' : 'Load the code base first.'));
    return;
  }
  try {
    const r = await q('find', { query: text, limit: 40 });
    if (text !== $('search').value.trim()) return;
    box.replaceChildren(
      ...r.items.map((it) =>
        h(
          'div',
          { class: 'row', title: it.id, onmousedown: (ev) => { ev.preventDefault(); pick(it); } },
          h('div', { class: 'name' }, h('span', { class: 'kind' }, it.kind), it.display),
          h('div', { class: 'where' }, `${it.file}:${it.line}`),
        ),
      ),
      r.total > r.items.length ? h('div', { class: 'row muted' }, `+${r.total - r.items.length} more: type more of the name`) : null,
      r.total === 0 ? h('div', { class: 'row muted' }, 'No match.') : null,
    );
  } catch (err) {
    box.replaceChildren(h('div', { class: 'row muted' }, err.message));
  }
}

function pick(it) {
  $('results').hidden = true;
  $('search').blur();
  openNeighborhood(it.id, it.display.split('(')[0]);
}

// ------------------------------------------------------------------ symbol detail (right)

const TABS = { overview: 'Overview', source: 'Source', refs: 'References', calls: 'Calls', hierarchy: 'Hierarchy', impact: 'Impact' };

async function select(id, { tab, line } = {}) {
  ui.selected = id;
  document.body.classList.add('picked');
  if (tab) ui.detailTab = tab;
  ui.mark = line ? { id, line } : null;
  $('newFence').disabled = false;
  graph.setSelected(id);
  const d = $('detail');
  d.replaceChildren(h('div', { class: 'muted pad' }, 'Loading…'));
  let info;
  try {
    info = await q('info', { symbol: id, members: 500 });
  } catch (err) {
    d.replaceChildren(h('div', { class: 'muted pad' }, err.message));
    return;
  }
  if (ui.selected !== id) return;
  ui.selected = info.id;
  const used = Object.values(info.usedBy || {}).reduce((a, b) => a + b, 0);
  const body = h('div', { class: 'dbody' });
  const tabBar = h(
    'div',
    { class: 'tabs' },
    Object.entries(TABS).map(([t, label]) =>
      h('button', { class: `tab${t === ui.detailTab ? ' on' : ''}`, 'data-t': t, onclick: () => { ui.detailTab = t; for (const b of tabBar.children) b.classList.toggle('on', b.dataset.t === t); showTab(info, t, body); } }, label),
    ),
  );
  const loc = info.locations[0];
  d.replaceChildren(
    h(
      'div',
      { class: 'head' },
      h('div', { class: 'title' }, h('span', { class: 'kind' }, info.kind), h('span', { class: 'name' }, info.display)),
      h('div', { class: 'sig mono' }, info.signature),
      info.summary ? h('div', { class: 'summary' }, info.summary) : null,
      h(
        'div',
        { class: 'chips' },
        h('a', { href: '#', class: 'chip mono', title: 'Copy the path', onclick: (ev) => { ev.preventDefault(); copy(`${loc.file}:${loc.start}`); } }, `${loc.file}:${loc.start}`),
        info.locations.length > 1 ? h('span', { class: 'chip' }, `+${info.locations.length - 1} partial files`) : null,
        h('span', { class: 'chip' }, projName(info.project)),
        info.container ? h('a', { href: '#', class: 'chip', onclick: (ev) => { ev.preventDefault(); select(info.containerId); } }, `in ${info.container}`) : null,
        h('span', { class: `chip${used ? '' : ' warn'}` }, used ? `used ${fmtNum(used)}× in ${info.usedByFiles} files` : 'not used'),
        info.derivedTotal ? h('span', { class: 'chip' }, `${info.derivedTotal} derived / implementations`) : null,
        info.isTest ? h('span', { class: 'chip' }, 'test') : null,
      ),
      h(
        'div',
        { class: 'chips' },
        h('button', { class: 'small', onclick: () => openNeighborhood(info.id, info.display.split('(')[0]), title: 'What uses it and what it uses, as a graph' }, '◎ Around it'),
        h('button', { class: 'ghost small', onclick: () => { showView('fences'); fenceForm({ entries: [info.id] }); }, title: 'Draw the boundary of the topic that starts here' }, 'Fence from here'),
        h('button', { class: 'ghost small', onclick: () => copy(info.id), title: 'The stable id agents pass to the roslyn tools' }, 'Copy id'),
      ),
    ),
    tabBar,
    body,
  );
  showTab(info, ui.detailTab, body);
}

const bar = (v, max, cls = '') => h('span', { class: `meter ${cls}`, title: String(v) }, h('i', { style: `width:${Math.max(2, Math.round((100 * v) / Math.max(1, max)))}%` }));
const link = (text, id, opts) => h('a', { href: '#', class: 'sym', title: id, onclick: (ev) => { ev.preventDefault(); select(id, opts); } }, text);

async function showTab(info, tab, el) {
  el.replaceChildren(h('div', { class: 'muted' }, 'Loading…'));
  try {
    if (tab === 'overview') el.replaceChildren(...(await overview(info)));
    else if (tab === 'source') {
      const r = await q('body', { symbol: info.id, maxLines: 600 }).catch((err) => (/spans/.test(err.message) ? q('body', { symbol: info.id, maxLines: 600, from: info.locations[0].start }) : Promise.reject(err)));
      const mark = ui.mark && ui.mark.id === info.id ? ui.mark.line : null;
      el.replaceChildren(...r.parts.map((p) => sourceBlock(p, mark)));
      const hit = el.querySelector('.ln.mark');
      if (hit) hit.scrollIntoView({ block: 'center' });
    } else if (tab === 'refs') {
      const r = await q('refs', { symbol: info.id, limit: 400 });
      el.replaceChildren(
        h('div', { class: 'muted' }, `${fmtNum(r.total)} references in ${r.files} files`),
        r.total ? h('div', { class: 'kinds' }, Object.entries(r.byKind).map(([k, v]) => h('span', { class: 'chip' }, `${k} ${v}`))) : null,
        grouped(r.items, (x) => row(x.line, x.kind, link(x.from, x.fromId, { tab: 'source', line: x.line }), x.via ? `via ${x.via}` : null)),
        r.truncated ? h('div', { class: 'muted' }, `(+${r.total - r.items.length} more)`) : null,
      );
    } else if (tab === 'calls') {
      const [up, down] = await Promise.all([q('calls', { symbol: info.id, direction: 'in', depth: 3, limit: 200 }), info.members ? null : q('calls', { symbol: info.id, direction: 'out', depth: 2, limit: 200 })]);
      el.replaceChildren(
        h('h4', null, `Who reaches it (${up.total}, 3 levels)`),
        callTree(up.items),
        down ? h('h4', null, `What it calls (${down.total}, 2 levels)`) : null,
        down ? callTree(down.items) : null,
        down && down.touches && down.touches.length ? h('h4', null, 'Fields and properties it touches') : null,
        down && down.touches && down.touches.length ? h('div', { class: 'chips' }, down.touches.map((t) => h('span', { class: 'chip' }, `${t.display} · ${t.access}`))) : null,
      );
    } else if (tab === 'hierarchy') {
      const r = await q('hierarchy', { symbol: info.id, limit: 200 });
      const out = [];
      if (r.up.length || r.outside.length) {
        out.push(h('h4', null, 'Derives from / implements'));
        for (const u of r.up) out.push(h('div', { class: 'tree', style: `padding-left:${(u.depth - 1) * 16}px` }, h('span', { class: 'what' }, u.how), link(u.display, u.id), h('span', { class: 'where' }, `${u.file}:${u.line}`)));
        if (r.outside.length) out.push(h('div', { class: 'muted' }, `outside the code: ${r.outside.join(' → ')}`));
      }
      out.push(h('h4', null, `Derived / implementations / overrides (${r.total})`));
      if (!r.down.length) out.push(h('div', { class: 'muted' }, 'None in the code.'));
      for (const x of r.down) out.push(h('div', { class: 'tree', style: `padding-left:${(x.depth - 1) * 16}px` }, h('span', { class: 'what' }, x.how), link(x.display, x.id), x.isAbstract ? h('span', { class: 'chip' }, 'abstract') : null, h('span', { class: 'where' }, `${x.file}:${x.line}`)));
      el.replaceChildren(...out);
    } else if (tab === 'impact') {
      const r = await q('impact', { symbols: [info.id], limit: 100 });
      el.replaceChildren(
        metrics([
          [r.affectedSymbols, 'symbols reached'],
          [r.affectedFiles, 'files'],
          [r.tests, 'tests cover it'],
        ]),
        r.byProject && Object.keys(r.byProject).length ? h('div', { class: 'kinds' }, Object.entries(r.byProject).map(([k, v]) => h('span', { class: 'chip' }, `${projName(k)} ${v}`))) : null,
        ...r.testRuns.map((t) => h('div', null, h('div', { class: 'muted' }, `${t.project}: ${t.tests} tests`), h('pre', { class: 'code' }, t.command))),
        r.noTests ? h('div', { class: 'chip warn' }, 'No test reaches this code.') : null,
        h('h4', null, 'Direct users'),
        h('div', { class: 'list' }, r.direct.map((x) => row(x.line, x.kind, link(x.display, x.id), x.file))),
      );
    }
  } catch (err) {
    el.replaceChildren(h('div', { class: 'muted' }, err.message));
  }
}

async function overview(info) {
  if (info.members) {
    const o = await q('outline', { symbol: info.id });
    const all = o.files.flatMap((f) => f.members);
    const maxLines = Math.max(1, ...all.map((m) => m.lines));
    const maxCx = Math.max(1, ...all.map((m) => m.cx));
    const out = [];
    if (o.bases && o.bases.length) out.push(h('div', { class: 'muted' }, `base chain: ${o.bases.join(' → ')}`));
    const byKind = info.members.byKind || {};
    out.push(h('div', { class: 'kinds' }, Object.entries(byKind).map(([k, v]) => h('span', { class: 'chip' }, `${v} ${v === 1 ? k : plural(k)}`))));
    out.push(h('div', { class: 'cols-head' }, h('span', null, 'line'), h('span', null, 'member'), h('span', null, 'size'), h('span', null, 'branches'), h('span', null, 'uses')));
    for (const f of o.files) {
      if (o.files.length > 1) out.push(h('div', { class: 'file' }, f.file));
      for (const m of f.members)
        out.push(
          h(
            'div',
            { class: `mrow${m.uses ? '' : ' unused'}` },
            h('span', { class: 'ln' }, m.line),
            h('span', { class: 'mname' }, h('span', { class: 'what' }, m.kind), link(m.name, m.id), m.mods.includes('static') ? h('i', { class: 'mod' }, 'static') : null, m.attrs ? h('i', { class: 'mod' }, m.attrs.map((a) => `[${a}]`).join('')) : null),
            m.lines > 1 ? bar(m.lines, maxLines) : h('span'),
            m.cx > 1 ? bar(m.cx, maxCx, m.cx > 25 ? 'bad' : m.cx > 10 ? 'warn' : '') : h('span'),
            h('span', { class: 'uses' }, m.uses || '—'),
          ),
        );
    }
    return out;
  }
  // a member: who calls it and what it calls, one level, plus the source right away
  const [up, down, body] = await Promise.all([
    q('calls', { symbol: info.id, direction: 'in', depth: 1, limit: 30 }),
    q('calls', { symbol: info.id, direction: 'out', depth: 1, limit: 30 }),
    q('body', { symbol: info.id, maxLines: 80 }).catch(() => null),
  ]);
  const list = (items) => h('div', { class: 'list' }, items.map((x) => row(x.sites > 1 ? `${x.sites}×` : '', x.kind === 'call' ? '' : x.kind, link(x.display, x.id), `${x.file}:${x.line}`)));
  return [
    h('h4', null, `Used by (${up.total})`),
    up.items.length ? list(up.items) : h('div', { class: 'muted' }, 'Nothing in the code.'),
    h('h4', null, `Uses (${down.total})`),
    down.items.length ? list(down.items) : h('div', { class: 'muted' }, 'Nothing in the code.'),
    body ? h('h4', null, 'Source') : null,
    ...(body ? body.parts.map((p) => sourceBlock(p, null)) : []),
  ];
}

function sourceBlock(p, mark) {
  const lines = p.text.split('\n');
  const pre = h('pre', { class: 'code src' });
  lines.forEach((text, i) => {
    const n = p.start + i;
    pre.append(h('span', { class: `ln${n === mark ? ' mark' : ''}` }, String(n)), h('span', { class: `lt${n === mark ? ' mark' : ''}` }, `${text}\n`));
  });
  return h('div', null, h('div', { class: 'muted mono' }, `${p.file}:${p.start}-${p.end}${p.more ? ` (+${p.more} more lines)` : ''}`), pre);
}

function callTree(items) {
  if (!items.length) return h('div', { class: 'muted' }, 'Nothing.');
  return h('div', { class: 'list' }, items.map((x) => h('div', { class: 'tree', style: `padding-left:${(x.depth - 1) * 16}px` }, x.kind !== 'call' ? h('span', { class: 'what' }, x.kind) : null, link(x.display, x.id), x.implementations ? h('span', { class: 'chip' }, `${x.implementations} impl.`) : null, h('span', { class: 'where' }, `${x.file}:${x.line}`))));
}

function row(line, what, main, extra) {
  return h('div', { class: 'item' }, h('span', { class: 'ln' }, line), h('span', { class: 'what' }, what || ''), h('span', { class: 'mn' }, main, extra ? h('span', { class: 'where' }, extra) : null));
}
function grouped(items, mk) {
  const out = [];
  let last = null;
  for (const x of items) {
    if (x.file !== last) {
      out.push(h('div', { class: 'file' }, x.file));
      last = x.file;
    }
    out.push(mk(x));
  }
  return h('div', { class: 'list' }, out);
}
const metrics = (list) => h('div', { class: 'metrics' }, list.map(([v, l]) => h('div', { class: 'metric' }, h('b', null, fmtNum(v)), h('span', null, l))));

// ------------------------------------------------------------------ health

function showHealth(tab) {
  ui.healthTab = tab;
  localStorage.setItem('healthTab', tab);
  for (const b of $('healthTabs').children) b.classList.toggle('on', b.dataset.h === tab);
  const body = $('healthBody');
  if (!ready()) {
    body.replaceChildren(h('div', { class: 'empty' }, h('p', { class: 'muted' }, 'Load the code base first.')));
    return;
  }
  if (ui.health[tab]) {
    body.replaceChildren(ui.health[tab]);
    return;
  }
  const el = h('div', null, h('div', { class: 'muted pad' }, tab === 'hotpaths' ? 'Following the calls from every frame method and reading what they run…' : tab === 'rules' ? 'Checking the rules…' : 'Working…'));
  ui.health[tab] = el;
  body.replaceChildren(el);
  ({ hotspots: healthHotspots, hotpaths: healthHotpaths, unused: healthUnused, rules: healthRules, diff: healthDiff })[tab](el).catch((err) => {
    el.replaceChildren(h('div', { class: 'muted pad' }, err.message));
    delete ui.health[tab];
  });
}

const section = (title, note, ...kids) => h('section', { class: 'hsec' }, h('h3', null, title, note ? h('span', { class: 'muted' }, note) : null), ...kids);
const symRow = (x, value, max, cls, label) =>
  h('div', { class: 'hrow' }, h('span', { class: 'val' }, label || fmtNum(value)), bar(value, max, cls), h('span', { class: 'mn' }, link(x.display, x.id)), h('span', { class: 'where' }, `${x.file}:${x.line}`));

async function healthHotspots(el) {
  const r = await api('hotspots', ui.root);
  const t = r.totals;
  const max = (list, k) => Math.max(1, ...list.map((x) => x[k]));
  el.replaceChildren(
    metrics([
      [t.members, 'members with code'],
      [t.avgCx, 'average branches'],
      [t.over10, 'over 10 branches'],
      [t.over25, 'over 25 branches'],
    ]),
    h('p', { class: 'muted' }, 'Branches = cyclomatic complexity: 1 + every if, loop, case, &&, ||, ?:, catch. Over 10 is hard to test, over 25 hard to change safely.'),
    h(
      'div',
      { class: 'hgrid' },
      section('Most branches', null, ...r.complex.map((x) => symRow(x, x.cx, max(r.complex, 'cx'), x.cx > 25 ? 'bad' : x.cx > 10 ? 'warn' : ''))),
      section('Longest', 'lines', ...r.longest.map((x) => symRow(x, x.lines, max(r.longest, 'lines')))),
      section('Used from the most types', 'a change here reaches far', ...r.mostDepended.map((x) => symRow(x, x.types, max(r.mostDepended, 'types')))),
      section('Depend on the most types', 'hard to test alone', ...r.mostDependencies.map((x) => symRow(x, x.types, max(r.mostDependencies, 'types')))),
      section('Biggest types', null, ...r.biggestTypes.map((x) => symRow(x, x.lines, max(r.biggestTypes, 'lines'), '', `${fmtNum(x.lines)} · ${x.members}m`))),
      section(
        'Files to look at first',
        r.churnUsed ? 'branches × commits in 90 days' : 'branches (no git history)',
        ...r.hotFiles.map((f) => h('div', { class: 'hrow' }, h('span', { class: 'val' }, r.churnUsed ? `${f.commits}×` : ''), bar(f.score, max(r.hotFiles, 'score'), 'warn'), h('span', { class: 'mn mono' }, f.file), h('span', { class: 'where' }, `cx ${f.cx}`))),
      ),
    ),
  );
}

async function healthHotpaths(el) {
  const r = await q('hotpaths', { limit: 60, depth: 6 });
  const counts = Object.entries(r.byWhat);
  const kinds = {};
  for (const [k, v] of counts) {
    const key = k.replace(/^new \S+ \(allocates\)$/, 'new (allocates)').replace(/^closure capturing .*/, 'closures (allocate)').replace(/^LINQ \S+.*/, 'LINQ').replace(/^string\.\S+.*/, 'string calls (allocate)');
    kinds[key] = (kinds[key] || 0) + v;
  }
  el.replaceChildren(
    h('p', null, `From ${r.rootsTotal} per-frame method${r.rootsTotal === 1 ? '' : 's'} the calls reach ${fmtNum(r.reached)} members. ${r.total} costly spots in ${r.methods.length}${r.truncated ? '+' : ''} of them.`),
    h('div', { class: 'kinds' }, Object.entries(kinds).sort((a, b) => b[1] - a[1]).map(([k, v]) => h('span', { class: 'chip' }, `${k} ${v}`))),
    h('p', { class: 'muted' }, `Roots: ${r.roots.join(', ')}. Nearest to the frame first; a spot behind an if may not run every frame — the chain shows how it is reached.`),
    ...r.methods.map((m) =>
      h(
        'div',
        { class: 'hp' },
        h('div', { class: 'hp-head' }, link(m.display, m.id, { tab: 'source' }), h('span', { class: 'chip' }, m.depth === 0 ? 'every frame' : `depth ${m.depth}`), h('span', { class: 'where' }, `${m.file}:${m.line}`)),
        m.depth > 0 ? h('div', { class: 'chain muted' }, m.chain) : null,
        ...m.issues.map((i) => h('div', { class: 'issue' }, h('span', { class: 'ln' }, h('a', { href: '#', onclick: (ev) => { ev.preventDefault(); select(m.id, { tab: 'source', line: i.line }); } }, i.line)), h('span', { class: 'what' }, i.what), h('code', null, i.text))),
        m.more ? h('div', { class: 'muted' }, `+${m.more} more`) : null,
      ),
    ),
  );
}

async function healthUnused(el) {
  const r = await q('unused', { limit: 300 });
  const listOf = (rows) => grouped(rows.slice().sort((a, b) => (a.file < b.file ? -1 : a.file > b.file ? 1 : a.line - b.line)), (x) => row(x.line, x.kind, link(x.display.split('.').slice(-2).join('.'), x.id), x.why || (x.lines > 1 ? `${x.lines} lines` : null)));
  el.replaceChildren(
    metrics([
      [r.total, 'not used'],
      [r.lines, 'lines in them'],
      [r.writeOnlyTotal, 'written, never read'],
      [r.maybeTotal, 'probably used another way'],
    ]),
    h('div', { class: 'kinds' }, Object.entries(r.byProject).sort((a, b) => b[1] - a[1]).map(([k, v]) => h('span', { class: 'chip' }, `${projName(k)} ${v}`))),
    h('p', { class: 'muted' }, 'By the compiler\'s references, tests left out. Reflection, scenes and assets are invisible to it: Unity messages, serialized fields and Inspector-callable methods are listed apart.'),
    section('Not used anywhere', r.truncated ? `first ${r.unused.length}` : null, listOf(r.unused)),
    r.writeOnly.length ? section('Written, never read', null, listOf(r.writeOnly)) : null,
    r.maybe.length ? section('Probably used another way', r.maybeTotal > r.maybe.length ? `first ${r.maybe.length}` : null, listOf(r.maybe)) : null,
  );
}

async function healthRules(el) {
  const { file, rules } = await api('rules', ui.root);
  const rel = file.slice(ui.root.length + 1).replace(/\\/g, '/');
  const results = rules.length ? await api('rulesCheck', ui.root) : { rules: [] };
  const byName = new Map(results.rules.map((r) => [r.name, r]));
  const cards = rules.map((rule) => {
    const res = byName.get(rule.name);
    const ok = res && res.total === 0;
    return h(
      'div',
      { class: `rule ${ok ? 'ok' : 'bad'}` },
      h(
        'div',
        { class: 'rule-head' },
        h('b', null, `${ok ? '✓' : '✗'} ${rule.name}`),
        h('span', { class: 'muted' }, res ? (ok ? `kept in ${res.files} files` : `${res.total} use${res.total === 1 ? '' : 's'} in ${res.files} files checked`) : ''),
        h('span', { class: 'btns' }, h('button', { class: 'ghost small', onclick: () => ruleForm(el, rule) }, 'Edit'), h('button', { class: 'ghost small', onclick: async () => { await api('ruleDelete', ui.root, rule.name); rerunHealth('rules'); } }, '×')),
      ),
      h('div', { class: 'muted' }, `in ${rule.in.length ? rule.in.join(', ') : 'everything'} · forbids ${rule.forbid.join(', ')}${rule.except && rule.except.length ? ` · except ${rule.except.join(', ')}` : ''}`),
      rule.why ? h('div', { class: 'why' }, rule.why) : null,
      res && res.total
        ? h(
            'div',
            null,
            h('div', { class: 'kinds' }, Object.entries(res.byUse).map(([k, v]) => h('span', { class: 'chip warn' }, `${k} ${v}`))),
            grouped(res.items, (i) => row(i.line, i.used.split('.').pop(), i.inId ? link(i.in, i.inId, { tab: 'source', line: i.line }) : i.in || '', i.text)),
            res.truncated ? h('div', { class: 'muted' }, `(+${res.total - res.items.length} more)`) : null,
          )
        : null,
    );
  });
  el.replaceChildren(
    h('p', null, 'Rules the code must keep: what a part of it may not use. ', h('span', { class: 'muted' }, `Kept in ${rel}, in the code base, so agents (roslyn_rules) and your team see the same rules.`)),
    h('div', { class: 'chips' }, h('button', { class: 'small', onclick: () => ruleForm(el, null) }, '+ New rule'), rules.length ? h('button', { class: 'ghost small', onclick: () => rerunHealth('rules') }, 'Check again') : null),
    h('div', { class: 'rule-form-slot' }),
    ...(rules.length ? cards : [h('div', { class: 'empty' }, h('p', { class: 'muted' }, 'No rules yet. Examples: the simulation must not use UnityEngine; no float or System.Random in deterministic code; UI must not touch networking.'))]),
  );
}

function ruleForm(el, rule) {
  const slot = el.querySelector('.rule-form-slot');
  const f = {
    name: h('input', { value: rule ? rule.name : '', placeholder: 'Sim stays deterministic' }),
    in: h('input', { value: rule ? rule.in.join(', ') : '', placeholder: 'projects, namespaces, or folders/ (empty = everything)' }),
    forbid: h('input', { value: rule ? rule.forbid.join(', ') : '', placeholder: 'UnityEngine, float, double, System.Random, System.DateTime.Now' }),
    except: h('input', { value: rule && rule.except ? rule.except.join(', ') : '', placeholder: 'allowed names or folders/ (optional)' }),
    why: h('input', { value: rule && rule.why ? rule.why : '', placeholder: 'why the rule exists (optional, agents read it)' }),
  };
  const split = (v) => v.split(',').map((s) => s.trim()).filter(Boolean);
  slot.replaceChildren(
    h(
      'div',
      { class: 'form rule-form' },
      h('label', null, 'Name'), f.name,
      h('label', null, 'In'), f.in,
      h('label', null, 'Must not use'), f.forbid,
      h('label', null, 'Except'), f.except,
      h('label', null, 'Why'), f.why,
      h('span'),
      h(
        'div',
        { class: 'chips' },
        h('button', { class: 'small', onclick: async () => {
          try {
            await api('ruleSave', ui.root, { name: f.name.value, in: split(f.in.value), forbid: split(f.forbid.value), except: split(f.except.value), why: f.why.value.trim() || undefined }, rule && rule.name);
            rerunHealth('rules');
          } catch (err) {
            say(err.message, true);
          }
        } }, 'Save and check'),
        h('button', { class: 'ghost small', onclick: () => slot.replaceChildren() }, 'Cancel'),
      ),
    ),
  );
  f.name.focus();
}

async function healthDiff(el) {
  const base = h('input', { value: localStorage.getItem('diffBase') || 'HEAD', class: 'mono', style: 'width:160px' });
  const out = h('div', null, h('div', { class: 'muted' }, 'Reading git…'));
  const run = async () => {
    localStorage.setItem('diffBase', base.value.trim() || 'HEAD');
    out.replaceChildren(h('div', { class: 'muted' }, 'Comparing…'));
    try {
      const r = await api('diff', ui.root, base.value.trim() || 'HEAD');
      const t = r.totals;
      if (!r.filesTotal) {
        out.replaceChildren(h('div', { class: 'empty' }, h('p', { class: 'muted' }, `No C# declaration changed since ${r.base} (comments, formatting and other files do not count).`)));
        return;
      }
      const sym = (x, mark) => h('a', { href: '#', class: 'sym', onclick: (ev) => { ev.preventDefault(); select(x.display.replace(/^.*?([^.]+\.[^.(]+)(\(.*)?$/, '$1'), { tab: 'source' }).catch(() => {}); } }, `${mark} ${x.display}`);
      const i = r.impact;
      out.replaceChildren(
        metrics([
          [r.filesTotal, 'files'],
          [t.added, 'added'],
          [t.removed, 'removed'],
          [t.signature, 'signatures changed'],
          [t.body, 'bodies changed'],
        ]),
        i
          ? h(
              'div',
              { class: `impact ${i.noTests ? 'warn' : ''}` },
              h('b', null, `The changes reach ${fmtNum(i.affectedSymbols)} symbols in ${fmtNum(i.affectedFiles)} files. `),
              i.noTests ? 'No test covers the changed code.' : `${i.tests} test${i.tests === 1 ? ' covers' : 's cover'} it:`,
              ...(i.testRuns || []).map((tr) => h('pre', { class: 'code' }, tr.command)),
            )
          : null,
        ...r.files.map((f) =>
          h(
            'div',
            { class: 'dfile' },
            h('div', { class: 'file' }, f.file, f.status === 'A' ? h('span', { class: 'chip ok' }, 'new') : f.status === 'D' ? h('span', { class: 'chip warn' }, 'deleted') : null),
            ...f.signature.map((x) => h('div', { class: 'dline sig' }, sym(x, '~'), h('div', { class: 'mono was' }, `was ${x.before}`), h('div', { class: 'mono now' }, `now ${x.after}`))),
            ...f.added.map((x) => h('div', { class: 'dline add' }, sym(x, '+'))),
            ...f.removed.map((x) => h('div', { class: 'dline del' }, `− ${x.display}`)),
            f.body.length ? h('div', { class: 'dline body' }, h('span', { class: 'muted' }, 'body changed: '), ...f.body.map((x) => sym(x, ''))) : null,
          ),
        ),
      );
    } catch (err) {
      out.replaceChildren(h('div', { class: 'muted' }, err.message));
    }
  };
  base.addEventListener('keydown', (e) => e.key === 'Enter' && run());
  el.replaceChildren(
    h('div', { class: 'chips' }, h('span', null, 'Changes since'), base, h('button', { class: 'small', onclick: run }, 'Compare'), h('span', { class: 'muted' }, 'HEAD = your uncommitted work; a branch (main) = the whole branch.')),
    out,
  );
  await run();
}

function rerunHealth(tab) {
  delete ui.health[tab];
  if (ui.view === 'health' && ui.healthTab === tab) showHealth(tab);
}

// ------------------------------------------------------------------ fences

function sparkline(history) {
  const vals = history.map((x) => x.insideFiles);
  if (vals.length < 2) return null;
  const w = 120;
  const hgt = 22;
  const max = Math.max(...vals);
  const min = Math.min(...vals);
  const pts = vals.map((v, i) => `${(i / (vals.length - 1)) * w},${hgt - 2 - ((v - min) / Math.max(1, max - min)) * (hgt - 4)}`).join(' ');
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  svg.setAttribute('class', 'spark');
  svg.setAttribute('width', w);
  svg.setAttribute('height', hgt);
  const line = document.createElementNS('http://www.w3.org/2000/svg', 'polyline');
  line.setAttribute('points', pts);
  svg.append(line);
  return svg;
}

async function renderFences() {
  const box = $('fenceList');
  if (!ui.root) return box.replaceChildren();
  const list = await api('fences', ui.root).catch(() => []);
  box.replaceChildren(
    ...(list.length
      ? list.map((f) =>
          h(
            'div',
            { class: 'fence', onclick: () => drawFence({ entries: f.entries }, f.name), title: `From ${f.entries.join(', ')}` },
            h(
              'div',
              { class: 'top' },
              h('b', null, f.name),
              h(
                'span',
                { class: 'btns' },
                h('button', { class: 'ghost small', onclick: (ev) => { ev.stopPropagation(); checkFence(f.name); }, title: 'Compare the uncommitted changes with the fence' }, 'Check'),
                h('button', { class: 'ghost small', onclick: async (ev) => { ev.stopPropagation(); await api('fenceDelete', ui.root, f.name); renderFences(); }, title: 'Delete' }, '×'),
              ),
            ),
            h('div', { class: 'where muted' }, `${f.metrics.insideFiles} files inside · ${f.metrics.borderInFiles} on the border`),
            sparkline(f.history),
          ),
        )
      : [h('div', { class: 'fence muted' }, 'None yet. Select a symbol, then + from selection; or ask an agent (roslyn_fence with save).')]),
  );
}

function fenceForm(params = {}, name = '') {
  const d = $('fenceBody');
  const f = {
    entries: h('input', { value: (params.entries || [ui.selected]).filter(Boolean).join(', ') }),
    depth: h('input', { type: 'number', value: params.depth || 4 }),
    hubLimit: h('input', { type: 'number', value: params.hubLimit || 30 }),
    scope: h('input', { value: (params.scope || []).join(', '), placeholder: 'namespaces or folders (empty = anywhere)' }),
    stop: h('input', { value: (params.stop || []).join(', '), placeholder: 'symbols, namespaces or folders never to enter' }),
    name: h('input', { value: name, placeholder: 'name to save it under (optional)' }),
  };
  const out = h('div');
  const read = () => ({
    entries: f.entries.value.split(',').map((s) => s.trim()).filter(Boolean),
    depth: Number(f.depth.value) || 4,
    hubLimit: Number(f.hubLimit.value) || 30,
    scope: f.scope.value.split(',').map((s) => s.trim()).filter(Boolean),
    stop: f.stop.value.split(',').map((s) => s.trim()).filter(Boolean),
  });
  d.replaceChildren(
    h('details', { class: 'fence-form', open: !name },
      h('summary', null, name ? `Fence "${name}"` : 'New fence'),
      h('p', { class: 'muted' }, 'From the entry points, follow calls and field use outward. Inside = where the topic lives; border = what touches it from outside. Code used by more members than the hub limit is shared and stops the fence.'),
      h('div', { class: 'form' },
        h('label', null, 'Entry points'), f.entries,
        h('label', null, 'Depth'), f.depth,
        h('label', null, 'Hub limit'), f.hubLimit,
        h('label', null, 'Only into'), f.scope,
        h('label', null, 'Never into'), f.stop,
        h('label', null, 'Save as'), f.name,
      ),
      h('div', { class: 'chips' },
        h('button', { onclick: () => drawFence(read(), f.name.value.trim(), out) }, 'Draw'),
        h('button', { class: 'ghost', onclick: async () => {
          const n = f.name.value.trim();
          if (!n) return say('Give the fence a name first.', true);
          try {
            await api('fenceSave', ui.root, n, read());
            say(`Saved fence "${n}".`);
            renderFences();
          } catch (err) {
            say(err.message, true);
          }
        } }, 'Save'),
      ),
    ),
    out,
  );
  return out;
}

let fenceGraph = null;
async function drawFence(params, name = '', out) {
  if (ui.view !== 'fences') showView('fences');
  out = out || fenceForm(params, name);
  out.replaceChildren(h('div', { class: 'muted' }, 'Drawing…'));
  try {
    const r = await q('fence', { ...params, limit: 40 });
    const form = $('fenceBody').querySelector('.fence-form');
    if (form) form.open = false;
    const m = r.metrics;
    const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    svg.setAttribute('class', 'graph fence-graph');
    out.replaceChildren(
      metrics([
        [m.insideFiles, 'files inside'],
        [m.insideTypes, 'types inside'],
        [m.insideSymbols, 'symbols inside'],
        [m.borderInFiles, 'files on the border'],
        [m.borderInEdges, 'uses from outside'],
        [m.borderOutTypes, 'outside types used'],
      ]),
      h('div', { class: 'fence-graph-wrap' }, svg),
      h('div', { class: 'g-legend static' }, h('span', null, h('i', { class: 'dot', style: `background:${GRAPH_PALETTE[2]}` }), 'border in: outside files that use the topic'), h('span', null, h('i', { class: 'dot', style: `background:${GRAPH_PALETTE[1]}` }), 'inside: the files of the topic'), h('span', null, h('i', { class: 'dot', style: `background:${GRAPH_PALETTE[0]}` }), 'border out: what it depends on')),
      h('h3', null, 'Surface: what the outside uses most'),
      h('div', { class: 'list' }, r.surface.map((s) => row(s.files, s.kinds, link(s.symbol, s.id), `${s.n} uses`))),
      h('h3', null, 'Border in'),
      h('div', { class: 'list' }, r.borderIn.map((b) => row(b.n, b.alsoInside ? 'also inside' : b.test ? 'tests' : '', h('span', { class: 'mono' }, b.file), b.examples.map((e) => `${e.from} → ${e.to}`).join('; ')))),
      h('h3', null, 'Border out'),
      h('div', { class: 'list' }, r.borderOut.map((b) => row(b.n, b.reason, b.type, b.members.join(', ')))),
      r.state && r.state.length ? h('h3', null, 'Static state it shares') : null,
      r.state && r.state.length
        ? h('div', { class: 'list' }, r.state.map((x) => row(x.reads + x.writes, x.mutable ? 'mutable' : 'readonly', link(x.symbol, x.id), `reads ${x.reads}, writes ${x.writes}${x.writtenOutside ? `, written outside ${x.writtenOutside}×` : ''}`)))
        : null,
    );
    // the fence as a graph: border in → inside files → border out
    const nodes = [];
    const edges = [];
    const short = (f) => f.split('/').pop();
    const col = (list, x, color, mk) => list.forEach((it, i) => nodes.push({ ...mk(it), x, y: (i - (list.length - 1) / 2) * 52, color, big: true }));
    const inside = r.inside.slice(0, 16);
    const bin = r.borderIn.filter((b) => !b.alsoInside).slice(0, 12);
    const bout = r.borderOut.slice(0, 12);
    const maxIn = Math.max(1, ...inside.map((f) => f.n));
    col(inside, 0, GRAPH_PALETTE[1], (f) => ({ id: `i:${f.file}`, label: short(f.file), sub: f.types.slice(0, 2).join(', '), r: 7 + 10 * Math.sqrt(f.n / maxIn), tip: `${f.file}\n${f.types.join(', ')}` }));
    col(bin, -300, GRAPH_PALETTE[2], (b) => ({ id: `b:${b.file}`, label: short(b.file), sub: b.test ? 'tests' : null, r: 6 + Math.min(10, Math.sqrt(b.n) * 2), tip: `${b.file}\n${b.examples.map((e) => `${e.from} → ${e.to}`).join('\n')}` }));
    col(bout, 300, GRAPH_PALETTE[0], (b) => ({ id: `o:${b.type}`, label: b.type, sub: b.reason, r: 6 + Math.min(10, Math.sqrt(b.n) * 2), tip: `${b.type} (${b.reason})\n${b.members.join(', ')}` }));
    const typeFile = new Map();
    for (const f of inside) for (const t of f.types) typeFile.set(t, `i:${f.file}`);
    for (const b of bin)
      for (const e of b.examples) {
        const to = typeFile.get(String(e.to).split('.')[0]);
        if (to) edges.push({ a: `b:${b.file}`, b: to, w: 1, tip: `${e.from} → ${e.to}` });
      }
    const shown = new Set(inside.map((f) => f.file));
    for (const b of bout) for (const u of b.users || []) if (shown.has(u)) edges.push({ a: `i:${u}`, b: `o:${b.type}`, w: b.n, tip: `${u} uses ${b.type}` });
    requestAnimationFrame(() => {
      fenceGraph = new CodeGraph(svg, { onClick: () => {} });
      fenceGraph.setData(nodes, edges, {
        layout: 'columns',
        columns: [
          { x: -300, y: -(bin.length / 2) * 52 - 34, title: `border in (${r.metrics.borderInFiles})` },
          { x: 0, y: -(inside.length / 2) * 52 - 34, title: `inside (${m.insideFiles} files)` },
          { x: 300, y: -(bout.length / 2) * 52 - 34, title: `border out (${r.borderOut.length})` },
        ],
      });
    });
  } catch (err) {
    out.replaceChildren(h('div', { class: 'muted' }, err.message));
  }
}

async function checkFence(name) {
  try {
    const c = await api('fenceCheck', ui.root, name);
    say(`Fence "${name}": ${c.changed} changed .cs files, ${c.inside.length} inside, ${c.outside.length} outside.${c.outside.length ? `\nOutside: ${c.outside.join(', ')}` : ''}${c.trend ? `\nTrend: ${c.trend}` : ''}`, c.outside.length > 0);
    renderFences();
  } catch (err) {
    say(err.message, true);
  }
}

// ------------------------------------------------------------------ welcome

function renderWelcomeNotes() {
  const box = $('notes');
  if (!box || !ui.status) return;
  const s = ui.status;
  box.replaceChildren(
    h('div', { class: 'muted' }, `${s.solutions.join(', ')} · ${s.projects.length} projects · read in ${(s.readMs / 1000).toFixed(1)} s, indexed in ${(s.indexMs / 1000).toFixed(1)} s${s.fromCache ? ' (saved project list)' : ''}`),
    s.notes.length ? h('ul', null, s.notes.map((n) => h('li', null, n))) : null,
  );
}

// ------------------------------------------------------------------ wiring

function switchRoot(root) {
  ui.root = root;
  localStorage.setItem('root', root);
  ui.status = null;
  ui.stack = [];
  ui.selected = null;
  ui.health = {};
  lastServerState = '';
  renderFences();
  onState(ui.state);
}

$('root').addEventListener('change', () => switchRoot($('root').value));
$('open').addEventListener('click', async () => {
  try {
    const root = await api('pickFolder');
    if (root) {
      switchRoot(root);
      await api('start', root);
    }
  } catch (err) {
    say(err.message, true);
  }
});
$('start').addEventListener('click', () => api('start', ui.root).catch((err) => say(err.message, true)));
$('stop').addEventListener('click', () => api('stop', ui.root));
$('reload').addEventListener('click', async () => {
  try {
    await api('reload', ui.root, true);
    say('Rebuilding: reading the projects with MSBuild and indexing everything again.');
  } catch (err) {
    say(err.message, true);
  }
});
$('settingsBtn').addEventListener('click', () => ($('settings').hidden = !$('settings').hidden));
$('idle').addEventListener('change', () => api('setSettings', { idleMinutes: Number($('idle').value) }));
$('maxServers').addEventListener('change', () => api('setSettings', { maxServers: Number($('maxServers').value) }));
$('search').addEventListener('input', () => {
  clearTimeout(searchTimer);
  searchTimer = setTimeout(search, 160);
});
$('search').addEventListener('focus', () => $('search').value.trim() && search());
$('search').addEventListener('blur', () => setTimeout(() => ($('results').hidden = true), 150));
$('search').addEventListener('keydown', (e) => {
  if (e.key === 'Enter') {
    const first = $('results').querySelector('.row[title]');
    if (first) first.dispatchEvent(new MouseEvent('mousedown'));
  } else if (e.key === 'Escape') $('results').hidden = true;
});
$('newFence').addEventListener('click', () => fenceForm({ entries: [ui.selected] }));
for (const b of $('views').children) b.addEventListener('click', () => showView(b.dataset.view));
for (const b of $('healthTabs').children) b.addEventListener('click', () => showHealth(b.dataset.h));
$('fit').addEventListener('click', () => graph.fit());
$('back').addEventListener('click', () => {
  if (ui.stack.length < 2) return;
  ui.stack.pop();
  drawMap();
});
$('refresh').addEventListener('click', (e) => {
  e.preventDefault();
  ui.health = {};
  showView(ui.view);
});
window.addEventListener('keydown', (e) => {
  if (e.key === '/' && document.activeElement.tagName !== 'INPUT') {
    e.preventDefault();
    $('search').focus();
  } else if (e.key === 'Backspace' && document.activeElement.tagName !== 'INPUT' && ui.view === 'map') $('back').click();
});

if (inVice) {
  window.vice.on('state', (st) => onState(st));
  window.vice.on('fences', () => renderFences());
  window.vice.on('rules', (p) => p && p.root && p.root.toLowerCase() === ui.root.toLowerCase() && rerunHealth('rules'));
  window.vice.on('updated', (p) => {
    if (!p || !p.root || p.root.toLowerCase() !== ui.root.toLowerCase()) return;
    // the code changed: say so, redraw only when asked (a moving map is hard to read)
    ui.changed = true;
    $('changed').hidden = false;
  });
  api('state').then(async (st) => {
    showView(ui.view);
    await onState(st);
    renderFences();
    $('agentToolsNote').textContent = (await api('agentTools'))
      ? 'Agents get the roslyn_* tools through Agent Tools (switch single tools off there to save tokens).'
      : 'Install Agent Tools to give agents the roslyn_* tools.';
  });
} else showView(ui.view);
