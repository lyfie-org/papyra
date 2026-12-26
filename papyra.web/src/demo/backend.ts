// A Papyra server, in a browser tab.
//
// papyra.web makes 97 `fetch()` calls spread across 40 files and has no central
// API client, so the demo intercepts at the only seam that covers all of them:
// `globalThis.fetch`. Not one call site is aware this exists. That is the whole
// design — the demo runs the real application, so it can never drift from it,
// and shipping the demo costs the product zero abstraction.
//
// Anything that is not /api/* falls through to the real fetch (JS chunks, fonts,
// images). Anything that genuinely needs a server — imports, exports, backups,
// passkeys — answers with a friendly refusal the app's existing toasts surface.

import type { Note } from '../types/note';
import { setSync } from '../lib/syncStatus';
import { stripBlockAnchors } from '../lib/plainText';
import { parseChecklist } from '../lib/checklist';
import { todayIn } from '../lib/journalDay';
import { getState, loadState, mutate, nextId, recountCategories } from './store';
import { CHAT_FALLBACK, CHAT_SCRIPT, DEMO_USER } from './seed';
import { journalRoutes, journalSearchHits } from './journal';
import { DEMO_AVAILABLE_CHANNELS, channelRoutes, demoChatFor, setDemoChatSwitch } from './channels';

export type Handler = (ctx: {
  match: RegExpMatchArray;
  url: URL;
  request: Request;
  /** Parsed JSON request body, or `{}` when there is none. Cast at the call site. */
  body: () => Promise<unknown>;
}) => Response | Promise<Response>;

export type Route = [method: string, pattern: RegExp, handler: Handler];

const json = (data: unknown, status = 200): Response =>
  new Response(JSON.stringify(data), {
    status,
    headers: { 'Content-Type': 'application/json' },
  });

const noContent = (): Response => new Response(null, { status: 204 });

/** A body as History compares versions: anchors, trailing whitespace and newlines ignored (mirrors SnapshotService.Fingerprint). */
const sameContent = (body: string): string =>
  stripBlockAnchors(body.replace(/\r\n?/g, '\n')).replace(/[ \t]+$/gm, '').replace(/\n+$/, '');

/** For the parts that genuinely cannot exist without a server. */
// Settings → Notifications. The real list comes from the server's catalog; the
// demo carries a representative slice of it so the screen can be tried out.
const demoNotifyOff: Record<string, boolean> = { 'data.backup_succeeded': true, 'todo.overdue': true };
let demoDigestTime = '08:00';
const DEMO_EVENTS = [
  ['security.new_sign_in', 'security', 'New sign-in', 'Someone signed in from a browser or device your account hasn’t seen before.', true],
  ['security.password_changed', 'security', 'Password changed', 'Your password was changed or reset.', true],
  ['security.passkey_added', 'security', 'Passkey added', 'A device was registered to sign in and open your vault with biometrics.', false],
  ['security.vault_pin_changed', 'security', 'Vault PIN set or changed', 'The PIN that opens your locked notes was set, changed or reset.', false],
  ['security.api_key_created', 'security', 'API key created', 'A new key that can read and write your notes from scripts was made.', false],
  ['data.export', 'data', 'Notes exported', 'A copy of all your notes was downloaded — so you’d know if it wasn’t you.', false],
  ['data.backup_failed', 'data', 'Backup failed', 'Your git backup stopped working. Sent once, not on every retry.', false],
  ['data.backup_succeeded', 'data', 'Backup succeeded', 'Each time your git backup pushes new changes.', false],
  ['todo.due_today', 'todo', 'To-dos due today', 'A morning summary of the items due today, on your to-do lists and on lists shared with you.', false],
  ['todo.overdue', 'todo', 'Overdue to-dos', 'Once, the day after an item’s due date passes without it being ticked.', false],
  ['todo.due_now', 'todo', 'To-dos due now', 'At the time you gave an item (⏰ 14:30), if it is still open.', false],
  ['collab.mention', 'collab', 'Mentions', 'Someone @mentions you in one of their notes.', false],
  ['collab.shared', 'collab', 'Shared with you', 'Someone shares a note with you, or gives you edit access.', false],
] as const;
const demoNotificationPrefs = () => ({
  emailConfigured: false,
  hasAddress: true,
  channels: ['email', ...DEMO_AVAILABLE_CHANNELS],
  available: DEMO_AVAILABLE_CHANNELS,
  groups: [
    { id: 'security', label: 'Security & account' },
    { id: 'data', label: 'Your notes & backups' },
    { id: 'todo', label: 'Your to-dos' },
    { id: 'collab', label: 'Other people' },
  ],
  events: DEMO_EVENTS.map(([id, group, label, description, critical]) => ({
    id, group, label, description, critical, email: critical || !demoNotifyOff[id], chat: demoChatFor(id, critical),
  })),
  mention: !demoNotifyOff['collab.mention'],
  share: !demoNotifyOff['collab.shared'],
});

const serverOnly = (what: string): Response =>
  json(
    {
      error: `${what} needs a real Papyra server. This demo runs entirely in your browser — install Papyra to use it for real.`,
    },
    501,
  );

const now = (): string => new Date().toISOString();

/** Strip markdown to something a snippet can show. */
const plain = (body: string): string =>
  body
    .replace(/```[\s\S]*?```/g, ' ')
    .replace(/^---[\s\S]*?---/m, ' ')
    .replace(/[#>*_`|-]/g, ' ')
    .replace(/\[\[([^\]]+)\]\]/g, '$1')
    .replace(/\s+/g, ' ')
    .trim();

/** The highlighter's `<mark>` convention, which the UI parses rather than renders as HTML. */
function snippetFor(body: string, query: string, width = 140): string {
  const text = plain(body);
  const at = text.toLowerCase().indexOf(query.toLowerCase());
  if (at < 0) return text.slice(0, width);
  const start = Math.max(0, at - width / 3);
  const slice = text.slice(start, start + width);
  const prefix = start > 0 ? '…' : '';
  return (
    prefix +
    slice.replace(new RegExp(`(${query.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')})`, 'ig'), '<mark>$1</mark>')
  );
}

const live = (): Note[] => getState().notes.filter((n) => !n.trashed);

const findNote = (id: string): Note | undefined => getState().notes.find((n) => n.id === id);

/** Titles the wiki-link parser would resolve, mapped back to note ids. */
function linksOut(note: Note): string[] {
  return [...note.body.matchAll(/\[\[([^\]]+)\]\]/g)].map((m) => m[1].trim().toLowerCase());
}

// ---------------------------------------------------------------- AI streaming

/**
 * Stream a scripted answer as NDJSON, in the exact frame order ChatPanel parses:
 * `session`, then `citations`, then one `token` per fragment, then `done`.
 * Tokens are emitted on a timer so the answer types itself out the way a real
 * model's would — the citations land first, which is the honest order anyway.
 */
function chatStream(question: string, sessionId: number | null): Response {
  const script =
    CHAT_SCRIPT.find((s) => s.match.some((m) => question.toLowerCase().includes(m))) ?? null;
  const answer = script?.answer ?? CHAT_FALLBACK;
  const citations = script?.citations ?? [];

  const state = getState();
  let session = sessionId ? state.chatSessions.find((s) => s.id === sessionId) : undefined;
  if (!session) {
    const id = nextId();
    session = {
      id,
      title: question.length > 48 ? `${question.slice(0, 48)}…` : question,
      model: 'llama3.1:8b',
      provider: 'ollama',
      createdUtc: now(),
      updatedUtc: now(),
      messageCount: 0,
      messages: [],
    };
    mutate((s) => s.chatSessions.unshift(session!));
  }
  const landed = session;

  // Split on whitespace but keep it, so the reassembled answer is byte-identical.
  const fragments = answer.match(/\S+\s*/g) ?? [answer];

  const encoder = new TextEncoder();
  const stream = new ReadableStream<Uint8Array>({
    async start(controller) {
      const frame = (obj: unknown) => controller.enqueue(encoder.encode(`${JSON.stringify(obj)}\n`));
      const wait = (ms: number) => new Promise((r) => setTimeout(r, ms));

      frame({ type: 'session', sessionId: landed.id });
      await wait(180);
      frame({ type: 'citations', citations });
      await wait(220);

      for (const value of fragments) {
        frame({ type: 'token', value });
        // Fast enough to read along with, slow enough to look like thinking.
        await wait(14);
      }

      frame({ type: 'done' });
      controller.close();

      mutate((s) => {
        const rec = s.chatSessions.find((x) => x.id === landed.id);
        if (!rec) return;
        rec.messages.push(
          {
            id: nextId(),
            role: 'user',
            content: question,
            createdUtc: now(),
            citations: null,
          },
          {
            id: nextId(),
            role: 'assistant',
            content: answer,
            createdUtc: now(),
            citations,
          },
        );
        rec.messageCount = rec.messages.length;
        rec.updatedUtc = now();
      });
    },
  });

  return new Response(stream, {
    status: 200,
    headers: { 'Content-Type': 'application/x-ndjson' },
  });
}

// ------------------------------------------------------------------- the table
// Order matters: literal sub-paths (/api/notes/order) must be listed before the
// id pattern (/api/notes/:id) that would otherwise swallow them.

const routes: Route[] = [
  // The journal first: its `journal-…` note ids must not fall into the generic note routes below.
  ...journalRoutes(),
  ...channelRoutes(),

  // ---------------------------------------------------------------- identity
  ['GET', /^\/api\/auth\/me$/, () => json(DEMO_USER)],
  ['GET', /^\/api\/auth\/providers$/, () => json({ password: true, oidc: null })],
  ['GET', /^\/api\/todos\/due$/, ({ request }) => {
    const q = new URL(request.url, 'http://demo.local').searchParams;
    const from = q.get('from');
    const to = q.get('to');
    const done = q.get('done') === 'true';
    const limit = Math.min(Math.max(Number(q.get('limit')) || 500, 1), 2000);
    const items = live()
      .filter((n) => n.kind === 'todo' && !n.archived && !n.secure)
      .flatMap((n) => parseChecklist(n.body)
        .filter((i) => i.due && (done || !i.checked) && (!from || i.due >= from) && (!to || i.due <= to))
        .map((i) => ({ noteId: n.id, title: n.title, index: i.index, text: i.text, checked: i.checked, due: i.due as string, dueTime: i.dueTime ?? null })))
      .sort((a, b) => a.due.localeCompare(b.due) || (a.dueTime === null ? 1 : 0) - (b.dueTime === null ? 1 : 0)
        || (a.dueTime ?? '').localeCompare(b.dueTime ?? '') || a.title.localeCompare(b.title) || a.index - b.index);
    return json({
      today: todayIn(new Date(), undefined, getState().journalPrefs.dayStartsAt), from, to,
      total: items.length, truncated: items.length > limit, items: items.slice(0, limit),
    });
  }],
  ['GET', /^\/api\/todos\/settings$/, () => json({ digestTime: demoDigestTime })],
  ['PUT', /^\/api\/todos\/settings$/, async ({ body }) => {
    const next = await body() as { digestTime?: string };
    if (!/^([01]\d|2[0-3]):[0-5]\d$/.test(next.digestTime ?? '')) {
      return json({ error: 'digestTime must be a time like 08:00.', code: 'invalid' }, 422);
    }
    demoDigestTime = next.digestTime as string;
    return json({ digestTime: demoDigestTime });
  }],
  ['GET', /^\/api\/auth\/notifications$/, () => json(demoNotificationPrefs())],
  ['PUT', /^\/api\/auth\/notifications$/, async ({ body }) => {
    const next = await body() as { events?: { id: string; enabled: boolean; channel?: string }[] };
    for (const e of next.events ?? []) {
      if (e.channel && e.channel !== 'email') setDemoChatSwitch(e.channel, e.id, e.enabled);
      else demoNotifyOff[e.id] = !e.enabled;
    }
    return noContent();
  }],
  ['GET', /^\/api\/account\/delete$/, () => json({ graceDays: 7, blockers: [], scheduledUtc: null, needsEmailCode: false })],
  [
    'PUT',
    /^\/api\/auth\/profile$/,
    async ({ body }) => json({ ...DEMO_USER, ...((await body()) as Record<string, unknown>) }),
  ],
  ['POST', /^\/api\/auth\/password$/, () => serverOnly('Changing your password')],
  ['POST', /^\/api\/clip$/, async ({ body }) => {
    const clip = await body() as { url?: string; title?: string; selection?: string; note?: string; tags?: string[]; collection?: string };
    if (!/^https?:\/\//i.test(clip.url ?? '')) return json({ error: 'url must be a web address that starts with http or https.', code: 'invalid' }, 422);
    const content = [clip.note, `Source: [${new URL(clip.url!).host}](${clip.url})`, clip.selection && `> ${clip.selection}`].filter(Boolean).join('\n\n');
    const same = live().find((n) => n.body === content);
    if (same) return json({ id: same.id, created: false, images: 0 });
    const id = `clip-${Date.now()}`;
    mutate((s) => {
      s.notes.unshift({
        id, title: clip.title || new URL(clip.url!).host, tags: [clip.collection || 'Inbox', ...(clip.tags ?? [])], color: null,
        pinned: false, archived: false, kind: 'note', trashed: false, trashedAt: null, secure: false, updated: now(), body: content,
      });
    });
    return json({ id, created: true, images: 0 });
  }],
  ['POST', /^\/api\/keys\/pair$/, () => serverOnly('Connecting the web clipper')],
  ['GET', /^\/api\/transcription$/, () => json({
    engine: 'local', host: null, mine: { writeOut: true, addAutomatically: false }, usage: null,
    state: 'off', model: null, active: null, done: 0, total: 0, error: null, managedByConfig: false, canManage: true,
    models: [{ id: 'base.en', bytes: 147964211 }, { id: 'tiny.en', bytes: 77704715 }, { id: 'tiny', bytes: 77691713 }, { id: 'base', bytes: 147951465 }],
  })],
  ['POST', /^\/api\/transcription\/download$/, () => serverOnly('Downloading a speech model')],
  ['GET', /^\/api\/admin\/transcription$/, () => json({ engine: 'local', url: '', hasKey: false, model: '', metered: false, capMinutes: 0 })],
  ['PUT', /^\/api\/admin\/transcription$/, () => serverOnly('Changing how voice notes are written out')],
  ['PUT', /^\/api\/transcription\/me$/, () => serverOnly('Changing your voice note settings')],
  ['POST', /^\/api\/auth\/avatar$/, () => serverOnly('Uploading a picture')],
  ['GET', /^\/api\/auth\/totp$/, () => json({ enabled: true, authenticators: [{ id: 1, name: 'Phone', createdUtc: new Date().toISOString(), lastUsedUtc: null }] })],
  ['PUT', /^\/api\/auth\/totp\/login$/, () => serverOnly('Two-step sign-in')],
  ['POST', /^\/api\/auth\/totp/, () => serverOnly('An authenticator app')],
  ['POST', /^\/api\/auth\/step-up\/email$/, () => serverOnly('Emailed codes')],
  ['GET', /^\/api\/auth\/sessions$/, () => json([{
    id: 1, label: 'This browser', method: 'Password', remember: false, ip: null,
    createdUtc: new Date().toISOString(), lastSeenUtc: new Date().toISOString(), current: true,
  }])],
  // No stored avatar: 404 is what the real API answers, and Avatar falls back
  // to the initial rather than showing a broken image.
  ['GET', /^\/api\/auth\/avatar/, () => new Response(null, { status: 404 })],
  // The demo vault has a PIN already and takes any PIN: there is no server to
  // check it against, and the point is to show the unlock, not to guard a sample.
  [
    'GET',
    /^\/api\/auth\/vault$/,
    () => json({
      pinSet: true, pinDisabled: false, lockedUntilUtc: null, attemptsLeft: 10,
      pinLength: { min: 6, max: 12 }, hasPassword: true,
      biometric: {
        available: false,
        problem: { code: 'demo', message: 'Biometric unlock needs a real Papyra server. Any PIN opens the demo vault.' },
        rpId: null, usableHere: 0, registered: 0,
      },
    }),
  ],
  ['POST', /^\/api\/auth\/vault\/unlock$/, () => json({ unlockToken: 'demo' })],
  ['POST', /^\/api\/auth\/vault\/lock$/, () => noContent()],
  ['POST', /^\/api\/auth\/vault\/keepalive$/, () => noContent()],
  ['POST', /^\/api\/auth\/vault\/pin$/, () => serverOnly('Changing the vault PIN')],
  ['GET', /^\/api\/auth\/webauthn\/credentials$/, () => json([])],
  ['POST', /^\/api\/auth\/webauthn\//, () => serverOnly('Passkeys')],
  ['DELETE', /^\/api\/auth\/webauthn\//, () => serverOnly('Passkeys')],
  ['GET', /^\/api\/auth\/users$/, () => json([DEMO_USER])],
  ['POST', /^\/api\/auth\/users$/, () => serverOnly('Adding people')],
  ['DELETE', /^\/api\/auth\/users\//, () => serverOnly('Removing people')],
  ['GET', /^\/api\/auth\/oidc$/, () => json({
    display: 'buttons',
    origin: window.location.origin,
    redirectUriPrefix: `${window.location.origin}/signin-oidc/`,
    providers: [],
  })],
  ['POST', /^\/api\/auth\/oidc\//, () => serverOnly('Single sign-on')],
  ['PUT', /^\/api\/auth\/oidc\//, () => serverOnly('Single sign-on')],
  ['GET', /^\/api\/auth\/smtp$/, () => json({ enabled: false, host: '', port: 587, fromAddress: '', username: '', hasPassword: false, useStartTls: true })],
  ['PUT', /^\/api\/auth\/smtp$/, () => serverOnly('Email settings')],
  ['POST', /^\/api\/auth\/smtp\//, () => serverOnly('Sending email')],
  ['GET', /^\/api\/instance-backup$/, () => json({
    passphraseSet: false, local: false, keep: 7, gitRemote: '', gitBranch: '', gitTokenSet: false,
    lastLocalUtc: null, lastGitUtc: null, lastError: null, copies: [],
  })],
  ['PUT', /^\/api\/instance-backup$/, () => serverOnly('Server backups')],
  ['POST', /^\/api\/instance-backup\//, () => serverOnly('Server backups')],
  ['GET', /^\/api\/instance-backup\//, () => serverOnly('Server backups')],
  // The notification services an administrator switches on. The demo shows them as they would look, switched on; changing
  // them needs a real server (it has to talk to ntfy, Discord and Telegram).
  ['GET', /^\/api\/admin\/notifications$/, () => json({
    ntfy: { enabled: true, serverUrl: '', defaultServerUrl: 'https://ntfy.sh', hasToken: false },
    discord: { enabled: true, webhooksAllowed: true, hasBotToken: true, botUsername: 'PapyraDemoBot' },
    telegram: { enabled: true, hasToken: true, botUsername: 'PapyraDemoBot', pollError: null },
    allowedHosts: [],
  })],
  ['PUT', /^\/api\/admin\/notifications\//, () => serverOnly('Changing notification services')],
  ['POST', /^\/api\/admin\/notifications\//, () => serverOnly('Testing notification services')],
  ['GET', /^\/api\/users\/search$/, () => json([{ username: 'dana', name: 'Dana' }])],

  // ------------------------------------------------------------------- notes
  [
    'GET',
    /^\/api\/notes$/,
    () => {
      const s = getState();
      // Secure bodies are withheld server-side in the real API; mirror that so
      // the Vault gate is demonstrating something real rather than a CSS blur.
      return json(s.notes.map((n) => (n.secure ? { ...n, body: '' } : n)));
    },
  ],
  ['GET', /^\/api\/notes\/order$/, () => json(getState().order)],
  [
    'PUT',
    /^\/api\/notes\/order$/,
    async ({ body }) => {
      const { entries } = (await body()) as { entries: { id: string; key: number; setAt: number }[] };
      return json(
        mutate((s) => {
          s.order = {};
          for (const e of entries) s.order[e.id] = { key: e.key, setAt: e.setAt };
          return s.order;
        }),
      );
    },
  ],
  [
    'GET',
    /^\/api\/notes\/activity$/,
    () => {
      // year → month → day → count, as the heatmap expects.
      const tree: Record<string, Record<string, Record<string, number>>> = {};
      for (const n of getState().notes) {
        const d = new Date(n.updated);
        if (Number.isNaN(d.getTime())) continue;
        const y = String(d.getFullYear());
        const m = String(d.getMonth() + 1).padStart(2, '0');
        const day = String(d.getDate()).padStart(2, '0');
        tree[y] ??= {};
        tree[y][m] ??= {};
        tree[y][m][day] = (tree[y][m][day] ?? 0) + 1;
      }
      return json(tree);
    },
  ],
  [
    'GET',
    /^\/api\/notes\/([^/]+)\/backlinks$/,
    ({ match }) => {
      const id = decodeURIComponent(match[1]);
      const target = findNote(id);
      if (!target) return json([]);
      const title = target.title.toLowerCase();
      return json(
        live()
          .filter((n) => n.id !== id && linksOut(n).some((l) => l === id.toLowerCase() || l === title))
          .map((n) => ({
            noteId: n.id,
            title: n.title,
            snippet: snippetFor(n.body, target.title),
            color: n.color,
          })),
      );
    },
  ],
  // "Download .md": the demo has no uploads, so it is always the plain text.
  [
    'GET',
    /^\/api\/notes\/([^/]+)\/export$/,
    ({ match }) => {
      const note = findNote(decodeURIComponent(match[1]));
      if (!note) return json({ error: 'not found' }, 404);
      const q = (s: string) => JSON.stringify(s);
      const front = [
        '---',
        `title: ${q(note.title)}`,
        ...(note.tags.length ? [`tags: [${note.tags.map(q).join(', ')}]`] : []),
        ...(note.color ? [`color: ${q(note.color)}`] : []),
        ...(note.kind && note.kind !== 'note' ? [`kind: ${note.kind}`] : []),
        '---',
        '',
      ];
      return new Response(front.join('\n') + stripBlockAnchors(note.body), {
        headers: { 'Content-Type': 'text/markdown; charset=utf-8' },
      });
    },
  ],
  [
    'GET',
    /^\/api\/notes\/([^/]+)\/snapshots$/,
    ({ match }) => {
      // Distinct versions only, as the API lists them: no run of identical
      // versions, and none identical to the note as it is now.
      const id = decodeURIComponent(match[1]);
      const live = getState().notes.find((n) => n.id === id);
      let previous = live ? sameContent(live.body) : null;
      const distinct = (getState().snapshots[id] ?? []).filter((snap) => {
        const key = sameContent(snap.body);
        const keep = key !== previous;
        previous = key;
        return keep;
      });
      return json(distinct.map(({ id: snapId, timestamp }) => ({ id: snapId, timestamp })));
    },
  ],
  [
    'GET',
    /^\/api\/notes\/([^/]+)\/snapshots\/([^/]+)$/,
    ({ match }) => {
      const snaps = getState().snapshots[decodeURIComponent(match[1])] ?? [];
      const snap = snaps.find((s) => s.id === decodeURIComponent(match[2]));
      return snap ? json({ id: snap.id, timestamp: snap.timestamp, body: snap.body }) : json({ error: 'not found' }, 404);
    },
  ],
  [
    'POST',
    /^\/api\/notes\/([^/]+)\/restore\/([^/]+)$/,
    ({ match }) => {
      const id = decodeURIComponent(match[1]);
      const snapId = decodeURIComponent(match[2]);
      return mutate((s) => {
        const note = s.notes.find((n) => n.id === id);
        const snap = (s.snapshots[id] ?? []).find((x) => x.id === snapId);
        if (!note || !snap) return json({ error: 'not found' }, 404);
        // A restore is itself snapshotted, so it can be undone — same as the API,
        // which names that version in a header for the editor's Undo.
        const undo = { id: `snap-${nextId()}`, timestamp: now(), body: note.body };
        s.snapshots[id] = [undo, ...(s.snapshots[id] ?? [])];
        note.body = snap.body;
        note.updated = now();
        const res = json(note);
        res.headers.set('Papyra-Undo-Snapshot', undo.id);
        return res;
      });
    },
  ],
  [
    'GET',
    /^\/api\/notes\/([^/]+)\/blocks\/([^/]+)$/,
    ({ match }) => {
      const note = findNote(decodeURIComponent(match[1]));
      if (!note) return json({ error: 'not found' }, 404);
      const first = note.body.split('\n').find((l) => l.trim().length > 0) ?? '';
      return json({ id: decodeURIComponent(match[2]), text: first.trim() });
    },
  ],
  ['GET', /^\/api\/notes\/([^/]+)\/blocks$/, ({ match }) => {
    const note = findNote(decodeURIComponent(match[1]));
    if (!note) return json([]);
    return json(
      note.body
        .split('\n')
        .filter((l) => l.trim())
        .map((text, i) => ({ id: `b${i}`, text: text.trim() })),
    );
  }],
  // Unlocking a vault note needs a passkey the browser demo cannot verify, so
  // the gate opens here and hands back the body it was withholding.
  [
    'GET',
    /^\/api\/notes\/([^/]+)\/secure$/,
    ({ match }) => {
      const note = findNote(decodeURIComponent(match[1]));
      return note
        ? json({
            ...note,
            body:
              note.body ||
              'Passport and travel insurance numbers would live here.\n\nOn a real Papyra server this note stays sealed until you unlock your vault with your PIN (or your fingerprint or face, on a registered device), and the server refuses to send the body until you have. The blur is not the lock; the server is.',
          })
        : json({ error: 'not found' }, 404);
    },
  ],
  // Multi-select flags: same verdicts as the real server, per note.
  [
    'POST',
    /^\/api\/notes\/bulk$/,
    async ({ body }) => {
      const { ids = [], action } = (await body()) as { ids?: string[]; action?: string };
      const apply: Record<string, (n: Note) => void> = {
        pin: (n) => { n.pinned = true; }, unpin: (n) => { n.pinned = false; },
        archive: (n) => { n.archived = true; }, unarchive: (n) => { n.archived = false; },
        trash: (n) => { if (!n.trashed) { n.trashed = true; n.trashedAt = now(); } },
        untrash: (n) => { n.trashed = false; n.trashedAt = null; },
      };
      const fn = action ? apply[action] : undefined;
      const unique = [...new Set(ids.filter((i) => i && i.trim()))];
      if ((!fn && action !== 'delete') || unique.length === 0) return json({ error: 'Nothing to do.' }, 400);
      return mutate((s) => {
        const results = unique.map((id) => {
          const note = s.notes.find((n) => n.id === id);
          if (!note) return { id, status: 'notFound' };
          if (action === 'delete') {
            // Only what is already in Trash is erased, as on the real server.
            if (!note.trashed) return { id, status: 'notTrashed' };
            s.notes = s.notes.filter((n) => n.id !== id);
            return { id, status: 'changed' };
          }
          if (!fn) return { id, status: 'unchanged' };
          const before = JSON.stringify([note.pinned, note.archived, note.trashed]);
          fn(note);
          return { id, status: before === JSON.stringify([note.pinned, note.archived, note.trashed]) ? 'unchanged' : 'changed' };
        });
        recountCategories(s);
        return json({ changed: results.filter((r) => r.status === 'changed').length, results });
      });
    },
  ],
  ['GET', /^\/api\/notes\/([^/]+)\/shares$/, () => json([])],
  ['POST', /^\/api\/notes\/([^/]+)\/shares$/, () => serverOnly('Sharing a note')],
  ['POST', /^\/api\/shares\/bulk$/, () => serverOnly('Sharing notes')],
  [
    'POST',
    /^\/api\/notes\/([^/]+)\/trash$/,
    ({ match }) =>
      mutate((s) => {
        const note = s.notes.find((n) => n.id === decodeURIComponent(match[1]));
        if (!note) return json({ error: 'not found' }, 404);
        note.trashed = true;
        note.trashedAt = now();
        recountCategories(s);
        return json(note);
      }),
  ],
  [
    'POST',
    /^\/api\/notes\/([^/]+)\/untrash$/,
    ({ match }) =>
      mutate((s) => {
        const note = s.notes.find((n) => n.id === decodeURIComponent(match[1]));
        if (!note) return json({ error: 'not found' }, 404);
        note.trashed = false;
        note.trashedAt = null;
        recountCategories(s);
        return json(note);
      }),
  ],
  [
    // Upsert. The real API has no POST for notes — a new note is a PUT to an id
    // the client picked — so create and update are the same branch here too.
    'PUT',
    /^\/api\/notes\/([^/]+)$/,
    async ({ match, body }) => {
      const id = decodeURIComponent(match[1]);
      const payload = (await body()) as Partial<Note>;
      return mutate((s) => {
        const existing = s.notes.find((n) => n.id === id);
        if (existing) {
          // Snapshot the previous revision before overwriting, so History has
          // something real to scrub through — only when the text really changed.
          if (typeof payload.body === 'string' && sameContent(payload.body) !== sameContent(existing.body)) {
            s.snapshots[id] = [
              { id: `snap-${nextId()}`, timestamp: existing.updated, body: existing.body },
              ...(s.snapshots[id] ?? []),
            ].slice(0, 20);
          }
          Object.assign(existing, payload, { id, updated: now() });
          recountCategories(s);
          return json(existing);
        }
        const created: Note = {
          id,
          title: '',
          tags: [],
          color: null,
          pinned: false,
          archived: false,
          kind: 'note',
          trashed: false,
          trashedAt: null,
          secure: false,
          body: '',
          ...payload,
          updated: now(),
        };
        s.notes.unshift(created);
        recountCategories(s);
        return json(created);
      });
    },
  ],
  [
    'DELETE',
    /^\/api\/notes\/([^/]+)$/,
    ({ match }) =>
      mutate((s) => {
        const id = decodeURIComponent(match[1]);
        s.notes = s.notes.filter((n) => n.id !== id);
        delete s.snapshots[id];
        recountCategories(s);
        return noContent();
      }),
  ],

  // -------------------------------------------------------------- taxonomy
  ['GET', /^\/api\/categories$/, () => json(getState().categories)],
  [
    'POST',
    /^\/api\/categories$/,
    async ({ body }) => {
      const input = (await body()) as { name: string; color?: string | null };
      return mutate((s) => {
        const existing = s.categories.find((c) => c.name === input.name);
        if (existing) {
          existing.color = input.color ?? existing.color;
          return json(existing);
        }
        const created = { name: input.name, color: input.color ?? null, count: 0 };
        s.categories.push(created);
        recountCategories(s);
        return json(created);
      });
    },
  ],
  [
    'DELETE',
    /^\/api\/categories\/([^/]+)$/,
    ({ match }) =>
      mutate((s) => {
        const name = decodeURIComponent(match[1]);
        s.categories = s.categories.filter((c) => c.name !== name);
        for (const n of s.notes) n.tags = n.tags.filter((t) => t !== name);
        return noContent();
      }),
  ],
  ['GET', /^\/api\/collections$/, () => json(getState().collections)],
  [
    'POST',
    /^\/api\/collections$/,
    async ({ body }) => {
      const input = (await body()) as { name: string; rulesJson: string };
      return mutate((s) => {
        const created = { id: nextId(), name: input.name, rulesJson: input.rulesJson, createdUtc: now() };
        s.collections.push(created);
        return json(created);
      });
    },
  ],
  [
    'PUT',
    /^\/api\/collections\/(\d+)$/,
    async ({ match, body }) => {
      const input = (await body()) as { name: string; rulesJson: string };
      return mutate((s) => {
        const col = s.collections.find((c) => c.id === Number(match[1]));
        if (!col) return json({ error: 'not found' }, 404);
        col.name = input.name;
        col.rulesJson = input.rulesJson;
        return json(col);
      });
    },
  ],
  [
    'DELETE',
    /^\/api\/collections\/(\d+)$/,
    ({ match }) =>
      mutate((s) => {
        s.collections = s.collections.filter((c) => c.id !== Number(match[1]));
        return noContent();
      }),
  ],
  // Sharing a collection: copy/paste works in the demo; sending needs other people.
  [
    'GET',
    /^\/api\/collections\/(\d+)\/export$/,
    ({ match }) => {
      const col = getState().collections.find((c) => c.id === Number(match[1]));
      if (!col) return json({ error: 'not found' }, 404);
      return json({ papyraCollection: 1, name: col.name, rules: JSON.parse(col.rulesJson) });
    },
  ],
  [
    'POST',
    /^\/api\/collections\/import$/,
    async ({ body }) => {
      const input = (await body()) as { papyraCollection?: number; name?: string; rules?: { conditions?: unknown[] } };
      if (input?.papyraCollection !== 1 || !input.name?.trim() || !Array.isArray(input.rules?.conditions) || input.rules.conditions.length === 0)
        return json({ error: 'That isn’t a Papyra collection.' }, 400);
      return mutate((s) => {
        const taken = new Set(s.collections.map((c) => c.name.toLowerCase()));
        let name = input.name!.trim();
        for (let i = 2; taken.has(name.toLowerCase()); i++) name = `${input.name!.trim()} (${i})`;
        const created = { id: nextId(), name, rulesJson: JSON.stringify(input.rules), createdUtc: now() };
        s.collections.push(created);
        return json(created);
      });
    },
  ],
  ['POST', /^\/api\/collections\/(\d+)\/send$/, () => serverOnly('Sending a collection to someone')],
  [
    'GET',
    /^\/api\/collections\/(\d+)\/notes$/,
    ({ match }) => {
      const col = getState().collections.find((c) => c.id === Number(match[1]));
      if (!col) return json([]);
      let rules: { match: 'all' | 'any'; conditions: { field: string; value: string }[] };
      try {
        rules = JSON.parse(col.rulesJson);
      } catch {
        return json([]);
      }
      const test = (n: Note, c: { field: string; value: string }): boolean => {
        switch (c.field) {
          case 'tag':
            return n.tags.includes(c.value);
          case 'color':
            return n.color === c.value;
          case 'pinned':
            return n.pinned === (c.value === 'true');
          case 'kind':
            return n.kind === c.value;
          case 'text':
            return `${n.title}\n${n.body}`.toLowerCase().includes(c.value.toLowerCase());
          default:
            return false;
        }
      };
      const matches = live().filter((n) =>
        rules.match === 'all'
          ? rules.conditions.every((c) => test(n, c))
          : rules.conditions.some((c) => test(n, c)),
      );
      return json(matches);
    },
  ],

  // -------------------------------------------------------------- settings
  ['GET', /^\/api\/settings$/, () => json(getState().settings)],
  [
    'PUT',
    /^\/api\/settings$/,
    async ({ body }) => {
      const patch = (await body()) as Partial<{ trashRetentionDays: number }>;
      return json(
        mutate((s) => {
          s.settings = { ...s.settings, ...patch };
          return s.settings;
        }),
      );
    },
  ],

  // ---------------------------------------------------------------- search
  [
    'GET',
    /^\/api\/search(\/semantic)?$/,
    ({ url }) => {
      const q = (url.searchParams.get('q') ?? '').trim();
      if (!q) return json([]);
      const needle = q.toLowerCase();
      const scored = live()
        .map((n) => {
          const title = n.title.toLowerCase();
          const body = n.secure ? '' : n.body.toLowerCase();
          let score = 0;
          if (title === needle) score += 100;
          else if (title.includes(needle)) score += 50;
          if (body.includes(needle)) score += 20;
          for (const word of needle.split(/\s+/)) {
            if (title.includes(word)) score += 6;
            if (body.includes(word)) score += 2;
          }
          return { n, score };
        })
        .filter((x) => x.score > 0)
        .sort((a, b) => b.score - a.score)
        .slice(0, 12);
      return json([
        ...journalSearchHits(q),
        ...scored.map(({ n }) => ({
          id: n.id,
          title: n.title,
          snippet: n.secure ? 'Locked — unlock to read this note.' : snippetFor(n.body, q),
          secure: n.secure,
        })),
      ].slice(0, 12));
    },
  ],

  // -------------------------------------------------------------------- AI
  ['GET', /^\/api\/ai\/status$/, () =>
    json({
      chatProvider: 'ollama',
      embedProvider: 'ollama',
      chatModel: 'llama3.1:8b',
      embedModel: 'nomic-embed-text',
      ready: true,
      reason: null,
      canPull: false,
      installedModels: ['llama3.1:8b', 'nomic-embed-text'],
      semanticSearchReady: true,
    })],
  ['GET', /^\/api\/ai\/models$/, () =>
    // The three tiers the app really offers, with the real sizes from AiClient.
    json([
      { model: 'llama3.2:1b', tier: 'Small', size: '1.3 GB', memory: '2 GB', blurb: 'Runs on almost anything, including a Raspberry Pi.' },
      { model: 'llama3.1:8b', tier: 'Balanced', size: '4.7 GB', memory: '8 GB', blurb: 'The sensible default for a normal computer.' },
      { model: 'mistral-nemo:12b', tier: 'Best', size: '7.1 GB', memory: '12 GB', blurb: 'The best answers, if your machine can hold it.' },
    ])],
  ['GET', /^\/api\/ai\/config$/, () =>
    json({
      chatProvider: 'ollama',
      embedProvider: 'ollama',
      ollamaBaseUrl: 'http://ollama:11434',
      ollamaChatModel: 'llama3.1:8b',
      ollamaEmbedModel: 'nomic-embed-text',
      openAiBaseUrl: 'https://api.openai.com/v1',
      openAiChatModel: 'gpt-4o-mini',
      openAiEmbedModel: 'text-embedding-3-small',
      anthropicChatModel: 'claude-sonnet-4-5',
      hasOpenAiKey: false,
      hasAnthropicKey: false,
    })],
  ['PUT', /^\/api\/ai\/config$/, () => serverOnly('Changing the AI provider')],
  ['POST', /^\/api\/ai\/pull$/, () => serverOnly('Downloading a model')],
  [
    'GET',
    /^\/api\/ai\/sessions$/,
    () =>
      // Listed explicitly rather than destructuring `messages` away: the summary
      // endpoint returns ChatSessionSummary, and naming the fields keeps that
      // contract visible (and satisfies no-unused-vars, which does not allow
      // dropping a rest sibling here).
      json(
        getState().chatSessions.map((s) => ({
          id: s.id,
          title: s.title,
          model: s.model,
          provider: s.provider,
          createdUtc: s.createdUtc,
          updatedUtc: s.updatedUtc,
          messageCount: s.messageCount,
        })),
      ),
  ],
  [
    'GET',
    /^\/api\/ai\/sessions\/(\d+)$/,
    ({ match }) => {
      const rec = getState().chatSessions.find((s) => s.id === Number(match[1]));
      return rec ? json(rec) : json({ error: 'not found' }, 404);
    },
  ],
  [
    'PATCH',
    /^\/api\/ai\/sessions\/(\d+)$/,
    async ({ match, body }) => {
      const { title } = (await body()) as { title: string };
      return mutate((s) => {
        const rec = s.chatSessions.find((x) => x.id === Number(match[1]));
        if (!rec) return json({ error: 'not found' }, 404);
        rec.title = title;
        return json(rec);
      });
    },
  ],
  [
    'DELETE',
    /^\/api\/ai\/sessions\/(\d+)$/,
    ({ match }) =>
      mutate((s) => {
        s.chatSessions = s.chatSessions.filter((x) => x.id !== Number(match[1]));
        return noContent();
      }),
  ],
  [
    'POST',
    /^\/api\/ai\/chat$/,
    async ({ body }) => {
      const { question, sessionId } = (await body()) as { question: string; sessionId: number | null };
      return chatStream(question, sessionId);
    },
  ],

  // ---------------------------------------------------------- notifications
  ['GET', /^\/api\/notifications$/, () => json(getState().notifications)],
  ['POST', /^\/api\/notifications\/read$/, () =>
    mutate((s) => {
      for (const n of s.notifications) n.readUtc ??= now();
      return noContent();
    })],
  [
    'DELETE',
    /^\/api\/notifications\/(\d+)$/,
    ({ match }) =>
      mutate((s) => {
        s.notifications = s.notifications.filter((n) => n.id !== Number(match[1]));
        return noContent();
      }),
  ],

  // ------------------------------------------------------- the quiet corners
  ['GET', /^\/api\/shares\/summary$/, () => json([])],
  ['GET', /^\/api\/shares\/incoming$/, () => json([])],
  ['POST', /^\/api\/access-requests/, () => serverOnly('Requesting access')],
  ['DELETE', /^\/api\/shares\//, () => serverOnly('Revoking a share')],
  ['GET', /^\/api\/conflicts$/, () => json([])],
  ['GET', /^\/api\/keys$/, () => json([])],
  ['POST', /^\/api\/keys$/, () => serverOnly('Creating an API key')],
  ['DELETE', /^\/api\/keys\//, () => serverOnly('Deleting an API key')],
  ['GET', /^\/api\/webhooks$/, () => json([])],
  ['POST', /^\/api\/webhooks$/, () => serverOnly('Webhooks')],
  ['DELETE', /^\/api\/webhooks\//, () => serverOnly('Webhooks')],
  ['GET', /^\/api\/git$/, () => json({ enabled: false, remoteUrl: '', branch: 'main', lastSyncUtc: null, lastError: null })],
  ['PUT', /^\/api\/git$/, () => serverOnly('Git backup')],
  ['POST', /^\/api\/git\/sync$/, () => serverOnly('Git backup')],
  ['POST', /^\/api\/git\/test$/, () => serverOnly('Git backup')],
  [
    'GET',
    /^\/api\/jobs$/,
    () =>
      // The four jobs the server really registers, so Settings → Jobs is honest.
      json([
        { id: 'trash-purge', name: 'Empty the Trash', description: 'Permanently removes notes that have been in the Trash longer than your retention setting.', kind: 'periodic', intervalSeconds: 3600, running: false, canTrigger: true, lastRun: null },
        { id: 'orphan-prune', name: 'Move unused pictures to Trash', description: 'Finds uploaded images no note refers to any more.', kind: 'periodic', intervalSeconds: 86400, running: false, canTrigger: true, lastRun: null },
        { id: 'share-cleanup', name: 'Tidy up finished share links', description: 'Removes links that have expired or run out of views.', kind: 'periodic', intervalSeconds: 3600, running: false, canTrigger: true, lastRun: null },
        { id: 'grant-cleanup', name: 'Tidy up mentions of deleted notes', description: 'Clears inbox entries whose source note no longer exists.', kind: 'periodic', intervalSeconds: 86400, running: false, canTrigger: true, lastRun: null },
      ]),
  ],
  ['POST', /^\/api\/jobs\//, () => serverOnly('Running a background job')],

  // --------------------------------------------- genuinely needs a real server
  // Dropping .md/.txt files on the desk works for real: the files are already in
  // the browser, so nothing here needs a server. Mirrors /api/import/quick —
  // title from the first heading, else the file name; body kept as written.
  [
    'POST',
    /^\/api\/import\/quick$/,
    async ({ request }) => {
      const form = await request.formData();
      const imported: { id: string; title: string }[] = [];
      const skipped: { file: string; reason: string }[] = [];
      for (const entry of form.getAll('files')) {
        if (typeof entry === 'string') continue;
        if (!/\.(md|txt)$/i.test(entry.name)) {
          skipped.push({ file: entry.name, reason: 'Only .md and .txt files can be imported.' });
          continue;
        }
        const body = (await entry.text())
          .replace(/<(script|style|iframe|object|embed)\b[^>]*>[\s\S]*?<\/\1\s*>/gi, '')
          .replace(/\son[a-z]+\s*=\s*("[^"]*"|'[^']*'|[^\s>]+)/gi, '')
          .replace(/javascript:/gi, '')
          .trim();
        if (!body) {
          skipped.push({ file: entry.name, reason: 'File is empty.' });
          continue;
        }
        const heading = body.split('\n').map((l) => /^#{1,6}\s+(.+)$/.exec(l.trim())).find(Boolean);
        const title = heading ? heading[1].trim() : entry.name.replace(/\.(md|txt)$/i, '');
        const id = `import-${nextId()}`;
        mutate((s) => {
          s.notes.unshift({
            id, title, body, tags: [], color: null, pinned: false, archived: false, kind: 'note',
            trashed: false, trashedAt: null, secure: false, updated: now(),
          });
        });
        imported.push({ id, title });
      }
      return json({ imported, skipped });
    },
  ],
  ['POST', /^\/api\/import\//, () => serverOnly('Importing notes')],
  ['GET', /^\/api\/export$/, () => serverOnly('Exporting your vault')],
  ['POST', /^\/api\/export\/authorize$/, () => serverOnly('Exporting your vault')],
  ['POST', /^\/api\/backups\//, () => serverOnly('Backups')],
  ['POST', /^\/api\/system\//, () => serverOnly('Rebuilding the index')],
  ['POST', /^\/api\/media\/upload$/, () => serverOnly('Uploading files')],
];

// ------------------------------------------------------------------ install

let installed = false;

export function installDemoBackend(): void {
  if (installed) return;
  installed = true;

  loadState();
  // Nothing will ever tell the app it is online — useSignalR is stubbed out in
  // demo mode — and without this every save would divert into the offline
  // outbox instead of reaching the routes above.
  setSync({ online: true });

  const realFetch = globalThis.fetch.bind(globalThis);

  globalThis.fetch = async (input: RequestInfo | URL, init?: RequestInit): Promise<Response> => {
    const request = new Request(input, init);
    const url = new URL(request.url, window.location.origin);

    // Same-origin /api only. Everything else — chunks, fonts, images — is a real
    // request to a real file.
    if (url.origin !== window.location.origin || !url.pathname.startsWith('/api/')) {
      return realFetch(input as RequestInfo, init);
    }

    const method = request.method.toUpperCase();
    for (const [routeMethod, pattern, handler] of routes) {
      if (routeMethod !== method) continue;
      const match = url.pathname.match(pattern);
      if (!match) continue;
      // A little latency: instant responses make the UI look fake, and they also
      // hide genuine loading states that ought to be visible in a demo.
      await new Promise((r) => setTimeout(r, 60 + Math.random() * 90));
      try {
        return await handler({
          match,
          url,
          request,
          body: async () => {
            const text = await request.clone().text();
            return text ? JSON.parse(text) : {};
          },
        });
      } catch (err) {
        console.error('[demo] handler failed', url.pathname, err);
        return json({ error: 'The demo hit an unexpected problem. Try Start over in the banner.' }, 500);
      }
    }

    return json({ error: `Not available in the browser demo: ${method} ${url.pathname}` }, 501);
  };
}
