import { useCallback, useEffect, useRef, useState } from 'react'
import { Link, useParams } from 'react-router-dom'
import { HubConnectionBuilder, LogLevel, type HubConnection } from '@microsoft/signalr'
import { apiError, getBot, getMessages, getMood, getToken, type Bot, type Message, type MessageSource } from '../api'
import Avatar from '../components/Avatar'
import { useAuth } from '../hooks/useAuth'

interface UiMsg {
  key: string
  role: 'User' | 'Assistant'
  content: string
  reasoning: string
  complete: boolean
  error?: string
  streaming?: boolean
  at: string
  /** Memory ids this reply leaned on (§5.6) — shown as a link to the memories page. */
  recalled?: number[]
  /** Memories the bot chose to keep from this exchange (§4.7). */
  remembered?: number
  /** Trait changes the bot made this turn — creator only (§4.7). */
  traitChanges?: { added: string[]; retired: string[] }
  /** Where a user turn was written (web or Telegram). */
  source?: MessageSource
  /** The MCP tool being called right now, while streaming (docs/mcp-book.md §3.3). */
  tool?: string
  /** How many MCP tool calls the turn made. */
  toolCalls?: number
}

function toUiMsg(m: Message): UiMsg {
  return {
    key: `m${m.id}`,
    role: m.role === 'User' ? 'User' : 'Assistant',
    content: m.content,
    reasoning: m.reasoning ?? '',
    complete: m.isComplete,
    at: m.createdAt,
    recalled: [],
    source: m.source,
  }
}

export default function Chat() {
  const { botId } = useParams()
  const id = parseInt(botId ?? '0', 10)
  const { user } = useAuth()
  const [bot, setBot] = useState<Bot | null>(null)
  const [msgs, setMsgs] = useState<UiMsg[]>([])
  const [input, setInput] = useState('')
  const [busy, setBusy] = useState(false)
  const [loadError, setLoadError] = useState('')
  const [mood, setMood] = useState<string | null>(null)
  const scrollRef = useRef<HTMLDivElement>(null)
  const connRef = useRef<HubConnection | null>(null)
  const streamingKey = useRef<string | null>(null)

  // ── Load bot + history ───────────────────────────────────────────────────────
  const historyReady = useRef<Promise<void> | null>(null)
  useEffect(() => {
    let live = true
    const p = (async () => {
      const b = await getBot(id)
      if (!live) return
      setBot(b)
      getMood(id).then(m => { if (live) setMood(m.mood) }).catch(() => {})
      const ms = await getMessages(id)
      if (!live) return
      // Greeting: if the timeline is empty and the bot has a greeting, show it.
      if (ms.length === 0 && b.greeting) {
        setMsgs([{ key: 'greeting', role: 'Assistant', content: b.greeting, reasoning: '', complete: true, at: new Date().toISOString() }])
        return
      }
      setMsgs(ms.map(toUiMsg))
    })()
    historyReady.current = p
    p.catch(e => { if (live) setLoadError(apiError(e)) })
    return () => { live = false }
  }, [id])

  // ── SignalR connection (one per page lifetime) ──────────────────────────────
  useEffect(() => {
    const conn = new HubConnectionBuilder()
      .withUrl('/hubs/chat', { accessTokenFactory: () => getToken() || '' })
      .configureLogging(LogLevel.Warning)
      .withAutomaticReconnect()
      .build()

    // A run this tab didn't start — another tab, or a message sent in Telegram:
    // show the user's turn (fresh turns only) and adopt the stream that follows.
    conn.on('chat.started', (m: { retry: boolean; source: MessageSource; userContent?: string | null; createdAt: string }) => {
      if (streamingKey.current) return // our own run — the bubble is already there
      const key = `a${Date.now()}`
      streamingKey.current = key
      setBusy(true)
      setMsgs(prev => [
        ...prev.filter(p => p.key !== 'greeting'),
        ...(!m.retry && m.userContent
          ? [{ key: `u${Date.now()}`, role: 'User' as const, content: m.userContent, reasoning: '', complete: true, at: m.createdAt, source: m.source }]
          : []),
        { key, role: 'Assistant', content: '', reasoning: '', complete: false, streaming: true, at: m.createdAt },
      ])
    })
    conn.on('chat.delta', (m: { delta: string }) => {
      patchStreaming(d => ({ ...d, content: d.content + m.delta }))
    })
    conn.on('chat.reasoning', (m: { delta: string }) => {
      patchStreaming(d => ({ ...d, reasoning: d.reasoning + m.delta }))
    })
    conn.on('chat.tool', (m: { tool: string; connection?: string | null }) => {
      patchStreaming(d => ({ ...d, tool: m.connection ? `${m.connection} · ${m.tool}` : m.tool }))
    })
    // Refresh from the server so ids / partials are canonical (keep the recalled ids
    // — the history endpoint doesn't carry them).
    const refresh = () =>
      getMessages(id).then(ms => {
        const server = ms.map(toUiMsg)
        setMsgs(prev => {
          const last = prev[prev.length - 1]
          if (last && server.length > 0) {
            const tail = server[server.length - 1]
            if (last.recalled && last.recalled.length > 0) tail.recalled = last.recalled
            if (last.remembered) tail.remembered = last.remembered
            if (last.traitChanges) tail.traitChanges = last.traitChanges
            if (last.toolCalls) tail.toolCalls = last.toolCalls
          }
          return server.length ? server : prev
        })
      }).catch(() => {})

    conn.on('chat.completed', (m: { recalledMemoryIds?: number[]; mood?: string | null; remembered?: number; traitChanges?: { added: string[]; retired: string[] } | null; toolCalls?: number }) => {
      const recalled = m?.recalledMemoryIds ?? []
      if (m && 'mood' in m) setMood(m.mood ?? null)
      patchStreaming(d => ({ ...d, streaming: false, complete: true, recalled, remembered: m?.remembered ?? 0, traitChanges: m?.traitChanges ?? undefined, tool: undefined, toolCalls: m?.toolCalls ?? 0 }))
      streamingKey.current = null
      setBusy(false)
      refresh()
    })
    conn.on('chat.stopped', () => {
      patchStreaming(d => ({ ...d, streaming: false, complete: false }))
      streamingKey.current = null
      setBusy(false)
      refresh()
    })
    conn.on('chat.failed', (m: { message: string }) => {
      patchStreaming(d => ({ ...d, streaming: false, complete: false, error: m.message }))
      streamingKey.current = null
      setBusy(false)
      getMessages(id).then(ms => {
        const server = ms.map(toUiMsg) as UiMsg[]
        // Keep the client-side error note if the server has no newer assistant turn.
        setMsgs(prev => {
          const failed = prev.find(p => p.error)
          if (failed && (server.length === 0 || server[server.length - 1].role !== 'Assistant' || !server[server.length - 1].content)) {
            return [...server, { ...failed, streaming: false }]
          }
          return server.length ? server : prev
        })
      }).catch(() => {})
    })

    // The bot may still be working when the page loads (or the transport
    // reconnects) — generation outlives the browser (§4.2). Adopt the stream
    // and show what has already arrived; the tail will keep flowing.
    const reattach = async () => {
      if (conn.state !== 'Connected') return
      let state: { userMessageId: number | null; content: string; reasoning: string } | null
      try { state = await conn.invoke('ReattachAsync', id) } catch { return }
      if (!state) return
      // Don't let the re-attach bubble be clobbered by a still-loading history.
      if (historyReady.current) await historyReady.current.catch(() => {})
      const key = `a${Date.now()}`
      streamingKey.current = key
      setBusy(true)
      setMsgs(prev => [
        ...prev,
        { key, role: 'Assistant', content: state!.content, reasoning: state!.reasoning, complete: false, streaming: true, at: new Date().toISOString() },
      ])
    }
    conn.onreconnected(() => { void reattach() })

    conn.start().then(() => { void reattach() }).catch(() => { /* surface on send */ })
    connRef.current = conn
    return () => { conn.stop().catch(() => {}) }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [id])

  const patchStreaming = (fn: (m: UiMsg) => UiMsg) => {
    // Read the key now: React runs the updater later, after the handler has cleared it.
    const key = streamingKey.current
    setMsgs(prev => {
      if (!key) return prev
      return prev.map(m => m.key === key ? fn(m) : m)
    })
  }

  // ── Auto-scroll ──────────────────────────────────────────────────────────────
  useEffect(() => {
    const el = scrollRef.current
    if (el) el.scrollTop = el.scrollHeight
  }, [msgs])

  // ── Send ─────────────────────────────────────────────────────────────────────
  const send = useCallback(async () => {
    const text = input.trim()
    if (!text || busy) return
    const conn = connRef.current
    if (!conn) { setLoadError('Chat transport not ready.'); return }
    if (conn.state !== 'Connected') {
      try { await conn.start() } catch (e) { setLoadError(apiError(e)); return }
    }
    setInput('')
    setBusy(true)
    const userKey = `u${Date.now()}`
    const assistantKey = `a${Date.now()}`
    streamingKey.current = assistantKey
    const assistantMsg: UiMsg = { key: assistantKey, role: 'Assistant', content: '', reasoning: '', complete: false, streaming: true, at: new Date().toISOString() }
    setMsgs(prev => [
      ...prev,
      { key: userKey, role: 'User', content: text, reasoning: '', complete: true, at: new Date().toISOString() },
      assistantMsg,
    ])
    try {
      await conn.invoke('SendAsync', id, text)
    } catch (e) {
      patchStreaming(d => ({ ...d, streaming: false, complete: false, error: (e as Error).message }))
      setBusy(false)
      streamingKey.current = null
    }
  }, [input, busy, id])

  const stop = useCallback(async () => {
    try { await connRef.current?.invoke('StopAsync', id) } catch { /* ignore */ }
  }, [id])

  // ── Try again (§12b) — re-run the last turn that has no complete reply ────────
  const retryLast = useCallback(async () => {
    if (busy) return
    const conn = connRef.current
    if (!conn) { setLoadError('Chat transport not ready.'); return }
    if (conn.state !== 'Connected') {
      try { await conn.start() } catch (e) { setLoadError(apiError(e)); return }
    }
    setBusy(true)
    const assistantKey = `a${Date.now()}`
    streamingKey.current = assistantKey
    const assistantMsg: UiMsg = { key: assistantKey, role: 'Assistant', content: '', reasoning: '', complete: false, streaming: true, at: new Date().toISOString() }
    setMsgs(prev => [...prev, assistantMsg])
    try {
      await conn.invoke('RetryLastAsync', id)
    } catch (e) {
      patchStreaming(d => ({ ...d, streaming: false, complete: false, error: (e as Error).message }))
      setBusy(false)
      streamingKey.current = null
    }
  }, [busy, id])

  if (loadError && !bot) {
    return <div className="chat-wrap"><p className="error-msg">{loadError}</p></div>
  }
  if (!bot) {
    return <div className="chat-wrap"><p className="hint">Loading…</p></div>
  }

  // "Try again" is offered only on the last message, when it's an unfinished
  // assistant turn — that's what a retry re-runs (§12b).
  const lastKey = msgs.length > 0 ? msgs[msgs.length - 1].key : null

  return (
    <div className="chat-wrap">
      <div className="chat-toolbar">
        <span className="hint">{bot.name}</span>
        {mood && <span className="chat-mood" title="How they feel right now">{mood}</span>}
        {bot.telegramUsername && (
          <a href={`https://t.me/${bot.telegramUsername}`} target="_blank" rel="noreferrer" className="btn-ghost btn-sm"
            title="The same conversation, in Telegram (link your account under Telegram first)">✈ Telegram</a>
        )}
        <Link to={`/bots/${id}/memories`} className="btn-ghost btn-sm">🧠 Memories</Link>
        <Link to={`/bots/${id}/settings`} className="btn-ghost btn-sm">⚙️ Personality</Link>
        <Link to={`/bots/${id}/connections`} className="btn-ghost btn-sm">🔌 Connections</Link>
      </div>
      <div className="chat-scroll" ref={scrollRef}>
        {msgs.map(m => (
          <div key={m.key} className={`msg ${m.role === 'User' ? 'user' : 'bot'}`}>
            <div className="msg-head">
              {m.role === 'Assistant'
                ? <><Avatar name={bot.name} url={bot.avatarUrl} size="sm" /> {bot.name}</>
                : <>{user?.displayName ?? 'you'} · {new Date(m.at).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}
                    {m.source === 'Telegram' && <span className="msg-source" title="Sent from Telegram"> · via Telegram</span>}</>}
            </div>
            <div className="msg-bubble">
              {m.role === 'Assistant' && m.streaming && m.content === '' && m.reasoning === '' && (
                <span className="typing"><i /><i /><i /></span>
              )}
              {m.content}{m.streaming && m.content !== '' && <span className="cursor" />}
            </div>
            {m.streaming && m.tool && m.content === '' && (
              <span className="msg-recalled" aria-live="polite">🔌 looking at {m.tool}…</span>
            )}
            {m.role === 'Assistant' && !m.streaming && (m.toolCalls ?? 0) > 0 && (
              <span className="msg-recalled" title="See the interaction log for what was called">
                🔌 used {m.toolCalls} {m.toolCalls === 1 ? 'tool' : 'tools'}
              </span>
            )}
            {m.reasoning !== '' && (
              <details className="msg-reason">
                <summary>thinking{m.reasoning.length > 200 ? ` (${m.reasoning.length})` : ''}</summary>
                <div className="msg-reason-body">{m.reasoning}</div>
              </details>
            )}
            {m.role === 'Assistant' && (m.recalled?.length ?? 0) > 0 && (
              <Link to={`/bots/${id}/memories`} className="msg-recalled">
                🧠 remembered {m.recalled!.length} {m.recalled!.length === 1 ? 'thing' : 'things'} from your conversations — see what’s on file
              </Link>
            )}
            {m.role === 'Assistant' && (m.remembered ?? 0) > 0 && (
              <Link to={`/bots/${id}/memories`} className="msg-recalled">
                📝 noted {m.remembered} {m.remembered === 1 ? 'thing' : 'things'} to remember — see what’s on file
              </Link>
            )}
            {m.role === 'Assistant' && m.traitChanges && (
              <Link to={`/bots/${id}/settings`} className="msg-recalled"
                title={[...m.traitChanges.added.map(t => '+ ' + t), ...m.traitChanges.retired.map(t => '− ' + t)].join('\n')}>
                🌱 changed how they see themselves — see personality
              </Link>
            )}
            {!m.complete && m.error && <span className="msg-error">{m.error}</span>}
            {m.role === 'Assistant' && !m.complete && m.key === lastKey && !busy && (
              <div style={{ marginTop: '0.5rem' }}>
                <button className="btn-ghost btn-sm" onClick={retryLast} aria-label="Try again — re-run this turn">
                  ↻ Try again
                </button>
              </div>
            )}
          </div>
        ))}
      </div>

      <div className="chat-input-bar">
        <textarea
          className="chat-input"
          rows={1}
          value={input}
          placeholder={`Message ${bot.name}…`}
          onChange={e => setInput(e.target.value)}
          onKeyDown={e => {
            if (e.key === 'Enter' && !e.shiftKey) {
              e.preventDefault()
              send()
            }
          }}
        />
        {busy
          ? <button className="btn-danger chat-send" onClick={stop}>Stop</button>
          : <button className="chat-send" onClick={send} disabled={!input.trim()}>Send</button>}
      </div>
    </div>
  )
}
