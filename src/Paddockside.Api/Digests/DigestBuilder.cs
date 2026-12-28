using Microsoft.EntityFrameworkCore;
using Paddockside.Api.Formatting;
using Paddockside.Api.Horses;
using Paddockside.Domain;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Digests;

/// <summary>
/// What a summary email lists (David, 2 Dec 2026), from what's stored: nothing here is kept apart from the emails' own
/// turns (<see cref="DigestRun"/>). Everything is "new since the last email": a message is in the first email after it
/// came in and never again, though it stays waiting on its event until answered.
/// </summary>
public static class DigestBuilder
{
    public enum Kind
    {
        /// <summary>A client's message nobody has answered.</summary>
        Waiting,

        /// <summary>From someone tagged as the horse's trainer, vet, racing authority or a race club.</summary>
        Contact,

        /// <summary>Email the system couldn't place on a horse or client.</summary>
        Sorting,

        /// <summary>Something staff sent or set up: an update, an email to clients, invitations, a new event.</summary>
        Sent,
    }

    /// <param name="For">Whose it is, for their own email: the member of staff who sent what it replies to.</param>
    /// <param name="Path">Where it's dealt with, on the staff app ("events/…").</param>
    /// <param name="Key">For a message from someone: how its one-line summary is kept (MessageSummary).</param>
    /// <param name="Text">For a message from someone: its words, to be summarised.</param>
    /// <param name="SentId">For something sent: the message or mailout, to count who opened it.</param>
    public sealed record Item(Kind Kind, DateTimeOffset At, string Title, string Detail, string Path, Guid? For, string? Key = null, string? From = null,
        string? About = null, string? Text = null, Guid? SentId = null);

    /// <param name="Waiting">How many client messages are waiting for a reply in all, however old.</param>
    /// <param name="Sorting">How many emails are waiting to be placed in all.</param>
    public sealed record Found(IReadOnlyList<Item> Items, int Waiting, int Sorting);

    /// <summary>
    /// Everything new between <paramref name="from"/> and <paramref name="to"/>. <paramref name="staffByEmail"/> turns the
    /// address an email to clients was sent by into who sent it.
    /// </summary>
    /// <param name="incomingOnly">Only what came in (waiting, from contacts, to sort), not what the team sent: for the Home screen.</param>
    public static async Task<Found> FindAsync(PaddocksideDbContext db, DateTimeOffset from, DateTimeOffset to, IReadOnlyDictionary<string, Guid> staffByEmail,
        CancellationToken cancellationToken, bool incomingOnly = false)
    {
        var now = to;
        var items = new List<Item>();

        // Clients waiting on a horse: still waiting now, and new in this window.
        // By when it arrived here, not the date on it: an email that took a while still counts as new.
        var waiting = await WaitingReplies.ForAsync(db, null, cancellationToken);
        var waitingIds = waiting.Select(w => w.ItemId).ToList();
        var bodies = await db.StreamItems.AsNoTracking().Where(i => waitingIds.Contains(i.Id) && i.RecordedAt >= from && i.RecordedAt < to)
            .Select(i => new { i.Id, i.Body, i.Title, i.InReplyToId, i.RecordedAt }).ToDictionaryAsync(i => i.Id, cancellationToken);
        var fresh = waiting.Where(w => bodies.ContainsKey(w.ItemId)).ToList();
        var repliedTo = bodies.Values.Where(b => b.InReplyToId != null).Select(b => b.InReplyToId!.Value).Distinct().ToList();
        var senders = await db.StreamItems.AsNoTracking().Where(i => repliedTo.Contains(i.Id) && i.SentByPersonId != null)
            .ToDictionaryAsync(i => i.Id, i => i.SentByPersonId!.Value, cancellationToken);

        // Mail from trainers, vets, authorities and race clubs that came in on a horse.
        var contactsIn = await db.StreamItems.AsNoTracking()
            .Where(i => i.Direction == StreamItemDirection.Inbound && i.AuthorPartyId != null && i.RecordedAt >= from && i.RecordedAt < to)
            .Join(db.HorseContacts.AsNoTracking(), i => new { i.HorseId, PartyId = i.AuthorPartyId!.Value }, c => new { c.HorseId, c.PartyId }, (i, c) => new { Item = i, c.Role, c.To })
            .ToListAsync(cancellationToken);
        contactsIn = contactsIn.Where(x => x.To is null || x.To > x.Item.OccurredAt).GroupBy(x => x.Item.Id).Select(g => g.First()).ToList();

        // What staff sent on horses, and events opened.
        var sent = incomingOnly ? [] : await db.StreamItems.AsNoTracking()
            .Where(i => i.Direction == StreamItemDirection.Outbound && (i.Kind == StreamItemKind.Message || i.Kind == StreamItemKind.Media)
                        && i.Scope != StreamItemScope.Internal && i.RecordedAt >= from && i.RecordedAt < to)
            .ToListAsync(cancellationToken);
        var opened = incomingOnly ? [] : await db.Events.AsNoTracking().Where(e => e.OpenedAt >= from && e.OpenedAt < to && e.Status != EventStatus.Draft && !e.Standing)
            .ToListAsync(cancellationToken);

        var horseIds = fresh.Select(w => w.HorseId).Concat(contactsIn.Select(x => x.Item.HorseId)).Concat(sent.Select(i => i.HorseId)).Concat(opened.Select(e => e.HorseId))
            .Distinct().ToList();
        var horses = await db.Horses.AsNoTracking().Where(h => horseIds.Contains(h.Id)).ToDictionaryAsync(h => h.Id, h => h.Name, cancellationToken);
        var eventIds = fresh.Select(w => w.EventId).Concat(contactsIn.Select(x => x.Item.EventId)).Concat(sent.Select(i => i.EventId))
            .OfType<Guid>().Distinct().ToList();
        var events = await db.Events.AsNoTracking().Where(e => eventIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.Title, cancellationToken);
        string Horse(Guid id) => horses.GetValueOrDefault(id) ?? "A horse";
        string On(Guid horseId, Guid? eventId) => eventId is { } e && events.TryGetValue(e, out var title) ? $"{Horse(horseId)} · {title}" : Horse(horseId);
        static string Path(Guid horseId, Guid? eventId) => eventId is { } e ? $"events/{e}" : $"horses/{horseId}";

        foreach (var w in fresh)
        {
            var b = bodies[w.ItemId];
            Guid? whose = b.InReplyToId is { } r && senders.TryGetValue(r, out var person) ? person : null;
            items.Add(new Item(Kind.Waiting, b.RecordedAt, $"{w.From} on {On(w.HorseId, w.EventId)}", $"{Excerpt(b.Body ?? b.Title ?? "")}\n{Words.Recently(w.At, now)}",
                Path(w.HorseId, w.EventId), whose, $"stream:{w.ItemId}", w.From, On(w.HorseId, w.EventId), Text(b.Title, b.Body)));
        }

        // Clients' replies to emails and invitations sent to them, by the page they're answered on.
        var replies = await db.MailoutReplies.AsNoTracking().Where(r => r.HandledAt == null && r.ReceivedAt >= from && r.ReceivedAt < to)
            .Join(db.Mailouts.AsNoTracking(), r => r.MailoutId, m => m.Id, (r, m) => new { Reply = r, m.Subject, m.SocialEventId, m.SentBy })
            .ToListAsync(cancellationToken);
        var socialIds = replies.Where(r => r.SocialEventId != null).Select(r => r.SocialEventId!.Value).Distinct().ToList();
        var socials = await db.SocialEvents.AsNoTracking().Where(e => socialIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.Title, cancellationToken);
        var partyIds = replies.Select(r => r.Reply.PartyId).Distinct().ToList();
        var names = await db.Parties.AsNoTracking().Where(p => partyIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.DisplayName, cancellationToken);
        foreach (var r in replies)
        {
            var about = r.SocialEventId is { } s ? socials.GetValueOrDefault(s) ?? r.Subject : r.Subject;
            var who = names.GetValueOrDefault(r.Reply.PartyId) ?? r.Reply.FromAddress;
            items.Add(new Item(Kind.Waiting, r.Reply.ReceivedAt, $"{who} replied about {about}",
                $"{Excerpt(r.Reply.Body)}\n{Words.Recently(r.Reply.ReceivedAt, now)}",
                r.SocialEventId is { } social ? $"social/{social}#messages-heading" : $"mailouts/{r.Reply.MailoutId}",
                staffByEmail.TryGetValue(r.SentBy.Trim().ToLowerInvariant(), out var sender) ? sender : null,
                $"reply:{r.Reply.Id}", who, about, Text(r.Reply.Subject, r.Reply.Body)));
        }

        var freshIds = fresh.Select(w => w.ItemId).ToHashSet();
        foreach (var x in contactsIn.Where(x => !freshIds.Contains(x.Item.Id)))
            items.Add(new Item(Kind.Contact, x.Item.RecordedAt, $"{Role(x.Role)} {x.Item.AuthorName ?? ""} on {On(x.Item.HorseId, x.Item.EventId)}".Replace("  ", " "),
                $"{(x.Item.Title is { Length: > 0 } t ? t + ": " : "")}{Excerpt(x.Item.Body)}\n{Words.Recently(x.Item.RecordedAt, now)}",
                Path(x.Item.HorseId, x.Item.EventId), null, $"stream:{x.Item.Id}", $"{Role(x.Role)} {x.Item.AuthorName}".Trim(), On(x.Item.HorseId, x.Item.EventId),
                Text(x.Item.Title, x.Item.Body)));

        // Email nobody could place: from, subject, to the queue.
        var unplaced = await db.InboundMessages.AsNoTracking()
            .Where(m => (m.State == InboundState.Pending || m.State == InboundState.Suggested) && m.ReceivedAt >= from && m.ReceivedAt < to)
            .Select(m => new { m.FromName, m.FromAddress, m.Subject, m.ReceivedAt }).ToListAsync(cancellationToken);
        foreach (var m in unplaced)
            items.Add(new Item(Kind.Sorting, m.ReceivedAt, $"From {m.FromName ?? m.FromAddress}", $"{m.Subject ?? "(no subject)"}\n{Words.Recently(m.ReceivedAt, now)}", "inbound", null));

        // Sent by the team.
        var namedCounts = sent.ToDictionary(i => i.Id, i => i.NamedPartyIds.Count);
        foreach (var i in sent)
        {
            var who = i.Scope switch
            {
                StreamItemScope.Owners or StreamItemScope.OwnersAtTheTime => "to the owners",
                StreamItemScope.NamedParties => namedCounts[i.Id] == 1 ? "to one person" : $"to {namedCounts[i.Id]} people",
                StreamItemScope.Trainer => "to the trainer",
                _ => "",
            };
            items.Add(new Item(Kind.Sent, i.RecordedAt, $"{On(i.HorseId, i.EventId)}: {i.Title ?? Excerpt(i.Body, 60)}",
                $"Sent {who}{(i.AuthorName is { Length: > 0 } a ? $" by {a}" : "")}, {Words.Recently(i.RecordedAt, now).ToLowerInvariant()}",
                Path(i.HorseId, i.EventId), null, SentId: i.Id));
        }

        foreach (var e in opened)
            items.Add(new Item(Kind.Sent, e.OpenedAt!.Value, $"New event on {Horse(e.HorseId)}: {e.Title}",
                $"{EventTypes.Find(e.EventType).Name}{(e.KeyDate is { } k ? $", {Words.Day(k, now)}" : "")}", $"events/{e.Id}", null));

        var mailouts = incomingOnly ? [] : await db.Mailouts.AsNoTracking().Where(m => m.CreatedAt >= from && m.CreatedAt < to).ToListAsync(cancellationToken);
        var mailoutIds = mailouts.Select(m => m.Id).ToList();
        var counts = (await db.MailoutRecipients.AsNoTracking().Where(r => mailoutIds.Contains(r.MailoutId) && r.Status != MailoutRecipientStatus.Skipped)
            .GroupBy(r => r.MailoutId).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(cancellationToken)).ToDictionary(x => x.Key, x => x.Count);
        var mailoutSocials = mailouts.Where(m => m.SocialEventId != null).Select(m => m.SocialEventId!.Value).Except(socials.Keys).ToList();
        foreach (var (id, title) in await db.SocialEvents.AsNoTracking().Where(e => mailoutSocials.Contains(e.Id)).Select(e => new { e.Id, e.Title }).ToDictionaryAsync(e => e.Id, e => e.Title, cancellationToken))
            socials[id] = title;
        foreach (var m in mailouts)
        {
            var count = counts.GetValueOrDefault(m.Id);
            var people = count == 1 ? "1 person" : $"{count} people";
            items.Add(m.SocialEventId is { } s
                ? new Item(Kind.Sent, m.CreatedAt, m.IsToGuests ? $"Message to the guests of {socials.GetValueOrDefault(s) ?? m.Subject}" : $"Invitations to {socials.GetValueOrDefault(s) ?? m.Subject}",
                    $"To {people}{By(m.SentBy)}", $"social/{s}", null, SentId: m.Id)
                : new Item(Kind.Sent, m.CreatedAt, $"Email to clients: {m.Subject}", $"To {people}{By(m.SentBy)}", $"mailouts/{m.Id}", null, SentId: m.Id));
        }

        foreach (var e in incomingOnly ? [] : await db.SocialEvents.AsNoTracking().Where(e => e.CreatedAt >= from && e.CreatedAt < to).ToListAsync(cancellationToken))
            items.Add(new Item(Kind.Sent, e.CreatedAt, $"New social event: {e.Title}", Social.SocialEndpoints.When(e), $"social/{e.Id}", null));

        var allReplies = await db.MailoutReplies.CountAsync(r => r.HandledAt == null, cancellationToken);
        var allUnplaced = await db.InboundMessages.CountAsync(m => m.State == InboundState.Pending || m.State == InboundState.Suggested, cancellationToken);
        return new Found(items.OrderBy(i => i.Kind).ThenByDescending(i => i.At).ToList(), waiting.Count + allReplies, allUnplaced);
    }

    private static string Text(string? subject, string? body) => subject is { Length: > 0 } s && !(body ?? "").StartsWith(s, StringComparison.Ordinal) ? $"{s}: {body}" : body ?? "";

    private static string By(string sentBy) => string.IsNullOrWhiteSpace(sentBy) ? "" : $", sent by {sentBy}";

    private static string Role(ContactRole role) => role switch
    {
        ContactRole.Trainer => "Trainer",
        ContactRole.Vet => "Vet",
        ContactRole.Authority => "Racing authority",
        _ => "Race club",
    };

    /// <summary>The first words of a message, on one line.</summary>
    public static string Excerpt(string body, int length = 160)
    {
        var flat = string.Join(' ', body.Split((char[])['\n', '\r', '\t', ' '], StringSplitOptions.RemoveEmptyEntries));
        return flat.Length <= length ? flat : flat[..length].TrimEnd() + "…";
    }
}
