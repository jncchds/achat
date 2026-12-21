using System.Security.Claims;
using System.Text.Json;
using AChat.Api.Controllers;
using AChat.Api.Dtos;
using AChat.Api.Services;
using AChat.Api.Services.Mcp;
using AChat.Core.Interfaces;
using AChat.Core.Models;
using AChat.Infrastructure.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AChat.Tests;

/// <summary>MCP connections (docs/mcp-book.md §3): scope, offered tools, the tool rounds of a turn, the API.</summary>
public class McpTests
{
    private const int Owner = 1, Friend = 2, Stranger = 3, BotId = 9;

    // ── scope and offered tools (§3.1) ──────────────────────────────────────────

    private static Bot TheBot => new() { Id = BotId, OwnerId = Owner, Name = "Mira" };

    private static McpConnection Conn(int? userId, bool open = false, bool enabled = true, params string[] allowed) => new()
    {
        Id = 5, BotId = BotId, UserId = userId, Name = "srv", Url = "http://mcp", IsEnabled = enabled,
        AvailableToNonOwners = open,
        ToolsJson = McpToolbox.SerializeTools([Tool("lookup"), Tool("wipe", destructive: true)]),
        AllowedTools = allowed.ToList(),
    };

    private static McpToolInfo Tool(string name, bool destructive = false) => new(
        name, $"{name} things", JsonDocument.Parse("""{"type":"object","properties":{"q":{"type":"string"}}}""").RootElement.Clone(),
        ReadOnly: !destructive, Destructive: destructive);

    [Fact]
    public void Bot_level_connection_is_the_owners_unless_opened()
    {
        Assert.True(McpToolbox.InScope(Conn(null), TheBot, Owner));
        Assert.False(McpToolbox.InScope(Conn(null), TheBot, Friend));
        Assert.True(McpToolbox.InScope(Conn(null, open: true), TheBot, Friend));
        Assert.False(McpToolbox.InScope(Conn(null, open: true, enabled: false), TheBot, Owner));
    }

    [Fact]
    public void Conversation_level_connection_is_only_its_users()
    {
        Assert.True(McpToolbox.InScope(Conn(Friend), TheBot, Friend));
        Assert.False(McpToolbox.InScope(Conn(Friend), TheBot, Owner)); // not even the owner's
        Assert.False(McpToolbox.InScope(Conn(Friend), TheBot, Stranger));
    }

    [Fact]
    public void Only_allowed_tools_are_offered_and_never_destructive_ones_to_non_owners()
    {
        var c = Conn(null, open: true, allowed: ["lookup", "wipe"]);
        Assert.Equal(["lookup", "wipe"], McpToolbox.OfferedTools(c, TheBot, Owner).Select(t => t.Name));
        Assert.Equal(["lookup"], McpToolbox.OfferedTools(c, TheBot, Friend).Select(t => t.Name));
        Assert.Empty(McpToolbox.OfferedTools(Conn(null), TheBot, Owner)); // nothing allowed yet
        // A user's own connection: their call, destructive or not.
        Assert.Equal(["lookup", "wipe"], McpToolbox.OfferedTools(Conn(Friend, allowed: ["lookup", "wipe"]), TheBot, Friend).Select(t => t.Name));
    }

    [Theory]
    [InlineData("get_weather", "get_weather")]
    [InlineData("books.list", "books_list")]
    [InlineData("", "tool")]
    public void Tool_names_are_made_safe_for_every_provider(string name, string expected) =>
        Assert.Equal(expected, McpToolbox.SafeName(name));

    // ── a chat turn with tools (§3.3) ──────────────────────────────────────────

    private const string Envelope = """{"reply": "It's sunny in Lisbon.", "mood": null}""";

    private sealed class FakeGateway : IMcpGateway
    {
        public List<(string Url, IReadOnlyDictionary<string, string>? Headers)> Connects { get; } = [];
        public List<(string Tool, string Args)> Calls { get; } = [];
        public Func<string, JsonElement, McpCallOutcome> Answer { get; set; } = (_, _) => new("sunny, 24°C", false);
        public List<McpToolInfo> Tools { get; set; } = [Tool("lookup"), Tool("wipe", destructive: true)];

        public Task<IMcpSession> ConnectAsync(string url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
        {
            Connects.Add((url, headers));
            return Task.FromResult<IMcpSession>(new Session(this));
        }

        private sealed class Session(FakeGateway g) : IMcpSession
        {
            public Task<IReadOnlyList<McpToolInfo>> ListToolsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<McpToolInfo>>(g.Tools);

            public Task<McpCallOutcome> CallToolAsync(string tool, JsonElement arguments, CancellationToken ct)
            {
                g.Calls.Add((tool, arguments.GetRawText()));
                return Task.FromResult(g.Answer(tool, arguments));
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FakeKeys : IApiKeyProtector
    {
        public string? Protect(string? plaintext) => plaintext;
        public string? Unprotect(string? protectedValue) => null;
    }

    private sealed class Fixture
    {
        public AppDbContext Db { get; }
        public FakeLlmServer Model { get; } = new() { Default = FakeReply.Ok(Envelope) };
        public FakeGateway Gateway { get; } = new();
        public McpSecretProtector Secrets { get; } = new(new EphemeralDataProtectionProvider());
        public IConfiguration Config { get; }

        public Fixture(Dictionary<string, string?>? settings = null)
        {
            Db = new TestAppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            Config = new ConfigurationBuilder().AddInMemoryCollection(settings ?? []).Build();
            foreach (var (id, name) in new[] { (Owner, "owner"), (Friend, "friend"), (Stranger, "stranger") })
                Db.Users.Add(new User { Id = id, Username = name, DisplayName = name, PasswordHash = "x", IsActive = true, CreatedAt = DateTime.UtcNow });
            Db.LlmPresets.Add(new LlmPreset
            {
                Id = 1, OwnerId = Owner, Name = "Preset", Provider = LlmProvider.OpenAICompatible,
                BaseEndpoint = "http://localhost", GenerationModel = "m", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            Db.Bots.Add(new Bot
            {
                Id = BotId, OwnerId = Owner, Name = "Mira", CorePersona = "x", InviteCode = "c", PresetId = 1,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            Db.BotAccesses.Add(new BotAccess { BotId = BotId, UserId = Friend, GrantedAt = DateTime.UtcNow });
            Db.SaveChanges();
        }

        public McpConnection AddConnection(int? userId, bool open = false, Dictionary<string, string>? headers = null, params string[] allowed)
        {
            var c = new McpConnection
            {
                BotId = BotId, UserId = userId, CreatedByUserId = userId ?? Owner, Name = "weather", Url = "http://mcp.test/mcp",
                AvailableToNonOwners = open, HeadersEncrypted = Secrets.Protect(headers),
                ToolsJson = McpToolbox.SerializeTools(Gateway.Tools), AllowedTools = allowed.ToList(),
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            Db.McpConnections.Add(c);
            Db.SaveChanges();
            return c;
        }

        public ChatService Service() => new(
            Db, ScriptedLlm.Factory(Model), new FakeKeys(), MemoryRetriever.FromConfiguration(Config), Config,
            NullLogger<ChatService>.Instance,
            new McpToolbox(Db, Gateway, Secrets, Config, NullLogger<McpToolbox>.Instance));

        public Task<ChatService.ChatRunResult> Turn(int userId, string text, List<ChatService.ToolStatus>? statuses = null) =>
            Service().RunAsync(BotId, userId, text, _ => Task.CompletedTask, _ => Task.CompletedTask, _ => Task.CompletedTask,
                CancellationToken.None, onTool: s => { statuses?.Add(s); return Task.CompletedTask; });
    }

    private static FakeReply Call(string name, string args) => FakeReply.Calls(new FakeToolCall(name, args, "call_1"));

    [Fact]
    public async Task A_turn_calls_the_tool_then_answers_with_the_envelope()
    {
        var f = new Fixture();
        f.AddConnection(null, headers: new() { ["Authorization"] = "Bearer s3cret" }, allowed: ["lookup"]);
        f.Model.Enqueue(Call("lookup", """{"q":"Lisbon weather"}"""), FakeReply.Ok(Envelope));
        var statuses = new List<ChatService.ToolStatus>();

        var result = await f.Turn(Owner, "What's the weather in Lisbon?", statuses);

        Assert.False(result.Failed);
        Assert.Equal("It's sunny in Lisbon.", result.AssistantContent);
        Assert.Equal(1, result.ToolCalls);
        Assert.Equal([("lookup", """{"q":"Lisbon weather"}""")], f.Gateway.Calls);
        Assert.Equal("Bearer s3cret", f.Gateway.Connects.Single().Headers!["Authorization"]);
        Assert.Equal([new ChatService.ToolStatus("lookup", "weather")], statuses);

        // Round 1 offered only the allowed tool; round 2 carried its result back.
        Assert.Equal(2, f.Model.CallCount);
        Assert.Equal(["lookup"], f.Model.Requests[0].ToolNames);
        Assert.Contains("sunny, 24", f.Model.Requests[1].Body);
        Assert.Contains("you have tools that reach outside services", f.Model.Requests[0].Body); // the tool instructions are in the system block

        var log = await f.Db.LlmInteractions.SingleAsync();
        Assert.Contains("\"tool\":\"lookup\"", log.ToolCalls);
        Assert.Contains("sunny", log.ToolCalls);
        Assert.DoesNotContain("s3cret", log.ToolCalls + log.RequestBody + log.Notes); // headers never logged
        // The timeline holds the user turn and the reply only — no tool traffic.
        Assert.Equal(2, await f.Db.Messages.CountAsync());
    }

    [Fact]
    public async Task Without_tools_in_scope_the_turn_is_unchanged()
    {
        var f = new Fixture();
        f.AddConnection(null, allowed: ["lookup"]); // the owner's, not opened to others

        var result = await f.Turn(Friend, "hi");

        Assert.Equal("It's sunny in Lisbon.", result.AssistantContent);
        Assert.Equal(1, f.Model.CallCount);
        Assert.Empty(f.Model.LastRequest.ToolNames);
        Assert.DoesNotContain("you have tools that reach outside services", f.Model.LastRequest.Body);
        Assert.Empty(f.Gateway.Connects);
    }

    [Fact]
    public async Task An_opened_connection_reaches_others_without_its_destructive_tools()
    {
        var f = new Fixture();
        f.AddConnection(null, open: true, allowed: ["lookup", "wipe"]);

        await f.Turn(Friend, "hi");

        Assert.Equal(["lookup"], f.Model.Requests[0].ToolNames);
    }

    [Fact]
    public async Task A_users_own_connection_is_not_offered_to_the_owner()
    {
        var f = new Fixture();
        f.AddConnection(Friend, allowed: ["lookup"]);

        await f.Turn(Owner, "hi");
        Assert.Empty(f.Model.LastRequest.ToolNames);

        await f.Turn(Friend, "hi");
        Assert.Equal(["lookup"], f.Model.LastRequest.ToolNames);
    }

    [Fact]
    public async Task A_failing_tool_gives_the_model_an_error_and_the_turn_goes_on()
    {
        var f = new Fixture();
        f.AddConnection(null, allowed: ["lookup"]);
        f.Gateway.Answer = (_, _) => throw new HttpRequestException("connection refused");
        f.Model.Enqueue(Call("lookup", "{}"), FakeReply.Ok(Envelope));

        var result = await f.Turn(Owner, "weather?");

        Assert.False(result.Failed);
        Assert.Equal("It's sunny in Lisbon.", result.AssistantContent);
        Assert.Contains("connection refused", f.Model.Requests[1].Body);
        Assert.Contains("connection refused", (await f.Db.LlmInteractions.SingleAsync()).ToolCalls);
    }

    [Fact]
    public async Task Past_the_round_limit_the_model_may_not_call_tools()
    {
        var f = new Fixture(new() { ["Mcp:MaxToolRounds"] = "2" });
        f.AddConnection(null, allowed: ["lookup"]);
        f.Model.Enqueue(Call("lookup", "{}"), Call("lookup", "{}"), Call("lookup", "{}"));
        f.Model.Default = FakeReply.Ok(Envelope);

        var result = await f.Turn(Owner, "weather?");

        Assert.Equal(2, f.Gateway.Calls.Count);
        Assert.Equal(3, f.Model.CallCount);
        Assert.Equal("none", f.Model.Requests[2].Json?["tool_choice"]?.GetValue<string>());
        var log = await f.Db.LlmInteractions.SingleAsync();
        Assert.Contains("ToolCallsIgnored", log.Notes);
        Assert.False(result.Failed);
    }

    // ── the API (§3.1) ─────────────────────────────────────────────────────────

    private static McpController Api(Fixture f, int userId) => new(f.Db, f.Gateway, f.Secrets, f.Config, NullLogger<McpController>.Instance)
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", userId.ToString())], "test")),
            },
        },
    };

    private static T Value<T>(ActionResult<T> r) where T : class =>
        r.Value ?? (T)((ObjectResult)r.Result!).Value!;

    [Fact]
    public async Task Creating_lists_the_tools_and_allows_none()
    {
        var f = new Fixture();
        var dto = Value(await Api(f, Owner).Create(BotId,
            new McpConnectionCreateRequest("bot", "weather", "http://mcp.test/mcp", new() { ["Authorization"] = "Bearer x" }),
            CancellationToken.None));

        Assert.Equal("bot", dto.Scope);
        Assert.Equal(["lookup", "wipe"], dto.Tools.Select(t => t.Name));
        Assert.All(dto.Tools, t => Assert.False(t.Allowed));
        Assert.Equal(["Authorization"], dto.HeaderNames); // names, never values
        Assert.NotNull(dto.RefreshedAt);
    }

    [Fact]
    public async Task Only_the_owner_adds_bot_level_connections()
    {
        var f = new Fixture();
        var r = await Api(f, Friend).Create(BotId, new McpConnectionCreateRequest("bot", "x", "http://mcp.test/mcp"), CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(r.Result);

        var mine = await Api(f, Friend).Create(BotId, new McpConnectionCreateRequest("conversation", "x", "http://mcp.test/mcp"), CancellationToken.None);
        Assert.Equal("conversation", Value(mine).Scope);

        var stranger = await Api(f, Stranger).Create(BotId, new McpConnectionCreateRequest("conversation", "x", "http://mcp.test/mcp"), CancellationToken.None);
        Assert.IsType<NotFoundResult>(stranger.Result);
    }

    [Fact]
    public async Task Others_see_an_opened_connection_without_url_or_headers_and_cannot_edit_it()
    {
        var f = new Fixture();
        var c = f.AddConnection(null, open: true, headers: new() { ["Authorization"] = "Bearer x" }, allowed: ["lookup", "wipe"]);

        var list = Value(await Api(f, Friend).List(BotId, CancellationToken.None));
        var seen = Assert.Single(list.Connections);
        Assert.False(seen.CanEdit);
        Assert.Null(seen.Url);
        Assert.Empty(seen.HeaderNames);
        Assert.Equal(["lookup"], seen.Tools.Select(t => t.Name)); // what they can use

        Assert.IsType<NotFoundResult>(await Api(f, Friend).Delete(c.Id, CancellationToken.None));
        Assert.IsType<NotFoundResult>((await Api(f, Friend).SetTools(c.Id, new McpToolsRequest(["lookup"]), CancellationToken.None)).Result);
    }

    [Fact]
    public async Task Allowing_a_tool_the_server_does_not_list_is_refused()
    {
        var f = new Fixture();
        var c = f.AddConnection(null);
        var r = await Api(f, Owner).SetTools(c.Id, new McpToolsRequest(["lookup", "nope"]), CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(r.Result);

        var ok = Value(await Api(f, Owner).SetTools(c.Id, new McpToolsRequest(["lookup"]), CancellationToken.None));
        Assert.True(ok.Tools.Single(t => t.Name == "lookup").Allowed);
    }

    [Fact]
    public async Task Changing_the_url_forgets_the_allowed_tools()
    {
        var f = new Fixture();
        var c = f.AddConnection(null, allowed: ["lookup"]);
        var dto = Value(await Api(f, Owner).Update(c.Id, new McpConnectionUpdateRequest(Url: "http://other.test/mcp"), CancellationToken.None));
        Assert.All(dto.Tools, t => Assert.False(t.Allowed));
    }

    [Fact]
    public async Task Bad_urls_and_headers_are_refused()
    {
        var f = new Fixture();
        var api = Api(f, Owner);
        Assert.IsType<BadRequestObjectResult>((await api.Create(BotId, new McpConnectionCreateRequest("bot", "x", "file:///etc/passwd"), CancellationToken.None)).Result);
        Assert.IsType<BadRequestObjectResult>((await api.Create(BotId, new McpConnectionCreateRequest("bot", "x", "http://ok.test",
            new() { ["X-Bad"] = "a\r\nInjected: yes" }), CancellationToken.None)).Result);
    }
}
