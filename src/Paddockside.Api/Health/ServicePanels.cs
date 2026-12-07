using System.Globalization;
using Paddockside.Api.Billing;
using Paddockside.Api.Formatting;
using Paddockside.Infrastructure.Identity;

namespace Paddockside.Api.Health;

public sealed record Figure(string Label, string Value, string? Note = null);

public sealed record LinkOut(string Label, string Url);

public sealed record TrendPoint(string Day, decimal Value);

public sealed record TableRow(IReadOnlyList<string> Cells, string? Url = null);

public sealed record SuppressedRow(string Email, string Reason, string Stream, string StreamId, string When, bool CanReactivate, bool IsAlertAddress);

/// <summary>One service on the Health page: its level and one line of meaning first, then the figures behind it.</summary>
public sealed record ServicePanel(string Name, string Level, string Reason, string? Checked, string? Error,
    IReadOnlyList<Figure> Figures, IReadOnlyList<string> Notes, string? TrendLabel, IReadOnlyList<TrendPoint> Trend,
    IReadOnlyList<string> TableHead, IReadOnlyList<TableRow> Table, IReadOnlyList<SuppressedRow> Suppressed, IReadOnlyList<LinkOut> Links);

/// <summary>A service's latest reading: the last good value, and the error if the latest try failed.</summary>
public sealed record Reading<T>(T? Value, string? Error, DateTimeOffset At) where T : class;

/// <summary>
/// Builds the Postmark, Twilio and Stripe panels from the latest readings (Health and status, part 2) and says what deserves a
/// warning. Pure: no network, no database; the collector and the page both use it.
/// </summary>
public static class ServicePanels
{
    /// <summary>The warning kinds the service checks own (cleared when no longer found).</summary>
    public static readonly string[] Kinds =
    [
        "PostmarkPlan", "PostmarkBounces", "PostmarkComplaints", "PostmarkAlertAddress", "TwilioBalance",
        "AzureBudget", "AzureLoad", "AzureCertificate", "AzureExceptions", "SoftwareSupport", "SoftwarePackages",
    ];

    public sealed record Month(DateTimeOffset Start, DateTimeOffset End, DateTimeOffset Now)
    {
        public double Elapsed => Math.Max(1, (Now - Start).TotalDays);

        public double Length => (End - Start).TotalDays;

        public string EndName => End.AddDays(-1).ToString("d MMM", CultureInfo.InvariantCulture);

        public string Key => Start.ToString("yyyy-MM", CultureInfo.InvariantCulture);
    }

    public static Month MonthOf(DateTimeOffset now)
    {
        var sydney = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");
        var local = TimeZoneInfo.ConvertTime(now, sydney);
        var first = new DateTime(local.Year, local.Month, 1);
        var next = first.AddMonths(1);
        return new Month(new DateTimeOffset(first, sydney.GetUtcOffset(first)), new DateTimeOffset(next, sydney.GetUtcOffset(next)), now);
    }

    // Postmark ------------------------------------------------------------------------------------------------------------

    public static (ServicePanel Panel, List<AlertFound> Found) Postmark(Reading<PostmarkReading>? reading, bool configured, HealthSettings plan,
        string? alertAddress, Month month)
    {
        var found = new List<AlertFound>();
        var links = new List<LinkOut> { new("Postmark", "https://account.postmarkapp.com/servers"), new("Billing", "https://account.postmarkapp.com/billing") };
        if (!configured) return (Empty("Postmark", "amber", "Not set up: there's no Postmark server token", links), found);
        if (reading?.Value is not { } r) return (Empty("Postmark", reading is null ? "later" : "amber", reading?.Error ?? "Not checked yet", links, reading is null ? null : Words.Recently(reading.At, month.Now), reading?.Error), found);

        var sent = r.Sent;
        var bounced = r.Streams.Sum(s => s.Bounced);
        var complaints = r.Streams.Sum(s => s.SpamComplaints);
        var forecast = (int)Math.Round(sent / month.Elapsed * month.Length);
        decimal Spend(int emails) => plan.PostmarkPlanUsd + Math.Max(0, emails - plan.PostmarkPlanEmails) / 1000m * plan.PostmarkOverPer1000Usd;
        var bounceRate = sent > 0 ? (decimal)bounced / sent : 0;
        var complaintRate = sent > 0 ? (decimal)complaints / sent : 0;
        var levels = new List<(string Level, string Reason)>();

        if (sent > plan.PostmarkPlanEmails)
            Raise("red", "PostmarkPlan", $"Postmark:Plan:{month.Key}", $"Past the Postmark plan: {N(sent)} of {N(plan.PostmarkPlanEmails)} emails",
                "Postmark past its plan",
                $"{N(sent)} emails sent this month, over the plan's {N(plan.PostmarkPlanEmails)}. Extra emails cost US${plan.PostmarkOverPer1000Usd:0.00} per 1,000: " +
                $"US${Spend(sent):0.00} so far, about US${Spend(forecast):0.00} by {month.EndName}. A bigger plan may be cheaper: Postmark's billing page.");
        else if (forecast > plan.PostmarkPlanEmails)
            Raise("amber", "PostmarkPlan", $"Postmark:Plan:{month.Key}", $"On course to pass the plan: about {N(forecast)} of {N(plan.PostmarkPlanEmails)} emails",
                "Postmark on course to pass its plan",
                $"{N(sent)} emails so far this month; at this rate about {N(forecast)} by {month.EndName}, over the plan's {N(plan.PostmarkPlanEmails)} " +
                $"(about US${Spend(forecast):0.00} instead of US${plan.PostmarkPlanUsd:0.00}).");
        else if (sent >= plan.PostmarkPlanEmails * 0.8)
            levels.Add(("amber", $"{N(sent)} of {N(plan.PostmarkPlanEmails)} emails used"));

        if (sent >= 200 && bounceRate >= 0.05m)
            Raise(bounceRate >= 0.08m ? "red" : "amber", "PostmarkBounces", $"Postmark:Bounces:{month.Key}", $"Bounces at {P(bounceRate)} (Postmark's limit is 10%)",
                "Postmark bounces running high",
                $"{N(bounced)} of {N(sent)} emails bounced this month ({P(bounceRate)}). Postmark reviews accounts over 10%. Look for an old list in a recent mailout.");
        if (sent >= 200 && complaintRate >= 0.0005m)
            Raise(complaintRate >= 0.0008m ? "red" : "amber", "PostmarkComplaints", $"Postmark:Complaints:{month.Key}",
                $"Spam complaints at {P(complaintRate, 2)} (Postmark's limit is 0.1%)", "Postmark spam complaints running high",
                $"{N(complaints)} spam complaints from {N(sent)} emails this month ({P(complaintRate, 2)}). Postmark reviews accounts over 0.1%.");

        var alertSuppressed = alertAddress is null ? null : r.Suppressed.FirstOrDefault(s => string.Equals(s.Email, alertAddress, StringComparison.OrdinalIgnoreCase));
        if (alertSuppressed is not null)
            Raise("red", "PostmarkAlertAddress", $"Postmark:AlertAddress:{alertSuppressed.Email.ToLowerInvariant()}",
                $"Postmark won't deliver your warning emails to {alertSuppressed.Email}", "Warning emails aren't arriving",
                $"Postmark has suppressed {alertSuppressed.Email} ({ReasonLabel(alertSuppressed.Reason).ToLowerInvariant()}), so operator warnings to it are dropped. " +
                (alertSuppressed.Reason == "SpamComplaint" ? "Postmark won't reactivate a spam complaint: set Ops__AlertTo to another address."
                    : "Reactivate it on the Health page, under Postmark."));

        void Raise(string level, string kind, string key, string reason, string title, string detail)
        {
            levels.Add((level, reason));
            found.Add(new AlertFound(kind, key, title, detail, IsCondition: true));
        }

        var worst = levels.OrderBy(l => Rank(l.Level)).FirstOrDefault();
        var level = worst.Level ?? "green";
        var reasonLine = worst.Reason ?? $"On track: {N(sent)} of {N(plan.PostmarkPlanEmails)} emails, US${Spend(sent):0.00} this month";
        if (reading.Error is not null && level == "green") (level, reasonLine) = ("amber", $"Showing the last reading: {reading.Error}");

        var figures = new List<Figure>
        {
            new("Sent this month", N(sent), $"of {N(plan.PostmarkPlanEmails)} ({P(plan.PostmarkPlanEmails > 0 ? (decimal)sent / plan.PostmarkPlanEmails : 0)})"),
            new($"Forecast to {month.EndName}", N(forecast), $"about US${Spend(forecast):0.00}"),
            new("Bounces", P(bounceRate), $"{N(bounced)} emails; limit 10%"),
            new("Spam complaints", P(complaintRate, 2), $"{N(complaints)}; limit 0.1%"),
            new("Suppressed", N(r.Suppressed.Count), "addresses Postmark won't send to"),
        };
        var streams = r.Streams.Select(s => $"{StreamLabel(s.Id)}: {N(s.Sent)} sent, {N(s.Bounced)} bounced").ToList();
        var days = r.Days.Where(d => d.Day > DateOnly.FromDateTime(month.Now.UtcDateTime).AddDays(-30))
            .Select(d => new TrendPoint(d.Day.ToString("d MMM", CultureInfo.InvariantCulture), d.Sent)).ToList();
        var suppressed = r.Suppressed
            .OrderByDescending(s => string.Equals(s.Email, alertAddress, StringComparison.OrdinalIgnoreCase)).ThenByDescending(s => s.At)
            .Take(50)
            .Select(s => new SuppressedRow(s.Email, ReasonLabel(s.Reason), StreamLabel(s.Stream), s.Stream, s.At is { } at ? Words.Day(at, month.Now) : "",
                s.Reason != "SpamComplaint", string.Equals(s.Email, alertAddress, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        return (new ServicePanel("Postmark", level, reasonLine, Words.Recently(reading.At, month.Now), reading.Error, figures, streams,
            "Emails sent a day, last 30 days", days, [], [], suppressed, links), found);
    }

    public static string ReasonLabel(string reason) => reason switch
    {
        "HardBounce" => "Hard bounce",
        "SpamComplaint" => "Spam complaint",
        "ManualSuppression" => "Unsubscribed or suppressed by hand",
        _ => reason,
    };

    private static string StreamLabel(string id) => id switch
    {
        "outbound" => "Transactional",
        "broadcast" or "broadcasts" => "Mailouts",
        _ => id,
    };

    // Twilio --------------------------------------------------------------------------------------------------------------

    public static (ServicePanel Panel, List<AlertFound> Found) Twilio(Reading<TwilioReading>? reading, bool configured, bool hasNumber, HealthSettings plan,
        IReadOnlyList<ServiceSnapshot> history, Month month)
    {
        var found = new List<AlertFound>();
        var links = new List<LinkOut>
        {
            new("Top up", "https://console.twilio.com/us1/billing/manage-billing/billing-overview"),
            new("Usage", "https://console.twilio.com/us1/monitor/usage"),
        };
        if (!configured) return (Empty("Twilio", "amber", "Not set up: there are no Twilio keys", links), found);
        if (reading?.Value is not { } r) return (Empty("Twilio", reading is null ? "later" : "amber", reading?.Error ?? "Not checked yet", links, reading is null ? null : Words.Recently(reading.At, month.Now), reading?.Error), found);

        var money = Money(r.Currency);
        var perDay = r.SpentThisMonth / (decimal)month.Elapsed;
        var runway = r.Balance is { } b && perDay > 0 ? (int?)Math.Floor(b / perDay) : null;
        var (level, reason) = ("green", r.Balance is { } bal ? $"{money}{bal:0.00} left, {money}{r.SpentThisMonth:0.00} spent this month" : $"{money}{r.SpentThisMonth:0.00} spent this month");

        if (r.Balance is <= 0)
        {
            (level, reason) = ("red", "The Twilio balance is used up: texts will fail");
            found.Add(new AlertFound("TwilioBalance", "Twilio:Balance", "Twilio's balance is used up",
                $"Twilio's balance is {money}{r.Balance:0.00}. Texts (owner codes and updates) will fail until it's topped up.", IsCondition: true));
        }
        else if (runway is { } days && days < plan.TwilioWarnDays)
        {
            (level, reason) = (days < 3 ? "red" : "amber", $"The balance lasts about {days} day{(days == 1 ? "" : "s")} at this month's rate");
            found.Add(new AlertFound("TwilioBalance", "Twilio:Balance", "Twilio's balance is running low",
                $"{money}{r.Balance:0.00} left; this month's texts cost about {money}{perDay:0.00} a day, so it lasts about {days} days. Top up in Twilio.",
                IsCondition: true));
        }
        else if (!hasNumber) (level, reason) = ("amber", "Waiting for the number's approval: no texts can go yet");

        if (reading.Error is not null && level == "green") (level, reason) = ("amber", $"Showing the last reading: {reading.Error}");

        var figures = new List<Figure>
        {
            new("Balance", r.Balance is { } x ? $"{money}{x:0.00}" : "Not shown", runway is { } rd ? $"about {rd} days at this rate" : null),
            new("Spent this month", $"{money}{r.SpentThisMonth:0.00}", $"about {money}{perDay * (decimal)month.Length:0.00} by {month.EndName}"),
        };
        figures.AddRange(r.ThisMonth.Select(u => new Figure(u.Label, N((int)u.Count), u.Price > 0 ? $"{money}{u.Price:0.00}" : null)));
        var notes = hasNumber ? new List<string>() : ["The texting number is waiting for Twilio's compliance approval."];
        var trend = history.Where(h => h.Balance is not null).Select(h => new TrendPoint(h.Day.ToString("d MMM", CultureInfo.InvariantCulture), h.Balance!.Value)).ToList();
        return (new ServicePanel("Twilio", level, reason, Words.Recently(reading.At, month.Now), reading.Error, figures, notes,
            trend.Count > 1 ? "Balance, last 30 days" : null, trend, [], [], [], links), found);
    }

    // Stripe --------------------------------------------------------------------------------------------------------------

    public static ServicePanel Stripe(Reading<StripeOverview>? reading, bool configured, IReadOnlyList<ServiceSnapshot> history, Month month)
    {
        if (!configured) return Empty("Stripe", "amber", "Not set up: there are no Stripe keys", [new("Stripe", "https://dashboard.stripe.com")]);
        if (reading?.Value is not { } r) return Empty("Stripe", reading is null ? "later" : "amber", reading?.Error ?? "Not checked yet", [new("Stripe", "https://dashboard.stripe.com")], reading is null ? null : Words.Recently(reading.At, month.Now), reading?.Error);

        var dashboard = r.Live ? "https://dashboard.stripe.com" : "https://dashboard.stripe.com/test";
        var money = Money(r.Currency);
        var paying = r.Subscriptions.Where(s => s.Status is "active" or "past_due").ToList();
        var mrr = Mrr(r);
        var trials = r.Subscriptions.Where(s => s.Status == "trialing").ToList();
        var ending = trials.Count(s => s.TrialEnd is { } t && t <= month.Now.AddDays(7));
        var failed = r.Subscriptions.Count(s => s.Status is "past_due" or "unpaid");
        var mode = r.Live ? "" : "Test mode: ";

        var (level, reason) = failed > 0
            ? ("amber", $"{mode}{failed} payment{(failed == 1 ? "" : "s")} failed; Stripe is retrying")
            : ("green", $"{mode}{money}{mrr:N0} a month from {paying.Count} business{(paying.Count == 1 ? "" : "es")}, {trials.Count} on trial");
        if (reading.Error is not null && level == "green") (level, reason) = ("amber", $"Showing the last reading: {reading.Error}");

        var figures = new List<Figure>
        {
            new("Monthly revenue", $"{money}{mrr:N0}", "yearly plans as a twelfth, before GST"),
            new("Paying", N(paying.Count)),
            new("On trial", N(trials.Count), ending > 0 ? $"{ending} ending this week" : null),
            new("Payment failed", N(failed)),
            new("Charged this month", $"{money}{r.ChargedThisMonth:N2}"),
            new("Stripe's fees", $"{money}{r.FeesThisMonth:N2}"),
            new("Paid out", $"{money}{r.PaidOutThisMonth:N2}", "to the bank this month"),
        };
        var rows = r.Subscriptions
            .OrderBy(s => s.Status switch { "past_due" or "unpaid" => 0, "trialing" => 1, "active" => 2, _ => 3 }).ThenBy(s => s.Customer)
            .Select(s => new TableRow(
                [s.Customer ?? s.CustomerId, StatusLabel(s.Status), PlanLabel(s.PriceKey), $"{money}{s.Amount:N0} a {s.Interval}",
                    s.TrialEnd is { } t && s.Status == "trialing" ? Words.Day(t, month.Now) : ""],
                $"{dashboard}/customers/{s.CustomerId}"))
            .ToList();
        var notes = r.Live ? new List<string>() : ["Stripe is in test mode: no real money moves until the live keys go in."];
        var trend = history.Select(h => new TrendPoint(h.Day.ToString("d MMM", CultureInfo.InvariantCulture), h.Spend)).ToList();
        return new ServicePanel("Stripe", level, reason, Words.Recently(reading.At, month.Now), reading.Error, figures, notes,
            trend.Count > 1 ? "Monthly revenue, last 30 days" : null, trend, ["Business", "Status", "Plan", "Price", "Trial ends"], rows,
            [], [new("Stripe", dashboard), new("Subscriptions", $"{dashboard}/subscriptions")]);
    }

    public static decimal Mrr(StripeOverview r) =>
        r.Subscriptions.Where(s => s.Status is "active" or "past_due").Sum(s => s.Interval == "year" ? s.Amount / 12 : s.Amount);

    private static string StatusLabel(string status) => status switch
    {
        "trialing" => "Free trial",
        "active" => "Paying",
        "past_due" => "Payment failed",
        "unpaid" => "Unpaid",
        "canceled" => "Cancelled",
        "incomplete" or "incomplete_expired" => "Didn't finish signing up",
        _ => status,
    };

    private static string PlanLabel(string? key) => StripeGateway.FromPriceKey(key) is { } p ? $"{p.Plan}, {p.Billing.ToString().ToLowerInvariant()}" : key ?? "";

    // Azure ---------------------------------------------------------------------------------------------------------------

    public static (ServicePanel Panel, List<AlertFound> Found) Azure(Reading<AzureCost>? costs, Reading<AzureHealth>? health, bool configured,
        HealthSettings plan, Month month)
    {
        var found = new List<AlertFound>();
        var links = new List<LinkOut>
        {
            new("Cost analysis", "https://portal.azure.com/#view/Microsoft_Azure_CostManagement/Menu/~/costanalysis"),
            new("Resource group", "https://portal.azure.com/#browse/resourcegroups"),
        };
        if (!configured) return (Empty("Azure", "later", "Read on the live site only", links), found);
        if (costs?.Value is null && health?.Value is null)
            return (Empty("Azure", costs is null && health is null ? "later" : "amber", costs?.Error ?? health?.Error ?? "Not checked yet", links), found);

        var levels = new List<(string Level, string Reason)>();
        void Raise(string level, string kind, string key, string reason, string title, string detail)
        {
            levels.Add((level, reason));
            found.Add(new AlertFound(kind, key, title, detail, IsCondition: true));
        }

        var figures = new List<Figure>();
        var notes = new List<string>();
        var trend = new List<TrendPoint>();
        var table = new List<TableRow>();
        var green = "";

        if (costs?.Value is { } c)
        {
            var money = Money(c.Currency);
            // Azure's figures run about a day behind, so the rate is over the days already counted.
            var counted = Math.Max(1, month.Elapsed - 1);
            var forecast = c.MonthToDate / (decimal)counted * (decimal)month.Length;
            if (c.MonthToDate > plan.AzureBudgetAud)
                Raise("red", "AzureBudget", $"Azure:Budget:{month.Key}", $"Past the Azure budget: {money}{c.MonthToDate:N2} of {money}{plan.AzureBudgetAud:N0}",
                    "Azure past its budget", $"Azure has cost {money}{c.MonthToDate:N2} this month, over the {money}{plan.AzureBudgetAud:N0} budget. See Cost analysis for what grew.");
            else if (forecast > plan.AzureBudgetAud)
                Raise("amber", "AzureBudget", $"Azure:Budget:{month.Key}", $"On course to pass the budget: about {money}{forecast:N0} of {money}{plan.AzureBudgetAud:N0}",
                    "Azure on course to pass its budget",
                    $"{money}{c.MonthToDate:N2} so far this month; at this rate about {money}{forecast:N2} by {month.EndName}, over the {money}{plan.AzureBudgetAud:N0} budget.");
            green = $"{money}{c.MonthToDate:N2} this month, about {money}{forecast:N0} by {month.EndName} (budget {money}{plan.AzureBudgetAud:N0})";
            figures.Add(new("Spent this month", $"{money}{c.MonthToDate:N2}", "Azure runs about a day behind"));
            figures.Add(new($"Forecast to {month.EndName}", $"{money}{forecast:N0}", $"budget {money}{plan.AzureBudgetAud:N0}"));
            table.AddRange(c.ByService.Select(s => new TableRow([s.Service, $"{money}{s.Cost:N2}"])));
            trend.AddRange(c.Daily.Select(d => new TrendPoint(d.Day.ToString("d MMM", CultureInfo.InvariantCulture), Math.Round(d.Cost, 2))));
            if (costs.Error is not null) notes.Add($"Costs from {Words.Recently(costs.At, month.Now)}: {costs.Error}");
        }
        else if (costs?.Error is { } costError) notes.Add($"Costs not read yet: {costError}");

        if (health?.Value is { } h)
        {
            string Pct(double? v) => v is { } x ? $"{x:0}%" : "–";
            if (h.CpuBusiestHour >= 80)
                Raise("amber", "AzureLoad", "Azure:Load:Cpu", $"The web server was busy: {Pct(h.CpuBusiestHour)} in its busiest hour", "The web server is working hard",
                    $"CPU averaged {Pct(h.CpuAverage)} over 24 hours and {Pct(h.CpuBusiestHour)} in the busiest hour. If it stays there, pages slow down: a bigger plan may be needed (that's a spend: yours to decide).");
            if (h.MemoryBusiestHour >= 90)
                Raise("amber", "AzureLoad", "Azure:Load:Memory", $"The web server's memory is nearly full ({Pct(h.MemoryBusiestHour)})", "The web server is short of memory",
                    $"Memory averaged {Pct(h.MemoryAverage)} over 24 hours and {Pct(h.MemoryBusiestHour)} in the busiest hour.");
            if (h.DatabaseBusiestHour >= 80)
                Raise("amber", "AzureLoad", "Azure:Load:Database", $"The database was busy: {Pct(h.DatabaseBusiestHour)} in its busiest hour", "The database is working hard",
                    $"Database load averaged {Pct(h.DatabaseAverage)} over 24 hours and {Pct(h.DatabaseBusiestHour)} in the busiest hour.");
            if (h.DatabaseSizeUsed >= 80)
                Raise(h.DatabaseSizeUsed >= 95 ? "red" : "amber", "AzureLoad", "Azure:Load:Size", $"The database is {Pct(h.DatabaseSizeUsed)} full", "The database is filling up",
                    $"The database has used {Pct(h.DatabaseSizeUsed)} of its space.");
            if (h.ExceptionsBusiestHour > 20)
                Raise("amber", "AzureExceptions", $"Azure:Exceptions:{DateOnly.FromDateTime(month.Now.UtcDateTime):yyyy-MM-dd}",
                    $"{h.ExceptionsBusiestHour} errors in one hour", "The app is throwing errors",
                    $"{N((int)h.Exceptions)} errors in the last 24 hours, {h.ExceptionsBusiestHour} in the worst hour. Application Insights has the details.");
            foreach (var (host, expires) in h.Certificates)
            {
                var days = (int)Math.Floor((expires - month.Now).TotalDays);
                if (days < 21)
                    Raise(days < 7 ? "red" : "amber", "AzureCertificate", $"Azure:Certificate:{host}", $"The certificate for {host} runs out in {Math.Max(0, days)} days",
                        "A certificate is about to run out",
                        $"{host}'s certificate runs out {Words.Day(expires, month.Now)}. Azure renews it by itself; if it hasn't, check the custom domain in the web app.");
            }

            figures.Add(new("Web server CPU", Pct(h.CpuAverage), $"busiest hour {Pct(h.CpuBusiestHour)}"));
            figures.Add(new("Web server memory", Pct(h.MemoryAverage), $"busiest hour {Pct(h.MemoryBusiestHour)}"));
            figures.Add(new("Database load", Pct(h.DatabaseAverage), $"busiest hour {Pct(h.DatabaseBusiestHour)}"));
            figures.Add(new("Database space used", Pct(h.DatabaseSizeUsed)));
            figures.Add(new("Requests, 24 hours", N((int)h.Requests), h.AverageResponseMs is { } ms ? $"{ms:0} ms on average" : null));
            figures.Add(new("Errors, 24 hours", N((int)h.Exceptions), $"{N((int)h.Failed)} requests refused or not found"));
            notes.AddRange(h.Certificates.Select(x => $"Certificate for {x.Host}: runs out {Words.Day(x.Expires, month.Now)} (Azure renews it)."));
            if (health.Error is not null) notes.Add($"Measurements from {Words.Recently(health.At, month.Now)}: {health.Error}");
        }
        else if (health?.Error is { } healthError) notes.Add($"Measurements not read yet: {healthError}");

        var worst = levels.OrderBy(l => Rank(l.Level)).FirstOrDefault();
        var (level, reason) = worst.Level is null ? ("green", green.Length > 0 ? green : "Running normally") : worst;
        var latest = new[] { costs?.At, health?.At }.Where(t => t is not null).Max();
        return (new ServicePanel("Azure", level, reason, latest is { } at ? Words.Recently(at, month.Now) : null, null, figures, notes,
            trend.Count > 1 ? "Azure cost a day, last 30 days" : null, trend, table.Count > 0 ? ["Service", "This month"] : [], table, [], links), found);
    }

    // Software ------------------------------------------------------------------------------------------------------------

    public static (ServicePanel Panel, List<AlertFound> Found) Software(Version runtime, BuildReport? report, Month month)
    {
        var found = new List<AlertFound>();
        var today = DateOnly.FromDateTime(month.Now.UtcDateTime);
        var ends = SoftwareReport.SupportEnds.TryGetValue(runtime.Major, out var e) ? e : (DateOnly?)null;
        var levels = new List<(string Level, string Reason)>();

        if (ends is { } end && end <= today)
        {
            levels.Add(("red", $".NET {runtime.Major} is out of support (ended {end:MMM yyyy}): upgrade to .NET {NextLts(runtime.Major)}"));
            found.Add(new AlertFound("SoftwareSupport", $"Software:Support:{runtime.Major}", $".NET {runtime.Major} is out of support",
                $"Microsoft stopped fixing .NET {runtime.Major} on {end:d MMMM yyyy}, so new security holes in it won't be fixed. Paddockside needs moving to .NET {NextLts(runtime.Major)}.",
                IsCondition: true));
        }
        else if (ends is { } soon && soon <= today.AddDays(120))
            levels.Add(("amber", $".NET {runtime.Major} support ends {soon:d MMM yyyy}: plan the upgrade"));

        var holes = report?.Vulnerable ?? [];
        if (holes.Count > 0)
        {
            var serious = holes.Any(h => h.Severity is "High" or "Critical");
            levels.Add((serious ? "red" : "amber", $"{holes.Count} package{(holes.Count == 1 ? " has" : "s have")} a known security hole"));
            found.Add(new AlertFound("SoftwarePackages", $"Software:Packages:{report!.Build}", "A package has a known security hole",
                string.Join("; ", holes.Select(h => $"{h.Package} {h.Version} ({h.Severity})")) + ". Updating it is a build job.", IsCondition: true));
        }

        if (report is null) levels.Add(("amber", "No build report: the next deploy writes one"));

        var worst = levels.OrderBy(l => Rank(l.Level)).FirstOrDefault();
        var (level, reason) = worst.Level is null ? ("green", $".NET {runtime.Major} is supported; no known security holes in the packages") : worst;
        var figures = new List<Figure>
        {
            new(".NET", runtime.ToString(3), ends is { } x ? (x <= today ? $"support ended {x:d MMM yyyy}" : $"supported until {x:d MMM yyyy}") : null),
            new("Packages with a known hole", N(holes.Count), report is null ? "not checked yet" : $"checked at the build {report.Build} deploy"),
        };
        if (report?.Sdk is { } sdk) figures.Add(new("Built with SDK", sdk, report.Made is { } made ? Words.Day(made, month.Now) : null));
        var rows = holes.Select(h => new TableRow([h.Package, h.Version ?? "", h.Severity], h.Advisory)).ToList();
        return (new ServicePanel("Software", level, reason, null, null, figures,
            ["The deploy checks every package for known security holes and stops on a high or critical one."],
            null, [], rows.Count > 0 ? ["Package", "Version", "Severity"] : [], rows, [],
            [new("support dates", "https://dotnet.microsoft.com/platform/support/policy/dotnet-core")]), found);
    }

    private static int NextLts(int major) => major < 10 ? 10 : major % 2 == 0 ? major + 2 : major + 1;

    // Shared --------------------------------------------------------------------------------------------------------------

    private static ServicePanel Empty(string name, string level, string reason, IReadOnlyList<LinkOut> links, string? checkedAt = null, string? error = null) =>
        new(name, level, reason, checkedAt, error, [], [], null, [], [], [], [], links);

    public static int Rank(string level) => level switch { "red" => 0, "amber" => 1, "green" => 2, _ => 3 };

    private static string N(int n) => n.ToString("N0", CultureInfo.InvariantCulture);

    private static string P(decimal rate, int places = 1) => (rate * 100).ToString($"0.{new string('#', places)}", CultureInfo.InvariantCulture) + "%";

    public static string Money(string currency) => currency.ToUpperInvariant() switch
    {
        "USD" => "US$",
        "AUD" => "A$",
        "NZD" => "NZ$",
        var other => other + " ",
    };
}
