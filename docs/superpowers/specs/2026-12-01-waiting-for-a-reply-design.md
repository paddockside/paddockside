# Waiting for a reply, at a glance — design

David, 1 Dec 2026: "very hard to see where the latest action is" on the Horses and Social lists. Decided: clients only;
highlighted for 72 hours, then greyed; it stays marked inside the event until answered; what we send doesn't count.

- **Horses:** a client's message (reply to an update, owners' portal message, email placed on the horse) waits until staff send
  something on the same event (or the horse, if none) that reaches that client afterwards, or click **No reply needed**.
  Answers to questions ("My answer: 2") and messages from non-clients (trainers, vets) don't wait. Client = the Clients page rule.
- **Social:** replies to invitations and guest messages not yet answered or set aside (existing MailoutReply.HandledAt).
- **Lists:** a row with a fresh one (newest under 72 hours) gets an amber strip and background, a bold amber line
  ("2 waiting for a reply · Sam Example, today, 3:15 pm · Randwick, Race 6") linking to the event, and goes to the top, newest
  first. Older: a small grey line, row in its usual place. Horses gains a "Waiting for a reply" filter.
- **Event page:** "Waiting for a reply" under the message, with **No reply needed** (Coordinator and up).

Approaches considered: explicit "answered" flag set only by a button (more clicks, forgets replies sent the normal way);
inferring from later sends (chosen) plus a button for the ones that need nothing.
