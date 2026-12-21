// Telegram bridge E2E (docs/telegram.md) against the mock Telegram API (mocktelegram.mjs, 18998)
// and the mock LLM (mockllm.mjs, 18999). Start the throwaway instance with:
//   -e ACHAT_Telegram__ApiBaseUrl=http://host.docker.internal:18998 -e ACHAT_Telegram__PollTimeoutSeconds=1
//   -e ACHAT_Telegram__ReconcileSeconds=1 -e ACHAT_Telegram__SendTickMs=200 --add-host host.docker.internal:host-gateway
// Covers: owner-only bot link (§2.1), deep-link account link (§2.2), the access rule (§1),
// both mirroring directions (§3), refusal while a run is in flight on either side (§4.2),
// /stop, /request + the owner's Approve/Reject buttons and a web decision editing them (§2.3),
// blocked chats, /unlink, and turning the link off.
import { HubConnectionBuilder, LogLevel } from '@microsoft/signalr'

const BASE = process.env.ACHAT_BASE || 'http://localhost:5002'
const TG = process.env.MOCK_TG || 'http://localhost:18998'
const RUN = Date.now() % 1_000_000
const sleep = ms => new Promise(r => setTimeout(r, ms))

let failures = 0
const check = (ok, label, extra = '') => {
  console.log((ok ? '✓' : '✗') + ' ' + label + (extra ? ' — ' + extra : ''))
  if (!ok) failures++
}

async function api(path, opts = {}) {
  const res = await fetch(BASE + path, {
    ...opts,
    headers: { 'Content-Type': 'application/json', ...(opts.headers || {}), ...(opts.token ? { Authorization: 'Bearer ' + opts.token } : {}) },
  })
  const text = await res.text()
  if (!res.ok) { const e = new Error(path + ' → ' + res.status + ': ' + text.slice(0, 300)); e.status = res.status; throw e }
  return text ? JSON.parse(text) : null
}
async function status(path, opts) { try { await api(path, opts); return 200 } catch (e) { return e.status } }

async function tg(path, body) {
  const res = await fetch(TG + path, { method: body ? 'POST' : 'GET', headers: { 'Content-Type': 'application/json' }, body: body ? JSON.stringify(body) : undefined })
  return (await res.json()).result
}

// ── one Telegram bot for this run ────────────────────────────────────────────
const TOKEN = (7_000_000 + RUN) + ':' + 'x'.repeat(10) + 'secretsecretsecretsecret' + RUN
let cursor = 0
const send = (from, text) => tg('/_message', { token: TOKEN, from, text })
/** Waits for a recorded Bot API call after the cursor matching pred; returns it. */
async function waitFor(pred, label, ms = 10000) {
  const t0 = Date.now()
  while (Date.now() - t0 < ms) {
    const log = await tg('/_log?token=' + encodeURIComponent(TOKEN) + '&since=' + cursor)
    const hit = log.find(pred)
    if (hit) { check(true, label); return hit }
    await sleep(150)
  }
  check(false, label, 'timed out')
  return null
}
const sentTo = (chat, re) => e => e.method === 'sendMessage' && e.chat_id === chat && re.test(e.text)
async function mark() { const log = await tg('/_log?token=' + encodeURIComponent(TOKEN) + '&since=0'); cursor = log.length ? log[log.length - 1].seq : cursor }

// ── people ───────────────────────────────────────────────────────────────────
const OWNER_TG = { id: 100_000 + RUN, first_name: 'Owner', username: 'owner_tg' }
const FRIEND_TG = { id: 200_000 + RUN, first_name: 'Friend' }
const FRIEND2_TG = { id: 300_000 + RUN, first_name: 'Second' }
const STRANGER_TG = { id: 400_000 + RUN, first_name: 'Stranger' }

const owner = (await api('/api/auth/login', { method: 'POST', body: JSON.stringify({ username: 'admin', password: 'admin' }) })).token
async function makeUser(name) {
  await api('/api/admin/users', { method: 'POST', token: owner, body: JSON.stringify({ username: name, displayName: name, password: 'pass12345' }) })
  return (await api('/api/auth/login', { method: 'POST', body: JSON.stringify({ username: name, password: 'pass12345' }) })).token
}
const friend = await makeUser('tgf' + RUN)
const friend2 = await makeUser('tgs' + RUN)

let preset = (await api('/api/presets', { token: owner })).find(p => p.name === 'Mock')
if (!preset) preset = await api('/api/presets', { method: 'POST', token: owner, body: JSON.stringify({
  name: 'Mock', provider: 'OpenAICompatible', baseEndpoint: 'http://host.docker.internal:18999/v1',
  generationModel: 'mock-model', utilityModel: 'mock-model-small', embeddingModel: 'mock-embed', temperature: 0.7 }) })
const bot = await api('/api/bots', { method: 'POST', token: owner, body: JSON.stringify({
  name: 'Tele ' + RUN, presetId: preset.id, corePersona: 'A friendly test bot.', greeting: 'Hello there!' }) })
const share = await api('/api/bots/' + bot.id + '/share', { token: owner })

// ── §2.1 bot link: owner only, token checked ─────────────────────────────────
check(await status('/api/bots/' + bot.id + '/telegram', { method: 'PUT', token: friend, body: JSON.stringify({ token: TOKEN }) }) === 404,
  'a non-owner cannot link the bot')
check(await status('/api/bots/' + bot.id + '/telegram', { method: 'PUT', token: owner, body: JSON.stringify({ token: '12345:bad' + 'y'.repeat(30) }) }) === 400,
  'a token Telegram rejects is refused')
const link = await api('/api/bots/' + bot.id + '/telegram', { method: 'PUT', token: owner, body: JSON.stringify({ token: TOKEN }) })
check(link.linked && link.username === 'mock' + (7_000_000 + RUN) + '_bot', 'owner links the bot', '@' + link.username)
check(!JSON.stringify(link).includes('secret'), 'the token is never returned')
await waitFor(e => e.method === 'setMyCommands', 'polling starts (commands set)')

// ── §1 unlinked senders: refused, throttled, nothing persisted ───────────────
await mark()
await send(STRANGER_TG, 'hi there')
await waitFor(sentTo(STRANGER_TG.id, /private/), 'an unlinked sender gets the refusal')
await send(STRANGER_TG, 'hello??')
await sleep(1500)
const again = (await tg('/_log?token=' + encodeURIComponent(TOKEN) + '&since=' + cursor)).filter(sentTo(STRANGER_TG.id, /private/))
check(again.length === 1, 'the refusal is throttled', again.length + ' refusals')

// ── §2.2 account link ────────────────────────────────────────────────────────
async function linkAccount(token, who) {
  const start = await api('/api/me/telegram/link', { method: 'POST', token })
  // A deep link for bots the user can already reach; the start command for any other bot.
  const url = start.links.find(l => l.botId === bot.id)?.url
  const payload = url ? new URL(url).searchParams.get('start') : start.startCommand.replace('/start ', '')
  await mark()
  await send(who, '/start ' + payload)
  return payload
}
const ownerPayload = await linkAccount(owner, OWNER_TG)
check(ownerPayload?.startsWith('lnk_'), 'the deep link carries a one-time token')
await waitFor(sentTo(OWNER_TG.id, /Linked to AChat account/), 'the owner links their Telegram account')
check((await api('/api/me/telegram', { token: owner })).linked, 'the web shows the account as linked')
await mark()
await send(STRANGER_TG, '/start ' + ownerPayload)
await waitFor(sentTo(STRANGER_TG.id, /expired or was already used/), 'a used link token is refused')

// ── web watcher: the owner's open tab ────────────────────────────────────────
const events = []
const conn = new HubConnectionBuilder().withUrl(BASE + '/hubs/chat', { accessTokenFactory: () => owner }).configureLogging(LogLevel.Warning).build()
for (const ev of ['chat.started', 'chat.completed', 'chat.failed', 'chat.stopped']) conn.on(ev, m => { events.push({ ev, m }) })
conn.on('chat.delta', () => {})
conn.on('chat.reasoning', () => {})
await conn.start()
await conn.invoke('ReattachAsync', bot.id)

// ── §3 Telegram → web ────────────────────────────────────────────────────────
await mark()
await send(OWNER_TG, 'hello from telegram')
await waitFor(sentTo(OWNER_TG.id, /You said: hello from telegram/), 'a Telegram message gets the reply in Telegram')
await sleep(300)
const started = events.find(e => e.ev === 'chat.started' && e.m.source === 'Telegram')
check(started?.m.userContent === 'hello from telegram', 'the open web tab sees the Telegram turn start (with its text)')
check(events.some(e => e.ev === 'chat.completed'), 'the open web tab sees the reply complete')
let msgs = await api('/api/bots/' + bot.id + '/messages', { token: owner })
check(msgs.some(m => m.role === 'User' && m.source === 'Telegram' && m.content === 'hello from telegram'), 'the timeline stores the turn as from Telegram')
const typing = (await tg('/_log?token=' + encodeURIComponent(TOKEN) + '&since=' + cursor)).some(e => e.method === 'sendChatAction')
check(typing, 'Telegram shows "typing…" while the bot works')

// ── §3 web → Telegram: echo then reply, in order ─────────────────────────────
await mark()
await conn.invoke('SendAsync', bot.id, 'hello from the web')
const echo = await waitFor(sentTo(OWNER_TG.id, /You \(web\)[\s\S]*hello from the web/), 'a web message is echoed into Telegram')
const reply = await waitFor(sentTo(OWNER_TG.id, /You said: hello from the web/), 'the reply to a web message reaches Telegram')
check(echo && reply && echo.seq < reply.seq, 'the echo comes before the reply')

// ── §4.2 one run per (bot, user), refused the same way on both sides ─────────
await mark()
await send(OWNER_TG, 'tell me a long story [[slow]] ' + 'la '.repeat(30))
await sleep(1500)
let webRefusal = ''
try { await conn.invoke('SendAsync', bot.id, 'me too') } catch (e) { webRefusal = e.message }
check(/already working on a reply/.test(webRefusal), 'a web send during a Telegram turn is refused', webRefusal.slice(-80))
await send(OWNER_TG, 'and another thing')
await waitFor(sentTo(OWNER_TG.id, /already working on a reply/), 'a Telegram message during a run is refused with the same words')
await send(OWNER_TG, '/stop')
await waitFor(sentTo(OWNER_TG.id, /\(stopped\)/), '/stop stops the run; the partial reaches Telegram marked stopped')

// ── §1 + §2.3 a linked user without access; /request; owner approves in Telegram ─
await sleep(500)
await linkAccount(friend, FRIEND_TG)
await waitFor(sentTo(FRIEND_TG.id, /Send \/request/), 'a linked user without access is told to /request')
await mark()
await send(FRIEND_TG, 'hello?')
await waitFor(sentTo(FRIEND_TG.id, /don't have access/), 'their messages are refused, not answered')
await mark()
await send(FRIEND_TG, '/request')
await waitFor(sentTo(FRIEND_TG.id, /Request sent to/), '/request confirms')
const ask = await waitFor(e => e.method === 'sendMessage' && e.chat_id === OWNER_TG.id && /asks to talk to/.test(e.text), 'the owner gets the request in Telegram')
const buttons = ask?.reply_markup?.inline_keyboard?.[0] ?? []
check(buttons.length === 2 && /^ar:\d+:a$/.test(buttons[0].callback_data), 'with Approve / Reject buttons', buttons.map(b => b.callback_data).join(' '))
await mark()
await send(FRIEND_TG, '/request')
await waitFor(sentTo(FRIEND_TG.id, /waiting for/), 'a second /request says it is still waiting')

await mark()
await tg('/_callback', { token: TOKEN, from: FRIEND_TG, data: buttons[0].callback_data, message_id: ask.message_id })
const denied = await waitFor(e => e.method === 'answerCallbackQuery', 'a button pressed by someone else is answered')
check(/Not allowed/.test(denied?.text ?? ''), 'a button pressed by someone other than the owner does nothing', denied?.text)
await mark()
await tg('/_callback', { token: TOKEN, from: OWNER_TG, data: buttons[0].callback_data, message_id: ask.message_id })
const answered = await waitFor(e => e.method === 'answerCallbackQuery', 'the owner\'s tap is answered')
check(/Approved/.test(answered?.text ?? ''), 'the owner approves from Telegram', answered?.text)
const edited = await waitFor(e => e.method === 'editMessageText' && e.message_id === ask.message_id, 'the request message is updated')
check(/Approved/.test(edited?.text ?? '') && (edited?.reply_markup?.inline_keyboard?.length ?? 0) === 0, 'it shows the outcome and loses its buttons')
await waitFor(sentTo(FRIEND_TG.id, /approved your request/), 'the requester is told in Telegram')
await mark()
await send(FRIEND_TG, 'thanks, hi!')
await waitFor(sentTo(FRIEND_TG.id, /You said: thanks, hi!/), 'the approved user can now chat from Telegram')

// ── §2.3 a request decided on the web updates the owner's Telegram message ───
await linkAccount(friend2, FRIEND2_TG)
await waitFor(sentTo(FRIEND2_TG.id, /Send \/request/), 'a second user links')
await api('/api/access/request', { method: 'POST', token: friend2, body: JSON.stringify({ code: share.inviteCode }) })
const ask2 = await waitFor(e => e.method === 'sendMessage' && e.chat_id === OWNER_TG.id && /asks to talk to[\s\S]*invite code/.test(e.text), 'a web (invite code) request also reaches the owner in Telegram')
const pending = (await api('/api/bots/' + bot.id + '/share', { token: owner })).requests.find(r => r.requesterUsername === 'tgs' + RUN)
await mark()
await api('/api/bots/' + bot.id + '/share/requests/' + pending.id + '/reject', { method: 'POST', token: owner })
const edited2 = await waitFor(e => e.method === 'editMessageText' && e.message_id === ask2?.message_id, 'a web decision edits the Telegram message')
check(/Rejected/.test(edited2?.text ?? ''), 'it shows Rejected')
await waitFor(sentTo(FRIEND2_TG.id, /declined/), 'the requester is told it was declined')

// ── §3.3 blocked chats ──────────────────────────────────────────────────────
await tg('/_block', { token: TOKEN, chat_id: OWNER_TG.id, blocked: true })
await mark()
await conn.invoke('SendAsync', bot.id, 'are you there')
await waitFor(e => e.method === 'sendMessage:403' && e.chat_id === OWNER_TG.id, 'a blocked chat answers 403')
await sleep(1500)
await mark()
await conn.invoke('SendAsync', bot.id, 'still blocked?')
await sleep(2500)
const afterBlock = (await tg('/_log?token=' + encodeURIComponent(TOKEN) + '&since=' + cursor)).filter(e => e.chat_id === OWNER_TG.id && e.method.startsWith('sendMessage'))
check(afterBlock.length === 0, 'nothing more is sent to a chat that blocked the bot', afterBlock.length + ' sends')
await tg('/_block', { token: TOKEN, chat_id: OWNER_TG.id, blocked: false })
await mark()
await send(OWNER_TG, 'back again')
await waitFor(sentTo(OWNER_TG.id, /You said: back again/), 'writing again lifts the block')

// ── /unlink ─────────────────────────────────────────────────────────────────
await mark()
await send(FRIEND_TG, '/unlink')
await waitFor(sentTo(FRIEND_TG.id, /Unlinked/), '/unlink unlinks')
check(!(await api('/api/me/telegram', { token: friend })).linked, 'the web shows the account as unlinked')
await send(FRIEND_TG, 'hello again')
await waitFor(sentTo(FRIEND_TG.id, /private/), 'an unlinked account is refused again')

// ── turning the link off stops the bot ───────────────────────────────────────
await api('/api/bots/' + bot.id + '/telegram', { method: 'PUT', token: owner, body: JSON.stringify({ enabled: false }) })
await sleep(2500)
await mark()
await send(OWNER_TG, 'anyone?')
await sleep(3000)
const off = (await tg('/_log?token=' + encodeURIComponent(TOKEN) + '&since=' + cursor)).filter(e => e.method === 'sendMessage')
check(off.length === 0, 'a turned-off link answers nothing', off.length + ' sends')
await api('/api/bots/' + bot.id + '/telegram', { method: 'DELETE', token: owner })
check(!(await api('/api/bots/' + bot.id + '/telegram', { token: owner })).linked, 'the owner disconnects the bot')

await conn.stop()
console.log(failures === 0 ? '\nTELEGRAM E2E: PASS' : '\nTELEGRAM E2E: FAIL (' + failures + ')')
process.exit(failures === 0 ? 0 : 1)
