using System.Text;

namespace Paddockside.Domain;

/// <summary>
/// A customer business. Every other aggregate carries its <see cref="Id"/> as <c>TenantId</c>
/// (tenant-model.md §4).
/// </summary>
public sealed class Tenant
{
    /// <summary>For EF Core materialisation.</summary>
    private Tenant() => (Name, Slug) = (null!, null!);

    public Tenant(string name, string? slug = null)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new DomainException("A tenant needs a name.");
        Name = name;
        Slug = NormaliseSlug(slug ?? name);
    }

    public Guid Id { get; } = Guid.CreateVersion7();

    public string Name { get; private set; }

    public const int NameLength = 200;

    /// <summary>
    /// A new business name, shown everywhere the old one was (David, 1 Dec 2026: Laurel Oak was set up as "(demo)"). The short
    /// name in reply addresses stays, so replies to emails already sent still arrive.
    /// </summary>
    public void Rename(string name)
    {
        var to = name?.Trim() ?? "";
        if (to.Length < 2) throw new DomainException("Type the business's name.");
        if (to.Length > NameLength) throw new DomainException($"Keep the name under {NameLength} characters.");
        if (to.Any(c => char.IsControl(c) || c is '<' or '>' or '"' or '@')) throw new DomainException("The name can't have <, >, @ or quotation marks in it.");
        Name = to;
    }

    /// <summary>
    /// The tenant's short name in addresses: replies come to <c>r-{token}@{Slug}.in.{product domain}</c>
    /// (messaging-channels.md §2.2). Lowercase letters and digits.
    /// </summary>
    public string Slug { get; private set; }

    /// <summary>
    /// The tenant's logo for emails and the app header (design-system.md §2.2). Optional. Ours start with "/", on the
    /// app's own address, and are public: mail programs fetch them with no one signed in.
    /// </summary>
    public string? LogoUrl { get; private set; }

    /// <summary>The size to show the logo at, in pixels; the stored picture has up to twice as many, for sharp screens.</summary>
    public int? LogoWidth { get; private set; }

    public int? LogoHeight { get; private set; }

    /// <summary>
    /// The logo as a square, for where a wide one won't fit: the top of a phone, the staff rail, beside an update (David,
    /// 26 Nov 2026). Optional; on the app's own address, like <see cref="LogoUrl"/>.
    /// </summary>
    public string? SquareLogoUrl { get; private set; }

    /// <summary>
    /// The colour of the band and buttons in the tenant's emails, as six hex digits after a #, or null for Paddockside's green (David, 25 Nov
    /// 2026). Emails only: the portal and console keep one look (P48).
    /// </summary>
    public string? BrandColour { get; private set; }

    /// <summary>Business details for every email footer: the Spam Act requires the sender be identified (§7).</summary>
    public string? FooterDetails { get; private set; }

    /// <summary>
    /// The business's own address its emails come from, "office@laureloak.com.au": the one its clients already know
    /// (David, 25 Nov 2026). Only used once turned on; until then they come from Paddockside's.
    /// </summary>
    public string? SenderAddress { get; private set; }

    /// <summary>The name shown with it; null for the business's name.</summary>
    public string? SenderName { get; private set; }

    /// <summary>Emails come from <see cref="SenderAddress"/>.</summary>
    public bool SendsAsSender { get; private set; }

    /// <summary>When the provider last accepted a test from this address; null until it has.</summary>
    public DateTimeOffset? SenderTestedAt { get; private set; }

    /// <summary>Why the provider refused the address, when that turned it off.</summary>
    public string? SenderProblem { get; private set; }

    public const int SenderNameLength = 100, SenderProblemLength = 500;

    /// <summary>
    /// The hours, Sydney time, the summary emails go at ("7,9,11"; <see cref="DigestSchedule"/>): null for the default,
    /// empty for none (David, 2 Dec 2026).
    /// </summary>
    public string? DigestHours { get; private set; }

    public IReadOnlyList<int> DigestTimes => DigestSchedule.Parse(DigestHours);

    public void SetDigestHours(IEnumerable<int> hours) => DigestHours = DigestSchedule.Format(hours);

    /// <summary>The business's plan (<see cref="Plans"/>), set by Paddockside in the operator console (David, 4 Dec 2026).</summary>
    public PlanSize Plan { get; private set; }

    public BillingCycle Billing { get; private set; }

    /// <summary>A quoted allowance instead of 5,000 per 15 horses, for a heavy sender; null for the usual.</summary>
    public int? CustomEmailAllowance { get; private set; }

    /// <summary>A quoted monthly price instead of the plan's, AUD plus GST; null for the usual.</summary>
    public decimal? CustomMonthlyPrice { get; private set; }

    /// <summary>Paddockside's own note on the deal ("Quoted 4 Dec: monthly reports to all clients").</summary>
    public string? PlanNote { get; private set; }

    public const int PlanNoteLength = 300;

    public void SetPlan(PlanSize plan, BillingCycle billing, int? customEmailAllowance, decimal? customMonthlyPrice, string? note)
    {
        if (!Enum.IsDefined(plan) || !Enum.IsDefined(billing)) throw new DomainException("Choose a plan.");
        if (customEmailAllowance is < 1 or > 10_000_000) throw new DomainException("Type an email allowance between 1 and 10,000,000, or leave it empty.");
        if (customMonthlyPrice is < 0 or > 100_000) throw new DomainException("Type a monthly price up to $100,000, or leave it empty.");
        var written = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (written?.Length > PlanNoteLength) throw new DomainException($"Keep the note under {PlanNoteLength} characters.");
        (Plan, Billing, CustomEmailAllowance, CustomMonthlyPrice, PlanNote) = (plan, billing, customEmailAllowance, customMonthlyPrice, written);
    }

    /// <summary>Signed up and billed through Stripe (4 Dec 2026): the Stripe customer, null for a business set up by Paddockside.</summary>
    public string? StripeCustomerId { get; private set; }

    public string? StripeSubscriptionId { get; private set; }

    /// <summary>The Stripe checkout it signed up through, so a repeated notice from Stripe never makes a second business.</summary>
    public string? StripeCheckoutId { get; private set; }

    public SubscriptionStatus Subscription { get; private set; }

    public DateTimeOffset? TrialEndsAt { get; private set; }

    /// <summary>The last month ("2026-12") whose extra emails and texts have been billed.</summary>
    public string? ExtrasBilledThrough { get; private set; }

    public void SignedUp(string checkoutId, string customerId, string? subscriptionId) =>
        (StripeCheckoutId, StripeCustomerId, StripeSubscriptionId) = (checkoutId, customerId, subscriptionId);

    public void SubscriptionChanged(string? subscriptionId, SubscriptionStatus status, DateTimeOffset? trialEndsAt, DateTimeOffset now)
    {
        StripeSubscriptionId = subscriptionId ?? StripeSubscriptionId;
        TrialEndsAt = trialEndsAt ?? TrialEndsAt;
        Standing(status, now);
    }

    /// <summary>
    /// When payment stopped: the first failed payment of a run, or the end of a cancelled plan. A plan Stripe cancels for not
    /// being paid keeps the day it first failed. Null while all is well.
    /// </summary>
    public DateTimeOffset? PaymentStoppedAt { get; private set; }

    private bool PaymentStopped => Subscription is SubscriptionStatus.PastDue or SubscriptionStatus.Cancelled;

    private void Standing(SubscriptionStatus status, DateTimeOffset now)
    {
        var wasStopped = PaymentStoppedAt is not null;
        Subscription = status;
        PaymentStoppedAt = PaymentStopped ? PaymentStoppedAt ?? now : null;
        if (wasStopped != PaymentStoppedAt is not null) TrialReminder = TrialReminder.None; // a new run of reminders
    }

    /// <summary>
    /// Every new business starts on a free trial with no card (David, 30 Dec 2026), and an operator can move its end. Once it's
    /// paying through Stripe, Stripe says when things end.
    /// </summary>
    public void SetTrial(DateTimeOffset endsAt)
    {
        if (HasLiveSubscription) throw new DomainException("They've already added their card, so there's no trial to change.");
        (Subscription, TrialEndsAt, TrialReminder) = (SubscriptionStatus.Trialing, endsAt, TrialReminder.None);
        (StripeSubscriptionId, PaymentStoppedAt) = (null, null); // a cancelled one is over
    }

    /// <summary>No trial and nothing through Stripe: Paddockside invoices them, as for a business on a quote.</summary>
    public void BillDirectly()
    {
        if (HasLiveSubscription) throw new DomainException("They're paying by card. Cancel that in Stripe first.");
        (Subscription, TrialEndsAt, TrialReminder) = (SubscriptionStatus.None, null, TrialReminder.None);
        (StripeSubscriptionId, PaymentStoppedAt) = (null, null);
    }

    /// <summary>A Stripe subscription is running, paid or in what's left of the trial: a card has been added.</summary>
    public bool HasLiveSubscription => StripeSubscriptionId is not null
        && Subscription is SubscriptionStatus.Trialing or SubscriptionStatus.Active or SubscriptionStatus.PastDue;

    /// <summary>On the free trial, or past it, with no card yet.</summary>
    public bool TrialWithoutCard => Subscription == SubscriptionStatus.Trialing && StripeSubscriptionId is null && TrialEndsAt is not null;

    /// <summary>
    /// When its staff can look but not send or change anything: a week after a trial ends with no card, or two weeks after a
    /// payment fails or a cancelled plan runs out (David, 30 Dec 2026). Null while that isn't coming. Nothing is deleted.
    /// </summary>
    public DateTimeOffset? ViewOnlyFrom => TrialWithoutCard ? TrialEndsAt!.Value.AddDays(Plans.GraceDays)
        : PaymentStopped && PaymentStoppedAt is { } stopped ? stopped.AddDays(Plans.UnpaidGraceDays) : null;

    public bool IsViewOnly(DateTimeOffset now) => ViewOnlyFrom is { } from && now >= from;

    /// <summary>The last reminder sent about the trial ending, or payment having stopped.</summary>
    public TrialReminder TrialReminder { get; private set; }

    public void Reminded(TrialReminder reminder) => TrialReminder = reminder;

    /// <summary>The link emailed for adding a card without signing in. Every email uses the same one until a card is added; all it can do is pay for the business.</summary>
    public string? CardLinkToken { get; private set; }

    public DateTimeOffset? CardAskedAt { get; private set; }

    /// <summary>Where it was emailed.</summary>
    public string? CardAskedTo { get; private set; }

    public void AskForCard(string linkToken, string? to, DateTimeOffset? at) => (CardLinkToken, CardAskedTo, CardAskedAt) = (linkToken, to, at);

    /// <summary>
    /// A card was added at Stripe's checkout. The link stops working. With no trial before it, paying (and so charging for
    /// extra emails and texts) starts now.
    /// </summary>
    public void CardAdded(string checkoutId, string customerId, string subscriptionId, SubscriptionStatus status, DateTimeOffset? trialEndsAt, DateTimeOffset now)
    {
        SignedUp(checkoutId, customerId, subscriptionId);
        (TrialEndsAt, CardLinkToken) = (trialEndsAt ?? TrialEndsAt ?? now, null);
        Standing(status, now);
    }

    /// <summary>How long a closed business can still be brought back before everything it has is erased (David, 31 Dec 2026).</summary>
    public const int EraseWaitDays = 14;

    /// <summary>When Paddockside closed the business because it's leaving; null while it's open. Nobody can sign in to a closed one.</summary>
    public DateTimeOffset? ClosedAt { get; private set; }

    /// <summary>The operator who closed it.</summary>
    public string? ClosedBy { get; private set; }

    /// <summary>From then on it can't be brought back, and everything it has is erased for good.</summary>
    public DateTimeOffset? EraseAfter { get; private set; }

    public bool IsClosed => ClosedAt is not null;

    public bool IsBeingErased(DateTimeOffset now) => EraseAfter is { } after && now >= after;

    public void Close(string by, DateTimeOffset at)
    {
        if (HasLiveSubscription) throw new DomainException("They're paying by card. Cancel their subscription in Stripe first.");
        if (IsClosed) throw new DomainException($"{Name} is already closed.");
        (ClosedAt, ClosedBy, EraseAfter) = (at, by, at.AddDays(EraseWaitDays));
    }

    /// <summary>Brings a closed business back as it was. Not once the wait is over: erasing may have started.</summary>
    public void Reopen(DateTimeOffset now)
    {
        if (!IsClosed) throw new DomainException($"{Name} isn't closed.");
        if (IsBeingErased(now)) throw new DomainException($"The {EraseWaitDays} days are over, so {Name} can't be brought back.");
        (ClosedAt, ClosedBy, EraseAfter) = (null, null, null);
    }

    public void ExtrasBilled(string month) => ExtrasBilledThrough = month;

    /// <summary>The version of Paddockside's terms the business accepted, by its admin (4 Dec 2026); null until then.</summary>
    public string? TermsVersion { get; private set; }

    public DateTimeOffset? TermsAcceptedAt { get; private set; }

    /// <summary>Who accepted them for the business: the admin's email.</summary>
    public string? TermsAcceptedBy { get; private set; }

    public void AcceptTerms(string version, string by, DateTimeOffset at) => (TermsVersion, TermsAcceptedAt, TermsAcceptedBy) = (version, at, by);

    /// <summary>The emails a month included, for this many counted horses.</summary>
    public int EmailAllowance(int countedHorses) => CustomEmailAllowance ?? Plans.Allowance(countedHorses);

    /// <summary>The monthly price, AUD plus GST: quoted, or the plan's (a yearly plan's price spread over twelve months).</summary>
    public decimal MonthlyPrice => CustomMonthlyPrice ?? (Billing == BillingCycle.Yearly ? Math.Round(Plans.Of(Plan).Yearly / 12m, 2) : Plans.Of(Plan).Monthly);

    /// <summary>A different address starts again: off, and to be tested. The name can change at any time.</summary>
    public void SetSender(string? address, string? name)
    {
        var shown = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        if (shown?.Length > SenderNameLength) throw new DomainException($"Keep the name under {SenderNameLength} characters.");
        if (shown is not null && shown.Any(c => char.IsControl(c) || c is '<' or '>' or '"' or '@')) throw new DomainException("The name can't have <, >, @ or quotation marks in it.");
        SenderName = shown;
        var to = string.IsNullOrWhiteSpace(address) ? null : address.Trim().ToLowerInvariant();
        if (to == SenderAddress) return;
        (SenderAddress, SendsAsSender, SenderTestedAt, SenderProblem) = (to, false, null, null);
    }

    public void SenderTested(DateTimeOffset at) => (SenderTestedAt, SenderProblem) = (at, null);

    public void TurnSenderOn()
    {
        if (SenderAddress is null) throw new DomainException("Set the address first.");
        if (SenderTestedAt is null) throw new DomainException("Send a test from the address first.");
        SendsAsSender = true;
    }

    public void TurnSenderOff() => SendsAsSender = false;

    /// <summary>The provider refused it: off, to be tested again, and why.</summary>
    public void RefuseSender(string problem) =>
        (SendsAsSender, SenderTestedAt, SenderProblem) = (false, null, problem.Length > SenderProblemLength ? problem[..SenderProblemLength] : problem);

    /// <summary>
    /// Tenant setting "returning horse" (tenant-model.md §3). When false — the default, D10 — owners in a
    /// new management period do not see items from earlier periods.
    /// </summary>
    public bool PriorManagementPeriodsVisible { get; set; }

    /// <summary>
    /// Tenant setting "invite owners on first interest" (identity-access.md §6, default on): a party gaining their
    /// first managed interest is sent an invitation to the portal.
    /// </summary>
    public bool InviteOwnersOnFirstInterest { get; set; } = true;

    /// <summary>
    /// The client that holds the business's house share in horses (ownership-model.md: "Laurel Oak as an ordinary party
    /// holding an interest"; for Laurel Oak, racing@, David 21 Dec 2026). Counted in the ownership arithmetic, listed first
    /// among owners, and given each new horse's house share. It gets a copy of everything the owners get, but is never
    /// invited to the portal or asked about tickets: it is the business itself.
    /// </summary>
    public Guid? HousePartyId { get; private set; }

    public void SetHouseParty(Party party)
    {
        if (party.TenantId != Id) throw new DomainException("The house share belongs to this business.");
        HousePartyId = party.Id;
    }

    public void SetBranding(string slug, string? logoUrl, string? footerDetails)
    {
        Slug = NormaliseSlug(slug);
        LogoUrl = string.IsNullOrWhiteSpace(logoUrl) ? null : logoUrl.Trim();
        FooterDetails = string.IsNullOrWhiteSpace(footerDetails) ? null : footerDetails.Trim();
    }

    /// <summary>A logo uploaded on the Account page, and the size to show it at.</summary>
    public void SetLogo(string url, int width, int height)
    {
        if (string.IsNullOrWhiteSpace(url) || width < 1 || height < 1) throw new DomainException("A logo needs a picture.");
        (LogoUrl, LogoWidth, LogoHeight) = (url, width, height);
    }

    public void SetSquareLogo(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) throw new DomainException("A logo needs a picture.");
        SquareLogoUrl = url;
    }

    public void RemoveSquareLogo() => SquareLogoUrl = null;

    public void RemoveLogo() => (LogoUrl, LogoWidth, LogoHeight) = (null, null, null);

    public const int FooterLength = 500;

    /// <summary>The details at the foot of every email, and the emails' colour (empty for Paddockside's green).</summary>
    public void SetEmailLook(string? colour, string? footerDetails)
    {
        var footer = string.IsNullOrWhiteSpace(footerDetails) ? null : footerDetails.Trim();
        if (footer?.Length > FooterLength) throw new DomainException($"Keep the business details under {FooterLength} characters.");
        var hex = string.IsNullOrWhiteSpace(colour) ? null : colour.Trim().ToLowerInvariant();
        if (hex is not null && (hex.Length != 7 || hex[0] != '#' || !hex.Skip(1).All(char.IsAsciiHexDigitLower)))
            throw new DomainException("Choose the colour from the picker, or type a # and six letters or digits.");
        (BrandColour, FooterDetails) = (hex, footer);
    }

    /// <summary>Short names kept for Paddockside's own addresses (support inbox, David, 8 Dec 2026), so no business's reply
    /// addresses or sign-in name can collide with them.</summary>
    public static readonly IReadOnlySet<string> ReservedSlugs = new HashSet<string>(StringComparer.Ordinal)
        { "support", "ops", "admin", "www", "app", "mail", "in", "help", "billing", "paddockside" };

    public static bool IsReservedSlug(string slug) => ReservedSlugs.Contains(slug.ToLowerInvariant());

    private static string NormaliseSlug(string value)
    {
        var slug = new StringBuilder();
        foreach (var c in value.ToLowerInvariant())
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') slug.Append(c);
        if (slug.Length == 0) throw new DomainException("A tenant's short name needs at least one letter or digit.");
        var result = slug.Length > 30 ? slug.ToString(0, 30) : slug.ToString();
        if (IsReservedSlug(result)) throw new DomainException($"'{result}' is kept for Paddockside's own addresses. Choose another short name.");
        return result;
    }
}
