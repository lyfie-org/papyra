// Plain-text views of the site for AI assistants and crawlers, following the
// llms.txt convention (https://llmstxt.org): a short index at /llms.txt and the
// whole documentation in one file at /llms-full.txt. Built from the same data as
// the pages (src/data/about.ts, the docs collection), so they never disagree.

import { readFileSync } from 'node:fs';
import { getCollection, type CollectionEntry } from 'astro:content';
import { FAQ, FEATURES } from '../data/about';
import {
  CREATOR_NAME,
  DESCRIPTION,
  DOCKER_HUB_URL,
  GITHUB_URL,
  LICENSE,
  LUTHOR_URL,
  LYFIE_URL,
  SITE_URL,
} from '../data/site';
import { dockerPulls, roundedCount } from './stats.mjs';

const GROUPS = ['Getting started', 'Living with it', 'In depth', 'Reference'] as const;

export async function sortedDocs(): Promise<CollectionEntry<'docs'>[]> {
  return (await getCollection('docs')).sort((a, b) => {
    const g = GROUPS.indexOf(a.data.group) - GROUPS.indexOf(b.data.group);
    return g !== 0 ? g : a.data.order - b.data.order;
  });
}

/** One docs page as standalone Markdown. */
export function docMarkdown(entry: CollectionEntry<'docs'>): string {
  return `# ${entry.data.title}\n\n> ${entry.data.summary}\n\nSource: ${SITE_URL}/docs/${entry.id}/\n\n${(entry.body ?? '').trim()}\n`;
}

async function intro(): Promise<string> {
  const pulls = await dockerPulls();
  return [
    '# Papyra',
    '',
    `> ${DESCRIPTION}`,
    '',
    'Papyra is for people who want a notes app they host themselves: home-labbers, privacy-minded people, families and small teams.',
    'It works like Google Keep, with colourful note cards on a desk, and also has wiki features: links, backlinks, search, history and live collaboration.',
    'Every note is an ordinary Markdown file on the user’s own server, so nothing is locked in.',
    '',
    `- Built with love by an engineer, with AI assistance. How it's made: https://www.lyfie.org/manifesto/#how-its-made`,
    `- Website: ${SITE_URL}`,
    `- Live demo (runs entirely in the browser, no sign-up): ${SITE_URL}/demo/`,
    `- Source code: ${GITHUB_URL} (${LICENSE})`,
    `- Roadmap (releases so far and what is planned): ${SITE_URL}/roadmap/`,
    `- Docker image: ${DOCKER_HUB_URL}${pulls !== null && pulls >= 1000 ? ` (${roundedCount(pulls)} pulls)` : ''}`,
    `- Made by Lyfie (${LYFIE_URL}), the open-source organisation founded by ${CREATOR_NAME}; its editor is luthor (${LUTHOR_URL})`,
    '- Price: free. No paid tier, no licence key, no account with Lyfie.',
    `- Privacy: no tracking, analytics or crash reports. The server makes no call to any server of the maker and nobody counts installs. The only call it makes without being set up is a daily look at GitHub for a newer version, which sends nothing about the install. Email and the optional notification services (ntfy, Discord, Telegram) send only what an administrator turned on, to the place they chose; by default a chat message is one short line with no names or note text. It is optional: PAPYRA_UPDATE_CHECK_ENABLED=false turns it off. Details: ${SITE_URL}/docs/update-check/`,
    '',
  ].join('\n');
}

function features(): string {
  return ['## Features', '', ...FEATURES.map((f) => `- ${f}`), ''].join('\n');
}

function faq(): string {
  return ['## Frequently asked questions', '', ...FAQ.flatMap(({ q, a }) => [`### ${q}`, '', a, ''])].join('\n');
}

const INSTALL = `## Install

\`\`\`bash
curl -O https://raw.githubusercontent.com/lyfie-org/papyra/main/docker-compose.hub.yml
docker compose -f docker-compose.hub.yml up -d
# then open http://localhost:8080 and create the first account, which becomes the admin
\`\`\`
`;

export async function llmsIndex(): Promise<string> {
  const docs = await sortedDocs();
  return [
    await intro(),
    features(),
    INSTALL,
    '## Documentation',
    '',
    ...docs.map((d) => `- [${d.data.title}](${SITE_URL}/docs/${d.id}.md): ${d.data.summary}`),
    '',
    '## Optional',
    '',
    `- [Everything above in one file](${SITE_URL}/llms-full.txt)`,
    `- [Releases](${GITHUB_URL}/releases): every release, with notes`,
    `- [API reference](${SITE_URL}/api/): the REST API`,
    `- [Contributing](${SITE_URL}/contribute/): how to help`,
    `- [Lyfie](${LYFIE_URL}): the organisation behind Papyra`,
    '',
  ].join('\n');
}

export async function llmsFull(): Promise<string> {
  const docs = await sortedDocs();
  let contributing = '';
  try {
    contributing = readFileSync(new URL('../../../CONTRIBUTING.md', import.meta.url), 'utf8');
  } catch {
    // Bundled for the build, so the relative path can move; walk from cwd instead.
    try {
      contributing = readFileSync(`${process.cwd()}/../CONTRIBUTING.md`, 'utf8');
    } catch {
      /* optional */
    }
  }
  return [
    await intro(),
    features(),
    faq(),
    INSTALL,
    ...docs.map((d) => `---\n\n${docMarkdown(d).replace(/^# /, '## ')}`),
    contributing ? `---\n\n${contributing.replace(/^# /, '## ')}` : '',
  ].join('\n');
}
