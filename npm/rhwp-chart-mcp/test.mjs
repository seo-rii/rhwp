import { templates } from './variants.mjs'
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { execFile } from 'node:child_process'
import { promisify } from 'node:util'
import { mkdtemp, mkdir, readFile, rm, writeFile } from 'node:fs/promises'
import { join, resolve } from 'node:path'
import { tmpdir } from 'node:os'
import { fileURLToPath } from 'node:url'
import { Client } from '@modelcontextprotocol/sdk/client/index.js'
import { StdioClientTransport } from '@modelcontextprotocol/sdk/client/stdio.js'

const exec = promisify(execFile), here = fileURLToPath(new URL('.', import.meta.url))
const bin = process.env.RHWP_BIN || 'rhwp'
const run = async args => {
  const { stdout, stderr } = await exec(bin, args, { maxBuffer: 8 * 1024 * 1024 })
  assert.doesNotMatch(stderr, /lenient|직렬화 실패/)
  return JSON.parse(stdout)
}

test('standalone MCP creates and reopens editable Hancom charts in HWP5 and HWPX', async t => {
  const dir = await mkdtemp(join(tmpdir(), 'rhwp-chart-integration-'))
  const server = join(dir, 'clean-install')
  await mkdir(server)
  // Extract into a directory without package.json or node_modules and run the
  // distributable. This is the installation that Office actually launches.
  await exec('tar', ['-xzf', join(here, 'runtime.tgz'), '-C', server])
  const client = new Client({ name: 'chart-tests', version: '1' })
  t.after(async () => { await client.close(); await rm(dir, { recursive: true, force: true }) })
  await client.connect(new StdioClientTransport({ command: process.execPath, args: [join(server, 'server.mjs')], cwd: server,
    env: { PATH: process.env.PATH, RHWP_BIN: bin, TMPDIR: tmpdir() }, stderr: 'pipe' }))
  const { tools } = await client.listTools()
  assert.deepEqual(tools.map(t => t.name), ['hwp_insert_chart'])
  const call = async args => {
    const r = await client.callTool({ name: 'hwp_insert_chart', arguments: args })
    if (r.isError) throw Error(r.content[0].text)
    return r.structuredContent
  }
  for (const [ext, fallback] of [['hwp', 'samples/hwpx/hancom-hwp/blank_hwpx.hwp'], ['hwpx', 'samples/hwpx/blank_hwpx.hwpx']]) {
    const blank = process.env['RHWP_CHART_TEST_' + ext.toUpperCase()] || resolve(here, '../..', fallback)
    const body = join(dir, 'body.' + ext)
    const source = await readFile(blank)
    await run(['edit', 'insert-text', blank, '--text', '사업보고서', '-o', body, '--json'])
    let input = body
    for (const [n, kind] of Object.keys(templates).entries()) {
      const output = join(dir, kind + '.' + ext)
      const labels = ['하나,둘', '셋'], series = [{ name: '매출' + n, values: [n + 1.5, 35 - n] }]
      if (!['pie', 'explodedPie', 'column'].includes(kind)) series.push({ name: '수익', values: [-6, 10] })
      const result = await call({ path: input, output, labels, series, kind, offset: 2, width: 30000, height: 15000 })
      assert.equal(result.outputFormat, ext === 'hwp' ? 'hwp5' : 'hwpx')
      const info = await run(['charts', output, '--json']), chart = info.charts[result.chart - 1]
      assert.equal(info.count, n + 1)
      assert.equal(chart.control, result.ctrl)
      assert.equal(typeof chart.nestedCopy, 'number')
      if (ext === 'hwpx') assert.equal(typeof chart.zipPart, 'number')
      assert.equal((await run(['chart-to-csv', output, '--chart', String(result.chart), '--json'])).charts[0].rowCount, 2)
      if (kind === 'column') {
        const updated = join(dir, 'updated.' + ext)
        await run(['edit', 'set-chart-data', output, '--chart', String(result.chart), '--data',
          JSON.stringify({ structure: true, labels: ['상반기', '하반기'], series: [{ name: '검증 매출', values: ['18', '37'] }] }), '-o', updated, '--json'])
        assert.match((await run(['chart-to-csv', updated, '--chart', String(result.chart), '--json'])).charts[0].csv, /하반기,37/)
        const svg = await run(['export-svg', updated, '-o', join(dir, 'svg-' + ext), '--json'])
        const page = await readFile(svg.pages[0].path, 'utf8')
        assert.match(page, />검증 매출</)
        assert.match(page, />하반기</)
        assert.ok((page.match(/<rect\b/g) ?? []).length >= 3)
        const text = await run(['export-text', updated, '--json'])
        assert.match(JSON.stringify(text.pages).replaceAll('\\n',''), /사업보고서/)
        input = updated
      } else input = output
    }
    assert.deepEqual(await readFile(blank), source)
    const existing = join(dir, 'existing.' + ext)
    await writeFile(existing, '기존 파일')
    await assert.rejects(call({ path: body, output: existing, labels: ['A'], series: [{ name: 'S', values: [1] }] }))
    assert.equal(await readFile(existing, 'utf8'), '기존 파일')
    await assert.rejects(call({ path: body, output: join(dir, 'bad.' + ext), kind: 'pie', labels: ['가','나'], series: [{ name: 'S', values: [1] }] }))
  }
})
