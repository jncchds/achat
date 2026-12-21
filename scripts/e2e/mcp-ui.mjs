// MCP connections in the browser (docs/mcp-book.md §3): add a connection on the
// Connections page, switch a tool on, then a chat turn shows the tool footer.
// Needs the mocks from mcp.mjs (mock MCP 18997, mock LLM 18999). SHOTS=dir saves screenshots.
//
//   ACHAT_BASE=http://localhost:5001 SHOTS=/tmp/shots node scripts/e2e/mcp-ui.mjs
import { chromium } from 'playwright'

const BASE = process.env.ACHAT_BASE || 'http://localhost:5002'
const MCP_URL = process.env.MCP_URL || 'http://host.docker.internal:18997/mcp'
const SHOTS = process.env.SHOTS
const RUN = Date.now() % 1_000_000

let failures = 0
const check = (ok, label, extra = '') => {
  console.log((ok ? 'PASS  ' : 'FAIL  ') + label + (extra ? ' — ' + extra : ''))
  if (!ok) failures++
}

const browser = await chromium.launch()
const ctx = await browser.newContext({ viewport: { width: 1280, height: 900 } })
const page = await ctx.newPage()
await page.goto(BASE + '/login')
await page.fill('input[autocomplete="username"]', 'admin')
await page.fill('input[autocomplete="current-password"]', 'admin')
await page.click('button[type="submit"]')
await page.waitForURL('**/bots', { timeout: 15000 })
const token = await page.evaluate(() => localStorage.getItem('achat_token'))
const api = async (method, path, body) => {
  const res = await ctx.request[method](BASE + path, { headers: { Authorization: 'Bearer ' + token, 'Content-Type': 'application/json' }, ...(body ? { data: body } : {}) })
  const text = await res.text()
  return text ? JSON.parse(text) : null
}
let preset = (await api('get', '/api/presets')).find(p => p.name === 'Mock')
if (!preset) preset = await api('post', '/api/presets', {
  name: 'Mock', provider: 'OpenAICompatible', baseEndpoint: 'http://host.docker.internal:18999/v1',
  generationModel: 'mock-model', utilityModel: 'mock-model-small', embeddingModel: 'mock-embed' })
const bot = await api('post', '/api/bots', { name: 'UI MCP ' + RUN, presetId: preset.id, corePersona: 'A test bot.' })

// ── the chat links to Connections ────────────────────────────────────────────
await page.goto(BASE + '/bots/' + bot.id)
await page.waitForSelector('.chat-input')
await page.click('a:has-text("Connections")')
await page.waitForURL('**/connections')
check(!!(await page.waitForSelector('text=No connections yet', { timeout: 8000 }).catch(() => null)), 'an empty Connections page explains itself')

// ── add a connection ────────────────────────────────────────────────────────
await page.click('button:has-text("Add connection")')
await page.fill('input[placeholder="Weather"]', 'Weather')
await page.fill('input[placeholder="https://example.com/mcp"]', MCP_URL)
await page.fill('textarea', 'Authorization: Bearer e2e-token')
await page.click('button:has-text("Add and list tools")')
const tool = await page.waitForSelector('label:has(code:text-is("get_weather"))', { timeout: 15000 }).catch(() => null)
check(!!tool, 'the new connection lists its tools')
check(await page.isVisible('text=Headers: Authorization'), 'the header name is shown')
check(!(await page.content()).includes('e2e-token'), 'the header value is not on the page')
check(await page.isVisible('text=may change or delete'), 'the destructive tool is marked')
const box = await page.$('label:has(code:text-is("get_weather")) input[type="checkbox"]')
check(box && !(await box.isChecked()), 'tools start switched off')
await box.click() // controlled: it flips once the server has saved the allow-list
const on = await page.waitForSelector('label:has(code:text-is("get_weather")) input[type="checkbox"]:checked', { timeout: 8000 }).catch(() => null)
check(!!on, 'switching a tool on sticks')
await page.reload()
check(!!(await page.waitForSelector('label:has(code:text-is("get_weather")) input[type="checkbox"]:checked', { timeout: 8000 }).catch(() => null)),
  'and survives a reload')
if (SHOTS) await page.screenshot({ path: SHOTS + '/connections.png', fullPage: true })

// ── a turn that uses it ─────────────────────────────────────────────────────
await page.click('a:has-text("Back to chat")')
await page.waitForSelector('.chat-input')
await page.waitForTimeout(800)
await page.fill('.chat-input', 'Weather in Lisbon? [[tool:get_weather {"city":"Lisbon"}]]')
await page.click('.chat-send')
const reply = await page.waitForSelector('.msg.bot .msg-bubble:has-text("Forecast for Lisbon")', { timeout: 15000 }).catch(() => null)
check(!!reply, 'the reply carries the tool result')
const footer = await page.waitForSelector('text=used 1 tool', { timeout: 8000 }).catch(() => null)
check(!!footer, 'the reply shows "used 1 tool"')
if (SHOTS) await page.screenshot({ path: SHOTS + '/chat-tool.png' })

await browser.close()
console.log(failures === 0 ? '\nMCP UI: PASS' : '\nMCP UI: ' + failures + ' FAILED')
process.exit(failures === 0 ? 0 : 1)
