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

function info(r) {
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
  if (r.via && r.via.length) out.push(`includes uses through ${r.via.join(', ')}`);
  if (r.truncated && r.topFiles && r.topFiles.length) out.push(`most in: ${r.topFiles.slice(0, 6).map((f) => `${f.file} (${f.n})`).join(', ')}`);
  out.push(...byFile(r.items, (it) => `  ${String(it.line).padStart(5)} ${it.kind.padEnd(6)} ${it.from}${it.to ? ` → ${it.to}` : ''}${it.via ? `  (via ${it.via})` : ''}`));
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
      out.push(`${'  '.repeat(it.depth)}${it.display}  ${it.file}:${it.line}${it.sites > 1 ? ` ×${it.sites}` : ''}${it.kind !== 'call' ? ` [${it.kind}]` : ''}${it.implementations ? ` [${it.implementations} implementations]` : ''}`);
      if (it.depth > 0) walk(it.id);
    }
  };
  walk('');
  if (r.truncated) out.push(`(+${r.total - r.items.length} more: lower depth or raise limit)`);
  if (r.touches && r.touches.length) out.push(`fields / properties touched: ${r.touches.map((t) => `${t.display} (${t.access})`).join(', ')}`);
  return out.join('\n');
}

function fence(r, saved) {
  const m = r.metrics;
  const out = [];
  out.push(`Fence from ${r.entries.join(', ')}${saved ? ` (saved as "${saved}")` : ''}`);
  out.push(`inside: ${m.insideFiles} files, ${m.insideTypes} types, ${m.insideSymbols} symbols`);
  out.push(`border in: ${m.borderInEdges} uses from ${m.borderInSymbols} outside symbols in ${m.borderInFiles} files`);
  out.push(`border out: ${m.borderOutTypes} outside types used; stopped at ${m.sharedStops} shared (widely used) and ${m.depthStops} too-deep symbols`);
  out.push('\nINSIDE (work here):');
  for (const f of r.inside) out.push(`  ${f.file}  (${f.n}: ${f.types.join(', ')})`);
  if (m.insideFiles > r.inside.length) out.push(`  (+${m.insideFiles - r.inside.length} more files)`);
  if (r.surface && r.surface.length) {
    out.push('\nSURFACE (inside symbols the outside uses most; candidates for an interface):');
    for (const s of r.surface) out.push(`  ${s.symbol}  ${s.files} files, ${s.n} uses (${s.kinds})`);
  }
  out.push('\nBORDER IN (outside code touching the inside; treat as callers, do not read their bodies unless needed):');
  for (const b of r.borderIn) {
    out.push(`  ${b.file}  ${b.n}${b.test ? '  [tests]' : ''}`);
    for (const e of b.examples) out.push(`      ${e.from} → ${e.to} :${e.line} ${e.kind}${e.sites > 1 ? ` ×${e.sites}` : ''}`);
  }
  if (m.borderInFiles > r.borderIn.length) out.push(`  (+${m.borderInFiles - r.borderIn.length} more files)`);
  out.push('\nBORDER OUT (what the inside depends on but the fence did not take in):');
  for (const b of r.borderOut) out.push(`  ${b.type}  ${b.n} uses [${b.reason}]${b.members.length ? `: ${b.members.join(', ')}` : ''}`);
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
  if (!r.total) return `No ${scope.severity || 'warning'}s or errors in ${scope.label}.`;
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
