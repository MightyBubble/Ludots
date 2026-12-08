using System;
using System.Linq;
using Arch.System;
using Ludots.Core.Client;
using Ludots.Core.Config;
using Ludots.Core.CrowdSimulation.Presentation;
using Ludots.Core.CrowdSimulation.Runtime;
using Ludots.Core.CrowdSimulation.Units;
using Ludots.Core.CrowdSimulation.World;
using Ludots.Core.Engine;
using Ludots.Core.Map;
using Ludots.Core.Presentation.Hud;
using Ludots.Core.Presentation.Rendering;
using Ludots.Core.Scripting;
using Ludots.Platform.Abstractions;

namespace CrowdSimulationUiMod.Presentation;

/// <summary>
/// 群体模拟地图级调试/沙盒呈现宿主（归属 Mod，不留在 Core）。
/// 负责按地图配置装卸路径检验器与沙盒部署的输入、投影与呈现系统，并向 HUD 提供喂数口。
/// </summary>
public sealed class CrowdMapPresentationHost : ICrowdMapPresentationHost, IDisposable
{
    private bool _pathInstalled;
    private bool _sandboxInstalled;
    private GameEngine? _installedEngine;
    private CrowdSimulationRuntime? _installedRuntime;
    private string? _installedMapId;
    private string? _installedKind;
    private CrowdPathInspectorRuntime? _pathRuntime;
    private CrowdSandboxRuntime? _sandboxRuntime;
    private CrowdSandboxViewProjector? _sandboxViewProjector;
    private ISystem<float>? _pathInput;
    private ISystem<float>? _pathSimulation;
    private ISystem<float>? _pathPresentation;
    private ISystem<float>? _sandboxInput;
    private ISystem<float>? _sandboxPresentation;
    private ISystem<float>? _terrainOverlayInput;

    public CrowdHudFeed? HudFeed { get; private set; }

    public bool Install(GameEngine engine, CrowdSimulationRuntime runtime, MapConfig mapConfig)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(mapConfig);
        string? kind = runtime.PresentationConfig?.Kind;
        string? mapId = runtime.FocusedCrowdMapId ?? mapConfig.Id;
        bool hasAnyInstalled = _pathInstalled || _sandboxInstalled || _terrainOverlayInput != null;
        if (hasAnyInstalled)
        {
            bool sameTarget =
                ReferenceEquals(engine, _installedEngine)
                && string.Equals(mapId, _installedMapId, StringComparison.Ordinal)
                && string.Equals(kind, _installedKind, StringComparison.Ordinal);
            if (sameTarget)
            {
                InstallTerrainOverlayInput(engine, runtime);
                return _pathInstalled || _sandboxInstalled || _terrainOverlayInput != null;
            }

            DetachAll(_installedEngine ?? engine, _installedRuntime ?? runtime);
        }

        if (kind == CrowdPresentationConfig.KindPath)
        {
            InstallPathPresentation(engine, runtime, mapConfig);
            InstallTerrainOverlayInput(engine, runtime);
            _installedEngine = engine;
            _installedRuntime = runtime;
            _installedMapId = mapId;
            _installedKind = kind;
            return true;
        }

        if (kind == CrowdPresentationConfig.KindDeploy)
        {
            InstallSandboxPresentation(engine, runtime);
            InstallTerrainOverlayInput(engine, runtime);
            _installedEngine = engine;
            _installedRuntime = runtime;
            _installedMapId = mapId;
            _installedKind = kind;
            return true;
        }

        InstallTerrainOverlayInput(engine, runtime);
        if (_terrainOverlayInput != null)
        {
            _installedEngine = engine;
            _installedRuntime = runtime;
            _installedMapId = mapId;
            _installedKind = kind;
            return true;
        }

        return false;
    }

    public bool Release(GameEngine engine, CrowdSimulationRuntime runtime, MapId mapId)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(runtime);
        if (_installedMapId != null && !string.Equals(mapId.Value, _installedMapId, StringComparison.Ordinal))
        {
            return false;
        }

        bool releasedAny = false;
        if (_pathInstalled || _pathRuntime != null)
        {
            DetachPath(engine);
            releasedAny = true;
        }

        if (_sandboxInstalled || _sandboxRuntime != null)
        {
            DetachSandbox(engine, runtime);
            releasedAny = true;
        }

        if (_terrainOverlayInput != null)
        {
            ReleaseTerrainOverlayInput(engine);
            releasedAny = true;
        }

        if (releasedAny)
        {
            if (runtime.FieldProjectorSlot != null) runtime.FieldProjectorSlot.Current = null;
            _installedEngine = null;
            _installedRuntime = null;
            _installedMapId = null;
            _installedKind = null;
        }

        return releasedAny;
    }

    private void DetachAll(GameEngine engine, CrowdSimulationRuntime runtime)
    {
        if (_pathInstalled || _pathRuntime != null) DetachPath(engine);
        if (_sandboxInstalled || _sandboxRuntime != null) DetachSandbox(engine, runtime);
        if (_terrainOverlayInput != null) ReleaseTerrainOverlayInput(engine);
        if (runtime.FieldProjectorSlot != null) runtime.FieldProjectorSlot.Current = null;
        _installedEngine = null;
        _installedRuntime = null;
        _installedMapId = null;
        _installedKind = null;
    }

    public void Dispose()
    {
        GameEngine? engine = _installedEngine;
        CrowdSimulationRuntime? runtime = _installedRuntime;
        if (engine != null)
        {
            if (_pathInstalled || _pathRuntime != null) DetachPath(engine);
            if ((_sandboxInstalled || _sandboxRuntime != null) && runtime != null) DetachSandbox(engine, runtime);
            if (_terrainOverlayInput != null) ReleaseTerrainOverlayInput(engine);
            if (runtime?.FieldProjectorSlot != null) runtime.FieldProjectorSlot.Current = null;
        }
        else if (_pathRuntime != null)
        {
            _pathRuntime.Active = false;
            _pathRuntime.Dispose();
            _pathRuntime = null;
        }

        _installedEngine = null;
        _installedRuntime = null;
        _installedMapId = null;
        _installedKind = null;
    }

    public void ApplyLiveDebugConfig(CrowdSimulationDebugConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.Tools != null && config.Rates != null && _sandboxRuntime != null)
        {
            _sandboxRuntime.UseDebugTools(config.Tools, config.Rates);
        }
    }

    public void ApplyLiveDebugView(GameEngine engine, CrowdSimulationRuntime runtime, CrowdSimulationDebugViewConfig config)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(config);
        CrowdFieldProjectorSlot? projectorSlot = runtime.FieldProjectorSlot;
        if (_sandboxViewProjector == null
            || projectorSlot == null
            || _sandboxInput is not CrowdSandboxInputSystem input
            || _sandboxPresentation is not CrowdSandboxPresentationSystem presented)
        {
            return;
        }

        var frame = new CrowdDebugViewFrame(config);
        frame.BindEngine(engine);
        input.UseDebugView(frame);
        presented.UseDebugView(frame);
        HudFeed?.UseDebugView(frame);
        projectorSlot.Current = new CrowdSandboxFrameProjector(_sandboxViewProjector, frame, () => runtime.Session);
    }

    public void NoteLiveCommand(CrowdSimSession? session)
    {
        _sandboxRuntime?.MarkInteractive(session);
    }

    private void InstallTerrainOverlayInput(GameEngine engine, CrowdSimulationRuntime runtime)
    {
        if (_terrainOverlayInput != null || runtime.TerrainTypeOverlay == null) return;
        string? action = runtime.TerrainOverlayAction;
        if (string.IsNullOrEmpty(action))
        {
            throw new InvalidOperationException($"{CrowdTerrainTypeOverlaySettings.RelativePath}: action 为空。");
        }

        var system = new CrowdTerrainOverlayInputSystem(engine, action);
        engine.RegisterSystem(system, SystemGroup.PostMovement);
        _terrainOverlayInput = system;
    }

    private void ReleaseTerrainOverlayInput(GameEngine engine)
    {
        UnregisterFixed(engine, ref _terrainOverlayInput, SystemGroup.PostMovement);
    }

    private void DetachPath(GameEngine engine)
    {
        if (_pathRuntime != null)
        {
            _pathRuntime.Active = false;
            _pathRuntime.Dispose();
            _pathRuntime = null;
        }

        UnregisterFixed(engine, ref _pathInput, SystemGroup.PostMovement);
        UnregisterFixed(engine, ref _pathSimulation, SystemGroup.PostMovement);
        UnregisterPresented(engine, ref _pathPresentation);
        if (HudFeed is { Kind: CrowdHudKind.Path }) HudFeed = null;
        _pathInstalled = false;
    }

    private void DetachSandbox(GameEngine engine, CrowdSimulationRuntime runtime)
    {
        if (_sandboxRuntime != null)
        {
            _sandboxRuntime.ReleasePlayback();
            _sandboxRuntime.Active = false;
        }

        _sandboxRuntime = null;
        runtime.SetOrderPrefs(null);
        _sandboxViewProjector = null;
        UnregisterFixed(engine, ref _sandboxInput, SystemGroup.PostMovement);
        UnregisterPresented(engine, ref _sandboxPresentation);
        if (HudFeed is { Kind: CrowdHudKind.Deploy }) HudFeed = null;
        _sandboxInstalled = false;
    }

    private static void UnregisterFixed(GameEngine engine, ref ISystem<float>? system, SystemGroup group)
    {
        if (system == null) return;
        if (!engine.UnregisterSystem(system, group))
            throw new InvalidOperationException($"卸载群体沙盒系统失败: {system.GetType().Name}。");
        system = null;
    }

    private static void UnregisterPresented(GameEngine engine, ref ISystem<float>? system)
    {
        if (system == null) return;
        if (!engine.UnregisterPresentationSystem(system))
            throw new InvalidOperationException($"卸载群体呈现系统失败: {system.GetType().Name}。");
        system = null;
    }

    private void InstallPathPresentation(GameEngine engine, CrowdSimulationRuntime runtime, MapConfig mapConfig)
    {
        if (_pathInstalled) return;
        CrowdPresentationConfig presentation = runtime.PresentationConfig
            ?? throw new InvalidOperationException("CrowdSimulationDebug.json 缺少 presentation。");
        CrowdPathPresentation path = presentation.Path
            ?? throw new InvalidOperationException("CrowdSimulationDebug.json presentation.path 必填。");
        var bindings = new CrowdPathBindings
        {
            SetStart = path.Actions.SetStart,
            SetGoal = path.Actions.SetGoal,
            CycleContext = path.Actions.CycleContext,
            ToggleThreads = path.Actions.ToggleThreads,
            ToggleSlow = path.Actions.ToggleSlow,
            CycleView = path.Actions.CycleView,
        };
        var (routes, slot) = RequireVisualServices(engine, runtime);
        var inspector = CrowdPathInspectorRuntime.Load(engine, runtime.ConfigDto!, mapConfig, path.TruthAsset, runtime.ResolvePlanTimeout());
        inspector.UseViewLabels(presentation.ViewLabels);
        var flow = new CrowdFlowFieldVisualSource
        {
            NavCellsPerSide = inspector.Nav.NavCellsPerSide,
            NavCellSizeCm = inspector.Config.NavCellSizeCm,
        };
        inspector.FlowVisual = flow;
        slot.Current = new CrowdPathInspectorViewProjector(
            inspector,
            new CrowdFlowFieldVisualProjector(flow),
            new CrowdWalkableVisualProjector(flow, () => inspector.Nav));
        _pathInput = new CrowdPathInspectorInputSystem(engine, inspector, bindings);
        _pathSimulation = new CrowdPathInspectorSimulationSystem(inspector);
        _pathPresentation = new CrowdPathInspectorPresentationSystem(inspector, routes);
        engine.RegisterSystem(_pathInput, SystemGroup.PostMovement);
        engine.RegisterSystem(_pathSimulation, SystemGroup.PostMovement);
        engine.RegisterPresentationSystem(_pathPresentation);
        _pathRuntime = inspector;
        HudFeed = new CrowdHudFeed(
            inspector,
            presentation,
            () => engine.TryGetService(CoreServiceKeys.CrowdSimulationSession, out var session) ? session : null,
            () => engine.TryGetService(CoreServiceKeys.CrowdSimulationRuntime, out var rt) ? rt : null);
        _pathInstalled = true;
    }

    private static CrowdSandboxRuntime.PaletteChoice[] ResolvePalette(
        GameEngine engine,
        CrowdSimulationRuntime runtime,
        CrowdDeployPresentation deploy)
    {
        var structures = (runtime.Session ?? throw new InvalidOperationException("部署沙盒面板要在会话激活之后装。")).Config.Structures;
        var entries = CrowdStructurePalette.LoadMerged(engine.ConfigPipeline, engine.ConfigCatalog, engine.ConfigConflictReport);
        var choices = new CrowdSandboxRuntime.PaletteChoice[deploy.Palette.Length];
        for (int i = 0; i < deploy.Palette.Length; i++)
        {
            CrowdPaletteSlotDto slot = deploy.Palette[i];
            if (!entries.TryGetValue(slot.Entry, out CrowdPaletteEntry? entry))
                throw new InvalidOperationException($"CrowdSimulationDebug.json presentation.deploy.palette[{i}].entry \"{slot.Entry}\" 不在 {CrowdStructurePalette.RelativePath}。");
            CrowdStructurePalette.RequireTemplate(slot.Entry, entry, structures);
            choices[i] = new CrowdSandboxRuntime.PaletteChoice(slot.Entry, entry.TemplateId, entry.Label, entry.Gesture, entry.SizeCm, entry.ToOffsetXCm, entry.ToOffsetYCm, slot.SelectAction);
        }
        return choices;
    }

    private void InstallSandboxPresentation(GameEngine engine, CrowdSimulationRuntime runtime)
    {
        if (_sandboxInstalled) return;
        CrowdPresentationConfig presentation = runtime.PresentationConfig
            ?? throw new InvalidOperationException("CrowdSimulationDebug.json 缺少 presentation。");
        CrowdDeployPresentation deploy = presentation.Deploy
            ?? throw new InvalidOperationException("CrowdSimulationDebug.json presentation.deploy 必填。");
        var bindings = new CrowdDeployBindings
        {
            CycleView = deploy.Actions.CycleView,
            ToggleBuild = deploy.Actions.ToggleBuild,
            Remove = deploy.Actions.Remove,
            Place = deploy.Actions.Place,
            Validate = deploy.Actions.Validate,
            ToolOff = deploy.Actions.ToolOff,
            ToolBoom = deploy.Actions.ToolBoom,
            ToolSpawn = deploy.Actions.ToolSpawn,
            ToolStructure = deploy.Actions.ToolStructure,
            ToolDemolish = deploy.Actions.ToolDemolish,
            Deploy = deploy.Actions.Deploy,
            Scatter = deploy.Actions.Scatter,
            Stress = deploy.Actions.Stress,
            ClearCaches = deploy.Actions.ClearCaches,
            AvoidDown = deploy.Actions.AvoidDown,
            AvoidUp = deploy.Actions.AvoidUp,
            SliceDown = deploy.Actions.SliceDown,
            SliceUp = deploy.Actions.SliceUp,
            Pause = deploy.Actions.Pause,
            SpeedDown = deploy.Actions.SpeedDown,
            SpeedUp = deploy.Actions.SpeedUp,
            Fuzz = deploy.Actions.Fuzz,
        };
        CrowdSandboxRuntime.PaletteChoice[] choices = ResolvePalette(engine, runtime, deploy);

        var (routes, slot) = RequireVisualServices(engine, runtime);
        var sandbox = new CrowdSandboxRuntime(engine);
        CrowdPlayerViewHost? playerView = null;
        CrowdTerrainPaletteProjector? terrain = null;
        if (runtime.PlayerViewConfig != null)
        {
            NavHeightField heights = runtime.Heights
                ?? throw new InvalidOperationException("玩家视图地形需要导航高度场。");
            playerView = new CrowdPlayerViewHost(engine, runtime.PlayerViewConfig);
            terrain = new CrowdTerrainPaletteProjector(heights, runtime.PlayerViewConfig);
            sandbox.DeployBuilder = playerView.BuildDeploy;
            runtime.SetOrderPrefs(playerView.Prefs);
        }
        CrowdDebugTools tools = runtime.DebugConfig?.Tools
            ?? throw new InvalidOperationException("沙盒部署缺少 tools。");
        CrowdDebugRates rates = runtime.DebugConfig?.Rates
            ?? throw new InvalidOperationException("沙盒部署缺少 rates。");
        sandbox.UseViewLabels(presentation.ViewLabels);
        sandbox.UsePalette(choices);
        sandbox.UseDebugTools(tools, rates);
        Func<CrowdSimSession?> sessionSource = () =>
            engine.TryGetService(CoreServiceKeys.CrowdSimulationSession, out var session) ? session : null;
        if (playerView != null && sessionSource() is { } liveSession)
        {
            playerView.Bind(liveSession);
        }

        var sandboxProjector = new CrowdSandboxViewProjector(
            sandbox,
            sessionSource,
            terrain,
            playerView == null ? null : () => playerView.FogHide);
        _sandboxViewProjector = sandboxProjector;
        CrowdDebugViewFrame? debugView = runtime.DebugViewConfig == null ? null : new CrowdDebugViewFrame(runtime.DebugViewConfig);
        slot.Current = debugView == null
            ? sandboxProjector
            : new CrowdSandboxFrameProjector(sandboxProjector, debugView, sessionSource);
        var overlay = RequireOverlay(engine);
        var input = new CrowdSandboxInputSystem(engine, sandbox, bindings);
        var feed = new CrowdHudFeed(
            sandbox,
            presentation,
            sessionSource,
            () => engine.TryGetService(CoreServiceKeys.CrowdSimulationRuntime, out var rt) ? rt : null,
            () => ResolveLocalSeatVisionScope(engine));
        feed.UseActions(new CrowdHudActions(
            deploy.Actions,
            choices.Select(c => c.SelectAction).ToArray(),
            runtime.DebugViewConfig?.Actions,
            runtime.PlayerViewConfig?.Actions));
        var presented = new CrowdSandboxPresentationSystem(sandbox, routes, overlay, sessionSource, presentation, feed);
        if (debugView != null)
        {
            debugView.BindEngine(engine);
            input.UseDebugView(debugView);
            presented.UseDebugView(debugView);
            feed.UseDebugView(debugView);
        }

        if (playerView != null)
        {
            input.UsePlayerView(playerView);
            presented.UsePlayerView(playerView);
            presented.SuppressDominantGoal = () => true;
            feed.UsePlayerView(playerView);
        }

        _sandboxInput = input;
        _sandboxPresentation = presented;
        engine.InsertSystemBeforeRequired<CrowdSimulationSessionTickSystem>(_sandboxInput, SystemGroup.PostMovement);
        engine.RegisterPresentationSystem(_sandboxPresentation);
        _sandboxRuntime = sandbox;
        HudFeed = feed;
        _sandboxInstalled = true;
    }

    private static int ResolveLocalSeatVisionScope(GameEngine engine)
    {
        if (!engine.TryGetService(CoreServiceKeys.SeatVisionScope, out ISeatVisionScope? source) || source == null)
        {
            return 0;
        }

        if (!engine.TryGetService(CoreServiceKeys.ClientLocalSeatRegistry, out ClientLocalSeatRegistry? seats) ||
            seats == null ||
            !seats.TryGetSoleSeat(out ClientLocalSeat seat))
        {
            return 0;
        }

        return source.TryGetScopeKeyId(seat.SeatId, out int scopeKeyId) ? scopeKeyId : 0;
    }

    private static (RouteVisualBuffer Routes, CrowdFieldProjectorSlot Slot) RequireVisualServices(
        GameEngine engine,
        CrowdSimulationRuntime runtime)
    {
        var routes = engine.GetService(CoreServiceKeys.RouteVisualBuffer)
            ?? throw new InvalidOperationException("群体沙盒需要 RouteVisualBuffer。");
        CrowdFieldProjectorSlot slot = runtime.FieldProjectorSlot
            ?? throw new InvalidOperationException("群体沙盒需要已登记的场投影槽。");
        if (engine.GetService(CoreServiceKeys.GlobalFieldVisualProjectorRegistry) == null)
            throw new InvalidOperationException("群体沙盒需要 GlobalFieldVisualProjectorRegistry。");
        return (routes, slot);
    }

    private static ScreenOverlayBuffer RequireOverlay(GameEngine engine) =>
        engine.GetService(CoreServiceKeys.ScreenOverlayBuffer)
        ?? throw new InvalidOperationException("群体沙盒需要 ScreenOverlayBuffer。");
}
