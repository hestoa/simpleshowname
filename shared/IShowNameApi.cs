using Sharp.Shared.GameEntities;
using Sharp.Shared.Objects;
using Sharp.Shared.Units;

namespace SimpleShowName.Shared;

public readonly record struct ShowNameContext(IPlayerController Viewer, IPlayerController Target, IPlayerPawn TargetPawn, bool ShowHealth);

public delegate string? ShowNameFormatter(ShowNameContext context, string text);

public interface IShowNameApi
{
    const string Identity = "SimpleShowName.Shared.IShowNameApi";

    int ApiVersion { get; }

    bool IsEnabled(IGameClient client);
    void SetEnabled(IGameClient client, bool enabled);
    bool IsHidden(PlayerSlot target);
    void SetHidden(PlayerSlot target, bool hidden);
    void InstallFormatter(ShowNameFormatter formatter);
    void RemoveFormatter(ShowNameFormatter formatter);

    event Action<IGameClient, bool>? EnabledChanged;
}
