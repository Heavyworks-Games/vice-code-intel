'use strict';
// Turns the Roslyn service's JSON into compact text for agents: grouped, counted, never a raw dump.

const counts = (o) =>
  Object.entries(o || {})
    .sort((a, b) => b[1] - a[1])
    .map(([k, v]) => `${k} ${v}`)
    .join(', ');

const more = (shown, total, hint) => (total > shown ? `\n(+${total - shown} more${hint ? `: ${hint}` : ''})` : '');

function find(r, q) {
  if (!r.total) return `No symbol matches "${q}".`;
  const lines = r.items.map((s) => `${s.kind} ${s.display}  ${s.file}:${s.line}\n  id ${s.id}`);
  return `${r.total} match${r.total === 1 ? '' : 'es'} for "${q}":\n${lines.join('\n')}${more(r.items.length, r.total, 'make the name longer, or pass kind / project')}`;
}

function infoOutside(r) {
  const out = [`"${r.query}" is not in the loaded code; from outside (assemblies the projects reference):`];
  for (const it of r.items) {
    out.push(`\n${it.kind} ${it.display}`);
    if (it.signature && it.signature !== it.display) out.push(it.signature);
    if (it.summary) out.push(`/// ${it.summary}`);
    if (it.id) out.push(`id ${it.id}`);
    for (const f of it.from) out.push(`  from ${f.assembly}${f.file ? `\n    ${f.file}` : ''}\n    in ${f.projects.length > 8 ? `${f.projects.slice(0, 8).join(', ')} and ${f.projects.length - 8} more` : f.projects.join(', ')}`);
    if (it.from.length > 1) out.push('  ! different assemblies: to the compiler these are different types; passing one where the other is expected fails.');
    if (it.members && it.members.length) out.push(`  members: ${it.members.join(', ')}`);
  }
  return out.join('\n');
}

function info(r) {
  if (r.outside) return infoOutside(r);
  const out = [];
  out.push(`${r.kind} ${r.display}${r.project ? `  (${r.project})` : ''}`);
  if (r.signature && r.signature !== r.display) out.push(r.signature);
  if (r.summary) out.push(`/// ${r.summary}`);
  out.push(`id ${r.id}`);
  out.push(`declared ${r.locations.map((l) => `${l.file}:${l.start}-${l.end}`).join(', ')}`);
  if (r.container) out.push(`in ${r.container}`);
  if (r.bases && r.bases.length) out.push(`base / implements: ${r.bases.join(', ')}`);
  if (r.derivedTotal) out.push(`derived / implemented by (${r.derivedTotal}): ${r.derived.join(', ')}${r.derivedTotal > r.derived.length ? ', …' : ''}`);
  const used = counts(r.usedBy);
  out.push(`used by: ${used || 'nothing in the loaded code'}${used ? ` (${r.usedByFiles} files)` : ''}; uses ${r.uses} symbols`);
  if (r.isTest) out.push('this is a test');
  if (r.members) {
    const m = r.members;
    out.push(`\n${m.total} members (${counts(m.byKind)}):`);
    let lastFile = null;
    for (const x of m.items) {
      if (x.file && x.file !== lastFile) {
        out.push(`  ${x.file}`);
        lastFile = x.file;
      }
      out.push(`  ${String(x.line).padStart(5)}  ${x.kind} ${x.display}${x.uses ? `  · ${x.uses} uses` : ''}`);
    }
    if (m.truncated) out.push(`  (+${m.total - m.items.length} more: pass members=<n>)`);
    out.push('Pass Type.Member (or an id) to body / refs / calls.');
  }
  return out.join('\n');
}

function body(r) {
  const out = [`${r.display}  (id ${r.id})`];
  for (const p of r.parts) {
    out.push(`--- ${p.file}:${p.start}-${p.end}`);
    const lines = p.text.split('\n');
    lines.forEach((l, i) => out.push(`${p.start + i}\t${l}`));
    if (p.more) out.push(`(${p.more} more lines: pass from=${p.end + 1})`);
  }
  if (!r.parts.length) out.push('(no source text found)');
  return out.join('\n');
}

function byFile(items, line) {
  const out = [];
  let last = null;
  for (const it of items) {
    if (it.file !== last) {
      out.push(it.file);
      last = it.file;
    }
    out.push(line(it));
  }
  return out;
}

function refs(r) {
  const head = `${r.display}: ${r.total} reference${r.total === 1 ? '' : 's'} in ${r.files} file${r.files === 1 ? '' : 's'}` + (r.total ? ` (${counts(r.byKind)}) · ${counts(r.byProject)}` : '');
  const out = [head];
  if (r.byUse && Object.keys(r.byUse).length) out.push(`values: ${counts(r.byUse)}`);
  if (r.via && r.via.length) out.push(`includes uses through ${r.via.join(', ')}`);
  if (r.truncated && r.topFiles && r.topFiles.length) out.push(`most in: ${r.topFiles.slice(0, 6).map((f) => `${f.file} (${f.n})`).join(', ')}`);
  out.push(...byFile(r.items, (it) => `  ${String(it.line).padStart(5)} ${it.kind.padEnd(6)} ${it.from}${it.to ? ` → ${it.to}` : ''}${it.via ? `  (via ${it.via})` : ''}${it.use ? `  [${it.use}]` : ''}`));
  if (r.truncated) out.push(`(+${r.total - r.items.length} more: narrow with file / project / kind, or raise limit)`);
  return out.join('\n');
}

function calls(r) {
  const dir = r.direction === 'in' ? 'callers of' : 'calls made by';
  const out = [`${dir} ${r.display}: ${r.total}`];
  if (!r.items.length) out.push(r.direction === 'in' ? '(nothing in the loaded code calls it)' : '(it calls nothing in the loaded code)');
  // print as a tree: each item under the one it was reached from
  const kids = new Map();
  for (const it of r.items) {
    const k = it.depth === 1 ? '' : it.parentId;
    if (!kids.has(k)) kids.set(k, []);
    kids.get(k).push(it);
  }
  const walk = (k) => {
    for (const it of kids.get(k) || []) {
      out.push(`${'  '.repeat(it.depth)}${it.display}  ${it.file}:${it.line}${it.sites > 1 ? ` ×${it.sites}` : ''}${it.kind !== 'call' ? ` [${it.kind}]` : ''}${it.use ? ` [${it.use}]` : ''}${it.implementations ? ` [${it.implementations} implementations]` : ''}`);
      if (it.depth > 0) walk(it.id);
    }
  };
  walk('');
  if (r.truncated) out.push(`(+${r.total - r.items.length} more: lower depth or raise limit)`);
  if (r.touches && r.touches.length) out.push(`fields / properties touched: ${r.touches.map((t) => `${t.display} (${t.access})`).join(', ')}`);
  return out.join('\n');
}

function fence(r, saved, opts = {}) {
  const m = r.metrics;
  const out = [];
  const entries = r.entries.length > 8 ? `${r.entries.slice(0, 8).join(', ')} and ${r.entries.length - 8} more` : r.entries.join(', ');
  out.push(`Fence from ${opts.node ? `memory node "${opts.node}": ` : ''}${entries}${saved ? ` (saved as "${saved}")` : ''}`);
  out.push(`inside: ${m.insideFiles} files, ${m.insideTypes} types, ${m.insideSymbols} symbols`);
  out.push(`border in: ${m.borderInEdges} uses from ${m.borderInSymbols} outside symbols in ${m.borderInFiles} outside files${m.borderInMixedFiles ? ` (+${m.borderInMixedFiles} files that are also inside)` : ''}`);
  out.push(`border out: ${m.borderOutTypes} outside types used; stopped at ${m.sharedStops} shared (widely used) and ${m.depthStops} too-deep symbols`);
  if (m.staticState) out.push(`static state touched: ${m.staticState} (${m.mutableState} mutable)`);
  if (opts.file) out.push(`every row: ${opts.file}`);
  out.push('\nINSIDE (work here):');
  for (const f of r.inside) out.push(`  ${f.file}  [${f.project}]  (${f.n}: ${f.types.join(', ')})`);
  if (m.insideFiles > r.inside.length) out.push(`  (+${m.insideFiles - r.inside.length} more files)`);
  if (r.surface && r.surface.length) {
    out.push('\nSURFACE (inside symbols the outside uses most; candidates for an interface):');
    for (const s of r.surface) out.push(`  ${s.symbol}  ${s.files} files, ${s.n} uses (${s.kinds})`);
  }
  out.push('\nBORDER IN (outside code touching the inside; treat as callers, do not read their bodies unless needed):');
  for (const b of r.borderIn) {
    out.push(`  ${b.file}  [${b.project}]  ${b.n}${b.test ? '  [tests]' : ''}${b.alsoInside ? '  [also inside: other members of an inside type]' : ''}`);
    for (const e of b.examples) out.push(`      ${e.from} → ${e.to} :${e.line} ${e.kind}${e.sites > 1 ? ` ×${e.sites}` : ''}`);
  }
  if (m.borderInFiles > r.borderIn.length) out.push(`  (+${m.borderInFiles - r.borderIn.length} more files)`);
  out.push('\nBORDER OUT (what the inside depends on but the fence did not take in):');
  for (const b of r.borderOut) out.push(`  ${b.type}  [${b.project}]  ${b.n} uses [${b.reason}]${b.members.length ? `: ${b.members.join(', ')}` : ''}`);
  if (r.state && r.state.length) {
    out.push('\nSTATIC STATE (values other code shares; the fence is not pure while it touches the mutable ones):');
    for (const s of r.state) {
      const what = s.mutable ? 'mutable' : s.kind === 'field' ? 'readonly (what it holds may still change)' : 'never set';
      out.push(`  ${s.symbol}  ${s.file}:${s.line}  static ${s.kind}, ${what}; inside reads ${s.reads}, writes ${s.writes}${s.writtenOutside ? `; written outside ${s.writtenOutside}×` : ''}${s.owned ? '  [inside]' : ''}`);
    }
  }
  if (r.check) {
    const c = r.check;
    out.push(`\nMEMORY NODE vs FENCE: ${c.inside.length} of ${c.total} node symbols inside${c.unknown.length ? `, ${c.unknown.length} no longer in the code` : ''}`);
    if (c.outside.length) out.push(`  node symbols OUTSIDE the fence:\n${c.outside.map((x) => `    ${x.symbol}  ${x.file}  [${x.project}]`).join('\n')}`);
    if (c.filesNotInNode.length) out.push(`  inside files the node never names (${c.filesNotInNode.length}):\n${c.filesNotInNode.slice(0, opts.file ? 15 : 40).map((x) => `    ${x.file} (${x.n})`).join('\n')}${c.filesNotInNode.length > (opts.file ? 15 : 40) ? '\n    …' : ''}`);
  }
  out.push('\nReasons: shared = used by many (raise hubLimit to take it in), depth = past depth, scope / stop / tests = your options, type = only the type is used.');
  return out.join('\n');
}

function fenceCheck(c) {
  const out = [`Fence "${c.name}": ${c.changed} changed .cs file${c.changed === 1 ? '' : 's'}, ${c.inside.length} inside, ${c.outside.length} outside.`];
  if (c.outside.length) {
    out.push('OUTSIDE the fence (say why, or move the change inside):');
    for (const f of c.outside) out.push(`  ${f}`);
  }
  if (c.trend) out.push(`trend: ${c.trend}`);
  return out.join('\n');
}

function impact(r) {
  const out = [];
  out.push(`Changing ${r.changed.join(', ')} reaches ${r.affectedSymbols} symbols in ${r.affectedFiles} files (depth ${r.depth}${r.capped ? ', capped' : ''}).`);
  if (r.affectedSymbols) out.push(`by project: ${counts(r.byProject)}; by distance: ${Object.entries(r.byDepth).map(([d, n]) => `${d}: ${n}`).join(', ')}`);
  if (r.direct.length) {
    out.push('direct users:');
    for (const d of r.direct) out.push(`  ${d.display}  ${d.file}:${d.line}`);
  }
  if (r.dispatch && r.dispatch.length) {
    out.push('\nruns through dispatch (a switch picks the handler); tests that build that case:');
    for (const d of r.dispatch) out.push(`  ${d.key}: switch in ${d.switchIn.join(', ')} → ${d.handler.join(', ')}; ${d.tests ? `${d.tests} test${d.tests === 1 ? '' : 's'} (${d.names.join(', ')}${d.tests > d.names.length ? ', …' : ''})` : 'no test builds it'}`);
  }
  if (r.noTests) out.push('\nNo test reaches this code. Consider adding one.');
  else {
    out.push(`\n${r.tests} test${r.tests === 1 ? ' covers' : 's cover'} it. Run only these:`);
    for (const t of r.testRuns) {
      out.push(`  ${t.project}: ${t.tests} test${t.tests === 1 ? '' : 's'}`);
      out.push(`    ${t.command}`);
    }
  }
  return out.join('\n');
}

function diagnostics(r, scope) {
  if (!r.total) return scope.severity === 'error' ? `No errors in ${scope.label}.` : `No ${scope.severity || 'warning'}s or errors in ${scope.label}.`;
  const out = [`${scope.label}: ${counts(r.bySeverity)} (${counts(r.byCode)})`];
  out.push(...byFile(r.items, (d) => `  ${String(d.line).padStart(5)}:${d.col} ${d.severity} ${d.code} ${d.message}`));
  if (r.truncated) out.push(`(+${r.total - r.items.length} more: raise limit, or pass one file)`);
  return out.join('\n');
}

function rename(r) {
  const out = [];
  out.push(`${r.applied ? 'Renamed' : 'Rename preview:'} ${r.symbol} → ${r.newName}: ${r.totalEdits} edit${r.totalEdits === 1 ? '' : 's'} in ${r.files.length} file${r.files.length === 1 ? '' : 's'}`);
  for (const f of r.files.slice(0, 40)) out.push(`  ${f.file} (${f.edits})`);
  if (r.files.length > 40) out.push(`  (+${r.files.length - 40} more files)`);
  if (r.newErrors.length) out.push(`\nNew compile errors it would cause:\n${r.newErrors.map((e) => `  ${e}`).join('\n')}`);
  if (!r.applied) out.push(r.newErrors.length ? '\nNot applied. Pick another name (or pass apply and force to do it anyway).' : '\nNothing written yet: call again with apply: true.');
  return out.join('\n');
}

function ambiguous(err) {
  const c = err.candidates || [];
  return `${err.message}. Pass one id:\n${c.map((s) => `  ${s.kind} ${s.display}  ${s.file}:${s.line}\n    id ${s.id}`).join('\n')}`;
}

module.exports = { find, info, body, refs, calls, fence, fenceCheck, impact, diagnostics, rename, ambiguous, counts };
