'use strict';
// replaceChildren / append write null as the text "null": skip empty slots everywhere
for (const name of ['replaceChildren', 'append']) {
  const orig = Element.prototype[name];
  Element.prototype[name] = function (...kids) {
    return orig.apply(this, kids.filter((k) => k !== null && k !== undefined && k !== false));
  };
}
// Code Intel tab: pick a code base, look symbols up, draw and track fences. No polling: the backend
// pushes 'state' when something changes.

const $ = (id) => document.getElementById(id);
const inVice = !!window.vice;

function h(tag, props, ...kids) {
  const el = document.createElement(tag);
  for (const [k, v] of Object.entries(props || {})) {
    if (v === undefined || v === null || v === false) continue;
    if (k === 'class') el.className = v;
    else if (k.startsWith('on')) el.addEventListener(k.slice(2), v);
    else if (k === 'text') el.textContent = v;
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

let notice = null;
function say(text, bad = false) {
  const n = $('notice');
  if (!text) {
    n.hidden = true;
    return;
  }
  n.hidden = false;
  n.textContent = text;
  n.classList.toggle('bad', bad);
  clearTimeout(notice);
  if (!bad) notice = setTimeout(() => (n.hidden = true), 6000);
}

const ui = {
  state: null,
  root: localStorage.getItem('root') || '',
  status: null,
  selected: null, // symbol id
  tab: 'refs',
};
const q = (method, params) => api('query', ui.root, method, params);
const fmtNum = (n) => (typeof n === 'number' ? n.toLocaleString() : n);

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
  if (now !== lastServerState) {
    lastServerState = now;
    if (now === 'ready') {
      ui.status = await api('status', ui.root).catch(() => null);
      renderWelcomeNotes();
      if ($('search').value.trim()) search();
    }
  }
  renderBar();
}

// ------------------------------------------------------------------ search

let searchTimer = null;
async function search() {
  const text = $('search').value.trim();
  const box = $('results');
  if (!text) {
    box.replaceChildren();
    return;
  }
  const s = serverOf(ui.root);
  if (!s || s.state !== 'ready') {
    box.replaceChildren(h('div', { class: 'row muted' }, s && s.state !== 'stopped' ? 'Loading the code base…' : 'Load the code base first.'));
    return;
  }
  try {
    const r = await q('find', { query: text, limit: 60 });
    if (text !== $('search').value.trim()) return;
    box.replaceChildren(
      ...r.items.map((it) =>
        h(
          'div',
          { class: `row${it.id === ui.selected ? ' sel' : ''}`, onclick: () => select(it.id), title: it.id },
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

// ------------------------------------------------------------------ symbol detail

async function select(id) {
  ui.selected = id;
  $('newFence').disabled = false;
  for (const row of document.querySelectorAll('.results .row')) row.classList.toggle('sel', row.title === id);
  const d = $('detail');
  d.replaceChildren(h('div', { class: 'muted' }, 'Loading…'));
  let info;
  try {
    info = await q('info', { symbol: id, members: 500 });
  } catch (err) {
    d.replaceChildren(h('div', { class: 'muted' }, err.message));
    return;
  }
  if (ui.selected !== id) return;
  const chips = [];
  for (const [k, v] of Object.entries(info.usedBy || {})) chips.push(`${k} ${v}`);
  const tabs = info.members ? ['members', 'refs', 'callers', 'source', 'impact'] : ['refs', 'callers', 'callees', 'source', 'impact'];
  if (!tabs.includes(ui.tab)) ui.tab = tabs[0];
  const body = h('div');
  const tabBar = h(
    'div',
    { class: 'tabs' },
    tabs.map((t) =>
      h('button', { class: `tab${t === ui.tab ? ' on' : ''}`, onclick: () => { ui.tab = t; for (const b of tabBar.children) b.classList.toggle('on', b.textContent === label(t)); showTab(info, t, body); } }, label(t)),
    ),
  );
  d.replaceChildren(
    h(
      'div',
      { class: 'head' },
      h('div', { class: 'title' }, h('span', { class: 'kind' }, info.kind), info.display),
      h('div', { class: 'sig' }, info.signature),
      info.summary ? h('div', { class: 'summary' }, info.summary) : null,
      h(
        'div',
        { class: 'chips' },
        info.locations.map((l) => h('span', { class: 'chip mono' }, `${l.file}:${l.start}-${l.end}`)),
        h('span', { class: 'chip' }, info.project),
        chips.length ? h('span', { class: 'chip' }, `used: ${chips.join(', ')} in ${info.usedByFiles} files`) : h('span', { class: 'chip' }, 'not used'),
        info.bases.length ? h('span', { class: 'chip' }, `implements ${info.bases.join(', ')}`) : null,
        info.derivedTotal ? h('span', { class: 'chip' }, `${info.derivedTotal} implementations`) : null,
        info.isTest ? h('span', { class: 'chip' }, 'test') : null,
      ),
      h('div', { class: 'chips' }, h('span', { class: 'chip mono', title: 'Stable id agents pass to the tools' }, info.id)),
    ),
    tabBar,
    body,
  );
  showTab(info, ui.tab, body);
}

const label = (t) => ({ members: 'Members', refs: 'References', callers: 'Callers', callees: 'Calls', source: 'Source', impact: 'Impact' })[t];

async function showTab(info, tab, el) {
  el.replaceChildren(h('div', { class: 'muted' }, 'Loading…'));
  try {
    if (tab === 'members') {
      const m = info.members;
      let last = null;
      const rows = [];
      for (const x of m.items) {
        if (x.file && x.file !== last) {
          rows.push(h('div', { class: 'file' }, x.file));
          last = x.file;
        }
        rows.push(item(x.line, x.kind, x.display + (x.uses ? `  · ${x.uses} uses` : ''), () => select(x.id)));
      }
      el.replaceChildren(h('div', { class: 'muted' }, `${m.total} members`), h('div', { class: 'list' }, rows));
    } else if (tab === 'refs') {
      const r = await q('refs', { symbol: info.id, limit: 400 });
      el.replaceChildren(h('div', { class: 'muted' }, `${r.total} references in ${r.files} files`), grouped(r.items, (x) => item(x.line, x.kind, x.from + (x.via ? `  (via ${x.via})` : ''), () => select(x.fromId))), more(r));
    } else if (tab === 'callers' || tab === 'callees') {
      const r = await q('calls', { symbol: info.id, direction: tab === 'callers' ? 'in' : 'out', depth: 3, limit: 300 });
      el.replaceChildren(
        h('div', { class: 'muted' }, `${r.total} ${tab === 'callers' ? 'callers' : 'callees'} (3 levels)`),
        h('div', { class: 'list' }, r.items.map((x) => item('', x.kind === 'call' ? '' : x.kind, `${'   '.repeat(x.depth - 1)}${x.display}  ${x.file}:${x.line}`, () => select(x.id)))),
        more(r),
      );
    } else if (tab === 'source') {
      const r = await q('body', { symbol: info.id, maxLines: 400 });
      el.replaceChildren(...r.parts.map((p) => h('div', null, h('div', { class: 'muted mono' }, `${p.file}:${p.start}-${p.end}`), h('pre', { class: 'code' }, p.text))));
    } else if (tab === 'impact') {
      const r = await q('impact', { symbols: [info.id], limit: 100 });
      el.replaceChildren(
        metrics([
          [r.affectedSymbols, 'symbols reached'],
          [r.affectedFiles, 'files'],
          [r.tests, 'tests cover it'],
        ]),
        ...r.testRuns.map((t) => h('div', null, h('div', { class: 'muted' }, `${t.project}: ${t.tests} tests`), h('pre', { class: 'code' }, t.command))),
        h('div', { class: 'muted' }, 'Direct users'),
        h('div', { class: 'list' }, r.direct.map((x) => item(x.line, x.kind, `${x.display}  ${x.file}`, () => select(x.id)))),
      );
    }
  } catch (err) {
    el.replaceChildren(h('div', { class: 'muted' }, err.message));
  }
}

function item(line, what, text, onclick) {
  return h('div', { class: 'item', onclick }, h('span', { class: 'ln' }, line), h('span', { class: 'what' }, what), h('span', null, text));
}
function grouped(items, row) {
  const out = [];
  let last = null;
  for (const x of items) {
    if (x.file !== last) {
      out.push(h('div', { class: 'file' }, x.file));
      last = x.file;
    }
    out.push(row(x));
  }
  return h('div', { class: 'list' }, out);
}
const more = (r) => (r.truncated ? h('div', { class: 'muted' }, `(+${r.total - r.items.length} more)`) : null);
const metrics = (list) => h('div', { class: 'metrics' }, list.map(([v, l]) => h('div', { class: 'metric' }, h('b', null, fmtNum(v)), h('span', null, l))));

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
  if (!ui.root) {
    box.replaceChildren();
    return;
  }
  const list = await api('fences', ui.root).catch(() => []);
  box.replaceChildren(
    ...(list.length
      ? list.map((f) =>
          h(
            'div',
            { class: 'fence' },
            h(
              'div',
              { class: 'top' },
              h('b', null, f.name),
              h(
                'span',
                { class: 'btns' },
                h('button', { class: 'ghost small', onclick: () => drawFence({ entries: f.entries }, f.name), title: 'Draw it again' }, 'Open'),
                h('button', { class: 'ghost small', onclick: () => checkFence(f.name), title: 'Compare the uncommitted changes with the fence' }, 'Check'),
                h('button', { class: 'ghost small', onclick: async () => { await api('fenceDelete', ui.root, f.name); renderFences(); }, title: 'Delete' }, '×'),
              ),
            ),
            h('div', { class: 'where muted' }, `${f.metrics.insideFiles} files inside · ${f.metrics.borderInFiles} on the border`),
            sparkline(f.history),
          ),
        )
      : [h('div', { class: 'fence muted' }, 'None yet. Select a symbol and draw one, or ask an agent (code-intel_fence with save).')]),
  );
}

function fenceForm(params = {}, name = '') {
  const d = $('detail');
  const f = {
    entries: h('input', { value: (params.entries || [ui.selected]).join(', ') }),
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
    h('h2', null, 'Fence'),
    h('p', { class: 'muted' }, 'From the entry points, follow calls and field use outward. Inside = where the topic lives; border = what touches it from outside. Widely shared code (used by more members than the hub limit) stops the fence.'),
    h(
      'div',
      { class: 'form' },
      h('label', null, 'Entry points'), f.entries,
      h('label', null, 'Depth'), f.depth,
      h('label', null, 'Hub limit'), f.hubLimit,
      h('label', null, 'Only into'), f.scope,
      h('label', null, 'Never into'), f.stop,
      h('label', null, 'Save as'), f.name,
    ),
    h(
      'div',
      { class: 'chips' },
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
    out,
  );
  return out;
}

async function drawFence(params, name = '', out) {
  out = out || fenceForm(params, name);
  out.replaceChildren(h('div', { class: 'muted' }, 'Drawing…'));
  try {
    const r = await q('fence', { ...params, limit: 60 });
    const m = r.metrics;
    out.replaceChildren(
      metrics([
        [m.insideFiles, 'files inside'],
        [m.insideTypes, 'types inside'],
        [m.insideSymbols, 'symbols inside'],
        [m.borderInFiles, 'files on the border'],
        [m.borderInEdges, 'uses from outside'],
        [m.borderOutTypes, 'outside types used'],
      ]),
      h('h3', null, 'Inside'),
      h('div', { class: 'list' }, r.inside.map((f) => item(f.n, '', `${f.file}  (${f.types.join(', ')})`))),
      h('h3', null, 'Surface: what the outside uses most'),
      h('div', { class: 'list' }, r.surface.map((s) => item(s.files, s.kinds, `${s.symbol}  · ${s.n} uses`, () => select(s.id)))),
      h('h3', null, 'Border in'),
      h('div', { class: 'list' }, r.borderIn.map((b) => item(b.n, b.test ? 'tests' : '', `${b.file}: ${b.examples.map((e) => `${e.from} → ${e.to}`).join('; ')}`))),
      h('h3', null, 'Border out'),
      h('div', { class: 'list' }, r.borderOut.map((b) => item(b.n, b.reason, `${b.type}${b.members.length ? `: ${b.members.join(', ')}` : ''}`))),
    );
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

// ------------------------------------------------------------------ welcome / notes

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

$('root').addEventListener('change', () => {
  ui.root = $('root').value;
  localStorage.setItem('root', ui.root);
  ui.status = null;
  lastServerState = '';
  $('results').replaceChildren();
  renderFences();
  onState(ui.state);
});
$('open').addEventListener('click', async () => {
  try {
    const root = await api('pickFolder');
    if (root) {
      ui.root = root;
      localStorage.setItem('root', root);
      renderFences();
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
  searchTimer = setTimeout(search, 180);
});
$('newFence').addEventListener('click', () => fenceForm({ entries: [ui.selected] }));

if (inVice) {
  window.vice.on('state', (st) => onState(st));
  window.vice.on('fences', () => renderFences());
  api('state').then(async (st) => {
    await onState(st);
    renderFences();
    $('agentToolsNote').textContent = (await api('agentTools'))
      ? 'Agents get the code-intel_* tools through Agent Tools (switch single tools off there to save tokens).'
      : 'Install Agent Tools to give agents the code-intel_* tools.';
  });
}
