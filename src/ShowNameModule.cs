using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Sharp.Modules.ClientPreferences.Shared;
using Sharp.Shared;
using Sharp.Shared.Definition;
using Sharp.Shared.Enums;
using Sharp.Shared.GameEntities;
using Sharp.Shared.Listeners;
using Sharp.Shared.Managers;
using Sharp.Shared.Objects;
using Sharp.Shared.Types;
using Sharp.Shared.Units;
using SimpleShowName.Shared;

namespace SimpleShowName;

public sealed class ShowNameModule : IModSharpModule, IGameListener, IClientListener
{
    private const string LayoutPath    = "panorama/layout/custom_game/showname/showname.xml";
    private const string PanelId       = "sn_label";
    private const string TextVar       = "sn_text";
    private const string ClassShow     = "Show";
    private const string ClassHuman    = "Human";
    private const string ClassZombie   = "Zombie";
    private const string CookieMode    = "showname.off";
    private const float  MaxDistance   = 4096f;
    private const double Interval      = 0.1;
    private const float  AimRadius     = 32f;
    private const float  AimHalfHeight = 48f;
    private const int    MaxLosChecks  = 3;
    private const long   LingerMs      = 0;
    private const long   ErrorLogMs    = 60000;

    private static readonly string[] Commands = ["showname", "sn"];

    private enum Side { None, Human, Zombie }

    private enum Mode { Always, Off, Hold }

    private struct View
    {
        public string? Text;
        public Side    Side;
        public bool    Shown;
        public int     LastTarget;
        public long    Until;
    }

    private readonly record struct Candidate(IPlayerPawn Pawn, IPlayerController Controller, Vector Center, float Along);

    private readonly record struct Camera(Vector Eye, Vector Angles, IBaseEntity Ignore1, IBaseEntity? Ignore2);

    private readonly ISharedSystem           _shared;
    private readonly IModSharp               _modSharp;
    private readonly IClientManager          _clients;
    private readonly IEntityManager          _entities;
    private readonly IPanoramaManager        _panorama;
    private readonly IPhysicsQueryManager    _traces;
    private readonly ILogger<ShowNameModule> _logger;
    private readonly ShowNameApi             _api;

    private readonly View[]                  _views      = new View[128];
    private readonly bool[]                  _hidden     = new bool[128];
    private readonly Dictionary<ulong, Mode> _modes      = [];
    private readonly HashSet<ulong>          _unsaved    = [];
    private readonly Dictionary<int, bool>   _blocks     = [];
    private readonly List<ShowNameFormatter> _formatters = [];
    private readonly List<Candidate>         _alive      = [];
    private readonly List<Candidate>         _matches    = [];
    private readonly Func<IBaseEntity, bool> _filter;

    private IModSharpModuleInterface<IClientPreference>? _cookies;
    private IDisposable?                                 _cookieListener;

    private ICustomHudLayout? _layout;
    private Camera            _camera;
    private Guid              _timer;
    private bool              _warned;
    private long              _nextError;

    public ShowNameModule(ISharedSystem sharedSystem, string dllPath, string sharpPath, Version version, IConfiguration coreConfiguration, bool hotReload)
    {
        _shared   = sharedSystem;
        _modSharp = sharedSystem.GetModSharp();
        _clients  = sharedSystem.GetClientManager();
        _entities = sharedSystem.GetEntityManager();
        _panorama = sharedSystem.GetPanoramaManager();
        _traces   = sharedSystem.GetPhysicsQueryManager();
        _logger   = sharedSystem.GetLoggerFactory().CreateLogger<ShowNameModule>();
        _api      = new ShowNameApi(this);
        _filter   = ShouldHit;
    }

    public string DisplayName   => "SimpleShowName";
    public string DisplayAuthor => "ptptptpt";

    int IGameListener.ListenerVersion    => IGameListener.ApiVersion;
    int IGameListener.ListenerPriority   => 0;
    int IClientListener.ListenerVersion  => IClientListener.ApiVersion;
    int IClientListener.ListenerPriority => 0;

    public bool Init()
    {
        _modSharp.InstallGameListener(this);
        _clients.InstallClientListener(this);

        foreach (var name in Commands)
        {
            _clients.InstallCommandCallback(name, OnToggleCommand);
        }

        return true;
    }

    public void PostInit()
    {
        _shared.GetSharpModuleManager().RegisterSharpModuleInterface<IShowNameApi>(this, IShowNameApi.Identity, _api);
        _timer = _modSharp.PushTimer(Update, Interval, GameTimerFlags.Repeatable);
    }

    public void Shutdown()
    {
        _modSharp.StopTimer(_timer);
        _modSharp.RemoveGameListener(this);
        _clients.RemoveClientListener(this);

        foreach (var name in Commands)
        {
            _clients.RemoveCommandCallback(name, OnToggleCommand);
        }

        _cookieListener?.Dispose();

        if (_layout is not null && _layout.IsValid())
        {
            _layout.Kill();
        }

        _layout = null;
    }

    public void OnAllModulesLoaded() => ResolveCookies();

    public void OnLibraryConnected(string name) => ResolveCookies();

    public void OnLibraryDisconnect(string name)
    {
        if (name.Contains("ClientPreferences", StringComparison.OrdinalIgnoreCase))
        {
            _cookieListener?.Dispose();
            _cookieListener = null;
            _cookies        = null;
        }
    }

    public void OnResourcePrecache() => _modSharp.PrecacheResource(LayoutPath);

    public void OnClientDisconnecting(IGameClient client, NetworkDisconnectionReason reason)
    {
        Hide(client.Slot, true);
        _hidden[client.Slot.AsPrimitive()] = false;

        if (GetCookies(client) is not null)
        {
            _unsaved.Remove(client.SteamId.AsPrimitive());
        }
    }

    private ECommandAction OnToggleCommand(IGameClient client, StringCommand command)
    {
        var mode = GetMode(client) switch
        {
            Mode.Always => Mode.Hold,
            Mode.Hold   => Mode.Off,
            _           => Mode.Always,
        };

        SetMode(client, mode);

        var text = mode switch
        {
            Mode.Always => "쇼네임 켜짐 (항상 표시)",
            Mode.Hold   => "쇼네임 켜짐 (F키를 누르고 있을 때만 표시)",
            _           => "쇼네임 꺼짐",
        };

        client.Print(HudPrintChannel.Chat, $" [ShowName] {text}");

        return ECommandAction.Stopped;
    }

    private Mode GetMode(IGameClient client) => _modes.GetValueOrDefault(client.SteamId.AsPrimitive(), Mode.Always);

    private void SetMode(IGameClient client, Mode mode)
    {
        var before = GetMode(client);

        if (before == mode)
        {
            return;
        }

        var id = client.SteamId.AsPrimitive();

        _modes[id] = mode;
        _unsaved.Add(id);

        if (mode != Mode.Always)
        {
            Hide(client.Slot, false);
        }

        GetCookies(client)?.SetCookie(client.SteamId, CookieMode, (long)mode);

        if ((before == Mode.Off) != (mode == Mode.Off))
        {
            _api.RaiseEnabledChanged(client, mode != Mode.Off);
        }
    }

    internal bool IsEnabled(IGameClient client) => GetMode(client) != Mode.Off;

    internal void SetEnabled(IGameClient client, bool enabled)
    {
        if (enabled != IsEnabled(client))
        {
            SetMode(client, enabled ? Mode.Always : Mode.Off);
        }
    }

    internal bool IsHidden(PlayerSlot target) => _hidden[target.AsPrimitive()];

    internal void SetHidden(PlayerSlot target, bool hidden) => _hidden[target.AsPrimitive()] = hidden;

    internal void InstallFormatter(ShowNameFormatter formatter) => _formatters.Add(formatter);

    internal void RemoveFormatter(ShowNameFormatter formatter) => _formatters.Remove(formatter);

    private void ResolveCookies()
    {
        if (_cookies?.Instance is not null)
        {
            return;
        }

        _cookies = _shared.GetSharpModuleManager().GetOptionalSharpModuleInterface<IClientPreference>(IClientPreference.Identity);

        if (_cookies?.Instance is not { } cp)
        {
            return;
        }

        _cookieListener?.Dispose();
        _cookieListener = cp.ListenOnLoad(LoadCookie);

        try
        {
            foreach (var c in _clients.GetGameClients())
            {
                LoadCookie(c);
            }
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void LoadCookie(IGameClient client)
    {
        if (GetCookies(client) is not { } cp)
        {
            return;
        }

        var id     = client.SteamId.AsPrimitive();
        var cookie = cp.GetCookie(client.SteamId, CookieMode);
        var stored = (cookie is { Type: CookieValueType.Number } ? cookie.GetNumber() : 0) switch
        {
            1 => Mode.Off,
            2 => Mode.Hold,
            _ => Mode.Always,
        };

        if (!_unsaved.Contains(id))
        {
            _modes[id] = stored;

            return;
        }

        var mode = GetMode(client);

        if (mode != stored)
        {
            cp.SetCookie(client.SteamId, CookieMode, (long)mode);
        }
    }

    private IClientPreference? GetCookies(IGameClient client) => !client.IsFakeClient && client.SteamId.IsValidUserId() && _cookies?.Instance is { } cp && cp.IsLoaded(client.SteamId) ? cp : null;

    private ICustomHudLayout? Layout()
    {
        if (_layout is not null && _layout.IsValid())
        {
            return _layout;
        }

        Array.Clear(_views);
        _layout = _panorama.CreateLayout(LayoutPath, "showname_hud");

        if (_layout is null && !_warned)
        {
            _warned = true;
            _logger.LogWarning("custom_hud_layout '{Layout}' could not be created", LayoutPath);
        }

        return _layout;
    }

    private void Update()
    {
        try
        {
            Think();
        }
        catch (Exception e)
        {
            var now = Environment.TickCount64;

            if (now >= _nextError)
            {
                _nextError = now + ErrorLogMs;
                _logger.LogError(e, "ShowName update failed");
            }
        }
    }

    private void Think()
    {
        _alive.Clear();
        _blocks.Clear();

        foreach (var client in _clients.GetGameClients(true))
        {
            if (client.GetPlayerController() is { } controller && controller.GetPlayerPawn() is { IsAlive: true } pawn && !_hidden[client.Slot.AsPrimitive()])
            {
                _alive.Add(new Candidate(pawn, controller, pawn.GetAbsOrigin() + new Vector(0, 0, 36), 0));
            }
        }

        ICustomHudLayout? layout = null;
        var               now    = Environment.TickCount64;

        foreach (var client in _clients.GetGameClients(true))
        {
            if (client.IsFakeClient || client.IsHltv)
            {
                continue;
            }

            layout ??= Layout();

            if (layout is null)
            {
                return;
            }

            ref var    view       = ref _views[client.Slot.AsPrimitive()];
            var        controller = client.GetPlayerController();
            Candidate? target     = null;

            if (controller is not null && IsActive(client, controller) && GetCamera(controller) is { } camera)
            {
                target = FindTarget(camera);

                if (target is { } found)
                {
                    view.LastTarget = found.Controller.PlayerSlot.AsPrimitive();
                    view.Until      = now + LingerMs;
                }
                else if (view.Until > now)
                {
                    target = FindAlive(view.LastTarget, camera);
                }
            }

            if (controller is null || target is not { } t || BuildText(controller, t) is not { Length: > 0 } text)
            {
                if (target is null)
                {
                    view.Until = 0;
                }

                Hide(client.Slot, false);

                continue;
            }

            var side = t.Pawn.Team switch
            {
                CStrikeTeam.CT => Side.Human,
                CStrikeTeam.TE => Side.Zombie,
                _              => Side.None,
            };

            Show(layout, client.Slot, text, side);
        }
    }

    private string? BuildText(IPlayerController viewer, Candidate target)
    {
        var viewerTeam = viewer.Team;
        var neutral    = viewerTeam is not (CStrikeTeam.CT or CStrikeTeam.TE);
        var showHealth = neutral || viewerTeam == target.Pawn.Team;
        var userId     = target.Controller.GetGameClient()?.UserId.AsPrimitive();
        var relation   = neutral ? target.Pawn.Team == CStrikeTeam.CT ? "인간" : "좀비" : viewerTeam == target.Pawn.Team ? "아군" : "적군";
        var text       = $"{relation}: {target.Controller.PlayerName} 유저ID: #{userId}";

        if (showHealth)
        {
            text += $" 체력: {Math.Max(target.Pawn.Health, 0)}";
        }

        if (_formatters.Count == 0)
        {
            return text;
        }

        var context = new ShowNameContext(viewer, target.Controller, target.Pawn, showHealth);

        foreach (var formatter in _formatters.ToArray())
        {
            try
            {
                if (formatter(context, text) is { } replaced)
                {
                    text = replaced;
                }
            }
            catch (Exception e)
            {
                _logger.LogError(e, "ShowName formatter threw");
            }
        }

        return text;
    }

    private bool IsActive(IGameClient client, IPlayerController controller)
    {
        return GetMode(client) switch
        {
            Mode.Always => true,
            Mode.Hold   => IsHoldingKey(controller),
            _           => false,
        };
    }

    private static bool IsHoldingKey(IPlayerController controller)
    {
        var service = controller.GetPlayerPawn() is { IsAlive: true } pawn ? pawn.GetMovementService() : controller.GetObserverPawn()?.GetMovementService();

        return service is not null && service.KeyButtons.HasFlag(UserCommandButtons.LookAtWeapon);
    }

    private Camera? GetCamera(IPlayerController controller)
    {
        if (controller.GetPlayerPawn() is { IsAlive: true } pawn)
        {
            return new Camera(pawn.GetEyePosition(), pawn.GetEyeAngles(), pawn, null);
        }

        if (controller.GetObserverPawn() is not { } observer || observer.GetObserverService() is not { } service)
        {
            return null;
        }

        var observed = _entities.FindEntityByHandle(service.ObserverTarget)?.AsPlayerPawn();

        return service.ObserverMode switch
        {
            ObserverMode.InEye when observed is { IsAlive: true } => new Camera(observed.GetEyePosition(), observed.GetEyeAngles(), observed, observer),
            ObserverMode.Chase when observed is { IsAlive: true } => new Camera(observed.GetEyePosition(), observer.GetEyeAngles(), observed, observer),
            ObserverMode.Roaming                                  => new Camera(observer.GetEyePosition(), observer.GetEyeAngles(), observer, null),
            _                                                     => null,
        };
    }

    private static bool IsIgnored(Camera camera, IBaseEntity entity) => entity.Index == camera.Ignore1.Index || (camera.Ignore2 is { } other && entity.Index == other.Index);

    private Candidate? FindAlive(int slot, Camera camera)
    {
        foreach (var c in _alive)
        {
            if (c.Controller.PlayerSlot.AsPrimitive() == slot && !IsIgnored(camera, c.Pawn))
            {
                return c;
            }
        }

        return null;
    }

    private Candidate? FindTarget(Camera camera)
    {
        var eye   = camera.Eye;
        var dir   = camera.Angles.AnglesToVectorForward();
        var exact = Trace(eye, eye + (dir * MaxDistance), camera);

        if (exact.HitEntity?.AsPlayerPawn() is { IsAlive: true } hit)
        {
            foreach (var c in _alive)
            {
                if (c.Pawn.Index == hit.Index)
                {
                    return c;
                }
            }
        }

        _matches.Clear();

        foreach (var c in _alive)
        {
            if (IsIgnored(camera, c.Pawn))
            {
                continue;
            }

            var to    = c.Center - eye;
            var along = to.Dot(dir);

            if (along <= 0 || along > MaxDistance)
            {
                continue;
            }

            var off = to - (dir * along);

            if ((off.X * off.X) + (off.Y * off.Y) > AimRadius * AimRadius || MathF.Abs(off.Z) > AimHalfHeight)
            {
                continue;
            }

            _matches.Add(c with { Along = along });
        }

        if (_matches.Count == 0)
        {
            return null;
        }

        _matches.Sort((a, b) => a.Along.CompareTo(b.Along));

        for (var i = 0; i < _matches.Count && i < MaxLosChecks; i++)
        {
            var c   = _matches[i];
            var los = Trace(eye, c.Center, camera);

            if (!los.DidHit() || los.HitEntity?.Index == c.Pawn.Index)
            {
                return c;
            }
        }

        return null;
    }

    private TraceResult Trace(Vector start, Vector end, Camera camera)
    {
        _camera = camera;

        return _traces.TraceLineFilter(start, end, UsefulInteractionLayers.FireBullets, CollisionGroupType.Default, TraceQueryFlag.All, InteractionLayers.None, _filter);
    }

    private bool ShouldHit(IBaseEntity entity)
    {
        if (IsIgnored(_camera, entity))
        {
            return false;
        }

        var index = entity.Index.AsPrimitive();

        if (!_blocks.TryGetValue(index, out var blocks))
        {
            blocks         = IsBlocking(entity);
            _blocks[index] = blocks;
        }

        return blocks;
    }

    private static bool IsBlocking(IBaseEntity entity)
    {
        if (entity.Index.AsPrimitive() == 0)
        {
            return true;
        }

        if (entity.AsPlayerPawn() is { } pawn)
        {
            return pawn.IsAlive;
        }

        if (entity.IsPlayerPawn || entity.IsWeapon || entity.Classname == "point_worldtext")
        {
            return false;
        }

        for (var node = entity.GetBodyComponent().GetSceneNode()?.GetParent(); node is not null; node = node.GetParent())
        {
            if (node.GetOwner() is { } owner && (owner.IsPlayerPawn || owner.IsWeapon))
            {
                return false;
            }
        }

        return true;
    }

    private void Show(ICustomHudLayout layout, PlayerSlot slot, string text, Side side)
    {
        ref var view = ref _views[slot.AsPrimitive()];

        if (view.Text != text)
        {
            layout.SetDialogVariableStringForPlayer(slot, PanelId, TextVar, text);
            view.Text = text;
        }

        if (view.Side != side)
        {
            layout.SetClassOverrideForPlayer(slot, PanelId, ClassHuman, side == Side.Human ? HudPanelClassStatus.ForceEnable : HudPanelClassStatus.ForceDisable);
            layout.SetClassOverrideForPlayer(slot, PanelId, ClassZombie, side == Side.Zombie ? HudPanelClassStatus.ForceEnable : HudPanelClassStatus.ForceDisable);
            view.Side = side;
        }

        if (!view.Shown)
        {
            layout.SetClassOverrideForPlayer(slot, PanelId, ClassShow, HudPanelClassStatus.ForceEnable);
            view.Shown = true;
        }
    }

    private void Hide(PlayerSlot slot, bool forget)
    {
        ref var view = ref _views[slot.AsPrimitive()];

        if ((view.Shown || forget) && _layout is not null && _layout.IsValid())
        {
            _layout.SetClassOverrideForPlayer(slot, PanelId, ClassShow, HudPanelClassStatus.ForceDisable);
        }

        if (forget)
        {
            view = default;
        }
        else
        {
            view.Shown = false;
        }
    }
}
