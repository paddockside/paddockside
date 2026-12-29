using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Paddockside.Application.Messaging;
using Paddockside.Domain;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Infrastructure.Email;

/// <summary>
/// Step one of the send pipeline, inside the compose request: one delivery per recipient the access rule admits
/// now, each with its own routing token (messaging-channels.md §1.2–§1.3).
/// </summary>
public static class OutboundQueue
{
    /// <param name="channel">
    /// Staff's override, or null for "Preferred": each owner by their own choices for the message's category
    /// (messaging-channels.md §6). An override still respects an owner who switched a non-important category off.
    /// </param>
    public static async Task<IReadOnlyList<Delivery>> QueueAsync(
        PaddocksideDbContext db, Tenant tenant, Horse horse, Event? @event, StreamItem message, DeliveryChannel? channel, bool smsAvailable, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var plan = (await PlanAsync(db, tenant, horse, @event, message, channel, smsAvailable, cancellationToken)).ToDictionary(r => r.Party.Id);
        IReadOnlySet<DeliveryChannel> ChannelsFor(Guid partyId) => plan.TryGetValue(partyId, out var r) ? r.Channels : new HashSet<DeliveryChannel>();

        var deliveries = Delivery.ForOwners(tenant, horse, message, ChannelsFor, now);
        var issued = new HashSet<string>();
        // Email replies come back through a per-recipient address; a text reply is matched by the sender's number.
        foreach (var delivery in deliveries.Where(d => d.Channel == DeliveryChannel.Email))
        {
            var token = await NewUniqueTokenAsync(db, issued, cancellationToken);
            var address = RoutingAddress.ForRecipient(message, delivery.PartyId, token, now);
            delivery.AssignRoutingAddress(address);
            db.RoutingAddresses.Add(address);
        }

        db.Deliveries.AddRange(deliveries);
        return deliveries;
    }

    /// <summary>
    /// One owner and the channels a message is queued on for them. <see cref="Why"/> is set when it won't reach them: no
    /// channels at all, or only ones that will be marked not sent (an override to email for someone with no address).
    /// </summary>
    public sealed record Recipient(Party Party, IReadOnlySet<DeliveryChannel> Channels, string? Why);

    /// <summary>
    /// Who <paramref name="message"/> would go to and how, without sending anything: every current owner (the house
    /// share's holder too, who gets a copy), including those it won't reach and why ("no email address", "switched off …"), so staff can see it before it
    /// goes. The send itself uses exactly this.
    /// </summary>
    public static async Task<IReadOnlyList<Recipient>> PlanAsync(
        PaddocksideDbContext db, Tenant tenant, Horse horse, Event? @event, StreamItem message, DeliveryChannel? channel, bool smsAvailable,
        CancellationToken cancellationToken)
    {
        var category = NotificationCategories.For(message, @event);
        var audience = AccessRule.CurrentOwnerAudience(tenant, horse, message);
        var current = horse.CurrentManagementPeriod is { } period
            ? horse.Interests.Where(i => i.ManagementPeriodId == period.Id && i.IsActive).Select(i => i.PartyId).ToHashSet()
            : [];
        var ids = current.Union(audience).ToList();
        var parties = await db.Parties.Where(p => ids.Contains(p.Id)).ToListAsync(cancellationToken);
        var choices = (await db.NotificationPreferences.Where(p => ids.Contains(p.PartyId) && p.Category == category.Code).ToListAsync(cancellationToken))
            .ToLookup(p => p.PartyId);

        Recipient Plan(Party party)
        {
            var none = new HashSet<DeliveryChannel>();
            if (!audience.Contains(party.Id))
                return new(party, none, message.Scope == StreamItemScope.NamedParties ? "Not one of the owners you chose" : "Wasn't an owner on the message's date");
            var (hasEmail, hasMobile) = (party.PrimaryEmail is not null, party.CanText);
            var mine = choices[party.Id].ToList();
            if (!category.Important && NotificationCategories.Chosen(category, mine).Count == 0)
                return new(party, none, $"Has switched off \"{category.Label}\"");

            // Staff's override is queued as chosen; the dispatcher marks it not sent if there's no way to deliver it.
            IReadOnlySet<DeliveryChannel> how = channel is { } forced
                ? new HashSet<DeliveryChannel> { forced }
                : NotificationCategories.ChannelsFor(category, mine, hasEmail, hasMobile, smsAvailable);
            bool Works(DeliveryChannel c) => c switch
            {
                DeliveryChannel.Email => party.SendableEmails.Count > 0,
                DeliveryChannel.Sms => hasMobile && smsAvailable,
                _ => true, // portal only: nothing is sent, and it's on their page
            };
            if (how.Any(Works)) return new(party, how, null);
            return new(party, how, channel switch
            {
                DeliveryChannel.Sms when !smsAvailable => "Texts can't be sent yet",
                DeliveryChannel.Sms when party.TextsStopped => "They texted STOP",
                DeliveryChannel.Sms => "No mobile number",
                DeliveryChannel.Email when party.EmailBounces => "Their email address bounces",
                DeliveryChannel.Email => "No email address",
                _ when party.TextsStopped => "They texted STOP, and have no working email address",
                _ when party.EmailBounces => "Their email address bounces",
                _ when !hasEmail && !hasMobile => "No email address or mobile",
                _ => "No email address (texts can't be sent yet)",
            });
        }

        return parties.Select(Plan).ToList();
    }

    /// <summary>
    /// They texted STOP, so <paramref name="text"/> can't reach them: if the message is important it goes by email instead,
    /// unless it already has or they have no working address. Returns the email queued, if any.
    /// </summary>
    public static async Task<Delivery?> EmailInsteadAsync(PaddocksideDbContext db, Delivery text, StreamItem message, Event? @event, Party party, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (!NotificationCategories.For(message, @event).Important || party.SendableEmails.Count == 0) return null;
        if (await db.Deliveries.AnyAsync(d => d.StreamItemId == message.Id && d.PartyId == party.Id && d.Channel == DeliveryChannel.Email, cancellationToken)) return null;

        var delivery = text.ByEmailInstead(message, now);
        var address = RoutingAddress.ForRecipient(message, party.Id, await NewUniqueTokenAsync(db, new HashSet<string>(), cancellationToken), now);
        delivery.AssignRoutingAddress(address);
        db.RoutingAddresses.Add(address);
        db.Deliveries.Add(delivery);
        return delivery;
    }

    /// <summary>
    /// A staff reply to someone who wrote in: one email to them alone, with its own reply address so their answer
    /// threads back under it (messaging-channels.md §3.5).
    /// </summary>
    public static async Task<Delivery> QueueDirectAsync(PaddocksideDbContext db, StreamItem message, Party recipient, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var delivery = Delivery.ToSender(message, recipient, now);
        var address = RoutingAddress.ForRecipient(message, recipient.Id, await NewUniqueTokenAsync(db, new HashSet<string>(), cancellationToken), now);
        delivery.AssignRoutingAddress(address);
        db.RoutingAddresses.Add(address);
        db.Deliveries.Add(delivery);
        return delivery;
    }

    /// <summary>
    /// Tokens are unique across the product, so the check looks across every tenant — it asks only whether the
    /// token exists, never reads another tenant's row. The unique index is the final guarantee.
    /// </summary>
    internal static async Task<string> NewUniqueTokenAsync(PaddocksideDbContext db, ISet<string> issued, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var token = RoutingToken.New();
            if (issued.Contains(token)) continue;
            if (await db.RoutingAddresses.IgnoreQueryFilters().AnyAsync(r => r.Token == token, cancellationToken)) continue;
            issued.Add(token);
            return token;
        }

        throw new InvalidOperationException("Could not issue a unique routing token.");
    }
}

/// <summary>
/// Step two, in the background: sends queued email deliveries through the provider, tenant by tenant. Each
/// recipient is checked against the access rule again at the moment of sending, so an owner who exited after the
/// message was queued is not emailed (data-model.md DELIVERY).
/// </summary>
public sealed class EmailDispatcher(
    TenantScopedDb tenants,
    IEmailSender sender,
    TenantMailer mailer,
    OwnerEmailRenderer renderer,
    IMediaStore files,
    IOptions<EmailOptions> options,
    ClientAccess.ClientSignIn links,
    TimeProvider clock,
    ILogger<EmailDispatcher> logger)
{
    private const int BatchSize = 50;

    /// <summary>Sends what is queued; returns how many emails the provider accepted.</summary>
    public async Task<int> DispatchAsync(CancellationToken cancellationToken)
    {
        if (!sender.IsConfigured) return 0;

        var accepted = 0;
        foreach (var tenantId in await tenants.TenantsWithQueuedEmailAsync(20, cancellationToken))
            accepted += await DispatchTenantAsync(tenantId, cancellationToken);
        if (InvitationsEnabled)
            foreach (var tenantId in await tenants.TenantsWithQueuedInvitationsAsync(20, cancellationToken))
                accepted += await DispatchInvitationsAsync(tenantId, cancellationToken);
        if (MailoutsEnabled)
            foreach (var tenantId in await tenants.TenantsWithQueuedMailoutsAsync(20, cancellationToken))
                accepted += await DispatchMailoutsAsync(tenantId, cancellationToken);
        foreach (var tenantId in await tenants.TenantsWithQueuedMailoutAnswersAsync(20, cancellationToken))
            accepted += await DispatchAnswersAsync(tenantId, cancellationToken);
        return accepted;
    }

    /// <summary>Whether any email is still waiting to be sent (and has attempts left).</summary>
    public async Task<bool> HasQueuedAsync(CancellationToken cancellationToken) =>
        (await tenants.TenantsWithQueuedEmailAsync(1, cancellationToken)).Count > 0
        || (InvitationsEnabled && (await tenants.TenantsWithQueuedInvitationsAsync(1, cancellationToken)).Count > 0)
        || (await tenants.TenantsWithQueuedMailoutAnswersAsync(1, cancellationToken)).Count > 0
        || (MailoutsEnabled && (await tenants.TenantsWithQueuedMailoutsAsync(1, cancellationToken)).Count > 0);

    /// <summary>Invitations carry a portal link, so they wait until the portal address is configured.</summary>
    private bool InvitationsEnabled => options.Value.PortalBaseUrl is { Length: > 0 };

    /// <summary>Mailouts carry an unsubscribe link on the app's address, and go on the broadcast stream.</summary>
    private bool MailoutsEnabled => options.Value.PortalBaseUrl is { Length: > 0 } && sender.CanBroadcast;

    /// <summary>
    /// Sends queued mailouts, one email per recipient: their own reply address (m-{token}), so a reply comes back to
    /// the mailout, and their own unsubscribe link, in the footer and in the one-click header mail apps show
    /// (messaging-channels.md §2.1, §7). Someone who unsubscribed or whose address failed since it was queued is skipped.
    /// </summary>
    private async Task<int> DispatchMailoutsAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        await using var db = tenants.For(tenantId);
        var queued = await db.MailoutRecipients.Where(r => r.Status == MailoutRecipientStatus.Queued).OrderBy(r => r.StatusAt).Take(BatchSize).ToListAsync(cancellationToken);
        if (queued.Count == 0) return 0;

        var tenant = await db.Tenants.SingleAsync(cancellationToken);
        var mailoutIds = queued.Select(r => r.MailoutId).Distinct().ToList();
        var mailouts = await db.Mailouts.Where(m => mailoutIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, cancellationToken);
        var partyIds = queued.Select(r => r.PartyId).ToList();
        var parties = await db.Parties.Where(p => partyIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, cancellationToken);
        var attachments = await AttachmentsAsync(db, mailoutIds, cancellationToken);
        var socialIds = mailouts.Values.Where(m => m.SocialEventId != null).Select(m => m.SocialEventId!.Value).Distinct().ToList();
        var socials = await db.SocialEvents.Where(e => socialIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, cancellationToken);
        var answers = (await db.SocialAttendees.Where(a => socialIds.Contains(a.SocialEventId) && partyIds.Contains(a.PartyId)).ToListAsync(cancellationToken))
            .ToDictionary(a => (a.SocialEventId, a.PartyId), a => a.Status);

        var accepted = 0;
        foreach (var recipient in queued)
        {
            var now = clock.GetUtcNow();
            var party = parties[recipient.PartyId];
            if (party.UnsubscribedAt is not null) { recipient.Skip("Unsubscribed before it was sent", now); continue; }
            if (party.SendableEmails is not { Count: > 0 } addresses) { recipient.Skip("No working email address", now); continue; }
            var (to, also) = (addresses[0], addresses.Skip(1).ToList()); // main, then their second address in the same email
            if (attachments[recipient.MailoutId] is not { } files) { recipient.Skip("Not sent: one of its attachments couldn't be found", now); continue; }

            var unsubscribe = Unsubscribe.Link(options.Value.PortalBaseUrl!, tenant.Slug, recipient.Token);
            var replyTo = $"m-{recipient.Token}@{tenant.Slug}.{options.Value.InboundDomain}";
            var mailout = mailouts[recipient.MailoutId];
            var rsvp = mailout.SocialEventId is { } socialId && socials.TryGetValue(socialId, out var social)
                ? Invitation(social, options.Value.PortalBaseUrl!, tenant.Slug, recipient.Token) with
                {
                    // A message to guests offers the buttons only to those still to decide.
                    Buttons = !mailout.IsToGuests || answers.GetValueOrDefault((social.Id, party.Id)) is AttendeeStatus.Invited or AttendeeStatus.Maybe,
                }
                : null;
            var rendered = renderer.RenderMailout(tenant, mailout, party, unsubscribe, rsvp);
            var result = await mailer.SendAsync(tenant, new OutboundEmail(options.Value.FromAddress, Senders.For(tenant.Name), to, party.DisplayName, replyTo,
                rendered.Subject, rendered.Html, rendered.Text,
                new Dictionary<string, string> { ["tenantId"] = tenant.Id.ToString(), ["mailoutRecipientId"] = recipient.Id.ToString() },
                TrackOpens: true, Broadcast: true, AlsoTo: also,
                Headers: new Dictionary<string, string>
                {
                    ["List-Unsubscribe"] = $"<{unsubscribe}>",
                    ["List-Unsubscribe-Post"] = "List-Unsubscribe=One-Click",
                },
                Attachments: files), cancellationToken);

            if (result.Accepted) { recipient.MarkSent(EmailList.Join(addresses), result.ProviderMessageId!, now); accepted++; }
            else if (result.PermanentFailure) { recipient.Skip($"Not sent: {result.Error}", now); foreach (var a in addresses) party.MarkUndeliverable(a, now); }
        }

        // Someone an invitation never went to isn't invited: they go back to waiting for one, where staff can see it.
        var unsent = queued.Where(r => r.Status == MailoutRecipientStatus.Skipped && mailouts[r.MailoutId].SocialEventId is not null).ToList();
        if (unsent.Count > 0)
        {
            var unsentParties = unsent.Select(r => r.PartyId).ToList();
            var lines = await db.SocialAttendees.Where(a => socialIds.Contains(a.SocialEventId) && unsentParties.Contains(a.PartyId)).ToListAsync(cancellationToken);
            foreach (var line in lines)
                foreach (var r in unsent.Where(r => r.PartyId == line.PartyId)) line.InvitationNotSent(r.MailoutId);
        }

        await db.SaveChangesAsync(cancellationToken);
        return accepted;
    }

    /// <summary>
    /// Staff's answers to people who replied to a mailout or an invitation: one email each, not a mailout, so it goes to
    /// them even if they've unsubscribed (they wrote to us), threaded under theirs in their mail app, and with the mailout's
    /// own reply address so what they write next joins the conversation.
    /// </summary>
    private async Task<int> DispatchAnswersAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        await using var db = tenants.For(tenantId);
        var queued = await db.MailoutAnswers.Where(a => a.Status == MailoutRecipientStatus.Queued).OrderBy(a => a.CreatedAt).Take(BatchSize).ToListAsync(cancellationToken);
        if (queued.Count == 0) return 0;

        var tenant = await db.Tenants.SingleAsync(cancellationToken);
        var recipientIds = queued.Select(a => a.RecipientId).ToList();
        var recipients = await db.MailoutRecipients.Where(r => recipientIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, cancellationToken);
        var mailoutIds = queued.Select(a => a.MailoutId).Distinct().ToList();
        var mailouts = await db.Mailouts.Where(m => mailoutIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, cancellationToken);
        var partyIds = queued.Select(a => a.PartyId).ToList();
        var parties = await db.Parties.Where(p => partyIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, cancellationToken);
        var replyIds = queued.Select(a => a.ReplyId).ToList();
        var originals = await db.MailoutReplies.Where(r => replyIds.Contains(r.Id))
            .Join(db.InboundMessages, r => r.InboundMessageId, m => m.Id, (r, m) => new { r.Id, r.Subject, m.Headers }).ToDictionaryAsync(x => x.Id, cancellationToken);

        var accepted = 0;
        foreach (var answer in queued)
        {
            var now = clock.GetUtcNow();
            var party = parties[answer.PartyId];
            var original = originals[answer.ReplyId];
            var rendered = renderer.RenderMailoutAnswer(tenant, mailouts[answer.MailoutId], original.Subject, answer, party);
            var thread = MessageIdOf(original.Headers) is { } id ? new Dictionary<string, string> { ["In-Reply-To"] = id, ["References"] = id } : null;
            // To the address they wrote from; if that's one of theirs, their other working address too, as everything else is.
            // Written from somewhere else (a colleague's mailbox), it goes back there only.
            var theirs = party.EmailAddresses.Contains(answer.ToAddress, StringComparer.OrdinalIgnoreCase);
            var also = theirs ? party.SendableEmails.Where(a => !string.Equals(a, answer.ToAddress, StringComparison.OrdinalIgnoreCase)).ToList() : [];
            var result = await mailer.SendAsync(tenant, new OutboundEmail(options.Value.FromAddress, Senders.For(tenant.Name), answer.ToAddress, party.DisplayName,
                $"m-{recipients[answer.RecipientId].Token}@{tenant.Slug}.{options.Value.InboundDomain}", rendered.Subject, rendered.Html, rendered.Text,
                new Dictionary<string, string> { ["tenantId"] = tenant.Id.ToString(), ["mailoutAnswerId"] = answer.Id.ToString() }, Headers: thread, AlsoTo: also), cancellationToken);

            if (result.Accepted) { answer.MarkSent(result.ProviderMessageId!, now); accepted++; continue; }
            answer.RecordFailedAttempt(result.Error ?? "Not accepted", result.PermanentFailure, now);
            if (result.PermanentFailure) foreach (var a in also.Prepend(answer.ToAddress)) party.MarkUndeliverable(a, now);
        }

        await db.SaveChangesAsync(cancellationToken);
        return accepted;
    }

    /// <summary>The Message-ID of an email as it arrived, to thread an answer under it; null if it had none we can repeat.</summary>
    private static string? MessageIdOf(string headers)
    {
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(headers);
            foreach (var header in json.RootElement.EnumerateArray())
            {
                if (!string.Equals(header.GetProperty("Name").GetString(), "Message-ID", StringComparison.OrdinalIgnoreCase)) continue;
                var value = header.GetProperty("Value").GetString()?.Trim();
                return value is { Length: > 2 and < 500 } && value[0] == '<' && value[^1] == '>' && !value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ? value : null;
            }
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException)
        {
            // Not headers we can read: the answer simply starts its own thread.
        }

        return null;
    }

    /// <summary>A social event invitation's details and this recipient's own reply links (Rsvp.Link).</summary>
    internal static RsvpBlock Invitation(SocialEvent social, string baseUrl, string slug, string token)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");
        var culture = System.Globalization.CultureInfo.GetCultureInfo("en-AU");
        string Day(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, zone).ToString("dddd d MMMM yyyy", culture);
        var start = TimeZoneInfo.ConvertTime(social.StartsAt, zone);
        var when = Day(social.StartsAt) + (start.TimeOfDay == TimeSpan.Zero ? "" : $", {start.ToString("h:mm tt", culture).ToLowerInvariant()}")
                   + (social.EndsAt is { } end && Day(end) != Day(social.StartsAt) ? $" to {Day(end)}" : "");
        return new RsvpBlock(social.Title, when, social.Venue,
            Rsvp.Link(baseUrl, slug, token, "Coming"), Rsvp.Link(baseUrl, slug, token, "Maybe"), Rsvp.Link(baseUrl, slug, token, "NotComing"));
    }

    /// <summary>
    /// Each mailout's files, read once for the whole batch; null for a mailout with a file missing from storage, which is
    /// then not sent rather than sent without it.
    /// </summary>
    private async Task<Dictionary<Guid, IReadOnlyList<EmailAttachment>?>> AttachmentsAsync(PaddocksideDbContext db, List<Guid> mailoutIds, CancellationToken cancellationToken)
    {
        var rows = await db.MailoutAttachments.Where(a => a.MailoutId != null && mailoutIds.Contains(a.MailoutId.Value)).OrderBy(a => a.CreatedAt).ToListAsync(cancellationToken);
        var result = mailoutIds.ToDictionary(id => id, _ => (IReadOnlyList<EmailAttachment>?)Array.Empty<EmailAttachment>());
        foreach (var group in rows.GroupBy(a => a.MailoutId!.Value))
        {
            var read = new List<EmailAttachment>();
            foreach (var a in group)
            {
                await using var stream = await files.OpenReadAsync(a.BlobName, cancellationToken);
                if (stream is null) { logger.LogError("Mailout {MailoutId} attachment {BlobName} is missing from storage.", group.Key, a.BlobName); read = null; break; }
                using var copy = new MemoryStream();
                await stream.CopyToAsync(copy, cancellationToken);
                read.Add(new EmailAttachment(a.FileName, a.ContentType, copy.ToArray()));
            }

            result[group.Key] = read;
        }

        return result;
    }

    private async Task<int> DispatchTenantAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        await using var db = tenants.For(tenantId);
        var tenant = await db.Tenants.SingleAsync(cancellationToken);

        var batch = await db.Deliveries
            .Where(d => d.Status == DeliveryStatus.Queued && d.Channel == DeliveryChannel.Email && d.Attempts < Delivery.MaxAttempts)
            .OrderBy(d => d.StatusAt)
            .Take(BatchSize)
            .ToListAsync(cancellationToken);
        if (batch.Count == 0) return 0;

        var itemIds = batch.Select(d => d.StreamItemId).Distinct().ToList();
        var items = await db.StreamItems.Where(i => itemIds.Contains(i.Id)).ToDictionaryAsync(i => i.Id, cancellationToken);
        var horseIds = items.Values.Select(i => i.HorseId).Distinct().ToList();
        var horses = await db.Horses.Include(h => h.ManagementPeriods).Include(h => h.Interests).AsSplitQuery()
            .Where(h => horseIds.Contains(h.Id)).ToDictionaryAsync(h => h.Id, cancellationToken);
        var eventIds = items.Values.Where(i => i.EventId != null).Select(i => i.EventId!.Value).Distinct().ToList();
        var events = await db.Events.Where(e => eventIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, cancellationToken);
        var partyIds = batch.Select(d => d.PartyId).Distinct().ToList();
        var parties = await db.Parties.Where(p => partyIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, cancellationToken);
        var routingIds = batch.Where(d => d.RoutingAddressId != null).Select(d => d.RoutingAddressId!.Value).ToList();
        var routing = await db.RoutingAddresses.Where(r => routingIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, cancellationToken);
        var media = await MediaAsync(db, items.Values, cancellationToken);

        var accepted = 0;
        var issued = new HashSet<string>();
        foreach (var delivery in batch)
        {
            var now = clock.GetUtcNow();
            var message = items[delivery.StreamItemId];
            var horse = horses[message.HorseId];
            var party = parties[delivery.PartyId];

            // A direct reply goes to whoever wrote in, owner or not; an owner update only to current owners.
            if (!delivery.Direct && !AccessRule.CurrentOwnerAudience(tenant, horse, message).Contains(party.Id))
            {
                delivery.Suppress("Not sent: no longer an owner when the email went out.", now);
                continue;
            }

            if (party.PrimaryEmail is null)
            {
                delivery.Suppress("Not sent: no email address on record.", now);
                continue;
            }

            if (party.SendableEmails is not { Count: > 0 } addresses)
            {
                delivery.Suppress("Not sent: this address bounced or complained before.", now, party.PrimaryEmail.Value);
                continue;
            }

            var (to, also) = (addresses[0], addresses.Skip(1).ToList()); // main, then their second address in the same email

            if (delivery.RoutingAddressId is not { } routingId || !routing.TryGetValue(routingId, out var address))
            {
                address = RoutingAddress.ForRecipient(message, party.Id, await OutboundQueue.NewUniqueTokenAsync(db, issued, cancellationToken), now);
                db.RoutingAddresses.Add(address);
                delivery.AssignRoutingAddress(address);
            }

            // Each owner's copy carries its own link: it opens this message and signs them in (identity-access.md §4.1).
            // A direct reply carries no portal link: the person who wrote in may not be an owner at all.
            var onEvent = message.EventId is { } eventId ? events.GetValueOrDefault(eventId) : null;
            RenderedEmail rendered;
            if (delivery.Direct)
            {
                rendered = renderer.RenderDirectReply(tenant, horse, onEvent, message, party);
            }
            else
            {
                var openLink = await links.IssueDeepLinkAsync(tenant.Id, party.Id, to, message.Id, message.EventId, cancellationToken);
                var portal = options.Value.PortalBaseUrl is { Length: > 0 } root ? root.TrimEnd('/') : null;
                rendered = renderer.Render(tenant, horse, onEvent, message, party, openLink, portal is null ? null : $"{portal}/my/me#notifications",
                    media.GetValueOrDefault(message.Id),
                    portal is not null && message.Prompt is not null ? AnswerByEmail.Link(portal, tenant.Slug, address.Token) : null);
            }
            var result = await mailer.SendAsync(tenant, new OutboundEmail(
                options.Value.FromAddress,
                Senders.For(tenant.Name),
                to,
                party.DisplayName,
                address.EmailAddress(tenant, options.Value.InboundDomain),
                rendered.Subject,
                rendered.Html,
                rendered.Text,
                new Dictionary<string, string> { ["tenantId"] = tenant.Id.ToString(), ["deliveryId"] = delivery.Id.ToString() },
                AlsoTo: also), cancellationToken);

            if (result.Accepted)
            {
                delivery.MarkSent(EmailList.Join(addresses), result.ProviderMessageId!, now);
                accepted++;
            }
            else
            {
                delivery.RecordFailedAttempt(result.Error ?? "Not accepted", result.PermanentFailure, now, EmailList.Join(addresses));
                if (result.PermanentFailure) foreach (var a in addresses) party.MarkUndeliverable(a, now);
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Email dispatch for tenant {TenantId}: {Accepted} of {Count} accepted.", tenantId, accepted, batch.Count);
        return accepted;
    }

    /// <summary>
    /// What each media post in the batch shows in its email (David, 25 Nov 2026): the first photo, as a small copy at an
    /// address of its own that needs no sign-in. Made once, and the same for every owner. A photo that can't be read, or
    /// a fault making the copy, never holds the email up: it goes without the picture, and the button opens the post.
    /// </summary>
    private async Task<Dictionary<Guid, EmailMedia>> MediaAsync(PaddocksideDbContext db, IEnumerable<StreamItem> items, CancellationToken cancellationToken)
    {
        var ids = items.Where(i => i.Kind == StreamItemKind.Media).Select(i => i.Id).ToList();
        var result = new Dictionary<Guid, EmailMedia>();
        if (ids.Count == 0) return result;
        foreach (var post in (await db.MediaAssets.Where(a => ids.Contains(a.StreamItemId)).OrderBy(a => a.CreatedAt).ToListAsync(cancellationToken)).GroupBy(a => a.StreamItemId))
        {
            string? url = null;
            if (options.Value.PortalBaseUrl is { Length: > 0 } root && post.FirstOrDefault(a => a.CanShowInEmail) is { } photo
                && (photo.EmailToken ?? await CopyForEmailAsync(db, photo, cancellationToken)) is { } token)
                url = $"{root.TrimEnd('/')}/photo/{photo.TenantId}/{token}.jpg";
            result[post.Key] = new EmailMedia(url, post.Select(a => a.Kind).ToList());
        }

        await db.SaveChangesAsync(cancellationToken); // the copy's address is kept even if a send below fails
        return result;
    }

    private async Task<string?> CopyForEmailAsync(PaddocksideDbContext db, MediaAsset photo, CancellationToken cancellationToken)
    {
        if (photo.EmailCopyTried || photo.Length > Media.Pictures.MaxPhotoBytes) return null;
        photo.TryEmailCopy();
        await db.SaveChangesAsync(cancellationToken); // before the file is read: see EmailCopyTried
        try
        {
            await using var original = await files.OpenReadAsync(photo.BlobName, cancellationToken);
            if (original is null) return null;
            using var read = new MemoryStream();
            await original.CopyToAsync(read, cancellationToken);
            if (Media.Pictures.ForEmail(read.ToArray()) is not { } small) return null;

            var token = MediaAsset.NewEmailToken();
            using var copy = new MemoryStream(small);
            await files.SaveAsync(MediaAsset.EmailBlobName(photo.TenantId, token), copy, "image/jpeg", cancellationToken);
            photo.PublishForEmail(token); // only once it's there to show
            return token;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Photo {AssetId} could not be copied for email; it goes without the picture.", photo.Id);
            return null;
        }
    }

    /// <summary>
    /// Sends queued owner invitations (identity-access.md §6). A reply to one goes to the horse's own inbox, so it
    /// reaches staff on that horse rather than bouncing.
    /// </summary>
    private async Task<int> DispatchInvitationsAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        await using var db = tenants.For(tenantId);
        var queued = await db.OwnerInvitations.Where(i => i.Status == OwnerInvitationStatus.Queued).OrderBy(i => i.CreatedAt).Take(BatchSize).ToListAsync(cancellationToken);
        if (queued.Count == 0) return 0;

        var tenant = await db.Tenants.SingleAsync(cancellationToken);
        var partyIds = queued.Select(i => i.PartyId).ToList();
        var parties = await db.Parties.Where(p => partyIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, cancellationToken);
        var horseIds = queued.Select(i => i.HorseId).Distinct().ToList();
        var horses = await db.Horses.Where(h => horseIds.Contains(h.Id)).ToDictionaryAsync(h => h.Id, cancellationToken);
        var inboxes = await db.RoutingAddresses.Where(r => r.Kind == RoutingAddressKind.HorseInbox && horseIds.Contains(r.HorseId)).ToListAsync(cancellationToken);

        var accepted = 0;
        foreach (var invitation in queued)
        {
            var now = clock.GetUtcNow();
            var party = parties[invitation.PartyId];
            var horse = horses[invitation.HorseId];
            if (party.PersonId is not null) { invitation.Skip("Not sent: they already sign in.", now); continue; }
            if (party.PrimaryEmail is null) { invitation.Skip("Not sent: no email address on record.", now); continue; }
            if (party.SendableEmails is not { Count: > 0 } addresses) { invitation.Skip("Not sent: this address bounced or complained before.", now); continue; }
            var (to, also) = (addresses[0], addresses.Skip(1).ToList());
            if (await links.IssueInvitationAsync(tenant.Id, party.Id, to, cancellationToken) is not { } link) continue;

            var replyTo = Inbound.HorseInboxes.Current(horse, inboxes)?.EmailAddress(tenant, options.Value.InboundDomain) ?? options.Value.FromAddress;
            var rendered = renderer.RenderInvitation(tenant, horse, party, link);
            // No open-tracking pixel on anything carrying a sign-in link: a hidden tracker there reads as phishing.
            var result = await mailer.SendAsync(tenant, new OutboundEmail(options.Value.FromAddress, Senders.For(tenant.Name), to, party.DisplayName, replyTo,
                rendered.Subject, rendered.Html, rendered.Text,
                new Dictionary<string, string> { ["tenantId"] = tenant.Id.ToString(), ["invitationId"] = invitation.Id.ToString() }, TrackOpens: false,
                AlsoTo: also), cancellationToken);

            if (result.Accepted)
            {
                invitation.MarkSent(EmailList.Join(addresses), now);
                accepted++;
            }
            else if (result.PermanentFailure)
            {
                invitation.Skip($"Not sent: {result.Error}", now);
                foreach (var a in addresses) party.MarkUndeliverable(a, now);
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return accepted;
    }
}
