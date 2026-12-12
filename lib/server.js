'use strict';
// Builds (once per server version) and runs the Roslyn service: one process per code base, JSON lines over stdio.

const { spawn, execFile } = require('child_process');
const crypto = require('crypto');
const fs = require('fs');
const path = require('path');
const readline = require('readline');
const { EventEmitter } = require('events');

const SERVER_SRC = path.join(__dirname, '..', 'server');

function run(cmd, args, opts = {}) {
  return new Promise((resolve, reject) => {
    execFile(cmd, args, { windowsHide: true, maxBuffer: 32 * 1024 * 1024, ...opts }, (err, stdout, stderr) => {
      if (err) {
        err.stdout = stdout;
        err.stderr = stderr;
        reject(err);
      } else resolve({ stdout, stderr });
    });
  });
}

/** Hash of the server sources: a new module version with new server code gets a fresh build. */
function sourceHash() {
  const h = crypto.createHash('sha1');
  for (const f of fs.readdirSync(SERVER_SRC).filter((f) => /\.(cs|csproj)$/.test(f)).sort()) {
    h.update(f);
    h.update(fs.readFileSync(path.join(SERVER_SRC, f)));
  }
  return h.digest('hex').slice(0, 12);
}

/** The newest installed .NET SDK major version (MSBuildWorkspace needs an SDK anyway). */
async function sdkMajor() {
  let out;
  try {
    out = (await run('dotnet', ['--list-sdks'])).stdout;
  } catch (err) {
    const e = new Error('The .NET SDK is not installed (dotnet was not found). Code Intel needs the .NET 10 SDK or newer: https://dotnet.microsoft.com/download');
    e.code = 'NO_DOTNET';
    throw e;
  }
  const majors = out.split(/\r?\n/).map((l) => parseInt(l, 10)).filter((n) => n >= 10); // Roslyn 5.x (Workspaces.MSBuild) ships for net10.0 only
  if (!majors.length) {
    const e = new Error(`Code Intel needs the .NET 10 SDK or newer; installed: ${out.trim() || 'none'}.`);
    e.code = 'OLD_DOTNET';
    throw e;
  }
  return Math.max(...majors);
}

const building = new Map(); // dataDir -> Promise<dll>

/** Builds the server into dataDir/server/<hash> unless that build exists. Returns the dll path. */
function ensureBuilt(dataDir, onProgress = () => {}) {
  if (building.has(dataDir)) return building.get(dataDir);
  const p = (async () => {
    const hash = sourceHash();
    const out = path.join(dataDir, 'server', hash);
    const dll = path.join(out, 'CodeIntel.Server.dll');
    if (fs.existsSync(dll) && fs.existsSync(path.join(out, '.complete'))) return dll;
    const major = await sdkMajor();
    onProgress(`Building the Roslyn service (.NET ${major}, first run only)`);
    // build from a copy outside the module folder: obj/ never lands in the module (or a synced folder)
    const src = path.join(dataDir, 'server-src', hash);
    fs.rmSync(src, { recursive: true, force: true });
    fs.mkdirSync(src, { recursive: true });
    for (const f of fs.readdirSync(SERVER_SRC).filter((f) => /\.(cs|csproj)$/.test(f))) fs.copyFileSync(path.join(SERVER_SRC, f), path.join(src, f));
    try {
      await run('dotnet', ['build', path.join(src, 'CodeIntel.Server.csproj'), '-c', 'Release', `-p:CodeIntelNet=${major}.0`, '-o', out, '-nologo', '-v:q'], { cwd: src, timeout: 10 * 60_000 });
    } catch (err) {
      const lines = `${err.stdout || ''}\n${err.stderr || ''}`.split(/\r?\n/).filter((l) => /error/i.test(l)).slice(0, 6);
      throw new Error(`Building the Roslyn service failed:\n${lines.join('\n') || err.message}`);
    }
    fs.writeFileSync(path.join(out, '.complete'), new Date().toISOString());
    // old builds of other versions
    for (const d of fs.readdirSync(path.join(dataDir, 'server'))) if (d !== hash) fs.rmSync(path.join(dataDir, 'server', d), { recursive: true, force: true });
    fs.rmSync(path.join(dataDir, 'server-src'), { recursive: true, force: true });
    return dll;
  })();
  building.set(dataDir, p);
  p.catch(() => building.delete(dataDir));
  return p;
}

/** One running Roslyn service for one root folder. Emits 'event' (server events) and 'exit'. */
class CodeServer extends EventEmitter {
  constructor({ dll, root, cacheDir }) {
    super();
    this.root = root;
    this.dll = dll;
    this.cacheDir = cacheDir;
    this.nextId = 1;
    this.pending = new Map();
    this.proc = null;
    this.lastUse = Date.now();
    this.state = 'starting';
    this.progress = '';
    this.stderr = [];
  }

  start() {
    this.proc = spawn('dotnet', [this.dll, '--root', this.root, '--cache', this.cacheDir], {
      windowsHide: true,
      stdio: ['pipe', 'pipe', 'pipe'],
      env: { ...process.env, DOTNET_gcServer: '0', DOTNET_GCConserveMemory: '7', DOTNET_TieredPGO: '1', DOTNET_CLI_TELEMETRY_OPTOUT: '1' },
    });
    readline.createInterface({ input: this.proc.stdout }).on('line', (line) => this.onLine(line));
    readline.createInterface({ input: this.proc.stderr }).on('line', (line) => {
      this.stderr.push(line);
      if (this.stderr.length > 40) this.stderr.shift();
    });
    this.proc.on('exit', (code) => {
      this.state = 'stopped';
      for (const { reject, timer } of this.pending.values()) {
        clearTimeout(timer);
        reject(Object.assign(new Error(`The Roslyn service stopped (exit ${code}). ${this.stderr.slice(-3).join(' ')}`), { code: 'EXITED' }));
      }
      this.pending.clear();
      this.emit('exit', code);
    });
    this.proc.on('error', (err) => this.emit('event', { event: 'error', message: err.message }));
  }

  onLine(line) {
    let msg;
    try {
      msg = JSON.parse(line);
    } catch {
      return;
    }
    if (msg.event) {
      if (msg.event === 'progress') {
        this.state = msg.state;
        this.progress = msg.progress;
      } else if (msg.event === 'ready') this.state = 'ready';
      else if (msg.event === 'error') this.state = 'error';
      this.emit('event', msg);
      return;
    }
    const p = this.pending.get(msg.id);
    if (!p) return;
    this.pending.delete(msg.id);
    clearTimeout(p.timer);
    if (msg.error) p.reject(Object.assign(new Error(msg.error.message), { code: msg.error.code, candidates: msg.error.candidates }));
    else p.resolve(msg.result);
  }

  call(method, params = {}, timeoutMs = 120_000) {
    if (!this.proc || this.state === 'stopped') return Promise.reject(Object.assign(new Error('The Roslyn service is not running.'), { code: 'EXITED' }));
    this.lastUse = Date.now();
    const id = this.nextId++;
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this.pending.delete(id);
        reject(Object.assign(new Error(`${method} took longer than ${Math.round(timeoutMs / 1000)} s.`), { code: 'TIMEOUT' }));
      }, timeoutMs);
      this.pending.set(id, { resolve, reject, timer });
      this.proc.stdin.write(`${JSON.stringify({ id, method, params })}\n`);
    });
  }

  stop() {
    if (!this.proc || this.state === 'stopped') return;
    try {
      this.proc.stdin.end(); // the server exits when its input closes
    } catch {
      /* already gone */
    }
    const proc = this.proc;
    setTimeout(() => {
      if (proc.exitCode === null) {
        try {
          proc.kill();
        } catch {
          /* gone */
        }
      }
    }, 3000).unref();
  }
}

module.exports = { ensureBuilt, CodeServer, sourceHash, sdkMajor };
