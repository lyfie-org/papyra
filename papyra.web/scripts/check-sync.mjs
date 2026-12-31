import { spawn, spawnSync } from 'node:child_process';
import { createHmac, randomBytes } from 'node:crypto';
import { mkdtempSync, readdirSync, readFileSync, rmSync } from 'node:fs';
import http from 'node:http';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { chromium } from 'playwright';
import { build } from 'vite';

const ROOT = resolve(import.meta.dirname, '../..');
const arg = (name, fallback) => {
  const at = process.argv.indexOf(`--${name}`);
  return at < 0 ? fallback : process.argv[at + 1];
};
const ROUNDS = Number(arg('rounds', 60));
const FIRST_SEED = Number(arg('seed', Date.now() % 1_000_000));
const ONLY = arg('profile', null);
const VERBOSE = process.argv.includes('--verbose');
const API_PORT = 4411;
const PROXY_PORTS = { phone: 4412, laptop: 4413 };
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

const work = mkdtempSync(join(tmpdir(), 'papyra-sync-'));
const data = join(work, 'data');

function randomFrom(seed) {
  let a = seed >>> 0;
  const next = () => {
    a = (a + 0x6d2b79f5) >>> 0;
    let t = a;
    t = Math.imul(t ^ (t >>> 15), t | 1);
    t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
  return { next, int: (n) => Math.floor(next() * n), pick: (list) => list[Math.floor(next() * list.length)] };
}

const B32 = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567';
const secret = [...randomBytes(32)].map((b) => B32[b % 32]).join('');
function totp() {
  const bits = [...secret].map((c) => B32.indexOf(c).toString(2).padStart(5, '0')).join('');
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(Math.floor(Date.now() / 30_000)));
  const h = createHmac('sha1', Buffer.from(bits.match(/.{8}/g).map((b) => parseInt(b, 2)))).update(counter).digest();
  const o = h[h.length - 1] & 0xf;
  return String((h.readUInt32BE(o) & 0x7fffffff) % 1_000_000).padStart(6, '0');
}

async function startServer() {
  let app = process.env.PAPYRA_SYNC_APP;
  if (!app) {
    app = join(work, 'app');
    const made = spawnSync('dotnet', ['publish', join(ROOT, 'papyra.api/src/Papyra.Api/Papyra.Api.csproj'), '-o', app,
      '--artifacts-path', join(work, 'artifacts'), '-v', 'q'], { stdio: ['ignore', 'pipe', 'inherit'], encoding: 'utf8' });
    if (made.status !== 0) throw new Error(`dotnet publish failed\n${made.stdout}`);
  }
  const server = spawn('dotnet', [join(app, 'Papyra.Api.dll'), `--urls=http://localhost:${API_PORT}`, `--Papyra:DataDir=${data}`], {
    cwd: app, stdio: 'ignore',
    env: { ...process.env, PAPYRA_ALLOW_INSECURE_COOKIES: 'true', PAPYRA_UPDATE_CHECK_ENABLED: 'false', PAPYRA_COLLAB_ENABLED: 'false' },
  });
  for (const end = Date.now() + 60_000; Date.now() < end;) {
    if (server.exitCode !== null) throw new Error(`the server exited (${server.exitCode})`);
    if (await fetch(`http://localhost:${API_PORT}/health`).then((r) => r.ok, () => false)) return server;
    await sleep(300);
  }
  server.kill();
  throw new Error('the server did not start in 60 s');
}

function startProxy(port) {
  const net = { mode: 'up', random: randomFrom(1), log: [] };
  const server = http.createServer((req, res) => {
    const saving = req.method !== 'GET' && req.url.startsWith('/api/');
    const roll = net.random.next();
    if (net.mode === 'down') { req.socket.destroy(); return; }
    const lose = net.mode === 'flaky' && roll < 0.35;
    const refuse = net.mode === 'flaky' && !lose && roll < 0.55;
    if (refuse) { req.socket.destroy(); return; }
    const wait = net.mode === 'slow' ? net.random.int(250) : 0;
    const up = http.request({ port: API_PORT, method: req.method, path: req.url, headers: req.headers }, (answer) => {
      const parts = [];
      answer.on('data', (d) => parts.push(d));
      answer.on('end', () => {
        if (saving) net.log.push(`${req.method} ${req.url} ${answer.statusCode}${lose ? ' (answer lost)' : ''}`);
        if (lose || net.mode === 'down') { res.socket?.destroy(); return; }
        setTimeout(() => { res.writeHead(answer.statusCode, answer.headers); res.end(Buffer.concat(parts)); }, wait);
      });
    });
    up.on('error', () => res.socket?.destroy());
    req.pipe(up);
  });
  server.on('clientError', (_e, socket) => socket.destroy());
  return new Promise((done) => server.listen(port, () => done({ net, server })));
}

async function bundleProbe() {
  const out = await build({
    root: join(ROOT, 'papyra.web'), configFile: false, logLevel: 'error', envFile: false,
    define: { __APP_VERSION__: '"probe"', 'process.env.NODE_ENV': '"production"' },
    build: { write: false, minify: false, lib: { entry: join(import.meta.dirname, 'sync-probe.ts'), formats: ['iife'], name: 'probeBundle' } },
  });
  return (Array.isArray(out) ? out[0] : out).output.find((f) => f.type === 'chunk').code;
}

function textOnDisk(dir = data) {
  const notes = [];
  const history = [];
  for (const file of readdirSync(dir, { recursive: true }).map(String)) {
    if (!file.endsWith('.md')) continue;
    (file.includes('snapshots') ? history : notes).push({ file, text: readFileSync(join(dir, file), 'utf8') });
  }
  return { notes, history };
}

const PROFILES = {
  'one device, bad network': { devices: ['phone'], tabs: 1, exact: true, ops: { edit: 10, tick: 3, net: 4, flush: 3, reload: 1, list: 2, pin: 2 } },
  'two devices, own parts': { devices: ['phone', 'laptop'], tabs: 1, parts: true, exact: true, ops: { edit: 10, tick: 3, net: 4, flush: 3, reload: 1, list: 3, pin: 1 } },
  'two tabs and a device, anything': {
    devices: ['phone', 'laptop'], tabs: 2,
    ops: { edit: 12, tick: 4, card: 4, net: 5, flush: 4, reload: 2, list: 5, pin: 2, title: 3, tag: 3, remove: 3, replace: 1, trash: 1, untrash: 2, purge: 1, create: 1 },
  },
  'journal, two tabs and a device': { devices: ['phone', 'laptop'], tabs: 2, journal: true, ops: { edit: 10, net: 4, flush: 3, reload: 1, list: 1 } },
  'journal, two devices': { devices: ['phone', 'laptop'], tabs: 1, journal: true, ops: { edit: 10, net: 4, flush: 3, reload: 1, list: 1 } },
};

class Tab {
  constructor(page, device, userId) { Object.assign(this, { page, device, userId, views: new Map(), list: [], saves: [] }); }

  async load(probe) {
    await this.page.goto(`http://localhost:${PROXY_PORTS[this.device.name]}/health`);
    await this.page.evaluate(probe);
    await this.page.evaluate((id) => globalThis.probe.signIn(id), this.userId);
    this.views.clear();
    this.saves = [];
  }

  put(id, next, start, opts) {
    const save = this.page.evaluate(([i, n, s, o]) => globalThis.probe.putNote(i, n, s, o), [id, next, start, opts])
      .catch((e) => (/closed|navigat|destroyed|detached/i.test(e.message) ? 'page left' : `threw: ${e.message.split('\n')[0]}`));
    this.saves.push(save);
    void save.then((outcome) => this.note?.(id, next, outcome));
    return save;
  }

  async refresh() {
    const list = await this.page.evaluate((was) => globalThis.probe.fetchNotesMerged(was), this.list).catch(() => null);
    if (list) this.list = list;
    return list;
  }
}

const stateOf = ({ title, tags, color, pinned, archived, kind, body }) => ({ title, tags, color, pinned, archived, kind, body });

async function playJournal(profile, seed, world) {
  const random = randomFrom(seed);
  const say = [];
  const words = [];
  const date = new Date(Date.UTC(2001, 0, 1) + (seed % 8000) * 86_400_000).toISOString().slice(0, 10);
  const tabs = world.tabs.filter((t) => profile.devices.includes(t.device.name) && t.number < profile.tabs);
  for (const d of world.devices) { d.proxy.net.mode = 'up'; d.proxy.net.random = randomFrom(seed + 1); d.proxy.net.log = []; }
  const read = async (tab) => {
    const day = await tab.page.evaluate((d) => fetch(`/api/journal/${d}`)
      .then(async (res) => (res.ok ? { body: (await res.json()).body ?? '', etag: res.headers.get('ETag') } : { body: '', etag: null }), () => null), date);
    if (day) tab.day = day;
  };
  for (const t of tabs) await read(t);

  const bag = Object.entries(profile.ops).flatMap(([op, n]) => Array(n).fill(op));
  for (let s = 0; s < 30; s++) {
    const tab = random.pick(tabs);
    const op = random.pick(bag);
    const { net } = tab.device.proxy;
    say.push(`${tab.device.name} ${op} [${net.mode}]`);
    if (op === 'edit') {
      const w = `w${seed}x${words.length}q`;
      words.push(w);
      const day = tab.day;
      const from = day.sent ?? day.body;
      day.body = day.body ? `${day.body}\n\n${w}` : w;
      day.sent = day.body;
      const save = tab.page.evaluate(([d, body, opts]) => globalThis.probe.saveEntry(d, { body }, opts), [date, day.body, { baseHash: day.etag, from, forceSnapshot: !!day.force }])
        .then((result) => {
          say.push(`   = ${w} ${result.status}`);
          if (result.status === 'queued') return;
          day.etag = result.etag;
          day.force = result.status === 'stale';
        }, (e) => { say.push(`   = ${w} ${e.message.split('\n')[0]}`); });
      tab.saves.push(save);
      if (random.next() < 0.7) await save;
    } else if (op === 'net') {
      net.mode = random.pick(['up', 'up', 'down', 'flaky', 'flaky', 'slow']);
      if (net.mode !== 'down') await tab.page.evaluate(() => globalThis.probe.setSync({ online: true }));
    } else if (op === 'flush') {
      await tab.page.evaluate(() => globalThis.probe.flushJournalOutbox()).catch(() => null);
    } else {
      const { mode } = net;
      net.mode = 'up';
      await tab.page.evaluate(() => globalThis.probe.pendingJournalWrites());
      if (op === 'reload') await tab.load(world.probe);
      const waiting = await tab.page.evaluate(async (d) => (await globalThis.probe.pendingJournalWrites()).find((e) => e.date === d), date);
      if (waiting) tab.day = { body: waiting.patch.body, etag: waiting.baseHash ? `"${waiting.baseHash}"` : null };
      else await read(tab);
      net.mode = mode;
    }
  }

  for (const d of world.devices) d.proxy.net.mode = 'up';
  let left = [];
  for (let i = 0; i < 40; i++) {
    for (const t of tabs) {
      await Promise.all(t.saves);
      t.saves = [];
      await t.page.evaluate(() => { globalThis.probe.setSync({ online: true }); return globalThis.probe.flushJournalOutbox(); });
    }
    left = (await Promise.all(tabs.map((t) => t.page.evaluate(() => globalThis.probe.pendingJournalWrites())))).flat();
    if (left.every((e) => e.refused)) break;
    await sleep(300);
  }
  const problems = left.some((e) => !e.refused) ? [`still queued: ${JSON.stringify(left)}`] : [];
  const disk = textOnDisk();
  const everything = [...disk.notes, ...disk.history].map((f) => f.text).join('\n') + JSON.stringify(left);
  for (const w of words) if (!everything.includes(w)) problems.push(`LOST ${w} of ${date}`);
  return { problems, say, wire: world.devices.flatMap((d) => d.proxy.net.log.map((l) => `${d.name}: ${l}`)) };
}

async function playRound(profileName, seed, world) {
  const profile = PROFILES[profileName];
  if (profile.journal) return playJournal(profile, seed, world);
  const random = randomFrom(seed);
  const say = [];
  const words = new Map();
  const dropped = new Set();
  let count = 0;
  const word = (id, kind = 'text') => {
    const w = `w${seed}x${count++}q`;
    words.set(w, { id, kind });
    return w;
  };
  const wordsIn = (text) => text.match(new RegExp(`w${seed}x\\d+q`, 'g')) ?? [];
  const drop = (text) => wordsIn(text).forEach((w) => dropped.add(w));

  const tabs = world.tabs.filter((t) => profile.devices.includes(t.device.name) && t.number < profile.tabs);
  for (const d of world.devices) { d.proxy.net.mode = 'up'; d.proxy.net.random = randomFrom(seed + 1); d.proxy.net.log = []; }

  const ids = Array.from({ length: profile.exact ? 1 : 2 }, (_, i) => `r${seed}n${i}`);
  const expected = new Map();
  const isList = random.next() < 0.5;
  for (const id of ids) {
    const lines = Array.from({ length: 8 }, (_, i) => `${isList ? '- [ ] ' : ''}line ${i}`);
    const note = { title: `Note ${id}`, tags: [], color: null, pinned: false, archived: false, kind: isList ? 'todo' : 'note', body: lines.join(isList ? '\n' : '\n\n') };
    await tabs[0].page.evaluate(([i, n]) => globalThis.probe.putNote(i, n, 'new'), [id, note]);
    expected.set(id, lines);
  }
  const gap = isList ? '\n' : '\n\n';
  for (const t of tabs) {
    t.views.clear();
    t.note = (id, next, outcome) => say.push(`   = ${t.device.name}${t.number} ${id} ${wordsIn(`${next.title} ${next.tags} ${next.body}`).slice(-1)} ${outcome}`);
    await t.refresh();
  }

  const open = (tab, id) => {
    if (!tab.views.has(id)) {
      const found = tab.list.find((n) => n.id === id);
      if (!found) return null;
      tab.views.set(id, { ...found });
    }
    return tab.views.get(id);
  };
  const save = (tab, id, change, opts) => {
    const was = open(tab, id);
    if (!was) return;
    const now = { ...was, ...change };
    tab.views.set(id, now);
    void tab.put(id, stateOf(now), was, opts);
  };

  const bag = Object.entries(profile.ops).flatMap(([op, n]) => Array(n).fill(op));
  const steps = 25 + random.int(20);
  for (let s = 0; s < steps; s++) {
    const tab = random.pick(tabs);
    const id = random.pick(ids);
    const op = random.pick(bag);
    const { net } = tab.device.proxy;
    say.push(`${tab.device.name}${tab.number} ${op} ${id} [${net.mode}]`);
    if (op === 'edit' || op === 'card') {
      const view = op === 'card' ? tab.list.find((n) => n.id === id) : open(tab, id);
      if (!view) continue;
      const lines = view.body.split(gap);
      const w = word(id);
      let at = random.int(lines.length);
      if (profile.parts) at = tab.device.name === 'phone' ? random.int(3) : 5 + random.int(3);
      if (random.next() < 0.65 || profile.exact) lines[at] = `${lines[at]} ${w}`;
      else lines.splice(at, 0, `${isList ? '- [ ] ' : ''}new ${w}`);
      if (profile.exact) expected.get(id)[at] += ` ${w}`;
      const next = { ...view, body: lines.join(gap) };
      if (op === 'edit') { tab.views.set(id, next); }
      void tab.put(id, stateOf(next), view);
      say.push(`   + ${w} at ${at}`);
    } else if (op === 'tick') {
      const view = open(tab, id);
      if (!view || !isList) continue;
      const lines = view.body.split(gap);
      const at = profile.parts ? (tab.device.name === 'phone' ? 0 : 5) + random.int(3) : random.int(lines.length);
      const flip = (line) => (line.startsWith('- [ ]') ? line.replace('- [ ]', '- [x]') : line.replace('- [x]', '- [ ]'));
      lines[at] = flip(lines[at]);
      if (profile.exact) expected.get(id)[at] = flip(expected.get(id)[at]);
      save(tab, id, { body: lines.join(gap) });
      say.push(`   x line ${at}`);
    } else if (op === 'remove') {
      const view = open(tab, id);
      if (!view) continue;
      const lines = view.body.split(gap);
      if (lines.length < 3) continue;
      const [gone] = lines.splice(random.int(lines.length), 1);
      drop(gone);
      save(tab, id, { body: lines.join(gap) });
      say.push(`   - ${gone}`);
    } else if (op === 'title') {
      const view = open(tab, id);
      if (!view) continue;
      drop(view.title);
      save(tab, id, { title: `Title ${word(id, 'title')}` });
    } else if (op === 'tag') {
      const view = open(tab, id);
      if (!view || view.tags.length > 15) continue;
      save(tab, id, { tags: [...view.tags, word(id, 'tag')] });
    } else if (op === 'pin') {
      const view = open(tab, id);
      if (view) save(tab, id, { pinned: !view.pinned });
    } else if (op === 'replace') {
      const view = open(tab, id);
      const theirs = tab.list.find((n) => n.id === id);
      if (!view || !theirs) continue;
      const now = { ...theirs, title: view.title, body: `${view.body}${gap}${isList ? '- [ ] ' : ''}mine ${word(id)}` };
      tab.views.set(id, now);
      void tab.put(id, stateOf(now), theirs, { forceSnapshot: true });
    } else if (op === 'net') {
      net.mode = random.pick(['up', 'up', 'down', 'flaky', 'flaky', 'slow']);
      if (net.mode !== 'down') for (const t of tabs) if (t.device === tab.device) await t.page.evaluate(() => globalThis.probe.setSync({ online: true }));
      say.push(`   -> ${net.mode}`);
    } else if (op === 'flush') {
      const flushing = tab.page.evaluate(() => globalThis.probe.flushOutbox()).catch(() => null);
      tab.saves.push(flushing);
      if (random.next() < 0.6) await flushing;
    } else if (op === 'reload') {
      const mode = net.mode;
      await tab.page.evaluate(() => globalThis.probe.pendingWrites());
      net.mode = 'up';
      await tab.load(world.probe);
      await tab.refresh();
      net.mode = mode;
    } else if (op === 'list') {
      const holding = random.next() < 0.3;
      const fetched = tab.refresh();
      if (holding) continue;
      if (await fetched) for (const [open_] of [...tab.views]) {
        const fresh = tab.list.find((n) => n.id === open_);
        if (fresh) tab.views.set(open_, { ...fresh });
      }
    } else if (op === 'create') {
      const made = `r${seed}m${s}`;
      ids.push(made);
      const note = { title: '', tags: [], color: null, pinned: false, archived: false, kind: 'note', body: `made ${word(made)}`, updated: new Date().toISOString() };
      tab.views.set(made, { ...note, id: made });
      void tab.put(made, stateOf(note), 'new');
    } else {
      if (net.mode === 'down') continue;
      if (op === 'purge') {
        for (const t of tabs) await Promise.all(t.saves);
        const now = textOnDisk().notes.find((f) => f.text.includes(`id: ${id}\n`));
        if (now) drop(now.text);
      }
      await tab.page.evaluate(([i, o]) => fetch(`/api/notes/${i}${o === 'purge' ? '' : `/${o}`}`, { method: o === 'purge' ? 'DELETE' : 'POST' }).catch(() => null), [id, op]);
      if (op === 'purge') for (const [w, about] of words) if (about.id === id && about.kind !== 'text') dropped.add(w);
    }
    if (random.next() < 0.35) await sleep(random.int(60));
  }

  const problems = [];
  for (const d of world.devices) d.proxy.net.mode = 'up';
  let left = [];
  for (let i = 0; i < 40; i++) {
    for (const t of tabs) {
      for (const outcome of await Promise.all(t.saves)) if (String(outcome).startsWith('threw')) problems.push(`a save ${outcome}`);
      t.saves = [];
      await t.page.evaluate(() => { globalThis.probe.setSync({ online: true }); return globalThis.probe.flushOutbox(); });
    }
    left = (await Promise.all(tabs.map((t) => t.page.evaluate(() => globalThis.probe.pendingWrites())))).flat();
    if (left.length === 0 || left.every((e) => e.refused)) break;
    await sleep(300);
  }
  if (left.length) problems.push(`still queued: ${JSON.stringify(left.map((e) => [e.id, e.refused?.status, e.refused?.reason]))}`);

  const disk = textOnDisk();
  for (const id of ids) {
    const files = disk.notes.filter((f) => f.text.includes(`id: ${id}\n`));
    if (files.length > 1) problems.push(`${id} is in ${files.length} files`);
    if (profile.exact) {
      const body = files[0]?.text.split(/\n---\n+/).slice(1).join('\n---\n').trim();
      const wanted = expected.get(id).join(gap);
      if (body !== wanted) problems.push(`${id} is not what was typed\n--- on the server\n${body}\n--- typed\n${wanted}`);
    }
  }
  const everything = [...disk.notes, ...disk.history].map((f) => f.text).join('\n');
  for (const [w, about] of words) {
    if (dropped.has(w)) continue;
    const where = about.kind === 'tag' ? disk.notes.filter((f) => f.text.includes(`id: ${about.id}\n`)).map((f) => f.text).join('\n') : everything;
    if (!where.includes(w)) problems.push(`LOST ${about.kind} ${w} of ${about.id}`);
  }
  return { problems, say, wire: world.devices.flatMap((d) => d.proxy.net.log.map((l) => `${d.name}: ${l}`)) };
}

let server;
let browser;
const proxies = [];
let failed = 0;
let played = 0;
try {
  const [probe] = await Promise.all([bundleProbe(), startServer().then((s) => { server = s; })]);
  browser = await chromium.launch(process.env.PAPYRA_CHROME ? { executablePath: process.env.PAPYRA_CHROME } : {});
  const world = { probe, devices: [], tabs: [] };
  let userId;
  let cookies;
  for (const name of Object.keys(PROXY_PORTS)) {
    const proxy = await startProxy(PROXY_PORTS[name]);
    proxies.push(proxy.server);
    const context = await browser.newContext();
    const device = { name, proxy, context };
    world.devices.push(device);
    const origin = `http://localhost:${PROXY_PORTS[name]}`;
    if (!cookies) {
      const res = await context.request.post(`${origin}/api/auth/setup`, {
        data: { username: 'sam', name: 'Sam', password: 'Scratch-pass-4412!', pin: '482913', timeZone: 'UTC', totpSecret: secret, totpCode: totp() },
      });
      if (!res.ok()) throw new Error(`setup: ${res.status()} ${await res.text()}`);
      userId = (await res.json()).id;
      cookies = await context.cookies();
    } else {
      await context.addCookies(cookies);
    }
    for (const number of [0, 1]) {
      const tab = new Tab(await context.newPage(), device, userId);
      tab.number = number;
      tab.page.on('pageerror', (e) => console.log(`  page error on ${name}: ${e.message}`));
      await tab.load(probe);
      world.tabs.push(tab);
    }
  }

  const names = Object.keys(PROFILES).filter((n) => !ONLY || n.includes(ONLY));
  for (let r = 0; r < ROUNDS; r++) {
    const name = names[r % names.length];
    const seed = FIRST_SEED + r;
    const { problems, say, wire } = await playRound(name, seed, world);
    played++;
    if (problems.length === 0) continue;
    failed++;
    console.log(`\n✗ ${name}, seed ${seed}\n  ${problems.slice(0, 6).join('\n  ')}`);
    if (VERBOSE) console.log(`  steps:\n    ${say.join('\n    ')}\n  wire:\n    ${wire.join('\n    ')}`);
  }
} finally {
  await browser?.close();
  proxies.forEach((p) => { p.closeAllConnections(); p.close(); });
  server?.kill();
  rmSync(work, { recursive: true, force: true });
}
console.log(failed === 0
  ? `check-sync: ${played} rounds from seed ${FIRST_SEED}, every word accounted for ✓`
  : `\ncheck-sync: ${failed} of ${played} rounds failed (repeat one with --rounds 1 --seed N --profile NAME --verbose)`);
process.exit(failed === 0 ? 0 : 1);
