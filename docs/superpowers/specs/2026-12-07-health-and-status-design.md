# Health and status: design (7 Dec 2026)

## Why

Paddockside is about to take paying businesses. David runs it alone and wants one place that says, in seconds, whether everything
is healthy, what it is costing, what is coming, and what needs him; and lets him fix the safe things there. Today he finds out
from logs I read for him, or from a service's own dashboard, or not at all (the Postmark alert address was suppressed for days
before a test sign-up showed it).

## Goals

- A **Health** tab in the operator console (app.paddockside.com.au/ops), phone-first like the rest of the app.
- One status strip: People, Security, Postmark, Azure, Twilio, Stripe, Software, each green, amber or red, with its reason.
- Per service: usage this month, spend this month, forecast to month end, limits, warnings, and fix buttons where safe.
- Anything red or amber also becomes an operator warning (the existing Needs attention list and email), once.
- Close the security gap found while designing: nothing records failed sign-ins and nothing stops guessing.

## Non-goals

- Anthropic (AI summary) costs: David doesn't need them now. A link to the Anthropic console only.
- Any button that spends money or changes a paid plan (top-ups, upgrades, retrying a customer's payment). Those are links to
  the service, for David.
- Writing to Azure: the app gets read-only access. No restart button (the one-step deploy and the portal cover that).
- Support inbox (next project).

## Anti-goals

- A wall of numbers. Each panel leads with its one line of meaning ("On track: 3,100 of 10,000 emails, US$15 this month").
- Waking or loading the database: collectors are cheap and scheduled; the page reads a cache.
- Showing any secret. Key Vault keys stay names only.

## Decisions David made (5 to 7 Dec 2026)

- Two homes: this lives in the operator console; the project page links to it.
- Azure: yes, read-only access for the app to its own costs and measurements.
- Postmark plan: Basic, 10,000 emails a month for US$15, then US$1.80 per 1,000. (Postmark has no billing interface, so spend is
  worked out from volume and these numbers, which are editable on the page.)
- No Anthropic costs for now.
- Spending authority stays with David.

## Approaches considered

1. **Collect on a schedule into a cache, page reads the cache (chosen).** Background collectors call each service every 15
   minutes (Azure costs every 6 hours: the data only updates a few times a day and the API is rate-limited), keep the latest
   in memory and a daily snapshot in the database for trends. The page is instant; a Refresh button reruns them.
2. Call every service live when the page opens: simplest, but slow (Azure cost queries take seconds), rate-limited, and nothing
   watches when the page is closed, so no warnings.
3. Azure Monitor dashboards and alerts: covers Azure only, not Postmark, Twilio, Stripe or people; another place to look.

## The design

### Access David grants (two commands, read-only)
- **Cost Management Reader** on the paddockside-dev subscription for the web app's own identity (spend and forecast).
- **Monitoring Reader** on rg-paddockside-dev for the same identity (CPU, memory, database load and size, service health,
  Application Insights queries, certificate expiry). Both read-only.

### People (new recording)
- **Online now:** anyone with a request in the last 5 minutes, kept in memory (one server), by kind: staff, owners, operators,
  and by business.
- **Last active** stored per staff member and per owner, written at most once every 15 minutes per person (cheap).
- Panel: online now; active today and in the last 7 days; businesses by status (trial, paying, payment failed, cancelled),
  trials ending within 7 days; staff and owner counts per business.

### Security (new recording)
- **Sign-in log** (identity database): every staff, owner and operator sign-in attempt with when, who (or the email typed),
  outcome (signed in, wrong password, wrong code, unknown email, locked, suspended), IP address and browser. Kept 90 days.
- **Lockout:** the existing lockout is kept unchanged (David, 7 Dec 2026): staff and operators lock for 15 minutes after 5 wrong
  tries; owner codes allow 5 tries per code, bound to the browser; sign-in requests are limited to 10 a minute per address.
  This build adds visibility (the log, warnings, Unlock), not a new lock.
- Warnings: a person locked out; one IP failing across 5 or more accounts in an hour (password spraying); an operator signing
  in from a new IP; emergency access used; a suspended person trying to sign in; rate limits hit more than 50 times in an hour.
- Fixes: unlock a person; sign a person out everywhere (ends their sessions and remembered devices); links to suspend (Staff page).
- The usage-policy warnings already built (allowance, spikes, bounces, spam complaints, cold lists, sender refused) show here too.

### Postmark
- From the Postmark API with the existing server token: emails sent this month (all streams), bounces, spam complaints,
  bounce and complaint rates against Postmark's limits (10% bounce, 0.1% complaints), and the suppression lists.
- Spend: US$15 plan + US$1.80 per 1,000 over 10,000, forecast from the daily rate. Amber at 80% of the plan, red past it.
- Fix: reactivate a suppressed address (not spam complaints, which Postmark won't allow), e.g. today's Ops alert address.

### Azure
- Cost Management: this month's spend by service, forecast to month end (in the subscription's currency), against a monthly
  budget David sets on the page (start at A$80).
- Health: web app and database availability (Resource Health); web app CPU and memory, database load (DTU) and size, last 24
  hours; requests, failure rate, slow requests and exceptions from Application Insights; certificate expiry for app. and www.
- Amber/red: forecast over budget; CPU or database load over 80% for an hour; database size over 80%; certificate within 21
  days; a service not available; more than 20 exceptions in an hour.

### Twilio
- Balance and this month's usage and cost by kind (texts out, texts in, number rental) with the existing keys; the number's
  compliance status if the API exposes it; amber when the balance would run out within 14 days at this month's rate.
- Link: Twilio's top-up page (money stays with David).

### Stripe
- Subscriptions by status, monthly recurring revenue (yearly plans counted as a twelfth), trials ending within 7 days, failed
  payments, Stripe's fees and payouts this month, test or live mode shown plainly.
- Links: each customer in the Stripe dashboard.

### Software
- The deploy script writes a build report into each package: .NET version, and any package with a known security hole
  (`dotnet list package --vulnerable --include-transitive`). The deploy stops on a high or critical one.
- The Health tab shows the report and compares the .NET version against Microsoft's support dates: red now, because .NET 9's
  support ended in November 2026. Upgrading to .NET 10 becomes its own job.
- GitHub's free Dependabot alerts are turned on by David for email notice between deploys.

### Snapshots and trends
- One row per service per day (the day's key numbers) so each panel can show this month against last, and a 30-day line.

## Build order (each deployed on its own)

1. **Sign-in log (existing lockout kept), people online/last active**, and the Health tab with People and Security.
2. **Postmark, Twilio, Stripe** collectors and panels, the editable plan and budget numbers, Postmark reactivate.
3. **Azure** (after David grants access) and **Software** (build report in the deploy), warnings for everything.

## Left to the builder

Exact table and class names, the collector schedule plumbing, the look (frontend-design, within the console's existing style),
thresholds' exact wording.
