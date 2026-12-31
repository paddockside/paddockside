using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Paddockside.Infrastructure.Identity;

/// <summary>
/// People, credentials and memberships, in the <c>identity</c> schema. Kept apart from
/// <see cref="Persistence.PaddocksideDbContext"/> because a person exists before any tenant is chosen, so these
/// tables cannot sit behind the tenant filter. Memberships are only ever read for the signed-in person.
/// </summary>
public sealed class PaddocksideIdentityDbContext(DbContextOptions<PaddocksideIdentityDbContext> options)
    : IdentityUserContext<Person, Guid>(options)
{
    public DbSet<Membership> Memberships => Set<Membership>();

    public DbSet<SignInToken> SignInTokens => Set<SignInToken>();

    public DbSet<StaffDevice> StaffDevices => Set<StaffDevice>();

    public DbSet<RememberedDevice> RememberedDevices => Set<RememberedDevice>();

    public DbSet<StaffInvitation> StaffInvitations => Set<StaffInvitation>();

    public DbSet<LegalAcceptance> LegalAcceptances => Set<LegalAcceptance>();

    public DbSet<SignInAttempt> SignInAttempts => Set<SignInAttempt>();

    public DbSet<PlatformAlert> PlatformAlerts => Set<PlatformAlert>();

    public DbSet<PlatformSetting> PlatformSettings => Set<PlatformSetting>();

    public DbSet<ServiceSnapshot> ServiceSnapshots => Set<ServiceSnapshot>();

    public DbSet<SupportConversation> SupportConversations => Set<SupportConversation>();

    public DbSet<SupportMessage> SupportMessages => Set<SupportMessage>();

    public DbSet<SupportFactSheet> SupportFactSheets => Set<SupportFactSheet>();

    public DbSet<SalesLead> SalesLeads => Set<SalesLead>();

    public DbSet<SalesNote> SalesNotes => Set<SalesNote>();

    public DbSet<ErasedBusiness> ErasedBusinesses => Set<ErasedBusiness>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.HasDefaultSchema("identity");

        builder.Entity<Person>().ToTable("People");
        builder.Entity<Microsoft.AspNetCore.Identity.IdentityUserClaim<Guid>>().ToTable("PersonClaims");
        builder.Entity<Microsoft.AspNetCore.Identity.IdentityUserLogin<Guid>>().ToTable("PersonLogins");
        builder.Entity<Microsoft.AspNetCore.Identity.IdentityUserToken<Guid>>().ToTable("PersonTokens");

        builder.Entity<Membership>(b =>
        {
            b.HasKey(m => m.Id);
            b.Property(m => m.Role).HasConversion<string>().HasMaxLength(32);
            b.Property(m => m.Status).HasConversion<string>().HasMaxLength(32);
            b.Property(m => m.Name).HasMaxLength(Membership.NameLength);
            b.Ignore(m => m.Class);
            b.HasIndex(m => new { m.PersonId, m.TenantId, m.Role }).IsUnique();
            b.HasIndex(m => m.TenantId);
            b.HasOne<Person>().WithMany(p => p.Memberships).HasForeignKey(m => m.PersonId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<SignInToken>(b =>
        {
            b.HasKey(t => t.Id);
            b.Property(t => t.Purpose).HasConversion<string>().HasMaxLength(32);
            b.Property(t => t.TokenHash).HasMaxLength(64).IsUnicode(false);
            b.Property(t => t.CodeHash).HasMaxLength(64).IsUnicode(false);
            b.Property(t => t.BindingHash).HasMaxLength(64).IsUnicode(false);
            b.Property(t => t.Email).HasMaxLength(320);
            b.Property(t => t.Mobile).HasMaxLength(20);
            b.Property(t => t.ReturnPath).HasMaxLength(400);
            b.HasIndex(t => t.TokenHash).IsUnique().HasFilter("[TokenHash] IS NOT NULL");
            b.HasIndex(t => t.BindingHash);
            b.HasIndex(t => t.ExpiresAt);
        });

        builder.Entity<StaffDevice>(b =>
        {
            b.HasKey(d => d.Id);
            b.Property(d => d.Label).HasMaxLength(StaffDevice.LabelLength);
            b.HasIndex(d => d.PersonId);
            b.HasOne<Person>().WithMany().HasForeignKey(d => d.PersonId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<RememberedDevice>(b =>
        {
            b.HasKey(d => d.Id);
            b.Property(d => d.Label).HasMaxLength(RememberedDevice.LabelLength);
            b.Property(d => d.TokenHash).HasMaxLength(64).IsUnicode(false);
            b.HasIndex(d => d.TokenHash).IsUnique();
            b.HasIndex(d => d.PersonId);
            b.Ignore(d => d.Until);
            b.HasOne<Person>().WithMany().HasForeignKey(d => d.PersonId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<LegalAcceptance>(b =>
        {
            b.HasKey(a => a.Id);
            b.Property(a => a.Document).HasMaxLength(20).IsUnicode(false);
            b.Property(a => a.Version).HasMaxLength(20).IsUnicode(false);
            b.Property(a => a.IpAddress).HasMaxLength(64).IsUnicode(false);
            b.Property(a => a.UserAgent).HasMaxLength(300);
            b.HasIndex(a => new { a.PersonId, a.Document, a.Version }).IsUnique();
            b.HasOne<Person>().WithMany().HasForeignKey(a => a.PersonId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<SignInAttempt>(b =>
        {
            b.HasKey(a => a.Id);
            b.Property(a => a.Email).HasMaxLength(SignInAttempt.EmailLength);
            b.Property(a => a.Kind).HasConversion<string>().HasMaxLength(16).IsUnicode(false);
            b.Property(a => a.Method).HasConversion<string>().HasMaxLength(16).IsUnicode(false);
            b.Property(a => a.Outcome).HasConversion<string>().HasMaxLength(16).IsUnicode(false);
            b.Property(a => a.IpAddress).HasMaxLength(SignInAttempt.IpLength).IsUnicode(false);
            b.Property(a => a.UserAgent).HasMaxLength(SignInAttempt.UserAgentLength);
            b.Ignore(a => a.Succeeded);
            b.HasIndex(a => a.At);
            b.HasIndex(a => new { a.PersonId, a.At });
            b.HasIndex(a => new { a.IpAddress, a.At });
        });

        builder.Entity<PlatformAlert>(b =>
        {
            b.HasKey(a => a.Id);
            b.Property(a => a.Kind).HasMaxLength(PlatformAlert.KindLength).IsUnicode(false);
            b.Property(a => a.Key).HasMaxLength(PlatformAlert.KeyLength);
            b.Property(a => a.Title).HasMaxLength(PlatformAlert.TitleLength);
            b.Property(a => a.Detail).HasMaxLength(PlatformAlert.DetailLength);
            b.Property(a => a.DismissedBy).HasMaxLength(200);
            b.Ignore(a => a.NeedsAttention);
            b.HasIndex(a => a.Key).IsUnique();
        });

        builder.Entity<PlatformSetting>(b =>
        {
            b.HasKey(s => s.Key);
            b.Property(s => s.Key).HasMaxLength(PlatformSetting.KeyLength).IsUnicode(false);
            b.Property(s => s.Value).HasMaxLength(PlatformSetting.ValueLength);
            b.Property(s => s.UpdatedBy).HasMaxLength(320);
        });

        builder.Entity<ServiceSnapshot>(b =>
        {
            b.HasKey(s => s.Id);
            b.Property(s => s.Service).HasMaxLength(ServiceSnapshot.ServiceLength).IsUnicode(false);
            b.Property(s => s.Currency).HasMaxLength(ServiceSnapshot.CurrencyLength).IsUnicode(false);
            b.Property(s => s.Usage).HasPrecision(18, 4);
            b.Property(s => s.Spend).HasPrecision(18, 4);
            b.Property(s => s.Balance).HasPrecision(18, 4);
            b.HasIndex(s => new { s.Service, s.Day }).IsUnique();
        });

        // The support inbox (David, 8 Dec 2026): numbered from 1001 by a sequence, so two arrivals at once never share a number.
        builder.HasSequence<int>("SupportNumbers").StartsAt(1001);
        builder.Entity<SupportConversation>(b =>
        {
            b.HasKey(c => c.Id);
            b.Property(c => c.Number).HasDefaultValueSql("NEXT VALUE FOR [identity].[SupportNumbers]");
            b.HasIndex(c => c.Number).IsUnique();
            b.Property(c => c.Subject).HasMaxLength(SupportConversation.SubjectLength);
            b.Property(c => c.FromName).HasMaxLength(SupportConversation.NameLength);
            b.Property(c => c.FromEmail).HasMaxLength(SupportConversation.EmailLength);
            b.Property(c => c.TenantName).HasMaxLength(SupportConversation.NameLength);
            b.Property(c => c.Source).HasConversion<string>().HasMaxLength(16).IsUnicode(false);
            b.Property(c => c.Status).HasConversion<string>().HasMaxLength(16).IsUnicode(false);
            b.Property(c => c.Kind).HasConversion<string>().HasMaxLength(16).IsUnicode(false);
            b.Property(c => c.Summary).HasMaxLength(SupportConversation.SummaryLength);
            b.Property(c => c.Reason).HasMaxLength(SupportConversation.ReasonLength);
            b.Property(c => c.Details).HasMaxLength(SupportConversation.DetailsLength);
            b.HasIndex(c => new { c.Status, c.StatusSince });
            b.HasIndex(c => new { c.FromEmail, c.LastMessageAt });
            b.HasMany(c => c.Messages).WithOne().HasForeignKey(m => m.ConversationId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<SalesLead>().WithMany().HasForeignKey(c => c.LeadId).OnDelete(DeleteBehavior.SetNull);
        });

        // Sales leads and onboarding (David, 30 Dec 2026).
        builder.Entity<SalesLead>(b =>
        {
            b.HasKey(l => l.Id);
            b.Property(l => l.Source).HasConversion<string>().HasMaxLength(16).IsUnicode(false);
            b.Property(l => l.Stage).HasConversion<string>().HasMaxLength(16).IsUnicode(false);
            b.Property(l => l.Name).HasMaxLength(SalesLead.NameLength);
            b.Property(l => l.Business).HasMaxLength(SalesLead.NameLength);
            b.Property(l => l.Email).HasMaxLength(SalesLead.EmailLength);
            b.Property(l => l.Phone).HasMaxLength(SalesLead.PhoneLength);
            b.Property(l => l.Horses).HasMaxLength(SalesLead.HorsesLength);
            b.Property(l => l.Message).HasMaxLength(SalesLead.MessageLength);
            b.Property(l => l.NextStep).HasMaxLength(SalesLead.NextStepLength);
            b.Property(l => l.LostReason).HasMaxLength(SalesLead.LostReasonLength);
            b.Property(l => l.TextSid).HasMaxLength(SalesLead.SidLength).IsUnicode(false);
            b.Property(l => l.TextProblem).HasMaxLength(SalesLead.ProblemLength);
            b.HasIndex(l => new { l.Stage, l.StageSince });
            b.HasIndex(l => l.Email);
            b.HasIndex(l => l.TextSid);
            b.HasIndex(l => l.TenantId);
            b.HasMany(l => l.Notes).WithOne().HasForeignKey(n => n.LeadId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<ErasedBusiness>(b =>
        {
            b.HasKey(e => e.Id);
            b.Property(e => e.Name).HasMaxLength(200);
            b.Property(e => e.Slug).HasMaxLength(30);
            b.Property(e => e.ClosedBy).HasMaxLength(320);
            b.HasIndex(e => e.TenantId).IsUnique();
            b.HasIndex(e => e.Slug);
        });

        builder.Entity<SalesNote>(b =>
        {
            b.HasKey(n => n.Id);
            b.Property(n => n.Text).HasMaxLength(SalesNote.TextLength);
            b.Property(n => n.By).HasMaxLength(SalesLead.EmailLength);
            b.HasIndex(n => new { n.LeadId, n.At });
        });

        builder.Entity<SupportMessage>(b =>
        {
            b.HasKey(m => m.Id);
            b.Property(m => m.FromName).HasMaxLength(SupportConversation.NameLength);
            b.Property(m => m.FromEmail).HasMaxLength(SupportConversation.EmailLength);
            b.Property(m => m.Text).HasMaxLength(SupportMessage.TextLength);
            b.Property(m => m.TextHtml).HasMaxLength(SupportMessage.HtmlLength);
            b.Property(m => m.MessageId).HasMaxLength(SupportMessage.MessageIdLength);
            b.Property(m => m.InReplyTo).HasMaxLength(SupportMessage.MessageIdLength);
            b.Property(m => m.References).HasMaxLength(SupportMessage.ReferencesLength);
            b.Property(m => m.AttachmentNames).HasMaxLength(SupportMessage.AttachmentsLength);
            b.Property(m => m.SentBy).HasMaxLength(SupportConversation.NameLength);
            b.HasIndex(m => m.MessageId).IsUnique().HasFilter("[MessageId] IS NOT NULL");
            b.HasIndex(m => new { m.ConversationId, m.At });
        });

        builder.Entity<SupportFactSheet>(b =>
        {
            b.HasKey(s => s.Id);
            b.Property(s => s.Id).ValueGeneratedNever();
            b.Property(s => s.UpdatedBy).HasMaxLength(SupportConversation.NameLength);
        });

        builder.Entity<StaffInvitation>(b =>
        {
            b.HasKey(i => i.Id);
            b.Property(i => i.TenantName).HasMaxLength(200);
            b.Property(i => i.Email).HasMaxLength(320);
            b.Property(i => i.Name).HasMaxLength(Membership.NameLength);
            b.Property(i => i.Role).HasConversion<string>().HasMaxLength(32);
            b.Property(i => i.InvitedByName).HasMaxLength(320);
            b.Property(i => i.TokenHash).HasMaxLength(64).IsUnicode(false);
            b.HasIndex(i => i.TokenHash).IsUnique();
            b.HasIndex(i => new { i.TenantId, i.Email });
        });
    }
}
