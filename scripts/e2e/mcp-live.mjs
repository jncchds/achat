// MCP connections against a REAL MCP server and a REAL model (docs/mcp-book.md §3) — the
// check the mocks can't make: does a real model call a real tool sensibly and still answer
// with a valid turn envelope? Only read-only tools are switched on, so the server's data
// cannot change.
//
// Secrets come from a file, never from the command line or the repo:
//   KEYFILE=<env file> ACHAT_BASE=http://localhost:5001 node scripts/e2e/mcp-live.mjs
// with, in the file:
//   ABOOK_MCP_URL=https://…/mcp     the MCP server (abook's here; any server works)
//   ABOOK_TOKEN=…                   its bearer token
//   GOOGLE_KEY=…                    a Google AI Studio key (free tier is enough)
//   OPENROUTER_KEY=…                or an OpenRouter key, with PROVIDER=openrouter
// Optional env: PROVIDER (google, default, or openrouter), MODEL (default gemini-2.5-flash
// on google, z-ai/glm-5.3:free on openrouter), TOOLS (comma list to allow; default: every
// tool the server marks read-only, at most 12), QUESTION.
import fs from 'node:fs'

const BASE = process.env.ACHAT_BASE || 'http://localhost:5001'
const env = Object.fromEntries(fs.readFileSync(process.env.KEYFILE, 'utf8').split('\n')
  .map(l => l.match(/^\s*([A-Z_]+)\s*=\s*(.*)\s*$/)).filter(Boolean).map(m => [m[1], m[2]]))
const OPENROUTER = (process.env.PROVIDER || '').toLowerCase() === 'openrouter'
const MODEL = process.env.MODEL || (OPENROUTER ? 'z-ai/glm-5.3:free' : 'gemini-2.5-flash')
const QUESTION = process.env.QUESTION ||
  'Hey! Can you look up which books I have in abook and tell me their titles? Just the titles, briefly.'
const secrets = [env.ABOOK_TOKEN, env.GOOGLE_KEY, env.OPENROUTER_KEY].filter(Boolean)

async function api(path, opts = {}) {
  const res = await fetch(BASE + path, {
    ...opts,
    headers: { 'Content-Type': 'application/json', ...(opts.token ? { Authorization: 'Bearer ' + opts.token } : {}) },
  })
  const text = await res.text()
  if (!res.ok) throw new Error(path + ' → ' + res.status + ': ' + text.slice(0, 300))
  return text ? JSON.parse(text) : null
}

async function chat(token, botId, message) {
  const { spawn } = await import('child_process')
  const { fileURLToPath } = await import('node:url')
  const sigtest = fileURLToPath(new URL('./sigtest.mjs', import.meta.url))
  const out = await new Promise(resolve => {
    const p = spawn('node', [sigtest, token, String(botId), message],
      { stdio: ['ignore', 'pipe', 'pipe'], env: { SIGTEST_TIMEOUT_MS: '300000', ...process.env, ACHAT_BASE: BASE } })  // free models can be slow
    let data = ''
    p.stdout.on('data', d => data += d)
    p.stderr.on('data', d => data += d)
    p.on('close', () => resolve(data))
  })
  const m = out.match(/COMPLETED (\{.*\})/)
  if (!m) throw new Error('no COMPLETED event:\n' + out.slice(-800))
  return JSON.parse(m[1])
}

let failures = 0
const check = (ok, label, extra = '') => {
  console.log((ok ? '✓' : '✗') + ' ' + label + (extra ? ' — ' + extra : ''))
  if (!ok) failures++
}

const owner = (await api('/api/auth/login', { method: 'POST', body: JSON.stringify({ username: 'admin', password: 'admin' }) })).token
const preset = await api('/api/presets', { method: 'POST', token: owner, body: JSON.stringify({
  name: 'MCP live ' + Date.now().toString(36),
  ...(OPENROUTER
    ? { provider: 'OpenAICompatible', baseEndpoint: 'https://openrouter.ai/api/v1', apiKey: env.OPENROUTER_KEY }
    : { provider: 'GoogleAIStudio', baseEndpoint: '', apiKey: env.GOOGLE_KEY }),
  generationModel: MODEL, utilityModel: MODEL, temperature: 0.7 }) })
console.log('model:', OPENROUTER ? 'OpenRouter' : 'Google AI Studio', MODEL)
const bot = await api('/api/bots', { method: 'POST', token: owner, body: JSON.stringify({
  name: 'Reader', presetId: preset.id,
  corePersona: 'A warm, curious friend who loves hearing about the user\'s writing and keeps track of their books.' }) })

const conn = await api('/api/bots/' + bot.id + '/mcp', { method: 'POST', token: owner, body: JSON.stringify({
  scope: 'bot', name: 'abook', url: env.ABOOK_MCP_URL, headers: { Authorization: 'Bearer ' + env.ABOOK_TOKEN } }) })
const readOnly = conn.tools.filter(t => t.readOnly).map(t => t.name)
check(conn.tools.length > 0, 'the real server lists its tools', conn.tools.length + ' tools, ' + readOnly.length + ' read-only' + (conn.lastError ? ' — ' + conn.lastError : ''))
check(!JSON.stringify(conn).includes(env.ABOOK_TOKEN), 'the token is not returned')
const allow = process.env.TOOLS ? process.env.TOOLS.split(',') : readOnly.slice(0, 12)
const bad = allow.filter(n => !readOnly.includes(n))
if (bad.length) throw new Error('refusing to allow tools that are not read-only: ' + bad.join(', '))
await api('/api/mcp/' + conn.id + '/tools', { method: 'PUT', token: owner, body: JSON.stringify({ allowed: allow }) })
console.log('allowed (read-only only):', allow.join(', '))

const started = Date.now()
const c = await chat(owner, bot.id, QUESTION)
console.log('\nreply (' + ((Date.now() - started) / 1000).toFixed(1) + ' s):\n' + c.content + '\n')
check(c.content.length > 0 && !c.content.trim().startsWith('{'), 'a reply arrived, as text (no raw envelope)')
check((c.toolCalls ?? 0) > 0, 'the model called a tool', 'toolCalls=' + c.toolCalls)

const last = (await api('/api/interactions?botId=' + bot.id + '&take=1', { token: owner }))[0]
const d = await api('/api/interactions/' + last.id, { token: owner })
const calls = d.toolCalls ? JSON.parse(d.toolCalls) : []
for (const t of calls) console.log('  call:', t.tool, t.arguments, '→', t.error ? 'ERROR ' + t.error : t.resultChars + ' chars', t.ms + ' ms')
check(calls.length > 0 && calls.every(t => !t.error), 'every tool call succeeded')
check(!(d.notes || '').includes('EnvelopeInvalid'), 'the final answer was a valid envelope', 'notes: ' + (d.notes || 'none'))
check(!secrets.some(s => (d.requestBody + d.toolCalls + (d.notes || '') + (d.responseContent || '')).includes(s)), 'no secret in the interaction log')
check(!d.failed, 'the turn did not fail', d.failureReason || '')
console.log('tokens: prompt', d.promptTokens, 'completion', d.completionTokens)

console.log(failures === 0 ? '\nMCP LIVE: PASS' : '\nMCP LIVE: ' + failures + ' FAILED')
process.exit(failures === 0 ? 0 : 1)
