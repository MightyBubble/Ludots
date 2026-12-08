using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using Arch.Buffer;
using Arch.Core;
using Arch.System;
using Ludots.Core.Components;
using Ludots.Core.Map;
using Ludots.Core.Mathematics.FixedPoint;
using Ludots.Core.Mathematics;
using Ludots.Core.Diagnostics;
using Ludots.Core.Presentation.Components;
using Ludots.Core.Presentation.Hud;
using Ludots.Core.Presentation.Terrain;
using Ludots.Core.Scripting;
using Ludots.Platform.Abstractions;
using Schedulers;

namespace Ludots.Core.Presentation.Systems
{
    /// <summary>
    /// 在 WorldToVisualSyncSystem 之后运行，为 VisualTransform 的 Y 分量采样地形高度。
    /// 
    /// 逻辑层 WorldPositionCm 仅包含 XY 平面（厘米），无高度信息。
    /// 表现层需将实体贴附到地形表面，避免悬浮或穿地。
    /// 
    /// 仅处理带 WorldPositionCm 的实体，避免影响输入/相机等锚点实体。
    /// Static Once 高度：未声明 visual heightmap 时允许缺服务落平 y=0；
    /// 已声明时须 heightmap 可采样有限值，否则保持 PresentationStaticHeightPending。
    /// </summary>
    public sealed class TerrainHeightSyncSystem : ISystem<float>
    {
        private readonly World _world;
        private readonly IReadOnlyDictionary<string, object> _globals;
        private readonly PresentationTimingDiagnostics? _timingDiagnostics;
        private static readonly QueryDescription _query = new QueryDescription()
            .WithAll<WorldPositionCm, VisualTransform, ContinuousHeightmapSampleState>()
            .WithNone<PresentationStaticTransform>();
        private static readonly QueryDescription _staticPendingQuery = new QueryDescription()
            .WithAll<WorldPositionCm, VisualTransform, PresentationStaticTransform, PresentationStaticHeightPending>();
        private static readonly QueryDescription _frameStateQuery = new QueryDescription()
            .WithAll<PresentationFrameState>();
        private float[] _projectedXs = Array.Empty<float>();
        private float[] _projectedYs = Array.Empty<float>();
        private float[] _projectedHeights = Array.Empty<float>();
        private Entity[] _staticPendingEntities = Array.Empty<Entity>();
        private readonly CommandBuffer _commandBuffer = new();
        private Chunk[] _syncChunks = Array.Empty<Chunk>();
        private HeightSampleChunkJob[] _sampleJobs = Array.Empty<HeightSampleChunkJob>();
        private JobHandle[] _sampleHandles = Array.Empty<JobHandle>();
        private bool _warnedMissingHeightmap;
        private int _sampledThisFrame;

        public TerrainHeightSyncSystem(
            World world,
            IReadOnlyDictionary<string, object> globals,
            PresentationTimingDiagnostics? timingDiagnostics = null)
        {
            _world = world ?? throw new ArgumentNullException(nameof(world));
            _globals = globals ?? throw new ArgumentNullException(nameof(globals));
            _timingDiagnostics = timingDiagnostics;
        }

        public void Initialize() { }

        public void Update(in float dt)
        {
            long start = _timingDiagnostics != null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
            _sampledThisFrame = 0;
            bool declaresContinuousHeightmap = FocusedMapDeclaresContinuousHeightmap();
            IContinuousHeightmap? heightmap =
                _globals.TryGetValue(CoreServiceKeys.ContinuousHeightmap.Name, out var heightmapObj)
                    ? heightmapObj as IContinuousHeightmap
                    : null;
            if (heightmap is null)
            {
                WarnMissingHeightmap();
                // Undeclared maps may finalize static Once pending to flat y=0.
                // Declared maps must keep pending until a sampleable heightmap is bound.
                if (!declaresContinuousHeightmap)
                {
                    SyncStaticPendingToZeroHeight();
                }

                ObserveTiming(start);
                return;
            }

            ReadFrameState(out float alpha, out int frameId);
            TrySyncFromHeightmap(heightmap, alpha, frameId, in _query);
            TrySyncStaticPendingFromHeightmap(heightmap, alpha, frameId);

            ObserveTiming(start);
        }

        public void AfterUpdate(in float dt) { }
        public void BeforeUpdate(in float dt) { }
        public void Dispose()
        {
            _commandBuffer.Dispose();
        }

        private void ReadFrameState(out float alpha, out int frameId)
        {
            var job = new ReadFrameStateJob();
            _world.InlineQuery<ReadFrameStateJob, PresentationFrameState>(in _frameStateQuery, ref job);
            alpha = job.Alpha;
            frameId = job.FrameId;
        }

        private struct ReadFrameStateJob : IForEach<PresentationFrameState>
        {
            public float Alpha;
            public int FrameId;

            public ReadFrameStateJob()
            {
                Alpha = 1f;
                FrameId = 0;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Update(ref PresentationFrameState state)
            {
                Alpha = state.Enabled ? state.InterpolationAlpha : 1f;
                FrameId = state.FrameId;
            }
        }

        private bool TrySyncFromHeightmap(IContinuousHeightmap heightmap, float alpha, int frameId, in QueryDescription query)
        {
            int chunkCount = 0;
            int totalEntities = 0;
            foreach (ref var chunk in _world.Query(in query))
            {
                if (chunkCount >= _syncChunks.Length)
                {
                    Array.Resize(ref _syncChunks, Math.Max(64, _syncChunks.Length * 2));
                }
                _syncChunks[chunkCount++] = chunk;
                totalEntities += chunk.Count;
            }

            if (chunkCount >= 8 &&
                totalEntities >= 4096 &&
                World.SharedJobScheduler is { IsMainThread: true } scheduler)
            {
                return TrySyncFromHeightmapParallel(scheduler, heightmap, alpha, frameId, chunkCount);
            }

            bool any = false;
            Fix64 fixedAlpha = Fix64.FromFloat(alpha);
            for (int ci = 0; ci < chunkCount; ci++)
            {
                ref Chunk chunk = ref _syncChunks[ci];
                int count = chunk.Count;
                EnsureProjectionCapacity(count);

                Span<WorldPositionCm> currentPositions = chunk.GetSpan<WorldPositionCm>();
                Span<VisualTransform> visuals = chunk.GetSpan<VisualTransform>();
                Span<PreviousWorldPositionCm> previousPositions = chunk.Has<PreviousWorldPositionCm>()
                    ? chunk.GetSpan<PreviousWorldPositionCm>()
                    : Span<PreviousWorldPositionCm>.Empty;
                Span<ContinuousHeightmapSampleState> heightSampleStates = chunk.Has<ContinuousHeightmapSampleState>()
                    ? chunk.GetSpan<ContinuousHeightmapSampleState>()
                    : Span<ContinuousHeightmapSampleState>.Empty;

                if (previousPositions.Length == 0 || alpha >= 0.9999f)
                {
                    for (int index = 0; index < count; index++)
                    {
                        Vector2 worldCm = currentPositions[index].Value.ToVector2();
                        _projectedXs[index] = worldCm.X;
                        _projectedYs[index] = worldCm.Y;
                    }
                }
                else
                {
                    for (int index = 0; index < count; index++)
                    {
                        Fix64Vec2 current = currentPositions[index].Value;
                        Fix64Vec2 previous = previousPositions[index].Value;
                        Vector2 worldCm = previous == current
                            ? current.ToVector2()
                            : Fix64Vec2.Lerp(previous, current, fixedAlpha).ToVector2();
                        _projectedXs[index] = worldCm.X;
                        _projectedYs[index] = worldCm.Y;
                    }
                }

                if (!heightmap.SampleHeightsCm(
                        _projectedXs.AsSpan(0, count),
                        _projectedYs.AsSpan(0, count),
                        _projectedHeights.AsSpan(0, count)))
                {
                    MarkHeightSamplesUnresolved(heightSampleStates, frameId, count);
                    continue;
                }

                if (heightSampleStates.IsEmpty)
                {
                    for (int index = 0; index < count; index++)
                    {
                        float heightCm = _projectedHeights[index];
                        if (!float.IsFinite(heightCm))
                        {
                            continue;
                        }

                        visuals[index].Position.Y = WorldUnits.CmToM(heightCm);
                        _sampledThisFrame++;
                        any = true;
                    }
                }
                else
                {
                    for (int index = 0; index < count; index++)
                    {
                        float heightCm = _projectedHeights[index];
                        if (!float.IsFinite(heightCm))
                        {
                            heightSampleStates[index] = new ContinuousHeightmapSampleState
                            {
                                FrameId = frameId,
                                Sampled = 0,
                            };
                            continue;
                        }

                        visuals[index].Position.Y = WorldUnits.CmToM(heightCm);
                        heightSampleStates[index] = new ContinuousHeightmapSampleState
                        {
                            FrameId = frameId,
                            Sampled = 1,
                        };
                        _sampledThisFrame++;
                        any = true;
                    }
                }
            }

            return any;
        }

        private bool TrySyncFromHeightmapParallel(
            JobScheduler scheduler,
            IContinuousHeightmap heightmap,
            float alpha,
            int frameId,
            int chunkCount)
        {
            int workers = Math.Min(Math.Clamp(Environment.ProcessorCount / 2, 2, 8), chunkCount);
            if (_sampleJobs.Length < workers)
            {
                var jobs = new HeightSampleChunkJob[workers];
                for (int i = 0; i < _sampleJobs.Length; i++) jobs[i] = _sampleJobs[i];
                for (int i = _sampleJobs.Length; i < workers; i++) jobs[i] = new HeightSampleChunkJob();
                _sampleJobs = jobs;
                _sampleHandles = new JobHandle[workers];
            }

            Fix64 fixedAlpha = Fix64.FromFloat(alpha);
            bool useFullAlpha = alpha >= 0.9999f;
            int baseLen = chunkCount / workers;
            int rem = chunkCount % workers;
            int start = 0;
            for (int w = 0; w < workers; w++)
            {
                int len = baseLen + (w < rem ? 1 : 0);
                var job = _sampleJobs[w];
                job.Chunks = _syncChunks;
                job.StartChunk = start;
                job.EndChunk = start + len;
                job.Heightmap = heightmap;
                job.FixedAlpha = fixedAlpha;
                job.UseFullAlpha = useFullAlpha;
                job.FrameId = frameId;
                job.SampledCount = 0;
                job.AnySampled = false;
                _sampleHandles[w] = scheduler.Schedule(job);
                start += len;
            }

            scheduler.Flush();
            bool any = false;
            for (int w = 0; w < workers; w++)
            {
                _sampleHandles[w].Complete();
                _sampledThisFrame += _sampleJobs[w].SampledCount;
                any |= _sampleJobs[w].AnySampled;
            }

            return any;
        }

        private sealed class HeightSampleChunkJob : IJob
        {
            public Chunk[] Chunks = Array.Empty<Chunk>();
            public int StartChunk;
            public int EndChunk;
            public IContinuousHeightmap Heightmap = null!;
            public Fix64 FixedAlpha;
            public bool UseFullAlpha;
            public int FrameId;
            public int SampledCount;
            public bool AnySampled;
            private float[] _xs = Array.Empty<float>();
            private float[] _ys = Array.Empty<float>();
            private float[] _heights = Array.Empty<float>();

            public void Execute()
            {
                int sampled = 0;
                bool any = false;
                for (int ci = StartChunk; ci < EndChunk; ci++)
                {
                    ref Chunk chunk = ref Chunks[ci];
                    int count = chunk.Count;
                    if (_xs.Length < count)
                    {
                        int next = Math.Max(64, count);
                        _xs = new float[next];
                        _ys = new float[next];
                        _heights = new float[next];
                    }

                    Span<WorldPositionCm> currentPositions = chunk.GetSpan<WorldPositionCm>();
                    Span<VisualTransform> visuals = chunk.GetSpan<VisualTransform>();
                    Span<PreviousWorldPositionCm> previousPositions = chunk.Has<PreviousWorldPositionCm>()
                        ? chunk.GetSpan<PreviousWorldPositionCm>()
                        : Span<PreviousWorldPositionCm>.Empty;
                    Span<ContinuousHeightmapSampleState> heightSampleStates = chunk.Has<ContinuousHeightmapSampleState>()
                        ? chunk.GetSpan<ContinuousHeightmapSampleState>()
                        : Span<ContinuousHeightmapSampleState>.Empty;

                    if (previousPositions.Length == 0 || UseFullAlpha)
                    {
                        for (int index = 0; index < count; index++)
                        {
                            Vector2 worldCm = currentPositions[index].Value.ToVector2();
                            _xs[index] = worldCm.X;
                            _ys[index] = worldCm.Y;
                        }
                    }
                    else
                    {
                        for (int index = 0; index < count; index++)
                        {
                            Fix64Vec2 current = currentPositions[index].Value;
                            Fix64Vec2 previous = previousPositions[index].Value;
                            Vector2 worldCm = previous == current
                                ? current.ToVector2()
                                : Fix64Vec2.Lerp(previous, current, FixedAlpha).ToVector2();
                            _xs[index] = worldCm.X;
                            _ys[index] = worldCm.Y;
                        }
                    }

                    if (!Heightmap.SampleHeightsCm(_xs.AsSpan(0, count), _ys.AsSpan(0, count), _heights.AsSpan(0, count)))
                    {
                        MarkHeightSamplesUnresolved(heightSampleStates, FrameId, count);
                        continue;
                    }

                    if (heightSampleStates.IsEmpty)
                    {
                        for (int index = 0; index < count; index++)
                        {
                            float heightCm = _heights[index];
                            if (!float.IsFinite(heightCm)) continue;
                            visuals[index].Position.Y = WorldUnits.CmToM(heightCm);
                            sampled++;
                            any = true;
                        }
                    }
                    else
                    {
                        for (int index = 0; index < count; index++)
                        {
                            float heightCm = _heights[index];
                            if (!float.IsFinite(heightCm))
                            {
                                heightSampleStates[index] = new ContinuousHeightmapSampleState { FrameId = FrameId, Sampled = 0 };
                                continue;
                            }

                            visuals[index].Position.Y = WorldUnits.CmToM(heightCm);
                            heightSampleStates[index] = new ContinuousHeightmapSampleState { FrameId = FrameId, Sampled = 1 };
                            sampled++;
                            any = true;
                        }
                    }
                }

                SampledCount = sampled;
                AnySampled = any;
            }
        }

        private void TrySyncStaticPendingFromHeightmap(IContinuousHeightmap heightmap, float alpha, int frameId)
        {
            int count = 0;
            if (TrySyncFromHeightmap(heightmap, alpha, frameId, in _staticPendingQuery, ref count))
            {
                RemoveStaticPendingMarkers(_staticPendingEntities.AsSpan(0, count));
            }
        }

        private void SyncStaticPendingToZeroHeight()
        {
            int count = 0;
            foreach (ref var chunk in _world.Query(in _staticPendingQuery))
            {
                Span<VisualTransform> visuals = chunk.GetSpan<VisualTransform>();
                foreach (int index in chunk)
                {
                    visuals[index].Position.Y = 0f;
                    AddStaticPendingEntity(ref count, chunk.Entity(index));
                }
            }

            if (count > 0)
            {
                RemoveStaticPendingMarkers(_staticPendingEntities.AsSpan(0, count));
            }
        }

        private bool TrySyncFromHeightmap(
            IContinuousHeightmap heightmap,
            float alpha,
            int frameId,
            in QueryDescription query,
            ref int staticPendingCount)
        {
            bool any = false;
            Fix64 fixedAlpha = Fix64.FromFloat(alpha);
            foreach (ref var chunk in _world.Query(in query))
            {
                int count = chunk.Count;
                EnsureProjectionCapacity(count);

                Span<WorldPositionCm> currentPositions = chunk.GetSpan<WorldPositionCm>();
                Span<VisualTransform> visuals = chunk.GetSpan<VisualTransform>();
                Span<PreviousWorldPositionCm> previousPositions = chunk.Has<PreviousWorldPositionCm>()
                    ? chunk.GetSpan<PreviousWorldPositionCm>()
                    : Span<PreviousWorldPositionCm>.Empty;
                Span<ContinuousHeightmapSampleState> heightSampleStates = chunk.Has<ContinuousHeightmapSampleState>()
                    ? chunk.GetSpan<ContinuousHeightmapSampleState>()
                    : Span<ContinuousHeightmapSampleState>.Empty;

                if (previousPositions.Length == 0)
                {
                    for (int index = 0; index < count; index++)
                    {
                        Vector2 worldCm = currentPositions[index].Value.ToVector2();
                        _projectedXs[index] = worldCm.X;
                        _projectedYs[index] = worldCm.Y;
                    }
                }
                else
                {
                    for (int index = 0; index < count; index++)
                    {
                        Vector2 worldCm = Fix64Vec2.Lerp(previousPositions[index].Value, currentPositions[index].Value, fixedAlpha).ToVector2();
                        _projectedXs[index] = worldCm.X;
                        _projectedYs[index] = worldCm.Y;
                    }
                }

                if (!heightmap.SampleHeightsCm(
                        _projectedXs.AsSpan(0, count),
                        _projectedYs.AsSpan(0, count),
                        _projectedHeights.AsSpan(0, count)))
                {
                    MarkHeightSamplesUnresolved(heightSampleStates, frameId, count);
                    continue;
                }

                if (heightSampleStates.IsEmpty)
                {
                    for (int index = 0; index < count; index++)
                    {
                        float heightCm = _projectedHeights[index];
                        if (!float.IsFinite(heightCm))
                        {
                            // Non-finite samples must not resolve PresentationStaticHeightPending.
                            continue;
                        }

                        visuals[index].Position.Y = WorldUnits.CmToM(heightCm);
                        AddStaticPendingEntity(ref staticPendingCount, chunk.Entity(index));
                        _sampledThisFrame++;
                        any = true;
                    }
                }
                else
                {
                    for (int index = 0; index < count; index++)
                    {
                        float heightCm = _projectedHeights[index];
                        if (!float.IsFinite(heightCm))
                        {
                            heightSampleStates[index] = new ContinuousHeightmapSampleState
                            {
                                FrameId = frameId,
                                Sampled = 0,
                            };
                            continue;
                        }

                        visuals[index].Position.Y = WorldUnits.CmToM(heightCm);
                        heightSampleStates[index] = new ContinuousHeightmapSampleState
                        {
                            FrameId = frameId,
                            Sampled = 1,
                        };
                        AddStaticPendingEntity(ref staticPendingCount, chunk.Entity(index));
                        _sampledThisFrame++;
                        any = true;
                    }
                }
            }

            return any;
        }

        private static void MarkHeightSamplesUnresolved(Span<ContinuousHeightmapSampleState> heightSampleStates, int frameId, int count)
        {
            if (heightSampleStates.IsEmpty)
            {
                return;
            }

            for (int index = 0; index < count; index++)
            {
                heightSampleStates[index] = new ContinuousHeightmapSampleState
                {
                    FrameId = frameId,
                    Sampled = 0,
                };
            }
        }

        private void RemoveStaticPendingMarkers(ReadOnlySpan<Entity> entities)
        {
            for (int i = 0; i < entities.Length; i++)
            {
                Entity entity = entities[i];
                if (_world.IsAlive(entity) && _world.Has<PresentationStaticHeightPending>(entity))
                {
                    _commandBuffer.Remove<PresentationStaticHeightPending>(in entity);
                }
            }

            if (entities.Length > 0)
            {
                _commandBuffer.Playback(_world);
            }
        }

        private void AddStaticPendingEntity(ref int count, Entity entity)
        {
            EnsureStaticPendingCapacity(count + 1);
            _staticPendingEntities[count++] = entity;
        }

        private bool FocusedMapDeclaresContinuousHeightmap()
        {
            if (!_globals.TryGetValue(CoreServiceKeys.MapSession.Name, out object? sessionObj) ||
                sessionObj is not MapSession session ||
                session.MapConfig is null)
            {
                return false;
            }

            return !string.IsNullOrWhiteSpace(
                MapContinuousHeightmapLoader.ResolveDeclaredAssetPath(session.MapConfig));
        }

        private void WarnMissingHeightmap()
        {
            if (_warnedMissingHeightmap)
            {
                return;
            }

            Log.Warn(in LogChannels.Presentation, "Terrain height sync requested ContinuousHeightmap, but none is registered; undeclared static pending may resolve flat while declared heightmap pending stays unresolved.");
            _warnedMissingHeightmap = true;
        }

        private void ObserveTiming(long startTimestamp)
        {
            if (_timingDiagnostics == null)
            {
                return;
            }

            double elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - startTimestamp) * 1000d / System.Diagnostics.Stopwatch.Frequency;
            _timingDiagnostics.ObserveTerrainHeightSync(elapsedMs, _sampledThisFrame);
        }

        private void EnsureProjectionCapacity(int required)
        {
            if (required <= _projectedXs.Length)
            {
                return;
            }

            int capacity = Math.Max(required, Math.Max(4, _projectedXs.Length * 2));
            Array.Resize(ref _projectedXs, capacity);
            Array.Resize(ref _projectedYs, capacity);
            Array.Resize(ref _projectedHeights, capacity);
        }

        private void EnsureStaticPendingCapacity(int required)
        {
            if (required <= _staticPendingEntities.Length)
            {
                return;
            }

            int capacity = Math.Max(required, Math.Max(256, _staticPendingEntities.Length * 2));
            Array.Resize(ref _staticPendingEntities, capacity);
        }
    }
}
