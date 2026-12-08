# Support inbox: design (8 Dec 2026)

## Why

Paddockside is about to take paying businesses and David runs it alone. Support mail, website enquiries and the app's own
warnings arrive in different places (a Titan mailbox, an enquiry email, a suppressed alert address) and he reads all of it
himself. He wants one place in the operator console where it all lands, sorted, with the simple ones already answered in
draft, so his time goes on the messages that need him.

## Goals

- Everything for Paddockside's support arrives in a **Support** inbox in the operator console (app.paddockside.com.au/ops):
  - email to **support@paddockside.com.au** (its own Titan mailbox, which the app reads);
  - **website enquiries** (the form on www), stored directly rather than emailed;
  - **help requests from inside the app** (a "Contact Paddockside" form for staff);
  - Paddockside's own **operator warnings**, which now also go to support@ (David: "all emails to support@").
- Each new conversation is **sorted by AI** (Haiku 5.5, as the summary emails use): what kind of message, how urgent, a
  one-line summary, and whether it is simple.
- Simple ones get a **draft reply** written from an editable fact sheet. **Nothing is sent without David** (one-click
  approval, David 8 Dec 2026): he reads the draft, edits it if he wants, and presses Send.
- The rest are marked **Needs you**, with the AI's reason.
- Replies go out from the console and come back into the same conversation.

## Non-goals

- Sending without approval. Later, kinds of question David trusts (pricing, say) can be switched to send by themselves; not
  in this build.
- Attachments: their names are shown; the files stay in Titan (David keeps a copy there).
- A help centre or chat widget.
- Support for owners (they deal with their syndicator, not Paddockside).

## Anti-goals

- An answer leaving in David's name that he didn't see.
- Support mail mixed into any business's data, or counted against a plan.
- Warnings bouncing in a loop: the app's own mail arriving back in the inbox must be filed, not triaged or answered.
- Spam taking David's time.

## Constraints

- **paddockside.com.au mail is hosted by Titan on Crazy Domains** (MX mx1/mx2.titan.email). Titan there forwards only to
  addresses inside the domain, so forwarding to the app is out (David, 8 Dec 2026). **David buys a second Titan mailbox for
  support@** (and removes the alias he made), and the app **reads it by IMAP** (imap.titan.email, port 993, SSL) every
  2 minutes (David, 8 Dec 2026: option 1).
  - The mailbox password goes in Key Vault as **Support--ImapPassword**; David puts the value in himself. The address is the
    setting Support__Mailbox (support@paddockside.com.au). Until the password is there, collecting is off and the Support
    page says "Mailbox not connected yet".
  - The app only reads: it remembers the last message it took (by the mailbox's message number) and never deletes, moves or
    marks anything. Titan keeps every message, attachments included, so David can still read support@ in Titan's webmail.
  - On first connection it takes only mail from the last 14 days (my call), not the mailbox's whole history.
  - If the mailbox can't be read for 30 minutes (wrong password, Titan down), a warning goes on the Health board and clears
    itself when reading works again.
  - The library is MailKit (well-known, open source); the deploy's package check covers it.
- **Sending**: the app sends through Postmark from the verified domain mail.paddockside.com.au. Replies go from
  "Paddockside Support" &lt;support@mail.paddockside.com.au&gt; with Reply-To **support@paddockside.com.au**, so answers
  come back to the support@ mailbox and are collected from there.
- **Settings**: Ops__AlertTo and Site__EnquiryTo become support@paddockside.com.au (app settings in Azure; David's yes on
  this design covers the change, made with the deploy).
- The AI reads the support message and the fact sheet (sent to Anthropic, as the summary emails already do). No business's
  data goes to it.
- A business can't take a name that would collide with Paddockside's own addresses: the slugs support, ops, admin, www, app,
  mail, in, help, billing, paddockside are reserved.

## Approaches considered

1. **A support inbox of its own in the operator console (chosen, David 8 Dec 2026).** Conversations in the platform's own
   tables, AI sorting and drafting, one-click approval, enquiries stored directly.
2. Paddockside as a business using the staff workspace: reuses the messages screens, but puts support beside customer data,
   counts against plans, and has no drafting.
How mail gets in (after Titan's forwarding limit came to light):
- **A second Titan mailbox for support@, read by IMAP (chosen, David 8 Dec 2026).** The password opens support mail only.
- The existing mailbox, read by IMAP, taking only mail to support@: free, but its password would open all of David's mail.
- Publishing support@in.paddockside.com.au (straight to Postmark's inbound): free and simple, but an odd-looking address.

## The design

### Conversations
- A **conversation** has: a number (#1001 up), subject, who it's from (name, email), where it came from (email, website, app,
  Paddockside notice), the business and person when the sender is known staff, status, kind, urgency, the AI's summary and
  reason, a draft, and its messages (in and out, with time, text, and attachment names).
- **Statuses**: *Draft ready* (simple, a draft waits), *Needs you* (escalated), *Waiting on them* (answered), *Closed*,
  *Spam*, *Notice* (Paddockside's own warnings; read and close).
- **Kinds**: sales enquiry, how-to question, account or sign-in, billing, problem or bug, feedback, spam, other.
- A reply from the customer reopens its conversation (to *Needs you*, or *Draft ready* if the AI drafts again).
- **Threading**: outgoing subjects end "[Paddockside #1042]"; an incoming message joins the conversation whose number is in
  its subject, else the one its In-Reply-To or References names, else the same sender's open conversation with the same
  subject (ignoring Re:/Fwd:) from the last 30 days, else it starts a new one.
- The sender is the message's From (or its Reply-To when set). A message already taken is never taken twice (its
  Message-ID is remembered).

### Sorting and drafts (AI)
- On arrival (and on a reply), one Haiku 5.5 call with the fact sheet and the conversation so far returns: kind, urgency,
  a one-line summary, simple yes/no with a reason, and a draft when simple.
- **Simple** means the fact sheet answers it completely: prices, plans, what's included, the trial, how to sign up or sign
  in, where things are. Anything about a specific account's money, a problem, a complaint, a request to change something,
  legal, or anything the sheet doesn't cover is **Needs you**.
- Drafts are plain, warm, short, Australian English, signed "Paddockside Support"; they never promise anything the sheet
  doesn't say.
- Spam goes to *Spam*. If the AI can't be reached the conversation is *Needs you* with "Not sorted: the AI didn't answer".
- **Paddockside's own mail** (sent from our sending domains, or carrying our operator-warning marker) is filed as *Notice*
  without AI.
- David can **Write a new draft** (asks the AI again, optionally with his note: "say we'll call them"), edit, discard, or
  write his own.

### The fact sheet
- Editable on the Support page: plain text, starting with Paddockside's current facts (plans and prices by horses
  $59/$89/$129 + GST a month, yearly, extras, the 30-day trial with card, what's included, owners' portal, sign-in and the
  authenticator, how to reach support). The AI uses only this.

### The console
- **Support** in the console's top bar, with the count needing David.
- **Inbox**: tabs Needs you, Drafts ready, Waiting on them, Notices, Closed, Spam; each row: number, who (and business),
  subject, kind, the AI's one line, last message time; urgent ones marked.
- **A conversation**: the messages in order, the AI's sort (kind, urgency, reason), the draft in an editable box with
  **Send**, **Write a new draft** (with an optional note), **Discard draft**; **Close**, **Not spam**, **Reopen**. Send
  says plainly who it goes to. Sent replies show in the thread.
- **Fact sheet**: its own section on the Support page.
- Phone-first like the rest of the console.

### Website enquiries
- The form stores a conversation (source website) with the details (business, phone, horses) at the top, and the AI sorts
  it. No email is sent for it any more (it would only come back through support@).

### Help from inside the app
- Staff get **Contact Paddockside** (account menu): subject and message; it arrives as a conversation with their business
  and name, and they're told we'll reply by email.

### Warnings
- Operator warnings go to support@ (Ops__AlertTo), arrive back as *Notice*. The console and Health page already list them.
- No extra notification email (it would loop through support@, and the mail itself is in Titan for David). The console's
  Support count, and a line on the Health board when a conversation has needed David for more than a day, are the prompts.

## Build order

One build: tables, the IMAP collector, threading, AI sorting and drafting, the console pages, the website and in-app forms,
reserved slugs, settings change.

David's steps, after the deploy: buy the mailbox and move support@ to it; put its password in Key Vault as
Support--ImapPassword; restart. The Support page then shows "Connected".

## Left to the builder

Table and class names, the AI prompt's wording within the rules above, exact page layout (frontend-design, within the
console's style), how long Spam is kept (90 days, my call).
