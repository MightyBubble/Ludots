using Arch.System;
using Ludots.Core.CrowdSimulation.Runtime;
using Ludots.Core.Engine;
using Ludots.Core.Input.Runtime;
using Ludots.Core.Scripting;

namespace CrowdSimulationUiMod.Presentation;

/// <summary>
/// 地形类型开关输入系统（归属 UI/沙盒 Mod）：读取能力 Mod 的动作并切换地形类型叠层。
/// </summary>
internal sealed class CrowdTerrainOverlayInputSystem : ISystem<float>
{
    private readonly GameEngine _engine;
    private readonly string _action;

    public CrowdTerrainOverlayInputSystem(GameEngine engine, string action)
    {
        _engine = engine;
        _action = action;
    }

    public void Initialize() { }
    public void BeforeUpdate(in float t) { }
    public void AfterUpdate(in float t) { }
    public void Dispose() { }

    public void Update(in float dt)
    {
        if (!_engine.TryGetService(CoreServiceKeys.CrowdSimulationRuntime, out CrowdSimulationRuntime? runtime)
            || runtime?.TerrainTypeOverlay is not { } overlay)
        {
            return;
        }

        if (_engine.GetService(CoreServiceKeys.AuthoritativeInput) is not FrozenInputActionReader actions) return;
        if (actions.PressedThisTick(_action)) overlay.SetEnabled(!overlay.Enabled);
    }
}
