# Telegram bridge `[DECIDED — implemented]`

*As built (2026-12-21). Where the build differs from the first plan, the text below says what
was built; the differences are listed in §9.*

A second transport for the same friendships: an AChat user links their **account** to their
Telegram account, and a bot owner links each AChat **bot** to its own Telegram bot (one AChat
bot ↔ one Telegram bot). The Telegram chat with that bot and the web chat are **the same
timeline** (§2.3): whatever is said on one side shows up on the other. Telegram accounts that
are not linked cannot use any bot; linked accounts get exactly the access §2.5 grants
(owner, or an approved `BotAccess`).

Nothing here changes how a turn is generated: `ChatService` stays the single place where a
turn is persisted, generated, logged, and turned into memories and traits. Telegram is only
another way in and another way out.

---

## 1. Concepts

| Thing | Meaning |
|---|---|
| **Account link** | AChat `User` ↔ Telegram user id (a `long`). One to one, instance-wide. Telegram user ids are the same for every Telegram bot, so one link serves all bots. |
| **Bot link** | AChat `Bot` ↔ Telegram bot (BotFather token). One to one. Set by the bot's owner only. |
| **Bot chat** | The private Telegram chat between a linked user and a linked bot. Exists once the user has pressed *Start* in that bot — Telegram does not let a bot write to someone who has not. |

### Access rule (checked on every incoming Telegram message, never cached)

| Sender | Result |
|---|---|
| Telegram account not linked | Polite refusal ("this bot is private — link your Telegram account in AChat → Telegram"), rate-limited to one per sender per bot per hour (in memory). No persistence, no LLM call, no log row. Only `/start lnk_…` (linking) is processed. |
| Linked, but the AChat user is disabled (`IsActive = false`) | Refusal, same as the web (§7.4). |
| Linked, no access to this bot | "You don't have access to *{bot}* yet. Send /request to ask its creator." No turn. `/request` creates an `AccessRequest` (§2.3), same approval gate as an invite code. |
| Linked, owner or approved `BotAccess` | Normal turn — kill switch and quota apply exactly as on the web (`EnsureUsableAsync`). |

Because the check reads `BotAccess` each time, revoking, disabling or unlinking takes effect on
the next message. Only private chats are served; group/channel updates are ignored (v1 is 1:1,
§2.3).

---

## 2. Linking flows

### 2.1 Bot link (owner)

Only the bot's **owner** (`Bot.OwnerId`) links it — not other users with access, and not a
system admin acting on someone else's bot. Ownership is checked on every bot-link endpoint.

1. Bot settings → **Telegram** section → paste the BotFather token.
2. Server calls `getMe`: the token must be valid, and that Telegram bot must not already be
   linked to another AChat bot (unique on the Telegram bot id).
3. Stored encrypted with Data Protection under its own purpose string
   (`achat.telegram-bot-token.v1`), like API keys (§7.3): never returned, never logged; the
   API returns `linked`, `@username`, the enabled flag and the last connection error.
   Replacing the token with one for a *different* Telegram bot forgets the old bot chats and
   resets the update offset.
4. The host picks the link up at once (a nudge, else within `ReconcileSeconds`), calls
   `deleteWebhook`, sets the bot's command list (`setMyCommands`) and starts polling (§4.1).
5. Owner can **turn it off** (stop polling, keep the token, drop what was queued) or
   **disconnect** (delete token and bot chats; the timeline is untouched).

### 2.2 Account link (any user)

Deep-link linking, the pattern already used in adnd/nopds — works for Telegram accounts
without a username and needs no domain set up in BotFather (the Login Widget would, per bot):

1. Sidebar → **Telegram** → *Link Telegram*. The server issues a one-time token: 128 random
   bits, base64url (22 chars), stored **hashed** (SHA-256), 10-minute expiry, single use; a new
   token replaces the user's unused one.
2. The UI lists the linked bots this user can talk to, each as a button
   `https://t.me/<botUsername>?start=lnk_<token>` (the `start` payload allows 64 chars of
   `[A-Za-z0-9_-]`; ours is 26). It also shows the same token as a command,
   `/start lnk_<token>`, to send to **any** AChat bot on Telegram — that is how someone with no
   access yet links, so they can then `/request` (§2.3).
3. The user presses *Start* (or sends the command); the bot receives `/start lnk_<token>`,
   validates it, and creates the link (`TelegramAccount`). It replies "Linked to AChat account
   *{name}*" (plus "Send /request…" when they have no access) and that bot chat now exists (§1).
4. Conflicts: a Telegram account already linked to a *different* AChat user is refused
   ("unlink it there first"); an AChat user who was linked to another Telegram account is
   re-pointed to the new one and their old bot chats are forgotten.
5. Unlink on the Telegram page, or `/unlink` in any bot. Deleting the AChat user cascades.

The page polls every 3 s while a link is waiting to be used.

### 2.3 Access requests and service messages

The bot speaks for itself in **service messages**: they are not turns, never enter the
timeline, never reach the model, and are visibly marked (e.g. a leading "⚙" line) so they
cannot be mistaken for the friend talking. Sent through the outbox (§3.3) as `Kind = Service`.

**Requesting from Telegram.** A linked user without access sends `/request` to the bot. This
creates an `AccessRequest` exactly as entering the invite code does on the web — the bot's
public username works like an invite code, and approval still carries all the security (§2.5).
The existing rules hold: one live request per (bot, user); a rejected user may request again
(from Telegram, not within an hour of their last ask — read from the request's own timestamp —
so a rejected user can't spam the owner; the web invite-code path keeps its old rule); the
request's status is visible on the web access screen. Reply: "⚙ Request sent to
*{owner}*. You'll get a message here when they decide."

**The owner decides in Telegram.** Whenever an `AccessRequest` becomes pending — from
`/request` *or* from the invite code on the web — and the owner is linked and has a live chat
with this bot, the bot sends the owner a service message:

> ⚙ **{display name}** (@tg_username, if any) asks to talk to *{bot}*.
> [ Approve ] [ Reject ]

- Buttons are an inline keyboard; `callback_data` = `ar:<requestId>:a|r` (well under 64 bytes).
- On a `callback_query` the handler verifies that the presser's linked AChat user **is the
  bot's owner** (never trusts the button alone), then runs the same approve/reject code the
  web uses (`BotsController` `…/share/requests/{rid}/approve|reject` — extracted into a shared
  `AccessRequestService` so both paths are identical).
- Deciding — in Telegram or on the web — queues an edit of the owner's message: the outcome
  appended ("✓ Approved" / "✗ Rejected") and the buttons removed. A notification that was never
  sent is dropped instead. A second tap answers "Already approved/rejected"; a tap by anyone
  but the owner answers "Not allowed." and changes nothing.
- The **requester** gets a service message with the outcome when they have a live chat with
  this bot (always true for `/request`): "⚙ *{owner}* approved your request — say hi!" /
  "⚙ Your request was declined."
- If the owner is not linked or has not started the bot, nothing is sent; the web access
  screen remains the place to decide, as today.

Other service messages: link confirmation (§2.2), refusals (§1), "still answering" (§4.2),
failures (§3), "paused by its creator" / quota reached (from `EnsureUsableAsync`).

---

## 3. Mirroring — one timeline, two windows

The rule: **every user turn and every finished bot reply is visible on both sides**, whichever
side it came from.

| Origin | Web (all open tabs) | Telegram chat |
|---|---|---|
| User writes in Telegram | The user message appears (`chat.started` carries its text and `source`), then the streamed reply as usual; marked "via Telegram" | The reply, sent when complete (§3.2) |
| User writes on the web | As today | An **echo** of the user's message, then the reply |
| Retry (`/retry` or *Try again*) | As today | The new reply |
| Stop (`/stop` or *Stop*) | As today | The partial, marked "(stopped)" |
| Failure | `chat.failed` as today | Only for Telegram-originated turns: "Couldn't answer: {message}. Send /retry to try again." |

### 3.1 The echo

`[DECIDED]` A Telegram bot cannot post *as* the user, so a web-originated user message is sent by the bot
as a visibly quoted line, e.g. a blockquote headed "✎ You (web)". It is a mirror, not a turn:
it is never fed back in. Telegram-originated user messages need no echo — they are already in
the chat.

### 3.2 Replies in Telegram `[DECIDED — sent when complete]`

- While generating: `sendChatAction typing`, renewed every ~4 s.
- On completion: the reply is sent as one message (split at 4096 chars on paragraph
  boundaries), Markdown converted to Telegram HTML with escaping.
- Thinking is never sent, unless the creator enabled `ShowThinking` — then as an *expandable
  blockquote* above the reply (same rule as §2.5).
- Live streaming into Telegram (`editMessageText` throttled to ~1/s, or Bot API
  `sendMessageDraft` where available) is a later option, not v1 — edits hit rate limits and
  add little for chat-length replies.
- Model Markdown is converted conservatively (code, bold, italic, strike, http links); if
  Telegram still can't parse the HTML, the sender resends the same text without tags.

### 3.3 Delivery is durable: an outbox

All outbound Telegram traffic goes through a `TelegramOutbox` table, drained by one hosted
sender — the outbox §12b anticipated for external side effects:

- Rows are written **in the same transaction** as the message they mirror (the user turn,
  the final assistant message), so a crash can't lose or invent a mirror.
- Strictly in order per chat (oldest pending row per chat first), so echo → reply order holds.
- `429` → wait `retry_after` (not counted as an attempt); network/5xx → exponential backoff,
  `Telegram:MaxAttempts`, then dead; `400` → dead at once (the same request can't succeed).
  Dead and waiting rows are listed on the Admin page ("Telegram delivery"), with retry / discard.
- A bot that isn't being served (turned off, token undecryptable) holds its queue.
- `403 bot was blocked by the user` → mark the bot chat blocked, drop pending rows for it;
  any new incoming message from that user unblocks it.
- The sent Telegram `message_id` is stored on the row (needed for a later "reply to" or edits).

### 3.4 Incoming is (nearly) exactly-once

Each bot's `getUpdates` offset is stored in the database and advanced right after the
update's effect is on the record — for a chat turn, once the user's message is committed (the
handler waits for `ChatRun.UserTurnSaved`). A restart neither drops nor repeats an update,
except for a crash in the instant between those two commits, which would repeat it once.
(One transaction for both is not possible: the turn is saved by the run's own scope.)
An update whose handling throws is logged and skipped, so one bad update can't wedge a bot.

---

## 4. Backend

### 4.1 Telegram host

- Client: `TelegramApi`, the eight Bot API methods used, over plain `HttpClient` — no
  library. Deliberately not an `IHttpClientFactory` client: its logging writes request URIs,
  and Bot API URIs carry the token. It is a transport, not a model provider — the Allm rule
  (§4.1) is untouched.
- `TelegramHostService` (hosted service) reconciles every `ReconcileSeconds` (10) with the
  `TelegramBots` table, or at once when the API nudges it:
  one long-poll loop (`getUpdates`, timeout 50 s) per enabled bot link; loops start/stop as
  links change. A bad token or revoked bot records `LastError` and backs off.
- Long polling, not webhooks: self-hosted instances are often behind NAT with no public HTTPS.
  A webhook mode (`Telegram:PublicUrl`) can be added later behind the same handler.
- Single app container assumed (as §6/§12b): two instances would fight over `getUpdates`
  (Telegram answers 409, shown to the owner as the link's last error).
- `Telegram:ApiBaseUrl` override so tests run against a mock Telegram server.

### 4.2 One run per (bot, user), across transports

Today the run registry (`Active`) is a static inside `ChatHub` and relays to one connection.
Extract it:

- **`ChatRunCoordinator`** (singleton): owns the in-flight runs (`Send`, `Retry`, `Stop`,
  `Get`), runs each detached in its own DI scope, and fans its events out.
- To the **SignalR group** `conv:{botId}:{userId}` (every connection that touches the bot
  joins it — this also fixes "the second tab sees nothing"). `chat.started` now carries
  `retry`, `source` and the user's text, so a tab that didn't start the run shows the turn and
  adopts the stream.
- To the **`IChatRunObserver`s** — the Telegram one sends "typing…" while the bot works and,
  for turns started in Telegram, a service message when the turn fails or is stopped before
  anything was written. The reply itself is queued with the saved message (§4.4).
- Both `ChatHub.SendAsync` and the Telegram handler start runs through it, so a web send while
  a Telegram turn is running is refused exactly like a second tab today.
- `[DECIDED]` **Same behaviour on both sides.** A message that arrives while a run is in
  flight is refused, whichever side it comes from and whichever side started the run — not
  queued. The refusal text comes from the coordinator, so the web error and the Telegram
  service message say the same thing ("still answering — wait for it to finish, or stop
  it"). Likewise Stop and Retry act on the one run regardless of origin: `/stop` in Telegram
  stops a run started on the web, and the web *Stop* stops one started in Telegram.

### 4.3 Telegram update handler

For each private-chat update: resolve `TelegramBots` → AChat bot; resolve the sender →
`TelegramAccount` → user; apply the access rule (§1); then:

| Input | Action |
|---|---|
| `/start lnk_<token>` | Link (§2.2) — processed before the access rule |
| `/start` | Reply with `Bot.Greeting` if the timeline is empty, else a short hello. (Any message from a linked user records the bot chat and lifts a block.) |
| `/retry`, `/stop` | `RetryLastAsync` / `Stop` through the coordinator |
| `/request` | Linked user without access: create an `AccessRequest` (§2.3); otherwise "you already have access" |
| `callback_query` `ar:<id>:a\|r` | Owner check, then approve/reject via `AccessRequestService` (§2.3); `answerCallbackQuery` inline (Telegram expects it within seconds, so not via the outbox) |
| `/unlink`, `/help` | As named |
| Text | `ChatService.RunAsync(botId, userId, text, …)` with `Source = Telegram` |
| Photo, voice, sticker, … | "I can only read text for now." (no turn) |
| Edited message | Ignored (no editing in v1, §2.3) |
| `/cmd@otherbot` | Treated as text addressed elsewhere — ignored as a command |
| Unknown `/command` | "I don't know that command" + help |

### 4.4 ChatService touch points (small)

- `RunAsync` gains a `MessageSource source` argument and stores it on the user message.
- Writing the outbox rows: the user-turn echo (web-originated only) and the reply (or the
  marked partial). Done by `TelegramMirror` right before the existing saves, so the rows
  commit with the messages; a no-op when the (bot, user) has no live bot chat — so tests and
  non-Telegram setups are unaffected.
- No change to prompt assembly, envelope handling, memories, traits, mood, log.

### 4.5 Data model (one migration, via `dotnet ef`)

```
TelegramBots          BotId PK/FK (cascade) · TokenEncrypted · TelegramBotId (unique) ·
                      Username · Enabled · UpdateOffset · LastError? · LastErrorAt? · LinkedAt
TelegramAccounts      UserId PK/FK (cascade) · TelegramUserId (unique) · TelegramUsername? ·
                      TelegramName? · LinkedAt
TelegramLinkTokens    Id · UserId FK · TokenHash (unique) · CreatedAt · ExpiresAt · UsedAt?
TelegramChats         (BotId, UserId) unique · ChatId · StartedAt · BlockedAt?
TelegramOutbox        Id · BotId · ChatId · MessageId? FK · AccessRequestId? FK ·
                      Kind (Echo|Reply|Service) · Op (Send|Edit) · Text · ReplyMarkup? (json) ·
                      EditsOutboxId? (the row whose sent message an Edit changes) ·
                      Status (Pending|Sent|Dead) · Attempts · NextTryAt ·
                      TelegramMessageId? · LastFailure? · CreatedAt · SentAt?
Messages              + Source (Web = 0 | Telegram = 1)
AccessRequests        + Source (Web = 0 | Telegram = 1)
```

The owner's Approve/Reject message is an outbox row with `AccessRequestId`; deciding the
request (from either side) queues an `Edit` of that row's sent message. The `/request` rate
limit reads the existing request's timestamp — no extra table.

Sent and dead outbox rows are pruned after `OutboxRetentionDays`, except an owner
notification whose request is still pending (deciding edits it).

### 4.6 API

| Endpoint | Who |
|---|---|
| `GET/PUT/DELETE /api/bots/{id}/telegram` — PUT `{token?, enabled?}`: a token links or replaces, `enabled` alone turns it on/off | Bot owner only (not admins) |
| Existing `…/share/requests/{rid}/approve\|reject` and `POST /api/access/request` — now thin wrappers over `AccessRequestService`, which also queues the Telegram notifications and edits | As before |
| `GET /api/me/telegram`, `POST /api/me/telegram/link` (→ `expiresAt`, `startCommand`, deep `links`), `DELETE /api/me/telegram` | Any user |
| `BotDto.telegramUsername` on `GET /api/bots/{id}` (for "Open in Telegram"); `MessageDto.source` | Anyone with access |
| `GET /api/admin/telegram/outbox`, `POST …/{id}/retry`, `DELETE …/{id}` | System admin |

### 4.7 Config

| Key | Default | |
|---|---|---|
| `Telegram:Enabled` | `true` | Master switch for the host and sender |
| `Telegram:ApiBaseUrl` | Telegram's | Override for the mock |
| `Telegram:PollTimeoutSeconds` | `50` | Long-poll hold (0–50) |
| `Telegram:ReconcileSeconds` | `10` | How often the host re-reads bot links (changes made in the app apply at once) |
| `Telegram:LinkTokenMinutes` | `10` | |
| `Telegram:SendTickMs` | `1000` | Outbox sender pass interval |
| `Telegram:MaxAttempts` | `8` | Outbox attempts before dead |
| `Telegram:OutboxRetentionDays` | `7` | Sent/dead rows kept this long |

---

## 5. Frontend

- **Telegram page** (sidebar → Telegram — AChat has no settings page): link status,
  *Link Telegram* with the deep-link buttons and the copyable start command, *Unlink*, the
  user's bots on Telegram. States plainly that Telegram (the company) carries these
  conversations once linked.
- **Bot settings → Telegram** (owner): token field (password input; empty = unchanged),
  `@username` link, on/off, last error, disconnect.
- **Chat**: joins the conversation group; on a `chat.started` it didn't cause, shows the user
  turn and adopts the run that follows; "· via Telegram" on Telegram-written user turns.
  Toolbar: "✈ Telegram" when the bot is on Telegram.
- **Admin → Telegram delivery**: waiting and dead outbox rows, retry / discard.

---

## 6. Security & privacy notes

- Bot tokens are secrets of the same class as API keys (§7.3).
- Link tokens are single-use, short-lived, hashed at rest; linking proves control of both
  accounts at once (signed into AChat to get the token, in Telegram to send it).
- A leaked Telegram bot username is harmless: unlinked senders get a refusal and cost nothing
  (no LLM call). Linked senders without access can `/request` — like a leaked invite code, it
  costs the owner at most a rejection, rate-limited to one per hour per user.
- Approve/Reject buttons are authorised by who presses them (the linked owner), never by the
  button's data; a forwarded or replayed callback from anyone else is answered "not allowed".
- The access screen's existing notice (the creator can read the interaction log, §2.5) also
  applies to Telegram turns. New: the bot owner holds the Telegram token, i.e. could read
  updates through Telegram while polling is disabled — no new exposure beyond the log, but
  worth one line on the access screen.

---

## 7. Delivery — tasks (each leaves the app runnable) — all done

Verified: `dotnet build`, `dotnet test` (178, of which 17 `TelegramTests`), `tsc`; against
the throwaway instance with the mocks — `telegram.mjs` (49 checks), `telegram-ui.mjs`
(browser: two tabs, a Telegram turn live, the new screens), and the existing `hub-reattach`,
`detached-chat`, `phase5-mock`, `phase6`, `phase8-verify`. Not yet: a run with a real
Telegram bot.

| # | Task | Done when |
|---|---|---|
| T1 | **Run coordinator + conversation groups.** Extract `ChatRunCoordinator`, SignalR group per (bot, user), `chat.message` event, UI adopts runs started elsewhere. No Telegram yet. | Two tabs on one bot both see a turn stream; existing e2e (`sigtest`, `detached-chat`, `hub-reattach`) pass. |
| T2 | **Schema + bot link.** Migration (§4.5), token protector, `/api/bots/{id}/telegram`, owner UI; host starts/stops pollers; unlinked senders get the refusal. | Pasting a token shows `@username`; messaging the bot from Telegram returns the refusal. |
| T3 | **Account link.** Link tokens, deep links, `/start lnk_`, `/unlink`, Settings UI. | A user links in under a minute; conflicts refused. |
| T4 | **Inbound turns.** Access rule, `Source`, coordinator runs, typing, outbox + sender, commands, non-text, offset-in-transaction. | A Telegram message produces a reply in Telegram and shows live on the web. |
| T5 | **Outbound mirroring.** Echo of web turns, stopped partials, blocked-chat handling, 429/backoff, splitting + HTML formatting, admin dead-letter view. | A web turn appears in Telegram as echo + reply, in order, across a restart. |
| T6 | **Access requests + service messages.** `AccessRequestService` extracted from `BotsController`; `/request`; owner notification with inline Approve/Reject; callback handling with owner check; message edit on decision (from either side); requester outcome message. | A `/request` (and a web invite-code request) reaches the owner in Telegram; tapping Approve grants access and the requester can chat at once; deciding on the web updates the Telegram message. |
| T7 | **Verification + docs.** `scripts/e2e/mocktelegram.mjs` (getUpdates/sendMessage/editMessageText/answerCallbackQuery/getMe emulator with a request log) and `telegram.mjs` covering every row of §1, §2.3 and §3; unit tests for access, linking, outbox ordering; fold this into `design.md` (§2.6 + §12a phase) and README. | Green build/test/tsc; e2e passes against the mock; one manual run with a real bot. |

---

## 8. Decisions (2026-12-21)

1. **Echo** — web-originated user messages are quoted into Telegram (§3.1).
2. **Messages during a run** — refused, identically on web and Telegram; Stop/Retry act on
   the one run whatever side started it (§4.2).
3. **Access requests from Telegram** — yes, `/request`; plus service messages: the owner
   receives every pending request in Telegram with Approve/Reject buttons (§2.3).
4. **Who links bots** — exactly the bot's owner (§2.1).
5. **Streaming** — replies are sent to Telegram when complete, with a typing indicator (§3.2).

Still open (minor): whether removing a bot link should tell its linked users (today it
doesn't); live streaming into Telegram (§3.2); a webhook mode (§4.1).

---

## 9. Where the build differs from the plan

- **No Telegram.Bot library** — a small plain-HTTP client, so tokens can't leak through
  HTTP logging and the base URL is trivially mockable (§4.1).
- **No separate `chat.message` event** — `chat.started` carries the user's text and source (§4.2).
- **Linking works without a reachable bot** — the start command can be sent to any AChat bot,
  so a user without access can link and then `/request` (§2.2). Found while writing the E2E.
- **Offset is committed right after the turn, not in its transaction** (§3.4).
- **A Telegram page in the sidebar** instead of "Settings → Telegram" (there is no settings page).
- **Rejected users can't `/request` again within an hour** of their last ask; the web
  invite-code path keeps its old rule (§2.3).
