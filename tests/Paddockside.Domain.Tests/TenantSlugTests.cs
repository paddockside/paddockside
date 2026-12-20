namespace Paddockside.Domain.Tests;

/// <summary>Support inbox (David, 8 Dec 2026): a business can't take a short name that would collide with Paddockside's own addresses.</summary>
public sealed class TenantSlugTests
{
    [Theory]
    [InlineData("Support", null)]
    [InlineData("X", "ops")]
    [InlineData("Paddockside", null)]
    [InlineData("X", "IN")]
    public void Reserved_short_names_are_refused(string name, string? slug) =>
        Assert.Throws<DomainException>(() => new Tenant(name, slug));

    [Fact]
    public void A_name_that_only_starts_with_a_reserved_word_is_fine() =>
        Assert.Equal("supportstables", new Tenant("Support Stables").Slug);

    [Fact]
    public void Changing_to_a_reserved_short_name_is_refused() =>
        Assert.Throws<DomainException>(() => new Tenant("Laurel Oak").SetBranding("admin", null, null));

    [Fact]
    public void The_reserved_list_is_the_designs() =>
        Assert.True(new[] { "support", "ops", "admin", "www", "app", "mail", "in", "help", "billing", "paddockside" }.All(Tenant.IsReservedSlug));
}
