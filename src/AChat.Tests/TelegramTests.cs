using AChat.Api.Services;
using AChat.Api.Services.Telegram;
using AChat.Core.Models;
using AChat.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AChat.Tests;

/// <summary>
/// Telegram bridge (docs/telegram.md): text formatting, command parsing, the outbox
/// writers (mirror, service messages) and access requests with the owner's buttons.
/// The polling host and the sender are covered end to end by scripts/e2e/telegram.mjs.
/// </summary>
public class TelegramTests
{
    // ── Formatting (§3.2) ────────────────────────────────────────────────────────

    [Fact]
    public void Markdown_becomes_telegram_html_and_everything_else_is_escaped()
    {
        var html = TelegramFormat.MarkdownToHtml("**Hi** <you> & *me*, see `a<b` and [docs](https://x.y/z)");
        Assert.Equal("<b>Hi</b> &lt;you&gt; &amp; <i>me</i>, see <code>a&lt;b</code> and <a href=\"https://x.y/z\">docs</a>", html);
    }

    [Fact]
    public void Fenced_code_is_preformatted_and_not_formatted_inside()
    {
        var html = TelegramFormat.MarkdownToHtml("look:\n```js\nlet **x** = 1 < 2\n```\ndone");
        Assert.Contains("<pre><code class=\"language-js\">let **x** = 1 &lt; 2</code></pre>", html);
        Assert.EndsWith("done", html);
    }

    [Fact]
    public void Long_replies_split_into_telegram_sized_messages_at_paragraphs()
    {
        var para = string.Join(' ', Enumerable.Repeat("word", 300)); // ~1500 chars
        var text = string.Join("\n\n", Enumerable.Repeat(para, 8)); // ~12000 chars
        var parts = TelegramFormat.ToMessages(text, suffixHtml: "<i>(stopped)</i>");
        Assert.True(parts.Count >= 3);
        Assert.All(parts, p => Assert.True(p.Length <= TelegramFormat.MaxMessage));
        Assert.All(parts, p => Assert.StartsWith("word", p));
        Assert.EndsWith("<i>(stopped)</i>", parts[^1]);
    }

    [Fact]
    public void Plain_fallback_drops_tags_but_keeps_text_escaped()
    {
        Assert.Equal("Hi &lt;3 there", TelegramFormat.ToPlainHtml("<b>Hi</b> &lt;3 <i>there</i>"));
    }

    // ── Commands (§4.3) ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData("/start lnk_abc", "start", "lnk_abc")]
    [InlineData("/help@MyBot", "help", "")]
    [InlineData("/Retry", "retry", "")]
    [InlineData("/help@otherbot", null, "")]
    [InlineData("just text", null, "")]
    public void Commands_parse_and_ignore_ones_addressed_to_other_bots(string text, string? command, string arg)
    {
        var (c, a) = TelegramUpdateHandler.ParseCommand(text, "mybot");
        Assert.Equal(command, c);
        Assert.Equal(arg, a);
    }

    [Fact]
    public void Link_tokens_are_random_and_stored_hashed()
    {
        var (t1, h1) = TelegramTokenProtector.NewLinkToken();
        var (t2, _) = TelegramTokenProtector.NewLinkToken();
        Assert.NotEqual(t1, t2);
        Assert.Equal(22, t1.Length);
        Assert.Matches("^[A-Za-z0-9_-]+$", t1);
        Assert.Equal(TelegramTokenProtector.Hash(t1), h1);
        Assert.DoesNotContain(t1, h1);
        Assert.True(TelegramTokenProtector.LooksValid("123456789:AAHdqTcvCH1vGWJxfSeofSAs0K5PALDsaw"));
        Assert.False(TelegramTokenProtector.LooksValid("not-a-token"));
    }

    // ── Outbox writers (§3) ──────────────────────────────────────────────────────

    private sealed class Fixture
    {
        public AppDbContext Db { get; }
        public const int OwnerId = 1, FriendId = 2, BotId = 1;
        public const long OwnerTg = 1001, FriendTg = 2002;

        public Fixture()
        {
            Db = new TestAppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            var now = DateTime.UtcNow;
            Db.Users.Add(new User { Id = OwnerId, Username = "owner", DisplayName = "Owner", PasswordHash = "x", CreatedAt = now });
            Db.Users.Add(new User { Id = FriendId, Username = "friend", DisplayName = "Friend <3", PasswordHash = "x", CreatedAt = now });
            Db.LlmPresets.Add(new LlmPreset { Id = 1, OwnerId = OwnerId, Name = "P", Provider = LlmProvider.OpenAICompatible, BaseEndpoint = "http://x", GenerationModel = "m", CreatedAt = now, UpdatedAt = now });
            Db.Bots.Add(new Bot { Id = BotId, OwnerId = OwnerId, Name = "Mira", CorePersona = "c", InviteCode = "code", PresetId = 1, CreatedAt = now, UpdatedAt = now });
            Db.TelegramBots.Add(new TelegramBot { BotId = BotId, TokenEncrypted = [1], TelegramBotId = 77, Username = "mira_bot", Enabled = true, LinkedAt = now });
            Db.SaveChanges();
        }

        /// <summary>Links the user's Telegram account and records their chat with the bot.</summary>
        public void Link(int userId, long tg, bool blocked = false)
        {
            Db.TelegramAccounts.Add(new TelegramAccount { UserId = userId, TelegramUserId = tg, LinkedAt = DateTime.UtcNow });
            Db.TelegramChats.Add(new TelegramChat { BotId = BotId, UserId = userId, ChatId = tg, StartedAt = DateTime.UtcNow, BlockedAt = blocked ? DateTime.UtcNow : null });
            Db.SaveChanges();
        }

        public Bot Bot => Db.Bots.Single();
    }

    [Fact]
    public async Task No_live_chat_means_nothing_is_queued()
    {
        var f = new Fixture();
        var msg = new Message { Content = "hi", Role = MessageRole.User, CreatedAt = DateTime.UtcNow };
        await TelegramMirror.QueueEchoAsync(f.Db, Fixture.BotId, Fixture.OwnerId, msg);
        Assert.Empty(f.Db.ChangeTracker.Entries<TelegramOutbox>());

        f.Link(Fixture.FriendId, Fixture.FriendTg, blocked: true);
        await TelegramMirror.QueueEchoAsync(f.Db, Fixture.BotId, Fixture.FriendId, msg);
        Assert.Empty(f.Db.ChangeTracker.Entries<TelegramOutbox>());

        // A disabled bot link sends nothing either.
        f.Link(Fixture.OwnerId, Fixture.OwnerTg);
        f.Db.TelegramBots.Single().Enabled = false;
        f.Db.SaveChanges();
        Assert.Null(await TelegramOutboxWriter.LiveChatAsync(f.Db, Fixture.BotId, Fixture.OwnerId));
    }

    [Fact]
    public async Task A_web_turn_is_echoed_and_the_reply_follows_in_the_same_save()
    {
        var f = new Fixture();
        f.Link(Fixture.OwnerId, Fixture.OwnerTg);
        var conv = new Conversation { BotId = Fixture.BotId, UserId = Fixture.OwnerId, CreatedAt = DateTime.UtcNow };
        var user = new Message { Conversation = conv, Content = "is <this> on?", Role = MessageRole.User, CreatedAt = DateTime.UtcNow };
        f.Db.Messages.Add(user);
        await TelegramMirror.QueueEchoAsync(f.Db, Fixture.BotId, Fixture.OwnerId, user);
        await f.Db.SaveChangesAsync();

        var echo = f.Db.TelegramOutbox.Single();
        Assert.Equal(TelegramOutboxKind.Echo, echo.Kind);
        Assert.Equal(Fixture.OwnerTg, echo.ChatId);
        Assert.Equal(user.Id, echo.MessageId); // linked through the entity, id assigned on save
        Assert.Contains("You (web)", echo.Text);
        Assert.Contains("is &lt;this&gt; on?", echo.Text);

        var bot = f.Bot;
        bot.ShowThinking = true;
        var reply = new Message { Conversation = conv, Content = "**yes**", Reasoning = "they ask <if>", Role = MessageRole.Assistant, IsComplete = false, CreatedAt = DateTime.UtcNow };
        f.Db.Messages.Add(reply);
        await TelegramMirror.QueueReplyAsync(f.Db, bot, Fixture.OwnerId, reply, canceled: true, failed: false);
        await f.Db.SaveChangesAsync();

        var rows = f.Db.TelegramOutbox.Where(o => o.Kind == TelegramOutboxKind.Reply).OrderBy(o => o.Id).ToList();
        Assert.Equal(2, rows.Count);
        Assert.StartsWith("<blockquote expandable>", rows[0].Text); // thinking shown only because the creator enabled it
        Assert.Contains("they ask &lt;if&gt;", rows[0].Text);
        Assert.Equal("<b>yes</b>\n\n<i>(stopped)</i>", rows[1].Text);
    }

    [Fact]
    public async Task Thinking_stays_out_of_telegram_unless_the_creator_shows_it()
    {
        var f = new Fixture();
        f.Link(Fixture.OwnerId, Fixture.OwnerTg);
        var reply = new Message { Content = "ok", Reasoning = "secret thoughts", Role = MessageRole.Assistant, CreatedAt = DateTime.UtcNow };
        await TelegramMirror.QueueReplyAsync(f.Db, f.Bot, Fixture.OwnerId, reply, false, false);
        var row = Assert.Single(f.Db.ChangeTracker.Entries<TelegramOutbox>()).Entity;
        Assert.Equal("ok", row.Text);
    }

    // ── Access requests (§2.3) ───────────────────────────────────────────────────

    [Fact]
    public async Task A_request_reaches_the_owner_with_buttons_and_only_the_owner_can_decide()
    {
        var f = new Fixture();
        f.Link(Fixture.OwnerId, Fixture.OwnerTg);
        f.Link(Fixture.FriendId, Fixture.FriendTg);
        var svc = new AccessRequestService(f.Db);

        var (state, req) = await svc.RequestAsync(f.Bot, Fixture.FriendId, MessageSource.Telegram, null);
        Assert.Equal(AccessRequestService.RequestState.Created, state);
        var ask = f.Db.TelegramOutbox.Single(o => o.ChatId == Fixture.OwnerTg);
        Assert.Equal(req!.Id, ask.AccessRequestId);
        Assert.Contains("Friend &lt;3", ask.Text);
        Assert.Contains($"ar:{req.Id}:a", ask.ReplyMarkup);
        Assert.Contains($"ar:{req.Id}:r", ask.ReplyMarkup);

        // Pending, asked again: no second notification.
        Assert.Equal(AccessRequestService.RequestState.AlreadyPending,
            (await svc.RequestAsync(f.Bot, Fixture.FriendId, MessageSource.Telegram, null)).State);
        Assert.Single(f.Db.TelegramOutbox.Where(o => o.ChatId == Fixture.OwnerTg));

        // The message went out; then someone else presses Approve.
        ask.Status = TelegramOutboxStatus.Sent;
        ask.TelegramMessageId = 555;
        await f.Db.SaveChangesAsync();
        Assert.Equal(AccessRequestService.DecideState.NotOwner,
            (await svc.DecideAsync(req.Id, Fixture.FriendId, approve: true, Fixture.BotId)).State);
        Assert.False(f.Db.BotAccesses.Any(a => a.UserId == Fixture.FriendId));

        // The owner approves: access, the message edited without buttons, the requester told.
        Assert.Equal(AccessRequestService.DecideState.Done,
            (await svc.DecideAsync(req.Id, Fixture.OwnerId, approve: true, Fixture.BotId)).State);
        Assert.True(f.Db.BotAccesses.Any(a => a.BotId == Fixture.BotId && a.UserId == Fixture.FriendId));
        var edit = f.Db.TelegramOutbox.Single(o => o.Op == TelegramOutboxOp.Edit);
        Assert.Equal(ask.Id, edit.EditsOutboxId);
        Assert.Null(edit.ReplyMarkup);
        Assert.Contains("Approved", edit.Text);
        Assert.Contains(f.Db.TelegramOutbox.Where(o => o.ChatId == Fixture.FriendTg), o => o.Text.Contains("approved your request"));

        // A second decision is refused.
        Assert.Equal(AccessRequestService.DecideState.AlreadyDecided,
            (await svc.DecideAsync(req.Id, Fixture.OwnerId, approve: false, Fixture.BotId)).State);
    }

    [Fact]
    public async Task A_decision_before_the_notification_went_out_drops_it()
    {
        var f = new Fixture();
        f.Link(Fixture.OwnerId, Fixture.OwnerTg);
        var svc = new AccessRequestService(f.Db);
        var (_, req) = await svc.RequestAsync(f.Bot, Fixture.FriendId, MessageSource.Web, "code");
        Assert.Single(f.Db.TelegramOutbox);

        await svc.DecideAsync(req!.Id, Fixture.OwnerId, approve: false, Fixture.BotId);
        Assert.Empty(f.Db.TelegramOutbox); // never sent → removed, nothing to edit; the friend has no chat
    }

    [Fact]
    public async Task A_rejected_user_waits_an_hour_before_asking_again_from_telegram()
    {
        var f = new Fixture();
        var svc = new AccessRequestService(f.Db);
        var (_, req) = await svc.RequestAsync(f.Bot, Fixture.FriendId, MessageSource.Telegram, null);
        await svc.DecideAsync(req!.Id, Fixture.OwnerId, approve: false);

        Assert.Equal(AccessRequestService.RequestState.TooSoon,
            (await svc.RequestAsync(f.Bot, Fixture.FriendId, MessageSource.Telegram, null)).State);
        // The web (invite code) path keeps its rule: a rejected user may request again.
        Assert.Equal(AccessRequestService.RequestState.Reopened,
            (await svc.RequestAsync(f.Bot, Fixture.FriendId, MessageSource.Web, "code")).State);
    }

    [Fact]
    public async Task The_owner_and_existing_members_need_no_request()
    {
        var f = new Fixture();
        var svc = new AccessRequestService(f.Db);
        Assert.Equal(AccessRequestService.RequestState.IsOwner,
            (await svc.RequestAsync(f.Bot, Fixture.OwnerId, MessageSource.Telegram, null)).State);
        f.Db.BotAccesses.Add(new BotAccess { BotId = Fixture.BotId, UserId = Fixture.FriendId, GrantedAt = DateTime.UtcNow });
        f.Db.SaveChanges();
        Assert.Equal(AccessRequestService.RequestState.AlreadyHasAccess,
            (await svc.RequestAsync(f.Bot, Fixture.FriendId, MessageSource.Telegram, null)).State);
    }
}
