using Ludots.Core.Config;
using Ludots.Core.CrowdSimulation.Presentation;
using Ludots.Core.CrowdSimulation.Units;
using Ludots.Core.Engine;
using Ludots.Core.Map;

namespace Ludots.Core.CrowdSimulation.Runtime;

/// <summary>
/// 群体模拟地图级调试/沙盒呈现宿主契约。
/// 模拟内核与运行时留在 Core，地图级调试输入、视口投影和 HUD 喂数由 Mod 实现并注册。
/// </summary>
public interface ICrowdMapPresentationHost
{
    bool Install(GameEngine engine, CrowdSimulationRuntime runtime, MapConfig mapConfig);

    bool Release(GameEngine engine, CrowdSimulationRuntime runtime, MapId mapId);

    void ApplyLiveDebugConfig(CrowdSimulationDebugConfig config);

    void ApplyLiveDebugView(GameEngine engine, CrowdSimulationRuntime runtime, CrowdSimulationDebugViewConfig config);

    void NoteLiveCommand(CrowdSimSession? session);
}
