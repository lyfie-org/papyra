import { mkdir, readFile, readdir, writeFile } from 'node:fs/promises'
import { join, resolve } from 'node:path'
import { crc32, deflateRawSync } from 'node:zlib'

const here = import.meta.dirname
const root = resolve(here, '..')
const version = (await readFile(resolve(root, 'VERSION'), 'utf8')).trim()
const label = (process.env.PAPYRA_CLIPPER_LABEL ?? '').trim()
const out = resolve(here, 'dist', 'zips')

const DATE = ((2026 - 1980) << 9) | (1 << 5) | 1
const UTF8 = 0x0800

async function walk(dir, skip = () => false, prefix = '') {
  const found = []
  for (const entry of await readdir(dir, { withFileTypes: true })) {
    if (skip(entry.name)) continue
    const name = prefix + entry.name
    if (entry.isDirectory()) found.push(...(await walk(join(dir, entry.name), skip, `${name}/`)))
    else found.push({ name, data: await readFile(join(dir, entry.name)) })
  }
  return found
}

function archive(entries) {
  const files = []
  const index = []
  let offset = 0
  for (const { name, data } of [...entries].sort((a, b) => (a.name < b.name ? -1 : 1))) {
    const label = Buffer.from(name, 'utf8')
    const packed = deflateRawSync(data, { level: 9 })
    const sum = crc32(data)

    const head = Buffer.alloc(30)
    head.writeUInt32LE(0x04034b50, 0)
    head.writeUInt16LE(20, 4)
    head.writeUInt16LE(UTF8, 6)
    head.writeUInt16LE(8, 8)
    head.writeUInt16LE(DATE, 12)
    head.writeUInt32LE(sum, 14)
    head.writeUInt32LE(packed.length, 18)
    head.writeUInt32LE(data.length, 22)
    head.writeUInt16LE(label.length, 26)
    files.push(head, label, packed)

    const record = Buffer.alloc(46)
    record.writeUInt32LE(0x02014b50, 0)
    record.writeUInt16LE(20, 4)
    record.writeUInt16LE(20, 6)
    record.writeUInt16LE(UTF8, 8)
    record.writeUInt16LE(8, 10)
    record.writeUInt16LE(DATE, 14)
    record.writeUInt32LE(sum, 16)
    record.writeUInt32LE(packed.length, 20)
    record.writeUInt32LE(data.length, 24)
    record.writeUInt16LE(label.length, 28)
    record.writeUInt32LE(offset, 42)
    index.push(record, label)

    offset += head.length + label.length + packed.length
  }
  const table = Buffer.concat(index)
  const end = Buffer.alloc(22)
  end.writeUInt32LE(0x06054b50, 0)
  end.writeUInt16LE(entries.length, 8)
  end.writeUInt16LE(entries.length, 10)
  end.writeUInt32LE(table.length, 12)
  end.writeUInt32LE(offset, 16)
  return Buffer.concat([...files, table, end])
}

const BUILD_NOTES = `# Building the Papyra Web Clipper from source

Needs Node 22 or newer and pnpm 11.

    pnpm install --frozen-lockfile --filter papyra-clipper...
    pnpm --filter papyra-clipper run build

The Firefox add-on is in papyra.clipper/dist/firefox, the Chrome one in papyra.clipper/dist/chrome.
Nothing is minified. The bundled libraries are @mozilla/readability, turndown and turndown-plugin-gfm.
`

async function source() {
  const one = async (path) => ({ name: path, data: await readFile(resolve(root, path)) })
  const tree = async (path, skip) => (await walk(resolve(root, path), skip)).map((e) => ({ name: `${path}/${e.name}`, data: e.data }))
  return [
    { name: 'BUILD.md', data: Buffer.from(BUILD_NOTES) },
    ...(await Promise.all(['VERSION', 'LICENSE', 'package.json', 'pnpm-lock.yaml', 'pnpm-workspace.yaml', 'papyra.web/src/styles/tokens.css'].map(one))),
    ...(await tree('papyra.clipper', (name) => name === 'node_modules' || name === 'dist')),
    ...(await tree('papyra.web/public/fonts')),
  ]
}

await mkdir(out, { recursive: true })
const bundles = {
  chrome: await walk(resolve(here, 'dist', 'chrome')),
  firefox: await walk(resolve(here, 'dist', 'firefox')),
  source: await source(),
}
for (const [kind, entries] of Object.entries(bundles)) {
  const file = resolve(out, `papyra-clipper-v${version}${label ? `-${label}` : ''}-${kind}.zip`)
  await writeFile(file, archive(entries))
  console.log(`${file} (${entries.length} files)`)
}
