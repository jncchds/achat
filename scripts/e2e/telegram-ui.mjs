// Browser check of the Telegram bridge UI (docs/telegram.md) — two tabs on one bot both
// stream a turn; a turn written in Telegram shows up live, marked "via Telegram"; the
// Telegram page and the bot's Telegram settings render the link. Needs the instance and
// mocks from telegram.mjs (mock Telegram 18998, mock LLM 18999). SHOTS=dir saves screenshots.
import { chromium } from 'playwright'

const BASE = process.env.ACHAT_BASE || 'http://localhost:5002'
const TG = process.env.MOCK_TG || 'http://localhost:18998'
const SHOTS = process.env.SHOTS
const RUN = Date.now() % 1_000_000
const TOKEN = (8_000_000 + RUN) + ':' + 'uiuiuiuiuiuiuiuiuiuiuiuiuiuiui' + RUN
const ME_TG = { id: 900_000 + RUN, first_name: 'Owner', username: 'owner_ui' }

let failures = 0
const check = (ok, label, extra = '') => {
  console.log((ok ? 'PASS  ' : 'FAIL  ') + label + (extra ? ' — ' + extra : ''))
  if (!ok) failures++
}
const tg = async (path, body) => (await (await fetch(TG + path, {
  method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body),
})).json()).result

const browser = await chromium.launch()
const ctx = await browser.newContext({ viewport: { width: 1280, height: 900 } })
const a = await ctx.newPage()
await a.goto(BASE + '/login')
await a.fill('input[autocomplete="username"]', 'admin')
await a.fill('input[autocomplete="current-password"]', 'admin')
await a.click('button[type="submit"]')
await a.waitForURL('**/bots', { timeout: 15000 })
const token = await a.evaluate(() => localStorage.getItem('achat_token'))
const api = async (method, path, body) => {
  const res = await ctx.request[method](BASE + path, { headers: { Authorization: 'Bearer ' + token, 'Content-Type': 'application/json' }, ...(body ? { data: body } : {}) })
  const text = await res.text()
  return text ? JSON.parse(text) : null
}

const preset = (await api('get', '/api/presets')).find(p => p.name === 'Mock')
const bot = await api('post', '/api/bots', { name: 'UI ' + RUN, presetId: preset.id, corePersona: 'A test bot.' })
await api('put', '/api/bots/' + bot.id + '/telegram', { token: TOKEN })
const start = await api('post', '/api/me/telegram/link')
await new Promise(r => setTimeout(r, 2000)) // polling starts
await tg('/_message', { token: TOKEN, from: ME_TG, text: start.startCommand })
await new Promise(r => setTimeout(r, 2000))

// ── two tabs, one conversation ───────────────────────────────────────────────
const b = await ctx.newPage()
await a.goto(BASE + '/bots/' + bot.id)
await b.goto(BASE + '/bots/' + bot.id)
await a.waitForSelector('.chat-input')
await b.waitForSelector('.chat-input')
await a.waitForTimeout(1000)
await a.fill('.chat-input', 'typed in tab A')
await a.click('.chat-send')
const inB = await b.waitForSelector('.msg.user .msg-bubble:has-text("typed in tab A")', { timeout: 8000 }).catch(() => null)
check(!!inB, 'the other tab shows the user turn as it happens')
const replyB = await b.waitForSelector('.msg.bot .msg-bubble:has-text("You said: typed in tab A")', { timeout: 8000 }).catch(() => null)
check(!!replyB, 'the other tab streams the reply')

// ── a Telegram turn appears live ─────────────────────────────────────────────
await a.waitForTimeout(1000)
await tg('/_message', { token: TOKEN, from: ME_TG, text: 'written in telegram' })
const tgTurn = await a.waitForSelector('.msg.user:has-text("written in telegram")', { timeout: 10000 }).catch(() => null)
check(!!tgTurn, 'a Telegram turn shows up live in the open tab')
check(!!tgTurn && (await tgTurn.innerText()).includes('via Telegram'), 'marked "via Telegram"')
const tgReply = await a.waitForSelector('.msg.bot .msg-bubble:has-text("You said: written in telegram")', { timeout: 10000 }).catch(() => null)
check(!!tgReply, 'and its reply streams in')
check(await a.isVisible('a:has-text("Telegram")'), 'the chat offers "Open in Telegram"')
// Tab B was opened last: bring A to the front, or its screenshot is a stale background frame.
if (SHOTS) { await a.bringToFront(); await a.waitForTimeout(300); await a.screenshot({ path: SHOTS + '/chat.png' }) }

// ── after a reload the turn keeps its mark ───────────────────────────────────
await a.reload()
const marked = await a.waitForSelector('.msg.user:has-text("written in telegram") .msg-source', { timeout: 8000 }).catch(() => null)
check(!!marked, 'the "via Telegram" mark survives a reload (from the timeline)')

// ── Telegram page and bot settings ───────────────────────────────────────────
await a.goto(BASE + '/telegram')
const linked = await a.waitForSelector('text=Linked to', { timeout: 8000 }).catch(() => null)
check(!!linked, 'the Telegram page shows the account as linked')
if (SHOTS) await a.screenshot({ path: SHOTS + '/telegram-page.png' })
await a.goto(BASE + '/bots/' + bot.id + '/settings')
const section = await a.waitForSelector('h3:has-text("Telegram")', { timeout: 8000 }).catch(() => null)
check(!!section, 'bot settings have a Telegram section')
check(await a.isVisible('text=@mock' + (8_000_000 + RUN) + '_bot'), 'showing the linked @username')
if (SHOTS) { await section?.scrollIntoViewIfNeeded(); await a.screenshot({ path: SHOTS + '/bot-settings.png' }) }

await api('delete', '/api/bots/' + bot.id + '/telegram')
await api('delete', '/api/bots/' + bot.id)
await browser.close()
console.log(failures === 0 ? 'ALL PASSED' : failures + ' FAILED')
process.exit(failures === 0 ? 0 : 1)
