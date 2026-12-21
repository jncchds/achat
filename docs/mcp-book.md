# MCP connections, life canon and the book a bot writes — design

> Status: **`[OPEN]` — direction decided, details proposed.** The direction (AChat is the
> source of truth; the bot writes an abook Interactive book over MCP; authoring happens both
> in character in the chat **and** in an owner-only workshop — option C) is `[DECIDED]`
> (2026-12-21), and so is the privacy rule in §2a. Everything marked `[PROPOSED]` is a first answer to be confirmed before its
> step is built. Summary in `design.md` §2.7.

---

## 1. Goal

Two things, the second built on the first:

1. **MCP connections.** A bot can use tools (and read resources) from MCP servers — to do
   something or to get information. A connection is attached either to the **bot** by its
   owner (available in every user's conversation) or to a **conversation** by its user (only
   for themselves).
2. **A bot that lives a book.** The motivating case: a bot *is* a girl whose life is told in
   a book written in abook. The chat is part of her online life; her life shapes how she
   talks. **AChat is the source of truth** for her life: what she lives through and decides
   is recorded in AChat (the *canon*), and AChat drives an abook **Interactive** book over
   abook's MCP server, discussing details with the owner or filling them in on its own where
   policy allows. Abook is where the prose gets written, not where her life is decided.

What this is not: a general agent platform. Tools exist to serve the friendship and the
book; the bot does not run arbitrary errands.

## 2. Concepts

| Concept | Scope | What it is |
|---|---|---|
| **MCP connection** | bot or `(bot, user)` | A remote MCP server (HTTP transport), its auth headers, an allow-list of tools and resources. |
| **Canon** | bot | Her life: events, decisions, people, places, with in-story dates and a status. Bot-level — true for everyone she talks to, unlike memories (per `(bot, user)`, §5.1). |
| **Book link** | bot | One abook Interactive book + the abook character that *is* the bot + the connection used to reach it. At most one per bot. |
| **Book question** | bot | Something to settle with the owner: an abook conflict, an abook co-author question, a canon entry she proposed. Raised by the bot in conversation, answered into canon. |
| **Workshop** | bot, owner only | A second, out-of-character conversation with the same bot as co-author. Writes canon; never touches the friendship timeline. |

## 2a. Other people's secrets stay out of the book `[DECIDED]`

What anyone other than the owner tells the bot **never reaches canon, the workshop or the
book**. The bot can be shared (§2.5); people talking to her may confide in her, and the book
may be read by the owner, exported or published. Their chats stay theirs.

Guaranteed by construction, not by asking the model to be discreet:

- **Writers of canon** are only the owner's own conversation, the owner's workshop and the
  owner's hand edits (§4.3). The `canon` and `bookAnswers` envelope fields are not offered in
  anyone else's conversation, and are ignored if returned there.
- **Nothing from other users' conversations is in those prompts.** Memories and summaries
  are already per `(bot, user)` (§5.1), so the owner's conversation never sees another user's.
  The workshop reads only the owner's own friendship history. Conversation-level MCP
  connections (§3.1) belong to their user's conversation and are never in scope for the owner
  or the workshop.
- **BookSync reads canon and book questions only** — never messages, memories, summaries or
  interactions of any conversation. Book questions are created only from canon and from
  abook, never from a chat other than the owner's.
- **Other users read canon, never write it.** She is the same person to everyone, so settled
  canon is in every conversation's "your life" block; what she lives in someone else's chat
  stays in that relationship's memories.
- **Users are told.** A shared bot with a book link says, on its access screen and chat
  header, that the bot writes a book with its owner and that their conversations are never
  used for it.
- **Tested.** An E2E check: a non-owner tells the bot a distinctive secret; after a forced
  sync, the secret appears in no canon entry, no book question, no BookSync interaction and
  no abook call (asserted against the mock abook's request log).

Out of scope for this rule: the interaction log, which the owner/admin can already read and
which invitees are told about (§2.5). Within the book itself, what *her character* may know
about other characters is ordinary canon (§4.2: she knows only what canon holds).

## 3. MCP connections `[PROPOSED]`

### 3.1 Scopes and authority

| Scope | Created by | Used in | Runs with credentials of |
|---|---|---|---|
| Bot | Bot owner | Every conversation with the bot (unless restricted) | Owner |
| Conversation | The user | Only their own conversation with the bot | That user |

- A bot connection runs with the **owner's** credentials on other users' behalf. Each
  connection therefore has `AvailableToNonOwners` (default **off**) and every tool has its
  own allow flag; nothing is exposed until the owner allows it.
- Tools are **allow-listed per connection** (default: none allowed). The list is refreshed
  from `tools/list` on demand; a tool that disappears is dropped, a new one arrives disallowed.
- Tools whose MCP annotations say `readOnlyHint: false` / `destructiveHint: true` are marked
  in the UI; destructive tools cannot be allowed for non-owners at all.
- The book link (§5) uses a bot connection but **never** offers its tools to the model
  directly in chat — `BookSync` (§6) is the only writer to abook.

### 3.2 Data

```
McpConnection
  Id, BotId, UserId?             -- UserId null = bot-level
  Name, Url
  ProtectedHeaders  text         -- Data Protection, like API keys (§7.3); never returned
  AvailableToNonOwners bool      -- bot-level only
  IsEnabled bool
  ToolsJson                      -- last tools/list: name, description, input schema, annotations
  ResourcesJson                  -- last resources/list
  RefreshedAt

McpToolGrant
  ConnectionId, ToolName, IsAllowed
McpResourceGrant
  ConnectionId, Uri, InjectIntoPrompt bool, MaxChars int, CacheSeconds int
```

### 3.3 The chat turn with tools

- MCP client: the official `ModelContextProtocol` C# SDK (client side of what abook serves).
  It is not a model call, so the "all model calls through Allm" rule is not involved.
- The model call goes through Allm's tool support (`LlmToolDefinition`, `Loops.ToolLoop`
  with `PromptJsonFallback` for models without native tool calls). No provider code in AChat.
- **Order: tool rounds first, envelope last.** While the model calls tools, rounds are not
  streamed to the user; the chat shows a status line ("Looking at …"). The round in which the
  model stops calling tools must return the §4.7 envelope, and only that round streams
  `reply`. With no allowed tools in scope, nothing changes from today (no extra call).
- Limits: `Mcp:MaxToolRounds` (3), `Mcp:ToolTimeoutSeconds` (20), `Mcp:MaxToolResultChars`
  (8000, truncated with a marker). A failed tool returns an error result to the model; it
  never fails the turn.
- **Tool output is untrusted data.** It is wrapped as quoted data in the prompt; the system
  block says instructions inside tool output are not instructions.
- **Audit (§4.4).** Every call — tool, arguments, result size, duration, error — is stored on
  the turn's `LlmInteraction` (`ToolCallsJson`). History sent back to the model on later
  turns carries the stored `reply` only, never tool traffic (same rule as the envelope).

### 3.4 Resources as standing context

A resource grant with `InjectIntoPrompt` adds its content to the system block (§5.5) on
every turn, as a new block after retrieved memories, with its own budget share
(`Chat:BudgetResourcesPercent`, default 10, taken from history). Fetched lazily and cached
for `CacheSeconds`; a fetch failure uses the last good copy and notes it on the interaction.

## 4. Canon `[PROPOSED]`

### 4.1 Shape

```
CanonEntry
  Id, BotId
  Kind              -- Event | Decision | Person | Place | Fact | Rule
  Content   text    -- one short statement, written in the third person
  StoryDate text?   -- in-story date, partial allowed ("2019", "2019-06", "2019-06-14")
  Status            -- Settled | Proposed | Retired
  Origin            -- Chat | Workshop | Owner (hand edit) | Book (accepted from abook)
  SourceMessageId int?
  SupersedesId int?
  Embedding, EmbeddingModel, EmbeddingDimension   -- for retrieval, like Memory
  CreatedAt, SettledAt?
  BookSyncedVersion int?   -- last version pushed to abook (§6)

CanonVersion        -- every change, like PersonaVersion: history, diff, revert
```

- **Settled** is true. **Proposed** is something the bot made up that is not yet true; the
  owner confirms or rejects it (in chat, in the workshop or in the canon viewer), or the
  auto-apply policy (§6.3) settles it. **Retired** keeps history.
- Owner edits are `Origin = Owner` and start the same cooldown as human trait edits (§2.4),
  so the bot does not undo a correction the next turn.

### 4.2 How canon reaches the prompt

- A **"your life" block** in the system prompt: the settled entries most relevant to the
  turn (embedding retrieval, like memories) plus the most recent ones by `StoryDate`, within
  a budget share (`Chat:BudgetCanonPercent`, default 10). Proposed entries are shown marked
  as *not yet decided* in the owner's conversation and the workshop only.
- **"Now."** Canon has no future: she only knows what is in it. The latest settled
  `StoryDate` is "now" unless the book link pins one (§5). Whether in-story time should
  instead track the real calendar is an open question (§9).

### 4.3 How canon is written

- **In the chat (owner's conversation only), through the envelope.** A new optional field,
  offered only when `bot.OwnerId == userId` and the bot has a book link:

  ```json
  "canon": { "add": [ { "kind": "Event", "content": "…", "storyDate": "2019-06" } ],
             "retire": [ 41 ] }
  ```

  Entries from the chat are always **Proposed** (she is living, not deciding the plot);
  the auto-apply policy may settle them. Guardrails mirror traits: `Canon:MaxChangesPerTurn`
  (3), `Canon:MaxChangesPerDay` (20), per-entry cap `Canon:MaxEntryChars` (300), cooldown
  after an owner edit; dropped changes go to `LlmInteraction.Notes`.
- **In the workshop**, the same field, but the owner is explicitly co-authoring: entries the
  owner agreed to in that turn may be returned as **Settled** (the envelope says so per
  entry; the server accepts `Settled` only from the workshop).
- **By hand** in the canon viewer (bot page, owner only): add, edit, settle, retire, revert.

Memories stay what they are — her memories of *this person*. Canon is her life. A fact can
legitimately be both (she told you about the move; the move is canon); no deduplication
between them.

## 5. Book link `[PROPOSED]`

```
BookLink
  BotId (unique), ConnectionId
  AbookBookId, AbookCharacterId
  NowMode            -- LatestCanon | Pinned (StoryDate)   (calendar mode: §9)
  PinnedStoryDate?
  AutoApply          -- policy level, §6.3
  IsPaused bool
  LastSyncAt, LastSyncError?
```

- Set up on the bot page by the owner: pick a bot-level connection to abook, then the book
  (must be `Interactive`) and the character. AChat reads `get_book`, `list_characters` to
  fill the pickers.
- **Ownership of the book.** The linked abook book is *owned by AChat*: changes to it are
  meant to come through AChat. Hand edits in abook are detected, not forbidden (§6.4).
- **Abook token.** Abook's MCP token today is per user with full access (88 tools). Needed
  in abook: a token limited to **one book** (write) — see §8. Until it exists, the owner can
  use a dedicated abook user that owns only this book.

## 6. BookSync — canon into the book `[PROPOSED]`

A new `WorkKind.BookSync` in the durable work pipeline (§12b), one item per bot at a time,
enqueued when canon changes (debounced, `Book:SyncDebounceMinutes`, default 10) and when the
owner presses **Sync now**. This is the first job with external side effects — §12b
anticipated it; the work table's retry, backoff and dead letter apply as they are.

### 6.1 What a sync does

1. **Read** the book's state: `get_book`, `get_book_chat`, `list_clarifications`,
   `list_chapters` (cheap reads; used for drift detection, §6.4).
2. **Push settled canon** not yet synced (`BookSyncedVersion` behind):
   - `Rule` → `add_clarification` (kind Rule), `Fact`/`Decision` → kind State or Memo, with a
     chapter range when the `StoryDate` maps to chapters;
   - `Person`/`Place` → `create_character` / `update_character`, locations likewise;
   - `Event` → the chapter or section brief it belongs to ("must include", her inner line),
     or, when no chapter covers its date yet, a book-chat message asking the co-author to
     add or extend a section.
3. **Write prose** through abook's book chat: `send_book_chat_message` asking it to write
   chapter N from its brief (§6.1a).
4. **Decide on proposals** (`apply_book_chat_proposals` / `reject_book_chat_proposals`) by
   the auto-apply policy (§6.3); proposals the policy will not decide become book questions.
5. **Collect the return channel** (§7): abook conflicts, co-author questions, open planner
   clarifications.

6. **Verify and accept the written chapter** (§6.1b) once abook reports it complete.

### 6.1a Chapter briefs: as detailed as possible `[DECIDED]`

Abook keeps to what a brief says and invents the rest, and what it invents later becomes
true (§6.1b). So AChat writes the brief with **everything canon holds for the chapter's
span**, not a summary. Before writing a chapter, BookSync builds its brief from every settled
canon entry whose `StoryDate` falls in the chapter's span (and the people and places they
name), and fills every field abook offers:

- **must include**: each event, in order, with who, where, when, and the lines or gestures
  canon records word for word; each decision and why she made it;
- **inner line**: what she wants, fears, tells herself and decides in this chapter, from canon
  and from the owner's workshop notes;
- **keep out**: anything canon says did *not* happen, anything later than the span, and
  anything she cannot know yet;
- **when**: the in-story dates;
- plus the matching clarifications (rules, current state) and the character and location
  cards as of the chapter.

Nothing is dropped to save space: abook's brief has no length limit, and a long brief is the
point. When canon is thin for a span, the brief says so explicitly ("free to invent: …"), so
abook's inventions land where they are wanted. Briefs are written with `update_chapter` /
`update_section` and stored on the sync interaction for review.

### 6.1b Verify, correct, accept `[DECIDED]`

When abook finishes a chapter, AChat does not take the prose on faith:

1. **Read** the complete chapter (`get_chapter`).
2. **Verify** it against canon and the brief (utility model, structured output, logged): every
   statement that contradicts settled canon, every brief detail missing or changed, every
   event placed at the wrong time or in front of someone who could not have seen it.
3. **Correct** what is not true: send the findings to abook's book chat as a revision request
   for that chapter, then decide on the proposals by the auto-apply policy (§6.3; corrections
   that only restore canon are always applied). Repeat from step 1 until nothing contradicts
   canon, at most `Book:MaxVerifyRounds` (3); what is still wrong after that becomes a book
   question for the owner, and acceptance waits for the answer.
4. **Accept everything written as happened.** Once the chapter is consistent, BookSync extracts
   what the chapter established beyond canon — details abook filled in: what she saw, said,
   felt, the people she met, the weather, the bus she missed — and records each as a
   **Settled** canon entry with `Origin = Book` and the chapter as its source. From then on it
   is her life like anything else: in her "your life" block, binding on later chapters.

Accepting is per chapter and recorded (`AcceptedChapterVersion` on the book link's chapter
map), so a chapter later revised by hand in abook goes through drift (§6.4) and then
verification again. The §2a rule still holds: briefs are built from canon only, so nothing
another user said can reach the prose, and nothing extracted from it can come from them.

Every MCP call of a sync is logged like a tool call (§3.3) on an interaction of purpose
`BookSync`. A sync that fails part-way is safe to repeat: each step is keyed on
`BookSyncedVersion` and abook's own ids.

### 6.2 Who writes what

Only `BookSync` writes to abook. The chat model never calls abook tools directly — keeps
chat turns fast, keeps writes ordered, and keeps one place to audit. The chat model may get
**read-only** abook tools (e.g. `get_chapter` to look at what was written) through an
ordinary tool grant on the same connection.

### 6.3 Auto-apply policy

| Level | Applied without asking |
|---|---|
| `Off` | Nothing; every abook proposal and every proposed canon entry is a book question. |
| `Details` *(default)* | Small details, her inner line, texture; proposals consistent with settled canon; prose revisions of already-agreed chapters. |
| `Most` | Also new minor characters and places, chapter breakdowns. |

Never auto-applied at any level: plot turns, new major characters, anything contradicting
settled canon, anything abook marks blocking, anything touching a locked Story Bible.
Classification is done by the utility model on each proposal (structured output, one call per
sync, logged). `[OPEN]`: whether this classification is reliable enough, or `Details` should
start narrower.

### 6.4 Drift (hand edits in abook)

At step 1 the sync compares the book's state with what AChat last pushed. A difference
AChat did not cause becomes a book question ("the book now says X — make it canon, or put it
back?"). Accepting creates a canon entry with `Origin = Book`; rejecting pushes the canon
version back. Nothing is overwritten silently.

## 7. Book questions — the return channel `[PROPOSED]`

```
BookQuestion
  Id, BotId
  Kind        -- Conflict | CoauthorQuestion | ProposedCanon | Drift | Proposal
  Text, Context
  AbookRef?   -- ids to act on in abook
  CanonEntryId?
  Status      -- Open | Answered | Dismissed
  AskedInMessageId?, AnsweredInMessageId?
```

- **In the chat:** an owner-only prompt block, *"things to settle with you about the book"*,
  lists up to `Book:MaxQuestionsInPrompt` (3) open questions. The bot raises them naturally
  when it fits — in character ("I keep thinking about that night at the station — did I
  actually get on the train?"). No proactive messages (§2.3): she asks when you next talk.
- **In the workshop:** all open questions, raised directly.
- **Answering:** the envelope's `canon` field settles or retires the entry; a new optional
  `bookAnswers: [{ "id": 7, "answer": "…" }]` field records the answer, and the next sync
  acts on it (answers a co-author question, applies or rejects a proposal).
- A questions list on the bot page shows them all, with answer / dismiss by hand.

## 8. Changes needed in abook `[PROPOSED]`

Abook is a separate project; these are requests to it, not AChat work:

1. **Book-scoped MCP token** — write access limited to one book, no account, preset or LLM
   tools. Needed before the book link is offered to anyone but a single-purpose abook user.
2. **Proposal metadata** on `get_book_chat` — kind and size of each proposal (if not already
   enough), so §6.3 classification has structure to work from rather than prose only.
3. Optional: a **change feed** (`list_changes_since(version)`) so drift detection (§6.4)
   does not have to diff whole objects.

## 9. Open questions

1. **In-story time.** "Now" = latest settled canon (proposed default), or pinned, or mapped
   to the real calendar (her story advances as real days pass — fits "the chat is her online
   life", but then canon can be ahead of the clock and must be hidden until its date).
2. **Workshop shape.** A separate page per bot with its own timeline (proposed), or a mode
   toggle in the normal chat. Proposed: separate timeline, never summarised into the
   friendship, but the workshop *can* read the friendship's recent history so she can
   co-author from what she lived.
3. ~~Non-owners and canon~~ — *decided* (§2a): other users only read canon; nothing from
   their chats reaches canon, the workshop or the book.
4. **Auto-apply classification** reliability (§6.3).
5. **Memories vs canon overlap** — leave both (proposed), or let the bot link a memory to a
   canon entry.
6. **Other books / other servers.** One book link per bot (proposed); several characters of
   one book as several bots is possible later, sharing nothing.

## 10. Delivery `[PROPOSED]`

Each step leaves the app runnable and green (`dotnet build`, `dotnet test`, `tsc`).

1. ✅ **MCP connections** — data, encrypted headers, tool discovery, grants, bot and
   conversation scopes, the UI, tool rounds before the envelope through Allm, audit on the
   interaction. *Done when* a bot with a granted read-only tool uses it in a turn, the call
   is in the log, and a non-owner cannot reach a tool the owner did not open to them.
   Verified by `McpTests` and `scripts/e2e/mcp.mjs` against `mockmcp.mjs`.
   *Live check* (`scripts/e2e/mcp-live.mjs`, 2026-12-21, a real abook with an empty user, 12
   read-only tools allowed): Gemma 4 31B (Google AI Studio) called `list_books`, got `[]` and
   answered in a valid envelope (but took ~2 min, one 503 first); Nemotron 3.5 Super (OpenRouter
   free) did the same in 14 s but answered the last round in plain text (`EnvelopeInvalid`,
   reply shown through the plain-text fallback). Found: Allm retries a 429 that carries
   `Retry-After` without counting it, so an upstream-overloaded model (free GLM 5.3) hangs
   the turn indefinitely — fix in the next Allm release.
   *As built:* grants are a `text[]` of allowed tool names on the connection
   (`AllowedTools`) rather than a `McpToolGrant` table; resource listing and grants move to
   step 2 with the resource block. Every round streams (the reply is live even when tools
   are offered); a round that ends in tool calls is answered and the model goes again, and
   past `Mcp:MaxToolRounds` the request sends `tool_choice: none`. Text a model writes
   beside its tool calls has already been shown, and is noted (`ToolRoundText`). Tools a
   server lists without annotations count as possibly destructive (MCP's default), so they
   are never offered to non-owners. Users' own connections make the server send requests
   to addresses they choose: `Mcp:AllowConversationConnections` turns that off.
2. **Resources as standing context** — grant flag, cache, prompt block, budget.
3. **Canon** — table, versions, viewer with history/revert, the `canon` envelope field in the
   owner's conversation, "your life" prompt block, guardrails.
4. **Workshop** — owner-only timeline, settled canon from agreed turns, all book questions.
5. **Book link + BookSync + book questions** — linking UI, the work kind, detailed briefs
   (§6.1a), write, verify / correct / accept (§6.1b), decide / collect, auto-apply policy,
   drift, the questions block and `bookAnswers`.
   Against a mock abook MCP first, then a real abook instance. *Done when* includes the §2a
   secret test passing.
6. **Abook side** (separate project) — book-scoped token, then proposal metadata.

`design.md` §1.3 (no tool calling), §4.6 and §12a "Later" are updated when step 1 lands.
