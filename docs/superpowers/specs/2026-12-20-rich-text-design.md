# Formatted text for staff messages: design

David, 20 Dec 2026. Status: draft for approval. Reviewed by a builder check; two questions settled (below).

## Why

Staff want basic formatting (bold, italic, lists, links) when they write to owners. Their users keep proforma messages in Word, with links hidden behind words ("click here", "the race replay"). Today every box is plain text: pasting from Word keeps the words but loses the links, and a link only works when the full address is written out.

## Goals

- A small editor bar (bold, italic, bulleted list, numbered list, link) on the staff boxes that write to owners and clients.
- Pasting a proforma from Word keeps bold, italic, lists, paragraphs and hidden links, and drops everything else Word brings (fonts, sizes, colours, spacing, tables, images).
- Emails and the owners' portal show the formatting; links work with their words.
- Anything that can't show formatting still reads well: texts, search, previews, reports and the AI get plain text, with a hidden link written as `words (https://…)`.
- Works on a phone.

## Non-goals (this build)

- Saved templates inside Paddockside (option B, later if staff keep pasting the same messages).
- Headings, fonts, colours, sizes, underline, tables, pictures in the text, strike-through, quotes, code.
- Formatting in internal-only boxes: client notes, social event staff notes, close reasons, the support fact sheet, Contact Paddockside, signatures.
- Changing messages already sent: they stay plain and look exactly as before.

## Anti-goals (a failure even if it "works")

- An owner's email arriving with Word's fonts, colours or odd spacing.
- Anything pasted or typed that can run script, load something from elsewhere, or link to anything but a web page or an email address.
- A text message, preview, export or AI prompt showing raw tags.

## Approaches considered

1. **Trix, storing a small allowed set of HTML (chosen by David).** Trix (MIT, from Basecamp) is a self-contained editor with good Word paste and phone support. The server cleans what it receives down to the allowed set, and keeps a plain-text copy for everything else.
2. A home-made editor on the browser's own editing: no extra file, but Word paste and phone keyboards are messy and it would break in odd cases.
3. Markdown: easy to keep safe, but converting a Word paste to it loses things, and staff sometimes see the symbols.

## The design

### Storage: plain text stays, a formatted copy beside it

Each message keeps its existing plain-text field, now written by the server from the formatted copy. A new nullable field holds the cleaned formatted copy:

| Box | Plain field (unchanged) | New formatted field |
|---|---|---|
| Event compose (messages and notes), Reply to sender, Send update, share-media caption | `StreamItem.Body` | `StreamItem.BodyHtml` |
| Race-day tickets: "Add a note to everyone told" (owner-facing; the note follows the generated ticket line) | `StreamItem.Body` | `StreamItem.BodyHtml` (the ticket line as its own paragraph, then the note) |
| New mailout, social invitation, social message | `Mailout.Body` | `Mailout.BodyHtml` |
| Answers to mailout and social replies | `MailoutAnswer.Body` | `MailoutAnswer.BodyHtml` |
| Support reply (operator console) | `SupportMessage.Text` (identity database) | `SupportMessage.TextHtml` |

Old rows have no formatted copy and render exactly as today. Every existing reader of the plain field (texts, search, snippets, summaries, reports and CSV, Today, audit excerpts, the digest, the support AI) keeps reading the plain field and needs no change. Length limits stay on the plain text, since that is what a reader sees; the formatted copy gets its own generous limit (`nvarchar(max)` on StreamItem, as its plain field; four times the plain limit elsewhere).

Two migrations: the main database and the identity database (two `ef database update` steps at deploy).

### Allowed formatting

Paragraphs, line breaks, bold, italic, bulleted and numbered lists (one level of nesting), and links whose address starts `https://`, `http://` or `mailto:`. Nothing else survives: no attributes except a link's `href`, no styles, classes, ids, images, scripts, tables or comments. A link with any other address keeps its words and loses the link. Word's empty paragraphs and `&nbsp;` padding are tidied.

The server cleans every formatted copy it receives with an allow-list HTML sanitiser (a maintained .NET package, checked by the deploy's vulnerable-package gate), then makes the plain copy from the cleaned result. The browser editor is never trusted.

### Plain text from formatting

Paragraphs become a blank line apart; line breaks become new lines; list items become `• ` (numbered lists `1. `); a link becomes `words (address)`, or just the address when the words are the address; `mailto:` links become `words (email)`. This is what texts, previews and everything else get.

### The editor

- Trix vendored under `wwwroot/lib/trix/` (script and stylesheet, pinned version), loaded only when a formatted box is on the page.
- One Blazor component `RichTextBox` (value in, formatted value out, plain-text length for the counter and limit checks) wraps Trix through a small JS module, styled with the app's tokens so it looks like the other inputs.
- Toolbar: Bold, Italic, Bulleted list, Numbered list, Link, Undo, Redo. Trix's own heading, quote, code, strike and attach buttons are hidden; dropped or pasted files are refused in the box (photos still go through the existing photo buttons).
- Pre-filled text (the AI's support draft, a previous invitation, "start from this item") goes in as plain paragraphs when there is no formatted copy.
- Send update keeps its offline outbox: the saved draft carries the formatted copy as well as the plain one.

### Showing it

- **Emails:** when a formatted copy exists, the HTML part is built from the cleaned formatting with the email's inline styles (paragraph spacing, list indents, links in the business's colour, as `LinkedParagraph` does now). The text part uses the plain copy. Bare web addresses in the text still become links, as now.
- **Owners' portal and staff views** (update cards, message threads, horse timeline, mailout and conversation views, support thread): the cleaned formatting is shown as HTML; without a formatted copy, the plain text shows as today.
- **Text messages:** the plain copy, so a hidden link arrives as `words (https://…)`.

### Greetings and sign-offs (David, 20 Dec 2026: option A)

No change. Paddockside keeps adding "Hi {first name}," and the staff sign-off or signature exactly as now, whether or not the text is formatted. A pasted proforma's own greeting or sign-off stays as pasted; staff delete it if they don't want two. No mail-merge fields are filled in: «FirstName» arrives as written. (Considered: leaving them out when the text is formatted, or warning and filling in merge fields; not chosen.)

## Left to the builder

Exact sanitiser package and settings; the JS module's shape; how the email paragraph styles map onto lists; test cases (a real Word paste with `mso-` styles and `<o:p>`, `javascript:` links, `onclick`, nested lists, empty paragraphs, a link whose words are its address); the editor's look within the existing tokens (use the frontend-design skill for the component).
