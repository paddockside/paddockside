namespace Paddockside.Web.Services;

/// <summary>What Create should open straight away.</summary>
public enum CreateStart { HorseEvent, Update }

/// <summary>A page asking the frame to open Create at a choice of horse (the shortcuts on Home, 29 Dec 2026).</summary>
public sealed class CreateRequests
{
    public event Action<CreateStart>? Asked;

    public void Ask(CreateStart start) => Asked?.Invoke(start);
}
