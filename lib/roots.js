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

module.exports = { findRoot, hasSolution, key, gitChanges };
