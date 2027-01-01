using static Paddockside.Domain.Tests.Stable;

namespace Paddockside.Domain.Tests;

/// <summary>The rules the entities refuse to break.</summary>
public sealed class InvariantTests
{
    [Fact]
    public void Transfer_must_pass_on_exactly_the_units_held()
    {
        var s = new Stable();
        var dee = s.Owner("Dee", 250);

        Assert.Throws<DomainException>(() =>
            s.Horse.TransferInterest(s.ActiveInterestOf(dee).Id, On(2026, 7, 1), [(s.NewParty("Eve"), 200)]));
        Assert.True(s.ActiveInterestOf(dee).IsActive);
    }

    [Fact]
    public void Interests_need_an_open_management_period()
    {
        var s = new Stable();
        s.Horse.CloseManagementPeriod(On(2027, 2, 1), "Sold");

        Assert.Throws<DomainException>(() => s.Owner("Late", 100, On(2027, 3, 1)));
        Assert.Throws<DomainException>(() => s.Horse.OpenManagementPeriod(On(2027, 1, 1)));
    }

    [Fact]
    public void Only_one_management_period_is_open_at_a_time()
    {
        var s = new Stable();
        Assert.Throws<DomainException>(() => s.Horse.OpenManagementPeriod(On(2025, 1, 1)));
    }

    [Fact]
    public void Registering_a_name_closes_the_sale_lot_name_without_losing_it()
    {
        var tenant = new Tenant("Laurel Oak Bloodstock");
        var horse = new Horse(tenant.Id, "Snitzel x Faultless '24", HorseNameKind.SaleLot, On(2025, 3, 10), "Inglis Easter Lot 212");
        horse.AddName("Snitz", HorseNameKind.StableName, On(2025, 4, 1));
        horse.AddName("Faultless Miss", HorseNameKind.Registered, On(2025, 9, 1));

        Assert.Equal("Faultless Miss", horse.Name);
        Assert.Equal("Snitzel x Faultless '24", horse.NameAt(On(2025, 6, 1)));
        Assert.Equal(3, horse.Names.Count);
        Assert.True(horse.Names.Single(n => n.Kind == HorseNameKind.StableName).IsCurrent);
    }

    [Fact]
    public void A_note_is_always_internal()
    {
        var s = new Stable();
        Assert.Throws<DomainException>(() =>
            new StreamItem(s.Horse, null, StreamItemKind.Note, StreamItemScope.Owners, StreamItemDirection.Internal, On(2025, 1, 1), "note"));
    }

    [Fact]
    public void A_stream_item_cannot_sit_on_another_horses_event()
    {
        var s = new Stable();
        var otherHorse = new Horse(s.Tenant.Id, "Other", HorseNameKind.Registered, Purchased);
        var otherEvent = new Event(otherHorse, "RaceStart", "Flemington, R4");

        Assert.Throws<DomainException>(() =>
            new StreamItem(s.Horse, otherEvent, StreamItemKind.Message, StreamItemScope.Owners, StreamItemDirection.Outbound, On(2025, 1, 1), "hi"));
    }

    [Fact]
    public void A_closed_event_reopens_when_staff_post_on_it()
    {
        var s = new Stable();
        var raceStart = new Event(s.Horse, "RaceStart", "Flemington, R4", On(2025, 11, 1));
        raceStart.Open(On(2025, 10, 20));
        raceStart.Close(On(2025, 11, 3), s.NewParty("Kate").Id);

        raceStart.RecordActivity();

        Assert.Equal(EventStatus.Open, raceStart.Status);
        Assert.Null(raceStart.ClosedAt);
    }

    [Fact]
    public void An_event_is_put_away_a_week_after_its_day_or_its_last_news_whichever_is_later()
    {
        var s = new Stable();
        var race = new Event(s.Horse, "RaceStart", "Randwick", On(2026, 11, 28));
        Assert.False(race.ShouldArchive(null, On(2027, 1, 2))); // a draft waits for staff
        race.Open(On(2026, 11, 14));

        Assert.False(race.IsOver(On(2026, 11, 28)));
        Assert.True(race.IsOver(On(2026, 11, 29)));
        Assert.False(race.ShouldArchive(On(2026, 11, 26), On(2026, 12, 4)));
        Assert.True(race.ShouldArchive(On(2026, 11, 26), On(2026, 12, 5)));
        Assert.False(race.ShouldArchive(On(2026, 12, 22), On(2026, 12, 28)));
        Assert.True(race.ShouldArchive(On(2026, 12, 22), On(2026, 12, 29)));
    }

    [Fact]
    public void An_event_with_no_day_waits_30_quiet_days_and_general_updates_is_never_put_away()
    {
        var s = new Stable();
        var spell = new Event(s.Horse, "General", "Spelling at Scone");
        spell.Open(On(2026, 11, 1));
        Assert.False(spell.ShouldArchive(null, On(2026, 11, 30)));
        Assert.True(spell.ShouldArchive(null, On(2026, 12, 1)));
        Assert.False(spell.IsOver(On(2027, 6, 1)));
        Assert.False(Event.GeneralUpdates(s.Horse, On(2026, 1, 1)).ShouldArchive(null, On(2027, 1, 1)));
    }
}
