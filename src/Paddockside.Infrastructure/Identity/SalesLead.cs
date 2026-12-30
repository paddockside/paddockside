namespace Paddockside.Infrastructure.Identity;

/// <summary>How far a sales lead has got (David, 30 Dec 2026), in order; Lost can come after any of them.</summary>
public enum LeadStage
{
    /// <summary>Nobody has answered them yet.</summary>
    New,

    Contacted,

    /// <summary>A walkthrough is booked, or done and waiting on their answer.</summary>
    Walkthrough,

    /// <summary>They said yes: being set up.</summary>
    Onboarding,

    /// <summary>Up and running on their own.</summary>
    Live,

    Lost,
}

public enum LeadSource
{
    Website,
    Email,

    /// <summary>Signed up and paid on the website without asking first.</summary>
    SignUp,

    /// <summary>Added by an operator: a phone call, someone met at the sales.</summary>
    Added,
}

/// <summary>
/// Someone who might buy Paddockside, from their first enquiry to being up and running. Platform data, never any business's.
/// Each new enquiry owes the operator a text (and an email, when an address is set): what is owed is kept here, so a restart
/// or a provider that is down delays an alert and never loses it.
/// </summary>
public sealed class SalesLead
{
    public const int NameLength = 200, EmailLength = 320, PhoneLength = 40, HorsesLength = 40, MessageLength = 3000, NextStepLength = 200,
        LostReasonLength = 200, ProblemLength = 300, SidLength = 64;

    /// <summary>Tries at one alert before it is given up and shown as a problem.</summary>
    public const int MaxTries = 6;

    /// <summary>For EF Core materialisation.</summary>
    private SalesLead() => Name = null!;

    public SalesLead(LeadSource source, string name, string? business, string? email, string? phone, string? horses, string? message, DateTimeOffset at)
    {
        Source = source;
        Name = Cap(name, NameLength) ?? "Unknown";
        (Business, Email, Phone) = (Cap(business, NameLength), Cap(email, EmailLength), Cap(phone, PhoneLength));
        (Horses, Message) = (Cap(horses, HorsesLength), Cap(message, MessageLength));
        CreatedAt = LastEnquiryAt = StageSince = at;
    }

    public Guid Id { get; init; } = Guid.CreateVersion7();

    public LeadSource Source { get; private set; }

    public string Name { get; private set; }

    public string? Business { get; private set; }

    public string? Email { get; private set; }

    public string? Phone { get; private set; }

    /// <summary>How many horses, in the form's words ("10 to 30").</summary>
    public string? Horses { get; private set; }

    /// <summary>What they asked, first time.</summary>
    public string? Message { get; private set; }

    public LeadStage Stage { get; private set; }

    public DateTimeOffset StageSince { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>Their latest enquiry: later than <see cref="CreatedAt"/> when they asked again.</summary>
    public DateTimeOffset LastEnquiryAt { get; private set; }

    /// <summary>What happens next ("Walkthrough, 10 am"), and the day.</summary>
    public string? NextStep { get; private set; }

    public DateOnly? NextStepOn { get; private set; }

    public string? LostReason { get; private set; }

    /// <summary>Their business on Paddockside, once it is set up.</summary>
    public Guid? TenantId { get; private set; }

    public List<SalesNote> Notes { get; private set; } = [];

    public bool TextOwed { get; private set; }

    public int TextTries { get; private set; }

    public DateTimeOffset? TextNextTry { get; private set; }

    public DateTimeOffset? TextedAt { get; private set; }

    /// <summary>Twilio's id for the last text, to match its delivery report.</summary>
    public string? TextSid { get; private set; }

    public string? TextProblem { get; private set; }

    public bool EmailOwed { get; private set; }

    public int EmailTries { get; private set; }

    public DateTimeOffset? EmailNextTry { get; private set; }

    public DateTimeOffset? EmailedAt { get; private set; }

    public void Change(string name, string? business, string? email, string? phone, string? horses)
    {
        Name = Cap(name, NameLength) ?? Name;
        (Business, Email, Phone, Horses) = (Cap(business, NameLength), Cap(email, EmailLength), Cap(phone, PhoneLength), Cap(horses, HorsesLength));
    }

    public void Plan(string? nextStep, DateOnly? on) => (NextStep, NextStepOn) = (Cap(nextStep, NextStepLength), on);

    public SalesNote Note(string text, string by, DateTimeOffset at)
    {
        var note = new SalesNote(Id, text, by, at);
        Notes.Add(note);
        return note;
    }

    /// <summary>The same person asked again: fill in what we didn't have, and bring back a lead that was let go.</summary>
    public void AskedAgain(string? business, string? phone, string? horses, DateTimeOffset at)
    {
        Business ??= Cap(business, NameLength);
        Phone ??= Cap(phone, PhoneLength);
        Horses ??= Cap(horses, HorsesLength);
        LastEnquiryAt = at;
        if (Stage == LeadStage.Lost) Move(LeadStage.New, null, at);
    }

    public void Move(LeadStage stage, string? lostReason, DateTimeOffset at)
    {
        if (Stage != stage) StageSince = at;
        Stage = stage;
        LostReason = stage == LeadStage.Lost ? Cap(lostReason, LostReasonLength) : null;
    }

    public void SetUp(Guid tenantId, DateTimeOffset at)
    {
        TenantId = tenantId;
        if (Stage != LeadStage.Live) Move(LeadStage.Onboarding, null, at);
    }

    public void OweAlerts()
    {
        OweText();
        (EmailOwed, EmailTries, EmailNextTry) = (true, 0, null);
    }

    public void OweText() => (TextOwed, TextTries, TextNextTry, TextProblem) = (true, 0, null, null);

    /// <summary>Too old to be news, or nowhere to send it.</summary>
    public void DropText() => TextOwed = false;

    public void DropEmail() => EmailOwed = false;

    public void Texted(string sid, DateTimeOffset at) =>
        (TextOwed, TextedAt, TextSid, TextProblem) = (false, at, Cap(sid, SidLength), null);

    /// <summary>Twilio refused it, couldn't be reached, or took it and then couldn't deliver it: try again, further apart each time.</summary>
    public void TextFailed(string problem, DateTimeOffset at)
    {
        TextProblem = Cap(problem, ProblemLength);
        TextSid = null;
        TextTries++;
        TextOwed = TextTries < MaxTries;
        TextNextTry = at + Wait(TextTries);
    }

    public void Emailed(DateTimeOffset at) => (EmailOwed, EmailedAt) = (false, at);

    public void EmailFailed(DateTimeOffset at)
    {
        EmailTries++;
        EmailOwed = EmailTries < MaxTries;
        EmailNextTry = at + Wait(EmailTries);
    }

    private static TimeSpan Wait(int tries) => TimeSpan.FromMinutes(tries switch { 1 => 1, 2 => 5, 3 => 15, _ => 60 });

    private static string? Cap(string? value, int length) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim() is var v && v.Length > length ? v[..length] : v;
}

/// <summary>A line in a lead's history: what was said, or what changed.</summary>
public sealed class SalesNote
{
    public const int TextLength = 2000;

    /// <summary>For EF Core materialisation.</summary>
    private SalesNote() => (Text, By) = (null!, null!);

    public SalesNote(Guid leadId, string text, string by, DateTimeOffset at)
    {
        LeadId = leadId;
        Text = text.Length > TextLength ? text[..TextLength] : text;
        By = by.Length > SalesLead.EmailLength ? by[..SalesLead.EmailLength] : by;
        At = at;
    }

    public Guid Id { get; init; } = Guid.CreateVersion7();

    public Guid LeadId { get; private set; }

    public string Text { get; private set; }

    public string By { get; private set; }

    public DateTimeOffset At { get; private set; }
}
