// AChat mock Telegram Bot API — enough of api.telegram.org for offline E2E runs of the
// Telegram bridge (docs/telegram.md). Point the app at it with
// ACHAT_Telegram__ApiBaseUrl=http://host.docker.internal:18998
//
// Bot API (POST /bot<token>/<method>, JSON body):
//   getMe, getUpdates (long poll), sendMessage, editMessageText, answerCallbackQuery,
//   sendChatAction, setMyCommands, deleteWebhook
//   Any token "<digits>:<30+ chars>" is a bot with id <digits> and username mock<digits>_bot;
//   a token whose secret starts with "bad" is refused (401).
//
// Test controls (JSON):
//   POST /_message  {token, from:{id, first_name, username?}, text}       → queues a private-chat message update
//   POST /_callback {token, from:{...}, data, message_id}                  → queues a callback_query update
//   POST /_block    {token, chat_id, blocked}                              → sendMessage to that chat answers 403
//   POST /_ratelimit {token, count}                                        → the next <count> sends answer 429 (retry_after 1)
//   GET  /_log?token=…&since=N                                             → recorded calls (seq > since), oldest first
//   POST /_reset                                                           → forget everything
//
// Usage:  node mocktelegram.mjs [port]     (default 18998)

import http from 'node:http'

const PORT = parseInt(process.argv[2] || '18998', 10)

let state
function reset() {
  state = { bots: new Map(), seq: 0, log: [] }
}
reset()

function bot(token) {
  let b = state.bots.get(token)
  if (!b) {
    const id = parseInt(token.split(':')[0], 10)
    b = { id, username: `mock${id}_bot`, updates: [], nextUpdateId: 1, waiters: [], nextMessageId: 1, blocked: new Set(), rateLimit: 0 }
    state.bots.set(token, b)
  }
  return b
}

function record(token, method, body, extra = {}) {
  const entry = { seq: ++state.seq, token, method, ...body, ...extra, at: new Date().toISOString() }
  state.log.push(entry)
  return entry
}

function push(token, update) {
  const b = bot(token)
  update.update_id = b.nextUpdateId++
  b.updates.push(update)
  const waiters = b.waiters.splice(0)
  waiters.forEach(w => w())
  return update.update_id
}

const ok = (res, result) => { res.writeHead(200, { 'content-type': 'application/json' }); res.end(JSON.stringify({ ok: true, result })) }
const fail = (res, code, description, parameters) => {
  res.writeHead(code, { 'content-type': 'application/json' })
  res.end(JSON.stringify({ ok: false, error_code: code, description, ...(parameters ? { parameters } : {}) }))
}

const server = http.createServer((req, res) => {
  let raw = ''
  req.on('data', c => raw += c)
  req.on('end', async () => {
    const url = new URL(req.url, 'http://x')
    let body = {}
    try { body = raw ? JSON.parse(raw) : {} } catch { /* empty */ }

    // ── Test controls ──────────────────────────────────────────────────────────
    if (url.pathname === '/_reset') { reset(); return ok(res, true) }
    if (url.pathname === '/_log') {
      const since = parseInt(url.searchParams.get('since') || '0', 10)
      const token = url.searchParams.get('token')
      return ok(res, state.log.filter(e => e.seq > since && (!token || e.token === token)))
    }
    if (url.pathname === '/_message') {
      const date = Math.floor(Date.now() / 1000)
      const b = bot(body.token)
      const id = push(body.token, {
        message: {
          message_id: b.nextMessageId++, date, text: body.text,
          from: { is_bot: false, ...body.from },
          chat: { id: body.from.id, type: body.chatType || 'private' },
        },
      })
      return ok(res, { update_id: id })
    }
    if (url.pathname === '/_callback') {
      const id = push(body.token, {
        callback_query: {
          id: `cq${Date.now()}${Math.random().toString(16).slice(2, 6)}`,
          from: { is_bot: false, ...body.from },
          data: body.data,
          message: { message_id: body.message_id, date: 0, chat: { id: body.from.id, type: 'private' } },
        },
      })
      return ok(res, { update_id: id })
    }
    if (url.pathname === '/_block') {
      const b = bot(body.token)
      if (body.blocked) b.blocked.add(body.chat_id); else b.blocked.delete(body.chat_id)
      return ok(res, true)
    }
    if (url.pathname === '/_ratelimit') { bot(body.token).rateLimit = body.count || 0; return ok(res, true) }

    // ── Bot API ────────────────────────────────────────────────────────────────
    const m = url.pathname.match(/^\/bot([^/]+)\/(\w+)$/)
    if (!m) return fail(res, 404, 'Not Found')
    const [, token, method] = m
    if (!/^\d+:[A-Za-z0-9_-]{30,}$/.test(token) || token.split(':')[1].startsWith('bad'))
      return fail(res, 401, 'Unauthorized')
    const b = bot(token)

    switch (method) {
      case 'getMe':
        return ok(res, { id: b.id, is_bot: true, first_name: `Mock ${b.id}`, username: b.username })
      case 'getUpdates': {
        const offset = body.offset || 0
        b.updates = b.updates.filter(u => u.update_id >= offset)
        if (b.updates.length === 0 && body.timeout > 0) {
          await new Promise(resolve => {
            const t = setTimeout(resolve, body.timeout * 1000)
            b.waiters.push(() => { clearTimeout(t); resolve() })
          })
        }
        return ok(res, b.updates.filter(u => u.update_id >= offset))
      }
      case 'sendMessage': {
        if (b.rateLimit > 0) { b.rateLimit--; record(token, 'sendMessage:429', body); return fail(res, 429, 'Too Many Requests: retry after 1', { retry_after: 1 }) }
        if (b.blocked.has(body.chat_id)) { record(token, 'sendMessage:403', body); return fail(res, 403, 'Forbidden: bot was blocked by the user') }
        const message_id = b.nextMessageId++
        record(token, 'sendMessage', body, { message_id })
        return ok(res, { message_id, date: Math.floor(Date.now() / 1000), chat: { id: body.chat_id, type: 'private' }, text: body.text })
      }
      case 'editMessageText':
        record(token, 'editMessageText', body)
        return ok(res, true)
      case 'answerCallbackQuery':
      case 'sendChatAction':
      case 'setMyCommands':
      case 'deleteWebhook':
        record(token, method, body)
        return ok(res, true)
      default:
        return fail(res, 404, `Not Found: method ${method}`)
    }
  })
})

server.listen(PORT, () => console.log(`mock telegram on ${PORT}`))
