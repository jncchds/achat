import { useCallback, useEffect, useState } from 'react'
import {
  apiError, getMyTelegram, startTelegramLink, unlinkTelegram,
  type TelegramAccount, type TelegramLinkStart,
} from '../api'

/**
 * Telegram account link (docs/telegram.md §2.2): a one-time deep link per bot; pressing
 * Start in any one of them links this AChat account to the Telegram account. Linked,
 * the user talks to their bots from Telegram too — one conversation, two windows.
 */
export default function Telegram() {
  const [account, setAccount] = useState<TelegramAccount | null>(null)
  const [pending, setPending] = useState<TelegramLinkStart | null>(null)
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)

  const load = useCallback(() =>
    getMyTelegram().then(a => {
      setAccount(a)
      if (a.linked) setPending(null)
    }).catch(e => setError(apiError(e))), [])
  useEffect(() => { void load() }, [load])

  // While a link is waiting to be used, watch for it to complete.
  useEffect(() => {
    if (!pending) return
    const t = setInterval(() => { void load() }, 3000)
    const stop = setTimeout(() => setPending(null), new Date(pending.expiresAt).getTime() - Date.now())
    return () => { clearInterval(t); clearTimeout(stop) }
  }, [pending, load])

  const link = async () => {
    setBusy(true); setError('')
    try { setPending(await startTelegramLink()) } catch (e) { setError(apiError(e)) } finally { setBusy(false) }
  }

  const unlink = async () => {
    setBusy(true); setError('')
    try { await unlinkTelegram(); await load() } catch (e) { setError(apiError(e)) } finally { setBusy(false) }
  }

  if (!account) {
    return <div>{error ? <p className="error-msg">{error}</p> : <p className="hint">Loading…</p>}</div>
  }

  return (
    <div>
      <div className="page-header">
        <h2>Telegram</h2>
        <span className="hint">Talk to your bots from Telegram — the same conversation as here.</span>
      </div>

      {!account.serverEnabled && (
        <div className="card" style={{ marginBottom: '1rem' }}>
          <p className="hint" style={{ margin: 0 }}>Telegram is turned off on this server.</p>
        </div>
      )}

      <div className="card" style={{ marginBottom: '1rem' }}>
        {account.linked ? (
          <>
            <p style={{ marginTop: 0 }}>
              Linked to <b>{account.telegramName ?? 'your Telegram account'}</b>
              {account.telegramUsername && <> (@{account.telegramUsername})</>}
              {account.linkedAt && <span className="hint"> · since {new Date(account.linkedAt).toLocaleDateString()}</span>}
            </p>
            <button className="btn-ghost btn-sm" onClick={unlink} disabled={busy}>Unlink</button>
          </>
        ) : pending ? (
          <>
            <p style={{ marginTop: 0 }}>
              {pending.links.length > 0
                ? <>Open one of these in Telegram and press <b>Start</b>.</>
                : <>Send this to the AChat bot you were given on Telegram:</>}
              {' '}It works once and expires at {new Date(pending.expiresAt).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}.
            </p>
            {pending.links.length > 0 && (
              <div className="row" style={{ flexWrap: 'wrap', gap: '0.5rem', marginBottom: '0.75rem' }}>
                {pending.links.map(l => (
                  <a key={l.botId} className="btn-primary" href={l.url} target="_blank" rel="noreferrer">
                    Open @{l.username} ({l.botName})
                  </a>
                ))}
              </div>
            )}
            <div className="row" style={{ gap: '0.5rem', alignItems: 'center' }}>
              <code className="mono" style={{ overflowWrap: 'anywhere' }}>{pending.startCommand}</code>
              <button className="btn-ghost btn-sm" onClick={() => { navigator.clipboard?.writeText(pending.startCommand).catch(() => {}) }}>
                Copy
              </button>
            </div>
            {pending.links.length > 0 && (
              <p className="hint">Or send the command above to any AChat bot on Telegram.</p>
            )}
            <p className="hint" style={{ marginBottom: 0 }}>Waiting for Telegram…</p>
          </>
        ) : (
          <>
            <p style={{ marginTop: 0 }}>Your Telegram account is not linked.</p>
            <button className="btn-primary" onClick={link} disabled={busy || !account.serverEnabled}>
              Link Telegram
            </button>
            {account.bots.length === 0 && account.serverEnabled && (
              <p className="hint" style={{ marginBottom: 0 }}>
                None of the bots you can talk to is on Telegram yet. If someone gave you an AChat bot's
                Telegram name, link here, then send that bot <code>/request</code> to ask its creator for access.
              </p>
            )}
          </>
        )}
        {error && <p className="error-msg" style={{ marginBottom: 0 }}>{error}</p>}
      </div>

      {account.bots.length > 0 && (
        <>
          <h3 style={{ marginBottom: '0.5rem' }}>Your bots on Telegram</h3>
          <div className="list-card" style={{ marginBottom: '1rem' }}>
            {account.bots.map(b => (
              <div key={b.botId} className="list-row">
                <div className="list-row-main">
                  <div className="list-row-title">{b.botName}</div>
                  <div className="list-row-meta">@{b.username}</div>
                </div>
                <div className="list-row-actions">
                  {account.linked && <a className="btn-ghost btn-sm" href={b.url} target="_blank" rel="noreferrer">Open in Telegram →</a>}
                </div>
              </div>
            ))}
          </div>
        </>
      )}

      <p className="hint">
        Once linked, messages you write here also appear in Telegram, and the other way round.
        Telegram (the company) carries those conversations. To ask for access to a bot from
        Telegram, send it <code>/request</code>.
      </p>
    </div>
  )
}
