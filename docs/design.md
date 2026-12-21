# Agentic Chat (AChat) — Design Document

> Status: **DRAFT / in progress.** Sections marked `[OPEN]` are unresolved and need a decision
> before implementation starts. Sections marked `[DECIDED]` are locked.

---

## 1. Purpose & Scope

### 1.1 What AChat is

AChat is a self-hosted platform that hosts **virtual friends** — chat bots that have a
persistent *personality* and a persistent *memory* of their relationship with the user.
The emphasis is not on task completion (as with a coding or productivity assistant) but on
continuity: a bot should remember who the user is, what has been discussed before, and
behave consistently over long spans of time.

### 1.2 Deployment context

Self-hosted by a technically capable owner as a **docker compose stack** (AChat + PostgreSQL
with pgvector + any other supporting services). Not a SaaS; no hosted multi-tenant offering.

### 1.3 Non-goals `[PROPOSED]`

- No hosted or cloud offering, no billing, no tenancy beyond per-user data ownership.
- No tool calling or function calling (§4.6) — *being revisited for MCP connections (§2.7).*
- No proactive/unprompted messaging (§2.3).
- No group chats — every conversation is one user and one bot (§2.3).
- No voice input or output.
- No image generation, and no image understanding.
- No native mobile apps; responsive web only.
- No federation or interoperability with other bot platforms; no character-card import (§2.4).

### 1.4 MVP definition `[PROPOSED]`

**v1 is Phases 0–5 of §12a**: a self-hosted stack where a user can define a friend, hold a
continuous time-aware conversation with it against an OpenAI-compatible endpoint, have it
remember specifics from far outside the context window, inspect and correct both what it
remembers and every call made on their behalf, and watch its personality shift with the
relationship.

Sharing (Phase 6) and the remaining providers (Phase 7) widen an already-working product
rather than completing it, so the delivery plan (§12a) sequences them after the core.

`[DECIDED]` — the §12a plan is the roadmap and is being worked in order. Phase 6 (sharing)
is now implemented: a second user can request access, be approved, and hold a conversation
with a separate memory scope. Phases 7 (remaining providers) and 8 (operational maturity)
remain.

---

## 2. Domain Model

### 2.1 Core entities

| Entity | Notes | Status |
|---|---|---|
| `User` | Owns everything below. Admin flag. | `[DECIDED]` |
| `LlmPreset` | Per-user. Provider + endpoint + key + models. See §3. | `[DECIDED]` |
| `Bot` (virtual friend) | Per-user. References **exactly one** `LlmPreset` belonging to its creator. | `[DECIDED]` |
| `Conversation` | `[OPEN]` — see §2.3 | `[OPEN]` |
| `Message` | Turn in a conversation. | `[OPEN]` |
| `Memory` | Embedded fact/episode owned by a bot. See §5. | `[DECIDED]` |
| `LlmInteraction` | Audit record of every LLM call, success or failure. See §4.4. | `[DECIDED]` |

### 2.2 Ownership rules `[DECIDED]`

- Every `LlmPreset` and every `Bot` belongs to exactly one `User` — its **owner**.
- A `Bot` uses exactly one `LlmPreset`, and that preset must belong to the bot's owner.
- A user's `LlmPreset`s are private and never visible to anyone else.
- Bots are private by default but **can be shared** with other users via invite codes (§2.5).

Consequences to design for: what happens when a preset referenced by a bot is deleted
(block deletion / cascade / soft-detach)? `[OPEN]`

### 2.5 Bot sharing `[DECIDED — details `[OPEN]`]`

A bot owner can share a bot with other users by issuing an **invite code**. Redeeming a code
grants the invitee access to *talk to* the bot. It does **not** make them a bot admin:
persona, preset, and configuration remain the owner's alone.

This makes `Bot` a shared resource and introduces a join entity — call it `BotAccess`
(bot, user, role, granted-at, granting invite code).

**Roles** `[DECIDED]` — exactly two, held through `BotAccess`:

| Role | Who | Can |
|---|---|---|
| **Bot admin** | The creator, exactly one | Everything a user can, plus: edit personality, choose the preset, issue and revoke invite codes, delete the bot |
| **User** | Everyone who redeems an invite code | Talk to the bot; see and manage *their own* memories and conversation |

**Chain-of-thought display is creator-configured** `[DECIDED]` — `Bot.ShowThinking`
(default **off**) controls whether the model's reasoning appears in the chat as a
collapsible *thinking* block. When off, the reasoning is still persisted on the message
and in the interaction log (§4.4); only the display is suppressed — in the timeline
payload and in the live stream. Invitees never see it unless the creator switches it on.

The creator is simultaneously the bot admin **and** its default user — they have their own
`(BotId, UserId)` memory scope like anyone else.

**Memory is per-user** `[DECIDED]` — each user has a separate memory scope with the bot. The
memory key is `(BotId, UserId)`. Nothing one user tells the bot can surface in another user's
conversation.

**Personality is creator-owned** `[DECIDED]` — defined and influenced solely by the bot admin.
It is the one thing shared identically across all users of the bot. A user cannot alter how
the bot behaves; only what it knows about them.

This gives a clean split, worth stating explicitly because it drives the whole prompt
assembly in §5.4: **persona is global to the bot, memory is local to the relationship.**

`[DECIDED]` (Phase 6) — remaining sharing details:

1. **Who pays.** The bot runs on the creator's preset, so an invitee's conversations consume
   the creator's API key and quota. Presumed intended and stated on the access screen.
   Per-user usage visibility, quotas, and a kill switch are Phase 8 (§12a).
2. **Privacy vs. the interaction log.** §4.4 stores full request/response text and runs on the
   creator's key, so anyone who can read it can read every invitee's conversation. v1 therefore
   **scopes the log viewer to system admins only** (the `IsAdmin` role — in the typical
   self-hosted deployment, the creator); invitees cannot open it. The access screen states
   plainly that **the bot's creator can see this bot's full interaction log, including your
   conversations**, so no confidentiality the architecture does not provide is implied.
   Scoping the log to "the bot's owner" rather than "system admin" is a Phase 8 refinement
   once owners and system admins can differ.
**Invite codes** `[DECIDED]` — one code per bot, a GUID, assigned once at creation and stable
thereafter. It is a **request token, not a grant**:

1. The admin shares the bot's code.
2. A user enters it. This creates an `AccessRequest` (bot, requesting user, timestamp,
   status) — it does **not** grant access.
3. The admin sees pending requests and approves or rejects each one. Approval creates the
   `BotAccess` row.

The code being permanent is safe precisely because it only opens a request: a leaked code
costs the admin a rejection, not an unwanted user. It also means no expiry logic, no reissue
flow, and no single-use bookkeeping — the approval step carries all the security.

`[DECIDED]` (Phase 6) — remaining sharing details:

3. **Code regeneration.** Yes. The admin can regenerate a bot's code at will (a leaked code
   only costs a rejection, but regeneration is the cheap escape hatch). Regenerating invalidates
   the old code for *new* requests; existing grants and pending requests are untouched.
4. **Revocation — retain.** Revoking a user deletes their `BotAccess` row only; their
   conversation and memories are **retained**, so re-approval restores the relationship
   intact. Deleting an invitee's data on revoke is the stronger privacy answer but is friendlier
   as an opt-out later; v1 retains.
5. **Re-sharing — confirmed.** Anyone can pass the code along (it is a string); only the admin
   approves. Correct as designed — the approval step carries all the security.
6. **Visibility — badged.** A shared bot is badged in the invitee's list ("shared by
   {creator}"), and the owner's own bots carry an "owner" affordance. `BotDto` gains
   `isOwner` and `sharedBy`.
7. **Deletion cascade.** Deleting a bot cascades to all invitee access, conversations, and
   memories (the bot no longer exists) — inherent and correct. Deleting a user cascades to
   their `BotAccess` rows and, per the `LlmInteraction` `Restrict` FK, is blocked while they
   have logged interactions (a Phase 8 user-management concern).
8. **Rejected users.** No push-notification system in v1, so a user is not actively told — but
   the status of their own request (pending / approved / rejected) is always visible on the
   access screen, and a **rejected** user may request again (re-submitting the code re-opens
   their request as pending). One live request per `(bot, user)` is enforced.

### 2.6 Telegram bridge `[DECIDED — implemented; spec in docs/telegram.md]`

A second transport for the same timelines. A user links their **account** to a Telegram
account (one-time deep link); a bot's **owner** links the bot to a Telegram bot of its own
(BotFather token, encrypted like API keys). The Telegram chat and the web chat are the same
`(BotId, UserId)` timeline: Telegram-written turns stream live into open web tabs, web turns
are quoted into Telegram followed by the reply. Unlinked Telegram accounts get a refusal and
cost nothing; linked ones get exactly the access this section grants, checked on every
message. A run is one per (bot, user) across transports, refused identically on both sides.
`/request` asks for access from Telegram, and the owner approves or rejects with buttons in
Telegram — the same code path as the web. Delivery goes through a durable outbox. Full
design, data model, config and verification: [`docs/telegram.md`](telegram.md).

### 2.7 MCP connections, life canon and the bot's book `[OPEN — direction decided; MCP connections implemented; spec in docs/mcp-book.md]`

Bots get MCP connections, attached to the **bot** by its owner (every conversation, owner's
credentials, per-tool allow-list, off for non-owners by default) or to a **conversation** by
its user (only for themselves). Tool rounds run before the §4.7 envelope through Allm's tool
loop; granted resources can be injected as standing context. On top of that, a bot can
**live a book**: AChat is the source of truth for her life — a bot-level, versioned
**canon** (events, decisions, people, places, in-story dates; settled or proposed) — and a
durable `BookSync` job writes it into an abook **Interactive** book over abook's MCP
server, applying abook's proposals by an auto-apply policy and turning the rest into **book
questions** the bot raises with the owner. `[DECIDED]` authoring happens both in character
in the owner's normal chat and in an owner-only **workshop** (option C). `[DECIDED]` what
anyone but the owner tells the bot never reaches canon, the workshop or the book — enforced
by construction (only the owner's conversation, workshop and hand edits write canon; BookSync
reads canon only). Full design, open questions and delivery plan:
[`docs/mcp-book.md`](mcp-book.md).

### 2.3 Conversation shape `[DECIDED]`

**One continuous timeline per `(BotId, UserId)`.** No threads, no branching, no separate
conversations to create or name — talking to a friend resumes where you left off, exactly like
a messaging app. This is why `ConversationSummary` (§5.2) is one row per pair.

**It is time-sensitive**: the timeline carries real elapsed time, and the bot is made aware of
pauses between messages rather than seeing an unbroken transcript. See §5.9.

`[DECIDED]` — **v1 is 1:1 only.** One continuous timeline per `(BotId, UserId)`, no threads.
Group chat would change the message model and prompt assembly substantially; it is out of
scope for v1. Message editing, deletion, and regeneration are not in v1 either (a later
phase, if at all).

**Proactive messaging** `[DECIDED — not in v1]` — bots do not message users unprompted.
A bot speaks only in response to something: a user message, or (later) an explicit trigger
such as a reminder the user asked for. There is no background worker deciding to say hello.

This significantly simplifies the backend: generation can be tied to the request/connection
lifetime, and background work does not need to be durable or crash-safe in the way autonomous
initiation would demand. Revisit only if reminders land.

### 2.4 Bot definition and personality `[DECIDED — implemented in Phase 5]`

A bot's identity is **three layers**, composed in order into the persona block of every
prompt (§5.5). The split exists because the three have different authors, different
lifetimes, and different rules about who may change them.

| Layer | Author | Changes | Purpose |
|---|---|---|---|
| **Core** | Bot admin, at creation | Only by explicit edit | The anchor identity — who this friend fundamentally is |
| **Directives** | Bot admin, explicitly | Added, edited, removed at will | Deliberate correction: "be more blunt", "never bring up my ex" |
| **Evolved traits** | The bot itself, in the creator's conversation (§4.7); the admin by hand | A short list of items, added / retired a few times a month; merged by a slow background pass | Drift: how the friendship has actually shaped them |

**Core** — the seed, written once when the bot is created. Name, avatar, and a freeform
description of who they are: background, temperament, how they speak. Freeform prose rather
than structured trait fields, because prose is what actually steers a model well and because
structured fields invite filling in boxes that never affect output. A short "speech style"
hint and an optional greeting are worth having as separate fields since they are used
differently — the greeting is a message, not a prompt fragment.

**Directives** — discrete, individually editable statements, stored as rows rather than one
blob so each can be dated, toggled, and deleted. This is answer (b): the way the admin tells
the bot something that sways it. Directives are injected verbatim and always win over evolved
traits when they conflict, because they represent a deliberate decision.

`[DECIDED]` (Phase 5) — **explicit UI first**, as recommended. Directives are added,
edited, toggled, and removed from the bot's personality page (`/bots/:id/settings`),
stored as rows (`BotDirectives`), each dated. Toggled-off directives are kept (re-enableable)
but not injected. In-conversation capture is **not in v1** — automatic promotion that
misfires is worse than a form.

**Evolved traits** — answer (c). A short **list of items** describing how the bot has
changed: the shared jokes, the shorthand, the tone the relationship has settled into. Slow
by design — personality that shifts hourly is noise, not character.

`[DECIDED]` (§4.7 step 3) — **the evolved layer is a list of short trait items** (`BotTraits`:
id, text ≤ `Turn:MaxTraitChars` = 200, created-at, source message, retired-at; null = active;
items are never deleted). The prompt shows the active items with their ids (`[12] teases them
about their cooking`) so the bot can retire by id.

- **Who changes it.** The bot, from inside a turn (envelope `traits`; **creator's
  conversation only**, evolution switched on; guardrails in §4.7), and the admin on the
  personality page (add, edit, remove). Other users' conversations never influence it, even
  though they see the result — the bot's personality is the creator's, and invitees meet
  whoever the creator has shaped. There is no free-text rewrite of the layer and **no message
  watermarks**: the bot changes the list a few items at a time, as it happens.
- **Bounded.** Core and directives are never reachable from the envelope; the list is capped
  by count (`Turn:MaxTraits` = 20), per-item length, total length (`Turn:MaxTraitsTotalChars`
  = 2000) and rate (`Turn:MaxTraitChangesPerDay` = 3). A human edit or revert arms a
  **cooldown** (`Evolution:CooldownHours`, 12) during which the bot's own trait changes are
  dropped, so a human correction is never immediately overwritten.
- **Versioning is required, not optional.** `PersonaVersions` (one row per version, newest by
  Id is current; older versions are never mutated). **Every change appends a version** holding
  a JSON snapshot of the active items plus the rendered text, with sources `Initial` (empty
  baseline created with the bot), `BotTurn`, `UserEdited`, `Revert` (restores the active set
  from a version's snapshot, item ids kept; the revert itself is a visible new version),
  `Consolidation`, and the historical `Evolution`. The admin reads the history, diffs it, and
  reverts from the personality page. A personality that drifts somewhere unwanted with no undo
  is a bad failure mode — and slow, cumulative drift is exactly the kind you notice late.
- **Consolidation** is the only periodic pass left. It is armed (§12b) only when more than
  `Turn:ConsolidateAbove` (12) items are active and the cooldown has passed (measured from the
  newest version of any source). One **utility-model** call (core + directives as constraints,
  logged `PersonaEvolution`, `Evolution:MaxTokens` = 4096) rewrites the list into fewer merged
  items; the result must be a non-empty JSON array of strings (inline `<think>` stripped), or the
  pass fails and retries. **Token limits:** the prompt is bounded by `Evolution:MaxInputTokens`
  (4000; fixed instructions + core + directives count against it) — a longer list is consolidated
  in chunks, oldest first, and nothing is written until every chunk succeeded. A context-length
  rejection or `finish_reason=length` is deterministic: the chunk is split in two and retried
  once within the attempt, else the work item is dead-lettered at once (§12b) with an actionable
  reason. Human trait add/edit obeys the same count/length/total caps as the envelope (400).
  **Output floor:** consolidation must not erase the personality (a real model once merged 40
  traits into one). The prompt states a target range — at least `Evolution:MinTraitsAfter`
  (default half of `Turn:ConsolidateAbove`, never more than the input), at most
  `Turn:ConsolidateAbove`; chunks get proportional shares — and a result below the floor is
  logged and **not applied** (a retryable failure). Chunk results that together are still above
  `Turn:ConsolidateAbove` get one final pass over the merged list when it fits the budget; if
  that pass fails, the chunk results are applied as they are.
- **Legacy.** A bot with prose from the old rewrite pass gets it as **one legacy item** on
  first read; older prose versions are read as one item too.
- **Switch.** Evolution can be turned off per bot (`Bot.EvolutionEnabled`, toggle on the
  personality page) for someone who wants a fixed character; the bot is then not offered the
  `traits` field and consolidation does not run.

*Historical (Phase 5, superseded by §4.7 step 3):* the evolved layer was one prose document,
rewritten by a worker (`PersonaEvolutionService`) once ≥ 40 new creator messages had passed
and the cooldown had elapsed, tracked by a watermark (`Bot.EvolutionUpToMessageId`, dropped
in T4's `DropWatermarks` migration); a human edit was treated as the new baseline.

Resolved `[OPEN]`s — generation parameters stay on the **preset** in v1 (bot-level override
revisited in Phase 8); import/export is **not in v1**; the per-bot evolution switch is
**in**, as above.

Verified end-to-end (Phase 5, real model; re-verified for the list against the mock by
`traits.mjs` / `phase5-mock.mjs`): the next prompt carries the layers in order (core → evolved →
directives), the bot obeys a standing directive, and the admin reads the history, edits, and
reverts.

---

## 3. LLM Presets `[DECIDED]`

Per-user configuration objects describing how to reach a model.

Fields:

| Field | Notes |
|---|---|
| Provider type | `Ollama`, `OpenAI`, `OpenAICompatible`, `GoogleAIStudio` — see §4.1 |
| Base endpoint | Blank permitted for providers with a well-known default (e.g. OpenAI) |
| API key | Blank permitted for providers that don't need one (e.g. local Ollama). Stored encrypted — see §7.3 |
| Generation model | The chat/completion model — the bot's actual voice |
| Utility model | A second **generation** model for background chores: rolling summaries (§5.3) and trait-list consolidation (§2.4). Usually smaller and cheaper than the generation model. Defaults to the generation model when blank |
| Embedding model | Text → vector, for memory search (§5.4). **Locked once a bot uses the preset** (§5.7) |

The three models do different jobs and are not interchangeable: the embedding model produces
vectors and cannot generate text at all; the generation model writes the bot's replies and is
chosen for quality of voice; the utility model generates too, but only for machine-read
structured output nobody sees, so it can be a much cheaper model. Separating utility from
generation matters because background passes run on the bot admin's key (§5.9.1),
and paying flagship prices to turn chat into JSON is waste.

The preset editor UI includes a **"Load models"** action that queries the provider's model
listing endpoint using the entered endpoint + key and populates the model dropdowns.

`[DECIDED]` — v1 preset fields: **temperature**, **max output tokens**, and **request
timeout** (all editable in the preset editor, defaulted server-side). Context window size,
embedding dimensionality (deferred to §5.4, where it is detected on first embed), and rate
limiting are out of scope for v1.

`[DECIDED]` — validation: a **"Test connection"** action probes the endpoint's model listing
using the preset's endpoint + key (implemented; UI button on the preset editor). A provider
that becomes unreachable mid-conversation surfaces as a **failed LLM interaction** (§4.4)
with the HTTP status and error payload — the user sees a failure notice in chat, the log
carries the detail. Transient failures are retried with backoff (§4.5).

---

## 4. LLM Integration Layer

### 4.1 Abstraction `[DECIDED]`

Bots never talk to a provider directly. Every model call goes through
[Allm](https://github.com/jncchds/ALLM), a library shared with abook and its siblings. Allm owns
the wire formats, timeouts, retries, parameter fallback (a parameter the server refuses is dropped
and the call repeated), reasoning extraction, error classification, finding JSON in an answer (also
the envelope's `reply` while it streams, `StreamingJsonField`) and estimating tokens. AChat holds no provider
code: **a missing feature belongs in Allm**, not here.

`[DECIDED]` — `AChat.Core.Interfaces.ILlmProviderFactory` maps a preset to Allm clients:

- `CreateChatClient` → `ILlmChatClient` (`CompleteAsync`, `StreamAsync`)
- `CreateEmbeddingClient` → `ILlmEmbeddingClient`, used only through `EmbedTextsAsync`: it sends the
  text as is, without Allm's task prefix, because the stored vectors were made that way (§5.7)
- `CreateModelLister` → `ILlmModelLister` for the "Load models" button

| Family | API | Blank endpoint means |
|---|---|---|
| `OpenAICompatible` | OpenAI-shaped `/v1` | `https://api.openai.com/v1` |
| `OpenAI` | OpenAI | `https://api.openai.com/v1` |
| `Ollama` | Ollama's own `/api` (a saved `/v1` address still works) | `http://host.docker.internal:11434` |
| `GoogleAIStudio` | Gemini's own API; embeddings stay on its OpenAI layer, which made the stored vectors | Google's public address |

Failures are `LlmException` with a `Kind` (`ContextTooLong`, `Busy`, …), the HTTP status and the
provider's error body (capped at 2000 characters).

### 4.2 Streaming `[DECIDED]`

- Streaming is used **server-side** wherever the provider supports it.
- If the client supports streaming, tokens are relayed to it as they arrive.
- **SignalR** is the web transport.

`[DECIDED]` (v1):

- **Event schema**: `chat.started {botId, messageId, retry, source, userContent?, createdAt}`
  (sent as soon as the user's turn is persisted, before streaming begins; the text and source
  let a tab that didn't start the run show the turn — §2.6), `chat.delta {delta}`, `chat.reasoning {delta}`,
  `chat.completed {assistantMessageId, content, complete, promptTokens, completionTokens,
  totalTokens, recalledMemoryIds}`, `chat.stopped {}`, `chat.failed {message}`.
  Hub methods: `SendAsync(botId, content)`, `RetryLastAsync(botId)`, `StopAsync(botId)`,
  `ReattachAsync(botId)`.
- **Generation outlives the browser.** A run executes detached from the page that started
  it (background task in its own DI scope). A mid-generation disconnect — navigation, tab
  close, network drop — drops only the relay: the run continues, and the finished reply is
  in the timeline when you come back. A returning or reconnecting client can adopt an
  in-flight run (`ReattachAsync`) and receive the tail. Relay callbacks are best-effort:
  a dead watcher never fails or cancels the run.
- **One run per (bot, user).** A second send while a run is in flight is refused, so two
  tabs cannot double-spend the key. Runs live in `ChatRunCoordinator`, shared by the hub and
  the Telegram bridge (§2.6); events go to the SignalR group of the (bot, user), so every
  open tab streams the run, whoever started it.
- **Stop is explicit.** `StopAsync` cancels the in-flight call; the partial is persisted
  as an assistant message with `IsComplete = false`, and the interaction is logged as
  cancelled ("Stopped by the user."). If the model had already finished and only the tail
  was cut off, the call is counted as **completed**, not stopped. Allm names the finish reason on a
  chunk of its own (`LlmStreamChunk.FinishReason`) as soon as it is known; a stop or a dropped
  connection after it costs only the token counts.

### 4.3 Reasoning models `[DECIDED — v1]`

Reasoning/thinking content is explicitly stored (§4.4). v1: it is **shown to the user,
collapsed by default** (an expandable "thinking" block under the reply), and **not fed
back** into subsequent turns (prompts carry persona + history only). Whether reasoning
should inform later turns is deferred to Phase 3 (prompt assembly).

### 4.4 Interaction audit log `[DECIDED]`

**Every** LLM interaction is persisted, including failures. Recorded fields:

- Full request (messages as sent, parameters)
- Reasoning content, if any
- Response content
- Token counts (prompt / completion / total)
- Endpoint and model used
- `[OPEN]` additions: timestamps + latency, provider type, preset id, bot id, conversation
  id, user id, purpose (chat / embedding / summarisation / persona evolution; memory-extraction on rows written before §4.7), HTTP status,
  error message and provider error payload, retry count, estimated cost, finish reason.

Plus a **UI to browse individual interactions** — filterable by bot, user, and outcome, with
the request/reasoning/response readable in full. This is the primary debugging tool for
"why did my friend say that", alongside the memory viewer (§5.3).

abook's `TokenUsageRecord` is the closest existing model and covers roughly the second half
of that field list (counts, endpoint, model, failed flag, failure reason, `CreatedAt`, soft
delete). The content fields and the viewer are new — see §11a delta 2.

`[DECIDED]` (Phase 8) — **retention & pruning.** The log is the table that dominates
database size (it stores full request/response text). A background worker
(`InteractionRetentionService`) prunes interactions older than `Retention:InteractionDays`
(default **90**; `0` = keep forever) in batches of 5,000, every `Retention:IntervalHours`
(default 6) — a data change made through the application, never by hand. Request bodies are
stored **verbatim** (no deduplication): at AChat's row counts, simplicity and full
debuggability outweigh the storage cost. The log remains admin-scoped (§2.5.3).

### 4.5 Retries & failure handling `[DECIDED]`

`[DECIDED]` (Phase 8):

- **Retry policy** — transient failures (connection errors, timeouts, HTTP **408/429/5xx**)
  are retried with **exponential backoff + jitter** (base `RetryBaseDelayMs`, default
  1000 ms, doubling per attempt, capped), up to `MaxRetries` extra attempts (default **2**).
  **Non-transient 4xx is never retried** — it is surfaced immediately. A user stop is never
  retried and propagates as a cancel, not a failure.
- **Timeouts** — per-preset `TimeoutMs` (default 120 s): the whole call; for a stream, the wait for
  the first piece and the longest silence between two, never the whole reply.
- **What the user sees** — after retries are exhausted (or on a non-transient error), a single
  failure notice appears in chat (`chat.failed`) with the HTTP status and the provider's
  message; there is no mid-stream retry. The interaction log records the terminal status.
  (Supersedes the "no automatic retry" note in §3, which predates Phase 8.)
- **Token limits in background passes** — consolidation (§2.4) and the rolling summary
  (§5.3) bound their prompt by an input budget (`Evolution:MaxInputTokens`,
  `Chat:SummaryMaxInputTokens`) and split longer input into chunks/steps. A context-length
  rejection (`LlmErrorKind.ContextTooLong`) or `finish_reason=length` is
  deterministic — the same request fails again — so the pass shrinks its input once and
  otherwise fails **permanently**: the work item dead-letters on that attempt (§12b) with a
  reason that names the setting to change. Any other failure keeps the normal retry path.

### 4.6 Tool use / function calling `[DECIDED — dropped; superseded by §4.7]`

> **Superseded.** Tool calling is no longer planned. What `remember(...)` was meant to give —
> the bot recording what matters *in the moment* — is delivered by the structured turn
> envelope (§4.7), with no tool-call round-trip. The text below is kept for history.

No tool calling in v1. The "agentic" character of AChat comes from autonomous memory
formation and retrieval, not from external actions. Reminders are the most likely first tool
if this is ever revisited.

Design consequence: the provider abstraction (§4.1) needs no tool-call round-trip, and the
message model needs no `ToolCall` / `ToolResult` entities. Keep the `Message` role enum open
enough that adding them later is additive rather than a migration of existing rows.

**Candidate tools, in likely order, when this is revisited:**

1. **`remember(...)`** — let the bot deliberately note something for later, instead of relying
   only on passive extraction (§5.3). Attractive because the bot knows in the moment what
   matters ("I should remember she asked me not to bring this up again") in a way a
   after-the-fact extraction pass over transcript text does not. It complements extraction
   rather than replacing it: passive extraction catches what the bot did not think to record.
2. **Reminders** — the one outward action a friend plausibly needs, and the only reason a bot
   would ever message first (§2.3).

Both are worth keeping in view while designing §5, since `remember(...)` writes to exactly the
same `Memory` table extraction does. The schema should not assume extraction is the only
writer.

### 4.7 Structured turn envelope `[DECIDED — implemented: reply, mood, memories, traits; extraction and prose evolution retired]`

**Decision.** Every chat turn returns one JSON object instead of bare text. The bot says its
reply *and* reports what the turn changed — in the same call, with the same context it used to
answer. This replaces the tool-calling plan (§4.6) and, in time, the separate background
passes for memory extraction (§5.3) and persona evolution (§2.4). The rolling summary
(§5.3) stays a background job — it is a rewrite of old history, not a reaction to a turn.

Why: the bot knows in the moment what mattered ("she asked me not to bring this up again",
"we've settled into teasing each other") in a way an after-the-fact pass over transcript text
does not, and it costs no extra calls. The price is that the generation model must produce
valid JSON, and that the bot is now its own scribe — hence the guardrails below.

**Shape** (field order is part of the contract — `reply` first, see Streaming):

```json
{
  "reply": "text shown to the user",
  "mood": "short free-text state, or null to leave unchanged",
  "memories": [ { "content": "…", "kind": "Fact|Preference|Event|Relationship", "importance": 1 } ],
  "traits": { "add": ["short observation"], "retire": [12] }
}
```

- **`reply`** — the only field the user sees. Required; everything else is optional and
  defaults to "no change".
- **`mood`** — the bot's own current state toward this person (e.g. "playful", "worried
  about her exam"). Stored on the `Conversation` (per `(bot, user)`, like everything
  relational), injected into the next prompt right after the time line, and shown in the UI.
  It is *state, not personality*, and it is never versioned — but it must **not swing**: it
  is a natural consequence of the conversation, a slow-moving undercurrent, not a per-message
  reaction. The prompt says so (keep the current mood unless something in the conversation
  genuinely shifted it; most turns return null) and shows the model how long the current mood
  has held. The server damps it too: a change is accepted only if at least
  `Turn:MoodMinTurns` (default 6) turns **and** `Turn:MoodMinMinutes` (default 30) have passed
  since the last one; earlier changes are dropped and noted on the interaction. Capped in
  length; null means unchanged, empty string clears it.
- **`memories`** — things worth remembering, `content`, `kind`, `importance` (§5.3).
  Written through the **existing pipeline**: embed, dedupe/supersede against the scope,
  never overwrite a `UserEdited` row, `Source = BotRemember` (already in the enum),
  `SourceMessageId` = the assistant message. At most `Turn:MaxMemories` (default 3) per turn;
  the instruction is to record durable facts and events, not pleasantries — `[]` is normal.
- **`traits`** — drift in the bot's *evolved layer* (§2.4). Applies **only in the creator's
  conversation**; the field is not offered to the model in anyone else's. `add` appends short
  observations; `retire` removes earlier ones by id (ids are shown in the prompt).
  Directives and core are not reachable from here.

**Evolved layer becomes a list.** To make per-turn changes safe and reviewable, the evolved
layer changes from one rewritten prose document to a list of short *trait items*, each with
an id, text, timestamp and the message that produced it. Every change still creates a
`PersonaVersion` row (source `BotTurn`), so history, diff and revert (§2.4) keep working
unchanged; the prompt renders the current items as the evolved block. `[DECIDED]` — the
periodic prose-rewrite pass became a slow *consolidation* pass over the trait list only
(§2.4).

**Trait guardrails (step 3, implemented).** Applied only for a complete, valid envelope, and
only when `bot.OwnerId == userId` **and** `Bot.EvolutionEnabled` (otherwise the field is not in
the instructions and is ignored if returned). Retires are applied first (an unknown or inactive
id is ignored), then adds; each applied change spends the budget of `Turn:MaxTraitChangesPerDay`
(3, adds + retires per bot, rolling 24 h, counted from items the bot added or retired).
Adds are refused at `Turn:MaxTraits` (20) active items or over `Turn:MaxTraitsTotalChars`
(2000) in total until something is retired; a single item is clipped to `Turn:MaxTraitChars`
(200); an add equal to an active item is skipped. All changes are dropped during
`Evolution:CooldownHours` after a human edit or revert. Dropped changes are written to
`LlmInteraction.Notes` (`TraitAddDropped…`, `TraitRetireIgnored…`, `TraitsDropped: cooldown…`),
never queued. The creator's `chat.completed` carries `traitChanges {added, retired}` for the
footer line. *Deviation from the brief:* the brief named both the per-item and the total cap
`Turn:MaxTraitChars`; the total is `Turn:MaxTraitsTotalChars`.

**Guardrails** (the bot now edits itself, so these are not optional):

- Trait changes are rate-limited: at most `Turn:MaxTraitChangesPerDay` (default 3) applied
  per bot, and the existing `Evolution:CooldownHours` also resets after a human edit/revert,
  so a correction is not overwritten the next turn. Over-limit changes are dropped and
  recorded on the interaction, not queued.
- The evolved layer has a size cap (items and total characters); over the cap, `add` is
  refused until something is retired.
- `Bot.EvolutionEnabled` off ⇒ `traits` is not offered and any returned is ignored.
- Everything the envelope changed is shown on the message (a small "remembered / changed"
  footer for the creator) and recorded in the §4.4 log, so "why did my friend change" is
  answerable from one place.

**Streaming.** `reply` is the first field, so the relay streams its characters as they arrive
using an incremental JSON string reader (unescaping as it goes); `chat.delta` keeps its
meaning. The remaining fields arrive after the text and are parsed when the object closes.
Reasoning deltas (§4.3) are unaffected — they come on their own channel. On
`chat.completed` the envelope's effects are applied and reported
(`mood`, `rememberedCount`, `traitChanges`).

**Providers and robustness.** Request JSON mode / a JSON schema where the provider supports
it (OpenAI-shaped `response_format`; Ollama `format`; Google `responseSchema`); otherwise
rely on the prompt. Parsing is tolerant (Allm's `JsonExtract`): code fences, prose around the object, a trailing comma. If the
object is unparseable the turn is **not lost** — the raw text is shown as the reply (or the
text recovered from a half-streamed `reply` field), no side effects are applied, and the
interaction is flagged `EnvelopeInvalid` in the log. A truncated reply (`finish_reason=length`)
is a failure as today (retryable, §12b). Stop mid-stream persists the partial `reply` text
only — side effects are applied only for a complete envelope.

**What went away.** Memory extraction: the envelope's `memories` replaced the worker, which
was **removed outright** (no fallback switch; §5.3 keeps its history). Persona evolution:
`traits` replaced the worker; the prose rewrite survives only as the consolidation pass
(§2.4). Summarisation: unchanged. The `Conversation.ExtractionUpToMessageId` and
`Bot.EvolutionUpToMessageId` watermarks were dropped by the `DropWatermarks` migration.
`WorkKind.Extraction` and `InteractionPurpose.MemoryExtraction` stay in the enums so rows
written before the change still read.

**Prompt side.** The system block gains the mood line, the numbered trait items, and the
envelope instructions (schema, when to write a memory, that traits are rare and slow,
that `reply` must be written in character and contain nothing but the reply). History
messages sent back to the model carry the stored `reply` text only — never the envelope —
so the model does not learn to imitate its own metadata.

**Persistence.** `Message` stores the reply text as today; the parsed envelope and what was
applied are stored on the §4.4 interaction (`Notes` records what was dropped); the footer
data (`remembered`, `traitChanges`) travels on `chat.completed`. `Conversation.Mood` (and
`MoodChangedAtMessageId`/`…At`) is new, as is the `BotTraits` table; migrations are authored
with `dotnet ef`.

**Delivery** (each step leaves the app runnable):

1. Envelope + `reply` streaming + tolerant parsing, `mood` end-to-end. Extraction/evolution
   workers unchanged.
2. `memories` through the existing pipeline; the extraction worker is removed.
3. ✅ Trait items, `traits` field, guardrails, footer; evolution worker reduced to the
   consolidation pass.
4. ✅ Dead code and the unused watermarks removed; §2.4, §5.3, §12b and the e2e scripts
   brought up to date.

*Deviations from the plan as built:* the total-length cap on trait items is its own key,
`Turn:MaxTraitsTotalChars` (2000), because the plan reused `Turn:MaxTraitChars` for both;
`Evolution:MaxTokens` (the consolidation call) defaults to 1024 rather than 512; the
`Evolution:MinNewMessages` / `MaxTailMessages` keys no longer exist; and there is no
`Message.Envelope` column.

*Done when*: a turn streams its reply live while the bot sets its mood, records a memory
that is recalled later, and — in the creator's conversation — adds a trait that appears in
the history and reverts cleanly; a model that returns garbage still produces a visible reply.

---

## 5. Personality & Memory `[PROPOSED]`

The product's differentiator. Everything below is a concrete proposal to argue with, not a
settled decision.

**Governing split** (from §2.5): *persona is global to the bot and owned by its admin; memory
is local to the `(BotId, UserId)` relationship.*

### 5.1 Scope `[DECIDED]`

- **Per bot.** Each bot has its own memory. Nothing is shared across a user's bots — a friend
  knows only what it was told.
- **Per user.** Each user of a shared bot has a separate memory scope.

Every memory row therefore carries `(BotId, UserId)`, and every retrieval filters on both
before ranking. This doubles as the pgvector scan-narrowing filter (§6).

### 5.2 Three layers `[DECIDED — all three layers implemented (Phases 3–4)]`

A bot's knowledge of a user is assembled from three sources with different lifetimes:

| Layer | Entity | Lifetime | Role in the prompt |
|---|---|---|---|
| **Recent history** | `Message` | Verbatim, always retained | The last N turns, in full |
| **Rolling summary** | `ConversationSummary` | One row per `(bot, user)`, rewritten | Narrative continuity for everything older than the recent window |
| **Long-term memory** | `Memory` | Discrete, embedded, searchable | Facts recalled by relevance regardless of age |

Summary and memory serve different jobs and are both needed: the summary keeps the *shape* of
the relationship ("you have been talking about her thesis for weeks"), while memories recall
*specifics* that similarity search can surface from months back ("her sister is named Ann").

### 5.3 Memory formation `[DECIDED — implemented in Phase 4; extraction worker retired by §4.7]`

Two things form what the bot knows of a relationship, and neither blocks a turn:

**Memories — written by the bot, in the turn.** The bot records memories itself in the turn
envelope (§4.7, `memories`): durable facts and meaningful events, not pleasantries — `[]` is
the normal outcome, and at most `Turn:MaxMemories` (3) are taken per turn. Each candidate goes
through the memory pipeline (`MemoryWriter`):

- **Embedding**: embedded with the preset's embedding model.
- **Deduplication**: compared to the nearest existing memory in scope: similarity ≥
  `Memory:DedupThreshold` (0.92) → drop (duplicate); ≥ `Memory:SupersedeThreshold` (0.85) →
  supersede (insert new, link the old row's `SupersededByMemoryId`); otherwise insert. A
  `UserEdited` neighbour is never superseded — the candidate is dropped instead, so a human
  correction always wins.
- **Provenance**: `Source = BotRemember`, `SourceMessageId` = the assistant message; the call
  that produced it is the turn's §4.4 interaction (purpose `Chat`).

Memories are applied only for a complete, valid envelope; a garbled one loses nothing the user
sees and writes nothing.

**Rolling summary — a background pass.**

`ConversationSummary` is refreshed by a work-queue pass (§12b) when the un-summarised tail exceeds a
token threshold: it takes the previous summary plus the newly-aged-out messages and rewrites
the summary in place.

`[DECIDED]` (Phase 3; now armed by the §12b producer every `Work:TickSeconds`) — the pass covers conversations whose
un-summarised tail (messages after the summary's watermark, `CoversUpToMessageId`) exceeds
`Chat:SummaryTailTokens`. It rewrites the single summary row in place and advances the
watermark; a failed pass leaves the watermark untouched so the same tail retries on the
next sweep. The summary prompt requires recording every personal detail the user has shared
(names, dates, plans, preferences) — the bot must be able to answer questions about any of
them later. A pass that ends `finish_reason=length` is treated as a failure: a truncated
summary must never replace a good one. **Token limits:** the prompt is bounded by
`Chat:SummaryMaxInputTokens` (4000; instructions + previous summary count against it). A
longer tail is summarised in **steps**, oldest first; each step folds its messages in and
advances the watermark in the same commit, so the summary always matches what it covers and a
later failure loses nothing. At most `Chat:SummaryMaxSteps` (8) steps run per pass; the
producer re-arms the rest. A single message larger than the budget is clipped in the prompt.
A context-length rejection or `finish_reason=length` halves the step once, else the item
dead-letters at once (§4.5, §12b). Output cap `Chat:SummaryMaxTokens` = 4096 (reasoning
models think first); the requested length is `Chat:SummaryTargetTokens` (800). Inline
`<think>` is stripped. Verified end-to-end: a bot recalled facts planted
far outside its recent-history window, and reacted correctly to a multi-hour silence.

#### 5.3.1 Historical: the background extraction pass (retired)

Until §4.7 step 2, memories were written by a separate worker, not by the bot. It is gone — the
`Extraction:*` settings, the `Conversation.ExtractionUpToMessageId` watermark (dropped by the
`DropWatermarks` migration) and the extraction handler no longer exist; `WorkKind.Extraction`
and `InteractionPurpose.MemoryExtraction` stay in the enums so old queue and log rows still map.
Kept here as the history of the decision, not as spec.

A background service — `MemoryExtractionService` — read new messages and writes
memories. It was **not** in the request path.

- **Trigger**: after a turn completes, enqueue the `(BotId, UserId)` pair. The worker debounces
  — it runs when either *M* new messages have accumulated or the conversation has been idle
  for *T* minutes, so a fast back-and-forth produces one extraction pass rather than twenty.
- **Method**: one LLM call over the new messages, using the bot's preset, prompted for
  structured JSON — a list of candidate memories, each with `content`, `kind`, and
  `importance`. Instructed to record durable facts and meaningful events, not pleasantries.
- **Embedding**: each accepted candidate is embedded with the preset's embedding model.
- **Deduplication**: before insert, similarity-search existing memories in scope. Above a
  high threshold (~0.92) the candidate is dropped or merged into the existing row rather than
  stored twice; otherwise inserted.
- **Every extraction call is logged to §4.4** with purpose `MemoryExtraction`, like any other
  LLM interaction.

`[DECIDED]` (Phase 4, superseded) — extraction ran in the same 15s sweep, on a separate watermark
(`Conversation.ExtractionUpToMessageId`) so the two passes are independent. Trigger:
`Extraction:MinNewMessages` (default 8) new messages since the watermark, or the
conversation idle for `Extraction:IdleMinutes` (default 10). One LLM call over the tail
(`Extraction:MaxTailMessages`, default 40) on the **utility model** (`LlmPreset.UtilityModel`,
falling back to the generation model), prompted for a JSON array of at most
`Extraction:MaxCandidates` (default 10) candidates, each `{content, kind, importance}` —
kind one of Fact / Preference / Event / Relationship, importance 1–5. The model is
instructed to return `[]` for small talk; an empty array is a normal outcome. Candidates
are embedded with the preset's embedding model, then each is compared to the nearest
existing memory in scope: similarity ≥ `Memory:DedupThreshold` (0.92) → drop (duplicate);
≥ `Memory:SupersedeThreshold` (0.85) → supersede (insert new, link the old row's
`SupersededByMemoryId`); otherwise insert. A `UserEdited` neighbour is never superseded —
it is dropped instead, so a human correction always wins. The watermark advances only
after a pass fully succeeds; a failed pass leaves it untouched for retry. Every pass is
logged to §4.4 with purpose `MemoryExtraction`.

Verified end-to-end: planted facts (dog, preference, upcoming job) buried under filler
turns outside the 4-message recent window were recalled by name in a later question, the
interaction log recorded the exact recalled memory ids, and a viewer edit to a memory
(adding a detail) flowed into the bot's next answer.

### 5.4 Retrieval `[DECIDED — implemented in Phase 4]`

On each turn, before calling the model:

1. Embed the incoming user message (optionally with the previous turn for context).
2. Cosine search (§6) scoped to `(BotId, UserId)` and to rows whose `EmbeddingModel` matches
   the preset's current one (§5.7).
3. Rank and take the top *K* above a score floor.
4. Always include pinned memories regardless of score.

**Ranking** is not similarity alone. Score combines three signals, weights configurable in
`appsettings.json`:

```
score = w_sim · similarity
      + w_imp · (importance / 5)
      + w_rec · exp(-age_days / halflife)
```

Recency matters because a friend should favour what is currently true; importance lets
the bot mark "she got the job" above "she likes oat milk". Defaults need tuning against
real conversations — treat the initial numbers as guesses.

`[DECIDED]` (Phase 4) — implemented as `MemoryRetriever` (raw SQL cosine search scoped to
`(BotId, UserId)`, active and non-superseded rows, `EmbeddingModel` matching the preset's
current one, then ranked in C# with the formula above). Defaults:
`Memory:TopK` = 5, `Memory:ScoreFloor` = 0.35, weights 0.6 / 0.2 / 0.2, half-life
`Memory:RecencyHalflifeDays` = 30. Pinned memories are always kept (they bypass the floor
but are still ordered first). The selected memories are rendered into the prompt block with
relative ages (§5.9), the ids are reported in the `chat.completed` hub event and stored on
the interaction log row (`RecalledMemoryIds`) so the user can see exactly which memories
shaped an answer. `LastRecalledAt` / `RecallCount` update on every use. A failed retrieval
(offline endpoint, missing embedding model) degrades gracefully: the turn proceeds
without memories and a warning is logged — a friend who occasionally forgets is better than
one who stops talking.

### 5.5 Prompt assembly `[DECIDED — implemented in Phases 3–4]`

```
┌ system ────────────────────────────────────┐
│ 1. Persona (§2.4)   — core, then evolved traits, then directives last
│ 2. Current time     — wall clock in the user's timezone (§5.9)
│ 3. Retrieved memories — top-K, rendered with relative ages
│ 4. Rolling summary  — the relationship so far, anchored to last interaction
└────────────────────────────────────────────┘
  5. Recent messages  — last N turns verbatim, oldest first, with gap markers
  6. The user's new message
```

Directives come **last** within the persona block so the most recent explicit instruction sits
closest to the generation and wins ties against evolved traits.

**Budget.** Each block gets a share of the context window, declared in config rather than
hardcoded, with the recent-history block absorbing whatever the others do not use. Starting
point: persona 10%, memories 15%, summary 10%, recent history 50%, reserved for the response
15%. Blocks are filled in priority order and truncated at their ceiling — persona is never
truncated, memories drop lowest-scored first, history drops oldest first.

`[DECIDED]` (Phase 3) — v1 has no context-window detection, so the budget is computed
against an assumed window (`Chat:AssumedContextTokens`, default 32 000) with the shares
`Chat:BudgetPersonaPercent` / `BudgetSummaryPercent` / `BudgetHistoryPercent` (default
10/10/50). Token counts are estimated as characters/4 until a real tokenizer is available.
The summary is truncated from its beginning (its most recent content is kept); history
drops oldest first; persona is never truncated.

`[DECIDED]` (Phase 4) — the memory block is implemented: retrieved memories render as
bullet lines, each with its relative age ("about 3 days ago") so the bot can frame old facts
as old. Memory lines that do not fit the `Memory` share are skipped (never truncated
mid-line); pinned memories are kept first. The full block is dropped if nothing fits.

### 5.6 Lifecycle and user control `[DECIDED — implemented in Phase 4]`

- **Superseding**: when the bot records a memory that contradicts an existing one, the old
  row is marked `SupersededByMemoryId` rather than deleted — the history stays inspectable.
- **No automatic forgetting** in v1. Memories are not deleted by age; recency handles
  relevance through ranking instead. Simpler, and irreversible deletion of a friend's memory
  is a bad default.
- **A memory viewer is mandatory, not optional.** Per bot, the user can list, search, edit,
  pin, and delete their own memories, plus "forget everything". This is the only way to answer
  "why did my friend say that", and the only remedy when the bot records something wrong.
  Edited rows are flagged so the bot never silently overwrites a human correction.
- A user's memories are visible only to that user — including to the bot admin (§2.5.2).

`[DECIDED]` (Phase 4) — all of the above is implemented:

- Supersede, not delete: the memory pipeline links the old row via `SupersededByMemoryId`; the
  viewer renders those rows in a separate *History* section (faded, read-only, no
  supersede cycle possible from there).
- No automatic forgetting — the only deletion path is the user's explicit forget.
- Viewer (per bot): list (newest first), search (case-insensitive on content), edit
  (re-embeds the row with the preset's embedding model when the content changes, sets
  `Source = UserEdited`), pin/unpin, forget (soft delete: `IsDeleted = true`, still
  inspectable in History), and *Forget everything* for the bot.
- Manual add is **not** in v1 — the user edits what the bot recorded rather than
  authoring facts from scratch. Simpler, and it keeps the bot-vs-correction
  boundary clean (see §5.10, q2).
- Every endpoint is scoped to the caller's `(BotId, UserId)`; other users' rows for the
  same bot are never returned.

### 5.7 Embedding model stability `[DECIDED]`

Embeddings from different models are not comparable. If a bot's embedding model changes,
every stored memory becomes unsearchable — silently, with retrieval returning nothing useful
and the bot appearing to have amnesia with no error raised anywhere.

**Primary rule: the embedding model of a preset cannot be changed while any bot uses that
preset.** The field is locked in the preset editor, with the blocking bots named. To change
it, the admin detaches or deletes those bots first.

That closes the main hole cheaply, but two paths remain open and still need handling:

- **Reassigning a bot to a different preset** whose embedding model differs. Either block this
  the same way, or accept it and re-embed. Re-embedding is the friendlier option — losing a
  friend's memories to change providers is a harsh penalty. `[OPEN]`
- **Changing a preset's endpoint** while keeping the model name. Same name at a different
  provider is not guaranteed to produce comparable vectors. Low risk, worth a warning rather
  than a block.

**Therefore keep `EmbeddingModel` and `EmbeddingDimension` on every memory row anyway.** They
are cheap, they make the mismatch detectable instead of silent, and they are what any
re-embedding path needs. Retrieval filters on a match; a non-empty mismatch surfaces as a
visible "re-indexing required" state rather than an empty result set. The columns must exist
from the first migration — adding them after rows exist means re-embedding blind.

### 5.8 Schema sketch `[DECIDED — implemented in Phase 4]`

```
Memory
  Id, BotId, UserId                     -- scope, composite index
  Kind                                  -- Fact | Preference | Event | Relationship
  Content            text
  Embedding          vector             -- dimensionless, see §6
  EmbeddingModel     text
  EmbeddingDimension int
  Importance         int                -- 1..5, set by the bot (formerly extraction)
  IsPinned           bool
  Source                                -- Extraction (historical) | UserEdited | BotRemember (§4.7)
  SourceMessageId    int?               -- provenance, for the viewer
  SupersededByMemoryId int?
  CreatedAt, LastRecalledAt, RecallCount
  IsDeleted

ConversationSummary
  Id, BotId, UserId                     -- unique together
  Content            text
  CoversUpToMessageId int
  TokenCount, UpdatedAt
```

`[DECIDED]` (Phase 4) — the implemented schema matches the sketch exactly (migration
`AddMemoryExtractionWatermarkAndRecall` added `Conversation.ExtractionUpToMessageId` — dropped again in §4.7 step 4 — and
`LlmInteraction.RecalledMemoryIds` on top). `EmbeddingDimension` is stored on every row
so a model mismatch is detectable, per §5.7. `Kind` and `Source` are stored as integers
(EF's default enum mapping) — raw SQL projections must read them as int.

### 5.9 Temporal awareness `[DECIDED]`

A conversation with a friend is time-sensitive: the bot should know that three days passed
since you last spoke, that it is now late at night, that something it remembers happened
weeks ago rather than yesterday. Without this the bot reads as picking up mid-sentence after
an absence, which breaks the illusion faster than almost anything else.

Concretely, four places carry time into the prompt:

1. **Current time** in the system block — the wall-clock time and date at the moment of the
   request, in the *user's* timezone.
2. **Gap markers** in the recent-history block. When the interval between two consecutive
   messages exceeds a threshold, render a marker between them (`— 3 days later —`) rather than
   leaving them adjacent. Only gaps above the threshold are marked, so ordinary exchanges stay
   clean.
3. **Relative ages on memories.** Retrieved memories render with their age ("about three weeks
   ago"), not as timeless assertions, so the bot can say "didn't you mention that a while
   back?" instead of treating a month-old fact as fresh news.
4. **Last-interaction time on the summary**, so the summary block itself is anchored.

Consequences:

- **Every `Message` and `Memory` needs a trustworthy `CreatedAt`.** Store UTC, render in the
  user's zone.
- **A user timezone setting is required.** Without it, "it is late at night" is wrong for
  anyone not co-located with the server. `[DECIDED]` — **both**: captured from the browser
  (`Intl.DateTimeFormat().resolvedOptions().timeZone`) at login and stored on the user,
  with a manual override in the app (sidebar → ⏰, IANA name validated server-side).
  Prompts render "now" in the user's zone.
- Rendering relative time is a **presentation concern of prompt assembly** (§5.5), not stored
  data — the same memory renders as "yesterday" or "last year" depending on when it is
  recalled.

`[DECIDED]` (v1) — **six hours** by default, configurable (`Chat:GapThresholdMinutes`), so
ordinary same-day exchanges stay clean. Absences are told **both ways**: a human-scale
marker ("— 3 days later —") is prefixed to the message after the silence, and the new
message itself carries it when the user returns to a quiet timeline — the bot reads the
absence directly rather than guessing it. Markers ride on the following message rather
than being standalone system messages: several production backends (vLLM/SGLang chat
templates) reject system messages mid-conversation.

### 5.10 Open questions

1. `[DECIDED]` (Phase 4) initial values — K = 5, score floor 0.35, M = 8 new messages,
   T = 10 min idle, weights 0.6 / 0.2 / 0.2, half-life 30 days. All config keys, all
   revisitable without code changes.
2. `[DECIDED]` (Phase 4) — edit only; no manual add in v1 (§5.6).
3. `[DECIDED]` (v1) — persona is static text; no memory placeholders. Memories are
   assembled at prompt time (§5.5), so there is nothing to reference from the persona.
4. `[OPEN]` — no onboarding step in v1. The first message goes to a fresh, memory-less
   friend; the bot can record memories from turn one.
5. `[OPEN]` — the summary is not user-visible or editable in v1. It is an internal
   continuity device; memories (§5.6) are the user-facing record. Revisit if users ask.

---

## 6. Persistence `[DECIDED]`

- **Entity Framework Core** over **PostgreSQL** with the **pgvector** extension.
- Embeddings stored in a **variable-length** vector column, so presets with different
  embedding models/dimensions can coexist.
- **Migrations are applied automatically on application start.** The database is never
  upgraded by hand.
- Migrations are authored during development with the `dotnet ef` tool. They are never
  hand-written or hand-applied.
- **Manual database access during development is read-only.** Connecting to the database to
  check something is fine; issuing anything other than `SELECT` by hand is not. All schema
  changes go through migrations and all data changes go through the application. This is a
  rule about human/agent interaction with the database, not a constraint on the test suite —
  automated tests may write freely to their own disposable database.

**Precedent from abook** — the same approach is already in production there:

- `HasColumnType("vector")` with no dimension, `options.UseNpgsql(cs, o => o.UseVector())`,
  and `Pgvector.EntityFrameworkCore` referenced from both `Infrastructure` and `Api`.
- Similarity search is **raw SQL**, not LINQ: `ORDER BY "Embedding" <=> {query}::vector
  LIMIT {topK}`, with `1 - (embedding <=> query)` projected as the score, and a `WHERE`
  clause scoping to the owning entity before ranking.
- The vector service takes `IDbContextFactory<AppDbContext>` and opens a short-lived context
  per call, so concurrent retrievals never share a context.

AChat's equivalent scopes on `(BotId, UserId)` instead of `BookId` — see §2.5.

`[OPEN]`:

- Variable-length vectors cannot use a standard pgvector index (ivfflat/hnsw require fixed
  dimensions), and abook indeed has **no vector index** — every search is a sequential scan
  over the scoped rows. That is fine at abook's volumes. AChat's memory table grows per
  message rather than per chapter, so the same choice may not hold. Options: partial indexes
  per dimension actually in use, partitioning by dimension, or accepting the scan because the
  `(BotId, UserId)` filter keeps the candidate set small. **Resolve before the memory feature
  is built** — measure at a realistic row count rather than guessing.
- Concurrency: applying migrations on start with multiple app replicas needs an advisory
  lock. Is multi-replica a requirement at all?
- Soft delete vs. hard delete, audit columns (created/updated/by).
- Backup/restore guidance for the compose stack.

---

## 7. Authentication, Authorization & Secrets

### 7.1 Authentication `[DECIDED]`

JWT bearer tokens.

`[DECIDED]` (v1): **168-hour** lifetime (`Jwt:ExpiryHours`), no refresh tokens (re-login
when expired), signing key from config / `ACHAT_Jwt__SigningKey` (rotation = change the
value, all active sessions re-authenticate). Token stored client-side in **localStorage**.
SignalR connections authenticate with the same JWT: browsers pass it as the `access_token`
query parameter (WS/SSE can't set headers) and the JWT handler reads it in
`OnMessageReceived`.

### 7.2 Bootstrap admin `[DECIDED]`

Three configuration settings govern first-run and recovery:

| Setting | Effect |
|---|---|
| First user login | Login name of the bootstrap admin |
| First user password | Password to set |
| Force set password | Boolean |

On startup:

- If no user exists with that login → create it and mark it **admin**.
- If the user exists **and** force-set-password is `true` → overwrite that user's password
  and mark them **admin**.
- Otherwise → no action.

`[DECIDED]` (v1): **Argon2id** hashing (PHC string, `Konscious.Security.Cryptography.Argon2`),
no password policy, the bootstrap password **may remain in config** (recovery use case),
and **no self-service registration** — users are created by an admin (Admin → Users).

### 7.3 API key storage `[DECIDED]`

Provider API keys are stored **securely** in the database, never returned to the browser in
plaintext, and never logged.

**This is a genuine delta from abook**, which stores provider API keys in plaintext and
passes them straight to `ApiKeyCredential`. AChat's "stored securely" requirement is new
work with no existing implementation to lift.

**Mechanism** `[DECIDED]` — **ASP.NET Core Data Protection**, the standard .NET answer, with
the key ring persisted to PostgreSQL via
`Microsoft.AspNetCore.DataProtection.EntityFrameworkCore`:

```csharp
services.AddDataProtection()
        .PersistKeysToDbContext<AppDbContext>()
        .SetApplicationName("achat");
```

Persisting to the database rather than the filesystem is what makes this work in a container:
no extra volume to mount, no key ring lost on `docker compose down`, and the keys travel with
a database backup. `SetApplicationName` is required — without it the purpose string derives
from the entry assembly and a rename silently invalidates every stored key.

Rules that follow:

- Keys are encrypted on write with an `IDataProtector` scoped to a fixed purpose string.
- The API never returns a key to the browser. Preset responses carry a boolean
  `hasApiKey` and, at most, a masked tail (`sk-…4f2a`).
- An empty submitted key on update means "leave unchanged", not "clear it" — clearing needs
  an explicit action.
- Keys are never logged, and are redacted from the §4.4 interaction log's stored request.

`[OPEN]` — key rotation policy, and behaviour when the key ring is lost (every stored API key
becomes undecryptable; the app must fail gracefully and prompt for re-entry rather than
crash on startup).

### 7.4 Authorization `[DECIDED]`

`[DECIDED]` (Phase 8) — **two roles, admin and user; no others.** Bot ownership is a
relationship (`Bot.OwnerId`), not a role — the creator is the *bot* admin for that bot, the
system **admin** manages accounts.

- **System admin** can see all users and manage them: create (§7.2), **enable/disable**, **reset
  a password**, and **delete**. Disabling takes effect immediately — the account is refused at
  login *and* on every authorized request (an `ActiveUser` authorization requirement), not just
  after re-login. An admin cannot disable or delete **themselves** (no self-lockout).
- **Deleting a user** is blocked when they own bots or have logged LLM interactions (the audit
  log references them) — disable such a user instead. Otherwise their conversations, bot access,
  and access requests cascade away.
- **Bot owners** manage their own bot's usage controls (kill switch + quota, §2.5) and sharing
  (§2.5); they cannot manage other users or other people's bots.

---

## 8. Backend Architecture `[DECIDED]`

- ASP.NET Core, .NET 10.
- **Controllers** (not minimal APIs).
- Split into multiple projects if the size warrants it.
- **Background workers are hosted services inside the ASP.NET project**, not a separate
  process or container.

**Project split** — mirror abook's, which is proven for this exact stack:

| Project | Contents |
|---|---|
| `AChat.Core` | Domain models and interfaces (`IBotRepository`, `ILlmProviderFactory`, `IVectorStoreService`, …) |
| `AChat.Infrastructure` | EF `AppDbContext`, repositories, LLM provider factory (Allm), pgvector service, migrations |
| `AChat.Api` | Controllers, SignalR hub, `Program.cs`, hosted services |
| `AChat.Tests` | Tests |
| `src/achat-ui` | React 19 + TypeScript + Vite SPA |

abook additionally has `ABook.Agents` for its orchestration layer. AChat's equivalent — the
summarisation / consolidation / proactive-messaging logic — may warrant `AChat.Bots` or
may be small enough to live in `Infrastructure`. `[OPEN]`

`[OPEN]`:
- Which background workers exist. Known candidates (now: summarisation and trait consolidation on the §12b queue; extraction retired),
  conversation summarisation, proactive messaging (if adopted), audit-log pruning.
- How background work is scheduled and made crash-safe (in-process timers vs. a
  database-backed job queue). If proactive messaging is in scope this needs to be durable.
- Error model (`ProblemDetails`), validation, logging (structured; Serilog?), health
  endpoint, OpenAPI generation, graceful shutdown.

---

## 9. Frontend `[PARTIALLY DECIDED]`

- React + TypeScript, built with **Vite**.
- **Vite is never run directly, not even in development — the app always runs in Docker.**
  Implication: the development loop is a container rebuild (or a bind-mounted watch inside
  the container). This needs an explicit, documented workflow so iteration isn't painful.
- Visual design follows the author's other project **abook**, with a **different colour
  scheme**.

### 9.1 abook design language `[CAPTURED]`

Observed from the live deployment (`abook.chekanova.pp.ua`, v0.1.22). AChat should adopt
this system wholesale and change only the palette.

**Approach**: hand-written plain CSS, ~33 KB in one bundle. No Tailwind, no component
library. Semantic class names (`app-layout`, `app-sidebar`, `sidebar-btn`, `btn`,
`version-pill`, `beta-badge`). CSS custom properties on `:root` carry the whole theme, so
re-skinning is a matter of swapping ~12 variables.

**Tokens (abook's own values — AChat replaces these):**

| Variable | abook value | Role |
|---|---|---|
| `--bg` | `#0f172a` | App background |
| `--surface` | `#1e293b` | Sidebar, cards, panels |
| `--border` | `#334155` | Hairlines |
| `--text` | `#e2e8f0` | Primary text |
| `--text-muted` | `#94a3b8` | Secondary text |
| `--input-bg` | `#0f172a` | Field background |
| `--accent` | `#6366f1` | Primary action, active nav |
| `--accent-hover` | `#818cf8` | Hover state |
| `--accent-faint` | `#6366f11f` | Tinted fills, active-row background |
| `--danger` | `#ef4444` | Destructive |
| `--success` | `#22c55e` | Positive |
| `--warning` | `#f59e0b` | Caution |

**Typography**: `Inter, system-ui, sans-serif`, 16px root. UI text runs small and dense —
the dominant sizes are `.85rem`, `.82rem`, `.78rem`, `.875rem`; body copy at `1rem` is rare.

**Spacing**: `rem`-based, informal scale clustered on `.4 / .5 / .75 / 1rem`.

**Shape**: `6px` radius on buttons and inputs, `4px` on small elements, `999px`/`10px` pills
for badges, `50%` for avatars.

**Depth**: flat. No box-shadows anywhere — hierarchy comes from `--bg` vs `--surface` plus
`--border` hairlines.

**Motion**: uniform `.15s` transitions on background/colour/border, `.2s` on width
(sidebar collapse).

**Layout**: fixed left sidebar, 220px expanded, collapsible to an icon rail, with a pinned
top block (brand + version pill + status badge), a scrolling nav area, and a pinned bottom
block. Main content fills the remainder. No top header bar.

**Themes**: a `prefers-color-scheme: light` block exists; only 3 media queries total, so
responsive coverage is minimal.

### 9.1b abook screen patterns `[CAPTURED]`

Observed logged in. Source is available at `github.com/jncchds/abook` — the definitive
reference for the shell, and worth reading rather than re-deriving.

**Shell**, top to bottom in the 220px sidebar:

1. Hamburger collapse toggle, wordmark, version pill (links to the repo), stage badge (`ALPHA`).
2. Primary nav — icon + label rows: Books, Users, Presets, Settings, Library. Active row is
   `--accent-faint` background with `--accent` text.
3. An uppercase muted section label (`BOOKS`), then a scrolling list of entities: icon +
   title on line one, truncated description on line two.
4. Pinned bottom: `Sign Out (username)` and `Theme: system` — a cycling tri-state toggle.

**Page pattern**: large page title with the primary action as an accent button set inline
beside it (`+ New Preset`), an optional muted explanatory paragraph, then content.

**List pattern**: one bordered card containing hairline-separated rows. Each row has a bold
name, a muted metadata line using ` · ` separators, an optional second muted line, and
right-aligned `Edit` / `Delete` buttons — Delete outlined in `--danger`.

**Card pattern** (Books): title, right-aligned muted count, a row of pills (accent-tinted for
category, neutral for language, neutral for status), description, then an accent
`Open →` button with a small red `×` beneath it.

**Direct mappings to AChat**: Presets is nearly the same feature already (abook shows
Ollama / OpenAI / GoogleAIStudio, model, endpoint, and a separate `embed:` model per preset).
Books → Bots. Users → Admin. `Theme: system` confirms the tri-state light/dark/system toggle
already exists. abook's Library may already model shared/other-user content — worth checking
against AChat's invite-code sharing before designing it fresh.

### 9.1a Navigation `[DECIDED]`

- **Both light and dark themes from the beginning.** Every colour goes through a variable;
  no hardcoded hex in component CSS. Theme follows the OS by default with a manual override
  persisted per user.
- **Each page has its own navigation.** The left panel is contextual, not a single global
  nav — its contents change with the current section.
- **Pinned top block**: Presets, Bots, Admin.
- **Below the pinned block**: the last *N* bots ordered by most recent interaction with the
  current user, as the primary way back into a conversation.
- **On a bot screen**: the left panel additionally exposes a *bot admin* tab (visible to the
  bot's owner only — see §2.5).

`[OPEN]`:

- The value of *N*, and whether the list is "recent" only or has a "see all bots" affordance.
- What the pinned bottom block holds (abook has one) — current user, theme toggle, logout?
- Whether the shared shell keeps abook's collapse-to-icon-rail behaviour given the list is
  now avatars + names + previews rather than plain nav items.
- Does the recent-bots list update live over SignalR, or only on navigation?

### 9.1c Theming mechanism `[DECIDED — inherited from abook]`

abook's scheme is copied wholesale, and it is exactly what "light and dark from the
beginning" needs:

- Accent and semantic colours live on bare `:root` and are **mode-invariant** — one value
  serves both themes.
- Only six neutrals flip: `--bg`, `--surface`, `--border`, `--text`, `--text-muted`,
  `--input-bg`. They are declared three times — under `[data-theme="dark"], :root:not([data-theme="light"])`,
  under `[data-theme="light"]`, and under `@media (prefers-color-scheme: light)` — so an
  explicit choice wins in both directions and the unset default follows the OS.
- `useTheme` is a tri-state hook (`light` / `dark` / `system`) writing
  `document.documentElement.dataset.theme`, persisted in `localStorage` (key removed for
  `system`), with a `matchMedia` listener so OS changes take effect live.

Consequence: defining AChat's scheme means choosing **six dark neutrals, six light neutrals,
and one accent triple**. Everything else carries over unchanged.

### 9.2 AChat colour scheme `[DECIDED — Grove]`

**Grove** (zinc neutrals + teal accent) is the chosen scheme, picked for having no collision
with the semantic colours. Same variable names and roles as abook, so the stylesheet is a
drop-in. Alternatives kept below for the record.

| | Grove (zinc + teal) | Ember (stone + orange) | Bloom (plum + rose) |
|---|---|---|---|
| `--accent` | `#14b8a6` | `#f97316` | `#f43f5e` |
| `--accent-hover` | `#2dd4bf` | `#fb923c` | `#fb7185` |
| dark `--bg` | `#18181b` | `#1c1917` | `#1a1620` |
| dark `--surface` | `#27272a` | `#292524` | `#262030` |
| dark `--border` | `#3f3f46` | `#44403c` | `#3d3450` |
| dark `--text` | `#e4e4e7` | `#e7e5e4` | `#e9e4f0` |
| dark `--text-muted` | `#a1a1aa` | `#a8a29e` | `#a89db8` |
| light `--bg` | `#fafafa` | `#fafaf9` | `#faf8fc` |
| light `--surface` | `#ffffff` | `#ffffff` | `#ffffff` |
| light `--border` | `#e4e4e7` | `#e7e5e4` | `#e9e2f0` |
| light `--text` | `#18181b` | `#1c1917` | `#1a1620` |
| light `--text-muted` | `#52525b` | `#57534e` | `#6b5f7d` |

Rejected alternatives: **Ember** was warmest and the best thematic fit, but orange sits close
to `--warning`. **Bloom** was most distinctive, but rose neighbours `--danger`, making
destructive and primary buttons read alike.

**Accent contrast — resolved.** abook gets away with a mode-invariant accent because indigo
`#6366f1` carries white text on both themes. Teal `#14b8a6` is too light for white text in
light mode, so `--accent` is the one variable that breaks the mode-invariant rule:

```
:root                          { --accent: #0d9488; --accent-hover: #14b8a6;
                                 --accent-faint: rgba(20,184,166,0.12); }
[data-theme="dark"],
:root:not([data-theme="light"]) { --accent: #14b8a6; --accent-hover: #2dd4bf; }
```

Text on accent fills is white in both modes. `--danger` / `--success` / `--warning` stay
mode-invariant at abook's values (`#ef4444` / `#22c55e` / `#f59e0b`).

### 9.3 Remaining frontend questions `[OPEN]`

- Dark/light theme support — carry over abook's light block or ship dark-only?
- State management, routing, API client generation (OpenAPI → TS types recommended),
  markdown rendering, streaming render strategy.
- Screen inventory: login, chat, bot list/editor, preset list/editor, admin, settings.
- Sidebar contents for AChat — the natural mapping is a friends list (avatar + name +
  last-message preview) rather than abook's flat nav.

---

## 10. Serving Model & Container

`[DECIDED]`:

- Single container serving **both backend and frontend on one port**.
- ASP.NET Core serves the built frontend as static files, with SPA fallback for client
  routes (excluding `/api/*` and the SignalR hub path).
- Shipped as part of a docker compose stack alongside PostgreSQL/pgvector.

**Container shape — copy abook's, which already satisfies every constraint:**

Three-stage Dockerfile: `node:20-alpine` builds the SPA to `./dist` (with `npm ci` on
`package*.json` first for layer caching); `mcr.microsoft.com/dotnet/sdk:10.0` restores from
copied `.csproj` files then publishes; `mcr.microsoft.com/dotnet/aspnet:10.0` receives the
publish output and copies the SPA `dist` into `./wwwroot`. `EXPOSE 8080`,
`ASPNETCORE_URLS=http://+:8080`.

Compose: app published as `5000:8080` alongside `pgvector/pgvector:pg16` with a
`pg_isready` healthcheck, `depends_on: condition: service_healthy`, a named volume for
Postgres data, `restart: unless-stopped`, and `extra_hosts: host.docker.internal:host-gateway`
so a preset can reach an Ollama running on the host.

**Development workflow** — abook's `CLAUDE.md` already codifies the Docker-only rule:
`docker-compose up postgres -d` for the database alone, `docker-compose up -d` for the full
stack. Note that abook still keeps a `vite build` output path pointing at `Api/wwwroot` for
local builds, overridden to `./dist` in the Dockerfile.

`[OPEN]`:

- Non-root user and image size target (abook's Dockerfile runs as root and sets neither).
- Health check on the app container itself (only Postgres has one in abook).
- Volumes, graceful shutdown, log destination.
- Whether AChat keeps abook's `VERSION`-file-injected-into-Vite versioning scheme and the
  version pill in the sidebar. Recommended — it is cheap and the pill is already designed.

---

## 11. Configuration `[DECIDED]`

- **All** configuration lives in `appsettings.json`.
- Every setting is overridable by environment variable using the **`ACHAT_`** prefix.

`[OPEN]`:

- The complete settings table (key, type, default, description) — this doubles as user
  documentation.
- Nested-key convention for env vars (.NET default is `ACHAT_Section__Key`); confirm this
  is acceptable or whether a friendlier mapping is wanted.
- Startup validation: fail fast with a clear message on missing/invalid required settings.

---

## 11a. What AChat Inherits From abook

Source at `C:\code\abook` (`github.com/jncchds/abook`). Recommended posture: **copy the CSS
and shell components, mirror the architecture, do not fork the repo** — the domain is
different enough that carrying books along costs more than it saves.

**Lift near-verbatim:**

| Asset | Path in abook | Note |
|---|---|---|
| Theme variables + all component CSS | `src/abook-ui/src/index.css` (~43 KB, single file) | Swap the palette (§9.2); everything else stands |
| `useTheme` tri-state hook | `src/abook-ui/src/hooks/useTheme.ts` | Unchanged |
| `Sidebar` + `SidebarBtn` / `SidebarDivider` / `SidebarSection` | `src/abook-ui/src/components/Sidebar.tsx` | Generic already — takes `children` and `bottomChildren` |
| Per-section layout pattern | `src/abook-ui/src/layouts/` | `BookListLayout` / `BookLayout` / `LibraryLayout` is precisely "each page has its own navigation" |
| pgvector service | `src/ABook.Infrastructure/VectorStore/PgvectorVectorStoreService.cs` | Re-scope from `BookId` to `(BotId, UserId)` |
| LLM provider factory | `src/ABook.Infrastructure/Llm/` | Both apps now call models through Allm (§4.1) |
| Presets page and editor | `src/abook-ui/src/pages/Presets.tsx`, `src/config/providers.ts` | Nearly AChat's §3 spec already |
| Dockerfile + docker-compose | repo root | See §10 |
| Project layout | `src/ABook.{Core,Infrastructure,Agents,Api}` | See §8 |

**Deltas — where AChat diverges and there is no code to lift:**

1. **JWT auth.** abook uses cookie sessions (`authLogout`, `useAuth`); AChat specifies JWT
   (§7.1). New work end to end, including SignalR authentication.
2. **Full LLM interaction logging, and a UI for it.** abook's `TokenUsageRecord` captures
   `PromptTokens`, `CompletionTokens`, `Endpoint`, `ModelName`, `Failed`, `FailureReason`,
   `CreatedAt` and a soft-delete flag — but **never the request, reasoning, or response
   text**, and `TokenStatsPage` shows aggregates only, not individual interactions. AChat
   §4.4 requires all three content fields plus a browsable interaction viewer. Treat
   `TokenUsageRecord` as the skeleton to extend, not a finished feature.
3. **API key encryption.** abook stores keys in plaintext (§7.3).
4. **Bot sharing / invite codes.** No analogue — abook's Library is public book reading, not
   granted per-user access. `[OPEN]` — verify this by reading `LibraryLayout` and
   `PublicBookReader` before designing §2.5 from scratch.
5. **Per-user memory on a shared entity.** abook's embeddings are scoped by book only.
6. **The chat surface itself.** abook's `ChatPage` is a small book-scoped chat, not a
   streaming conversation UI with bubbles, history, and reconnect.

**Conventions worth carrying over** (from abook's `CLAUDE.md`): `VERSION` at repo root as
single source of truth injected into Vite as `__APP_VERSION__`; a `RELEASE_NOTES.md` entry
per change; `AGENTS.md` as the authoritative design doc kept in sync with schema changes;
`dotnet build` + `npx tsc --noEmit` after every change; never hand-write migrations; never
run outside Docker.

`[OPEN]` — abook keeps both `CLAUDE.md` (workflow) and `AGENTS.md` (90 KB authoritative
design doc). Decide whether this document becomes AChat's `AGENTS.md` on the same footing.

## 12. Cross-Cutting Concerns `[OPEN]`

- **Security**: prompt injection via bot personas or remembered content, SSRF via
  user-supplied provider endpoints (a user can point a preset at any URL — this is
  intentional for Ollama but is a real risk), CSP, rate limiting, secrets never logged.
- **Observability**: structured logging, metrics, tracing across the LLM call path.
- **Performance targets**: concurrent conversations, time-to-first-token, memory retrieval
  latency.
- **Testing**: unit, integration (WebApplicationFactory + Testcontainers for Postgres), E2E.
  Note the constraint that tests may only issue `SELECT`s against the database — this needs
  clarifying (§13).
- **Accessibility**, **i18n**.

---

## 12a. Delivery Plan

Phases are ordered so that each one ends with something runnable, and so that the tools for
debugging the hard parts exist before the hard parts do. Narrow first, widen later: one
provider, one persona layer, one memory layer at a time.

### Phase 0 — Skeleton

Solution structure (§8), Dockerfile and compose stack (§10), EF Core + pgvector with
migrations applied on start (§6), configuration with `ACHAT_` overrides (§11), JWT auth and
the bootstrap-admin flow (§7.1–7.2), the React shell — Grove palette, tri-state theme,
per-section layouts (§9). No LLM involvement whatsoever.

*Done when*: `docker compose up` serves a themed app on one port, you can log in as the
bootstrap admin, and the database is created by migration.

### Phase 1 — One bot, one model, one conversation

**Only the `OpenAICompatible` provider type.** Preset CRUD with encrypted keys (§7.3), load
models, test connection. Bot creation with the **core persona layer only**. One continuous
conversation per `(bot, user)` (§2.3), streaming over SignalR (§4.2). Recent-history window
with a fixed turn count — no summary, no memory, no embeddings.

Streaming belongs here rather than later: it shapes the hub contract and the entire chat
component, and retrofitting it means writing the chat UI twice.

*Done when*: you can create a bot and hold a streaming conversation with it that remembers
nothing beyond the visible window.

### Phase 2 — The interaction log

Full `LlmInteraction` capture and the browsable viewer (§4.4).

Deliberately early. Everything after this is prompt engineering against a black box, and this
is the window into it — what was actually sent, what came back, how many tokens, what failed.
Building it now costs a phase; building it later costs every phase in between.

*Done when*: every call, successful or failed, is inspectable in full from the UI.

### Phase 3 — Continuity without embeddings

Utility model on presets (§3). Rolling summary maintained by a background worker (§5.2–5.3).
Token-budgeted prompt assembly (§5.5). Temporal awareness in full — user timezone, current
time, gap markers, summary anchoring (§5.9).

No vectors yet. A summarising, time-aware bot is already recognisably the product, and this
phase proves the prompt-assembly machinery before adding retrieval on top.

*Done when*: a bot holds continuity across a conversation far longer than its context window,
and reacts appropriately to a three-day gap.

### Phase 4 — Long-term memory

Embedding model on presets, pgvector storage, memory formation (the extraction worker, replaced by the envelope in §4.7), ranked retrieval, and
the memory viewer/editor (§5.3–5.6, §5.8). Embedding-model locking (§5.7).

The viewer ships **in this phase, not after it** — memory formation will record wrong things, and
without the viewer there is no way to see that or fix it.

*Done when*: a bot recalls a specific fact from far outside its context window, and the user
can see and correct exactly which memories were recalled.

### Phase 5 — Evolving personality

Directives and the evolved-traits layer with versioning and revert (§2.4). The persona block
becomes three layers instead of one.

*Done when*: a bot's evolved traits visibly shift after sustained conversation with its
creator, the admin can read the version history, and revert works.

### Phase 6 — Sharing

`BotAccess`, per-bot invite GUID, access requests and the admin approval queue (§2.5).
Per-user memory scoping is already in place from Phase 4 — this phase adds the second user
that makes it matter, plus the authorization rules and the privacy decisions around the
Phase 2 log viewer. A prerequisite: an admin creates the second user (no self-service
registration, §7.2) — minimal user creation lands here, full user management in Phase 8.

*Done when*: a second user can request access, be approved, and hold a conversation with a
separate memory scope that the first user cannot see.

### Phase 7 — The rest of the providers

Add `Ollama`, `OpenAI`, and `GoogleAIStudio` strategies (§3, §4.1). Straightforward by this
point: the abstraction has been exercised by a real product for six phases, so its shape is
known to be right rather than guessed.

*Done when*: a bot runs unchanged against a local Ollama and a hosted provider.

### Phase 8 — Operational maturity

Admin user management, usage visibility and quotas for bot admins, interaction-log retention
and pruning (§4.4), retry and failure-handling policy (§4.5), health checks, non-root
container, accessibility pass, backup guidance.

*Done when*: an admin can disable / reset / delete a user (with self-lockout and audit-log
guards); a bot owner can pause a bot (kill switch), cap its usage (quota), see exactly
who is spending the key, and decide whether the bot's chain of thought is shown in chat
(`ShowThinking`, off by default); the audit log prunes itself on a retention window;
transient LLM failures are retried with backoff; the container runs as a non-root user.
**Shipped.**

### Telegram bridge — done (2026-12-21)

Account and bot linking, two-way mirroring, access requests with owner approval in
Telegram, durable delivery. See §2.6 and [`docs/telegram.md`](telegram.md) §7.

### Later, explicitly not v1

Tool calling — `remember(...)` first, then reminders (§4.6); now planned as MCP connections
and the bot's book (§2.7, [`docs/mcp-book.md`](mcp-book.md) §10). Proactive messaging (§2.3).
Group chats. Character-card import. Anything in §1.3.

`[OPEN]` — is this ordering right for how you want to work? The main alternative is pulling
sharing (Phase 6) much earlier, if having a second user is important to how you test.

## 12b. Durable Work Pipeline `[DECIDED]`

**Problem.** The background passes (memory extraction, persona evolution,
summarisation) were fire-and-forget: a failed pass — provider down, quota, malformed
JSON — logged a warning and the next sweep hammered it again. No backoff, no attempt cap,
no dead letter, and nothing in the database to show that work had failed. And when a chat
generation failed, the turn was a dead end: the user's message sat in the timeline with no
reply and no way to ask again without retyping.

*Since §4.7 the queue carries two kinds, Summary (§5.3) and Consolidation (§2.4); the
extraction kind was retired with the extraction pass, and the watermark mechanics mentioned
below survive only for summaries (`CoversUpToMessageId`).*

What the product needed was not durable *storage* — that is already true: the watermarks
advance only inside the success transaction (at-least-once), the user's message is committed
before the LLM call, and every pass re-derives its tail from the database, so a container
restart loses nothing. It needed durable *retry*: memory, backoff, a cap, and visibility.

**Decision.** A small work table in the same Postgres — the durable-queue pattern without a
messaging fabric. Wolverine (JasperFx) et al. solve the same shape of problem, but they are
messaging frameworks for side-effects between services; here every job is *read DB → call
LLM → write DB* inside one process, so a table plus a worker gives the same guarantees
(at-least-once, backoff, dead-letter, observability) without the abstraction cost. The
framework is the right tool when v2 delivers *external* side-effects (notifications,
reminders, proactive messaging) — an outbox pattern for delivery. Until then, not needed.

### The table

```
WorkItems
  Id             int PK
  Kind           enum  Summary | Evolution (= consolidation); Extraction (0) is retired
                        and kept only so old rows map
  ConversationId int — the target conversation (evolution: the creator's conversation,
                        which is unique per bot — §2.3)
  Status         enum  Pending | Running | Dead
  Attempts       int   (incremented on claim)
  MaxAttempts    int   (captured from config at creation, default 5)
  NextTryAt      timestamptz — due time; backoff on failure
  LastFailure    text? (≤ 2000 chars — the shaped provider error, parse failures included)
  CreatedAt / UpdatedAt
  UNIQUE (Kind, ConversationId) — at most one live work item per (kind, conversation)
```

### Mechanics

- **Producers** (one per kind, the existing sweeps minus their execution): on each tick they
  re-evaluate their trigger (summary tail, trait-list length and cooldown) and *upsert* a
  `Pending` work item — `INSERT … skip if one already exists for that (Kind, ConversationId)`
  in any status. A `Dead` item is therefore **frozen until an admin acts** (retry or
  discard): the queue never hammers a persistently failing target by itself.
- **Worker**: one hosted service. Each tick it runs the producers, then claims the oldest
  due `Pending` item, marks it `Running` with `Attempts += 1`, and dispatches to the
  kind's handler. The handler re-validates its trigger (conditions may no longer hold — the
  summary watermark may have advanced, evolution may have been switched off, the list may
  already be short) and no-ops-succeeds if
  they don't, so a stale claim self-heals.
- **Outcomes.** Success → the row is deleted (the handler has already advanced the summary
  watermark / written its version / rewritten the summary). Failure → `LastFailure` is
  stored, and either `Status = Dead` (attempts exhausted) or back to `Pending` with
  `NextTryAt = now + min(MaxDelay, BaseDelay · 2^attempts) + jitter`. A **permanent** failure
  (a token limit that shrinking the input did not cure, §4.5; a fixed prompt that alone
  exceeds the budget) dead-letters on that attempt — retrying the same request cannot succeed.
  The admin fixes the setting named in `LastFailure`, then retries the item.
- **At-least-once, idempotent handlers.** Consolidation appends a version (re-claiming after a
  post-commit crash finds a short list and no-ops); summarisation is an in-place rewrite of
  the same input. A double execution is harmless.
- **Single-instance claim.** The claim is optimistic (read-then-mark), which is correct for
  the one-app-container deployment (the same assumption §6 already makes for migration
  application). A multi-replica deployment would need `FOR UPDATE SKIP LOCKED`; worst case
  today is duplicate work, not corruption — the handlers are idempotent.
- **Every LLM call is still logged** (§4.4) — a `Dead` row and its interaction-log rows
  cross-reference each other, so the log stays the debugging surface.

### Chat retry ("try again")

A failed or stopped turn is no longer a dead end. `ChatHub.RetryLastAsync(botId)` re-runs
generation for the **last user message that has no complete reply**:

- last message is a user turn → retry it (no new user message is appended);
- last message is a partial assistant turn (`IsComplete = false`) → the partial is deleted
  and the user turn before it is retried;
- last turn already complete → `NothingToRetryException` (the client shows "nothing to retry").

The kill switch and the usage quota apply to a retry exactly as to a fresh turn — it spends
the key. The UI shows a *Try again* button on the failed turn.

### Admin surface

- `GET /api/admin/work` — the queue: kind, bot, status, attempts, next try, last failure.
- `POST /api/admin/work/{id}/retry` — re-arm a `Dead` (or overdue `Pending`) item: attempts
  reset, due now.
- `DELETE /api/admin/work/{id}` — discard: the row is removed and the producer may re-arm
  it on the next sweep if its trigger still holds.

### Config

| Key | Default | Description |
|---|---|---|
| `Work:MaxAttempts` | `5` | Failed attempts before a work item dead-letters |
| `Work:BaseDelaySeconds` | `60` | First retry delay; doubles per attempt |
| `Work:MaxDelaySeconds` | `3600` | Retry-delay cap |

## 13. Open Questions — Consolidated

**Resolved so far:** tool calling dropped in favour of the structured turn envelope (§4.7) · proactive messaging out of v1 (§2.3) ·
memory per `(BotId, UserId)` (§5.1) · bot roles and creator-owned personality (§2.5) ·
Data Protection for API keys (§7.3) · manual DB access read-only, tests may write (§6) ·
Grove palette (§9.2) · four providers including GoogleAIStudio (§3) · project layout and
container shape inherited from abook (§8, §10, §11a) · the §2.4 personality model — three
layers, creator-only evolution, versioned, per-bot switch — implemented in Phase 5 ·
generation parameters on the preset in v1 (§2.4) · user timezone captured at login **and**
set explicitly (§5.9) · §5 memory initial values as config (§5.10) · `AGENTS.md` written;
this document stays the spec (§11a) · **Phase 7**: all four providers work; since the
switch to Allm each uses its own API (§3, §4.1) · **Phase 8**: two roles admin/user (§7.4), admin can
disable/reset/delete users with self-lockout and audit-log guards (§7.4), per-bot kill switch
+ usage quota + per-user usage visibility (§2.5), interaction-log retention via a background
worker (§4.4), transient-failure retry with backoff (§4.5), non-root container, accessibility
pass, and backup guidance · **§12b**: the durable work pipeline — background passes
(summarisation, consolidation) queue as `WorkItems` with backoff, an attempt
cap, and dead-lettering into the admin panel; a failed chat turn is re-runnable via
"try again" (`RetryLastAsync`) — implemented and verified end-to-end · **§4.7**: the
structured turn envelope — reply, damped mood, bot-written memories, bot-written trait
changes with guardrails — replaced the separate extraction worker and the prose evolution
rewrite (§2.4, §5.3); the trait list, versioning and consolidation are implemented, and the
dead schema and e2e scripts were cleaned up in T4.

**Still open, roughly by weight:**

1. ~~Review the §12a phase ordering~~ — *Phases 0–8 are now complete.*
2. Sharing — *resolved in Phase 6* (§2.5): log viewer scoped to system admins (creator),
   invitees told the creator can read the log · revocation retains the relationship ·
   code regeneration allowed · shared bots badged · one live request per (bot, user),
   rejected users may re-request. Cost visibility / quotas *resolved in Phase 8* (§2.5).
3. Message editing, deletion, and regeneration; group chats. (§2.3)
4. Onboarding — what a bot knows at the first message of a new relationship. (§5.10.4)
5. Bot reassignment to a preset with a different embedding model: block, or re-embed? (§5.7)
6. Whether variable-length embeddings need an indexing strategy at AChat's row counts. (§6)
7. Tuning the ranking, envelope (`Turn:*`) and consolidation constants against real conversations — all
   currently first guesses, all in config.
8. ~~Admin user management beyond creation (disable / reset / delete)~~ — *resolved in Phase 8* (§7.4).
9. MCP connections and the bot's book (§2.7) — in-story time, workshop shape, auto-apply
   reliability, memories vs canon, book links per bot. ([`docs/mcp-book.md`](mcp-book.md) §9)
