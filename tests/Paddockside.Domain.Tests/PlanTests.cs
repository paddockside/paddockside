namespace Paddockside.Domain.Tests;

/// <summary>The plans (David, 4 Dec 2026): priced by horses, 5,000 emails a month per 15 horses, $5 per extra 1,000.</summary>
public sealed class PlanTests
{
    [Theory]
    [InlineData(0, 5_000)]
    [InlineData(1, 5_000)]
    [InlineData(15, 5_000)]
    [InlineData(16, 10_000)]
    [InlineData(30, 10_000)]
    [InlineData(50, 20_000)]
    [InlineData(51, 20_000)]
    [InlineData(61, 25_000)]
    public void The_allowance_is_5000_for_every_15_horses_rounded_up(int horses, int allowance) =>
        Assert.Equal(allowance, Plans.Allowance(horses));

    [Theory]
    [InlineData(0, PlanSize.Small)]
    [InlineData(15, PlanSize.Small)]
    [InlineData(16, PlanSize.Medium)]
    [InlineData(50, PlanSize.Medium)]
    [InlineData(51, PlanSize.Large)]
    [InlineData(400, PlanSize.Large)]
    public void The_plan_that_fits_follows_the_horse_limits(int horses, PlanSize plan) => Assert.Equal(plan, Plans.For(horses));

    [Theory]
    [InlineData(5_000, 0)]
    [InlineData(5_001, 5)]
    [InlineData(6_000, 5)]
    [InlineData(6_001, 10)]
    [InlineData(15_000, 50)]
    public void Each_1000_or_part_over_costs_5_dollars(int emails, int dollars) => Assert.Equal(dollars, Plans.ExtraCost(emails, 5_000));

    [Fact]
    public void A_business_starts_on_the_smallest_plan_monthly_and_can_be_quoted()
    {
        var tenant = new Tenant("Example Bloodstock");
        Assert.Equal((PlanSize.Small, BillingCycle.Monthly, 59m, 10_000), (tenant.Plan, tenant.Billing, tenant.MonthlyPrice, tenant.EmailAllowance(20)));

        tenant.SetPlan(PlanSize.Medium, BillingCycle.Yearly, null, null, null);
        Assert.Equal(74.17m, tenant.MonthlyPrice); // $890 a year

        tenant.SetPlan(PlanSize.Large, BillingCycle.Monthly, 60_000, 199m, "  Monthly reports to every client  ");
        Assert.Equal((60_000, 199m, "Monthly reports to every client"), (tenant.EmailAllowance(20), tenant.MonthlyPrice, tenant.PlanNote));
    }

    [Fact]
    public void A_quote_must_make_sense()
    {
        var tenant = new Tenant("Example Bloodstock");
        Assert.Throws<DomainException>(() => tenant.SetPlan(PlanSize.Small, BillingCycle.Monthly, 0, null, null));
        Assert.Throws<DomainException>(() => tenant.SetPlan(PlanSize.Small, BillingCycle.Monthly, null, -1m, null));
        Assert.Throws<DomainException>(() => tenant.SetPlan(PlanSize.Small, BillingCycle.Monthly, null, null, new string('x', 301)));
        Assert.Throws<DomainException>(() => tenant.SetPlan((PlanSize)9, BillingCycle.Monthly, null, null, null));
    }
}
