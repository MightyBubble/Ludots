using System;
using Arch.System;
using Ludots.Core.Engine;
using Ludots.Core.Input.Runtime;
using Ludots.Core.Scripting;

using Ludots.Core.CrowdSimulation.Presentation;

namespace CrowdSimulationUiMod.Presentation;

/// <summary>
/// 两点路径检验交互:动作边沿只入队,路径服务在随后的仿真 tick 消费。
/// </summary>
internal sealed class CrowdPathInspectorInputSystem : ISystem<float>
{
    private readonly GameEngine _engine;
    private readonly CrowdPathInspectorRuntime _runtime;
    private readonly CrowdPathBindings _bindings;

    public CrowdPathInspectorInputSystem(GameEngine engine, CrowdPathInspectorRuntime runtime, CrowdPathBindings bindings)
    {
        _engine = engine;
        _runtime = runtime;
        _bindings = bindings;
    }

    public void Initialize() { }
    public void BeforeUpdate(in float t) { }
    public void AfterUpdate(in float t) { }
    public void Dispose() { }

    public void Update(in float dt)
    {
        if (!_runtime.Active) return;
        var actions = CrowdAuthoritativeInput.Require(_engine);
        int navCellsPerSide = _runtime.Nav.NavCellsPerSide;
        float csCm = _runtime.Config.NavCellSizeCm;
        int hovered = -1;
        if (CrowdSurfacePick.TryPick(_engine, actions, out double xCm, out double yCm))
        {
            int cx = (int)MathF.Floor((float)xCm / csCm);
            int cy = (int)MathF.Floor((float)yCm / csCm);
            if (cx >= 0 && cy >= 0 && cx < navCellsPerSide && cy < navCellsPerSide) hovered = cy * navCellsPerSide + cx;
        }

        _runtime.HoveredCell = hovered;
        if (actions.PressedThisTick(_bindings.SetStart) && hovered >= 0) _runtime.EnqueueSetStart(hovered);
        if (actions.PressedThisTick(_bindings.SetGoal) && hovered >= 0) _runtime.EnqueueSetGoal(hovered);
        if (actions.PressedThisTick(_bindings.CycleContext)) _runtime.EnqueueCycleContext();
        if (actions.PressedThisTick(_bindings.ToggleThreads)) _runtime.EnqueueCycleThreads();
        if (actions.PressedThisTick(_bindings.ToggleSlow)) _runtime.EnqueueToggleSlow();
        if (actions.PressedThisTick(_bindings.CycleView)) _runtime.EnqueueCycleView();
    }
}

internal sealed class CrowdPathBindings
{
    public required string SetStart { get; init; }
    public required string SetGoal { get; init; }
    public required string CycleContext { get; init; }
    public required string ToggleThreads { get; init; }
    public required string ToggleSlow { get; init; }
    public required string CycleView { get; init; }
}
