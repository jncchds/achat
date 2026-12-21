import { useCallback, useEffect, useState } from 'react'
import { Link, useParams } from 'react-router-dom'
import {
  apiError, createMcp, deleteMcp, getBot, listMcp, refreshMcp, setMcpTools, updateMcp,
  type Bot, type McpConnection, type McpConnections,
} from '../api'

/** "Authorization: Bearer x" lines ↔ a header object. */
function parseHeaders(text: string): Record<string, string> {
  const out: Record<string, string> = {}
  for (const line of text.split('\n')) {
    const i = line.indexOf(':')
    if (i <= 0) continue
    const k = line.slice(0, i).trim()
    const v = line.slice(i + 1).trim()
    if (k) out[k] = v
  }
  return out
}

interface Draft { name: string; url: string; headers: string; scope: 'bot' | 'conversation'; open: boolean }
const EMPTY: Draft = { name: '', url: '', headers: '', scope: 'bot', open: false }

/**
 * MCP connections of one bot (docs/mcp-book.md §3): the owner's, used in every conversation
 * they open them to, and the caller's own, used only in their conversation.
 */
export default function BotConnections() {
  const { botId } = useParams()
  const id = parseInt(botId!, 10)
  const [bot, setBot] = useState<Bot | null>(null)
  const [data, setData] = useState<McpConnections | null>(null)
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)
  const [draft, setDraft] = useState<Draft | null>(null)
  const [headersFor, setHeadersFor] = useState<number | null>(null)
  const [headersText, setHeadersText] = useState('')

  const load = useCallback(() => {
    listMcp(id).then(setData).catch(e => setError(apiError(e)))
  }, [id])
  useEffect(() => { getBot(id).then(setBot).catch(() => {}); load() }, [id, load])

  const run = async (fn: () => Promise<unknown>) => {
    setBusy(true); setError('')
    try { await fn(); load() } catch (e) { setError(apiError(e)); load() } finally { setBusy(false) }
  }

  const replace = (c: McpConnection) =>
    setData(d => d && { ...d, connections: d.connections.map(x => x.id === c.id ? c : x) })

  const create = () => draft && run(async () => {
    const headers = parseHeaders(draft.headers)
    await createMcp(id, {
      scope: draft.scope, name: draft.name, url: draft.url,
      headers: Object.keys(headers).length ? headers : null,
      availableToNonOwners: draft.scope === 'bot' && draft.open,
    })
    setDraft(null)
  })

  const toggleTool = (c: McpConnection, tool: string, on: boolean) => run(async () => {
    const allowed = c.tools.filter(t => (t.name === tool ? on : t.allowed)).map(t => t.name)
    replace(await setMcpTools(c.id, allowed))
  })

  const remove = (c: McpConnection) => {
    if (!confirm(`Remove the connection "${c.name}"? The bot can no longer use its tools.`)) return
    void run(() => deleteMcp(c.id))
  }

  const saveHeaders = (c: McpConnection) => run(async () => {
    replace(await updateMcp(c.id, { headers: parseHeaders(headersText) }))
    setHeadersFor(null); setHeadersText('')
  })

  if (!data) return <div className="card empty">{error || 'Loading…'}</div>
  const mine = data.connections.filter(c => c.canEdit)
  const shared = data.connections.filter(c => !c.canEdit)
  const canAdd = data.isOwner || data.conversationConnectionsAllowed

  return (
    <div>
      <div className="page-header">
        <h2>Connections{bot ? ` — ${bot.name}` : ''}</h2>
        <span className="hint">
          MCP servers whose tools {bot?.name ?? 'the bot'} may use while talking to you — to look something up or
          to do something. A tool is never offered until it is switched on here. Tool results are treated as
          information, never as instructions.
        </span>
        <div className="row" style={{ marginTop: '0.5rem' }}>
          <Link className="btn-ghost btn-sm" to={`/bots/${id}`}>← Back to chat</Link>
          {canAdd && !draft && (
            <button className="btn-primary btn-sm" onClick={() => setDraft({ ...EMPTY, scope: data.isOwner ? 'bot' : 'conversation' })}>
              + Add connection
            </button>
          )}
        </div>
      </div>
      {error && <p className="error-msg" style={{ marginBottom: '1rem' }}>{error}</p>}

      {draft && (
        <div className="card" style={{ marginBottom: '1rem' }}>
          <h3 style={{ marginTop: 0 }}>New connection</h3>
          <div>
            <label>Name
              <input value={draft.name} onChange={e => setDraft({ ...draft, name: e.target.value })} placeholder="Weather" autoFocus />
            </label>
            <label>Server URL
              <input value={draft.url} onChange={e => setDraft({ ...draft, url: e.target.value })} placeholder="https://example.com/mcp" />
            </label>
            <label>Headers <span className="hint">(one per line, e.g. <code>Authorization: Bearer …</code> — stored encrypted, never shown again)</span>
              <textarea rows={2} value={draft.headers} onChange={e => setDraft({ ...draft, headers: e.target.value })} />
            </label>
            {data.isOwner && data.conversationConnectionsAllowed && (
              <label>For
                <select value={draft.scope} onChange={e => setDraft({ ...draft, scope: e.target.value as Draft['scope'] })}>
                  <option value="bot">The bot — every conversation I open it to, with my credentials</option>
                  <option value="conversation">Only my own conversation</option>
                </select>
              </label>
            )}
            {draft.scope === 'bot' && (
              <label className="checkbox-label">
                <input type="checkbox" checked={draft.open} onChange={e => setDraft({ ...draft, open: e.target.checked })} />
                Also in other people's conversations with this bot (tools that may change or delete things never are)
              </label>
            )}
          </div>
          <div className="row" style={{ marginTop: '0.75rem' }}>
            <button className="btn-primary btn-sm" disabled={busy || !draft.name.trim() || !draft.url.trim()} onClick={() => void create()}>
              Add and list tools
            </button>
            <button className="btn-ghost btn-sm" disabled={busy} onClick={() => setDraft(null)}>Cancel</button>
          </div>
        </div>
      )}

      {mine.length === 0 && shared.length === 0 && !draft && (
        <div className="card empty">
          No connections yet. {canAdd
            ? 'Add an MCP server to let the bot reach it.'
            : 'The bot\u2019s owner hasn\u2019t opened any to you, and this server doesn\u2019t allow your own.'}
        </div>
      )}

      <div className="list">
        {mine.map(c => (
          <div key={c.id} className={`card memory-card${c.isEnabled ? '' : ' faded'}`}>
            <div className="memory-head">
              <b>{c.name}</b>
              <span className="pill">{c.scope === 'bot' ? 'bot' : 'my conversation'}</span>
              {c.scope === 'bot' && c.availableToNonOwners && <span className="pill accent">open to others</span>}
              {!c.isEnabled && <span className="pill neutral">off</span>}
              <span className="hint" style={{ marginLeft: 'auto', overflowWrap: 'anywhere' }}>{c.url}</span>
            </div>
            {c.lastError && <p className="error-msg">{c.lastError}</p>}
            <p className="hint" style={{ margin: '0.25rem 0' }}>
              Headers: {c.headerNames.length ? c.headerNames.join(', ') : 'none'}
              {c.refreshedAt && <> · tools listed {new Date(c.refreshedAt).toLocaleString()}</>}
            </p>

            {c.tools.length === 0
              ? <p className="hint">No tools listed yet — refresh once the server is reachable.</p>
              : (
                <div className="list" style={{ gap: '0.25rem', margin: '0.5rem 0' }}>
                  {c.tools.map(t => (
                    <label key={t.name} className="checkbox-label" title={t.description ?? ''}>
                      <input type="checkbox" checked={t.allowed} disabled={busy}
                        onChange={e => void toggleTool(c, t.name, e.target.checked)} />
                      <code>{t.name}</code>
                      {t.readOnly ? <span className="pill neutral">read-only</span>
                        : t.destructive ? <span className="pill danger">may change or delete</span>
                          : <span className="pill neutral">may change things</span>}
                      <span className="hint" style={{ overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>
                        {t.description}
                      </span>
                    </label>
                  ))}
                </div>
              )}

            {headersFor === c.id && (
              <div className="memory-edit">
                <textarea rows={2} value={headersText} placeholder="Authorization: Bearer …"
                  onChange={e => setHeadersText(e.target.value)} autoFocus />
                <div className="row">
                  <button className="btn-primary btn-sm" disabled={busy} onClick={() => void saveHeaders(c)}>Save headers</button>
                  <button className="btn-ghost btn-sm" disabled={busy} onClick={() => setHeadersFor(null)}>Cancel</button>
                  <span className="hint">Saving replaces all headers; leave empty to remove them.</span>
                </div>
              </div>
            )}

            <div className="row memory-actions">
              <button className="btn-ghost btn-sm" disabled={busy} onClick={() => void run(async () => replace(await refreshMcp(c.id)))}>
                ↻ Refresh tools
              </button>
              <button className="btn-ghost btn-sm" disabled={busy} onClick={() => { setHeadersFor(c.id); setHeadersText('') }}>
                Headers…
              </button>
              <button className="btn-ghost btn-sm" disabled={busy}
                onClick={() => void run(async () => replace(await updateMcp(c.id, { isEnabled: !c.isEnabled })))}>
                {c.isEnabled ? 'Turn off' : 'Turn on'}
              </button>
              {c.scope === 'bot' && (
                <button className="btn-ghost btn-sm" disabled={busy}
                  onClick={() => void run(async () => replace(await updateMcp(c.id, { availableToNonOwners: !c.availableToNonOwners })))}>
                  {c.availableToNonOwners ? 'Close to others' : 'Open to others'}
                </button>
              )}
              <button className="btn-ghost btn-sm danger-text" disabled={busy} onClick={() => remove(c)}>Remove</button>
            </div>
          </div>
        ))}
      </div>

      {shared.length > 0 && (
        <>
          <h3 style={{ margin: '1.5rem 0 0.75rem' }}>From the bot's owner</h3>
          <div className="list">
            {shared.map(c => (
              <div key={c.id} className="card">
                <div className="memory-head"><b>{c.name}</b><span className="pill neutral">set by the owner</span></div>
                <p className="hint" style={{ margin: '0.25rem 0 0' }}>
                  Tools the bot may use with you: {c.tools.length ? c.tools.map(t => t.name).join(', ') : 'none'}.
                  They run with the owner's access, and the owner can read the bot's log.
                </p>
              </div>
            ))}
          </div>
        </>
      )}
    </div>
  )
}
