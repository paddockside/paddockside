using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Paddockside.Domain;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Infrastructure.Sms;

/// <summary>
/// A text arriving at our number (messaging-channels.md §4.3). Matched by the sender's number to the owner, then to
/// the last text we sent them in the past seven days: the reply threads under that message, like an email reply.
/// A known owner with no recent text goes to the Pending queue; an unknown number is logged and dropped (until each
/// tenant has its own number there is no tenant to put it in). STOP ends every text to that number and START brings them back.
/// </summary>
public sealed class SmsInbox(TenantScopedDb tenants, TimeProvider clock, ILogger<SmsInbox> logger)
{
    public static readonly TimeSpan ReplyWindow = TimeSpan.FromDays(7);

    // The words Twilio acts on itself, so what we record matches what it blocks.
    private static readonly string[] StopWords = ["STOP", "STOPALL", "UNSUBSCRIBE", "CANCEL", "END", "QUIT", "REVOKE", "OPTOUT"];
    private static readonly string[] StartWords = ["START", "UNSTOP"];

    /// <summary>Handles one text. Returns the words to text back, if any (a STOP or START confirmation).</summary>
    public async Task<string?> ReceiveAsync(string from, string to, string body, string messageId, CancellationToken cancellationToken)
    {
        var number = PhoneNumbers.Normalise(from) ?? from;
        var parties = await tenants.PartiesWithContactAsync(ContactKind.Mobile, number, cancellationToken, closedToo: true);
        if (parties.Count == 0)
        {
            logger.LogWarning("A text from a number with no owner ({MessageId}); not kept.", messageId);
            return null;
        }

        var word = body.Trim().TrimEnd('.', '!').ToUpperInvariant();
        if (StopWords.Contains(word)) return await SwitchTextsAsync(parties, number, on: false, cancellationToken);
        if (StartWords.Contains(word)) return await SwitchTextsAsync(parties, number, on: true, cancellationToken);

        // STOP counts everywhere, closed businesses too, in case one comes back. A message goes to one that's still here.
        parties = await tenants.PartiesWithContactAsync(ContactKind.Mobile, number, cancellationToken);
        if (parties.Count == 0) return null;

        var now = clock.GetUtcNow();
        var latest = await tenants.LatestTextToAsync(parties.Select(p => p.PartyId).ToList(), now - ReplyWindow, cancellationToken);
        var tenantId = latest?.TenantId ?? parties[0].TenantId;
        await using var db = tenants.For(tenantId);
        if (await db.InboundMessages.AnyAsync(m => m.Provider == "Twilio" && m.ProviderMessageId == messageId, cancellationToken))
            return null; // Twilio retried a text we already have

        if (latest is { } match)
        {
            var delivery = await db.Deliveries.SingleAsync(d => d.Id == match.DeliveryId, cancellationToken);
            var message = await db.StreamItems.SingleAsync(i => i.Id == delivery.StreamItemId, cancellationToken);
            var horse = await db.Horses.SingleAsync(h => h.Id == message.HorseId, cancellationToken);
            var @event = message.EventId is { } eventId ? await db.Events.SingleAsync(e => e.Id == eventId, cancellationToken) : null;
            var party = await db.Parties.SingleAsync(p => p.Id == delivery.PartyId, cancellationToken);

            var inbound = InboundMessage.Text(tenantId, messageId, now, number, party.DisplayName, to, body);
            var reply = message.Reply(horse, @event, party.DisplayName, party.Id, "SMS", body.Trim(), now);
            inbound.Place(3, reply, null, party.Id, body.Trim(), $"Text reply from {party.DisplayName}, the latest text to this number being this message", now);
            delivery.Record(DeliveryStatus.Replied, now);
            // a closed event stays closed when something comes in (David, 10 Nov 2026); Today lists it
            db.AddRange(inbound, reply);
            await PromptAnswering.ReadFromReplyAsync(db, message, party, body, now, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }

        // A known owner, but nothing recent to answer: staff place it from the Pending queue.
        var ownerId = parties.First(c => c.TenantId == tenantId).PartyId;
        var owner = await db.Parties.SingleAsync(p => p.Id == ownerId, cancellationToken);
        var pending = InboundMessage.Text(tenantId, messageId, now, number, owner.DisplayName, to, body);
        pending.Park($"Text from {owner.DisplayName}, with no text to them in the past week to match it to", body.Trim(), owner.Id, now);
        db.InboundMessages.Add(pending);
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>
    /// STOP ends every text to this number, for every tenant it is an owner with: Twilio blocks them all, so important
    /// news goes by email instead (§4.3). START brings texts back, with the owner's choices as they left them.
    /// </summary>
    private async Task<string> SwitchTextsAsync(IReadOnlyList<(Guid TenantId, Guid PartyId, Guid? PersonId)> parties, string number, bool on, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var names = new List<string>();
        var emailable = true;
        foreach (var (tenantId, partyId, _) in parties)
        {
            await using var db = tenants.For(tenantId);
            var party = await db.Parties.SingleAsync(p => p.Id == partyId, cancellationToken);
            names.Add((await db.Tenants.SingleAsync(cancellationToken)).Name);
            emailable &= party.SendableEmails.Count > 0;
            if (on) party.StartTexts(number);
            else party.StopTexts(number, now);
            await db.SaveChangesAsync(cancellationToken);
        }

        var from = string.Join(" or ", names.Distinct());
        return on ? $"Texts from {from} are back on. Reply STOP to end them."
            : emailable ? $"You won't get any more texts from {from}. Important news, like results and acceptances, will come by email. Reply START to get texts again."
            : $"You won't get any more texts from {from}. Reply START to get them again.";
    }
}
