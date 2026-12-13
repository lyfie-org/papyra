import { build } from 'esbuild'
import { cp, mkdir, readFile, rm, writeFile } from 'node:fs/promises'
import { resolve } from 'node:path'

const here = import.meta.dirname
const web = resolve(here, '../papyra.web')
const version = (await readFile(resolve(here, '../VERSION'), 'utf8')).trim()

const bundled = [
  ['@mozilla/readability', 'LICENSE.md'],
  ['turndown', 'LICENSE'],
  ['turndown-plugin-gfm', 'LICENSE'],
]
const licences = [
  'Fonts: Marcellus and Sora are under the SIL Open Font License 1.1; Roboto Mono is under the Apache License 2.0.',
  ...(await Promise.all(bundled.map(async ([name, file]) => `${name}\n\n${await readFile(resolve(here, 'node_modules', name, file), 'utf8')}`))),
].join('\n\n----------------------------------------\n\n')

const base = {
  manifest_version: 3,
  name: 'Papyra Web Clipper',
  short_name: 'Papyra Clipper',
  description: 'Save pages, selections and bookmarks to your own Papyra server.',
  version,
  icons: { 16: 'icons/16.png', 32: 'icons/32.png', 48: 'icons/48.png', 128: 'icons/128.png' },
  action: { default_title: 'Clip to Papyra', default_popup: 'popup.html', default_icon: { 16: 'icons/16.png', 32: 'icons/32.png' } },
  options_ui: { page: 'options.html', open_in_tab: true },
  permissions: ['activeTab', 'scripting', 'storage', 'contextMenus'],
  optional_host_permissions: ['http://*/*', 'https://*/*'],
  commands: { _execute_action: { suggested_key: { default: 'Alt+Shift+S' } } },
}

const targets = {
  chrome: { ...base, minimum_chrome_version: '116', background: { service_worker: 'background.js' } },
  firefox: {
    ...base,
    background: { scripts: ['background.js'] },
    browser_specific_settings: {
      gecko: {
        id: 'clipper@papyra.app',
        strict_min_version: '140.0',
        data_collection_permissions: { required: ['websiteContent', 'browsingActivity'] },
      },
      gecko_android: { strict_min_version: '142.0' },
    },
  },
}

for (const [target, manifest] of Object.entries(targets)) {
  const out = resolve(here, 'dist', target)
  await rm(out, { recursive: true, force: true })
  await mkdir(out, { recursive: true })
  await build({
    entryPoints: ['popup', 'options', 'background', 'content'].map((name) => resolve(here, `src/${name}.ts`)),
    bundle: true,
    format: 'iife',
    platform: 'browser',
    target: ['chrome116', 'firefox140'],
    minify: false,
    legalComments: 'none',
    outdir: out,
  })
  for (const file of ['popup.html', 'options.html', 'ui.css']) await cp(resolve(here, 'src', file), resolve(out, file))
  await cp(resolve(web, 'src/styles/tokens.css'), resolve(out, 'tokens.css'))
  await cp(resolve(web, 'public/fonts'), resolve(out, 'fonts'), { recursive: true })
  await cp(resolve(here, 'icons'), resolve(out, 'icons'), { recursive: true })
  await writeFile(resolve(out, 'manifest.json'), `${JSON.stringify(manifest, null, 2)}\n`)
  await writeFile(resolve(out, 'licenses.txt'), licences)
}
console.log(`built clipper ${version}: dist/chrome, dist/firefox`)
