using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Paddockside.Web.Services;

/// <summary>
/// "Send update", from anywhere (David, 2 Jan 2027): over the page on a desktop, a page of its own on a phone. The frame
/// shows it (UpdateDialog); pages reload what they show when it closes.
/// </summary>
public sealed class UpdateDialogs(IJSRuntime js, NavigationManager navigation)
{
    /// <summary>Where the phone layout ends: Tailwind's lg.</summary>
    private const int Desktop = 1024;

    public Guid? HorseId { get; private set; }

    public event Action? Changed;

    public event Action? Closed;

    public async Task OpenAsync(Guid horseId)
    {
        if (await js.GetValueAsync<int>("innerWidth") < Desktop)
        {
            navigation.NavigateTo($"horses/{horseId}/update");
            return;
        }

        HorseId = horseId;
        Changed?.Invoke();
    }

    public void Close()
    {
        if (HorseId is null) return;
        HorseId = null;
        Changed?.Invoke();
        Closed?.Invoke();
    }
}
