# Second email address — design (approved by David, 21 Dec 2026)

## Why
Some clients sometimes don't receive mail at their main address. A second address for the **same person** is a backup:
everything Paddockside sends them goes to both, so one failing address never means they miss it.

## Goals
- Every contact (client, owner, horse contact) can have a main email and an optional second email; staff set,
  swap or clear the second on the client page (add and edit).
- Everything sent to the contact goes to both working addresses: owner updates, staff replies, mailouts, event
  invitations and messages, mailout answers, portal invitations.
- One address bouncing marks only that address; the contact still gets mail at the other. "Email bounces" only
  when every address fails.

## Non-goals
- Sign-in codes and password emails: only the address typed (unchanged; sign-in already matches any address).
- Relenta import (one Email column). Partners as one contact (they should be separate contacts).
- Usage/billing: one email per contact (it is one send).

## Approach (my call, changed from the chat)
In chat I said "two separate copies". Building it, one email **addressed to both** (Postmark accepts several To
addresses) gives David the same result: both mailboxes get it, and Postmark still reports bounces and opens per
address (the payload names the address). Separate copies would need a second tracking row for every send in four
tables; one email keeps a single tracking row, its message id, and the reply/unsubscribe tokens unchanged.

- Domain: `Party.SecondEmail`, `Party.SetSecondEmail(string?)`, `Party.SendableEmails` (main then second, working
  only), `Party.EmailBounces` (has email, none working).
- `OutboundEmail.ToAddress` stays the main working address, a new `AlsoTo` list carries the rest;
  Postmark `To` is "Name <a>, Name <b>". Tracking rows store "a, b" (columns widened 320 → 700).
- Webhooks: a hard bounce/complaint marks the address the payload names (fallback: every stored address);
  the row is marked Bounced only if no address on it still works, otherwise it gets a note.

## Left to the builder
Copy on the client page, test names.
