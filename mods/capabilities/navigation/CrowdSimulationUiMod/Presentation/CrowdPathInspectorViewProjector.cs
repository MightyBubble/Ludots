using Ludots.Core.CrowdSimulation.Presentation;
using Ludots.Core.Presentation.Fields;
using Ludots.Core.Presentation.Rendering;

namespace CrowdSimulationUiMod.Presentation;

/// <summary>按演示视图模式分发的投影器:路线 = 方向场,可走区域 = 遮罩层,NavMesh 模式不写场(线框走路线通道)。</summary>
internal sealed class CrowdPathInspectorViewProjector : IGlobalFieldVisualProjector
{
    private readonly CrowdPathInspectorRuntime _runtime;
    private readonly CrowdFlowFieldVisualProjector _flow;
    private readonly CrowdWalkableVisualProjector _walkable;

    public CrowdPathInspectorViewProjector(CrowdPathInspectorRuntime runtime, CrowdFlowFieldVisualProjector flow, CrowdWalkableVisualProjector walkable)
    {
        _runtime = runtime;
        _flow = flow;
        _walkable = walkable;
    }

    public void Project(GlobalFieldVisualBuffer buffer)
    {
        switch (_runtime.ViewMode)
        {
            case 0: _flow.Project(buffer); break;
            case 1: _walkable.Project(buffer); break;
        }
    }
}
