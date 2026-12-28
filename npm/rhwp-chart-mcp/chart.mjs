import { templates } from './variants.mjs'
import { execFile } from 'node:child_process'
import { existsSync } from 'node:fs'
import { link, lstat, mkdtemp, readFile, rm, unlink, writeFile } from 'node:fs/promises'
import { dirname, extname, join, resolve } from 'node:path'
import { tmpdir } from 'node:os'
import { randomInt, randomUUID } from 'node:crypto'
import { fileURLToPath } from 'node:url'
import { promisify } from 'node:util'
import { inflateRawSync, deflateRawSync } from 'node:zlib'
import { DOMParser, XMLSerializer } from '@xmldom/xmldom'
import * as CFB from 'cfb'
import JSZip from 'jszip'
import { z } from 'zod'

const runCLI = promisify(execFile)
const MAX = 40 * 1024 * 1024
const point = z.number().finite()
const label = z.string().min(1).max(256).refine(t => !/[\u0000-\u001f\ufffe\uffff]/u.test(t))
const index = z.number().int().min(0).max(2 ** 31 - 1)
const size = z.number().int().min(1).max(300000)
export const argumentsSchema = z.object({
  path: z.string().min(1), output: z.string().min(1),
  kind: z.enum(Object.keys(templates)).default('column'),
  section: index.default(0), paragraph: index.default(0), offset: index.default(0),
  width: size.default(32250), height: size.default(18750),
  labels: z.array(label).min(1).max(256),
  series: z.array(z.object({ name: label, values: z.array(point).min(1).max(256) }).strict()).min(1).max(16),
}).strict()

export const tool = {
  name: 'hwp_insert_chart', description: '현재 HWP/HWPX 본문 문단에 데이터를 다시 편집할 수 있는 차트를 삽입한다. 가로·세로 막대와 선에는 누적·100% 누적 형식이 있다. pie·explodedPie는 한 계열을 받는다. labels는 가로축, series는 계열 이름과 순서대로 대응하는 숫자다. section, paragraph, offset은 0부터, width와 height는 HWPUNIT(1/7200 inch)이다. 반환한 chart는 1부터 시작하며 hwp_set_chart_data에 쓴다.',
  inputSchema: z.toJSONSchema(argumentsSchema, { io: 'input', unrepresentable: 'any' }),
}

const binarySignature = Buffer.from('d0cf11e0a1b11ae1', 'hex')
const emptyPNG = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a2l8AAAAASUVORK5CYII=', 'base64')
const HP = 'http://www.hancom.co.kr/hwpml/2011/paragraph'
const OPF = 'http://www.idpf.org/2007/opf/'
const parser = new DOMParser({ errorHandler: { warning() {}, error(message) { throw Error(message) }, fatalError(message) { throw Error(message) } } })
const serializer = new XMLSerializer()
const elements = (root, ns, tag) => Array.from(root.getElementsByTagNameNS(ns, tag))
function one(matches, description) {
  if (matches.length !== 1) throw Error(description + ' 위치가 일치하지 않습니다.')
  return matches[0]
}
async function xml(zip, path) {
  const file = zip.file(path)
  if (!file) throw Error(path + ' 구성 요소가 없습니다.')
  return parser.parseFromString(await file.async('string'), 'application/xml')
}
async function readBounded(path) {
  const st = await lstat(path)
  if (!st.isFile() || !st.size || st.size > MAX) throw Error('입력과 결과는 40 MiB 이하 일반 문서 파일이어야 합니다.')
  return readFile(path)
}

function nativeData({ labels, series }) {
  return JSON.stringify({ labels, series: series.map(({ name, values }) => ({ name, values: values.map(String) })), structure: true })
}

async function editedTemplate(bin, dir, args, signal) {
  const installed = fileURLToPath(new URL('templates/' + args.kind + '.hwpx', import.meta.url))
  const source = existsSync(installed) ? installed : fileURLToPath(new URL(templates[args.kind], import.meta.url))
  const output = join(dir, 'template.hwpx')
  const data = nativeData(args)
  await native(bin, ['edit', 'set-chart-data', source, '--chart', '1', '--data', data, '-o', output, '--json'], signal)
  const zip = await JSZip.loadAsync(await readBounded(output))
  const section = await xml(zip, 'Contents/section0.xml')
  const wrapper = one(elements(section, HP, 'switch').filter(el => elements(el, HP, 'chart').length), '차트 템플릿')
  const chart = one(elements(wrapper, HP, 'chart'), '차트')
  const fallback = one(elements(wrapper, HP, 'ole'), 'OLE')
  const manifest = await xml(zip, 'Contents/content.hpf')
  const item = one(elements(manifest, OPF, 'item').filter(el => el.getAttribute('id') === fallback.getAttribute('binaryItemIDRef')), 'OLE 자원')
  const chartXML = await zip.file(chart.getAttribute('chartIDRef')).async('nodebuffer')
  const ole = await zip.file(item.getAttribute('href')).async('nodebuffer')
  return { wrapper, chartXML, ole }
}

function placeAtMarker(body, marker, wrapper) {
  let target
  for (const el of elements(body, HP, 't')) {
    for (const node of Array.from(el.childNodes)) {
      if (node.nodeType === 3 && node.data.includes(marker)) {
        if (target) throw Error('차트 삽입 위치가 여러 곳입니다.')
        target = node
      }
    }
  }
  if (!target || target.parentNode.parentNode.localName !== 'run') throw Error('본문에서 차트 위치를 찾지 못했습니다.')
  const element = target.parentNode, run = element.parentNode, after = element.cloneNode(false)
  const [left, right] = target.data.split(marker)
  while (target.nextSibling) after.appendChild(target.nextSibling)
  if (right) after.insertBefore(body.createTextNode(right), after.firstChild)
  if (left) target.data = left
  else element.removeChild(target)
  run.insertBefore(wrapper, element.nextSibling)
  run.insertBefore(after, wrapper.nextSibling)
}

async function insertHwpx(bytes, donor, args, marker) {
  const zip = await JSZip.loadAsync(bytes), manifestPath = 'Contents/content.hpf'
  const manifest = await xml(zip, manifestPath), manifestItems = elements(manifest, OPF, 'item')
  const sectionPath = 'Contents/section' + args.section + '.xml', body = await xml(zip, sectionPath)
  let number = 1
  const occupied = new Set(manifestItems.map(item => item.getAttribute('id')))
  while (zip.file('Chart/chart' + number + '.xml') || zip.file('BinData/ole' + number + '.ole') || occupied.has('ole' + number)) number++
  const chartPath = 'Chart/chart' + number + '.xml', olePath = 'BinData/ole' + number + '.ole', id = 'ole' + number
  const wrapper = body.importNode(donor.wrapper, true)
  const chart = one(elements(wrapper, HP, 'chart'), '차트'), fallback = one(elements(wrapper, HP, 'ole'), 'OLE')
  chart.setAttribute('chartIDRef', chartPath)
  fallback.setAttribute('binaryItemIDRef', id)
  const ids = new Set(Array.from(body.getElementsByTagName('*')).map(el => el.getAttribute('id')))
  let objectId
  do { objectId = String(randomInt(1, 0x7fff_ffff)) } while (ids.has(objectId))
  for (const obj of [chart, fallback]) {
    obj.setAttribute('id', objectId)
    const dimensions = one(elements(obj, HP, 'sz'), '차트 크기')
    dimensions.setAttribute('width', String(args.width))
    dimensions.setAttribute('height', String(args.height))
  }
  placeAtMarker(body, marker, wrapper)
  const item = manifest.createElementNS(OPF, 'opf:item')
  for (const [key, value] of Object.entries({ id, href: olePath, 'media-type': 'application/ole', isEmbeded: '0' })) item.setAttribute(key, value)
  one(elements(manifest, OPF, 'manifest'), '문서 자원 목록').appendChild(item)
  zip.file(chartPath, donor.chartXML)
  zip.file(olePath, donor.ole)
  zip.file(sectionPath, serializer.serializeToString(body))
  zip.file(manifestPath, serializer.serializeToString(manifest))
  return zip.generateAsync({ type: 'nodebuffer', compression: 'DEFLATE' })
}

// Walk the native writer's HWP5 records, retaining all bytes of every unrelated
// record. The temporary picture gives the engine ownership of text/control offsets,
// paragraph reflow, object IDs, coordinates, BinData IDs and document compression.
function records(bytes) {
  const result = []
  for (let start = 0; start < bytes.length;) {
    const bits = bytes.readUInt32LE(start)
    let size = bits >>> 20, pos = start + 4
    if (size === 4095) { size = bytes.readUInt32LE(pos); pos += 4 }
    if (pos + size > bytes.length) throw Error('HWP5 레코드 크기가 올바르지 않습니다.')
    result.push({ tag: bits & 1023, level: (bits >>> 10) & 1023, raw: bytes.subarray(start, pos + size), data: bytes.subarray(pos, pos + size) })
    start = pos + size
  }
  return result
}
function record(tag, level, data) {
  const head = Buffer.alloc(4)
  head.writeUInt32LE((data.length << 20) + (level << 10) + tag)
  return Buffer.concat([head, data])
}

function insertHwp(bytes, donor, { section, binDataId }) {
  if (!bytes.subarray(0, 8).equals(binarySignature)) throw Error('HWP5 파일 헤더가 없습니다.')
  const cfb = CFB.read(bytes, { type: 'buffer' })
  const compressed = (CFB.find(cfb, '/FileHeader').content.readUInt32LE(36) & 1) !== 0
  function readStream(path) {
    const stream = CFB.find(cfb, '/' + path)
    if (!stream) throw Error('HWP5 구성 요소가 없습니다.')
    return compressed ? inflateRawSync(stream.content, { maxOutputLength: 160 * 1024 * 1024 }) : stream.content
  }
  function writeStream(path, value) {
    CFB.utils.cfb_add(cfb, '/' + path, compressed ? deflateRawSync(value) : value)
  }
  const stem = 'BinData/BIN' + binDataId.toString(16).toUpperCase().padStart(4, '0')
  const pngPath = stem + '.png', olePath = stem + '.OLE'
  if (!readStream(pngPath).equals(emptyPNG) || CFB.find(cfb, '/' + olePath)) throw Error('새 HWP5 자원 위치를 확인할 수 없습니다.')
  const sectionPath = 'BodyText/Section' + section
  const body = records(readStream(sectionPath))
  const pic = one(body.filter(r => r.tag === 85 && r.data.length >= 73 && r.data.readUInt16LE(71) === binDataId), '임시 그림 레코드')
  const part = body[body.indexOf(pic) - 1]
  if (part?.tag !== 76 || part.level !== pic.level - 1 || part.data.toString('ascii', 0, 8) !== 'cip$cip$') throw Error('예상한 본문 그림 레코드가 없습니다.')
  part.data.write('elo$elo$', 0, 'ascii')
  // HWPTAG_SHAPE_COMPONENT_OLE from the Hancom corpus: property flags, extent,
  // UInt32 BinData ID, border fields. The containing gso retains width and height.
  const ole = Buffer.alloc(30)
  ole.writeUInt32LE(1)
  ole.writeUInt32LE(7200, 4)
  ole.writeUInt32LE(7200, 8)
  ole.writeUInt32LE(binDataId, 12)
  pic.raw = record(84, pic.level, ole)
  const infoBytes = readStream('DocInfo'), info = records(infoBytes)
  const entry = one(info.filter(r => r.tag === 18 && r.data.length === 12 && r.data.readUInt16LE(2) === binDataId &&
    r.data.toString('utf16le', 6).toLowerCase() === 'png'), '그림 BinData 레코드')
  // The native picture is an embedding. Chart BinData uses Storage as in the
  // Hancom HWP5 chart fixtures; its payload is the size-prefixed OLE container.
  entry.data.writeUInt16LE(2, 0)
  entry.data.write('OLE', 6, 'utf16le')
  CFB.utils.cfb_del(cfb, '/' + pngPath)
  writeStream(olePath, donor.ole)
  writeStream('DocInfo', infoBytes)
  writeStream(sectionPath, Buffer.concat(body.map(r => r.raw)))
  const output = CFB.write(cfb, { type: 'buffer' })
  // cfb 1.2.2 fills unused FAT entries with ENDOFCHAIN. MS-CFB requires
  // FREESECT there; strict readers otherwise reject even a one-page document.
  const sectorSize = 1 << output.readUInt16LE(30)
  const sectorCount = output.length / sectorSize - 1
  const fatCount = output.readUInt32LE(44), perFat = sectorSize / 4
  const slack = sectorCount % perFat
  if (slack) {
    let last
    if (fatCount <= 109) last = output.readUInt32LE(76 + (fatCount - 1) * 4)
    else {
      let remaining = fatCount - 109, difat = output.readUInt32LE(68)
      while (remaining > perFat - 1) {
        difat = output.readUInt32LE((difat + 2) * sectorSize - 4)
        remaining -= perFat - 1
      }
      last = output.readUInt32LE((difat + 1) * sectorSize + (remaining - 1) * 4)
    }
    output.fill(0xff, (last + 1) * sectorSize + slack * 4, (last + 2) * sectorSize)
  }
  return output
}

async function native(bin, args, signal) {
  try {
    const { stdout, stderr } = await runCLI(bin, args, { signal, timeout: 90_000, maxBuffer: 4 * 1024 * 1024, encoding: 'utf8' })
    if (stderr.includes('lenient')) throw Error('표준 HWP5 판독기로 확인할 수 없습니다.')
    return JSON.parse(stdout)
  } catch (error) {
    let reason
    try { reason = JSON.parse(error.stdout).invalid?.[0]?.message } catch { /* no native result */ }
    throw Error(reason || error.stderr?.trim().slice(-300) || (error.code === 'ENOENT' ? 'rhwp 실행 파일이 없습니다.' : error.message.split('\n')[0].slice(0,200)))
  }
}

export async function insertChart(raw, { bin = process.env.RHWP_BIN || 'rhwp', signal } = {}) {
  const args = argumentsSchema.parse(raw)
  if (['pie', 'explodedPie'].includes(args.kind) && args.series.length !== 1) throw Error('원형 차트에 한 계열을 지정하세요.')
  if (args.series.some(s => s.values.length !== args.labels.length)) throw Error('레이블 수와 계열별 값 수가 일치해야 합니다.')
  const source = resolve(args.path), output = resolve(args.output), ext = extname(source).toLowerCase()
  if (!['.hwpx', '.hwp'].includes(ext) || extname(output).toLowerCase() !== ext || source === output) throw Error('원본과 같은 형식의 새 출력 경로를 지정하세요.')
  const dir = await mkdtemp(join(tmpdir(), 'rhwp-chart-'))
  const stage = join(dirname(output), '.' + randomUUID() + '.tmp')
  let staged = false
  try {
    const input = join(dir, 'original' + ext), picture = join(dir, 'picture' + ext), pngPath = join(dir, 'chart.png')
    await writeFile(input, await readBounded(source), { mode: 0o600, flag: 'wx' })
    const marker = 'rhwpChart' + randomUUID().replaceAll('-', '')
    const tagged = { ...args, series: args.series.map((series, i) => i === 0 ? { ...series, name: marker } : series) }
    const donor = await editedTemplate(bin, dir, tagged, signal)
    const coordinates = ['--section', String(args.section), '--para', String(args.paragraph), '--offset', String(args.offset)]
    let intermediate
    if (ext === '.hwpx') {
      await native(bin, ['edit', 'insert-text', input, '--text', marker, ...coordinates, '-o', picture, '--json'], signal)
      intermediate = await insertHwpx(await readBounded(picture), donor, args, marker)
    } else {
      await writeFile(pngPath, emptyPNG, { mode: 0o600 })
      const receipt = await native(bin, ['edit', 'insert-picture', input, '--image', pngPath, ...coordinates,
        '--width', String(args.width), '--height', String(args.height), '-o', picture, '--json'], signal)
      intermediate = insertHwp(await readBounded(picture), donor, receipt)
    }
    if (!intermediate.length || intermediate.length > MAX) throw Error('편집 결과가 40 MiB를 넘었습니다.')
    const taggedPath = join(dir, 'tagged' + ext), ready = join(dir, 'chart' + ext)
    await writeFile(taggedPath, intermediate, { mode: 0o600, flag: 'wx' })
    const before = await native(bin, ['chart-to-csv', input, '--json'], signal)
    const located = await native(bin, ['chart-to-csv', taggedPath, '--json'], signal)
    const created = one(located.charts.filter(c => c.csv.split('\r\n', 1)[0].includes(marker)), '삽입한 차트').chart
    await native(bin, ['edit', 'set-chart-data', taggedPath, '--chart', String(created), '--data', nativeData(args), '-o', ready, '--json'], signal)
    const result = await readBounded(ready)
    const inventory = await native(bin, ['charts', ready, '--json'], signal)
    const found = one(inventory.charts.filter(c => c.index === created - 1 && c.section === args.section && c.paragraph === args.paragraph && !c.containerPath?.length), '삽입한 차트')
    if (typeof found.nestedCopy !== 'number' || (ext === '.hwpx' && typeof found.zipPart !== 'number')) throw Error('차트 데이터와 OLE 표현을 확인할 수 없습니다.')
    const grid = await native(bin, ['chart-to-csv', ready, '--json'], signal)
    const oldCharts = grid.charts.filter(c => c.chart !== created).map(c => c.csv)
    if (JSON.stringify(oldCharts) !== JSON.stringify(before.charts.map(c => c.csv))) throw Error('기존 차트 데이터가 달라졌습니다.')
    const escaped = value => /[",\r\n]/.test(value) ? '"' + value.replaceAll('"', '""') + '"' : value
    const rows = [['', ...args.series.map(s => s.name)], ...args.labels.map((label, i) => [label, ...args.series.map(s => String(s.values[i]))])]
    const expected = rows.map(row => row.map(escaped).join(',') + '\r\n').join('')
    if (grid.charts.find(c => c.chart === created)?.csv !== expected) throw Error('다시 연 차트의 레이블이나 숫자가 요청과 다릅니다.')
    await writeFile(stage, result, { mode: 0o600, flag: 'wx' })
    staged = true
    await link(stage, output)
    return { chart: found.index + 1, section: args.section, paragraph: args.paragraph, ctrl: found.control,
      seriesCount: args.series.length, pointCount: args.labels.length, output, outputFormat: ext === '.hwp' ? 'hwp5' : 'hwpx' }
  } finally {
    await rm(dir, { recursive: true, force: true })
    if (staged) await unlink(stage)
  }
}
