'use strict';
// Text for the navigation / code health / check tools (outline, hierarchy, unused, hotspots, hotpaths, rules, diff).

const { counts } = require('./format');

const more = (shown, total, hint) => (total > shown ? `\n(+${total - shown} more${hint ? `: ${hint}` : ''})` : '');
const at = (x) => `${x.file}:${x.line}`;

function outlineMember(m) {
  const bits = [];
  if (m.mods) bits.push(m.mods);
  if (m.attrs) bits.push(m.attrs.map((a) => `[${a}]`).join(''));
  const size = m.lines > 1 ? `  ${m.lines} lines${m.cx > 1 ? `, cx ${m.cx}` : ''}` : '';
  return `  ${String(m.line).padStart(5)}  ${m.kind} ${m.name}${bits.length ? `  (${bits.join(' ')})` : ''}${size}  · ${m.uses} use${m.uses === 1 ? '' : 's'}`;
}

function outline(r) {
  const out = [];
  if (r.type) {
    out.push(`${r.type.kind} ${r.type.display}  ${r.type.file}:${r.type.line}${r.bases && r.bases.length ? `  : ${r.bases.join(' → ')}` : ''}`);
    for (const f of r.files) {
      out.push(`${f.file}:`);
      for (const m of f.members) out.push(outlineMember(m));
    }
    return out.join('\n');
  }
  out.push(`${r.file}  (${r.project}, ${r.lines} lines, ${r.types.length} type${r.types.length === 1 ? '' : 's'})`);
  for (const t of r.types) {
    out.push(`\n${String(t.line).padStart(5)}  ${t.kind} ${t.display}${t.bases && t.bases.length ? `  : ${t.bases.join(' → ')}` : ''}${t.partial ? `  (also in ${t.partial.join(', ')})` : ''}`);
    for (const m of t.members) out.push(outlineMember(m));
  }
  for (const m of r.loose || []) out.push(outlineMember(m));
  return out.join('\n');
}

function hierarchy(r) {
  const out = [`${r.kind} ${r.display}  ${at(r)}`];
  if (r.up.length || (r.outside && r.outside.length)) {
    out.push('up (what it derives from / overrides / implements):');
    for (const u of r.up) out.push(`${'  '.repeat(u.depth)}${u.how} ${u.kind} ${u.display}  ${at(u)}`);
    if (r.outside && r.outside.length) out.push(`  outside the code: ${r.outside.join(' → ')}`);
  }
  if (!r.down.length) out.push('Nothing in the code derives from, overrides or implements it.');
  else {
    out.push(`down (${r.total}):`);
    for (const d of r.down) out.push(`${'  '.repeat(d.depth)}${d.how === 'inherit' ? '' : `${d.how} `}${d.kind} ${d.display}${d.isAbstract ? ' (abstract)' : ''}  ${at(d)}`);
    if (r.truncated) out.push(`(+${r.total - r.down.length} more: raise limit)`);
  }
  return out.join('\n');
}

function unused(r) {
  if (!r.total && !r.maybeTotal && !r.writeOnlyTotal) return 'Nothing unused found.';
  const out = [`${r.total} unused symbol${r.total === 1 ? '' : 's'} (${r.lines} lines) by the compiler's references. By project: ${counts(r.byProject)}`];
  out.push('Not used anywhere (safe to delete unless reached by reflection):');
  for (const u of r.unused) out.push(`  ${u.kind} ${u.display}  ${at(u)}${u.lines > 1 ? `  ${u.lines} lines` : ''}`);
  if (r.truncated) out.push(`  (+${r.total - r.unused.length} more: pass project or path, or raise limit)`);
  if (r.writeOnlyTotal) {
    out.push(`\nWritten but never read (${r.writeOnlyTotal}):`);
    for (const u of r.writeOnly) out.push(`  ${u.display}  ${at(u)}`);
  }
  if (r.maybeTotal) {
    out.push(`\nNo code reference, but probably used another way (${r.maybeTotal}):`);
    for (const u of r.maybe) out.push(`  ${u.kind} ${u.display}  ${at(u)}  — ${u.why}`);
  }
  return out.join('\n');
}

function hotspots(r) {
  const out = [];
  const t = r.totals;
  out.push(`${t.members} members with code, average complexity ${t.avgCx}; ${t.over10} over 10, ${t.over25} over 25.`);
  const list = (title, rows, fn) => {
    if (!rows.length) return;
    out.push(`\n${title}:`);
    for (const x of rows) out.push(`  ${fn(x)}  ${at(x)}`);
  };
  list('Most complex (branches)', r.complex, (x) => `cx ${String(x.cx).padStart(3)}  ${x.display}`);
  list('Longest', r.longest, (x) => `${String(x.lines).padStart(4)} lines  ${x.display}`);
  list('Used from the most types (changing them reaches far)', r.mostDepended, (x) => `${String(x.types).padStart(3)} types  ${x.display}`);
  list('Depend on the most types', r.mostDependencies, (x) => `${String(x.types).padStart(3)} types  ${x.display}`);
  list('Biggest types', r.biggestTypes, (x) => `${String(x.lines).padStart(5)} lines, ${x.members} members${x.files > 1 ? `, ${x.files} files` : ''}  ${x.display}`);
  if (r.hotFiles.length) {
    out.push(`\nFiles to look at first (complexity × ${r.churnUsed ? 'commits in the last 90 days' : '1, no git history'}):`);
    for (const f of r.hotFiles) out.push(`  ${f.file}  cx ${f.cx}${r.churnUsed ? `, ${f.commits} commits` : ''}`);
  }
  return out.join('\n');
}

function hotpaths(r) {
  const out = [];
  out.push(`From ${r.rootsTotal} per-frame root${r.rootsTotal === 1 ? '' : 's'} (${r.roots.slice(0, 8).join(', ')}${r.rootsTotal > 8 ? ', …' : ''}) the calls reach ${r.reached} members.`);
  if (!r.total) return `${out[0]}\nNothing costly found in them.`;
  out.push(`${r.total} costly spots: ${counts(r.byWhat).split(', ').slice(0, 10).join(', ')}`);
  out.push('Nearest to the frame first. A spot inside an if may not run every frame: read the chain.');
  for (const m of r.methods) {
    out.push(`\n${m.display}  ${at(m)}  (${m.depth === 0 ? 'the root' : `depth ${m.depth}`})`);
    if (m.depth > 0) out.push(`  via ${m.chain}`);
    for (const i of m.issues) out.push(`  ${String(i.line).padStart(5)}  ${i.what}: ${i.text}`);
    if (m.more) out.push(`  (+${m.more} more in this member)`);
  }
  if (r.truncated) out.push('\n(more members: raise limit, or pass from)');
  return out.join('\n');
}

function rules(r, file) {
  const out = [];
  for (const x of r.rules) {
    out.push(`${x.total ? '✗' : '✓'} ${x.name}: ${x.total ? `${x.total} use${x.total === 1 ? '' : 's'}` : 'kept'} (${x.files} files checked; in ${x.in.join(', ') || 'everything'}; forbids ${x.forbid.join(', ')})`);
    if (x.why) out.push(`  why: ${x.why}`);
    if (x.total) {
      out.push(`  by what: ${counts(x.byUse)}`);
      for (const i of x.items) out.push(`  ${i.file}:${i.line}  ${i.used}${i.in ? `  in ${i.in}` : ''}  — ${i.text}`);
      if (x.truncated) out.push(`  (+${x.total - x.items.length} more)`);
    }
  }
  if (file) out.push(`\nRules are kept in ${file}.`);
  return out.join('\n');
}

function diff(r) {
  const t = r.totals;
  if (!r.filesTotal) return `No C# declarations changed since ${r.base} (only comments, formatting or non-.cs files).`;
  const out = [`Since ${r.base}: ${r.filesTotal} .cs file${r.filesTotal === 1 ? '' : 's'}; ${t.added} added, ${t.removed} removed, ${t.signature} signature change${t.signature === 1 ? '' : 's'}, ${t.body} body change${t.body === 1 ? '' : 's'}.`];
  for (const f of r.files) {
    out.push(`\n${f.file}${f.status === 'A' ? ' (new)' : f.status === 'D' ? ' (deleted)' : ''}`);
    for (const x of f.signature) out.push(`  ~ ${x.display}:${x.line}\n      was: ${x.before}\n      now: ${x.after}`);
    for (const x of f.added) out.push(`  + ${x.display}:${x.line}`);
    for (const x of f.removed) out.push(`  - ${x.display}`);
    if (f.body.length) out.push(`  body changed: ${f.body.map((x) => `${x.display.split('.').slice(-2).join('.')}:${x.line}`).join(', ')}`);
  }
  if (r.files.length < r.filesTotal) out.push(`\n(+${r.filesTotal - r.files.length} more files)`);
  const i = r.impact;
  if (i) {
    out.push(`\nThe changed members reach ${i.affectedSymbols} symbols in ${i.affectedFiles} files.`);
    if (i.noTests) out.push('No test reaches the changed code.');
    else {
      out.push(`${i.tests} test${i.tests === 1 ? ' covers' : 's cover'} it:`);
      for (const tr of i.testRuns) out.push(`  ${tr.project}: ${tr.command}`);
    }
  }
  return out.join('\n');
}

function deps(r) {
  const dir = r.incoming ? 'is used by' : 'uses';
  const out = [`${r.from.join(', ')} (${r.partSymbols} symbols in ${r.partFiles} files) ${dir} ${r.total} times ${r.incoming ? 'from' : 'into'} ${r.groupsTotal} ${r.by}${r.groupsTotal === 1 ? '' : 's'}${r.to && r.to.length ? ` (only ${r.to.join(', ')})` : ''}${r.total ? ':' : '.'}`];
  for (const g of r.groups) {
    out.push(`  ${g.name}  ${g.n} (${counts(g.kinds)}), ${g.symbols} symbol${g.symbols === 1 ? '' : 's'}`);
    out.push(`      most used: ${g.top.map((t) => `${t.symbol} ×${t.n}`).join(', ')}`);
    out.push(`      from: ${g.users.map((u) => `${u.symbol} (${u.file}:${u.line}${u.n > 1 ? ` ×${u.n}` : ''})`).join(', ')}`);
  }
  out.push(more(r.groups.length, r.groupsTotal, 'raise limit, or narrow with to'));
  return out.join('\n').trimEnd();
}

function status(r) {
  const out = [];
  const sec = (ms) => (ms >= 1000 ? `${(ms / 1000).toFixed(1)} s` : `${ms} ms`);
  out.push(`Roslyn C# for ${r.root}: ${r.state}${r.progress && r.state !== 'ready' ? ` (${r.progress})` : ''}`);
  if (r.error) out.push(`error: ${r.error}`);
  if (r.state === 'ready') {
    out.push(
      `index version ${r.indexVersion}${r.lastUpdateMs ? `, last change applied in ${sec(r.lastUpdateMs)}` : ''}; ${r.pendingFiles} edited file${r.pendingFiles === 1 ? '' : 's'} waiting${r.reloading ? '; project files changed: reloading, answers come from the previous project list until it is done' : ''}`,
    );
    out.push(`loaded in ${sec(r.readMs)} (${r.fromCache ? 'project list from cache' : 'projects read by MSBuild'}) + ${sec(r.indexMs)} indexing; ${r.files} files, ${r.symbols} symbols, ${r.edges} uses; ${r.memoryMB} MB, ${r.compiledProjects} compiled`);
  }
  if (r.solutions && r.solutions.length) out.push(`solutions: ${r.solutions.join(', ')}`);
  if (r.projects && r.projects.length) {
    out.push(`\n${r.projects.length} projects (name, .NET it compiles against, project file):`);
    for (const p of r.projects) {
      const tags = [p.test && 'tests', p.unity && 'Unity asmdef', p.shadowOf && `copy of ${p.shadowOf}: only compiles its users, never indexed`].filter(Boolean);
      out.push(`  ${p.name}  ${p.net}  ${p.file}  ${p.docs} files${tags.length ? `  [${tags.join(', ')}]` : ''}${p.refs && p.refs.length ? `\n      uses ${p.refs.join(', ')}` : ''}`);
    }
  }
  if (r.notes && r.notes.length) out.push(`\nload notes:\n${r.notes.map((n) => `  ${n}`).join('\n')}`);
  if (r.state === 'ready') out.push('\nEvery answer waits for files saved before the question (nothing stale after your own edit).');
  return out.join('\n');
}

module.exports = { outline, hierarchy, unused, hotspots, hotpaths, rules, diff, deps, status, more };
