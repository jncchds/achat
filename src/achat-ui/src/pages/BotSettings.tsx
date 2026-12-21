import { useCallback, useEffect, useState } from 'react'
import { Link, useParams } from 'react-router-dom'
import {
  addDirective, apiError, approveRequest, deleteDirective, addTrait, editTrait, retireTrait, getBot,
  getBotShare, getBotUsage, getBotTelegram, setBotTelegram, removeBotTelegram, listDirectives, listPersonaVersions, regenerateInvite,
  rejectRequest, revertPersona, revokeAccess, updateBot, updateBotSettings, updateDirective,
  type Trait, type Bot, type BotShare, type BotUsage, type Directive, type PersonaVersion, type TelegramBotLink,
} from '../api'

const SOURCE_LABEL: Record<string, { text: string; cls: string }> = {
  Initial: { text: 'initial', cls: 'pill' },
  Evolution: { text: 'evolved (legacy)', cls: 'pill accent' },
  BotTurn: { text: 'by them, in chat', cls: 'pill accent' },
  Consolidation: { text: 'consolidated', cls: 'pill' },
  UserEdited: { text: 'edited by you', cls: 'pill accent' },
  Revert: { text: 'revert', cls: 'pill' },
}

// ── Sharing (§2.5) — owner-only: invite code, members, approval queue ────────
function MemberRow({ label, sub, tag, since, action }: {
  label: string; sub?: string; tag?: string; since?: string; action?: React.ReactNode
}) {
  return (
    <div className="row" style={{ padding: '0.4rem 0', alignItems: 'center' }}>
      <div style={{ flex: 1 }}>
        <b>{label}</b>{sub && <span className="hint"> ({sub})</span>}
        {tag && <span className="pill" style={{ marginLeft: '0.5rem' }}>{tag}</span>}
        {since && <span className="hint"> · since {since}</span>}
      </div>
      {action}
    </div>
  )
}

// ── Telegram (docs/telegram.md §2.1) — owner-only: link this bot to a Telegram bot ─
function TelegramSection({ bot }: { bot: number }) {
  const [link, setLink] = useState<TelegramBotLink | null>(null)
  const [token, setToken] = useState('')
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)

  const load = useCallback(() => {
    getBotTelegram(bot).then(setLink).catch(e => setError(apiError(e)))
  }, [bot])
  useEffect(() => { load() }, [load])

  const run = async (fn: () => Promise<unknown>) => {
    setBusy(true); setError('')
    try { await fn(); setToken(''); load() } catch (e) { setError(apiError(e)) } finally { setBusy(false) }
  }

  if (!link) return null

  return (
    <div className="card" style={{ marginTop: '1.5rem' }}>
      <h3 style={{ marginTop: 0 }}>Telegram</h3>
      <p className="hint">
        Connect this bot to a Telegram bot of its own (create one with @BotFather and paste its token).
        People who linked their Telegram account and can talk to this bot then chat with it there too —
        the same conversation as on the web. Unlinked Telegram users get a polite refusal; access requests
        reach you in Telegram with Approve / Reject buttons once you've started the bot yourself.
      </p>
      {!link.serverEnabled && <p className="hint">Telegram is turned off on this server.</p>}
      {error && <p className="error-msg" role="alert">{error}</p>}

      {link.linked && (
        <div className="row" style={{ gap: '0.75rem', alignItems: 'center', marginBottom: '1rem', flexWrap: 'wrap' }}>
          <a href={link.url ?? '#'} target="_blank" rel="noreferrer"><b>@{link.username}</b></a>
          {link.enabled
            ? <span className="pill accent">on</span>
            : <span className="pill">off</span>}
          <button className="btn-ghost btn-sm" disabled={busy || !link.serverEnabled}
            onClick={() => run(() => setBotTelegram(bot, { enabled: !link.enabled }))}>
            {link.enabled ? 'Turn off' : 'Turn on'}
          </button>
          <button className="btn-ghost btn-sm" disabled={busy}
            onClick={() => run(() => removeBotTelegram(bot))}>
            Disconnect
          </button>
        </div>
      )}
      {link.linked && link.lastError && (
        <p className="error-msg">
          {link.lastError}
          {link.lastErrorAt && <span className="hint"> · {new Date(link.lastErrorAt).toLocaleString()}</span>}
        </p>
      )}

      <form className="row" style={{ alignItems: 'flex-end', gap: '0.75rem' }}
        onSubmit={e => { e.preventDefault(); if (token.trim()) void run(() => setBotTelegram(bot, { token: token.trim() })) }}>
        <label style={{ flex: 1 }}>{link.linked ? 'Replace the token' : 'Bot token from @BotFather'}
          <input type="password" autoComplete="off" value={token} onChange={e => setToken(e.target.value)}
            placeholder={link.linked ? 'leave empty to keep the current token' : '123456789:ABC…'} />
        </label>
        <button className="btn-primary" disabled={busy || !token.trim() || !link.serverEnabled}>
          {busy ? 'Checking…' : link.linked ? 'Replace' : 'Connect'}
        </button>
      </form>
    </div>
  )
}

// ── Usage & controls (§12a, §2.5) — owner-only: kill switch, quota, usage ─────

function Stat({ label, value }: { label: string; value: number }) {
  return (
    <div>
      <div className="mono" style={{ fontSize: '1.3rem', fontWeight: 600 }}>{value.toLocaleString()}</div>
      <div className="hint">{label}</div>
    </div>
  )
}

function UsageSection({ bot }: { bot: number }) {
  const [usage, setUsage] = useState<BotUsage | null>(null)
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)
  const [quota, setQuota] = useState('')

  const load = useCallback(() => {
    getBotUsage(bot).then(u => {
      setUsage(u)
      setQuota(u.maxInteractions ? String(u.maxInteractions) : '')
    }).catch(e => setError(apiError(e)))
  }, [bot])
  useEffect(() => { load() }, [load])

  const toggleSuspend = async () => {
    if (!usage) return
    setBusy(true); setError('')
    try {
      await updateBotSettings(bot, { suspended: !usage.suspended })
      load()
    } catch (e) { setError(apiError(e)); load() } finally { setBusy(false) }
  }

  const saveQuota = async (e: React.FormEvent) => {
    e.preventDefault()
    const n = quota.trim() === '' ? 0 : Number(quota)
    if (!Number.isInteger(n) || n < 0) { setError('Quota must be 0 (unlimited) or a positive whole number.'); return }
    setBusy(true); setError('')
    try {
      await updateBotSettings(bot, { maxInteractions: n })
      load()
    } catch (e) { setError(apiError(e)) } finally { setBusy(false) }
  }

  if (!usage) {
    return (
      <div className="card" style={{ marginTop: '1.5rem' }}>
        <h3 style={{ marginTop: 0 }}>Usage &amp; controls</h3>
        <p className="hint">Loading…</p>
      </div>
    )
  }

  return (
    <div className="card" style={{ marginTop: '1.5rem' }}>
      <h3 style={{ marginTop: 0 }}>Usage &amp; controls</h3>
      <p className="hint">
        This bot runs on <b>your</b> key — see exactly how much is being used, by whom, and put it
        on pause whenever you need to (§2.5).
      </p>
      {error && <p className="error-msg" role="alert">{error}</p>}

      <div className="row" style={{ gap: '0.75rem', alignItems: 'center', marginBottom: '1rem' }}>
        <button
          className={usage.suspended ? 'btn-danger' : 'btn-ghost'}
          onClick={toggleSuspend}
          disabled={busy}
          aria-pressed={usage.suspended}
        >
          {usage.suspended ? 'Unpause this bot' : 'Pause this bot (kill switch)'}
        </button>
        {usage.suspended && <span className="pill danger">paused — not responding, no key spend</span>}
      </div>

      <form onSubmit={saveQuota} className="row" style={{ alignItems: 'flex-end', gap: '0.75rem', marginBottom: '1rem' }}>
        <label style={{ flex: '0 1 12rem' }}>Interaction quota <span className="hint">(0 = unlimited)</span>
          <input value={quota} onChange={e => setQuota(e.target.value)} inputMode="numeric" placeholder="unlimited" />
        </label>
        <button className="btn-primary" disabled={busy}>{busy ? 'Saving…' : 'Save quota'}</button>
        <span className="hint">{usage.interactions} / {usage.maxInteractions ?? '∞'} used</span>
      </form>

      <div className="row" style={{ gap: '2rem', marginBottom: '1.25rem' }}>
        <Stat label="Interactions" value={usage.interactions} />
        <Stat label="Prompt tokens" value={usage.promptTokens} />
        <Stat label="Completion tokens" value={usage.completionTokens} />
        <Stat label="Total tokens" value={usage.totalTokens} />
      </div>

      <h3 style={{ margin: '0 0 0.5rem' }}>By user</h3>
      <div className="table-wrap">
        <table className="data">
          <thead>
            <tr>
              <th>User</th>
              <th>Interactions</th>
              <th>Prompt tokens</th>
              <th>Completion tokens</th>
            </tr>
          </thead>
          <tbody>
            {usage.byUser.map(u => (
              <tr key={u.userId}>
                <td>{u.displayName}{u.isOwner ? ' (you)' : ''}</td>
                <td>{u.interactions}</td>
                <td>{u.promptTokens.toLocaleString()}</td>
                <td>{u.completionTokens.toLocaleString()}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </div>
  )
}

function SharingSection({ bot, name }: { bot: number; name: string }) {
  const [share, setShare] = useState<BotShare | null>(null)
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)
  const [copied, setCopied] = useState(false)

  const load = useCallback(() => {
    getBotShare(bot).then(setShare).catch(e => setError(apiError(e)))
  }, [bot])
  useEffect(() => { load() }, [load])

  const run = async (fn: () => Promise<unknown>) => {
    setBusy(true); setError('')
    try { await fn(); await load() } finally { setBusy(false) }
  }

  const copy = async () => {
    if (!share) return
    try {
      await navigator.clipboard.writeText(share.inviteCode)
      setCopied(true); setTimeout(() => setCopied(false), 2000)
    } catch { setError('Could not copy automatically — select the code manually.') }
  }

  const revoke = (uid: number, who: string) => {
    if (!confirm(`Revoke ${who}'s access?\n\nTheir conversation and memories are kept, so approving them again restores the relationship.`)) return
    return run(() => revokeAccess(bot, uid))
  }

  if (!share) {
    return (
      <div className="card" style={{ marginBottom: '1rem' }}>
        <h3 style={{ marginTop: 0 }}>Sharing</h3>
        {error && <p className="error-msg" style={{ marginTop: 0 }}>{error}</p>}
        <p className="hint">Loading…</p>
      </div>
    )
  }

  return (
    <div className="card" style={{ marginBottom: '1rem' }}>
      <h3 style={{ marginTop: 0 }}>Sharing — who can talk to {name}</h3>
      <p className="hint" style={{ marginTop: 0 }}>
        Anyone with the code can <b>request</b> access; you approve each one. Shared users get
        their own private conversation and memories — they cannot see yours, and you cannot
        see theirs. The bot runs on your preset, and as its creator you can read its full
        interaction log, including their conversations (§2.5).
      </p>
      {error && <p className="error-msg" style={{ marginBottom: '0.75rem' }}>{error}</p>}

      <div className="row" style={{ marginBottom: '1rem', alignItems: 'center' }}>
        <code className="mono" style={{ background: 'var(--bg-inset, rgba(127,127,127,0.12))', padding: '0.35rem 0.6rem', borderRadius: '6px', wordBreak: 'break-all', flex: 1 }}>
          {share.inviteCode}
        </code>
        <button className="btn-ghost btn-sm" disabled={busy} onClick={() => void copy()}>
          {copied ? 'Copied ✓' : 'Copy code'}
        </button>
        <button className="btn-ghost btn-sm danger-text" disabled={busy}
          onClick={() => { if (confirm('Regenerate the code? The old one stops working for new requests (existing members are unaffected).')) void run(() => regenerateInvite(bot)) }}>
          Regenerate
        </button>
      </div>

      <h3 style={{ margin: '0 0 0.5rem' }}>Members</h3>
      <div className="list" style={{ marginBottom: '1rem' }}>
        <MemberRow label={share.owner.displayName} sub={share.owner.username} tag="owner" />
        {share.members.length === 0 && <p className="hint">Just you so far — share the code above.</p>}
        {share.members.map(m => (
          <MemberRow key={m.userId} label={m.displayName} sub={m.username}
            since={new Date(m.grantedAt).toLocaleDateString()}
            action={<button className="btn-ghost btn-sm danger-text" disabled={busy}
              onClick={() => void revoke(m.userId, m.displayName)}>Revoke</button>} />
        ))}
      </div>

      <h3 style={{ margin: '0 0 0.5rem' }}>Pending requests</h3>
      <div className="list" style={{ marginBottom: '0.25rem' }}>
        {share.requests.length === 0 && <p className="hint">No one is waiting.</p>}
        {share.requests.map(r => (
          <div key={r.id} className="row" style={{ padding: '0.5rem 0', alignItems: 'center' }}>
            <div style={{ flex: 1 }}>
              <b>{r.requesterDisplayName}</b> <span className="hint">({r.requesterUsername})</span>
              <div className="hint">requested {new Date(r.createdAt).toLocaleString()}</div>
            </div>
            <button className="btn-primary btn-sm" disabled={busy}
              onClick={() => void run(() => approveRequest(bot, r.id))}>Approve</button>
            <button className="btn-ghost btn-sm" disabled={busy}
              onClick={() => void run(() => rejectRequest(bot, r.id))}>Reject</button>
          </div>
        ))}
      </div>
    </div>
  )
}

export default function BotSettings() {
  const { botId } = useParams()
  const bot = parseInt(botId!, 10)

  const [botRow, setBotRow] = useState<Bot | null>(null)
  const [directives, setDirectives] = useState<Directive[]>([])
  const [versions, setVersions] = useState<PersonaVersion[]>([])
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)

  // core persona editor
  const [corePersona, setCorePersona] = useState('')
  const [speechStyle, setSpeechStyle] = useState('')
  const [personaDirty, setPersonaDirty] = useState(false)

  // directives
  const [newDirective, setNewDirective] = useState('')
  const [editingDirId, setEditingDirId] = useState<number | null>(null)
  const [dirText, setDirText] = useState('')

  // evolved traits (a list of short items)
  const [newTrait, setNewTrait] = useState('')
  const [editingTraitId, setEditingTraitId] = useState<number | null>(null)
  const [traitText, setTraitText] = useState('')
  const [viewingVersion, setViewingVersion] = useState<number | null>(null)

  const load = useCallback(() => {
    getBot(bot).then(b => {
      setBotRow(b)
      setCorePersona(prev => (personaDirty ? prev : b.corePersona))
      setSpeechStyle(prev => (personaDirty ? prev : b.speechStyle ?? ''))
    }).catch(e => setError(apiError(e)))
    listDirectives(bot).then(setDirectives).catch(e => setError(apiError(e)))
    listPersonaVersions(bot).then(v => setVersions(v.slice().reverse())).catch(e => setError(apiError(e)))
  }, [bot, personaDirty])

  useEffect(() => { load() }, [load])

  const run = async (fn: () => Promise<unknown>) => {
    setBusy(true); setError('')
    try { await fn(); await load() }
    catch (e) { setError(apiError(e)) } finally { setBusy(false) }
  }

  // ── core persona + evolution toggle ──────────────────────────────────────
  const savePersona = () => {
    if (!botRow) return
    return run(() => updateBot(bot, {
      name: botRow.name,
      avatarUrl: botRow.avatarUrl,
      corePersona: corePersona.trim(),
      speechStyle: speechStyle.trim() || null,
      greeting: botRow.greeting,
      presetId: botRow.presetId,
    }).then(() => setPersonaDirty(false)))
  }

  const toggleEvolution = (on: boolean) => {
    if (!botRow) return
    return run(() => updateBot(bot, {
      name: botRow.name,
      avatarUrl: botRow.avatarUrl,
      corePersona: botRow.corePersona,
      speechStyle: botRow.speechStyle,
      greeting: botRow.greeting,
      presetId: botRow.presetId,
      evolutionEnabled: on,
    }))
  }

  const toggleThinking = (on: boolean) => {
    if (!botRow) return
    return run(() => updateBotSettings(bot, { showThinking: on }))
  }

  // ── directives ────────────────────────────────────────────────────────────
  const addDir = () => {
    const text = newDirective.trim()
    if (!text) return
    return run(() => addDirective(bot, text)).then(() => setNewDirective(''))
  }

  const startEditDir = (d: Directive) => { setEditingDirId(d.id); setDirText(d.text) }
  const saveDir = (d: Directive) =>
    run(() => updateDirective(bot, d.id, { text: dirText.trim() })).then(() => setEditingDirId(null))
  const toggleDir = (d: Directive) =>
    run(() => updateDirective(bot, d.id, { isActive: !d.isActive }))
  const removeDir = (d: Directive) => {
    if (!confirm(`Remove the directive “${d.text}”?`)) return
    return run(() => deleteDirective(bot, d.id))
  }

  // ── evolved traits ────────────────────────────────────────────────────────
  const current = versions[0] // newest first
  const traits: Trait[] = current?.items ?? []
  const addNewTrait = () =>
    run(() => addTrait(bot, newTrait.trim())).then(() => setNewTrait(''))
  const saveTrait = (t: Trait) =>
    run(() => editTrait(bot, t.id, traitText.trim())).then(() => setEditingTraitId(null))
  const removeTrait = (t: Trait) => {
    if (!confirm(`Retire “${t.text}”?\n\nIt leaves the prompt but stays in the version history — a revert can bring it back.`)) return
    return run(() => retireTrait(bot, t.id))
  }
  /** What a version changed relative to the one before it (versions are newest first). */
  const diffOf = (i: number) => {
    const v = versions[i]
    const prev = versions[i + 1]?.items ?? []
    const added = v.items.filter(t => !prev.some(p => p.id === t.id && t.id > 0))
    const removed = prev.filter(p => !v.items.some(t => t.id === p.id && p.id > 0))
    return { added, removed }
  }
  const doRevert = (v: PersonaVersion) => {
    if (!confirm(`Revert to the version from ${new Date(v.createdAt).toLocaleString()}?\n\nA new version carrying that content is appended to the history — nothing is lost.`)) return
    return run(() => revertPersona(bot, v.id))
  }

  if (!botRow) {
    return (
      <div>
        <div className="page-header"><h2>Bot settings</h2></div>
        {error && <p className="error-msg">{error}</p>}
        <div className="card empty">Loading…</div>
      </div>
    )
  }

  return (
    <div>
      <div className="page-header">
        <h2>{botRow.name} — personality</h2>
        <span className="hint">
          Three layers (§2.4): your <b>core</b> persona, the <b>evolved traits</b> the friendship
          grows, and your <b>directives</b> — which always win.
        </span>
        <div className="row" style={{ marginTop: '0.5rem' }}>
          <Link className="btn-ghost btn-sm" to={`/bots/${bot}`}>← Back to chat</Link>
        </div>
      </div>
      {error && <p className="error-msg" style={{ marginBottom: '1rem' }}>{error}</p>}

      {/* ── core ── */}
      <div className="card" style={{ marginBottom: '1rem' }}>
        <h3 style={{ marginTop: 0 }}>Core — who they fundamentally are</h3>
        <div className="form-grid">
          <label className="span-2">Core persona
            <textarea rows={5} value={corePersona}
              onChange={e => { setCorePersona(e.target.value); setPersonaDirty(true) }}
              placeholder="Background, temperament, what they care about…" />
          </label>
          <label className="span-2">Speech style
            <input value={speechStyle}
              onChange={e => { setSpeechStyle(e.target.value); setPersonaDirty(true) }}
              placeholder="Short, warm, a little dry…" />
          </label>
        </div>
        <div className="form-actions">
          <button disabled={busy || !personaDirty} onClick={() => void savePersona()}>
            {busy ? 'Saving…' : 'Save core'}
          </button>
        </div>
      </div>

      {/* ── evolution toggle ── */}
      <div className="card" style={{ marginBottom: '1rem' }}>
        <div className="row">
          <label className="check-row">
            <input type="checkbox" checked={botRow.evolutionEnabled} disabled={busy}
              onChange={e => void toggleEvolution(e.target.checked)} />
            <span>
              <b>Evolution on</b>
              <div className="hint">
                In your own conversation the friend may add or retire a few short traits
                about the friendship — rarely (a handful per day at most), and every change is a
                version you can revert. When the list grows long a slow pass merges it. Only your
                conversations shape them.
              </div>
            </span>
          </label>
        </div>
      </div>

      {/* ── chat display: thinking blocks ── */}
      <div className="card" style={{ marginBottom: '1rem' }}>
        <div className="row">
          <label className="check-row">
            <input type="checkbox" checked={botRow.showThinking} disabled={busy}
              onChange={e => void toggleThinking(e.target.checked)} />
            <span>
              <b>Show thinking</b>
              <div className="hint">
                Show the model's raw chain of thought as a collapsible block above each
                reply. Off by default — it's a debugging aid, not reading material. The
                reasoning is always kept in the interaction log (§4.4).
              </div>
            </span>
          </label>
        </div>
      </div>

      {/* ── directives ── */}
      <div className="card" style={{ marginBottom: '1rem' }}>
        <h3 style={{ marginTop: 0 }}>Directives — deliberate, always win</h3>
        <p className="hint" style={{ marginTop: 0 }}>
          Standing instructions, injected verbatim and closest to the generation. Toggle one
          off to keep it without using it.
        </p>
        <div className="list" style={{ marginBottom: '1rem' }}>
          {directives.length === 0 && (
            <p className="hint">None yet — e.g. “Be more blunt”, “Never bring up my ex”.</p>
          )}
          {directives.map(d => (
            <div key={d.id} className={`card memory-card${d.isActive ? '' : ' faded'}`} style={{ marginBottom: '0.5rem' }}>
              <div className="memory-head">
                {!d.isActive && <span className="pill">inactive</span>}
                <span className="hint" style={{ marginLeft: 'auto' }}>
                  {new Date(d.createdAt).toLocaleDateString()}
                </span>
              </div>
              {editingDirId === d.id ? (
                <div className="memory-edit">
                  <textarea value={dirText} onChange={e => setDirText(e.target.value)} rows={2} autoFocus />
                  <div className="row">
                    <button className="btn-primary btn-sm" disabled={busy} onClick={() => void saveDir(d)}>Save</button>
                    <button className="btn-ghost btn-sm" disabled={busy} onClick={() => setEditingDirId(null)}>Cancel</button>
                  </div>
                </div>
              ) : (
                <p className="memory-content">{d.text}</p>
              )}
              <div className="row memory-actions">
                <button className="btn-ghost btn-sm" disabled={busy} onClick={() => void toggleDir(d)}>
                  {d.isActive ? 'Toggle off' : 'Activate'}
                </button>
                {editingDirId !== d.id && (
                  <button className="btn-ghost btn-sm" disabled={busy} onClick={() => startEditDir(d)}>Edit</button>
                )}
                <button className="btn-ghost btn-sm danger-text" disabled={busy} onClick={() => void removeDir(d)}>Remove</button>
              </div>
            </div>
          ))}
        </div>
        <div className="row">
          <input className="search-input" style={{ flex: 1 }}
            placeholder='Add a directive… e.g. "never sound corporate"'
            value={newDirective}
            onChange={e => setNewDirective(e.target.value)}
            onKeyDown={e => { if (e.key === 'Enter') { e.preventDefault(); void addDir() } }} />
          <button className="btn-primary" disabled={busy || !newDirective.trim()} onClick={() => void addDir()}>Add</button>
        </div>
      </div>

      {/* ── evolved traits ── */}
      <div className="card" style={{ marginBottom: '1rem' }}>
        <h3 style={{ marginTop: 0 }}>Evolved traits — how the friendship shaped them</h3>
        <p className="hint" style={{ marginTop: 0 }}>
          Short items {botRow.name} has picked up from your friendship — added by them in your
          conversation (rarely), or by you here. Every change is a version below; a human change
          also pauses their own changes for a while, so a correction is never overwritten.
        </p>

        {traits.length === 0 ? (
          <div className="card empty" style={{ marginBottom: '1rem' }}>
            Nothing yet. As {botRow.name} and you talk, they may note how the friendship has
            changed them — or add something yourself below.
          </div>
        ) : (
          <div className="list" style={{ marginBottom: '1rem' }}>
            {traits.map(t => (
              <div key={t.id} className="card memory-card" style={{ marginBottom: '0.5rem' }}>
                {editingTraitId === t.id ? (
                  <div className="memory-edit">
                    <textarea value={traitText} onChange={e => setTraitText(e.target.value)} rows={2} maxLength={200} autoFocus />
                    <div className="row">
                      <button className="btn-primary btn-sm" disabled={busy || !traitText.trim()} onClick={() => void saveTrait(t)}>
                        {busy ? 'Saving…' : 'Save (new version)'}
                      </button>
                      <button className="btn-ghost btn-sm" disabled={busy} onClick={() => setEditingTraitId(null)}>Cancel</button>
                    </div>
                  </div>
                ) : (
                  <>
                    <p className="memory-content">{t.text}</p>
                    <div className="row memory-actions">
                      <button className="btn-ghost btn-sm" disabled={busy}
                        onClick={() => { setEditingTraitId(t.id); setTraitText(t.text) }}>Edit</button>
                      <button className="btn-ghost btn-sm danger-text" disabled={busy} onClick={() => void removeTrait(t)}>Remove</button>
                    </div>
                  </>
                )}
              </div>
            ))}
          </div>
        )}

        <div className="row" style={{ marginBottom: '1.25rem' }}>
          <input style={{ flex: 1 }} placeholder="Add a trait — a habit, a shared joke, a way they've grown…" maxLength={200}
            value={newTrait} onChange={e => setNewTrait(e.target.value)}
            onKeyDown={e => { if (e.key === 'Enter' && newTrait.trim() && !busy) void addNewTrait() }} />
          <button className="btn-primary" disabled={busy || !newTrait.trim()} onClick={() => void addNewTrait()}>Add</button>
        </div>

        {versions.length > 0 && (
          <>
            <h3 style={{ margin: '0 0 0.5rem' }}>Version history</h3>
            <div className="list">
              {versions.map((v, i) => {
                const d = diffOf(i)
                return (
                  <div key={v.id} className={`card memory-card${i === 0 ? '' : ' faded'}`} style={{ marginBottom: '0.5rem' }}>
                    <div className="memory-head">
                      <span className={SOURCE_LABEL[v.source]?.cls ?? 'pill'}>{SOURCE_LABEL[v.source]?.text ?? v.source}</span>
                      {i === 0 && <span className="pill accent">current</span>}
                      <span className="hint" style={{ marginLeft: 'auto' }}>
                        {new Date(v.createdAt).toLocaleString()}
                        {` · ${v.items.length} ${v.items.length === 1 ? 'trait' : 'traits'}`}
                      </span>
                    </div>
                    {(d.added.length > 0 || d.removed.length > 0) && (
                      <ul className="memory-content" style={{ margin: '0.25rem 0', paddingLeft: '1.1rem', listStyle: 'none' }}>
                        {d.added.map(t => <li key={'a' + t.id + t.text}>+ {t.text}</li>)}
                        {d.removed.map(t => <li key={'r' + t.id + t.text} className="hint">− {t.text}</li>)}
                      </ul>
                    )}
                    {viewingVersion === v.id && (
                      <ul className="memory-content" style={{ margin: '0.25rem 0', paddingLeft: '1.1rem' }}>
                        {v.items.length === 0 ? <li><em className="hint">empty list</em></li>
                          : v.items.map(t => <li key={t.id + t.text}>{t.text}</li>)}
                      </ul>
                    )}
                    <div className="row memory-actions">
                      <button className="btn-ghost btn-sm" onClick={() => setViewingVersion(viewingVersion === v.id ? null : v.id)}>
                        {viewingVersion === v.id ? 'Close' : 'View list'}
                      </button>
                      {i !== 0 && (
                        <button className="btn-ghost btn-sm danger-text" disabled={busy} onClick={() => void doRevert(v)}>
                          Revert to this
                        </button>
                      )}
                    </div>
                  </div>
                )
              })}
            </div>
          </>
        )}
      </div>

      {botRow.isOwner && <UsageSection bot={bot} />}
      {botRow.isOwner && <SharingSection bot={bot} name={botRow.name} />}
      {botRow.isOwner && <TelegramSection bot={bot} />}
    </div>
  )
}
