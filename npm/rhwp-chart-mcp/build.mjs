// npm ci && npm run build produces the standalone stdio server used by Office.
import { templates } from './variants.mjs'
import { build } from 'esbuild'
import { execFileSync } from 'node:child_process'
import { mkdtemp, readFile, rm, writeFile, copyFile, mkdir, readdir } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { dirname, join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const here = dirname(fileURLToPath(import.meta.url))
const stage = await mkdtemp(join(tmpdir(), 'rhwp-chart-bundle-'))
try {
  const built = await build({
    absWorkingDir: here, entryPoints: ['server.mjs'], platform: 'node', target: 'node22', format: 'esm',
    bundle: true, minify: true, legalComments: 'none', metafile: true, write: false, preserveSymlinks: true,
    banner: { js: "import { createRequire as __req } from 'node:module'; const require = __req(import.meta.url);" },
  })
  await writeFile(join(stage, 'server.mjs'), built.outputFiles[0].contents)
  const packages = new Map()
  for (const input of Object.keys(built.metafile.inputs)) {
    if (!input.includes('node_modules/')) continue
    const part = input.split('node_modules/').at(-1)
    const name = part.startsWith('@') ? part.split('/').slice(0,2).join('/') : part.split('/')[0]
    const dir = resolve(here, input.slice(0, input.lastIndexOf('node_modules/') + 'node_modules/'.length), name)
    const pkg = JSON.parse(await readFile(join(dir, 'package.json'), 'utf8'))
    packages.set(pkg.name + '@' + pkg.version, dir)
  }
  let notices = ''
  for (const [name, dir] of [...packages].sort(([a],[b]) => a < b ? -1 : a > b ? 1 : 0)) {
    const files = (await readdir(dir)).filter(n => /^(?:licen[cs]e|copying)(?:$|[.-])/i.test(n)).sort()
    if (!files.length) {
      const readme = (await readdir(dir)).find(n => /^readme(?:$|\.)/i.test(n))
      const text = readme ? await readFile(join(dir, readme), 'utf8') : ''
      const license = text.match(/^#+\s+Licen[cs]e\b[^\n]*\n[\s\S]*/im)
      if (!license) throw Error(name + ' 라이선스 문서가 없습니다.')
      notices += name + ' (' + readme + ')\n\n' + license[0] + '\n\n'
    }
    for (const file of files) notices += name + ' (' + file + ')\n\n' + (await readFile(join(dir, file), 'utf8')) + '\n\n'
  }
  await writeFile(join(stage, 'THIRD_PARTY_LICENSES'), notices)
  await copyFile(join(here, '../../LICENSE'), join(stage, 'LICENSE'))
  await mkdir(join(stage, 'templates'))
  for (const [kind, source] of Object.entries(templates)) await copyFile(join(here, source), join(stage, 'templates', kind + '.hwpx'))
  // Python's tarfile/gzip standard library lets portable builds fix all member
  // timestamps, permissions and owner metadata. Only the build uses Python.
  execFileSync('python3', ['-c', `
import gzip, pathlib, sys, tarfile
output, stage = sys.argv[1:]
with open(output, 'wb') as dest, gzip.GzipFile(filename='', mode='wb', fileobj=dest, mtime=0) as compressed:
    with tarfile.open(fileobj=compressed, mode='w', format=tarfile.USTAR_FORMAT) as archive:
        for path in sorted(pathlib.Path(stage).rglob('*')):
            if path.is_file():
                entry = tarfile.TarInfo(path.relative_to(stage).as_posix())
                entry.size, entry.mode = path.stat().st_size, (0o755 if path.name == 'server.mjs' else 0o644)
                with path.open('rb') as source:
                    archive.addfile(entry, source)
`, join(here, 'runtime.tgz'), stage])
} finally { await rm(stage, { recursive: true, force: true }) }
