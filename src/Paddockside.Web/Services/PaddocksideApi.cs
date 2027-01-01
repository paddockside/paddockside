using System.Net;
using System.Net.Http.Json;

namespace Paddockside.Web.Services;

// Shapes of the Api's JSON. Kept here rather than shared, so the browser app never references server code.
public sealed record NextStep(string Next);

public sealed record EnrolmentDetails(string SharedKey, string AuthenticatorUri, string QrCodePng);

public sealed record RecoveryCodes(IReadOnlyList<string> Codes);

public sealed record SessionInfo(string Email, string TenantName, string Role, bool IsOperator = false, string? SupportUntil = null, string? SquareLogoUrl = null);

/// <param name="Status">Where it's up to now; null until staff first set it.</param>
/// <param name="Stale">Unchanged for four weeks: worth checking.</param>
/// <param name="NextEvent">"Randwick, Race 6 · Saturday 21 November · next: Accepted".</param>
/// <summary>A client message waiting for a reply, on Home: <see cref="Mine"/> when it answers something this person sent.</summary>
/// <param name="Key">Which message, to set it aside or put it back.</param>
/// <param name="SetAside">Who said it needs no reply; null while it waits.</param>
public sealed record HomeWaiting(string Title, string Summary, string When, string Path, bool Fresh, bool Mine, string Key, string? SetAside = null);

public sealed record WaitingPage(List<HomeWaiting> Waiting, List<HomeWaiting> Older, bool CanSetAside);

/// <summary>Something sent or received in the last week.</summary>
public sealed record HomeLately(string Title, string Detail, string? Note, string Path);

/// <param name="In">They wrote to us; otherwise we sent it.</param>
public sealed record SearchActivity(bool In, string Title, string Detail, string When, string Path, bool Waiting = false);

public sealed record SearchClient(Guid Id, string Name, string Detail, List<SearchActivity> Latest);

public sealed record SearchHit(string Kind, Guid Id, string Title, string Detail, string Path);

public sealed record SearchResults(string Query, List<SearchClient> Clients, List<SearchHit> Others, List<SearchActivity>? Messages = null);

public sealed record HomeSocial(Guid Id, string Title, string When, string Count);

public sealed record HomeTop(List<HomeWaiting> Mine, int Others, List<HomeWaiting> Older, int OthersOlder, List<HomeLately> Lately, List<HomeSocial> ThisWeek,
    string? FirstName, bool ShowGuide, bool CanSetAside);

public sealed record HorseSummary(Guid Id, string Name, bool Managed, DateTimeOffset? ManagedSince, int CurrentOwners,
    HorseStatusView? Status = null, bool Stale = false, Guid? NextEventId = null, string? NextEvent = null, WaitingSummary? Waiting = null);

/// <param name="Code">The value to send back ("Spelling"); <c>Label</c> is how it reads ("Injured / rehab").</param>
/// <param name="Line">What owners read: "Spelling at Riverbank Farm. Usual 6-week spell; back in work late December."</param>
public sealed record HorseStatusView(string Code, string Label, string? Location, string? Next, string? ExpectedBack, string? ExpectedOn, string Line, string Set,
    string SetBy);

/// <param name="Date">yyyy-MM-dd, Sydney time.</param>
/// <param name="Kind">RaceStart, BarrierTrial, Veterinary, General, DueBack (social events later).</param>
/// <param name="Short">For a day square: "Faultless Miss · Randwick, Race 6".</param>
public sealed record CalendarEntry(string Date, string? Time, string Kind, string KindLabel, Guid? HorseId, string? Horse, string Title, string Short,
    string? Detail, string Href, bool Draft = false, bool Done = false);

public sealed record SocialKindOption(string Code, string Label);

/// <param name="Coming">Places taken by people coming.</param>
public sealed record SocialSummary(Guid Id, string Title, string Kind, string KindLabel, string When, string Date, string? Venue, int? Places, int Coming,
    int Invited, int Waiting, string Status, bool Past, int Unsent = 0, WaitingSummary? Replies = null, bool Archived = false, string? ArchivedNote = null);

/// <param name="Status">Invited, Coming, Maybe, NotComing or Waiting.</param>
public sealed record SocialAttendeeLine(Guid PartyId, string Name, string? Email, string Status, string StatusLabel, int Places, string? Note, string? AnsweredBy,
    string Updated, bool Unsent = false, string? CantEmail = null, string? Delivery = null);

/// <param name="ToGuests">A message to people already invited (Who: "Coming · Maybe"), not an invitation.</param>
public sealed record SocialInvitationLine(Guid MailoutId, string Subject, string Sent, int Recipients, bool ToGuests = false, string? Who = null);

public sealed record SocialDetail(SocialSummary Event, string? Time, string? EndDate, string? Notes, List<SocialAttendeeLine> Attendees,
    List<SocialInvitationLine> Invitations, int Maybe, int NotComing, List<MailoutConversation>? Conversations = null, int InvitationsSent = 0, int InvitationsOpened = 0);

public sealed record SocialRequest(string Title, string Kind, string Date, string? Time, string? EndDate, string? Venue, int? Places, string? Notes);

public sealed record SocialCreated(Guid Id);

public sealed record SocialAdded(int Count, int Already, int TakenOff = 0);

public sealed record SocialGuest(Guid PartyId, string Name, string Email);

public sealed record SocialLeftOut(string Name, string Why);

public sealed record SocialInvitationDraft(string Subject, string Body, string Signature, List<SocialGuest> Going, List<SocialLeftOut> LeftOut, string? Problem,
    string? BodyHtml = null);

public sealed record SocialInvitationSample(string Html);

public sealed record HorseStatusPage(HorseStatusView? Current, List<HorseStatusView> History);

public sealed record HorseStatusOption(string Code, string Label);

public sealed record HorseStatusRequest(string Status, string? Location, string? Next, string? ExpectedBack, string? ExpectedOn, bool TellOwners);

public sealed record HorseStatusSet(int Told);

public sealed record HorseDetail(Guid Id, string Name, string? SexAge, string? Pedigree, bool Managed, string? ManagedSince, int CurrentOwners, string? NextKeyDate, string? InboxAddress);

public sealed record StepView(string Label, string State, string? Detail, bool ClientVisible);

public sealed record EventSummary(Guid Id, string Type, string Title, string KeyDate, string Status, List<StepView> Steps, string LastActivity, int Unread = 0,
    bool Standing = false, bool Over = false, bool Dated = false)
{
    /// <summary>Open, or a draft: not yet put away.</summary>
    public bool Current => Status is "Open" or "Draft";
}

/// <summary>
/// A horse's events in the order staff want them (David, 2 Jan 2027), the same on its page and in the rail: coming up, soonest
/// first, then any with no day; General updates; just finished, latest first; then the past ones.
/// </summary>
public sealed record HorseEvents(List<EventSummary> Coming, List<EventSummary> General, List<EventSummary> Finished, List<EventSummary> Past)
{
    public static HorseEvents From(IEnumerable<EventSummary> newestFirst)
    {
        var all = newestFirst.ToList();
        var ahead = all.Where(e => e.Current && !e.Standing && !e.Over).ToList();
        return new([.. ahead.Where(e => e.Dated).Reverse(), .. ahead.Where(e => !e.Dated)],
            all.Where(e => e.Current && e.Standing).ToList(), all.Where(e => e.Current && !e.Standing && e.Over).ToList(), all.Where(e => !e.Current).ToList());
    }

    public List<EventSummary> Open => [.. Coming, .. General, .. Finished];
}

public sealed record FieldView(string Label, string Value, string? Was);

public sealed record ReplyView(string Author, string Channel, string At, string Body, string? Answer = null);

public sealed record RecipientView(string Name, string Channel, string Status, string? Note);

public sealed record ItemView(
    Guid Id,
    string Kind,
    string Scope,
    string At,
    string? Title,
    string Body,
    string? Author,
    string? Step,
    string? Source,
    List<FieldView> Fields,
    string? Correction,
    string? Audience,
    List<ReplyView> Replies,
    List<RecipientView> Recipients,
    PromptView? Prompt = null,
    bool CanReplyToSender = false,
    string? Channel = null,
    List<MediaView>? Media = null,
    string? Shared = null,
    string? FromRole = null,
    bool CanTagSender = false,
    string? SendOnStep = null,
    bool AwaitingReply = false,
    string? BodyHtml = null);

/// <summary>Client messages nobody has answered: "2 waiting for a reply · Sam Example, today, 3:15 pm · Randwick".</summary>
/// <param name="Fresh">The newest came in within 72 hours: it stands out; after that it's greyed.</param>
public sealed record WaitingSummary(int Count, string Line, bool Fresh, DateTimeOffset LatestAt, Guid? EventId);

/// <summary>A photo, video or voice note; its file is at api/media/{Id}.</summary>
public sealed record MediaView(Guid Id, string Kind, string ContentType, string FileName, long Length);

public sealed record MediaUploaded(Guid Id, int Files, int Recipients);

public sealed record PromptView(string Kind, string Question, List<string> Answers, string Summary, List<TallyCount> Counts, List<PromptOwnerView> Owners);

public sealed record TallyCount(string Answer, int Count);

public sealed record PromptOwnerView(Guid PartyId, string Name, string? Answer, string? How, string? At);

/// <param name="Kind">Count, YesNo or Choice.</param>
public sealed record PromptRequest(string Kind, string Question, List<string>? Options, int? Max);

public sealed record OwnerOption(Guid Id, string Name);

public sealed record EventPage(EventSummary Event, Guid HorseId, string HorseName, List<ItemView> Items, List<string> StepOptions, List<OwnerOption> Owners,
    Dictionary<string, PromptRequest> StepPrompts, string? Tickets = null, RaceDayView? RaceDay = null, List<FactTemplate>? FactTemplates = null,
    List<string>? FactSources = null, string? Closed = null);

/// <summary>A kind of fact staff can record on an event: its step, usual title and usual fields.</summary>
public sealed record FactTemplate(string? Step, string Label, string Title, List<string> Fields);

public sealed record FactFieldInput(string Label, string Value);

public sealed record FactRecorded(Guid Id, int Recipients);

/// <summary>A race's details for owners on the day: gate, dining, a note.</summary>
public sealed record RaceDayView(string? Gate, string? Dining, string? Note);

public sealed record TicketLine(Guid PartyId, string Name, bool IsHouse, int? Asked, int Given, int? Confirmed);

public sealed record TicketsView(Guid EventId, string EventTitle, Guid HorseId, string HorseName, int? Available, List<TicketLine> Lines,
    int AskedTotal, int GivenTotal, string Summary, string? Question, Guid? QuestionItemId, int ToTell, string? LastConfirmed);

public sealed record TicketsConfirmed(int Told);

public sealed record EventTypeOption(string Code, string Name, string KeyDateLabel, string TitleExample);

public sealed record CreatedEvent(Guid Id);

public sealed record RecipientsRequest(string Scope, string? Step, string Channel, IReadOnlyList<Guid> NamedParties, bool Photos);

/// <param name="How">"Email", "Email and text", "On their page only".</param>
public sealed record RecipientGoing(Guid PartyId, string Name, string How);

public sealed record RecipientLeftOut(Guid PartyId, string Name, string Why);

/// <param name="Category">The kind of update it counts as: "Nominations and entries".</param>
/// <param name="ToConfirm">Owners on "share to confirm", sent nothing until their share is set.</param>
public sealed record RecipientsView(string Category, List<RecipientGoing> Going, List<RecipientLeftOut> LeftOut, int ToConfirm);

public sealed record ComposeRequest(string Audience, string Scope, string? Step, string Channel, IReadOnlyList<Guid> NamedParties, string Body, PromptRequest? Prompt = null,
    string? BodyHtml = null);

public sealed record Posted(Guid Id, int Recipients);

public sealed record AttachmentView(string Name, string? Dropped);

/// <param name="Invited">"Not signed in yet" until they first sign in to the portal.</param>
public sealed record OwnerLine(Guid InterestId, Guid PartyId, string Name, string? Email, string? Mobile, string Percent, string Since, bool IsHouse, string? Invited,
    bool ToConfirm = false);

public sealed record OwnersView(List<OwnerLine> Owners, string Allocated, decimal Unallocated, string? Warning = null, bool Over = false, Guid? HouseId = null, bool InvitesHeld = false);

public sealed record HouseView(Guid ClientId, string Name, string? Email, int Horses);

public sealed record OwnerSettings(bool Held, int Waiting, int WithoutEmail, HouseView? House, bool CanChange);

public sealed record CreatedHorse(Guid Id);

/// <param name="Invited">This is their first share, so their portal invitation is on its way.</param>
public sealed record AddedOwner(Guid Id, string Name, bool Invited);

public sealed record ShareRecipient(Guid ClientId, decimal Percent);

public sealed record ClientRow(Guid Id, string Name, string? Email, string? Mobile, string Status, string? Horses, bool SignedIn, bool EmailBounced, List<string> Lists,
    string? Notes = null);

/// <param name="Total">How many match in all; <paramref name="Rows"/> is one page of them.</param>
public sealed record ClientPage(List<ClientRow> Rows, int Total);

public sealed record ClientHorse(Guid HorseId, string Name, string Share, string When);

public sealed record ListRef(Guid Id, string Name);

public sealed record ClientDetail(Guid Id, string Name, string? Email, string? Mobile, string? HowWeKnowThem, string Status, string? Added, bool SignedIn,
    bool EmailBounced, string? Invitation, bool CanResend, List<ClientHorse> CurrentHorses, List<ClientHorse> PastHorses, List<ListRef> Lists, string? Unsubscribed = null,
    ClientDetails? Details = null, string? SecondEmail = null, bool SecondEmailBounced = false, List<ArchivedList>? Archived = null);

/// <summary>A list they came off because they unsubscribed or lost their email address.</summary>
public sealed record ArchivedList(Guid Id, string Name, string Why, string When);

/// <summary>Everything else about a client: never sent to, staff only.</summary>
public sealed record ClientDetails(string? Title, string? Company, string? Address, string? Notes, string? OtherPhones, string? Website, string? Social, string? SourceGroups = null);

/// <param name="Kind">"Horse" (one of yours), "List", or "HorseName" (probably a horse not set up here).</param>
public sealed record ImportGroup(string Name, int Contacts, string Kind, Guid? HorseId, string? Horse);

public sealed record ImportCouple(int Row, string Name);

public sealed record ImportPreview(int Contacts, int New, int Existing, int WithoutEmail, int Unsubscribed, List<ImportGroup> Groups, List<ImportCouple> Couples);

public sealed record ImportResult(int Added, int Updated, int Unsubscribed, int ListsMade, int OnLists, int LinkedToHorses, List<ImportCouple> Couples);

public sealed record MailoutReason(string Why, int Count);

public sealed record MailoutPreview(int Chosen, int Sending, List<MailoutReason> LeftOut);

public sealed record MailoutSummary(Guid Id, string Subject, string Audience, string Sent, string SentBy, int Recipients, int Delivered, int Opened, int Replies, string? Horse, int Waiting = 0);

/// <param name="Code">Queued, Sent, Delivered, Opened, Bounced or Skipped, for filtering.</param>
public sealed record MailoutRecipientLine(Guid PartyId, string Name, string? Address, string Status, string? Note, string At, string Code = "", string? Unsubscribed = null);

/// <summary>How a mailout did (3 Dec 2026): <see cref="Opens"/> are counts in each 4 hours of its first 2 days.</summary>
public sealed record MailoutStats(int Sent, int Sending, int Delivered, int Opened, int Replied, int Bounced, int LeftOut, int NotOpened, List<int> Opens);

/// <param name="Out">Staff's answer; otherwise what they wrote.</param>
public sealed record MailoutMessage(Guid Id, bool Out, string Who, string At, string Body, string? Delivery = null, string? Note = null, List<string>? Files = null,
    string? BodyHtml = null);

/// <summary>What one person wrote back to a mailout or invitation, and staff's answers.</summary>
public sealed record MailoutConversation(Guid RecipientId, Guid PartyId, string Name, string Address, bool Waiting, List<MailoutMessage> Messages);

public sealed record ConversationAnswered(string To);

/// <summary>The address a business's emails come from (operators).</summary>
public sealed record SenderView(string? Address, string? Name, string TenantName, bool On, string? Tested, string? Problem, string Otherwise);

public sealed record MailoutDetail(Guid Id, string Subject, string Body, string Audience, string Sent, string SentBy, Guid? HorseId, string? Horse, string Summary,
    List<MailoutRecipientLine> Recipients, List<MailoutConversation> Conversations, string? Signature = null, List<MailoutAttachmentView>? Attachments = null,
    Guid? SocialEventId = null, string? SocialEvent = null, MailoutStats? Stats = null, string? BodyHtml = null);

/// <param name="Size">"340 KB".</param>
public sealed record MailoutAttachmentView(Guid Id, string FileName, string Size, long Bytes);

public sealed record SignatureView(string Text);

/// <summary>How a business's emails look; a null colour is Paddockside's green.</summary>
public sealed record BrandView(string Name, string? LogoUrl, int? LogoWidth, int? LogoHeight, string? Colour, string? Footer, string StandardColour,
    string? SquareLogoUrl = null);

public sealed record LogoSaved(BrandView Brand, string? Warning);

public sealed record AccountView(string? YourName, string Email, bool CanChangeBrand, BrandView Brand);

public sealed record EmailSampleView(string Subject, string Html);

public sealed record EmailSampleOption(string Key, string Label, string Group);

public sealed record EmailPreviewSent(int Sent, List<string> Problems);

public sealed record MailoutCreated(Guid Id, int Sending);

/// <param name="LastChange">What Undo would put back: "Added 23 from Prospects, today, 3:15 pm".</param>
public sealed record ClientListView(Guid Id, string Name, int Count, string? LastChange = null, int Unsubscribed = 0, string? Created = null, int NoEmail = 0);

public sealed record ListUnsubscribedLine(Guid PartyId, string Name, string When, Guid? MailoutId, string? From, bool OnList, bool BackOn, string Why = "Unsubscribed");

public sealed record ListMergePreview(int Adds, int Already);

public sealed record DeletedClientList(Guid VersionId, string Name, int Count, string Deleted);

public sealed record ListUndone(string Change, int Count);

/// <param name="WasKnown">Already known (a horse's contact, or someone staff replied to); now a client.</param>
public sealed record ClientCreated(Guid Id, string Name = "", bool WasKnown = false);

public sealed record ListChange(int Count);

/// <param name="Day">For the week ahead, the day it's on ("Saturday 14 November").</param>
public sealed record TodayRunner(Guid EventId, Guid HorseId, string Horse, string Type, string Title, string? Time, string? Stage, List<StepView> Steps, List<string> Attention,
    string? Day = null);

public sealed record TodayUndelivered(Guid ItemId, Guid? EventId, Guid HorseId, string Horse, string? Event, string Title, string Sent, string Detail);

public sealed record TodayQueue(int Waiting, string? Oldest);

public sealed record TodayQuiet(Guid Id, string Horse, string Type, string Title, string Detail);

/// <param name="State">"ok", "warn" or "off".</param>
public sealed record TodayHealth(string Label, string State, string Detail);

public sealed record TodayOverAllocated(Guid HorseId, string Horse, string Allocated);

/// <param name="Social">Answered on a social event's page; otherwise on a mailout's.</param>
public sealed record TodayToAnswer(Guid Id, bool Social, string Title, string Detail);

public sealed record TodayPage(string Date, List<TodayRunner> Today, List<TodayRunner> Tomorrow, List<TodayUndelivered> Undelivered, TodayQueue Queue,
    List<TodayQuiet> Dormant, List<TodayQuiet> Drafts, List<TodayHealth> Health, List<TodayOverAllocated>? OverAllocated = null, List<TodayRunner>? ComingUp = null,
    List<TodayQuiet>? ClosedReplies = null, List<TodayToAnswer>? ToAnswer = null);

public sealed record InboundView(
    Guid Id,
    string State,
    string Received,
    string From,
    string To,
    string? Subject,
    string? Body,
    string? Reason,
    int? Tier,
    Guid? HorseId,
    string? Horse,
    Guid? EventId,
    string? Event,
    List<AttachmentView> Attachments,
    string? Waiting = null,
    List<CandidateView>? Candidates = null,
    string Channel = "Email");

public sealed record HorseItem(Guid Id, string Kind, string At, string? Title, string Body, string? Author, string? Channel, bool CanReplyToSender = false,
    List<HorseReply>? Replies = null, List<MediaView>? Media = null, string? FromRole = null, bool CanTagSender = false);

/// <param name="Role">"Trainer", "Vet", "Racing authority", "Race club".</param>
/// <param name="IsClient">Also a client, so they can be given a share.</param>
public sealed record HorseContactView(Guid Id, Guid PartyId, string Name, string? Email, string Role, string Since, bool IsClient = false);

public sealed record HorseReply(string Author, string At, string Body);

public sealed record RepliedToSender(Guid Id, string To);

public sealed record CandidateView(Guid HorseId, string Horse, Guid? EventId, string? Event, int Score, List<string> Reasons);

public sealed record PlaceOption(Guid HorseId, string Horse, List<EventOption> Events);

public sealed record EventOption(Guid Id, string Title, string KeyDate);

public sealed record StaffTenantOption(Guid Id, string Name, string Role, bool Current);

// ---- Reports ---------------------------------------------------------------------------------------------------

public sealed record ReportItem(Guid Id, string Title, string Sent, string Summary);

/// <param name="State">Opened, Replied, Delivered, Sent, Waiting, Bounced, NotSent, PortalOnly, or None (not an owner then).</param>
public sealed record ReportCell(string State, string? Detail);

public sealed record ReportOwner(Guid PartyId, string Name, string? Email, string? Mobile, bool CurrentOwner, List<ReportCell> Cells);

public sealed record DeliveryReport(Guid EventId, Guid HorseId, string Horse, string Event, List<ReportItem> Items, List<ReportOwner> Owners);

public sealed record UnreachedOwner(Guid PartyId, string Name, string? Email, string? Mobile, string Horses, int Missed, string LastSent, string Why);

public sealed record UnreachedReport(int Last, int Days, int Checked, List<UnreachedOwner> Owners);

// ---- Support sessions and the audit log ------------------------------------------------------------------------

public sealed record SupportView(Guid Id, Guid TenantId, string Tenant, string Operator, string Reason, string Status,
    string Requested, string? Decided, string? DecidedBy, string? Until, string? EndedBy, bool Emergency = false);

public sealed record AuditView(Guid Id, string At, string Who, string ActorKind, string Action, string Summary, string? From, string? Device, string? Before, string? After);

public sealed record AuditPage(List<AuditView> Entries, string? Older);

// ---- Operator console ----------------------------------------------------------------------------------------

public sealed record OperatorMe(string Email);

public sealed record TenantRenamed(string Name);

/// <summary>A business Paddockside has closed: until <paramref name="EraseAfter"/> is over it can be brought back.</summary>
public sealed record ClosedBusiness(Guid Id, string Name, string ClosedOn, string ClosedBy, string EraseAfter, bool CanUndo);

public sealed record ErasedBusiness(string Name, string ClosedOn, string ClosedBy, string? ErasedOn);

public sealed record LeavingPage(List<ClosedBusiness> Closed, List<ErasedBusiness> Erased);

public sealed record TenantRow(
    Guid Id, string Name, string Slug, string Created, int Horses, int Staff, int OwnersSignedIn, int InvitationsWaiting,
    int EmailsSent, int EmailsDelivered, int EmailsBounced, int EmailsWaiting, int InboundPending, int InboundHeld,
    PlanView Plan, int CountedHorses, int EmailsThisMonth, int Allowance, int TextsThisMonth, string Subscription = "None", string? TrialEnds = null,
    bool HasCard = false, bool ViewOnly = false, string? ViewOnlyFrom = null, string? CardAsked = null);

/// <summary>What to suggest when moving a business to paying: who to email, and the plan that holds its horses.</summary>
public sealed record CardOptions(string? Email, string FitsPlan, int Horses, string Plan, string Billing, string? TrialEnds, string? Asked);

public sealed record CardAsked(bool Sent, string? Problem, string? Link);

public sealed record StripeSetUp(List<string> Done);

/// <summary>A business's plan, as Paddockside set it (David, 4 Dec 2026).</summary>
public sealed record PlanView(string Plan, string PlanName, string Billing, int? CustomEmailAllowance, decimal? CustomMonthlyPrice, decimal MonthlyPrice, string? Note);

public sealed record UsageLine(string Kind, string Label, int Count);

/// <summary>An operator warning about one business (David, 4 Dec 2026).</summary>
public sealed record AlertRow(Guid Id, Guid TenantId, string Business, string Kind, string Title, string Detail, string Raised, string Seen,
    bool NeedsAttention, string? Cleared, string? Dismissed, bool Emailed);

public sealed record AlertsPage(List<AlertRow> Alerts, bool EmailsGo);

// ---- Health and status (operator console, 7 Dec 2026) ----
public sealed record HealthStatus(string Name, string Level, string Reason);

public sealed record HealthOnline(int Total, int Staff, int Owners, int Operators);

public sealed record HealthBusiness(Guid Id, string Name, string Status, string? TrialEnds, int Staff, int Owners, int OnlineNow, string? LastActive);

public sealed record HealthPeople(HealthOnline Online, int ActiveToday, int ActiveWeek, int StaffTotal, int OwnersTotal, List<HealthBusiness> Businesses, List<string> TrialsEnding);

public sealed record HealthAttempt(Guid? PersonId, string When, string Who, string Kind, string Method, string Outcome, bool Succeeded, string? IpAddress, string? Browser);

public sealed record HealthLocked(Guid PersonId, string Email, string Until);

public sealed record HealthAddress(string IpAddress, int Failures, int Accounts);

public sealed record HealthSecurity(int SignedIn24h, int Failed24h, int LockedOut24h, List<HealthLocked> LockedNow, List<HealthAddress> FailingAddresses,
    List<HealthAttempt> Recent, List<string> Warnings);

public sealed record HealthFigure(string Label, string Value, string? Note);

public sealed record HealthLink(string Label, string Url);

public sealed record HealthTrendPoint(string Day, decimal Value);

public sealed record HealthTableRow(List<string> Cells, string? Url);

public sealed record HealthSuppressed(string Email, string Reason, string Stream, string StreamId, string When, bool CanReactivate, bool IsAlertAddress);

public sealed record HealthService(string Name, string Level, string Reason, string? Checked, string? Error, List<HealthFigure> Figures, List<string> Notes,
    string? TrendLabel, List<HealthTrendPoint> Trend, List<string> TableHead, List<HealthTableRow> Table, List<HealthSuppressed> Suppressed, List<HealthLink> Links);

public sealed record HealthSettings(int PostmarkPlanEmails, decimal PostmarkPlanUsd, decimal PostmarkOverPer1000Usd, int TwilioWarnDays, decimal AzureBudgetAud);

public sealed record HealthPage(string Checked, List<HealthStatus> Status, HealthPeople People, HealthSecurity Security, List<HealthService> Services, HealthSettings Settings);

public sealed record AlertsChecked(int Raised);

/// <summary>Plan and usage: this month's emails against the allowance (UsageEndpoints).</summary>
public sealed record UsageView(
    string Month, string Plan, string PlanName, string Billing, decimal MonthlyPrice, bool Quoted,
    int CountedHorses, int? HorseLimit, string? BetterPlan,
    int Allowance, int Used, int Projected, int Percent, decimal ExtraSoFar, decimal ExtraProjected, decimal ExtraPerThousand,
    List<UsageLine> ByKind, List<int> Days, int DaysInMonth, int Today, int Texts, bool CanAskForMore);

public sealed record UsageNotice(int Percent, int Used, int Allowance);

/// <summary>A business's subscription: None (billed by Paddockside directly), Trialing, Active, PastDue or Cancelled.</summary>
public sealed record BillingView(string Status, string? TrialEnds, int? DaysLeft, decimal MonthlyPrice, bool CanManage,
    bool HasCard = false, string? ViewOnlyFrom = null, bool ViewOnly = false, bool CanUpgrade = false, List<PlanChoice>? Plans = null);

public sealed record PlanChoice(string Plan, string Name, decimal Monthly, decimal Yearly, bool Fits);

public sealed record PortalStarted(string Url);

/// <summary>Whether the signed-in person is asked to accept the terms now, and (for an admin) for the business too.</summary>
public sealed record LegalStatus(bool Needed, string Version, string VersionLabel, bool ForBusiness, string TenantName);

public sealed record OperatorRow(string Email, bool IsYou);

public sealed record OperatorsPage(List<OperatorRow> Operators, List<string> Invited);

public sealed record TenantCreated(Guid Id, string Slug, bool InvitationSent, string? Problem);

// ---- Members (tenant admins) and joining ------------------------------------------------------------------------

/// <summary>A phone that stays signed in for a week, because its owner said it's their own.</summary>
public sealed record PhoneView(Guid Id, string Label, string SignedIn, string LastUsed, bool ThisOne);

public sealed record DigestOption(string Code, string Label);

/// <summary>The summary emails' settings: this person's, and (admins) the hours.</summary>
public sealed record DigestSettings(string Frequency, List<DigestOption> Options, List<int> Hours, bool CanChangeHours, string TeamTo, string? LastTeam);

/// <summary>A device that skips the authenticator code until <see cref="Until"/>.</summary>
public sealed record RememberedView(Guid Id, string Label, string Since, string LastUsed, string Until, bool ThisOne);

/// <param name="Id">Null for General updates on a horse that hasn't had one yet.</param>
public sealed record UpdateChoice(Guid? Id, string Title, string When, List<string> Steps, Dictionary<string, PromptRequest> StepPrompts);

public sealed record UpdateOwner(Guid Id, string Name);

/// <param name="Events">What an update could be about, the likeliest first.</param>
public sealed record UpdateChoices(string Horse, bool Managed, List<UpdateChoice> Events, List<UpdateOwner> Owners);

public sealed record MemberView(Guid Id, string Email, string Role, string RoleLabel, string Status, string? Since, bool IsYou, List<PhoneView>? Phones = null, string? Name = null, List<RememberedView>? Remembered = null);

public sealed record InvitationView(Guid Id, string Email, string Role, string RoleLabel, string InvitedBy, string Sent, string Expires, string? Name = null);

public sealed record RoleOption(string Role, string Label, string Description);

public sealed record MembersPage(List<MemberView> Members, List<InvitationView> Invitations, List<RoleOption> Roles);

public sealed record Invited(Guid Id, bool Sent, string? Problem);

public sealed record JoinDetails(string TenantName, string Email, string Role, string RoleDescription, string InvitedBy, string Needs);

// ---- Owner portal --------------------------------------------------------------------------------------------

public sealed record OwnerTenant(Guid Id, string Name, bool Current);

/// <summary>One of their social events, and where their answer is up to.</summary>
public sealed record MyInvitation(Guid Id, string Title, string Kind, string When, string? Venue, string Answer, string Line, bool CanAnswer, bool NeedsAnswer);

public sealed record MyInvitationPage(MyInvitation Event, int Places, int MostPlaces, string? Note, string? Message, bool Full, bool Emailed,
    string? MessageHtml = null);

public sealed record OwnerSession(string Name, string? Email, string? Mobile, string TenantName, string? TenantLogoUrl, List<OwnerTenant> Tenants,
    string? TenantSquareLogoUrl = null);

public sealed record OwnerHorse(Guid Id, string Name, string? SexAge, string? Pedigree, string? Next, string LastUpdate, int Unread,
    string? Status = null, string? StatusShort = null, string? StatusSet = null);

public sealed record OwnerUpdate(Guid ItemId, Guid HorseId, string Horse, Guid? EventId, string? Event, string Kind, string? Title, string Summary, string At, bool Unread);

public sealed record OwnerField(string Label, string Value, string? Was = null);

public sealed record OwnerReply(string Author, string At, string Body);

public sealed record OwnerItem(Guid Id, string Kind, string At, string? Title, string Body, string? Author, string? Source,
    List<OwnerField> Fields, string? Corrected, List<OwnerReply> Replies, bool CanReply, bool Unread, bool Mine, OwnerPrompt? Prompt = null,
    List<MediaView>? Media = null, string? BodyHtml = null);

public sealed record OwnerPrompt(string Kind, string Question, List<string> Answers, string? Mine);

public sealed record OwnerTickets(string Line, bool Confirmed, string? Note);

public sealed record OwnerShare(string Line, string Detail);

public sealed record OwnerEarlier(Guid Id, string Title);

public sealed record OwnerEventPage(EventSummary Event, Guid HorseId, string Horse, List<OwnerItem> Items, string? Heading = null, string? GlanceTitle = null,
    List<OwnerField>? Glance = null, OwnerTickets? Tickets = null, OwnerShare? Share = null, List<OwnerEarlier>? Earlier = null, RaceDayView? RaceDay = null);

public sealed record Contacted(Guid Id);

public sealed record NotificationChoice(string Code, string Label, string Description, bool Important, string Email, string Text);

public sealed record NotificationsPage(List<NotificationChoice> Categories, string? Email, string? Mobile, bool TextsAvailable, bool TextsStopped = false);

public sealed record SignedIn(string Destination);

/// <summary>A sign-in link redeemed: where to go, or why not (and where it was going).</summary>
public sealed record LinkOutcome(string? Destination, string? Error, string? ReturnPath);

/// <summary>Held is null unless the signed-in person is a tenant admin.</summary>
public sealed record InboundCounts(int Pending, int Placed, int Ignored, int? Held, int Waiting = 0, int Suggested = 0, string? Ages = null, string? MedianToPlace = null);

/// <summary>The outcome of a call: a value, or a message that can be shown to the person as it is.</summary>
public sealed record SupportCounts(int Needs, int Drafts, int Waiting, int Notices);

public sealed record SupportRow(Guid Id, int Number, string From, string? Business, string Subject, string? Kind, string? Summary, bool Urgent, string Last);

public sealed record SupportList(SupportCounts Counts, List<SupportRow> Rows, bool Connected, string? MailboxProblem, string? LastRead);

public sealed record SupportCount(int Needs);

// Sales leads and onboarding (David, 30 Dec 2026).
public sealed record LeadCount(int Fresh);

public sealed record LeadAlerts(string? Mobile, string? Email, bool TextsReady, string SuggestedEmail);

public sealed record OnboardingStep(string Name, bool Done, string Detail);

public sealed record LeadRow(Guid Id, string Name, string? Business, string? Email, string? Phone, string? Horses, string? Message, string Stage, string Arrived, bool Late,
    string? NextStep, string? NextStepOn, bool NextStepDue, bool WaitingReply, string? LostReason, string? AlertProblem, List<OnboardingStep>? Onboarding);

public sealed record LeadsPage(LeadAlerts Alerts, List<LeadRow> Rows);

public sealed record LeadNote(string Text, string By, string At);

public sealed record LeadConversation(Guid Id, int Number, string Subject, string Status, string Last);

public sealed record LeadView(LeadRow Lead, string Source, string StageSince, DateOnly? NextStepDate, string? Announced, string? TenantName,
    List<LeadConversation> Conversations, List<LeadNote> Notes);

/// <summary>A lead as typed in: a new one, or changes to one.</summary>
public sealed class NewLead
{
    public string? Name { get; set; }
    public string? Business { get; set; }
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public string? Horses { get; set; }
    public string? Message { get; set; }
}

public sealed record SupportMessageView(bool Outgoing, string From, string Text, string At, List<string> Attachments, string? SentBy,
    string? TextHtml = null);

public sealed record SupportThread(Guid Id, int Number, string Subject, string FromName, string FromEmail, string Source, string Status, string? Kind, bool Urgent,
    string? Summary, string? Reason, string? Draft, string? Details, string? Business, string Waiting, List<SupportMessageView> Messages, Guid? LeadId = null);

public sealed record SupportFactSheet(string Text, bool IsDefault, string? Updated);

public sealed record ApiResult<T>(T? Value, string? Error, HttpStatusCode Status)
{
    public bool Succeeded => Error is null;
}

/// <summary>Calls the Api on the same origin, so the session cookie travels with every request.</summary>
public sealed class PaddocksideApi(HttpClient http)
{
    /// <summary>Required on every state-changing call; see RequireApiRequestHeader in the Api.</summary>
    public const string RequestHeader = "X-Paddockside-Request";

    public Task<ApiResult<NextStep>> SubmitPasswordAsync(string email, string password) =>
        PostAsync<NextStep>("api/auth/password", new { email, password });

    /// <param name="keepSignedIn">This phone is their own: signed in for a week unused.</param>
    public Task<ApiResult<object>> SubmitAuthenticatorCodeAsync(string code, bool keepSignedIn = false) => PostAsync<object>("api/auth/totp", new { code, keepSignedIn });

    public Task<ApiResult<List<PhoneView>>> MyPhonesAsync() => GetAsync<List<PhoneView>>("api/account/phones");

    public Task<ApiResult<object>> SignOutMyPhoneAsync(Guid id) => PostAsync<object>($"api/account/phones/{id}/sign-out", new { });

    public Task<ApiResult<object>> SignOutMembersPhoneAsync(Guid id) => PostAsync<object>($"api/members/phones/{id}/sign-out", new { });

    public Task<ApiResult<List<RememberedView>>> MyRememberedDevicesAsync() => GetAsync<List<RememberedView>>("api/account/devices");

    public Task<ApiResult<object>> ForgetMyDeviceAsync(Guid id) => PostAsync<object>($"api/account/devices/{id}/forget", new { });

    public Task<ApiResult<object>> ForgetMembersDeviceAsync(Guid id) => PostAsync<object>($"api/members/devices/{id}/forget", new { });

    public Task<ApiResult<UpdateChoices>> UpdateChoicesAsync(Guid horseId) => GetAsync<UpdateChoices>($"api/horses/{horseId}/updates/options");

    /// <summary>Who an update would go to, and who it won't reach. Nothing is saved.</summary>
    public Task<ApiResult<RecipientsView>> UpdateRecipientsAsync(Guid horseId, Guid? eventId, string scope, string? step, string channel, IEnumerable<Guid> namedParties, bool media) =>
        PostAsync<RecipientsView>($"api/horses/{horseId}/updates/recipients", new { eventId, scope, step, channel, namedParties, media });

    public Task<ApiResult<object>> SubmitRecoveryCodeAsync(string code) => PostAsync<object>("api/auth/recovery-code", new { code });

    public Task<ApiResult<EnrolmentDetails>> StartEnrolmentAsync() => GetAsync<EnrolmentDetails>("api/auth/enrolment");

    public Task<ApiResult<RecoveryCodes>> CompleteEnrolmentAsync(string code) => PostAsync<RecoveryCodes>("api/auth/enrolment", new { code });

    public Task<ApiResult<object>> SignOutAsync() => PostAsync<object>("api/auth/sign-out", new { });

    public Task<ApiResult<SessionInfo>> MeAsync() => GetAsync<SessionInfo>("api/auth/me");

    public Task<ApiResult<List<HorseSummary>>> HorsesAsync() => GetAsync<List<HorseSummary>>("api/horses");

    public Task<ApiResult<HorseDetail>> HorseAsync(Guid id) => GetAsync<HorseDetail>($"api/horses/{id}");

    public Task<ApiResult<List<EventSummary>>> HorseEventsAsync(Guid id) => GetAsync<List<EventSummary>>($"api/horses/{id}/events");

    public Task<ApiResult<EventPage>> EventAsync(Guid id) => GetAsync<EventPage>($"api/events/{id}");

    public Task<ApiResult<Posted>> PostToEventAsync(Guid id, ComposeRequest request) => PostAsync<Posted>($"api/events/{id}/items", request);

    /// <summary>Who a message or photos would go to, and who they won't reach and why. Sends nothing.</summary>
    public Task<ApiResult<RecipientsView>> RecipientsAsync(Guid id, RecipientsRequest request) => PostAsync<RecipientsView>($"api/events/{id}/recipients", request);

    public Task<ApiResult<List<EventTypeOption>>> EventTypesAsync() => GetAsync<List<EventTypeOption>>("api/event-types");

    public Task<ApiResult<CreatedEvent>> CreateEventAsync(Guid horseId, string type, string title, string? keyDate, bool open) =>
        PostAsync<CreatedEvent>($"api/horses/{horseId}/events", new { type, title, keyDate, open });

    /// <summary>Photos, video or voice notes onto an event: "Owners" to share them, "Internal" for staff only.</summary>
    public async Task<ApiResult<MediaUploaded>> UploadMediaAsync(Guid eventId, string scope, string caption, string? step,
        IEnumerable<Microsoft.AspNetCore.Components.Forms.IBrowserFile> files, long maxBytes, string? captionHtml = null)
    {
        using var form = new MultipartFormDataContent { { new StringContent(scope), "scope" }, { new StringContent(caption), "caption" } };
        if (captionHtml is not null) form.Add(new StringContent(captionHtml), "captionHtml");
        if (step is not null) form.Add(new StringContent(step), "step");
        foreach (var file in files)
        {
            var content = new StreamContent(file.OpenReadStream(maxBytes));
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(string.IsNullOrEmpty(file.ContentType) ? "application/octet-stream" : file.ContentType);
            form.Add(content, "files", file.Name);
        }

        return await SendContentAsync<MediaUploaded>(HttpMethod.Post, $"api/events/{eventId}/media", form);
    }

    /// <summary>An email's photos and video, shared with the owners as a new post with this caption.</summary>
    public Task<ApiResult<MediaUploaded>> ShareMediaAsync(Guid itemId, string caption, string? captionHtml = null) =>
        PostAsync<MediaUploaded>($"api/items/{itemId}/share-media", new { caption, captionHtml });

    public Task<ApiResult<FactRecorded>> RecordFactAsync(Guid eventId, string? step, string title, string source, IEnumerable<FactFieldInput> fields, string scope, bool tell) =>
        PostAsync<FactRecorded>($"api/events/{eventId}/facts", new { step, title, source, fields = fields.Select(f => new { label = f.Label, value = f.Value }), scope, tell });

    public Task<ApiResult<FactRecorded>> CorrectFactAsync(Guid itemId, IEnumerable<FactFieldInput> fields, string? note, bool tell) =>
        PostAsync<FactRecorded>($"api/items/{itemId}/correction", new { fields = fields.Select(f => new { label = f.Label, value = f.Value }), note, tell });

    public Task<ApiResult<CreatedHorse>> CreateHorseAsync(string name, string nameKind, string? sex, int? foaledYear, string? sire, string? dam, string managedFrom, decimal? houseShare) =>
        PostAsync<CreatedHorse>("api/horses", new { name, nameKind, sex, foaledYear, sire, dam, managedFrom, houseShare });

    public Task<ApiResult<OwnersView>> HorseOwnersAsync(Guid horseId) => GetAsync<OwnersView>($"api/horses/{horseId}/owners");

    public Task<ApiResult<AddedOwner>> AddOwnerAsync(Guid horseId, Guid clientId, decimal percent, string? since) =>
        PostAsync<AddedOwner>($"api/horses/{horseId}/owners", new { clientId, percent, since });

    public Task<ApiResult<List<ClientRow>>> ClientsAsync(string? status, Guid? list, string? q)
    {
        var query = new List<string>();
        if (!string.IsNullOrEmpty(status)) query.Add($"status={Uri.EscapeDataString(status)}");
        if (list is { } id) query.Add($"list={id}");
        if (!string.IsNullOrWhiteSpace(q)) query.Add($"q={Uri.EscapeDataString(q.Trim())}");
        return GetAsync<List<ClientRow>>(query.Count == 0 ? "api/clients" : $"api/clients?{string.Join('&', query)}");
    }

    /// <summary>One page of clients by name, with how many match in all (the Clients page: 100 at a time).</summary>
    public Task<ApiResult<ClientPage>> ClientPageAsync(string? status, Guid? list, string? q, int skip, int take = 100)
    {
        var query = new List<string> { $"skip={skip}", $"take={take}" };
        if (!string.IsNullOrEmpty(status)) query.Add($"status={Uri.EscapeDataString(status)}");
        if (list is { } id) query.Add($"list={id}");
        if (!string.IsNullOrWhiteSpace(q)) query.Add($"q={Uri.EscapeDataString(q.Trim())}");
        return GetAsync<ClientPage>($"api/clients/page?{string.Join('&', query)}");
    }

    public Task<ApiResult<ClientDetail>> ClientAsync(Guid id) => GetAsync<ClientDetail>($"api/clients/{id}");

    public Task<ApiResult<List<SearchActivity>>> ClientLatestAsync(Guid id) => GetAsync<List<SearchActivity>>($"api/clients/{id}/latest");

    public Task<ApiResult<ClientCreated>> AddClientAsync(string name, string? email, string? mobile, string? howWeKnowThem, IEnumerable<Guid> listIds, string? secondEmail = null) =>
        PostAsync<ClientCreated>("api/clients", new { name, email, mobile, howWeKnowThem, listIds, secondEmail });

    public Task<ApiResult<object>> UpdateClientAsync(Guid id, string name, string? email, string? mobile, string? howWeKnowThem, ClientDetails? details = null,
        string? secondEmail = null) =>
        PutAsync<object>($"api/clients/{id}", new { name, email, mobile, howWeKnowThem, details, secondEmail });

    /// <summary>What a Relenta export holds and how its groups sort, before anything is saved.</summary>
    public Task<ApiResult<ImportPreview>> PreviewRelentaAsync(byte[] file, string fileName) =>
        SendContentAsync<ImportPreview>(HttpMethod.Post, "api/imports/relenta/preview", ImportForm(file, fileName, null));

    /// <summary>The import: everyone in, the groups chosen as lists, the horses chosen linked (share to confirm).</summary>
    public Task<ApiResult<ImportResult>> ImportRelentaAsync(byte[] file, string fileName, IEnumerable<string> lists, IEnumerable<string> horses) =>
        SendContentAsync<ImportResult>(HttpMethod.Post, "api/imports/relenta", ImportForm(file, fileName, new { lists, horses }));

    private static MultipartFormDataContent ImportForm(byte[] file, string fileName, object? choices)
    {
        var form = new MultipartFormDataContent();
        var content = new ByteArrayContent(file);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/csv");
        form.Add(content, "file", fileName);
        if (choices is not null) form.Add(new StringContent(System.Text.Json.JsonSerializer.Serialize(choices, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))), "choices");
        return form;
    }

    /// <summary>A share entered wrongly, put right: nothing is passed on and nobody is told.</summary>
    public Task<ApiResult<object>> CorrectShareAsync(Guid horseId, Guid partyId, decimal percent) =>
        PostAsync<object>($"api/horses/{horseId}/owners/{partyId}/correct", new { percent });

    public Task<ApiResult<object>> ConfirmShareAsync(Guid horseId, Guid partyId, decimal percent) =>
        PostAsync<object>($"api/horses/{horseId}/owners/{partyId}/confirm", new { percent });

    public Task<ApiResult<object>> ResendInvitationAsync(Guid id) => PostAsync<object>($"api/clients/{id}/invitation", new { });

    public Task<ApiResult<List<ClientListView>>> ClientListsAsync() => GetAsync<List<ClientListView>>("api/client-lists");

    public Task<ApiResult<List<ListUnsubscribedLine>>> ListUnsubscribedAsync(Guid id) => GetAsync<List<ListUnsubscribedLine>>($"api/client-lists/{id}/unsubscribed");

    public Task<ApiResult<ClientListView>> CreateClientListAsync(string name) => PostAsync<ClientListView>("api/client-lists", new { name });

    public Task<ApiResult<object>> RenameClientListAsync(Guid id, string name) => PutAsync<object>($"api/client-lists/{id}", new { name });

    public Task<ApiResult<object>> DeleteClientListAsync(Guid id) => PostAsync<object>($"api/client-lists/{id}/delete", new { });

    public Task<ApiResult<ListChange>> AddToClientListAsync(Guid id, IEnumerable<Guid> clientIds) => PostAsync<ListChange>($"api/client-lists/{id}/add", new { clientIds });

    public Task<ApiResult<ClientListView>> DuplicateClientListAsync(Guid id, string name) => PostAsync<ClientListView>($"api/client-lists/{id}/duplicate", new { name });

    public Task<ApiResult<ListMergePreview>> ClientListMergePreviewAsync(Guid id, Guid from) => GetAsync<ListMergePreview>($"api/client-lists/{id}/merge?from={from}");

    /// <summary>Everyone on the other list onto this one, nobody twice; the other list stays as it is.</summary>
    public Task<ApiResult<ListChange>> MergeClientListsAsync(Guid id, Guid fromId) => PostAsync<ListChange>($"api/client-lists/{id}/merge", new { fromId });

    public Task<ApiResult<ListUndone>> UndoClientListAsync(Guid id) => PostAsync<ListUndone>($"api/client-lists/{id}/undo", new { });

    public Task<ApiResult<List<DeletedClientList>>> DeletedClientListsAsync() => GetAsync<List<DeletedClientList>>("api/client-lists/deleted");

    public Task<ApiResult<ClientListView>> RestoreClientListAsync(Guid versionId) => PostAsync<ClientListView>($"api/client-lists/deleted/{versionId}/restore", new { });

    public Task<ApiResult<ListChange>> RemoveFromClientListAsync(Guid id, IEnumerable<Guid> clientIds) => PostAsync<ListChange>($"api/client-lists/{id}/remove", new { clientIds });

    public Task<ApiResult<object>> ResubscribeAsync(Guid id) => PostAsync<object>($"api/clients/{id}/resubscribe", new { });

    public Task<ApiResult<List<MailoutSummary>>> MailoutsAsync() => GetAsync<List<MailoutSummary>>("api/mailouts");

    public Task<ApiResult<ConversationAnswered>> AnswerConversationAsync(Guid recipientId, string body, string? bodyHtml = null) =>
        PostAsync<ConversationAnswered>($"api/mailouts/conversations/{recipientId}/answer", new { body, bodyHtml });

    /// <summary>Their reply needs no answer: off Today, and nothing sent.</summary>
    public Task<ApiResult<object>> SetConversationAsideAsync(Guid recipientId) => PostAsync<object>($"api/mailouts/conversations/{recipientId}/done", new { });

    public Task<ApiResult<MailoutDetail>> MailoutAsync(Guid id) => GetAsync<MailoutDetail>($"api/mailouts/{id}");

    public Task<ApiResult<MailoutPreview>> PreviewMailoutAsync(IEnumerable<Guid> listIds, IEnumerable<string> statuses, IEnumerable<Guid> clientIds) =>
        PostAsync<MailoutPreview>("api/mailouts/preview", new { listIds, statuses, clientIds });

    public Task<ApiResult<MailoutCreated>> SendMailoutAsync(string subject, string body, IEnumerable<Guid> listIds, IEnumerable<string> statuses, IEnumerable<Guid> clientIds,
        Guid? horseId, string? signature, IEnumerable<Guid> attachmentIds, string? bodyHtml = null) =>
        PostAsync<MailoutCreated>("api/mailouts", new { subject, body, listIds, statuses, clientIds, horseId, signature, attachmentIds, bodyHtml });

    /// <summary>A file for the mailout being written: stored now, sent with it.</summary>
    public async Task<ApiResult<MailoutAttachmentView>> AttachToMailoutAsync(Microsoft.AspNetCore.Components.Forms.IBrowserFile file, long maxBytes)
    {
        using var form = new MultipartFormDataContent();
        var content = new StreamContent(file.OpenReadStream(maxBytes));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(string.IsNullOrEmpty(file.ContentType) ? "application/octet-stream" : file.ContentType);
        form.Add(content, "file", file.Name);
        return await SendContentAsync<MailoutAttachmentView>(HttpMethod.Post, "api/mailouts/attachments", form);
    }

    public Task<ApiResult<SignatureView>> SignatureAsync() => GetAsync<SignatureView>("api/mailouts/signature");

    public Task<ApiResult<object>> SaveSignatureAsync(string text) => PutAsync<object>("api/mailouts/signature", new { text });

    public Task<ApiResult<DigestSettings>> DigestSettingsAsync() => GetAsync<DigestSettings>("api/account/digest");

    public Task<ApiResult<UsageView>> UsageAsync() => GetAsync<UsageView>("api/account/usage");

    /// <summary>For an admin, how near the allowance the business is, once past 80%; nothing otherwise.</summary>
    public Task<ApiResult<UsageNotice>> UsageNoticeAsync() => GetAsync<UsageNotice>("api/account/usage/notice");

    public Task<ApiResult<object>> AskForMoreAsync(string? message) => PostAsync<object>("api/account/usage/more", new { message });

    public Task<ApiResult<BillingView>> BillingAsync() => GetAsync<BillingView>("api/account/billing");

    /// <summary>Opens Stripe's billing page for the business: its address to go to.</summary>
    public Task<ApiResult<PortalStarted>> BillingPortalAsync() => PostAsync<PortalStarted>("api/account/billing/portal", new { });

    /// <summary>Starts adding a card for a plan: Stripe's page to go to.</summary>
    public Task<ApiResult<PortalStarted>> UpgradeAsync(string plan, string billing) => PostAsync<PortalStarted>("api/account/billing/upgrade", new { plan, billing });

    /// <summary>Starts replacing the card after a failed payment: Stripe's page to go to.</summary>
    public Task<ApiResult<PortalStarted>> UpdateCardAsync() => PostAsync<PortalStarted>("api/account/billing/card", new { });

    public Task<ApiResult<LegalStatus>> StaffTermsAsync() => GetAsync<LegalStatus>("api/legal/staff");

    public Task<ApiResult<object>> AcceptStaffTermsAsync(string version, bool forBusiness) => PostAsync<object>("api/legal/staff", new { version, forBusiness });

    public Task<ApiResult<LegalStatus>> OwnerTermsAsync() => GetAsync<LegalStatus>("api/legal/owner");

    public Task<ApiResult<object>> AcceptOwnerTermsAsync(string version) => PostAsync<object>("api/legal/owner", new { version, forBusiness = false });

    public Task<ApiResult<object>> SaveDigestFrequencyAsync(string frequency) => PutAsync<object>("api/account/digest", new { frequency });

    public Task<ApiResult<object>> SaveDigestHoursAsync(IReadOnlyList<int> hours) => PutAsync<object>("api/account/digest/hours", new { hours });

    public Task<ApiResult<object>> TransferShareAsync(Guid horseId, Guid partyId, IEnumerable<ShareRecipient> recipients, string? on, string access) =>
        PostAsync<object>($"api/horses/{horseId}/owners/{partyId}/transfer", new { recipients, on, access });

    public Task<ApiResult<object>> OwnerLeavesAsync(Guid horseId, Guid partyId, bool toHouse, string? on, string access) =>
        PostAsync<object>($"api/horses/{horseId}/owners/{partyId}/exit", new { toHouse, on, access });

    public Task<ApiResult<object>> EndManagementAsync(Guid horseId, string reason, string? on, string access) =>
        PostAsync<object>($"api/horses/{horseId}/end-management", new { reason, on, access });

    public Task<ApiResult<object>> SetRaceDayAsync(Guid eventId, RaceDayView details) =>
        PutAsync<object>($"api/events/{eventId}/race-day", new { gate = details.Gate, dining = details.Dining, note = details.Note });

    public Task<ApiResult<object>> OpenEventAsync(Guid eventId) => PostAsync<object>($"api/events/{eventId}/open", new { });

    public Task<ApiResult<TicketsView>> TicketsAsync(Guid eventId) => GetAsync<TicketsView>($"api/events/{eventId}/tickets");

    public Task<ApiResult<TicketsView>> SaveTicketsAsync(Guid eventId, int? available, IEnumerable<(Guid PartyId, int Given)> lines) =>
        PutAsync<TicketsView>($"api/events/{eventId}/tickets", new { available, lines = lines.Select(l => new { partyId = l.PartyId, given = l.Given }) });

    public Task<ApiResult<TicketsConfirmed>> ConfirmTicketsAsync(Guid eventId, string? note, string? noteHtml = null) =>
        PostAsync<TicketsConfirmed>($"api/events/{eventId}/tickets/confirm", new { note, noteHtml });

    public Task<ApiResult<object>> RecordAnswerAsync(Guid eventId, Guid itemId, Guid partyId, string value) =>
        PostAsync<object>($"api/events/{eventId}/items/{itemId}/answers", new { partyId, value });

    public Task<ApiResult<List<InboundView>>> InboundAsync(string state) => GetAsync<List<InboundView>>($"api/inbound?state={Uri.EscapeDataString(state)}");

    /// <summary>Mail the matcher suggested for this event, waiting for someone to confirm it.</summary>
    public Task<ApiResult<List<InboundView>>> SuggestedForEventAsync(Guid eventId) => GetAsync<List<InboundView>>($"api/inbound?state=Waiting&eventId={eventId}");

    /// <summary>"View as an owner": the event exactly as that owner sees it in the portal.</summary>
    public Task<ApiResult<OwnerEventPage>> EventAsOwnerAsync(Guid eventId, Guid partyId) => GetAsync<OwnerEventPage>($"api/events/{eventId}/as-owner/{partyId}");

    public Task<ApiResult<InboundCounts>> InboundCountsAsync() => GetAsync<InboundCounts>("api/inbound/counts");

    public Task<ApiResult<TodayPage>> TodayAsync() => GetAsync<TodayPage>("api/today");

    public Task<ApiResult<HomeTop>> HomeAsync() => GetAsync<HomeTop>("api/home");

    public Task<ApiResult<SearchResults>> SearchAsync(string q) => GetAsync<SearchResults>($"api/search?q={Uri.EscapeDataString(q)}");

    public Task<ApiResult<WaitingPage>> AllWaitingAsync() => GetAsync<WaitingPage>("api/home/waiting");

    /// <summary>A message needs no reply: it stops waiting, for everyone.</summary>
    public Task<ApiResult<object>> SetMessageAsideAsync(string key) => PostAsync<object>("api/home/waiting/set-aside", new { key });

    public Task<ApiResult<object>> PutMessageBackAsync(string key) => PostAsync<object>("api/home/waiting/put-back", new { key });

    public Task<ApiResult<object>> HideHomeGuideAsync() => PostAsync<object>("api/home/guide/hide", new { });

    /// <summary>An admin closes an event now; a reason is needed if it isn't finished. Nothing is sent.</summary>
    public Task<ApiResult<object>> CloseEventAsync(Guid id, string? reason) => PostAsync<object>($"api/events/{id}/close", new { reason });

    public Task<ApiResult<List<SocialKindOption>>> SocialKindsAsync() => GetAsync<List<SocialKindOption>>("api/social/kinds");

    public Task<ApiResult<List<SocialSummary>>> SocialEventsAsync() => GetAsync<List<SocialSummary>>("api/social");

    public Task<ApiResult<SocialDetail>> SocialEventAsync(Guid id) => GetAsync<SocialDetail>($"api/social/{id}");

    public Task<ApiResult<SocialCreated>> CreateSocialEventAsync(SocialRequest request) => PostAsync<SocialCreated>("api/social", request);

    public Task<ApiResult<object>> UpdateSocialEventAsync(Guid id, SocialRequest request) => PutAsync<object>($"api/social/{id}", request);

    public Task<ApiResult<object>> SetSocialStatusAsync(Guid id, string status) => PostAsync<object>($"api/social/{id}/status", new { status });

    public Task<ApiResult<object>> ArchiveSocialEventAsync(Guid id) => PostAsync<object>($"api/social/{id}/archive", new { });

    public Task<ApiResult<object>> BringBackSocialEventAsync(Guid id) => PostAsync<object>($"api/social/{id}/bring-back", new { });

    /// <summary>Temporary, for clearing out test events (2 Dec 2026).</summary>
    public Task<ApiResult<object>> DeleteSocialEventAsync(Guid id, string confirm) => PostAsync<object>($"api/social/{id}/delete", new { confirm });

    /// <summary>People, and everyone on these client lists, onto the event's list. Nothing is sent.</summary>
    public Task<ApiResult<SocialAdded>> AddSocialAttendeesAsync(Guid id, IEnumerable<Guid> clientIds, IEnumerable<Guid> listIds) =>
        PostAsync<SocialAdded>($"api/social/{id}/attendees", new { clientIds, listIds });

    public Task<ApiResult<object>> SetSocialAttendeeAsync(Guid id, Guid partyId, string status, int places, string? note) =>
        PutAsync<object>($"api/social/{id}/attendees/{partyId}", new { status, places, note });

    public Task<ApiResult<object>> RemoveSocialAttendeeAsync(Guid id, Guid partyId) => PostAsync<object>($"api/social/{id}/attendees/{partyId}/remove", new { });

    public Task<ApiResult<SocialInvitationDraft>> InvitationDraftAsync(Guid id) => GetAsync<SocialInvitationDraft>($"api/social/{id}/invitation");

    public Task<ApiResult<SocialInvitationSample>> InvitationSampleAsync(Guid id, string? subject, string? body, string? signature, string? bodyHtml = null) =>
        PostAsync<SocialInvitationSample>($"api/social/{id}/invitation/sample", new { subject, body, signature, bodyHtml });

    /// <summary>The invitation, to exactly these people; anyone invited in the meantime is left out.</summary>
    public Task<ApiResult<MailoutCreated>> SendInvitationAsync(Guid id, string subject, string body, IEnumerable<Guid> clientIds, string? signature, IEnumerable<Guid> attachmentIds,
        string? bodyHtml = null) =>
        PostAsync<MailoutCreated>($"api/social/{id}/invite",
            new { subject, body, listIds = Array.Empty<Guid>(), statuses = Array.Empty<string>(), clientIds, horseId = (Guid?)null, signature, attachmentIds, bodyHtml });

    /// <summary>Who a message to the guests with these answers goes to, and who it can't reach. Sends nothing.</summary>
    public Task<ApiResult<SocialInvitationDraft>> GuestMessageDraftAsync(Guid id, IEnumerable<string> statuses) =>
        GetAsync<SocialInvitationDraft>($"api/social/{id}/message?statuses={Uri.EscapeDataString(string.Join(',', statuses))}");

    public Task<ApiResult<SocialInvitationSample>> GuestMessageSampleAsync(Guid id, string? subject, string? body, string? signature, IEnumerable<string> statuses, string? bodyHtml = null) =>
        PostAsync<SocialInvitationSample>($"api/social/{id}/message/sample", new { subject, body, signature, statuses, bodyHtml });

    /// <summary>A message to everyone invited whose answer is one of these, worked out again when it's sent.</summary>
    public Task<ApiResult<MailoutCreated>> SendGuestMessageAsync(Guid id, string subject, string body, string? signature, IEnumerable<string> statuses, IEnumerable<Guid> attachmentIds,
        string? bodyHtml = null) =>
        PostAsync<MailoutCreated>($"api/social/{id}/message", new { subject, body, signature, statuses, attachmentIds, bodyHtml });

    public Task<ApiResult<List<CalendarEntry>>> CalendarAsync(DateOnly from, DateOnly to) =>
        GetAsync<List<CalendarEntry>>($"api/calendar?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}");

    public Task<ApiResult<List<HorseStatusOption>>> HorseStatusOptionsAsync() => GetAsync<List<HorseStatusOption>>("api/horse-statuses");

    public Task<ApiResult<HorseStatusPage>> HorseStatusAsync(Guid horseId) => GetAsync<HorseStatusPage>($"api/horses/{horseId}/status");

    public Task<ApiResult<HorseStatusSet>> SetHorseStatusAsync(Guid horseId, HorseStatusRequest request) => PostAsync<HorseStatusSet>($"api/horses/{horseId}/status", request);

    /// <summary>Who telling the owners about a status would reach. Sends nothing.</summary>
    public Task<ApiResult<RecipientsView>> HorseStatusRecipientsAsync(Guid horseId, HorseStatusRequest request) =>
        PostAsync<RecipientsView>($"api/horses/{horseId}/status/recipients", request);

    public Task<ApiResult<List<HorseContactView>>> HorseContactsAsync(Guid horseId) => GetAsync<List<HorseContactView>>($"api/horses/{horseId}/contacts");

    /// <summary>A trainer, vet or club becomes a client too. Nothing is sent.</summary>
    public Task<ApiResult<object>> MakeContactClientAsync(Guid horseId, Guid contactId) => PostAsync<object>($"api/horses/{horseId}/contacts/{contactId}/client", new { });

    public Task<ApiResult<object>> EndHorseContactAsync(Guid horseId, Guid contactId) => PostAsync<object>($"api/horses/{horseId}/contacts/{contactId}/end", new { });

    /// <summary>Who an email's sender is to its horse: "Trainer", "Vet", "Authority" or "RaceClub".</summary>
    public Task<ApiResult<object>> TagSenderAsync(Guid itemId, string role) => PostAsync<object>($"api/items/{itemId}/sender", new { role });

    /// <summary>Files an item under a step of its event (or none, with null). Nothing is sent.</summary>
    public Task<ApiResult<object>> SetItemStepAsync(Guid itemId, string? step) => PostAsync<object>($"api/items/{itemId}/step", new { step });

    /// <summary>Mail parked on the horse goes onto one of its events. Nothing is sent.</summary>
    public Task<ApiResult<object>> PlaceItemAsync(Guid itemId, Guid eventId) => PostAsync<object>($"api/items/{itemId}/event", new { eventId });

    public Task<ApiResult<DeliveryReport>> DeliveryReportAsync(Guid eventId) => GetAsync<DeliveryReport>($"api/reports/delivery/{eventId}");

    public Task<ApiResult<UnreachedReport>> UnreachedAsync(int last, int days) => GetAsync<UnreachedReport>($"api/reports/unreached?last={last}&days={days}");

    /// <summary>A client's message, or the replies under something sent, needs no answer: it stops waiting.</summary>
    public Task<ApiResult<object>> NoReplyNeededAsync(Guid itemId) => PostAsync<object>($"api/items/{itemId}/no-reply-needed", new { });

    public Task<ApiResult<RepliedToSender>> ReplyToSenderAsync(Guid itemId, string body, string? bodyHtml = null) =>
        PostAsync<RepliedToSender>($"api/items/{itemId}/reply-to-sender", new { body, bodyHtml });

    public Task<ApiResult<List<HorseItem>>> OnTheHorseAsync(Guid horseId) => GetAsync<List<HorseItem>>($"api/horses/{horseId}/unplaced");

    public Task<ApiResult<List<PlaceOption>>> InboundPlacesAsync() => GetAsync<List<PlaceOption>>("api/inbound/places");

    public Task<ApiResult<object>> PlaceInboundAsync(Guid id, Guid horseId, Guid? eventId) =>
        PostAsync<object>($"api/inbound/{id}/place", new { horseId, eventId });

    public Task<ApiResult<object>> DismissInboundAsync(Guid id, bool spam) => PostAsync<object>($"api/inbound/{id}/{(spam ? "spam" : "ignore")}", new { });

    public Task<ApiResult<List<StaffTenantOption>>> StaffTenantsAsync() => GetAsync<List<StaffTenantOption>>("api/auth/tenants");

    public Task<ApiResult<object>> SwitchStaffTenantAsync(Guid tenantId) => PostAsync<object>("api/auth/switch", new { tenantId });

    // ---- Support sessions and the audit log ----------------------------------------------------------------------

    public Task<ApiResult<List<SupportView>>> TenantSupportAsync() => GetAsync<List<SupportView>>("api/support");

    public Task<ApiResult<object>> AnswerSupportAsync(Guid id, string answer) => PostAsync<object>($"api/support/{id}/{answer}", new { });

    public Task<ApiResult<List<SupportView>>> MySupportSessionsAsync() => GetAsync<List<SupportView>>("api/ops/support");

    public Task<ApiResult<SupportView>> AskForSupportAsync(Guid tenantId, string reason, int hours, bool emergency = false) =>
        PostAsync<SupportView>($"api/ops/tenants/{tenantId}/support", new { reason, hours, emergency });

    public Task<ApiResult<List<SupportView>>> PendingEmergenciesAsync() => GetAsync<List<SupportView>>("api/ops/support/emergency");

    public Task<ApiResult<object>> SecondEmergencyAsync(Guid tenantId, Guid id) => PostAsync<object>($"api/ops/support/{tenantId}/{id}/second", new { });

    public Task<ApiResult<object>> EnterSupportAsync(Guid tenantId, Guid id) => PostAsync<object>($"api/ops/support/{tenantId}/{id}/enter", new { });

    public Task<ApiResult<object>> EndSupportAsync(Guid tenantId, Guid id) => PostAsync<object>($"api/ops/support/{tenantId}/{id}/end", new { });

    public Task<ApiResult<object>> LeaveSupportAsync() => PostAsync<object>("api/ops/support/exit", new { });

    public Task<ApiResult<AuditPage>> AuditAsync(string? q, string? action, string? before) =>
        GetAsync<AuditPage>($"api/audit?q={Uri.EscapeDataString(q ?? "")}&action={Uri.EscapeDataString(action ?? "")}{(before is null ? "" : $"&before={Uri.EscapeDataString(before)}")}");

    // ---- Account, and how emails look (path: "api/account", or a business's in the operator console) ----------------

    public Task<ApiResult<AccountView>> AccountAsync() => GetAsync<AccountView>("api/account");

    public Task<ApiResult<OwnerSettings>> OwnerSettingsAsync() => GetAsync<OwnerSettings>("api/account/owners");

    public Task<ApiResult<object>> HoldInvitationsAsync() => PostAsync<object>("api/account/owners/hold", new { });

    public Task<ApiResult<object>> InviteOwnersAsync(int expected) => PostAsync<object>("api/account/owners/invite", new { expected });

    public Task<ApiResult<object>> SetHouseShareAsync(Guid clientId) => PutAsync<object>("api/account/owners/house", new { clientId });

    public Task<ApiResult<object>> SaveYourNameAsync(string? name) => PutAsync<object>("api/account/name", new { name });

    public Task<ApiResult<BrandView>> SaveEmailLookAsync(string path, string? colour, string? footer) => PutAsync<BrandView>($"{path}/look", new { colour, footer });

    public async Task<ApiResult<LogoSaved>> UploadLogoAsync(string path, Microsoft.AspNetCore.Components.Forms.IBrowserFile file, long maxBytes, bool square = false)
    {
        using var form = new MultipartFormDataContent();
        var content = new StreamContent(file.OpenReadStream(maxBytes));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(string.IsNullOrEmpty(file.ContentType) ? "application/octet-stream" : file.ContentType);
        form.Add(content, "file", file.Name);
        return await SendContentAsync<LogoSaved>(HttpMethod.Post, $"{path}/{(square ? "square-logo" : "logo")}", form);
    }

    public Task<ApiResult<BrandView>> RemoveLogoAsync(string path, bool square = false) => PostAsync<BrandView>($"{path}/{(square ? "square-logo" : "logo")}/remove", new { });

    public Task<ApiResult<EmailSampleView>> EmailSampleAsync(string path, string key, string? colour, string? footer) =>
        PostAsync<EmailSampleView>($"{path}/sample", new { key, colour, footer });

    public Task<ApiResult<BrandView>> TenantBrandAsync(string tenantId) => GetAsync<BrandView>($"api/ops/tenants/{tenantId}/email/look");

    public Task<ApiResult<List<EmailSampleOption>>> EmailSamplesAsync(string tenantId) => GetAsync<List<EmailSampleOption>>($"api/ops/tenants/{tenantId}/email/samples");

    public Task<ApiResult<EmailPreviewSent>> SendEmailPreviewAsync(string tenantId, string? email, IEnumerable<string> keys) =>
        PostAsync<EmailPreviewSent>($"api/ops/tenants/{tenantId}/email/preview", new { email, keys });

    public Task<ApiResult<SenderView>> SenderAsync(string tenantId) => GetAsync<SenderView>($"api/ops/tenants/{tenantId}/email/sender");

    public Task<ApiResult<SenderView>> SaveSenderAsync(string tenantId, string? address, string? name) =>
        PutAsync<SenderView>($"api/ops/tenants/{tenantId}/email/sender", new { address, name });

    public Task<ApiResult<SenderView>> TestSenderAsync(string tenantId, string? email) => PostAsync<SenderView>($"api/ops/tenants/{tenantId}/email/sender/test", new { email });

    /// <summary>Turned on only by an operator who has seen the test pass DMARC.</summary>
    public Task<ApiResult<SenderView>> SwitchSenderAsync(string tenantId, bool on) =>
        PostAsync<SenderView>($"api/ops/tenants/{tenantId}/email/sender/{(on ? "on" : "off")}", new { @checked = on });

    // ---- Operator console ------------------------------------------------------------------------------------------

    public Task<ApiResult<OperatorMe>> OperatorMeAsync() => GetAsync<OperatorMe>("api/ops/me");

    public Task<ApiResult<List<TenantRow>>> OperatorTenantsAsync() => GetAsync<List<TenantRow>>("api/ops/tenants");

    public Task<ApiResult<AlertsPage>> OperatorAlertsAsync() => GetAsync<AlertsPage>("api/ops/alerts");

    public Task<ApiResult<HealthPage>> HealthAsync() => GetAsync<HealthPage>("api/ops/health");

    public Task<ApiResult<object>> UnlockPersonAsync(Guid personId) => PostAsync<object>($"api/ops/health/people/{personId}/unlock", new { });

    public Task<ApiResult<object>> SignOutEverywhereAsync(Guid personId) => PostAsync<object>($"api/ops/health/people/{personId}/sign-out-everywhere", new { });

    /// <summary>Reads Postmark, Twilio and Stripe now rather than at the next 15 minutes.</summary>
    public Task<ApiResult<object>> RefreshServicesAsync() => PostAsync<object>("api/ops/health/refresh", new { });

    // Sales leads and onboarding (David, 30 Dec 2026).
    public Task<ApiResult<LeadsPage>> LeadsAsync() => GetAsync<LeadsPage>("api/ops/leads");

    public Task<ApiResult<LeadCount>> LeadCountAsync() => GetAsync<LeadCount>("api/ops/leads/count");

    public Task<ApiResult<LeadView>> LeadAsync(Guid id) => GetAsync<LeadView>($"api/ops/leads/{id}");

    public Task<ApiResult<object>> AddLeadAsync(NewLead lead) => PostAsync<object>("api/ops/leads", lead);

    public Task<ApiResult<object>> ChangeLeadAsync(Guid id, NewLead lead) => PutAsync<object>($"api/ops/leads/{id}", lead);

    public Task<ApiResult<object>> PlanLeadAsync(Guid id, string? text, DateOnly? on) => PutAsync<object>($"api/ops/leads/{id}/next-step", new { text, on });

    public Task<ApiResult<object>> MoveLeadAsync(Guid id, string stage, string? reason) => PostAsync<object>($"api/ops/leads/{id}/stage", new { stage, reason });

    public Task<ApiResult<object>> NoteLeadAsync(Guid id, string? text) => PostAsync<object>($"api/ops/leads/{id}/notes", new { text });

    public Task<ApiResult<object>> SaveLeadAlertsAsync(string? mobile, string? email) => PutAsync<object>("api/ops/leads/alerts", new { mobile, email });

    public Task<ApiResult<object>> TestLeadAlertsAsync() => PostAsync<object>("api/ops/leads/alerts/test", new { });

    // The support inbox (David, 8 Dec 2026).
    public Task<ApiResult<SupportList>> SupportInboxAsync(string tab) => GetAsync<SupportList>($"api/ops/inbox?tab={tab}");

    public Task<ApiResult<SupportCount>> SupportCountAsync() => GetAsync<SupportCount>("api/ops/inbox/count");

    public Task<ApiResult<SupportThread>> SupportThreadAsync(Guid id) => GetAsync<SupportThread>($"api/ops/inbox/{id}");

    public Task<ApiResult<object>> SendSupportReplyAsync(Guid id, string text, int seen, string? textHtml = null) =>
        PostAsync<object>($"api/ops/inbox/{id}/send", new { text, seen, textHtml });

    public Task<ApiResult<object>> RedraftSupportAsync(Guid id, string? note) => PostAsync<object>($"api/ops/inbox/{id}/redraft", new { note });

    /// <summary>discard, close, reopen, spam or not-spam.</summary>
    public Task<ApiResult<object>> SupportActionAsync(Guid id, string action) => PostAsync<object>($"api/ops/inbox/{id}/{action}", new { });

    public Task<ApiResult<SupportFactSheet>> SupportFactSheetAsync() => GetAsync<SupportFactSheet>("api/ops/inbox/fact-sheet");

    public Task<ApiResult<object>> SaveSupportFactSheetAsync(string text) => PutAsync<object>("api/ops/inbox/fact-sheet", new { text });

    public Task<ApiResult<object>> ContactPaddocksideAsync(string subject, string message) => PostAsync<object>("api/account/contact-paddockside", new { subject, message });

    public Task<ApiResult<object>> SaveHealthSettingsAsync(HealthSettings settings) => PutAsync<object>("api/ops/health/settings", settings);

    public Task<ApiResult<object>> ReactivatePostmarkAsync(string email, string stream) => PostAsync<object>("api/ops/health/postmark/reactivate", new { email, stream });

    /// <summary>Makes sure Stripe has Paddockside's products, prices, GST rate and billing page.</summary>
    public Task<ApiResult<StripeSetUp>> SetUpStripeAsync() => PostAsync<StripeSetUp>("api/ops/billing/setup", new { });

    public Task<ApiResult<AlertsChecked>> CheckAlertsAsync() => PostAsync<AlertsChecked>("api/ops/alerts/check", new { });

    public Task<ApiResult<object>> DismissAlertAsync(Guid tenantId, Guid id) => PostAsync<object>($"api/ops/alerts/{tenantId}/{id}/dismiss", new { });

    public Task<ApiResult<PlanView>> SetPlanAsync(Guid id, string plan, string billing, int? customEmailAllowance, decimal? customMonthlyPrice, string? note) =>
        PutAsync<PlanView>($"api/ops/tenants/{id}/plan", new { plan, billing, customEmailAllowance, customMonthlyPrice, note });

    public Task<ApiResult<CardOptions>> CardOptionsAsync(Guid id) => GetAsync<CardOptions>($"api/ops/tenants/{id}/card");

    public Task<ApiResult<CardAsked>> AskForCardAsync(Guid id, string plan, string billing, string email) =>
        PostAsync<CardAsked>($"api/ops/tenants/{id}/card", new { plan, billing, email });

    public Task<ApiResult<object>> SetTrialAsync(Guid id, DateOnly? endsOn, bool direct = false) =>
        PutAsync<object>($"api/ops/tenants/{id}/trial", new { endsOn, direct });

    public Task<ApiResult<LeavingPage>> LeavingAsync() => GetAsync<LeavingPage>("api/ops/leaving");

    public Task<ApiResult<object>> CloseBusinessAsync(Guid id, string name) => PostAsync<object>($"api/ops/tenants/{id}/close", new { name });

    public Task<ApiResult<object>> ReopenBusinessAsync(Guid id) => PostAsync<object>($"api/ops/tenants/{id}/reopen", new { });

    public Task<ApiResult<TenantRenamed>> RenameTenantAsync(Guid id, string name) =>
        PostAsync<TenantRenamed>($"api/ops/tenants/{id}/name", new { name });

    public Task<ApiResult<TenantCreated>> CreateTenantAsync(string name, string? slug, string adminEmail, bool holdInvitations, Guid? leadId = null) =>
        PostAsync<TenantCreated>("api/ops/tenants", new { name, slug, adminEmail, leadId, holdInvitations });

    public Task<ApiResult<OperatorsPage>> OperatorsAsync() => GetAsync<OperatorsPage>("api/ops/operators");

    public Task<ApiResult<TenantCreated>> InviteOperatorAsync(string email) => PostAsync<TenantCreated>("api/ops/operators/invitations", new { email });

    // ---- Members and joining -----------------------------------------------------------------------------------

    public Task<ApiResult<MembersPage>> MembersAsync() => GetAsync<MembersPage>("api/members");

    public Task<ApiResult<Invited>> InviteAsync(string name, string email, string role) => PostAsync<Invited>("api/members/invitations", new { name, email, role });

    public Task<ApiResult<object>> RenameMemberAsync(Guid membershipId, string name) => PostAsync<object>($"api/members/{membershipId}/name", new { name });

    public Task<ApiResult<object>> RevokeInvitationAsync(Guid id) => PostAsync<object>($"api/members/invitations/{id}/revoke", new { });

    public Task<ApiResult<object>> ChangeRoleAsync(Guid membershipId, string role) => PostAsync<object>($"api/members/{membershipId}/role", new { role });

    public Task<ApiResult<object>> SuspendAsync(Guid membershipId) => PostAsync<object>($"api/members/{membershipId}/suspend", new { });

    public Task<ApiResult<object>> ReactivateAsync(Guid membershipId) => PostAsync<object>($"api/members/{membershipId}/reactivate", new { });

    public Task<ApiResult<JoinDetails>> InspectInvitationAsync(string token) => PostAsync<JoinDetails>("api/join/inspect", new { token });

    public Task<ApiResult<NextStep>> AcceptInvitationAsync(string token, string password) => PostAsync<NextStep>("api/join/accept", new { token, password });

    public Task<ApiResult<object>> ForgotPasswordAsync(string email) => PostAsync<object>("api/auth/forgot-password", new { email });

    public Task<ApiResult<object>> CheckResetLinkAsync(string token) => PostAsync<object>("api/auth/reset-password/check", new { token });

    public Task<ApiResult<object>> ResetPasswordAsync(string token, string password) => PostAsync<object>("api/auth/reset-password", new { token, password });

    // ---- Owner sign-in and portal --------------------------------------------------------------------------------

    public Task<ApiResult<object>> RequestEmailLinkAsync(string email, string? returnPath) =>
        PostAsync<object>("api/client-auth/email", new { email, returnPath });

    public Task<ApiResult<object>> RequestSmsCodeAsync(string mobile, string? returnPath) =>
        PostAsync<object>("api/client-auth/sms", new { mobile, returnPath });

    public Task<ApiResult<SignedIn>> SubmitClientCodeAsync(string code) => PostAsync<SignedIn>("api/client-auth/code", new { code });

    /// <summary>Redeems a link; a used or expired one says why and where it was going.</summary>
    public async Task<LinkOutcome> RedeemLinkAsync(string token)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/client-auth/link") { Content = JsonContent.Create(new { token }) };
            request.Headers.Add(RequestHeader, "1");
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode) return new LinkOutcome((await response.Content.ReadFromJsonAsync<SignedIn>())!.Destination, null, null);
            var problem = await response.Content.ReadFromJsonAsync<LinkProblem>();
            return new LinkOutcome(null, problem?.Title ?? "That link didn't work. Ask for a new one below.", problem?.ReturnPath);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException)
        {
            return new LinkOutcome(null, "We could not reach Paddockside. Check your connection and try again.", null);
        }
    }

    public Task<ApiResult<OwnerSession>> OwnerSessionAsync() => GetAsync<OwnerSession>("api/my/session");

    public Task<ApiResult<object>> SwitchTenantAsync(Guid tenantId) => PostAsync<object>("api/my/tenant", new { tenantId });

    public Task<ApiResult<List<OwnerHorse>>> MyHorsesAsync() => GetAsync<List<OwnerHorse>>("api/my/horses");

    public Task<ApiResult<List<EventSummary>>> MyHorseEventsAsync(Guid horseId) => GetAsync<List<EventSummary>>($"api/my/horses/{horseId}/events");

    public Task<ApiResult<List<MyInvitation>>> MyInvitationsAsync() => GetAsync<List<MyInvitation>>("api/my/social");

    public Task<ApiResult<MyInvitationPage>> MyInvitationAsync(Guid id) => GetAsync<MyInvitationPage>($"api/my/social/{id}");

    public Task<ApiResult<MyInvitationPage>> AnswerInvitationAsync(Guid id, string answer, int places, string? note) =>
        PostAsync<MyInvitationPage>($"api/my/social/{id}/answer", new { answer, places, note });

    public Task<ApiResult<List<OwnerUpdate>>> MyUpdatesAsync() => GetAsync<List<OwnerUpdate>>("api/my/updates");

    public Task<ApiResult<OwnerEventPage>> MyEventAsync(Guid id) => GetAsync<OwnerEventPage>($"api/my/events/{id}");

    public Task<ApiResult<OwnerReply>> ReplyAsync(Guid itemId, string body) => PostAsync<OwnerReply>($"api/my/items/{itemId}/replies", new { body });

    public Task<ApiResult<OwnerPrompt>> AnswerAsync(Guid itemId, string value) => PostAsync<OwnerPrompt>($"api/my/items/{itemId}/answer", new { value });

    public Task<ApiResult<object>> MarkEventSeenAsync(Guid eventId) => PostAsync<object>($"api/my/events/{eventId}/seen", new { });

    public Task<ApiResult<Contacted>> ContactAboutEventAsync(Guid eventId, string body) => PostAsync<Contacted>($"api/my/events/{eventId}/contact", new { body });

    public Task<ApiResult<NotificationsPage>> MyNotificationsAsync() => GetAsync<NotificationsPage>("api/my/notifications");

    public Task<ApiResult<object>> SetNotificationAsync(string category, string channel, bool enabled) =>
        PutAsync<object>("api/my/notifications", new { category, channel, enabled });

    private sealed record LinkProblem(string? Title, string? ReturnPath);

    private async Task<ApiResult<T>> GetAsync<T>(string path)
    {
        try
        {
            return await ReadAsync<T>(await http.GetAsync(path));
        }
        catch (HttpRequestException)
        {
            return Unreachable<T>();
        }
    }

    private Task<ApiResult<T>> PostAsync<T>(string path, object body) => SendAsync<T>(HttpMethod.Post, path, body);

    private Task<ApiResult<T>> PutAsync<T>(string path, object body) => SendAsync<T>(HttpMethod.Put, path, body);

    private async Task<ApiResult<T>> SendAsync<T>(HttpMethod method, string path, object body)
    {
        try
        {
            using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
            request.Headers.Add(RequestHeader, "1");
            return await ReadAsync<T>(await http.SendAsync(request));
        }
        catch (HttpRequestException)
        {
            return Unreachable<T>();
        }
    }

    /// <summary>As SendAsync, with a body that isn't JSON: an upload form.</summary>
    private async Task<ApiResult<T>> SendContentAsync<T>(HttpMethod method, string path, HttpContent content)
    {
        try
        {
            using var request = new HttpRequestMessage(method, path) { Content = content };
            request.Headers.Add(RequestHeader, "1");
            return await ReadAsync<T>(await http.SendAsync(request));
        }
        catch (HttpRequestException)
        {
            return Unreachable<T>();
        }
    }

    private static async Task<ApiResult<T>> ReadAsync<T>(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            // 202 and 204 carry no body.
            var empty = response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.Accepted || response.Content.Headers.ContentLength == 0;
            var value = empty ? default : await response.Content.ReadFromJsonAsync<T>();
            return new ApiResult<T>(value, null, response.StatusCode);
        }

        var problem = response.Content.Headers.ContentType?.MediaType == "application/problem+json"
            ? await response.Content.ReadFromJsonAsync<Problem>()
            : null;
        var message = problem?.Title ?? response.StatusCode switch
        {
            HttpStatusCode.TooManyRequests => "Too many attempts. Wait a minute, then try again.",
            HttpStatusCode.Unauthorized => "Please sign in.",
            HttpStatusCode.Forbidden => "Your account does not have access to this.",
            HttpStatusCode.NotFound => "That could not be found. It may have been removed, or the link is wrong.",
            _ => "Something went wrong. Try again in a moment.",
        };
        return new ApiResult<T>(default, message, response.StatusCode);
    }

    private static ApiResult<T> Unreachable<T>() =>
        new(default, "We could not reach Paddockside. Check your connection and try again.", HttpStatusCode.ServiceUnavailable);

    private sealed record Problem(string? Title);
}
