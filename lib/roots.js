'use strict';
// Which code base a session works in, and what changed there (git).

const fs = require('fs');
const path = require('path');
const { execFile } = require('child_process');

const SKIP = new Set(['.git', '.vs', 'node_modules', 'Library', 'Temp', 'Logs', 'obj', 'bin', 'artifacts', 'Builds', 'UserSettings', 'Assets']);

function hasSolution(dir, depth = 2) {
  let entries;
  try {
    entries = fs.readdirSync(dir, { withFileTypes: true });
  } catch {
    return false;
  }
  if (entries.some((e) => e.isFile() && /\.(sln|slnx)$/i.test(e.name))) return true;
  if (depth <= 0) return false;
  return entries.some((e) => e.isDirectory() && !e.name.startsWith('.') && !SKIP.has(e.name) && hasSolution(path.join(dir, e.name), depth - 1));
}

/**
 * The code base root for a folder: the git work tree root if there is one (and it has a solution within
 * two levels), else the nearest folder up that has a solution. null when there is no C# solution.
 */
function findRoot(start) {
  if (!start) return null;
  let dir = path.resolve(start);
  let gitRoot = null;
  let slnDir = null;
  for (let d = dir; ; d = path.dirname(d)) {
    if (!slnDir && hasSolution(d, 0)) slnDir = d;
    if (fs.existsSync(path.join(d, '.git'))) {
      gitRoot = d;
      break;
    }
    if (path.dirname(d) === d) break;
  }
  if (gitRoot && hasSolution(gitRoot)) return gitRoot;
  if (slnDir) return slnDir;
  return hasSolution(dir) ? dir : null;
}

function key(root) {
  return path.resolve(root).toLowerCase();
}

function git(root, args) {
  return new Promise((resolve) => {
    execFile('git', ['-C', root, ...args], { windowsHide: true, maxBuffer: 16 * 1024 * 1024, timeout: 20_000 }, (err, stdout) => resolve(err ? null : stdout));
  });
}

/** Changed / new files in the git work tree around root: [{ status, file (absolute) }], or null without git. */
async function gitChanges(root) {
  const top = await git(root, ['rev-parse', '--show-toplevel']);
  if (top === null) return null;
  const base = path.resolve(top.trim());
  return new Promise((resolve) => {
    execFile('git', ['-C', root, 'status', '--porcelain=v1', '-uall', '-z'], { windowsHide: true, maxBuffer: 16 * 1024 * 1024, timeout: 20_000 }, (err, stdout) => {
      if (err) return resolve(null);
      const out = [];
      const parts = stdout.split('\0');
      for (let i = 0; i < parts.length; i++) {
        const p = parts[i];
        if (p.length < 4) continue;
        const status = p.slice(0, 2);
        const file = p.slice(3);
        if (status[0] === 'R' || status[0] === 'C') i++; // the next entry is the old name
        out.push({ status: status.trim(), file: path.join(base, file) });
      }
      resolve(out);
    });
  });
}

const relTo = (root, top, file) => path.relative(root, path.join(top, file)).split(path.sep).join('/');

/** Commits per .cs file in the last `days` days: { 'rel/path.cs': n } (relative to root), or null without git. */
async function gitChurn(root, days = 90) {
  const top = await git(root, ['rev-parse', '--show-toplevel']);
  if (top === null) return null;
  const out = await git(root, ['log', `--since=${days}.days.ago`, '--name-only', '--format=', '--no-renames', '--', '*.cs']);
  if (out === null) return null;
  const counts = {};
  for (const line of out.split('\n')) {
    const f = line.trim();
    if (!f) continue;
    const rel = relTo(root, top.trim(), f);
    if (!rel.startsWith('..')) counts[rel] = (counts[rel] || 0) + 1;
  }
  return counts;
}

/**
 * The .cs files that differ between `base` (a commit, branch or tag; default HEAD) and the work tree, with both versions:
 * [{ path (relative to root), status A|M|D, old, new }]. null without git; throws on an unknown base.
 */
async function gitDiffFiles(root, base = 'HEAD', max = 200) {
  const topOut = await git(root, ['rev-parse', '--show-toplevel']);
  if (topOut === null) return null;
  const top = topOut.trim();
  if ((await git(root, ['rev-parse', '--verify', '--quiet', `${base}^{commit}`])) === null) throw new Error(`git does not know "${base}". Give a commit, branch or tag.`);
  const listed = await git(top, ['diff', '--name-status', '--no-renames', '-z', base, '--', '*.cs']);
  const untracked = await git(top, ['ls-files', '--others', '--exclude-standard', '-z', '--', '*.cs']);
  const files = [];
  const parts = (listed || '').split('\0').filter(Boolean);
  for (let i = 0; i + 1 < parts.length; i += 2) files.push({ status: parts[i][0], file: parts[i + 1] });
  for (const u of (untracked || '').split('\0').filter(Boolean)) files.push({ status: 'A', file: u });
  const out = [];
  for (const f of files) {
    const rel = relTo(root, top, f.file);
    if (rel.startsWith('..')) continue;
    if (out.length >= max) break;
    const abs = path.join(top, f.file);
    const old = f.status === 'A' ? null : await git(top, ['show', `${base}:${f.file}`]);
    let now = null;
    if (f.status !== 'D') {
      try {
        now = fs.readFileSync(abs, 'utf8');
      } catch {
        now = null;
      }
    }
    out.push({ path: rel, status: f.status === 'D' ? 'D' : f.status === 'A' ? 'A' : 'M', old, new: now });
  }
  return out;
}

module.exports = { findRoot, hasSolution, key, gitChanges, gitChurn, gitDiffFiles };
