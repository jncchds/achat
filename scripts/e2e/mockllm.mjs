// AChat mock LLM — a minimal OpenAI-compatible endpoint for offline E2E runs.
//
// Endpoints: /v1/models, /v1/chat/completions (SSE + JSON), /v1/embeddings
//
// Purpose-aware replies (inspected via the system message):
//   • consolidation requests → a fixed JSON array of merged trait strings
//   • chat turns whose last user message carries [[trait:TEXT]], [[retire:ID]] and/or
//     [[remember:TEXT]] → a turn envelope JSON that adds / retires that trait or
//     remembers that text (§4.7)
//   • chat turns with tools offered whose last user message carries [[tool:NAME {json}]]
//     → a tool call (unless tool_choice is "none"); a request ending in tool results →
//     an envelope whose reply is "[mock:tool] <results>" (MCP, docs/mcp-book.md §3.3)
//   • summary requests    → a fixed summary sentence
//   • anything else (chat)→ an echo-style reply
//
// Every request is appended to a JSONL log (MOCK_LOG path, default
// ./mock-requests.jsonl) so E2E scripts can assert the prompt structure —
// e.g. that the consolidation request carries a user message (Qwen3's template
// rejects system-only requests) and that the persona block is ordered
// core → evolved → directives.
//
// Usage:  node mockllm.mjs [port]     (default 18999)

import http from 'node:http'
import fs from 'node:fs'
import { fileURLToPath } from 'node:url'

const PORT = parseInt(process.argv[2] || '18999', 10)
const LOG_PATH = process.env.MOCK_LOG || fileURLToPath(new URL('./mock-requests.jsonl', import.meta.url))

// Failure modes (also settable at runtime: POST /_mode {"maxPromptTokens":N,"truncate":"empty"|"cut"|null,"truncateKind":…}):
//   MOCK_MAX_PROMPT_TOKENS=N → chat requests over ~N tokens get HTTP 400 context_length_exceeded
//   MOCK_TRUNCATE=empty|cut  → consolidation answers finish_reason=length (empty / cut-off content)
//   MOCK_LIMIT_KIND=all|background → which requests the context limit applies to (background = not chat turns)
//   MOCK_TRUNCATE_KIND=evolution|summary|all → which background pass the truncation hits (default evolution)
const mode = {
  maxPromptTokens: parseInt(process.env.MOCK_MAX_PROMPT_TOKENS || '0', 10),
  truncate: process.env.MOCK_TRUNCATE || null,
  truncateKind: process.env.MOCK_TRUNCATE_KIND || 'evolution',
  limitKind: process.env.MOCK_LIMIT_KIND || 'all',
}

const CONSOLIDATED =JSON.stringify([
  'You two share a running joke about the flat heating, which you call Steve.',
  'The tone has settled into brisk, good-humoured banter.',
])

const SUMMARY_TEXT = 'Sam has been dealing with a broken flat heating (which they call Steve) and ' +
  'has settled into a brisk, good-humoured way of talking with the friend.'

function classify(messages) {
  const system = (messages.find(m => m.role === 'system')?.content || '').slice(0, 400).toLowerCase()
  if (system.includes('list of traits')) return 'evolution'
  if (system.includes('rolling summary') || system.includes('narrative summary') || system.includes('running summary')) return 'summary'
  return 'chat'
}

// Deterministic pseudo-embedding: 768 dims seeded from the text, so equal texts
// collide (dedup works) and distinct texts differ (ranking is not degenerate).
function embed(text) {
  const v = new Array(768).fill(0)
  let h = 2166136261
  for (let i = 0; i < text.length; i++) {
    h ^= text.charCodeAt(i)
    h = Math.imul(h, 16777619)
  }
  let s = h >>> 0
  for (let i = 0; i < 768; i++) {
    s = (Math.imul(s, 1103515245) + 12345) >>> 0
    v[i] = (s / 4294967295) * 2 - 1
  }
  return v
}

const server = http.createServer((req, res) => {
  let body = ''
  req.on('data', c => body += c)
  req.on('end', () => {
    let parsed = null
    try { parsed = JSON.parse(body) } catch { parsed = {} }

    fs.appendFile(LOG_PATH, JSON.stringify({
      at: new Date().toISOString(),
      url: req.url,
      model: parsed.model || null,
      stream: !!parsed.stream,
      tools: (parsed.tools || []).map(t => t.function?.name || t.name),
      toolChoice: parsed.tool_choice ?? null,
      messages: (parsed.messages || []).map(m => ({ role: m.role, chars: (m.content || '').length, head: (m.content || '').slice(0, 2000) })),
    }) + '\n', () => {})

    if (req.url === '/v1/models') {
      res.writeHead(200, { 'content-type': 'application/json' })
      return res.end(JSON.stringify({ data: [{ id: 'mock-model' }, { id: 'mock-model-small' }] }))
    }

    if (req.url === '/v1/embeddings') {
      const inputs = Array.isArray(parsed.input) ? parsed.input : [parsed.input]
      res.writeHead(200, { 'content-type': 'application/json' })
      return res.end(JSON.stringify({
        object: 'list',
        data: inputs.map((t, i) => ({ object: 'embedding', index: i, embedding: embed(String(t)) })),
        model: parsed.model || 'mock-embed',
        usage: { prompt_tokens: inputs.length, total_tokens: inputs.length },
      }))
    }

    if (req.url === '/_mode') {
      // Failure modes at runtime: {"maxPromptTokens": N|0, "truncate": "empty"|"cut"|null, "truncateKind": "evolution"|"summary"|"all"}
      if ('maxPromptTokens' in parsed) mode.maxPromptTokens = parsed.maxPromptTokens || 0
      if ('truncate' in parsed) mode.truncate = parsed.truncate || null
      if ('truncateKind' in parsed) mode.truncateKind = parsed.truncateKind || 'evolution'
      if ('limitKind' in parsed) mode.limitKind = parsed.limitKind || 'all'
      res.writeHead(200, { 'content-type': 'application/json' })
      return res.end(JSON.stringify(mode))
    }

    if (req.url === '/v1/chat/completions') {
      const kind = classify(parsed.messages || [])

      // Mode: reject prompts over N (estimated chars/4) with an OpenAI-style context-length error.
      const promptTokens = Math.ceil((parsed.messages || []).reduce((n, m) => n + (m.content || '').length, 0) / 4)
      if (mode.maxPromptTokens > 0 && promptTokens > mode.maxPromptTokens && (mode.limitKind === 'all' || kind !== 'chat')) {
        res.writeHead(400, { 'content-type': 'application/json' })
        return res.end(JSON.stringify({ error: {
          message: `This model's maximum context length is ${mode.maxPromptTokens} tokens. However, your messages resulted in ${promptTokens} tokens. Please reduce the length of the messages.`,
          type: 'invalid_request_error', param: 'messages', code: 'context_length_exceeded' } }))
      }
      // Mode: consolidation answers with finish_reason=length — empty (a reasoning model that spent
      // the cap thinking) or cut off mid-array.
      if (mode.truncate && kind !== 'chat' && (mode.truncateKind === 'all' || mode.truncateKind === kind) && !parsed.stream) {
        const full = kind === 'summary' ? SUMMARY_TEXT : CONSOLIDATED
        res.writeHead(200, { 'content-type': 'application/json' })
        return res.end(JSON.stringify({
          choices: [{ message: { role: 'assistant', content: mode.truncate === 'cut' ? full.slice(0, 40) : '', reasoning_content: 'Let me think about this…' }, finish_reason: 'length' }],
          usage: { prompt_tokens: promptTokens, completion_tokens: parsed.max_tokens || 1024, total_tokens: promptTokens + (parsed.max_tokens || 1024) },
        }))
      }
      // MCP tools (docs/mcp-book.md §3.3): a [[tool:NAME {json}]] marker in the user's message
      // makes the model call that tool (when it is offered and tool_choice isn't "none"); a
      // request ending in tool results is answered with an envelope quoting them.
      const msgs = parsed.messages || []
      const offered = (parsed.tools || []).map(t => t.function?.name || t.name)
      if (kind === 'chat' && msgs.length && msgs[msgs.length - 1].role === 'tool') {
        const results = []
        for (let i = msgs.length - 1; i >= 0 && msgs[i].role === 'tool'; i--) results.unshift(msgs[i].content || '')
        return answer(JSON.stringify({ reply: '[mock:tool] ' + results.join(' | '), mood: null }))
      }
      const lastUser = [...msgs].reverse().find(m => m.role === 'user')?.content || ''
      const toolMarker = lastUser.match(/\[\[tool:([A-Za-z0-9_-]+)\s*(\{.*?\})?\]\]/)
      if (kind === 'chat' && toolMarker && offered.includes(toolMarker[1]) && parsed.tool_choice !== 'none') {
        const call = { id: 'call_' + Date.now(), type: 'function', function: { name: toolMarker[1], arguments: toolMarker[2] || '{}' } }
        if (!parsed.stream) {
          res.writeHead(200, { 'content-type': 'application/json' })
          return res.end(JSON.stringify({
            choices: [{ message: { role: 'assistant', content: null, tool_calls: [call] }, finish_reason: 'tool_calls' }],
            usage: { prompt_tokens: 40, completion_tokens: 10, total_tokens: 50 },
          }))
        }
        res.writeHead(200, { 'content-type': 'text/event-stream' })
        res.write('data: ' + JSON.stringify({ choices: [{ delta: { role: 'assistant', tool_calls: [{ index: 0, ...call }] }, index: 0 }] }) + '\n\n')
        res.write('data: ' + JSON.stringify({ choices: [{ delta: {}, finish_reason: 'tool_calls' }], usage: { prompt_tokens: 40, completion_tokens: 10, total_tokens: 50 } }) + '\n\n')
        res.write('data: [DONE]\n\n')
        return res.end()
      }

      let reply
      if (kind === 'evolution') reply = CONSOLIDATED
      else if (kind === 'summary') reply = SUMMARY_TEXT
      else {
        const last = (parsed.messages || []).slice(-1)[0]
        const text = last?.content || ''
        const adds = [...text.matchAll(/\[\[trait:(.+?)\]\]/g)].map(m => m[1])
        const retires = [...text.matchAll(/\[\[retire:(\d+)\]\]/g)].map(m => parseInt(m[1], 10))
        const remembers = [...text.matchAll(/\[\[remember:(.+?)\]\]/g)].map(m => ({ content: m[1], kind: 'fact', importance: 3 }))
        reply = adds.length || retires.length || remembers.length
          ? JSON.stringify({ reply: `[mock:envelope] noted`, mood: null, memories: remembers, traits: { add: adds, retire: retires } })
          : `[mock:${kind}] You said: ${text.slice(0, 120)}`
      }
      return answer(reply)

      function answer(reply) {
      if (!parsed.stream) {
        res.writeHead(200, { 'content-type': 'application/json' })
        return res.end(JSON.stringify({
          choices: [{ message: { role: 'assistant', content: reply }, finish_reason: 'stop' }],
          usage: { prompt_tokens: 40, completion_tokens: 20, total_tokens: 60 },
        }))
      }

      res.writeHead(200, { 'content-type': 'text/event-stream' })
      // A [[slow]] marker in the user's message streams ~4 words a second (to test busy / stop).
      const lastText = (parsed.messages || []).slice(-1)[0]?.content || ''
      const pace = lastText.includes('[[slow]]') ? 250 : 15
      const words = reply.split(' ')
      let i = 0
      const timer = setInterval(() => {
        if (i < words.length) {
          const delta = (i === 0 ? '' : ' ') + words[i++]
          res.write(`data: ${JSON.stringify({ choices: [{ delta: { content: delta }, index: 0 }] })}\n\n`)
        } else {
          res.write(`data: ${JSON.stringify({ choices: [{ delta: {}, finish_reason: 'stop' }], usage: { prompt_tokens: 40, completion_tokens: 20, total_tokens: 60 } })}\n\n`)
          res.write('data: [DONE]\n\n')
          res.end()
          clearInterval(timer)
        }
      }, pace)
      }
    }

    res.writeHead(404)
    res.end('not found')
  })
})

server.listen(PORT, () => console.log(`mock llm on ${PORT} (log: ${LOG_PATH})`))
