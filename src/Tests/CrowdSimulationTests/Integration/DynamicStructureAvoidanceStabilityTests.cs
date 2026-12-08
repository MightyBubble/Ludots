using System;
using System.Linq;
using CrowdSimulationTests.Parity;
using CrowdSimulationTests.Showcases;
using Ludots.Core.Components;
using Ludots.Core.Gameplay.Components;
using Ludots.Core.CrowdSimulation.Movement;
using Ludots.Core.CrowdSimulation.Nav.Pathing;
using Ludots.Core.CrowdSimulation.Structures;
using Ludots.Core.CrowdSimulation.Units;
using Ludots.Core.Mathematics.FixedPoint;
using NUnit.Framework;

namespace CrowdSimulationTests.Integration;

/// <summary>
/// 端到端动态增删建筑避障与无抖动验收：
/// 1) 多队伍单位在迷雾开启下穿过走廊时，中途动态落建筑 -> 增量重烘完成、零单位卡入建筑内部、航向平滑不抖动、继续向目标推进；
///    随后动态拆除建筑 -> 走廊恢复可走、航向保持稳定。
/// 2) 5 万真实实体 + 战争迷雾 + 4 队伍正式压测场景下动态落建筑与拆建筑全链路零崩溃、零卡死、零穿模。
/// </summary>
[TestFixture]
public sealed class DynamicStructureAvoidanceStabilityTests
{
    private const int StructureXCm = 503125;
    private const int StructureYCm = 565625;
    private const int StructureSizeCm = 14000;

    [Test]
    public void DynamicBuildingPlaceAndRemove_MultiTeamAgentsAvoidSmoothlyWithoutJitter()
    {
        var (_, session) = S4DeployTruthTests.BuildSession("s1337");
        using var service = new PathQueryService(session.Navs, session.Config, 2, TimeSpan.FromSeconds(30), session.ResolveNavContext);
        session.EnableMovement(CrowdMovementKernel.Create(session), new CrowdSimPlanner(session, service));
        TestDefaults.EnableFog(session);
        session.BlockOnDueReplies = true;

        int startX = StructureXCm - 38000;
        int goalX = StructureXCm + 38000;
        int corridorY = StructureYCm;

        int[] players = [1, 2];
        for (int playerIndex = 0; playerIndex < players.Length; playerIndex++)
        {
            int teamOffsetY = playerIndex == 0 ? -4000 : 4000;
            session.Commands.Submit(session, new CrowdSimCommand
            {
                Kind = CrowdSimCommandKind.SpawnAt,
                Player = players[playerIndex],
                XCm = startX,
                YCm = corridorY + teamOffsetY,
                Count = 64,
                UnitType = 0,
                RIdx = 0,
            }, CrowdSimCommands.Exec);
        }

        session.Step(out _);
        Assert.That(session.Units.Count, Is.EqualTo(128));

        for (int playerIndex = 0; playerIndex < players.Length; playerIndex++)
        {
            var members = new System.Collections.Generic.List<uint>(64);
            for (int unitIndex = 0; unitIndex < session.Units.Count; unitIndex++)
            {
                int ownerPlayerId = session.World.Get<PlayerOwner>(session.Units.EntityAt(unitIndex)).PlayerId;
                if (ownerPlayerId == players[playerIndex]) members.Add(session.Units.HandleAt(unitIndex));
            }

            session.Commands.Submit(session, new CrowdSimCommand
            {
                Kind = CrowdSimCommandKind.Order,
                Player = players[playerIndex],
                XCm = goalX,
                YCm = corridorY,
                Members = members.ToArray(),
                ShapeId = "box",
                HasAuto = true,
                Auto = false,
            }, CrowdSimCommands.Exec);
        }

        for (int stepIndex = 0; stepIndex < 10; stepIndex++) session.Step(out _);
        double meanXBeforePlace = MeanUnitXCm(session);
        var primaryNav = session.Navs.Values.First();

        // 动态在行军走廊正中落建筑
        int versionBeforePlace = primaryNav.Version;
        int structureCountBefore = session.Structures!.EntityIds.Count;
        CrowdStructureOps.PlaceStructure(
            session, "building",
            Fix64.FromInt(StructureXCm), Fix64.FromInt(StructureYCm),
            Fix64.FromInt(StructureSizeCm), Fix64.Zero, Fix64.Zero);

        double headingSum = 0;
        int headingSamples = 0;
        int totalFlips = 0;
        int totalSteerPairs = 0;
        for (int stepIndex = 0; stepIndex < 60; stepIndex++)
        {
            session.Step(out _);
            if (session.Telemetry.MotionSamples > 0)
            {
                headingSum += session.Telemetry.HeadingDeg;
                headingSamples++;
                totalFlips += session.Telemetry.FlipCount;
                totalSteerPairs += session.Telemetry.SteerPairs;
            }
        }

        Assert.That(session.RebakeJob, Is.Null, "落建筑后的增量重烘应在窗口内完成。");
        Assert.That(primaryNav.Version, Is.GreaterThan(versionBeforePlace), "落建筑应推进导航版本。");
        Assert.That(session.Structures!.EntityIds.Count, Is.EqualTo(structureCountBefore + 1));

        Assert.That(headingSamples, Is.GreaterThan(0), "落建筑避障阶段必须采集到真实运动航向样本。");
        Assert.That(totalSteerPairs, Is.GreaterThan(0), "落建筑避障阶段必须采集到真实转向对样本。");
        int coreHalfExtentCm = StructureSizeCm / 2 - MaxUnitRadiusCm(session) - session.Config.NavCellSizeCm;
        Assert.That(coreHalfExtentCm, Is.GreaterThan(0));
        int trappedCount = CountUnitsDeepInsideBox(session, StructureXCm, StructureYCm, coreHalfExtentCm);
        double avgHeadingPlace = headingSum / headingSamples;
        double flipRatePlace = 100.0 * totalFlips / totalSteerPairs;
        double meanXAfterPlace = MeanUnitXCm(session);
        TestContext.Out.WriteLine(
            $"place-phase: meanX {meanXBeforePlace:F0}->{meanXAfterPlace:F0}, trapped={trappedCount}, avgHeading={avgHeadingPlace:F2}deg, flipRate={flipRatePlace:F1}% ({totalFlips}/{totalSteerPairs})");

        Assert.That(trappedCount, Is.EqualTo(0), "动态落建筑后不应有单位滞留在建筑核心内部。");
        Assert.That(meanXAfterPlace, Is.GreaterThan(meanXBeforePlace + 5000), "单位绕过建筑后应继续朝目标推进。");
        Assert.That(avgHeadingPlace, Is.LessThan(18.0), "动态避障期间单步平均航向变化应平滑，不得剧烈抖动。");
        Assert.That(flipRatePlace, Is.LessThan(35.0), "动态避障期间左右反复转向率应受控。");

        // 动态拆除建筑，验证走廊恢复通行且无抖动
        int versionBeforeRemove = primaryNav.Version;
        CrowdStructureOps.RemoveStructureAt(session, Fix64.FromInt(StructureXCm), Fix64.FromInt(StructureYCm));
        double removeHeadingSum = 0;
        int removeHeadingSamples = 0;
        int removeFlips = 0;
        int removePairs = 0;
        for (int stepIndex = 0; stepIndex < 40; stepIndex++)
        {
            session.Step(out _);
            if (session.Telemetry.MotionSamples > 0)
            {
                removeHeadingSum += session.Telemetry.HeadingDeg;
                removeHeadingSamples++;
                removeFlips += session.Telemetry.FlipCount;
                removePairs += session.Telemetry.SteerPairs;
            }
        }

        Assert.That(session.RebakeJob, Is.Null, "拆建筑后的增量重烘应在窗口内完成。");
        Assert.That(primaryNav.Version, Is.GreaterThan(versionBeforeRemove), "拆建筑应推进导航版本。");
        Assert.That(session.Structures.EntityIds.Count, Is.EqualTo(structureCountBefore), "拆除后建筑数应恢复初始值。");
        Assert.That(removeHeadingSamples, Is.GreaterThan(0), "拆建筑阶段必须采集到真实运动航向样本。");
        Assert.That(removePairs, Is.GreaterThan(0), "拆建筑阶段必须采集到真实转向对样本。");
        double avgHeadingRemove = removeHeadingSum / removeHeadingSamples;
        double flipRateRemove = 100.0 * removeFlips / removePairs;
        TestContext.Out.WriteLine(
            $"remove-phase: avgHeading={avgHeadingRemove:F2}deg, flipRate={flipRateRemove:F1}% ({removeFlips}/{removePairs})");
        Assert.That(avgHeadingRemove, Is.LessThan(18.0), "拆建筑后航向应保持平滑。");
        Assert.That(flipRateRemove, Is.LessThan(35.0), "拆建筑后左右反复转向率应受控。");
    }

    [Test]
    public void Stress50kShowcase_DynamicBuildingPlaceAndRemove_CompletesCleanlyWithFogAndFourTeams()
    {
        using var host = CrowdShowcaseHost.Start("CrowdSimulationStress50kShowcaseMod");
        var session = host.Session;
        Assert.That(session.Config.FixedHz, Is.EqualTo(20), "50K 演示应使用官方 Engine/clock.json 20Hz 模拟分频。");

        host.AdvanceTo(15);
        Assert.That(session.Units.Count, Is.EqualTo(50000));
        Assert.That(session.Fog, Is.Not.Null);
        double meanXInitial = MeanUnitXCm(session);

        var primaryNav = session.Navs.Values.First();
        int verBefore = primaryNav.Version;
        int structureCountBefore = session.Structures!.EntityIds.Count;
        CrowdStructureOps.PlaceStructure(
            session, "building",
            Fix64.FromInt(StructureXCm), Fix64.FromInt(StructureYCm),
            Fix64.FromInt(StructureSizeCm), Fix64.Zero, Fix64.Zero);
        host.AdvanceTo(30);
        Assert.That(session.RebakeJob, Is.Null, "50K 场景落建筑增量重烘应按切片完成。");
        Assert.That(primaryNav.Version, Is.GreaterThan(verBefore));
        Assert.That(session.Structures!.EntityIds.Count, Is.EqualTo(structureCountBefore + 1));

        int coreHalfExtentCm = StructureSizeCm / 2 - MaxUnitRadiusCm(session) - session.Config.NavCellSizeCm;
        Assert.That(coreHalfExtentCm, Is.GreaterThan(0));
        int trapped = CountUnitsDeepInsideBox(session, StructureXCm, StructureYCm, coreHalfExtentCm);
        int verBeforeRemove = primaryNav.Version;
        CrowdStructureOps.RemoveStructureAt(session, Fix64.FromInt(StructureXCm), Fix64.FromInt(StructureYCm));
        host.AdvanceTo(45);
        Assert.That(session.RebakeJob, Is.Null, "50K 场景拆建筑增量重烘应按切片完成。");
        Assert.That(primaryNav.Version, Is.GreaterThan(verBeforeRemove));
        Assert.That(session.Structures.EntityIds.Count, Is.EqualTo(structureCountBefore));
        Assert.That(session.Units.Count, Is.EqualTo(50000));
        Assert.That(session.Telemetry.FogRefreshes, Is.GreaterThan(0));
        Assert.That(session.Telemetry.MotionSamples, Is.GreaterThan(0), "50K 场景应持续产生真实运动样本。");
        Assert.That(session.Telemetry.HeadingDeg, Is.LessThan(18.0), "50K 动态增删建筑后单步航向变化应平滑无剧烈抖动。");
        Assert.That(session.Telemetry.FlipPct, Is.LessThan(40), "50K 动态增删建筑后左右反复转向率应受控。");
        double meanXFinal = MeanUnitXCm(session);
        Assert.That(Math.Abs(meanXFinal - meanXInitial), Is.GreaterThan(50.0), "50K 单位群应持续真实行进而非原地冻结。");
        TestContext.Out.WriteLine(
            $"50k-dynamic-structure: units={session.Units.Count}, fogRefreshes={session.Telemetry.FogRefreshes}, trappedAfterPlace={trapped}, meanXDelta={Math.Abs(meanXFinal - meanXInitial):F0}cm, lastHeading={session.Telemetry.HeadingDeg:F2}deg, lastFlipPct={session.Telemetry.FlipPct}%");
        Assert.That(trapped, Is.EqualTo(0), "50K 场景动态落建筑后不应有单位滞留建筑核心。");
    }

    private static int MaxUnitRadiusCm(CrowdSimSession session)
    {
        int maxRadius = 0;
        for (int index = 0; index < session.Config.RadiusClasses.Count; index++)
        {
            int radius = session.Config.RadiusClasses[index];
            if (radius > maxRadius) maxRadius = radius;
        }

        return maxRadius;
    }

    private static double MeanUnitXCm(CrowdSimSession session)
    {
        int unitCount = session.Units.Count;
        double sum = 0;
        for (int unitIndex = 0; unitIndex < unitCount; unitIndex++)
        {
            var pos = session.World.Get<WorldPositionCm>(session.Units.EntityAt(unitIndex)).Value;
            sum += pos.X.ToDouble();
        }
        return unitCount > 0 ? sum / unitCount : 0;
    }

    private static int CountUnitsDeepInsideBox(CrowdSimSession session, int centerXCm, int centerYCm, int halfExtentCm)
    {
        int unitCount = session.Units.Count;
        int trapped = 0;
        for (int unitIndex = 0; unitIndex < unitCount; unitIndex++)
        {
            var pos = session.World.Get<WorldPositionCm>(session.Units.EntityAt(unitIndex)).Value;
            double deltaX = Math.Abs(pos.X.ToDouble() - centerXCm);
            double deltaY = Math.Abs(pos.Y.ToDouble() - centerYCm);
            if (deltaX < halfExtentCm && deltaY < halfExtentCm)
            {
                trapped++;
            }
        }
        return trapped;
    }
}
