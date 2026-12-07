using Sharp.Shared.Objects;
using Sharp.Shared.Units;
using SimpleShowName.Shared;

namespace SimpleShowName;

internal sealed class ShowNameApi(ShowNameModule module) : IShowNameApi
{
    public int ApiVersion => 1;

    public event Action<IGameClient, bool>? EnabledChanged;

    public bool IsEnabled(IGameClient client) => module.IsEnabled(client);

    public void SetEnabled(IGameClient client, bool enabled) => module.SetEnabled(client, enabled);

    public bool IsHidden(PlayerSlot target) => module.IsHidden(target);

    public void SetHidden(PlayerSlot target, bool hidden) => module.SetHidden(target, hidden);

    public void InstallFormatter(ShowNameFormatter formatter) => module.InstallFormatter(formatter);

    public void RemoveFormatter(ShowNameFormatter formatter) => module.RemoveFormatter(formatter);

    internal void RaiseEnabledChanged(IGameClient client, bool enabled) => EnabledChanged?.Invoke(client, enabled);
}
