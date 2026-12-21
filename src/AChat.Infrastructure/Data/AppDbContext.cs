using AChat.Core.Models;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace AChat.Infrastructure.Data;

/// <summary>
/// Also hosts the Data Protection key ring (PersistKeysToDbContext, §7.3), so the
/// key material survives container rebuilds and travels with a database backup.
/// </summary>
public class AppDbContext : DbContext, IDataProtectionKeyContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options)
    {
    }

    public DbSet<User> Users => Set<User>();
    public DbSet<LlmPreset> LlmPresets => Set<LlmPreset>();
    public DbSet<Bot> Bots => Set<Bot>();
    public DbSet<BotDirective> BotDirectives => Set<BotDirective>();
    public DbSet<PersonaVersion> PersonaVersions => Set<PersonaVersion>();
    public DbSet<BotTrait> BotTraits => Set<BotTrait>();
    public DbSet<Conversation> Conversations => Set<Conversation>();
    public DbSet<Message> Messages => Set<Message>();
    public DbSet<Memory> Memories => Set<Memory>();
    public DbSet<ConversationSummary> ConversationSummaries => Set<ConversationSummary>();
    public DbSet<LlmInteraction> LlmInteractions => Set<LlmInteraction>();
    public DbSet<BotAccess> BotAccesses => Set<BotAccess>();
    public DbSet<AccessRequest> AccessRequests => Set<AccessRequest>();
    public DbSet<WorkItem> WorkItems => Set<WorkItem>();
    public DbSet<TelegramBot> TelegramBots => Set<TelegramBot>();
    public DbSet<TelegramAccount> TelegramAccounts => Set<TelegramAccount>();
    public DbSet<TelegramLinkToken> TelegramLinkTokens => Set<TelegramLinkToken>();
    public DbSet<TelegramChat> TelegramChats => Set<TelegramChat>();
    public DbSet<TelegramOutbox> TelegramOutbox => Set<TelegramOutbox>();
    public DbSet<McpConnection> McpConnections => Set<McpConnection>();

    // Data Protection key ring (added by Microsoft.AspNetCore.DataProtection.EntityFrameworkCore).
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // pgvector extension (§6).
        modelBuilder.HasPostgresExtension("vector");

        // ── User ──────────────────────────────────────────────────────────────
        modelBuilder.Entity<User>(u =>
        {
            u.ToTable("Users");
            u.HasIndex(x => x.Username).IsUnique();
            u.Property(x => x.Username).HasMaxLength(64).IsRequired();
            u.Property(x => x.DisplayName).HasMaxLength(100).IsRequired();
            u.Property(x => x.PasswordHash).HasMaxLength(512).IsRequired();
            u.Property(x => x.Timezone).HasMaxLength(64);
            u.Property(x => x.IsAdmin).HasDefaultValue(false);
            u.Property(x => x.IsActive).HasDefaultValue(true);
        });

        // ── LlmPreset ─────────────────────────────────────────────────────────
        modelBuilder.Entity<LlmPreset>(p =>
        {
            p.ToTable("LlmPresets");
            p.HasIndex(x => x.OwnerId);
            p.Property(x => x.Name).HasMaxLength(100).IsRequired();
            p.Property(x => x.BaseEndpoint).HasMaxLength(500).IsRequired();
            p.Property(x => x.ApiKeyEncrypted).HasColumnType("bytea");
            p.Property(x => x.GenerationModel).HasMaxLength(200).IsRequired();
            p.Property(x => x.UtilityModel).HasMaxLength(200);
            p.Property(x => x.EmbeddingModel).HasMaxLength(200);
            p.Property(x => x.Temperature).HasDefaultValue(null);
            p.HasOne(x => x.Owner).WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
        });

        // ── Bot ───────────────────────────────────────────────────────────────
        modelBuilder.Entity<Bot>(b =>
        {
            b.ToTable("Bots");
            b.HasIndex(x => x.OwnerId);
            b.HasIndex(x => x.PresetId);
            b.Property(x => x.Name).HasMaxLength(100).IsRequired();
            b.Property(x => x.AvatarUrl).HasMaxLength(2000);
            b.Property(x => x.SpeechStyle).HasMaxLength(2000);
            b.Property(x => x.Greeting).HasMaxLength(2000);
            b.Property(x => x.InviteCode).HasMaxLength(64).IsRequired();
            b.HasOne(x => x.Owner).WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
            // A bot uses exactly one preset, which must belong to the same owner (§2.2).
            b.HasOne(x => x.Preset).WithMany().HasForeignKey(x => x.PresetId).OnDelete(DeleteBehavior.Restrict);
            b.Property(x => x.EvolutionEnabled).HasDefaultValue(true);
            b.Property(x => x.Suspended).HasDefaultValue(false);
        });

        // ── BotDirective: discrete, individually editable directives (§2.4) ────
        modelBuilder.Entity<BotDirective>(d =>
        {
            d.ToTable("BotDirectives");
            d.HasIndex(x => x.BotId);
            d.Property(x => x.Text).HasMaxLength(2000).IsRequired();
            d.Property(x => x.IsActive).HasDefaultValue(true);
            d.HasOne(x => x.Bot).WithMany().HasForeignKey(x => x.BotId).OnDelete(DeleteBehavior.Cascade);
        });

        // ── PersonaVersion: versioned evolved-traits layer (§2.4) ────────────
        modelBuilder.Entity<PersonaVersion>(v =>
        {
            v.ToTable("PersonaVersions");
            v.HasIndex(x => x.BotId);
            v.Property(x => x.Content).IsRequired();
            v.Property(x => x.Source).HasDefaultValue(PersonaVersionSource.Initial);
            v.HasOne(x => x.Bot).WithMany().HasForeignKey(x => x.BotId).OnDelete(DeleteBehavior.Cascade);
        });

        // ── BotTrait: items of the evolved layer (§2.4, §4.7) ─────────────────
        modelBuilder.Entity<BotTrait>(t =>
        {
            t.ToTable("BotTraits");
            t.HasIndex(x => new { x.BotId, x.RetiredAt });
            t.Property(x => x.Text).IsRequired();
            t.HasOne(x => x.Bot).WithMany().HasForeignKey(x => x.BotId).OnDelete(DeleteBehavior.Cascade);
        });

        // ── Conversation: one continuous timeline per (BotId, UserId) (§2.3) ──
        modelBuilder.Entity<Conversation>(c =>
        {
            c.ToTable("Conversations");
            c.HasIndex(x => new { x.BotId, x.UserId }).IsUnique();
            c.Property(x => x.LastMessageAt);
            c.Property(x => x.Mood).HasMaxLength(200);
            c.Property(x => x.MoodChangedAtMessageId).HasDefaultValue(0);
            c.HasOne(x => x.Bot).WithMany().HasForeignKey(x => x.BotId).OnDelete(DeleteBehavior.Cascade);
            c.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        // ── Message ───────────────────────────────────────────────────────────
        modelBuilder.Entity<Message>(m =>
        {
            m.ToTable("Messages");
            m.HasIndex(x => new { x.ConversationId, x.CreatedAt });
            m.Property(x => x.Content).IsRequired();
            m.Property(x => x.IsComplete).HasDefaultValue(true);
            m.HasOne(x => x.Conversation).WithMany().HasForeignKey(x => x.ConversationId).OnDelete(DeleteBehavior.Cascade);
        });

        // ── Memory (§5.8) ─────────────────────────────────────────────────────
        modelBuilder.Entity<Memory>(mm =>
        {
            mm.ToTable("Memories");
            // Composite scope index narrows the vector scan (§5.1, §6).
            mm.HasIndex(x => new { x.BotId, x.UserId });
            mm.HasIndex(x => x.SupersededByMemoryId);
            mm.Property(x => x.Content).IsRequired();
            // Variable-length vector column — no dimension, so presets with different
            // embedding models/dimensions coexist (§6).
            mm.Property(x => x.Embedding).HasColumnType("vector");
            mm.Property(x => x.EmbeddingModel).HasMaxLength(200).IsRequired();
            mm.Property(x => x.Importance).HasDefaultValue(3);
            mm.Property(x => x.IsPinned).HasDefaultValue(false);
            mm.Property(x => x.IsDeleted).HasDefaultValue(false);
            mm.Property(x => x.RecallCount).HasDefaultValue(0);
        });

        // ── ConversationSummary: one row per (BotId, UserId) (§5.2) ───────────
        modelBuilder.Entity<ConversationSummary>(s =>
        {
            s.ToTable("ConversationSummaries");
            s.HasIndex(x => new { x.BotId, x.UserId }).IsUnique();
            s.Property(x => x.Content).IsRequired();
            s.Property(x => x.TokenCount).HasDefaultValue(0);
        });

        // ── LlmInteraction (§4.4) ─────────────────────────────────────────────
        modelBuilder.Entity<LlmInteraction>(i =>
        {
            i.ToTable("LlmInteractions");
            i.HasIndex(x => new { x.BotId, x.CreatedAt });
            i.HasIndex(x => x.UserId);
            i.HasIndex(x => x.PresetId);
            i.HasIndex(x => new { x.Purpose, x.CreatedAt });
            i.Property(x => x.Model).HasMaxLength(200).IsRequired();
            i.Property(x => x.Endpoint).HasMaxLength(500).IsRequired();
            i.Property(x => x.RequestBody).IsRequired();
            i.Property(x => x.FinishReason).HasMaxLength(50);
            i.Property(x => x.Failed).HasDefaultValue(false);
            i.HasOne(x => x.Bot).WithMany().HasForeignKey(x => x.BotId).OnDelete(DeleteBehavior.SetNull);
            i.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
            // The audit log outlives presets: deleting one nulls the reference
            // rather than blocking the deletion (§4.4).
            i.HasOne(x => x.Preset).WithMany().HasForeignKey(x => x.PresetId).OnDelete(DeleteBehavior.SetNull);
        });

        // ── McpConnection (docs/mcp-book.md §3) ───────────────────────────────
        modelBuilder.Entity<McpConnection>(c =>
        {
            c.ToTable("McpConnections");
            c.HasIndex(x => new { x.BotId, x.UserId });
            c.Property(x => x.Name).HasMaxLength(100).IsRequired();
            c.Property(x => x.Url).HasMaxLength(1000).IsRequired();
            c.Property(x => x.HeadersEncrypted).HasColumnType("bytea");
            c.Property(x => x.IsEnabled).HasDefaultValue(true);
            c.Property(x => x.LastError).HasMaxLength(1000);
            c.HasOne(x => x.Bot).WithMany().HasForeignKey(x => x.BotId).OnDelete(DeleteBehavior.Cascade);
            c.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        // ── BotAccess (§2.5) ──────────────────────────────────────────────────
        modelBuilder.Entity<BotAccess>(a =>
        {
            a.ToTable("BotAccesses");
            a.HasIndex(x => new { x.BotId, x.UserId }).IsUnique();
            a.HasOne(x => x.Bot).WithMany().HasForeignKey(x => x.BotId).OnDelete(DeleteBehavior.Cascade);
            a.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        // ── WorkItem: the durable background-work queue (§12b) ────────────────────
        modelBuilder.Entity<WorkItem>(w =>
        {
            w.ToTable("WorkItems");
            // One live item per (kind, conversation) — the producer's upsert key.
            w.HasIndex(x => new { x.Kind, x.ConversationId }).IsUnique();
            // The worker's claim: due pending items, oldest first.
            w.HasIndex(x => new { x.Status, x.NextTryAt });
            w.Property(x => x.Kind).HasDefaultValue(WorkKind.Extraction);
            w.Property(x => x.Status).HasDefaultValue(WorkStatus.Pending);
            w.Property(x => x.Attempts).HasDefaultValue(0);
            w.Property(x => x.MaxAttempts).HasDefaultValue(5);
            w.Property(x => x.LastFailure).HasMaxLength(2000);
        });

        // ── AccessRequest (§2.5) ──────────────────────────────────────────────
        modelBuilder.Entity<AccessRequest>(r =>
        {
            r.ToTable("AccessRequests");
            r.HasIndex(x => new { x.BotId, x.RequesterId }).IsUnique();
            r.HasIndex(x => new { x.BotId, x.Status });
            r.Property(x => x.InviteCode).HasMaxLength(64);
            r.HasOne(x => x.Bot).WithMany().HasForeignKey(x => x.BotId).OnDelete(DeleteBehavior.Cascade);
            r.HasOne(x => x.Requester).WithMany().HasForeignKey(x => x.RequesterId).OnDelete(DeleteBehavior.Cascade);
        });

        // ── Telegram bridge (docs/telegram.md) ────────────────────────────────
        modelBuilder.Entity<TelegramBot>(t =>
        {
            t.ToTable("TelegramBots");
            t.HasKey(x => x.BotId);
            t.HasIndex(x => x.TelegramBotId).IsUnique();
            t.Property(x => x.TokenEncrypted).HasColumnType("bytea").IsRequired();
            t.Property(x => x.Username).HasMaxLength(64).IsRequired();
            t.Property(x => x.LastError).HasMaxLength(1000);
            t.HasOne(x => x.Bot).WithOne().HasForeignKey<TelegramBot>(x => x.BotId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TelegramAccount>(t =>
        {
            t.ToTable("TelegramAccounts");
            t.HasKey(x => x.UserId);
            t.HasIndex(x => x.TelegramUserId).IsUnique();
            t.Property(x => x.TelegramUsername).HasMaxLength(64);
            t.Property(x => x.TelegramName).HasMaxLength(200);
            t.HasOne(x => x.User).WithOne().HasForeignKey<TelegramAccount>(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TelegramLinkToken>(t =>
        {
            t.ToTable("TelegramLinkTokens");
            t.HasIndex(x => x.TokenHash).IsUnique();
            t.HasIndex(x => x.UserId);
            t.Property(x => x.TokenHash).HasMaxLength(64).IsRequired();
            t.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TelegramChat>(t =>
        {
            t.ToTable("TelegramChats");
            t.HasIndex(x => new { x.BotId, x.UserId }).IsUnique();
            t.HasIndex(x => x.UserId);
            t.HasOne(x => x.Bot).WithMany().HasForeignKey(x => x.BotId).OnDelete(DeleteBehavior.Cascade);
            t.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TelegramOutbox>(t =>
        {
            t.ToTable("TelegramOutbox");
            t.HasIndex(x => new { x.Status, x.BotId, x.ChatId, x.Id });
            t.HasIndex(x => x.AccessRequestId);
            t.Property(x => x.Text).HasMaxLength(8192).IsRequired();
            t.Property(x => x.LastFailure).HasMaxLength(2000);
            t.HasOne<Bot>().WithMany().HasForeignKey(x => x.BotId).OnDelete(DeleteBehavior.Cascade);
            t.HasOne(x => x.Message).WithMany().HasForeignKey(x => x.MessageId).OnDelete(DeleteBehavior.SetNull);
            t.HasOne<AccessRequest>().WithMany().HasForeignKey(x => x.AccessRequestId).OnDelete(DeleteBehavior.SetNull);
        });
    }
}
