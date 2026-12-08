using System;
using Ludots.Core.CrowdSimulation.Config;
using Ludots.Core.CrowdSimulation.Presentation;
using Ludots.Core.Engine;
using Ludots.Core.Map;
using Ludots.Core.Presentation.Fields;
using Ludots.Core.Scripting;

namespace Ludots.Core.CrowdSimulation.Runtime;

public sealed partial class CrowdSimulationRuntime
{
    private CrowdPresentationConfig? _presentation;
    private CrowdFieldProjectorSlot? _projectorSlot;
    private string? _terrainOverlayAction;
    public string? TerrainOverlayAction => _terrainOverlayAction;

    public CrowdSimulationConfig? ConfigDto => _configDto;

    public CrowdPresentationConfig? PresentationConfig => _presentation;

    public CrowdSimulationDebugConfig? DebugConfig => _debug;

    public CrowdSimulationDebugViewConfig? DebugViewConfig => _debugView;

    public CrowdPlayerViewConfig? PlayerViewConfig => _playerView;

    public CrowdFieldProjectorSlot? FieldProjectorSlot => _projectorSlot;

    public string? FocusedCrowdMapId => _focusedCrowdMapId;

    public TimeSpan ResolvePlanTimeout() => RequirePlanTimeout();

    public void SetOrderPrefs(CrowdPlayerOrderPrefs? prefs) => OrderPrefs = prefs;

    internal static ICrowdMapPresentationHost? ResolvePresentationHost(GameEngine? engine)
    {
        if (engine != null && engine.TryGetService(CoreServiceKeys.CrowdMapPresentationHost, out ICrowdMapPresentationHost? service) && service != null)
        {
            return service;
        }
        return null;
    }

    internal void BindProjectorSlot(GlobalFieldVisualProjectorRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        if (_projectorSlot != null)
            throw new InvalidOperationException("群体场投影槽已登记。");
        _projectorSlot = new CrowdFieldProjectorSlot();
        registry.Register(_projectorSlot);
    }

    public bool ReleaseMapPresentation(GameEngine engine, MapId mapId)
    {
        return ResolvePresentationHost(engine)?.Release(engine, this, mapId) ?? false;
    }
}
