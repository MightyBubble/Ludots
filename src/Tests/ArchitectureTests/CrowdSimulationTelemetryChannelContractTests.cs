using NUnit.Framework;
using Arch.System;
using Ludots.Core.CrowdSimulation.Runtime;

namespace Ludots.Tests.Architecture;

/// <summary>
/// 群体统计不在 tick 上写会话黑板,也不在 tick 上做呈现摘要或迷雾格扫描。
/// </summary>
[TestFixture]
public sealed class CrowdSimulationTelemetryChannelContractTests
{
    [Test]
    public void Tick_DoesNotWriteSessionBlackboardOrFormatPresenterSummary()
    {
        string path = Path.Combine(FindRepoRoot(), "src", "Core", "CrowdSimulation", "Runtime", "CrowdSimulationRuntime.cs");
        string source = File.ReadAllText(path);
        string tick = SliceMethod(source, "public void Tick()");
        Assert.That(tick, Does.Not.Contain("BlackboardFloatBuffer"));
        Assert.That(tick, Does.Not.Contain("ConfigKeyRegistry"));
        Assert.That(tick, Does.Not.Contain("BuildActiveDefinitionSummary"));
        // FormatDiagnostic 和 Format 共用前缀。括号只拦住十六进制合计。
        Assert.That(tick, Does.Not.Contain("CrowdSimChecksum.Format("));
        Assert.That(source, Does.Not.Contain("crowd_simulation.session."));
    }

    [Test]
    public void SandboxPresentation_DoesNotScanUnitsOrFogGrid()
    {
        string path = Path.Combine(
            FindRepoRoot(), "mods", "capabilities", "navigation", "CrowdSimulationUiMod", "Presentation", "CrowdSandboxPresentationSystem.cs");
        string source = File.ReadAllText(path);
        Assert.That(source, Does.Not.Contain("World.Get"));
        Assert.That(source, Does.Not.Contain("FogCellsPerSide"));
    }

    [Test]
    public void CoreCrowdSimulation_ContainsNoDebugMapSystemsOrStagePrefixFiles()
    {
        string coreCrowdDir = Path.Combine(FindRepoRoot(), "src", "Core", "CrowdSimulation");
        string[] forbiddenFileFragments =
        [
            "DemoPresentationSystem",
            "DemoRuntime",
            "DemoViewProjector",
            "DeployInputSystem",
            "PathInputSystem",
            "S1",
            "S2",
            "S3",
            "S4",
        ];
        List<string> violations = new();
        foreach (string file in Directory.EnumerateFiles(coreCrowdDir, "*.cs", SearchOption.AllDirectories))
        {
            string name = Path.GetFileName(file);
            foreach (string forbidden in forbiddenFileFragments)
            {
                if (name.Contains(forbidden, StringComparison.Ordinal))
                {
                    violations.Add(Path.GetRelativePath(coreCrowdDir, file));
                    break;
                }
            }
        }

        Assert.That(violations, Is.Empty, "Core CrowdSimulation must remain pure simulation + domain contracts without debug map systems or stage-numbered file names.");

        List<string> unexpectedCoreSystems = typeof(CrowdSimulationRuntime).Assembly
            .GetTypes()
            .Where(type =>
                !type.IsAbstract
                && !type.IsInterface
                && type.Namespace != null
                && type.Namespace.StartsWith("Ludots.Core.CrowdSimulation", StringComparison.Ordinal)
                && typeof(ISystem<float>).IsAssignableFrom(type)
                && type != typeof(CrowdSimulationSessionTickSystem))
            .Select(type => type.FullName ?? type.Name)
            .ToList();

        Assert.That(
            unexpectedCoreSystems,
            Is.Empty,
            "Only CrowdSimulationSessionTickSystem may implement ISystem<float> under Ludots.Core.CrowdSimulation; debug/input/presentation systems belong in Mods.");
    }

    [Test]
    public void RuntimeTick_DoesNotScanPlayerFogGrid()
    {
        string root = FindRepoRoot();
        string runtime = File.ReadAllText(Path.Combine(root, "src", "Core", "CrowdSimulation", "Runtime", "CrowdSimulationRuntime.cs"));
        string tick = SliceMethod(runtime, "public void Tick()");
        Assert.That(tick, Does.Not.Contain("FogCellsPerSide"));
        Assert.That(tick, Does.Not.Contain("Visible["));
        Assert.That(tick, Does.Not.Contain("Explored["));
        Assert.That(tick, Does.Not.Contain(".Belief"));
        Assert.That(runtime, Does.Not.Contain("FogCellsPerSide"));
    }

    private static string SliceMethod(string source, string signature)
    {
        int start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.That(start, Is.GreaterThanOrEqualTo(0), signature);
        int next = source.IndexOf("public void ", start + signature.Length, StringComparison.Ordinal);
        Assert.That(next, Is.GreaterThan(start));
        return source[start..next];
    }

    private static string FindRepoRoot()
    {
        var current = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
        while (current != null)
        {
            if (File.Exists(Path.Combine(current.FullName, "src", "Core", "Ludots.Core.csproj")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repo root containing src/Core/Ludots.Core.csproj");
    }
}
