// End-to-end check of the editor's insert paths against a real API: every way a
// picture, file or embed gets into a note, and that each one survives the round
// trip — visual editor → markdown on disk → reload → the same visual again,
// without the reopen rewriting the body.
//
// Starts its own throwaway API (a fresh data dir under the OS temp folder, never
// your vault) and a Vite dev server proxying to it, creates a first user through
// the normal setup endpoint, then drives Chromium.
//
//   pnpm --filter papyra-web run check:editor
//
// Needs the .NET SDK (the API runs with `dotnet run`).

import { spawn } from 'node:child_process';
import { createHmac, randomBytes } from 'node:crypto';
import { existsSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { chromium } from 'playwright';
import { AxeBuilder } from '@axe-core/playwright';

// RFC 6238 (SHA-1, 6 digits, 30 s) — what an authenticator app would show.
const B32 = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567';
function base32(bytes) {
  let bits = '';
  for (const b of bytes) bits += b.toString(2).padStart(8, '0');
  let out = '';
  for (let i = 0; i < bits.length; i += 5) out += B32[parseInt(bits.slice(i, i + 5).padEnd(5, '0'), 2)];
  return out;
}
function totp(secret) {
  let bits = '';
  for (const ch of secret) bits += B32.indexOf(ch).toString(2).padStart(5, '0');
  const key = Buffer.from(bits.match(/.{8}/g).map((b) => parseInt(b, 2)));
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(Math.floor(Date.now() / 30_000)));
  const h = createHmac('sha1', key).update(counter).digest();
  const o = h[h.length - 1] & 0xf;
  return String((h.readUInt32BE(o) & 0x7fffffff) % 1_000_000).padStart(6, '0');
}

const WEB = resolve(import.meta.dirname, '..');
const API_PROJECT = resolve(WEB, '../papyra.api/src/Papyra.Api');
// Not 5231: that is where Development settings point the API at a hand-started
// collab engine, and an API listening there asks itself about live rooms (every
// save then fails). The harness spawns the built engine instead (see below).
const API_PORT = 5243;
const COLLAB_SCRIPT = resolve(WEB, '../papyra.collab/dist/server.mjs');
const WEB_PORT = 4403;
const ORIGIN = `http://localhost:${WEB_PORT}`;
const NOTE = 'e2e-inserts';
const LINK_IMAGE = 'android-chrome-192x192.png';

// 1×1 PNG, 1×1 GIF, and a minimal PDF.
const PNG = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==', 'base64');
const GIF = Buffer.from('R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7', 'base64');
const PDF = Buffer.from('%PDF-1.1\n1 0 obj<<>>endobj\ntrailer<<>>\n%%EOF\n');

const failures = [];
const check = (ok, message) => { if (!ok) failures.push(message); };

// ── Servers ─────────────────────────────────────────────────────────────────
function start(cmd, args, opts) {
  const child = spawn(cmd, args, { ...opts, stdio: ['ignore', 'pipe', 'pipe'] });
  let log = '';
  child.stdout.on('data', (c) => { log += c; });
  child.stderr.on('data', (c) => { log += c; });
  child.logTail = () => log.split('\n').slice(-15).join('\n');
  return child;
}

async function waitFor(url, child, what) {
  const deadline = Date.now() + 180_000;
  while (Date.now() < deadline) {
    if (child.exitCode !== null) throw new Error(`${what} exited:\n${child.logTail()}`);
    try {
      const res = await fetch(url);
      if (res.status < 500) return;
    } catch {
      // not up yet
    }
    await new Promise((r) => setTimeout(r, 750));
  }
  throw new Error(`${what} did not start:\n${child.logTail()}`);
}

const dataDir = mkdtempSync(join(tmpdir(), 'papyra-e2e-'));
const api = start('dotnet', [
  'run', '--project', API_PROJECT, '--no-launch-profile', '--',
  `--Papyra:DataDir=${dataDir}`, `--urls=http://localhost:${API_PORT}`,
  // Spawn the bundled engine (`pnpm --filter papyra-collab run build`), with a
  // fresh secret, rather than connect to a dev one on 5231.
  '--Collab:Url=', `--Collab:Script=${COLLAB_SCRIPT}`, '--Collab:Secret=',
], { env: { ...process.env, ASPNETCORE_ENVIRONMENT: 'Development' } });
const web = start(process.execPath, [
  resolve(WEB, 'node_modules/vite/bin/vite.js'), '--port', String(WEB_PORT), '--strictPort',
], { cwd: WEB, env: { ...process.env, PAPYRA_API: `http://localhost:${API_PORT}` } });

const MEDIA_NOTE = 'e2e-media';

async function noteBody(page, id) {
  const list = await (await page.request.get(`${ORIGIN}/api/notes`)).json();
  return (list.find?.((n) => n.id === id) ?? {}).body ?? '';
}

async function waitForBody(page, id, test, timeout = 15_000) {
  const deadline = Date.now() + timeout;
  for (;;) {
    const b = await noteBody(page, id);
    if (test(b)) return b;
    if (Date.now() > deadline) return null;
    await page.waitForTimeout(300);
  }
}

// In the page: PNG files drawn on a canvas (real pixels, real sizes).
async function makePngs(page, specs) {
  return page.evaluate(async (specs) => {
    const out = [];
    for (const { name, w, h, color } of specs) {
      const c = document.createElement('canvas');
      c.width = w; c.height = h;
      const g = c.getContext('2d');
      g.fillStyle = color; g.fillRect(0, 0, w, h);
      const blob = await new Promise((r) => c.toBlob(r, 'image/png'));
      const bytes = new Uint8Array(await blob.arrayBuffer());
      let bin = '';
      for (let i = 0; i < bytes.length; i += 0x8000) bin += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
      out.push({ name, type: 'image/png', base64: btoa(bin) });
    }
    return out;
  }, specs);
}

// Dispatch a drag of these files ending at (x, y) on whatever is there, or
// (x, y omitted) on the lower half of the note's last block.
async function dropAt(page, files, x, y) {
  await page.evaluate(({ files, x, y }) => {
    if (x === undefined) {
      const last = document.querySelector('.luthor-content-editable').lastElementChild;
      last.scrollIntoView({ block: 'center' });
      const r = last.getBoundingClientRect();
      x = r.left + 20;
      y = r.bottom - 2;
    }
    const dt = new DataTransfer();
    for (const f of files) {
      const bytes = f.base64 ? Uint8Array.from(atob(f.base64), (c) => c.charCodeAt(0)) : new Uint8Array(f.size);
      dt.items.add(new File([bytes], f.name, { type: f.type }));
    }
    const target = document.elementFromPoint(x, y);
    for (const t of ['dragenter', 'dragover', 'drop']) {
      target.dispatchEvent(new DragEvent(t, { dataTransfer: dt, bubbles: true, cancelable: true, clientX: x, clientY: y }));
    }
  }, { files, x, y });
}

async function openNote(page, id) {
  await page.goto(`${ORIGIN}/note/${id}`);
  await page.locator('.luthor-content-editable').waitFor({ timeout: 30_000 });
  await page.waitForTimeout(1500);
}

async function checkMedia(page) {
  console.log('· media: setup');
  const [wide] = await makePngs(page, [{ name: 'wide.png', w: 1200, h: 800, color: '#7aaa8a' }]);
  const up = await page.request.post(`${ORIGIN}/api/media/upload?noteId=${MEDIA_NOTE}`, {
    multipart: { file: { name: 'wide.png', mimeType: 'image/png', buffer: Buffer.from(wide.base64, 'base64') } },
  });
  const picture = (await up.json()).filename;
  const start = `Intro\n\n![[${picture}]]\n\nOutro`;
  await page.request.put(`${ORIGIN}/api/notes/${MEDIA_NOTE}`, {
    data: { title: 'Media', tags: [], color: null, pinned: false, archived: false, kind: 'note', body: start },
  });
  await openNote(page, MEDIA_NOTE);
  check(await noteBody(page, MEDIA_NOTE) === start, 'media: opening the note rewrote it');

  // Clicking a selected picture again and again: its toolbar stays put (the
  // old bug: the bar blinked away and back on every click).
  console.log('· media: repeated clicks');
  const img = page.locator('.luthor-media img').first();
  await img.scrollIntoViewIfNeeded();
  await img.click();
  await page.locator('.luthor-media__toolbar').waitFor({ timeout: 5000 });
  await page.evaluate(() => {
    window.__toolbarRemovals = 0;
    new MutationObserver((records) => {
      for (const r of records) for (const n of r.removedNodes) {
        if (n.nodeType === 1 && (n.matches('.luthor-media__toolbar') || n.querySelector('.luthor-media__toolbar'))) window.__toolbarRemovals++;
      }
    }).observe(document.body, { childList: true, subtree: true });
  });
  for (let i = 0; i < 10; i++) { await img.click(); await page.waitForTimeout(60); }
  const clicks = await page.evaluate(() => ({
    removals: window.__toolbarRemovals,
    toolbar: !!document.querySelector('.luthor-media__toolbar'),
    textBar: [...document.querySelectorAll('.luthor-floating-toolbar')].some((el) => el.getBoundingClientRect().width > 0),
  }));
  check(clicks.toolbar && clicks.removals === 0, `media: toolbar left or blinked during 10 clicks (${JSON.stringify(clicks)})`);
  check(!clicks.textBar, 'media: the text formatting bar showed over a selected picture');

  // Keyboard resize, then a handle drag: each saves the width in the markdown.
  console.log('· media: resize');
  const frameWidth = () => page.locator('.luthor-media__frame').first().evaluate((el) => Math.round(el.getBoundingClientRect().width));
  const w0 = await frameWidth();
  await page.keyboard.press('Shift+ArrowLeft');
  await page.keyboard.press('Shift+ArrowLeft');
  const keyedWidth = (b) => Number(/\|(\d+)\]\]/.exec(b)?.[1]);
  const keyed = await waitForBody(page, MEDIA_NOTE, (b) => Math.abs(keyedWidth(b) - (w0 - 20)) <= 2);
  check(!!keyed, `media: Shift+← twice did not save about |${w0 - 20} (${JSON.stringify(await noteBody(page, MEDIA_NOTE))})`);

  const handle = page.locator('.luthor-media__handle--right').first();
  const hb = await handle.boundingBox();
  await page.mouse.move(hb.x + hb.width / 2, hb.y + hb.height / 2);
  await page.mouse.down();
  for (let i = 1; i <= 5; i++) await page.mouse.move(hb.x + hb.width / 2 - i * 20, hb.y + hb.height / 2);
  await page.mouse.up();
  const dragged = await waitForBody(page, MEDIA_NOTE, (b) => keyedWidth(b) < keyedWidth(keyed ?? '') - 40);
  const savedWidth = Number(/\|(\d+)\]\]/.exec(dragged ?? '')?.[1]);
  check(!!dragged && savedWidth < w0 - 20, `media: dragging the handle did not save a smaller width (${JSON.stringify(dragged)})`);
  const selectionStyle = await page.evaluate(() => document.body.style.userSelect);
  check(selectionStyle !== 'none', 'media: text selection stayed disabled after a resize');

  await openNote(page, MEDIA_NOTE);
  const afterReload = await frameWidth();
  check(Math.abs(afterReload - savedWidth) <= 2, `media: width after reload ${afterReload} ≠ saved ${savedWidth}`);
  check(await noteBody(page, MEDIA_NOTE) === dragged, 'media: reopening a resized picture rewrote the note');

  // Four files dropped on the lower half of "Intro": they land right after it,
  // in the order they were dropped, each through a placeholder.
  console.log('· media: ordered drop');
  const four = await makePngs(page, [1, 2, 3, 4].map((n) => ({ name: `order-${n}.png`, w: 40 * n, h: 30, color: '#a0785a' })));
  const intro = await page.locator('.luthor-content-editable > *').first().boundingBox();
  await dropAt(page, four, intro.x + 20, intro.y + intro.height * 0.75);
  const ordered = await waitForBody(page, MEDIA_NOTE, (b) => (b.match(/order-\d/g) ?? []).length === 4);
  const order = (ordered ?? '').match(/order-\d/g)?.join(',');
  check(order === 'order-1,order-2,order-3,order-4', `media: 4-file drop landed as ${order}`);
  check((ordered ?? '').indexOf('order-1') > (ordered ?? '').indexOf('Intro') && (ordered ?? '').indexOf('order-4') < (ordered ?? '').indexOf(picture),
    `media: the drop did not land between Intro and the picture (${JSON.stringify(ordered)})`);
  check(!(await page.locator('.media-drop').count()), 'media: "Drop to attach" stuck after a drop');

  // A drop on the title goes before the first block.
  console.log('· media: drop on the title');
  const [titled] = await makePngs(page, [{ name: 'on-title.png', w: 60, h: 40, color: '#5a78a0' }]);
  const title = await page.locator('.note-editor input').first().boundingBox();
  await dropAt(page, [titled], title.x + 30, title.y + title.height / 2);
  const onTitle = await waitForBody(page, MEDIA_NOTE, (b) => b.includes('on-title-'));
  check(!!onTitle && onTitle.trimStart().startsWith('![[on-title-'), `media: a drop on the title did not land first (${JSON.stringify(onTitle?.slice(0, 80))})`);

  // Word/Excel paste (HTML + a picture of it on the clipboard) → the text, no upload.
  console.log('· media: Word paste');
  const uploadsBefore = (await noteBody(page, MEDIA_NOTE)).match(/!\[\[/g)?.length ?? 0;
  await page.evaluate(() => {
    const root = document.querySelector('.luthor-content-editable');
    const last = root.lastElementChild;
    const range = document.createRange();
    range.selectNodeContents(last);
    range.collapse(false);
    const sel = window.getSelection();
    sel.removeAllRanges();
    sel.addRange(range);
    root.focus();
    const dt = new DataTransfer();
    dt.setData('text/html', '<html xmlns:o="urn:schemas-microsoft-com:office:office"><body><p class=MsoNormal><b>Bold from Word</b> and more</p></body></html>');
    dt.setData('text/plain', 'Bold from Word and more');
    dt.items.add(new File([new Uint8Array([137, 80, 78, 71])], 'image.png', { type: 'image/png' }));
    root.dispatchEvent(new ClipboardEvent('paste', { clipboardData: dt, bubbles: true, cancelable: true }));
  });
  const pasted = await waitForBody(page, MEDIA_NOTE, (b) => b.includes('Bold from Word'));
  check(!!pasted, 'media: a Word paste did not insert its text');
  check(((pasted ?? '').match(/!\[\[/g)?.length ?? 0) === uploadsBefore, 'media: a Word paste also uploaded a picture of itself');

  // Markdown from a plain-text source (a code editor, a terminal) arrives formatted, as if typed:
  // `## Heading` is a heading and `- item` a list, not the literal characters. A heading used to be
  // turned into a link of itself, because "#…" counts as a page anchor.
  console.log('· media: markdown paste');
  await page.evaluate(() => {
    const root = document.querySelector('.luthor-content-editable');
    const range = document.createRange();
    range.selectNodeContents(root.lastElementChild);
    range.collapse(false);
    const sel = window.getSelection();
    sel.removeAllRanges();
    sel.addRange(range);
    root.focus();
    const dt = new DataTransfer();
    dt.setData('text/plain', '## Pasted heading\n\n- first item\n- **second** item');
    root.dispatchEvent(new ClipboardEvent('paste', { clipboardData: dt, bubbles: true, cancelable: true }));
  });
  const mdPasted = await waitForBody(page, MEDIA_NOTE, (b) => b.includes('Pasted heading'));
  // Each block carries its `^id` anchor once saved, so match the line up to it.
  const at = (b, line) => new RegExp(`^${line}( \\^[\\w-]+)?$`, 'm').test(b ?? '');
  check(at(mdPasted, '## Pasted heading'), `media: a pasted ## heading did not become a heading (${JSON.stringify(mdPasted?.match(/.*Pasted heading.*/)?.[0])})`);
  check(at(mdPasted, '- first item') && (mdPasted ?? '').includes('**second**'), 'media: a pasted list did not arrive as a list with bold');
  check(!!mdPasted && !mdPasted.includes('[## Pasted heading]'), 'media: a pasted heading was turned into a link');

  // Cancel an upload in flight: nothing lands, nothing is left behind.
  console.log('· media: cancel');
  await page.route('**/api/media/upload**', async (route) => { await new Promise((r) => setTimeout(r, 4000)); await route.continue().catch(() => {}); });
  const [slow] = await makePngs(page, [{ name: 'cancel-me.png', w: 50, h: 50, color: '#333333' }]);
  await dropAt(page, [slow]);
  const cancel = page.getByRole('button', { name: /Cancel uploading cancel-me/ });
  await cancel.waitFor({ timeout: 5000 });
  await cancel.click();
  await page.waitForTimeout(5000);
  await page.unroute('**/api/media/upload**');
  check(!(await noteBody(page, MEDIA_NOTE)).includes('cancel-me'), 'media: a cancelled upload still landed');
  check(!(await page.locator('.luthor-upload').count()), 'media: a cancelled upload left its placeholder');

  // Too big for its kind: refused before a byte is sent, said once.
  console.log('· media: oversized');
  let uploads = 0;
  const countUploads = (req) => { if (req.url().includes('/api/media/upload')) uploads++; };
  page.on('request', countUploads);
  await dropAt(page, [{ name: 'huge.png', type: 'image/png', size: 31 * 1024 * 1024 }]);
  await page.waitForTimeout(1500);
  page.off('request', countUploads);
  check(uploads === 0, `media: an oversized file was sent anyway (${uploads} upload requests)`);
  check(await page.getByText(/over the 30 MB limit for images/).count() === 1, 'media: an oversized file was not refused with one message');

  // A video brings its poster frame and size (captured in the browser).
  console.log('· media: video poster');
  const video = await page.evaluate(async () => {
    const c = document.createElement('canvas');
    c.width = 320; c.height = 180;
    const g = c.getContext('2d');
    const stream = c.captureStream(15);
    const rec = new MediaRecorder(stream, { mimeType: 'video/webm' });
    const chunks = [];
    rec.ondataavailable = (e) => chunks.push(e.data);
    let frame = 0;
    const tick = setInterval(() => { g.fillStyle = frame++ % 2 ? '#7aaa8a' : '#a0785a'; g.fillRect(0, 0, 320, 180); }, 60);
    rec.start();
    await new Promise((r) => setTimeout(r, 1500));
    rec.stop();
    await new Promise((r) => { rec.onstop = r; });
    clearInterval(tick);
    const bytes = new Uint8Array(await new Blob(chunks).arrayBuffer());
    let bin = '';
    for (let i = 0; i < bytes.length; i += 0x8000) bin += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
    return { name: 'clip.webm', type: 'video/webm', base64: btoa(bin) };
  });
  await dropAt(page, [video]);
  const withVideo = await waitForBody(page, MEDIA_NOTE, (b) => /!\[\[clip-[^\]]+\.webm\]\]/.test(b), 20_000);
  const clip = /!\[\[(clip-[^\]|]+\.webm)/.exec(withVideo ?? '')?.[1];
  const clipMeta = clip ? await (await page.request.get(`${ORIGIN}/api/media/${clip}/meta`)).json() : null;
  check(!!clipMeta?.poster && clipMeta?.width === 320 && clipMeta?.height === 180,
    `media: the video did not keep its browser-made poster and size (${JSON.stringify(clipMeta)})`);

  // A missing file says so, with a way to try again.
  console.log('· media: broken');
  await page.request.put(`${ORIGIN}/api/notes/${MEDIA_NOTE}`, {
    data: { title: 'Media', tags: [], color: null, pinned: false, archived: false, kind: 'note', body: 'Gone:\n\n![[missing-e2e.png]]' },
  });
  await openNote(page, MEDIA_NOTE);
  check(await page.getByRole('button', { name: 'Retry' }).count() >= 1, 'media: a missing picture shows no Retry');

  // Switching the theme keeps every picture (no editor rebuild).
  console.log('· media: theme switch');
  await page.request.put(`${ORIGIN}/api/notes/${MEDIA_NOTE}`, {
    data: { title: 'Media', tags: [], color: null, pinned: false, archived: false, kind: 'note', body: start },
  });
  await openNote(page, MEDIA_NOTE);
  const kept = await page.evaluate(async () => {
    const before = document.querySelector('.luthor-media img');
    document.querySelector('button[aria-label^="Switch to"]')?.click();
    await new Promise((r) => setTimeout(r, 800));
    return { same: document.querySelector('.luthor-media img') === before && before?.isConnected };
  });
  check(kept.same, 'media: switching the theme rebuilt the editor (the picture reloaded)');

  // A selected picture with its toolbar and handles, both themes: WCAG 2.2 AA.
  console.log('· media: accessibility');
  for (const theme of ['first', 'second']) {
    await page.locator('.luthor-media img').first().click();
    await page.locator('.luthor-media__toolbar').waitFor({ timeout: 5000 });
    const scan = await new AxeBuilder({ page })
      .include('.note-editor__canvas')
      .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'])
      .analyze();
    for (const v of scan.violations) {
      check(false, `media a11y (${theme} theme): ${v.id} — ${v.help} (${v.nodes.map((n) => n.target.join(' ')).slice(0, 3).join(', ')})`);
    }
    await page.evaluate(() => document.querySelector('button[aria-label^="Switch to"]')?.click());
    await page.waitForTimeout(600);
  }

  // A right-to-left note: the picture's toolbar stays inside it and the
  // handles still resize the way they are dragged.
  console.log('· media: right-to-left');
  await page.request.put(`${ORIGIN}/api/notes/${MEDIA_NOTE}`, {
    data: { title: 'Media', tags: [], color: null, pinned: false, archived: false, kind: 'note',
      body: `مرحبا بالعالم، هذه ملاحظة\n\n![[${picture}|400]]\n\nשלום עולם` },
  });
  await openNote(page, MEDIA_NOTE);
  await page.evaluate(() => { document.documentElement.dir = 'rtl'; });
  await page.locator('.luthor-media img').first().click();
  await page.locator('.luthor-media__toolbar').waitFor({ timeout: 5000 });
  const rtl = await page.evaluate(() => {
    const frame = document.querySelector('.luthor-media__frame').getBoundingClientRect();
    const bar = document.querySelector('.luthor-media__toolbar').getBoundingClientRect();
    const left = document.querySelector('.luthor-media__handle--left').getBoundingClientRect();
    const right = document.querySelector('.luthor-media__handle--right').getBoundingClientRect();
    return {
      barInside: bar.left >= frame.left - 1 && bar.right <= frame.right + 1,
      handles: Math.abs(left.left + left.width / 2 - frame.left) < 12 && Math.abs(right.left + right.width / 2 - frame.right) < 12,
    };
  });
  check(rtl.barInside && rtl.handles, `media: right-to-left layout of the picture's toolbar/handles is off (${JSON.stringify(rtl)})`);
  const rh = await page.locator('.luthor-media__handle--right').first().boundingBox();
  await page.mouse.move(rh.x + rh.width / 2, rh.y + rh.height / 2);
  await page.mouse.down();
  for (let i = 1; i <= 4; i++) await page.mouse.move(rh.x + rh.width / 2 - i * 20, rh.y + rh.height / 2);
  await page.mouse.up();
  const rtlBody = await waitForBody(page, MEDIA_NOTE, (b) => /\|(\d+)\]\]/.test(b) && Number(/\|(\d+)\]\]/.exec(b)[1]) < 400);
  check(!!rtlBody, `media: in a right-to-left note, dragging the right handle inwards did not shrink the picture (${JSON.stringify(await noteBody(page, MEDIA_NOTE))})`);
  await page.evaluate(() => { document.documentElement.dir = ''; });

  // Reduced motion: the attachment toolbar appears without animating.
  console.log('· media: reduced motion');
  await page.emulateMedia({ reducedMotion: 'reduce' });
  await openNote(page, MEDIA_NOTE);
  await page.locator('.luthor-media img').first().click();
  await page.locator('.luthor-media__toolbar').waitFor({ timeout: 5000 });
  const motion = await page.evaluate(() => {
    const cs = getComputedStyle(document.querySelector('.luthor-media__toolbar'));
    return { animation: cs.animationName, transition: cs.transitionDuration };
  });
  // (A global reduce rule's 0.01 ms counts as none — it exists so end events still fire.)
  const longest = Math.max(...motion.transition.split(',').map((d) => (d.trim().endsWith('ms') ? parseFloat(d) / 1000 : parseFloat(d))));
  check(motion.animation === 'none' && longest <= 0.01,
    `media: the toolbar still moves with reduced motion on (${JSON.stringify(motion)})`);
  await page.emulateMedia({ reducedMotion: null });

  // A PDF is a desktop-style card (icon + name); a double-click previews it at
  // its page over the note, or — with no inline viewer (headless browsers) —
  // offers the framable route in a new tab.
  console.log('· media: PDF preview');
  const pdfUp = await page.request.post(`${ORIGIN}/api/media/upload?noteId=${MEDIA_NOTE}`, {
    multipart: { file: { name: 'report.pdf', mimeType: 'application/pdf', buffer: PDF } },
  });
  const pdfName = (await pdfUp.json()).filename;
  await page.request.put(`${ORIGIN}/api/notes/${MEDIA_NOTE}`, {
    data: { title: 'Media', tags: [], color: null, pinned: false, archived: false, kind: 'note', body: `Read:\n\n![[${pdfName}#page=2]]` },
  });
  await openNote(page, MEDIA_NOTE);
  const viewer = await page.evaluate(() => navigator.pdfViewerEnabled);
  const viewUrl = `/api/media/view/${pdfName}#page=2`;
  const pdfCard = page.locator('.file-card').first();
  await pdfCard.waitFor({ timeout: 5000 });
  check(await pdfCard.locator('.file-icon__label').textContent() === 'PDF', 'media: the PDF card has no PDF icon');
  await pdfCard.dblclick();
  const preview = page.locator('.doc-preview');
  await preview.waitFor({ timeout: 5000 });
  if (viewer) {
    const frame = preview.locator('iframe.doc-preview__frame');
    await frame.waitFor({ timeout: 5000 });
    check(await frame.getAttribute('src') === viewUrl, `media: PDF frame src ${await frame.getAttribute('src')}`);
  } else {
    check(await preview.getByRole('link', { name: /Open in new tab/ }).getAttribute('href') === viewUrl, 'media: no-viewer PDF preview has no new-tab link to the view route');
  }
  await page.keyboard.press('Escape');
  await preview.waitFor({ state: 'detached', timeout: 3000 });
  // Selected, its bar sits beside the card (level with it), covering nothing.
  await pdfCard.click();
  const docBar = page.locator('.luthor-media--host-card .luthor-media__toolbar');
  await docBar.waitFor({ timeout: 3000 });
  await page.waitForTimeout(300);
  const [barBox, cardBox] = [await docBar.boundingBox(), await pdfCard.boundingBox()];
  check(!!barBox && !!cardBox && (barBox.x >= cardBox.x + cardBox.width - 1 || barBox.x + barBox.width <= cardBox.x + 1)
    && barBox.y < cardBox.y + cardBox.height && barBox.y + barBox.height > cardBox.y,
    `media: a document's toolbar is not beside its card (${JSON.stringify({ barBox, cardBox })})`);
  check(/PDF · \d/.test(await docBar.locator('[data-media-label="papyra.file-info"]').textContent() ?? ''), 'media: the document toolbar has no type · size');
  const viewRes = await page.request.get(`${ORIGIN}/api/media/view/${pdfName}`);
  check(viewRes.headers()['x-frame-options'] === 'SAMEORIGIN' && /frame-ancestors 'self'/.test(viewRes.headers()['content-security-policy'] ?? ''),
    'media: the PDF view route is not framable by Papyra itself');
  const cardScan = await new AxeBuilder({ page }).include('.luthor-media').withTags(['wcag2a', 'wcag2aa', 'wcag21aa', 'wcag22aa']).analyze();
  for (const v of cardScan.violations) {
    const where = v.nodes.map((n) => `${n.html.slice(0, 120)} ${JSON.stringify(n.any?.[0]?.data ?? {})}`).join(' | ');
    check(false, `media a11y (PDF card): ${v.id} — ${v.help} — ${where}`);
  }

  // Cards on the desk load thumbnails, never the originals.
  console.log('· media: cards');
  await page.request.put(`${ORIGIN}/api/notes/${MEDIA_NOTE}`, {
    data: { title: 'Media', tags: [], color: null, pinned: false, archived: false, kind: 'note', body: start },
  });
  await page.goto(`${ORIGIN}/`);
  // A vault picture's cover appears once its metadata is in (a web image's at once).
  await page.locator('.card-media__cover img[src*="/api/media/"]').first().waitFor({ timeout: 15_000 });
  const cardSrcs = await page.locator('.card-media__cover img, .card-media__thumb img').evaluateAll((els) => els.map((e) => e.currentSrc || e.src));
  // Web images (a link to another site) have no thumbnail; vault files always do.
  const vault = cardSrcs.filter((s) => s.includes('/api/media/'));
  check(vault.length > 0 && vault.every((s) => s.includes('/thumb?')), `media: cards loaded originals (${JSON.stringify(cardSrcs)})`);
}


// The production bundle the API serves from wwwroot (`pnpm run build`): budgets
// are meaningless against the Vite dev server's unbundled modules.
const API_ORIGIN = `http://localhost:${API_PORT}`;
// Requests in flight at once are the browser's to schedule (6 per host over
// HTTP/1.1, multiplexed over HTTP/2), so they are reported, not budgeted; what
// the app controls is how many it asks for (lazy loading) and which (thumbs).
const BUDGET = { firstPaintMs: 1000, cls: 0.02, heapMb: 150, noteRequests: 100, deskRequests: 120 };

async function checkPerf(browser) {
  if (!existsSync(resolve(WEB, '../papyra.api/src/Papyra.Api/wwwroot/index.html'))) {
    console.log('· perf: skipped — no production build in wwwroot (run `pnpm run build` first)');
    return;
  }
  console.log('· perf: setup (200 pictures, 300 notes)');
  const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
  // Layout shifts and media requests, recorded from the first byte of every page.
  await context.addInitScript(() => {
    window.__cls = 0;
    new PerformanceObserver((list) => {
      for (const e of list.getEntries()) {
        if (e.hadRecentInput) continue;
        window.__cls += e.value;
        (window.__shifts ??= []).push([Math.round(e.startTime), +e.value.toFixed(4),
          e.sources?.map((x) => x.node?.className?.toString?.().slice(0, 40)).join('|')]);
      }
    }).observe({ type: 'layout-shift', buffered: true });
  });
  // The signed-in session from the editor checks: cookies are per host, not
  // per port, so it is valid on the API's own origin too.
  await context.addCookies(await browser.contexts()[0].cookies(ORIGIN));
  const page = await context.newPage();

  let inFlight = 0;
  let maxInFlight = 0;
  const media = [];
  page.on('request', (r) => {
    if (!r.url().includes('/api/media/') || r.method() !== 'GET') return;
    media.push(r.url().replace(API_ORIGIN, ''));
    inFlight++;
    maxInFlight = Math.max(maxInFlight, inFlight);
  });
  const settled = (r) => { if (r.url().includes('/api/media/') && r.method() === 'GET') inFlight = Math.max(0, inFlight - 1); };
  page.on('requestfinished', settled);
  page.on('requestfailed', settled);

  // 200 distinct photo-sized pictures, made on a canvas.
  await page.goto(`${API_ORIGIN}/`);
  const pictures = await page.evaluate(async () => {
    const out = [];
    for (let i = 0; i < 200; i++) {
      const c = document.createElement('canvas');
      c.width = 1600; c.height = 1200;
      const g = c.getContext('2d');
      g.fillStyle = `hsl(${(i * 37) % 360} 45% 55%)`;
      g.fillRect(0, 0, 1600, 1200);
      g.fillStyle = '#fff';
      g.font = 'bold 160px sans-serif';
      g.fillText(String(i), 100, 600);
      const blob = await new Promise((r) => c.toBlob(r, 'image/png'));
      const f = new FormData();
      f.append('file', new File([blob], `perf-${i}.png`, { type: 'image/png' }));
      const res = await fetch('/api/media/upload?noteId=perf', { method: 'POST', body: f });
      out.push((await res.json()).filename);
    }
    return out;
  });
  check(pictures.length === 200 && pictures.every(Boolean), `perf: uploads failed (${pictures.filter(Boolean).length}/200)`);
  const body = pictures.map((p, i) => `Picture ${i}\n\n![[${p}]]`).join('\n\n');
  await page.request.put(`${API_ORIGIN}/api/notes/perf`, {
    data: { title: 'Perf: 200 pictures', tags: [], color: null, pinned: false, archived: false, kind: 'note', body },
  });
  for (let i = 0; i < 300; i += 25) {
    await Promise.all(Array.from({ length: 25 }, (_, k) => page.request.put(`${API_ORIGIN}/api/notes/card-${i + k}`, {
      data: { title: `Card ${i + k}`, tags: [], color: null, pinned: false, archived: false, kind: 'note',
        body: `A note with a photo.\n\n![[${pictures[(i + k) % 200]}]]` },
    })));
  }

  // The editor waits on one batched metadata request: it must be quick.
  const metaStart = Date.now();
  await page.request.post(`${API_ORIGIN}/api/media/meta`, { data: { names: pictures } });
  const metaMs = Date.now() - metaStart;
  console.log(JSON.stringify({ metaBatchMs: metaMs }));
  check(metaMs < 300, `perf: metadata for 200 pictures took ${metaMs} ms (budget 300)`);

  // A 200-picture note, opened cold: content on screen fast, nothing jumping,
  // only what is near the viewport loading, thumbnails not originals.
  console.log('· perf: 200-picture note');
  media.length = 0;
  maxInFlight = 0;
  await page.goto(`${API_ORIGIN}/note/perf`);
  await page.waitForFunction(() => document.querySelectorAll('.luthor-media').length >= 200, null, { timeout: 30_000 });
  const firstPaint = await page.evaluate(() => {
    const frames = document.querySelectorAll('.luthor-media');
    return frames.length >= 200 ? performance.now() : null;
  });
  await page.waitForTimeout(3000);
  const timeline = await page.evaluate(() => ({
    meta: performance.getEntriesByType('resource').filter((e) => e.name.includes('/api/media/meta')).map((e) => [Math.round(e.startTime), Math.round(e.responseEnd)]),
    notes: performance.getEntriesByType('resource').filter((e) => /\/api\/notes(\?|$)/.test(e.name)).map((e) => [Math.round(e.startTime), Math.round(e.responseEnd)]),
    fcp: Math.round(performance.getEntriesByName('first-contentful-paint')[0]?.startTime ?? -1),
    shifts: window.__shifts ?? [],
  }));
  console.log(JSON.stringify({ timeline }));
  const notePerf = await page.evaluate(() => ({
    cls: window.__cls,
    heapMb: performance.memory ? performance.memory.usedJSHeapSize / 1048576 : null,
    loaded: [...document.querySelectorAll('.luthor-media img')].filter((i) => i.complete && i.naturalWidth > 0).length,
  }));
  const originals = media.filter((u) => /\/api\/media\/perf-[^/?]+\.png$/.test(u.split('?')[0]) && !u.includes('/thumb'));
  console.log(JSON.stringify({ note: { firstPaintMs: Math.round(firstPaint), ...notePerf, requests: media.length, maxInFlight } }));
  check(firstPaint !== null && firstPaint < BUDGET.firstPaintMs, `perf: 200-picture note took ${Math.round(firstPaint)} ms to show (budget ${BUDGET.firstPaintMs})`);
  check(notePerf.cls < BUDGET.cls, `perf: 200-picture note layout shift ${notePerf.cls.toFixed(4)} (budget ${BUDGET.cls})`);
  check(notePerf.heapMb === null || notePerf.heapMb < BUDGET.heapMb, `perf: 200-picture note heap ${notePerf.heapMb?.toFixed(0)} MB (budget ${BUDGET.heapMb})`);
  check(media.length < BUDGET.noteRequests, `perf: opening the note fetched ${media.length} pictures (lazy loading should keep it near the viewport)`);
  check(originals.length === 0, `perf: the note loaded ${originals.length} full-size originals for 1600px pictures in a narrower column`);

  // The desk with 300 photo cards: thumbnails only, near the viewport only.
  console.log('· perf: 300-card desk');
  media.length = 0;
  maxInFlight = 0;
  await page.goto(`${API_ORIGIN}/`);
  await page.locator('.card-media__cover img').first().waitFor({ timeout: 30_000 });
  await page.waitForTimeout(2500);
  const deskCls = await page.evaluate(() => window.__cls);
  const deskOriginals = media.filter((u) => !u.includes('/thumb') && !u.includes('/meta'));
  console.log(JSON.stringify({ desk: { requests: media.length, maxInFlight, cls: deskCls } }));
  check(deskOriginals.length === 0, `perf: the desk loaded originals (${deskOriginals.slice(0, 3).join(', ')})`);
  check(media.filter((u) => u.includes('/thumb')).length < BUDGET.deskRequests, `perf: the desk fetched ${media.length} thumbnails up front (lazy loading should keep it near the viewport)`);
  check(deskCls < BUDGET.cls, `perf: the desk shifted ${deskCls.toFixed(4)} while loading (budget ${BUDGET.cls})`);

  // A journal day with thirty photos: the same budgets as a note — on screen fast,
  // nothing jumping, thumbnails only, only what is near the viewport.
  console.log('· perf: 30-photo journal day');
  // Yesterday: today's page was locked by the journal check above.
  const todayPage = await (await page.request.get(`${API_ORIGIN}/api/journal/today`)).json();
  const [ty, tm, td] = todayPage.date.split('-').map(Number);
  const earlier = new Date(Date.UTC(ty, tm - 1, td - 1));
  const day = { date: earlier.toISOString().slice(0, 10) };
  const thirty = pictures.slice(0, 30);
  await page.request.put(`${API_ORIGIN}/api/journal/${day.date}`, {
    data: { body: `Thirty pictures from the trip.\n\n${thirty.map((p) => `![[${p}]]`).join('\n\n')}`, mood: 5 },
  });
  media.length = 0;
  maxInFlight = 0;
  await page.evaluate(() => { window.__cls = 0; window.__shifts = []; });
  await page.goto(`${API_ORIGIN}/journal/${day.date}`);
  await page.waitForFunction(() => document.querySelectorAll('.luthor-media').length >= 30, null, { timeout: 30_000 });
  const journalPaint = await page.evaluate(() => performance.now());
  await page.waitForTimeout(2500);
  const journalCls = await page.evaluate(() => window.__cls);
  const journalOriginals = media.filter((u) => /\/api\/media\/perf-[^/?]+\.png$/.test(u.split('?')[0]) && !u.includes('/thumb'));
  console.log(JSON.stringify({ journal: { firstPaintMs: Math.round(journalPaint), cls: journalCls, requests: media.length } }));
  check(journalPaint < BUDGET.firstPaintMs, `perf: a 30-photo journal day took ${Math.round(journalPaint)} ms to show (budget ${BUDGET.firstPaintMs})`);
  check(journalCls < BUDGET.cls, `perf: a 30-photo journal day shifted ${journalCls.toFixed(4)} (budget ${BUDGET.cls})`);
  check(journalOriginals.length === 0, `perf: the journal day loaded ${journalOriginals.length} full-size originals`);
  check(await page.locator('.photo-strip__item').count() === 30, 'perf: the photo strip did not list all thirty pictures');
  await context.close();
}

// The journal page is the same editor on a day: what it adds (the `/` commands, the
// drag handle, a mood, a photo strip, a lock) must survive a reload without the
// reopen rewriting the day.
async function checkJournal(page) {
  console.log('· journal: setup');
  const today = (await (await page.request.get(`${ORIGIN}/api/journal/today`)).json()).date;
  const [a, b, c] = await makePngs(page, ['#7aaa8a', '#c9a37a', '#6a7fa0'].map((color, i) => ({ name: `j-${i}.png`, w: 400, h: 260, color })));
  const names = [];
  for (const f of [a, b, c]) {
    const up = await page.request.post(`${ORIGIN}/api/media/upload`, {
      multipart: { file: { name: f.name, mimeType: 'image/png', buffer: Buffer.from(f.base64, 'base64') } },
    });
    names.push((await up.json()).filename);
  }
  const start = `Walked by the river.\n\n${names.map((n) => `![[${n}]]`).join('\n\n')}\n\nHome by six.`;
  const day = async () => (await page.request.get(`${ORIGIN}/api/journal/${today}`)).json();
  await page.request.put(`${ORIGIN}/api/journal/${today}`, { data: { body: start, mood: 4, tags: ['walk'] } });

  const open = async () => {
    await page.goto(`${ORIGIN}/journal/${today}`);
    await page.locator('.journal-sheet .luthor-content-editable').waitFor({ timeout: 30_000 });
    await page.waitForTimeout(1500);
  };
  await open();
  check((await day()).body === start, 'journal: opening a day rewrote it');
  check(await page.locator('.photo-strip__item').count() === 3, "journal: the photo strip did not list the day's three pictures");
  // A chosen mood folds into one chip that names it.
  check(await page.getByRole('button', { name: 'How the day felt: Good. Change' }).count() === 1, "journal: the day's mood is not shown as chosen");
  check(await page.getByRole('radio').count() === 0, 'journal: the five moods stayed open after one was chosen');
  check(await page.locator('.journal-aside').count() === 0, 'journal: the notes panel is open before it was asked for');
  check(await page.locator('.journal-page__calendar, input[type="date"]').count() === 0, 'journal: the old calendar button or date input is back');

  // A day has no drag handle beside its blocks (notes keep theirs off too: it is not offered anywhere now).
  console.log('· journal: no drag handle');
  await page.locator('.journal-sheet .luthor-content-editable > p').first().hover();
  await page.waitForTimeout(400);
  check(await page.locator('.luthor-draggable-handle, .luthor-editor-visual-gutter').count() === 0, 'journal: a drag handle or its gutter is back');

  // `/` offers the day's own commands; a mood sets the day's mood and leaves no text behind.
  console.log('· journal: slash commands');
  // Below the last block, the way a person continues a day (a click in the middle would select a picture).
  const caretToEnd = async () => {
    const editable = page.locator('.journal-sheet .luthor-content-editable');
    await editable.evaluate((el) => el.lastElementChild?.scrollIntoView({ block: 'center' }));
    const box = await editable.boundingBox();
    await page.mouse.click(box.x + 40, box.y + box.height - 3);
    await page.keyboard.press('Control+End');
  };
  await caretToEnd();
  await page.keyboard.press('Enter');
  await page.keyboard.type('/great');
  await page.locator('.luthor-slash-menu-item-title', { hasText: 'Mood: Great' }).waitFor({ timeout: 5000 });
  check(await page.locator('.luthor-slash-menu-group-title', { hasText: 'Journal' }).count() > 0, 'journal: the slash menu has no Journal group');
  await page.keyboard.press('Enter');
  await page.waitForTimeout(1500);
  const moodSet = await day();
  check(moodSet.mood === 5, `journal: "/great" did not set the mood (${moodSet.mood})`);
  check(!/\/mood/.test(moodSet.body), 'journal: the slash command left its text in the day');

  await page.keyboard.type('/date');
  await page.locator('.luthor-slash-menu-item-title', { hasText: 'date' }).first().waitFor({ timeout: 5000 });
  await page.keyboard.press('Enter');
  const withDate = await waitForBodyOf(page, `/api/journal/${today}`, (b) => /\b20\d\d\b/.test(b));
  check(!!withDate, `journal: "/date" wrote nothing (${JSON.stringify((await day()).body.slice(-120))})`);

  // Reload: the same day, the same mood, no placeholder text.
  await open();
  const reloaded = await day();
  check(reloaded.mood === 5 && reloaded.body === withDate, 'journal: a reload changed the day');
  check(!/Unsupported/.test(reloaded.body), 'journal: the day holds an [Unsupported …] placeholder');
  check(await page.locator('.luthor-media').count() === 3, 'journal: the pictures did not come back after a reload');

  // The writing fills the page: an empty stretch under the text is still the editor.
  console.log('· journal: fills the page');
  const fill = await page.evaluate(() => {
    const ce = document.querySelector('.journal-sheet .luthor-content-editable').getBoundingClientRect();
    const sheet = document.querySelector('.journal-sheet').getBoundingClientRect();
    return { ceBottom: ce.bottom, sheetBottom: sheet.bottom, vh: innerHeight };
  });
  check(fill.ceBottom > fill.vh * 0.5, `journal: the writing area stops at ${Math.round(fill.ceBottom)}px of a ${fill.vh}px window`);

  // Focus mode: the sheet covers the browser, the date stays, Esc leaves.
  console.log('· journal: focus mode');
  await page.getByRole('button', { name: 'Focus', exact: true }).click();
  await page.waitForTimeout(500);
  const covered = await page.evaluate(() => {
    const r = document.querySelector('.journal-sheet').getBoundingClientRect();
    return { l: r.left, t: r.top, w: r.width, h: r.height, vw: innerWidth, vh: innerHeight, bar: getComputedStyle(document.querySelector('.journal-page__bar')).visibility };
  });
  check(covered.l === 0 && covered.t === 0 && covered.w === covered.vw && covered.h === covered.vh, `journal: focus mode does not cover the browser (${JSON.stringify(covered)})`);
  check(covered.bar === 'hidden', 'journal: the day bar stayed visible in focus mode');
  check(await page.getByRole('heading', { level: 1 }).count() === 1, 'journal: the date is missing in focus mode');
  const sheet = page.locator('.journal-sheet--focus');
  check(await sheet.getByRole('button', { name: 'Format', exact: true }).count() === 1, 'journal: Format is missing in focus mode');
  check(await sheet.getByRole('button', { name: 'Exit focus' }).count() === 1, 'journal: Exit focus is missing in focus mode');
  check(await sheet.locator('.mood-chip, .mood-picker').count() > 0, 'journal: how the day felt is missing in focus mode');
  for (const gone of ['History', 'Trash', 'Lock']) {
    check(await sheet.getByRole('button', { name: gone, exact: true }).count() === 0, `journal: ${gone} showed in focus mode`);
  }
  const format = sheet.getByRole('button', { name: 'Format', exact: true });
  const toolbar = sheet.locator('.luthor-toolbar');
  const wasOpen = (await format.getAttribute('aria-pressed')) === 'true';
  check((await toolbar.count() > 0) === wasOpen, `journal: Format says ${wasOpen ? 'open' : 'closed'} but the focus mode toolbar disagrees`);
  await format.click();
  if (wasOpen) await toolbar.first().waitFor({ state: 'detached', timeout: 5000 });
  else await toolbar.first().waitFor({ timeout: 5000 });
  await format.click();
  if (wasOpen) await toolbar.first().waitFor({ timeout: 5000 });
  else await toolbar.first().waitFor({ state: 'detached', timeout: 5000 });
  if (!wasOpen) { await format.click(); await toolbar.first().waitFor({ timeout: 5000 }); }
  check(await sheet.locator('.luthor-toolbar button').count() > 5, 'journal: the focus mode toolbar has no buttons');
  const footBox = await sheet.locator('.journal-sheet__foot').boundingBox();
  const vh = await page.evaluate(() => innerHeight);
  check(footBox && footBox.y >= 0 && footBox.y + footBox.height <= vh + 1, `journal: the footer is off screen in focus mode (${JSON.stringify(footBox)})`);
  await format.click();
  await toolbar.first().waitFor({ state: 'detached', timeout: 5000 });
  await page.keyboard.press('Escape');
  await page.waitForTimeout(300);
  check(await page.locator('.journal-sheet--focus').count() === 0, 'journal: Esc did not leave focus mode');

  // A voice note is offered (the headless browser has no microphone: it says so, and nothing is added).
  console.log('· journal: voice note');
  await caretToEnd();
  await page.keyboard.press('Enter');
  await page.keyboard.type('/voice');
  await page.locator('.luthor-slash-menu-item-title', { hasText: 'Voice note' }).waitFor({ timeout: 5000 });
  await page.keyboard.press('Enter');
  await page.locator('.voice-recorder').waitFor({ timeout: 5000 });
  const voiceText = await page.locator('.voice-recorder').innerText();
  check(/microphone|record/i.test(voiceText), `journal: the voice note bar said nothing useful (${JSON.stringify(voiceText)})`);
  await page.locator('.voice-recorder').getByRole('button', { name: /cancel|close/i }).click();

  // Lock: the page becomes a card, the server withholds the words. (Needs a vault PIN, like any lock.)
  console.log('· journal: lock');
  await page.request.post(`${ORIGIN}/api/auth/vault/pin`, { data: { pin: '480913', password: 'Tr0ub4dor&3-papyra-e2e!' } });
  await page.reload();
  await page.locator('.journal-sheet .luthor-content-editable').waitFor({ timeout: 30_000 });
  await page.getByRole('button', { name: /^Lock$/ }).click();
  await page.locator('.secure-gate').waitFor({ timeout: 8000 });
  const locked = await day();
  check(locked.locked === true && locked.body === '', 'journal: a locked day still sent its words');
  check(await page.locator('.luthor-content-editable').count() === 0, 'journal: the editor stayed on screen over a locked day');
  const listed = JSON.stringify(await (await page.request.get(`${ORIGIN}/api/journal?from=${today}&to=${today}`)).json());
  check(!listed.includes('Walked by the river'), "journal: a locked day's words reached the calendar list");
}

async function waitForBodyOf(page, path, test, timeout = 15_000) {
  const deadline = Date.now() + timeout;
  for (;;) {
    const b = (await (await page.request.get(`${ORIGIN}${path}`)).json()).body ?? '';
    if (test(b)) return b;
    if (Date.now() > deadline) return null;
    await page.waitForTimeout(300);
  }
}

// A link card is an embed like any other: selected by a click (not followed),
// aligned, captioned, resized, moved and removed from its bar; every embed shows
// an "open" link to its page on hover; and any block of media moves by dragging.
const CARD_NOTE = 'e2e-cards';
async function checkCardsAndDrag(page) {
  console.log('· cards: setup');
  const CARD = 'https://example.com/post';
  const bodyOf = () => noteBody(page, CARD_NOTE);
  // Uploads too: a document card and a picture (Papyra's own attachments).
  const upload = async (name, mimeType, buffer) => (await (await page.request.post(`${ORIGIN}/api/media/upload?noteId=${CARD_NOTE}`, {
    multipart: { file: { name, mimeType, buffer } },
  })).json()).filename;
  const docName = await upload('plan.pdf', 'application/pdf', PDF);
  const pngName = await upload('dot.png', 'image/png', PNG);
  await page.request.put(`${ORIGIN}/api/notes/${CARD_NOTE}`, {
    data: {
      title: 'Cards and drag', tags: [], color: null, pinned: false, archived: false, kind: 'note',
      body: [
        'Top line',
        '',
        `![[card:${CARD}|Example post]]`,
        '',
        'Middle line',
        '',
        '![[iframe:https://example.com/]]',
        '',
        'Bottom line',
        '',
        `![[${docName}]]`,
        '',
        `![[${pngName}|200]]`,
        '',
        `![](${ORIGIN}/${LINK_IMAGE})`,
        '',
        'Last line',
      ].join('\n'),
    },
  });
  // Tall enough that every block is on screen at once: a drop point off
  // screen would be reached only by the drag's autoscroll.
  const viewport = page.viewportSize();
  await page.setViewportSize({ width: 1280, height: 1800 });
  await openNote(page, CARD_NOTE);
  await page.waitForTimeout(1500);
  const root = page.locator('.luthor-content-editable');
  const para = (text) => root.locator('p', { hasText: text }).first();
  const order = () => page.evaluate(() => [...document.querySelector('.luthor-content-editable').children].map((el) => {
    if (el.querySelector('.luthor-saved-card')) return 'card';
    if (el.querySelector('iframe')) return 'map';
    if (el.querySelector('figure.lexical-image')) return 'picture';
    if (el.querySelector('.file-card')) return 'doc';
    if (el.querySelector('.luthor-media--image')) return 'upload';
    return el.textContent.trim();
  }).filter(Boolean));
  const popups = [];
  page.context().on('page', (p) => { popups.push(p); });

  // Hovering an embed — the whole card, the whole map — shows a preview of
  // its page after a pause; the preview is the way to open it. No "Visit"
  // button, no URL tooltip, and one arrow pointer over every kind of media.
  const card = page.locator('.luthor-saved-card-figure');
  const preview = page.locator('.link-hover a.link-card');
  await card.scrollIntoViewIfNeeded();
  check(await page.locator('.luthor-embed-open').count() === 0, 'cards: the old "Visit" button is still there');
  check(await page.locator('[title^="http"]').count() === 0, 'cards: something in the note shows a URL tooltip');
  await card.locator('.luthor-saved-card').hover();
  await preview.waitFor({ timeout: 3000 }).catch(() => {});
  check(await preview.getAttribute('href').catch(() => null) === CARD, 'cards: hovering the card does not preview its page');
  const map = page.locator('.luthor-media-embed-shell:has(iframe)');
  await para('Middle line').hover();
  await page.waitForTimeout(400);
  await map.hover();
  await page.waitForFunction(() => document.querySelector('.link-hover a.link-card')?.getAttribute('href') === 'https://example.com/', null, { timeout: 3000 }).catch(() => {});
  check(await preview.getAttribute('href').catch(() => null) === 'https://example.com/', 'cards: hovering the map does not preview its page');
  const cursors = await page.evaluate(() => [
    '.luthor-saved-card', '.luthor-media-embed-shell:has(iframe)', 'figure.lexical-image .luthor-media-embed-shell',
  ].map((sel) => getComputedStyle(document.querySelector(sel)).cursor));
  check(cursors.every((c) => c === 'default'), `cards: media show mixed pointers (${cursors.join(', ')})`);
  await para('Middle line').hover();
  await page.waitForTimeout(400);

  console.log('· cards: select + toolbar');
  const cardBox = await card.locator('.luthor-saved-card').boundingBox();
  await page.mouse.click(cardBox.x + cardBox.width / 2, cardBox.y + cardBox.height / 2);
  const bar = page.locator('.luthor-floating-toolbar');
  await bar.waitFor({ timeout: 3000 });
  await page.waitForTimeout(400);
  check(popups.length === 0, 'cards: a click on the card in an editable note opened the page');
  check(await card.evaluate((el) => el.classList.contains('is-selected')), 'cards: a click does not select the card');
  await page.waitForTimeout(700);
  check(await page.locator('.link-hover').count() === 0, 'cards: a selected card still shows the hover preview over its toolbar');
  for (const title of ['Align Left', 'Align Center', 'Align Right', 'Move Up', 'Move Down', 'Remove']) {
    check(await bar.getByTitle(title).count() === 1, `cards: the card's bar has no ${title}`);
  }
  await bar.getByTitle('Align Right').click();
  await bar.getByLabel('Card caption').fill('Worth a read');
  await bar.getByLabel('Card caption').press('Enter');
  const aligned = await waitForBody(page, CARD_NOTE, (b) => /\|Example post\|\d+\]\] <!-- align:right --> <!-- caption:Worth a read -->/.test(b));
  check(aligned, `cards: align + caption did not save:\n${(await bodyOf()).slice(0, 300)}`);
  check(await card.locator('figcaption').textContent() === 'Worth a read', 'cards: the caption does not show under the card');
  const geo = await page.evaluate(() => {
    const fig = document.querySelector('.luthor-saved-card-figure').getBoundingClientRect();
    const col = document.querySelector('.luthor-content-editable').getBoundingClientRect();
    return { right: Math.round(col.right - fig.right), left: Math.round(fig.left - col.left), width: Math.round(fig.width), col: Math.round(col.width) };
  });
  check(geo.width < geo.col - 20 && geo.right < geo.left, `cards: a right-aligned card is not narrowed to the right (${JSON.stringify(geo)})`);

  console.log('· cards: resize');
  const handle = card.locator('.luthor-media-embed-resize-handle-width');
  const hb = await handle.boundingBox();
  check(!!hb, 'cards: the selected card has no resize handle');
  if (hb) {
    const before = (await card.boundingBox()).width;
    await page.mouse.move(hb.x + hb.width / 2, hb.y + hb.height / 2);
    await page.mouse.down();
    // Right-aligned: its left edge stays, so pull the right one in.
    await page.mouse.move(hb.x + hb.width / 2 - 60, hb.y + hb.height / 2, { steps: 6 });
    await page.mouse.up();
    await page.waitForTimeout(300);
    const after = (await card.boundingBox()).width;
    check(Math.abs(after - before) > 40, `cards: dragging the edge did not resize the card (${before} → ${after})`);
    const resized = await waitForBody(page, CARD_NOTE, (b) => {
      const m = /\|Example post\|(\d+)\]\]/.exec(b);
      return m && Math.abs(Number(m[1]) - after) <= 2;
    });
    check(resized, `cards: the new width was not saved (${Math.round(after)} px):\n${(await bodyOf()).slice(0, 200)}`);
  }

  console.log('· cards: move from the bar');
  await bar.getByTitle('Move Down').click();
  await page.waitForTimeout(300);
  check(JSON.stringify((await order()).slice(0, 3)) === JSON.stringify(['Top line', 'Middle line', 'card']),
    `cards: Move Down did not move the card (${JSON.stringify(await order())})`);
  await bar.getByTitle('Move Up').click();
  await page.waitForTimeout(300);

  // Drag the block by its body and drop it next to another.
  // From the top of the note, so the drop point isn't at the scroll area's
  // edge (where a drag scrolls the note — by design — and keeps going).
  const toTop = () => page.evaluate(() => {
    let el = document.querySelector('.luthor-content-editable');
    while (el && !/(auto|scroll)/.test(getComputedStyle(el).overflowY)) el = el.parentElement;
    if (el) el.scrollTop = 0;
    window.scrollTo(0, 0);
  });
  const dragTo = async (from, toLocator, where = 'above', { escape = false } = {}) => {
    await toTop();
    await page.waitForTimeout(100);
    const a = await from.boundingBox();
    const t = await toLocator.boundingBox();
    const ty = where === 'above' ? t.y + 2 : t.y + t.height - 2;
    const sx = a.x + a.width / 2;
    const sy = a.y + Math.min(a.height / 2, 40);
    await page.mouse.move(sx, sy);
    await page.mouse.down();
    await page.mouse.move(sx, sy + 12, { steps: 3 });
    await page.mouse.move(sx, ty, { steps: 12 });
    const line = await page.evaluate(() => {
      const el = document.querySelector('.luthor-block-drop-indicator');
      return el ? { shown: getComputedStyle(el).display !== 'none', top: el.getBoundingClientRect().top } : null;
    });
    if (escape) await page.keyboard.press('Escape');
    await page.mouse.up();
    await page.waitForTimeout(400);
    return line;
  };

  console.log('· drag: card');
  // Back in the text (Escape from the caption field would close the note).
  await para('Top line').click();
  const line = await dragTo(card.locator('.luthor-saved-card'), para('Top line'), 'above');
  check(line?.shown, 'drag: no drop line while dragging the card');
  check((await order())[0] === 'card', `drag: the card did not land above "Top line" (${JSON.stringify(await order())})`);
  check(popups.length === 0, 'drag: releasing a dragged card opened its page');
  check(await card.evaluate((el) => el.classList.contains('is-selected')), 'drag: the moved card is not selected');
  check(await page.evaluate(() => !document.querySelector('.luthor-block-drop-indicator')), 'drag: the drop line stayed after the drop');
  const draggedSaved = await waitForBody(page, CARD_NOTE, (b) => b.trimStart().startsWith('![[card:'));
  check(draggedSaved, `drag: the new order was not saved:\n${(await bodyOf()).slice(0, 200)}`);

  console.log('· drag: undo');
  await page.keyboard.press('Control+z');
  await page.waitForTimeout(400);
  check((await order())[0] === 'Top line', `drag: one undo did not put the card back (${JSON.stringify(await order())})`);
  await page.keyboard.press('Control+y');
  await page.waitForTimeout(400);
  check((await order())[0] === 'card', `drag: redo did not move it again (${JSON.stringify(await order())})`);

  console.log('· drag: escape cancels');
  const before = JSON.stringify(await order());
  await dragTo(card.locator('.luthor-saved-card'), para('Last line'), 'below', { escape: true });
  check(JSON.stringify(await order()) === before, `drag: Escape did not cancel the move (${JSON.stringify(await order())})`);

  console.log('· drag: map + picture');
  await dragTo(map, para('Last line'), 'below');
  const afterMap = await order();
  check(afterMap[afterMap.length - 1] === 'map', `drag: the map did not move to the end (${JSON.stringify(afterMap)})`);
  const picture = root.locator('figure.lexical-image .luthor-media-embed-shell');
  await dragTo(picture, para('Middle line'), 'above');
  const afterPicture = await order();
  check(afterPicture.indexOf('picture') === afterPicture.indexOf('Middle line') - 1,
    `drag: the picture did not land above "Middle line" (${JSON.stringify(afterPicture)})`);

  console.log('· drag: by the grip');
  await toTop();
  await map.hover();
  const grip = map.locator('.luthor-block-drag-grip');
  await page.waitForTimeout(250);
  check(await grip.evaluate((el) => getComputedStyle(el).opacity === '1'), 'drag: the map shows no grip on hover');
  await dragTo(grip, para('Top line'), 'below');
  const afterGrip = await order();
  check(afterGrip.indexOf('map') === afterGrip.indexOf('Top line') + 1, `drag: the grip did not move the map (${JSON.stringify(afterGrip)})`);

  console.log('· drag: attachments');
  await dragTo(root.locator('.file-card').first(), para('Top line'), 'above');
  const afterDoc = await order();
  check(afterDoc.indexOf('doc') === afterDoc.indexOf('Top line') - 1, `drag: the document card did not land above "Top line" (${JSON.stringify(afterDoc)})`);
  check(popups.length === 0, 'drag: releasing a dragged document opened it');
  await dragTo(root.locator('.luthor-media--image .luthor-media__frame').first(), para('Middle line'), 'below');
  const afterUpload = await order();
  check(afterUpload.indexOf('upload') === afterUpload.indexOf('Middle line') + 1,
    `drag: the uploaded picture did not land below "Middle line" (${JSON.stringify(afterUpload)})`);
  const savedOrder = await waitForBody(page, CARD_NOTE, (b) => b.indexOf(docName) < b.indexOf('Top line')
    && b.indexOf(pngName) > b.indexOf('Middle line') && b.indexOf(pngName) < b.indexOf('Bottom line'));
  check(savedOrder, `drag: the attachments' new places were not saved:
${(await bodyOf()).slice(0, 400)}`);

  console.log('· cards: reopen');
  await settle(page);
  const saved = await bodyOf();
  await page.reload();
  await root.waitFor();
  await page.waitForTimeout(2000);
  check(JSON.stringify(await order()) === JSON.stringify(afterUpload), `cards: the order changed on reopen (${JSON.stringify(await order())})`);
  check(await bodyOf() === saved, 'cards: reopening rewrote the body');
  check(await page.locator('.luthor-saved-card-figure figcaption').textContent() === 'Worth a read', 'cards: the caption was lost on reopen');

  console.log('· cards: preview opens the page + remove');
  await card.scrollIntoViewIfNeeded();
  await para('Top line').hover();
  await page.waitForTimeout(400);
  await card.locator('.luthor-saved-card').hover();
  await preview.waitFor({ timeout: 3000 }).catch(() => {});
  const popup = page.waitForEvent('popup', { timeout: 5000 }).catch(() => null);
  const already = popups.length;
  await preview.click().catch(() => {});
  const opened = await popup;
  await page.waitForTimeout(500);
  check(!!opened && popups.length - already === 1, `cards: clicking the preview opened ${popups.length - already} tab(s), not one`);
  check(!(await card.evaluate((el) => el.classList.contains('is-selected'))), 'cards: clicking the preview also selected the card');
  for (const p of popups.splice(already)) await p.close().catch(() => {});
  const cb = await card.locator('.luthor-saved-card').boundingBox();
  await page.mouse.click(cb.x + cb.width / 2, cb.y + cb.height / 2);
  await bar.waitFor({ timeout: 3000 });
  await bar.getByTitle('Remove').click();
  const removed = await waitForBody(page, CARD_NOTE, (b) => !b.includes('![[card:'));
  check(removed, 'cards: Remove did not delete the card');
  await page.setViewportSize(viewport);
}

async function settle(page) {
  await page.waitForTimeout(1500);
  await page.getByText('Saved to local disk').waitFor({ timeout: 15_000 }).catch(() => {});
  await page.waitForTimeout(500);
}

let browser;
let page;
// E2E_SHOTS=<dir>: on a failure, keep a screenshot and the note body there.
const SHOTS = process.env.E2E_SHOTS;
const ONLY = process.env.E2E_ONLY;
try {
  await waitFor(`http://localhost:${API_PORT}/health`, api, 'API');
  await waitFor(`${ORIGIN}/`, web, 'Vite');

  browser = await chromium.launch();
  const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
  await context.addInitScript(() => localStorage.setItem('papyra-editor-toolbar', 'always'));
  page = await context.newPage();
  page.on('dialog', (d) => { failures.push(`unexpected native dialog: ${d.type()} "${d.message()}"`); void d.dismiss(); });

  // First user + an empty note to work in.
  // The first admin needs an authenticator: enrol a throwaway one.
  const totpSecret = base32(randomBytes(20));
  const setup = await page.request.post(`${ORIGIN}/api/auth/setup`, {
    data: { username: 'e2e', name: 'E2E', password: 'Tr0ub4dor&3-papyra-e2e!', totpSecret, totpCode: totp(totpSecret) },
  });
  if (!setup.ok()) throw new Error(`setup failed: ${setup.status()} ${await setup.text()}`);
  const put = await page.request.put(`${ORIGIN}/api/notes/${NOTE}`, {
    data: { title: 'Insert paths', tags: [], color: null, pinned: false, archived: false, kind: 'note', body: 'Start.' },
  });
  if (!put.ok()) throw new Error(`creating the note failed: ${put.status()} ${await put.text()}`);

  const body = async () => {
    const list = await (await page.request.get(`${ORIGIN}/api/notes`)).json();
    return (list.find?.((n) => n.id === NOTE) ?? {}).body ?? '';
  };
  // Autosave is debounced: poll the body on disk until it shows what we expect.
  const bodyHas = async (test, timeout = 15_000) => {
    const deadline = Date.now() + timeout;
    for (;;) {
      const b = await body();
      if (test(b)) return true;
      if (Date.now() > deadline) return false;
      await page.waitForTimeout(400);
    }
  };
  const settle = async () => {
    // Autosave debounces; wait for the status to read saved and the body to stop changing.
    await page.waitForTimeout(1500);
    await page.getByText('Saved to local disk').waitFor({ timeout: 15_000 }).catch(() => {});
    await page.waitForTimeout(500);
  };
  // Below the last block, the way a person continues a note. (Clicking the
  // middle of the body would land on — and select — a picture or embed.)
  const caretToEnd = async () => {
    const editable = page.locator('.luthor-content-editable');
    await editable.evaluate((el) => el.lastElementChild?.scrollIntoView({ block: 'center' }));
    const box = await editable.boundingBox();
    await page.mouse.click(box.x + 40, box.y + box.height - 3);
    await page.keyboard.press('Control+End');
    await page.keyboard.press('Enter');
  };
  const insertMenu = async (label) => {
    await page.getByRole('button', { name: 'Insert', exact: true }).click();
    await page.getByRole('button', { name: label }).click();
  };
  const chooseFile = async (label, name, mimeType, buffer) => {
    const chooser = page.waitForEvent('filechooser');
    await insertMenu(label);
    await (await chooser).setFiles({ name, mimeType, buffer });
  };
  const dropFile = async (name, type, base64, kind) => {
    await page.evaluate(({ name, type, base64, kind }) => {
      const bytes = Uint8Array.from(atob(base64), (c) => c.charCodeAt(0));
      const dt = new DataTransfer();
      dt.items.add(new File([bytes], name, { type }));
      const target = document.querySelector('.luthor-content-editable');
      if (kind === 'drop') {
        // Released just under the last block: lands at the end.
        const r = target.getBoundingClientRect();
        const at = { clientX: r.left + 40, clientY: r.bottom - 3 };
        for (const t of ['dragenter', 'dragover', 'drop']) {
          target.dispatchEvent(new DragEvent(t, { dataTransfer: dt, bubbles: true, cancelable: true, ...at }));
        }
      } else {
        target.dispatchEvent(new ClipboardEvent('paste', { clipboardData: dt, bubbles: true, cancelable: true }));
      }
    }, { name, type, base64: base64.toString('base64'), kind });
  };

  await page.goto(`${ORIGIN}/note/${NOTE}`);
  await page.locator('.luthor-toolbar').waitFor({ timeout: 30_000 });

  // E2E_ONLY=cards (or journal): just the link-card / drag section (a quick loop while working on it).
  if (!ONLY) {

  // 1. Toolbar → Insert → Upload image (PNG) → ![[…png]]
  console.log('· step 1');
  await caretToEnd();
  await chooseFile('Upload image or GIF', 'photo.png', 'image/png', PNG);
  await settle();
  check(await bodyHas((b) => /!\[\[photo-[^\]]+\.png\]\]/.test(b)), 'upload image: body has no ![[photo-….png]]');

  // 2. Same menu, a GIF
  console.log('· step 2');
  await caretToEnd();
  await chooseFile('Upload image or GIF', 'dance.gif', 'image/gif', GIF);
  await settle();
  check(await bodyHas((b) => /!\[\[dance-[^\]]+\.gif\]\]/.test(b)), 'upload GIF: body has no ![[dance-….gif]]');

  // 3. Attach a non-image file
  console.log('· step 3');
  await caretToEnd();
  await chooseFile('Attach a file', 'report.pdf', 'application/pdf', PDF);
  await settle();
  check(await bodyHas((b) => /!\[\[report-[^\]]+\.pdf\]\]/.test(b)), 'attach file: body has no ![[report-….pdf]]');

  // 4. Drag and drop an image onto the body
  console.log('· step 4');
  await caretToEnd();
  await dropFile('dropped.png', 'image/png', PNG, 'drop');
  await settle();
  check(await bodyHas((b) => /!\[\[dropped-[^\]]+\.png\]\]/.test(b)), 'drag & drop: body has no ![[dropped-….png]]');

  // 5. Paste an image
  console.log('· step 5');
  await caretToEnd();
  await dropFile('pasted.png', 'image/png', PNG, 'paste');
  await settle();
  check(await bodyHas((b) => /!\[\[pasted-[^\]]+\.png\]\]/.test(b)), 'paste: body has no ![[pasted-….png]]');

  // 6. Image from a link (themed dialog, with alt text)
  console.log('· step 6');
  await caretToEnd();
  await insertMenu('Image from a link');
  await page.getByLabel('Image or GIF link').fill(`${ORIGIN}/${LINK_IMAGE}`);
  await page.getByLabel('Description (alt text)').fill('Papyra mark');
  await page.locator('.luthor-dialog').getByRole('button', { name: 'Insert', exact: true }).click();
  await settle();
  check(await bodyHas((b) => b.includes(`![Papyra mark](${ORIGIN}/${LINK_IMAGE})`)), 'image link: body has no ![Papyra mark](…)');

  // 7. YouTube embed
  console.log('· step 7');
  await caretToEnd();
  await insertMenu('YouTube video');
  await page.getByLabel('Video link').fill('https://www.youtube.com/watch?v=dQw4w9WgXcQ');
  await page.locator('.luthor-dialog').getByRole('button', { name: 'Embed', exact: true }).click();
  await settle();
  check(await bodyHas((b) => /!\[\[youtube:[^\]]*dQw4w9WgXcQ[^\]]*\]\]/.test(b)), 'youtube: body has no ![[youtube:…]]');

  // 8. Web page embed
  console.log('· step 8');
  await caretToEnd();
  await insertMenu('Embed a link');
  await page.getByLabel(/Paste any link/).fill('https://example.com/');
  await page.locator('.luthor-dialog').getByRole('button', { name: 'Embed', exact: true }).click();
  await settle();
  check(await bodyHas((b) => /!\[\[iframe:https:\/\/example\.com\/?[^\]]*\]\]/.test(b)), 'web page: body has no ![[iframe:https://example.com…]]');

  // 9. Toolbar link → themed dialog (address + text) → [text](url)
  console.log('· step 9');
  await caretToEnd();
  await page.getByRole('button', { name: /Insert Link/ }).click();
  await page.getByLabel('Link address').fill('https://example.org/');
  await page.getByLabel(/Text to show/).fill('Example');
  await page.locator('.luthor-dialog').getByRole('button', { name: 'Link', exact: true }).click();
  await settle();
  check(await bodyHas((b) => b.includes('[Example](https://example.org/)')), `toolbar link: body has no [Example](https://example.org/) — ends ${JSON.stringify((await body()).slice(-160))}`);

  // 10. The /image slash command asks in the same themed dialog (no window.prompt)
  console.log('· step 10');
  await caretToEnd();
  await page.keyboard.type('/image');
  await page.waitForTimeout(400);
  await page.keyboard.press('Enter');
  await page.getByLabel('Image link').fill(`${ORIGIN}/${LINK_IMAGE}`);
  await page.getByLabel('Description (alt text)').fill('Slash image');
  await page.locator('.luthor-dialog').getByRole('button', { name: 'Insert', exact: true }).click();
  await settle();
  check(await bodyHas((b) => b.includes(`![Slash image](${ORIGIN}/${LINK_IMAGE})`)), 'slash /image: body has no ![Slash image](…)');

  // ── Round trip: reload, the same visuals, and nothing rewritten ────────────
  const before = await body();
  await page.reload();
  await page.locator('.luthor-content-editable').waitFor();
  await page.waitForTimeout(2500);
  const after = await body();
  check(after === before, 'reopening the note rewrote its body (markdown round trip is not stable)');

  const rendered = await page.evaluate(async () => {
    const root = document.querySelector('.luthor-content-editable');
    const imgs = [...root.querySelectorAll('img')];
    await Promise.all(imgs.map((img) => (img.complete ? null : new Promise((r) => { img.onload = img.onerror = r; }))));
    return {
      images: imgs.map((img) => ({ src: img.getAttribute('src'), ok: img.naturalWidth > 0 })),
      iframes: [...root.querySelectorAll('iframe')].map((f) => f.getAttribute('src')),
      links: [...root.querySelectorAll('a')].map((a) => a.getAttribute('href')),
      blob: root.innerHTML.includes('blob:'),
    };
  });
  const loaded = rendered.images.filter((i) => i.ok).length;
  check(loaded >= 6, `after reload only ${loaded} images rendered (expected ≥6: png, gif, dropped, pasted, link, slash) — ${JSON.stringify(rendered.images)}`);
  check(rendered.iframes.some((s) => s?.includes('youtube')), 'after reload the YouTube embed is not rendered');
  check(rendered.iframes.some((s) => s?.includes('example.com')), 'after reload the web page embed is not rendered');
  check(!rendered.blob, 'a blob: URL leaked into the note');
  check(!before.includes('blob:'), 'a blob: URL was written to disk');

  // Every uploaded file is served back.
  for (const m of before.matchAll(/!\[\[([^\]:|]+\.(?:png|gif|pdf))(?:\|[^\]]*)?\]\]/g)) {
    const res = await page.request.get(`${ORIGIN}/api/media/${encodeURIComponent(m[1])}`);
    check(res.ok(), `media ${m[1]} is not served (${res.status()})`);
  }

  // ── Markdown → visual: a body written on disk renders and survives a save ──
  const handWritten = [
    'Hand-written.',
    '',
    `![A link image](${ORIGIN}/${LINK_IMAGE})`,
    '',
    '![[youtube:https://www.youtube.com/embed/dQw4w9WgXcQ]]',
    '',
    '- [ ] a task',
    '- [x] done',
  ].join('\n');
  await page.request.put(`${ORIGIN}/api/notes/${NOTE}`, {
    data: { title: 'Insert paths', tags: [], color: null, pinned: false, archived: false, kind: 'note', body: handWritten },
  });
  await page.reload();
  await page.locator('.luthor-content-editable').waitFor();
  await page.waitForTimeout(2500);
  const handRendered = await page.evaluate(() => {
    const root = document.querySelector('.luthor-content-editable');
    return { img: !!root.querySelector('img[alt="A link image"]'), yt: !!root.querySelector('iframe[src*="youtube"]'), checks: root.querySelectorAll('li[role="checkbox"], li[aria-checked]').length };
  });
  check(handRendered.img, 'hand-written ![alt](url) did not render as an image');
  check(handRendered.yt, 'hand-written ![[youtube:…]] did not render as an embed');
  const reopened = await body();
  check(reopened === handWritten, `opening a hand-written body rewrote it:
--- on disk before
${handWritten}
--- after
${reopened}`);

  console.log(JSON.stringify({ images: rendered.images.length, iframes: rendered.iframes.length }, null, 0));

  // ── Alignment: every embed keeps it across a reopen; old exports heal ──────
  // A right-aligned map came back centred, and a GIF aligned in an older build
  // (written as GitHub's `<p align>` wrapper) reopened with
  // "LUTHORALIGNSTART:center" showing as a link in the note.
  console.log('· alignment');
  const filler = Array.from({ length: 30 }, (_, i) => `Line ${i + 1}`).join('\n\n');
  const aligned = [
    `<p align="center">\n![](${ORIGIN}/${LINK_IMAGE})\n</p>`,
    '',
    '[[LUTHORALIGNSTART:right]]',
    '',
    `![leaked](${ORIGIN}/${LINK_IMAGE})`,
    '',
    '[[LUTHORALIGNEND]]',
    '',
    filler,
    '',
    '![[iframe:https://example.com/]] <!-- align:right -->',
  ].join('\n');
  await page.request.put(`${ORIGIN}/api/notes/${NOTE}`, {
    data: { title: 'Insert paths', tags: [], color: null, pinned: false, archived: false, kind: 'note', body: aligned },
  });
  await page.reload();
  await page.locator('.luthor-content-editable').waitFor();
  await page.waitForTimeout(2000);
  const alignView = await page.evaluate(() => {
    const root = document.querySelector('.luthor-content-editable');
    const frame = root.querySelector('iframe[src*="example.com"]');
    const shell = frame?.closest('.luthor-media-embed-shell');
    const r = shell?.getBoundingClientRect();
    const col = root.getBoundingClientRect();
    return {
      leaked: /LUTHOR/i.test(root.textContent ?? ''),
      images: [...root.querySelectorAll('figure.lexical-image')].map((f) => [...f.classList].find((c) => c.startsWith('align-'))),
      mapRightGap: r ? Math.round(col.right - r.right) : null,
      mapLeftGap: r ? Math.round(r.left - col.left) : null,
    };
  });
  check(!alignView.leaked, 'alignment: internal LUTHORALIGN marker text shows in the note');
  check(JSON.stringify(alignView.images) === JSON.stringify(['align-center', 'align-right']),
    `alignment: old <p align>/marker pictures did not read back aligned (${JSON.stringify(alignView.images)})`);
  check(alignView.mapRightGap !== null && alignView.mapRightGap < alignView.mapLeftGap,
    `alignment: the right-aligned map did not open on the right (${JSON.stringify(alignView)})`);

  // The map's toolbar, at the very foot of a scrolling note, stays where it
  // can be seen (it used to open under the note's fold).
  const mapShell = page.locator('.luthor-media-embed-shell:has(iframe[src*="example.com"])');
  await mapShell.scrollIntoViewIfNeeded();
  await page.evaluate(() => {
    const shell = document.querySelector('.luthor-media-embed-shell:has(iframe[src*="example.com"])');
    let scroller = shell?.parentElement;
    while (scroller && !/(auto|scroll)/.test(getComputedStyle(scroller).overflowY)) scroller = scroller.parentElement;
    if (scroller && shell) scroller.scrollTop += shell.getBoundingClientRect().top - (scroller.getBoundingClientRect().bottom - 140);
  });
  await page.waitForTimeout(300);
  const shellBox = await mapShell.boundingBox();
  await page.mouse.click(shellBox.x + 30, shellBox.y + 20);
  const bar = page.locator('.luthor-floating-toolbar');
  await bar.waitFor({ timeout: 3000 });
  await page.waitForTimeout(300);
  const barFit = await page.evaluate(() => {
    const bar = document.querySelector('.luthor-floating-toolbar').getBoundingClientRect();
    const shell = document.querySelector('.luthor-media-embed-shell:has(iframe[src*="example.com"])');
    let scroller = shell?.parentElement;
    while (scroller && !/(auto|scroll)/.test(getComputedStyle(scroller).overflowY)) scroller = scroller.parentElement;
    const view = scroller ? scroller.getBoundingClientRect() : { top: 0, bottom: innerHeight };
    return { top: bar.top, bottom: bar.bottom, viewTop: view.top, viewBottom: Math.min(view.bottom, innerHeight) };
  });
  check(barFit.top >= barFit.viewTop - 1 && barFit.bottom <= barFit.viewBottom + 1,
    `alignment: the embed toolbar is cut off by the note's edge (${JSON.stringify(barFit)})`);
  // An edit saves the body in today's form: every alignment kept, old markup gone.
  await page.keyboard.press('Escape');
  await caretToEnd();
  await page.keyboard.type(' edited');
  const healedOk = await bodyHas((b) => b.includes('edited')
    && !/LUTHORALIGN|<p align/.test(b)
    && /\) <!-- align:center -->/.test(b)
    && /\) <!-- align:right -->/.test(b)
    && b.includes('example.com/]] <!-- align:right -->'));
  check(healedOk, `alignment: the saved body lost an alignment or kept old markup:
${(await body()).slice(0, 400)}`);

  }

  // ── Link cards and moving media by dragging ─────────────────────────────────
  if (ONLY !== 'journal') await checkCardsAndDrag(page);

  // E2E_ONLY=journal: just the journal section.
  if (ONLY === 'journal') await checkJournal(page);

  if (!ONLY) {
    // ── Attachments: select, resize, upload pipeline (media overhaul S4–S6) ───
    await checkMedia(page);

    // ── The journal: the same editor on a day (journal plan J5–J7) ────────────
    await checkJournal(page);

    // ── Performance budgets on a media-heavy vault (media overhaul S9) ─────────
    await checkPerf(browser);
  }
} catch (err) {
  failures.push(`harness: ${err.message}`);
  if (SHOTS && page) {
    await page.screenshot({ path: join(SHOTS, 'check-editor-failure.png') }).catch(() => {});
    console.error(`screenshot: ${join(SHOTS, 'check-editor-failure.png')}`);
    const list = await (await page.request.get(`${ORIGIN}/api/notes`)).json().catch(() => []);
    writeFileSync(join(SHOTS, 'check-editor-body.md'), (list.find?.((n) => n.id === NOTE) ?? {}).body ?? '');
  }
} finally {
  await browser?.close();
  web.kill();
  api.kill();
  await new Promise((r) => setTimeout(r, 1500));
  try { rmSync(dataDir, { recursive: true, force: true }); } catch { /* the API may still hold a lock on Windows */ }
}

if (failures.length) {
  console.error(`check-editor: ${failures.length} problem(s):\n`);
  for (const f of failures) console.error(`  ✗ ${f}`);
  process.exit(1);
}
if (ONLY) {
  console.log(`check-editor (${ONLY} only) ✓`);
  process.exit(0);
}
console.log('check-editor: every insert path round-trips (upload, GIF, attach, drag & drop, paste, image link, YouTube, embedded link, link, /image, hand-written markdown); the journal (slash commands, mood, photo strip, lock) round-trips; every embed keeps its alignment; link cards align, caption, resize and move; media drags to a new place; attachments select, resize, upload in order, cancel, refuse, keep posters, survive theme switches, documents show as icons and PDFs preview, and cards use thumbnails ✓');
