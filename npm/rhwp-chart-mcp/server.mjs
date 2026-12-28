#!/usr/bin/env node
import { Server } from '@modelcontextprotocol/sdk/server/index.js'
import { StdioServerTransport } from '@modelcontextprotocol/sdk/server/stdio.js'
import { CallToolRequestSchema, ListToolsRequestSchema } from '@modelcontextprotocol/sdk/types.js'
import { insertChart, tool } from './chart.mjs'

const server = new Server({ name: 'rhwp-chart', version: '0.2.0' }, { capabilities: { tools: {} } })
server.setRequestHandler(ListToolsRequestSchema, async () => ({ tools: [tool] }))
server.setRequestHandler(CallToolRequestSchema, async (request, { signal }) => {
  try {
    if (request.params.name !== tool.name) throw Error('지원되지 않는 도구입니다.')
    const result = await insertChart(request.params.arguments, { signal })
    return { content: [{ type: 'text', text: JSON.stringify(result) }], structuredContent: result }
  } catch (error) {
    return { isError: true, content: [{ type: 'text', text: error.stderr?.trim().slice(-320) || error.message.slice(0, 320) }] }
  }
})
await server.connect(new StdioServerTransport())
