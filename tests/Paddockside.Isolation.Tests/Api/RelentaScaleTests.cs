using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Paddockside.Domain;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// A whole Relenta account in one go (David, 30 Nov 2026: 3,000 contacts and every group ticked timed out). Made-up
/// contacts in Relenta's shape: most with an email, some only a mobile, in a few hundred groups.
/// </summary>
public sealed partial class OwnerSignInTests
{
    [Fact]
    public async Task A_whole_Relenta_account_imports_in_seconds()
    {
        var seed = await SeedAsync();
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var horses = new List<string>();
        await using (var context = db.ContextFor(seed.TenantId))
        {
            for (var h = 0; h < 40; h++)
            {
                var horse = new Paddockside.Domain.Horse(seed.TenantId, $"Scale Horse {h} {suffix}", HorseNameKind.Registered, DateTimeOffset.UtcNow.AddYears(-1));
                horse.OpenManagementPeriod(DateTimeOffset.UtcNow.AddYears(-1));
                context.Add(horse);
                horses.Add(horse.Name);
            }
            await context.SaveChangesAsync();
        }

        var lists = Enumerable.Range(0, 60).Select(i => $"Social {i} {suffix}").ToList();
        var old = Enumerable.Range(0, 250).Select(i => $"Old Horse {i} {suffix}").ToList();
        var csv = new StringBuilder("First,Last,Creation date,Email,Phone,Groups\n");
        var random = new Random(7);
        for (var c = 0; c < 3000; c++)
        {
            var groups = new[] { "All contacts" }
                .Concat(Enumerable.Range(0, 4).Select(_ => random.Next(3) switch { 0 => horses[random.Next(horses.Count)], 1 => lists[random.Next(lists.Count)], _ => old[random.Next(old.Count)] }))
                .Distinct();
            var email = c % 10 == 0 ? "" : $"person{c}-{suffix}@scale.test";
            var phone = c % 10 == 0 ? $"04{random.Next(10_000_000, 99_999_999)}" : "";
            csv.Append($"\"Person\",\"{c}\",\"02-03-19\",\"{email}\",\"{phone}\",\"{string.Join(';', groups)}\"\n");
        }

        using var manager = await Api.SignedInAsync(seed.TenantId, MemberRole.Manager);
        var timer = Stopwatch.StartNew();
        var response = await manager.PostFormApiAsync("/api/imports/relenta", ImportForm(csv.ToString(), new { lists, horses }));
        timer.Stop();
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var result = (await response.Content.ReadFromJsonAsync<ImportResult>())!;
        Assert.Equal(3000, result.Added);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(30), $"Took {timer.Elapsed.TotalSeconds:0} s"); // 63 s before the fix, here; much longer on Azure
        Assert.True(result.LinkedToHorses > 1000 && result.OnLists > 1000);

        // Everything it said it did was saved: the links to horses (share to confirm) and the lists. (This business is the test's own.)
        await using var saved = db.ContextFor(seed.TenantId);
        var linked = await saved.Horses.SelectMany(h => h.Interests).CountAsync(i => i.State == InterestState.Pending);
        var listed = await saved.ClientLists.SelectMany(l => l.Members).CountAsync();
        Assert.Equal((result.LinkedToHorses, result.OnLists), (linked, listed));
        Assert.Equal(40, await saved.HoldingEntities.CountAsync(h => h.Name.EndsWith($"{suffix} Syndicate")));
    }
}
