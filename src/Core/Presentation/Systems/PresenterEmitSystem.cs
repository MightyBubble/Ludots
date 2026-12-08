using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using Arch.Core;
using Arch.Core.Extensions.Dangerous;
using Arch.LowLevel.Jagged;
using Arch.System;
using Ludots.Core.Gameplay.GAS.Components;
using Ludots.Core.Mathematics;
using Ludots.Core.Presentation.Commands;
using Ludots.Core.Presentation.Components;
using Ludots.Core.Presentation.Hud;
using Ludots.Core.Presentation.Presenters;
using Ludots.Core.Presentation.Rendering;
using Ludots.Core.Presentation.Requests;
using Ludots.Core.Presentation.Surfaces;
using Ludots.Core.Client;
using Ludots.Core.Scripting;
using Ludots.Platform.Abstractions;
using Schedulers;

namespace Ludots.Core.Presentation.Systems
{
    public sealed class PresenterEmitSystem : BaseSystem<World, float>
    {
        private struct SkinnedStaticBatchLane
        {
            public bool Valid;
            public int SlotIndex;
            public float YDriftPerSecond;
            public AssetBindingConfig Asset;
            public SkinnedVisualBatchItem Template;
        }

        private struct MovableMeshFastTemplate
        {
            public bool Valid;
            public int SlotIndex;
            public int ColorParamKey;
            public float YDriftPerSecond;
            public bool IsStaticInstanceLane;
            public AssetBindingConfig Asset;
            public PrimitiveDrawItem Template;
        }

        private static readonly QueryDescription EmitQuery = new QueryDescription()
            .WithAll<PresenterState, PresenterCullState, PresenterWorldPosition, PresenterWorldRotation, PresenterWorldFacing, PresenterWorldScale, PresenterEmitCache, PerfHasEmitWork>()
            .WithNone<PerfStaticStableVisual>();

        private static readonly QueryDescription DirtyStaticEmitQuery = new QueryDescription()
            .WithAll<PresenterState, PresenterCullState, PresenterWorldPosition, PresenterWorldRotation, PresenterWorldFacing, PresenterWorldScale, PresenterEmitCache, PerfStaticStableVisual>();

        private static readonly QueryDescription DirtyRetainedRequestEmitQuery = new QueryDescription()
            .WithAll<PresenterState, PresenterCullState, PresenterWorldPosition, PresenterWorldRotation, PresenterWorldFacing, PresenterWorldScale, PresenterEmitCache, PerfRetainedPresentationRequest>();

        private static readonly QueryDescription RetainedRequestLifecycleQuery = new QueryDescription()
            .WithAll<PresenterState, PresenterCullState, PresenterEmitCache, PerfRetainedPresentationRequest, PerfRetainedPresentationRequestLifecycleTick>();

        private readonly PresenterEntityRuntime _runtime;
        private readonly Action<Entity, PresenterState> _onDestroyed;
        private readonly PresenterDefinitionRegistry _definitions;
        private readonly PresentationRequestBuffer _requests;
        private readonly Dictionary<string, object> _globals;
        private readonly PresenterAssetEmitRuntime _assetEmitter;
        private readonly StableDrawCache? _stableDrawCache;
        private readonly SkinnedVisualBatchBuffer? _skinnedVisualBatchBuffer;
        private readonly WorldHudBatchBuffer? _worldHudBuffer;
        private readonly PresenterVisualStableIdTable? _visualStableIds;
        private readonly PresentationTimingDiagnostics? _timingDiagnostics;
        private readonly List<Entity> _pendingDestroy = new(256);
        private Chunk[] _emitChunks = Array.Empty<Chunk>();
        private ParallelMovableEmitJob[] _movableEmitJobs = Array.Empty<ParallelMovableEmitJob>();
        private JobHandle[] _movableEmitHandles = Array.Empty<JobHandle>();
        private readonly Dictionary<Entity, PresentationRequestReplay> _singleRequestReplayCache = new();
        private readonly WorldHudPresentBehavior _worldHudBehavior = new();
        private int _retainedHudPositionUpdates;
        private Entity _retainedHudProjectionOwner;
        private int[] _retainedHudProjectionRequiredAttributes = Array.Empty<int>();
        private LODLevel _retainedHudProjectionLod;
        private bool _retainedHudProjectionAllowsVisibleTransientText;
        private bool _retainedHudProjectionResolved;
        private PresentPhaseResult _retainedHudProjectionResult;
        private int _retainedHudProjectionReuses;

        public PresenterEmitSystem(
            World world,
            PresenterEntityRuntime runtime,
            PresenterDefinitionRegistry definitions,
            PresentationRequestBuffer requests,
            Dictionary<string, object> globals,
            PresenterAnimatorStateBuffer animatorStates = null,
            SoundRequestBuffer soundRequests = null,
            PresentationTimingDiagnostics? timingDiagnostics = null,
            StableDrawCache? stableDrawCache = null,
            SkinnedVisualBatchBuffer? skinnedVisualBatchBuffer = null,
            WorldHudBatchBuffer? worldHudBuffer = null,
            PresenterVisualStableIdTable? visualStableIds = null)
            : base(world)
        {
            _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
            _onDestroyed = ReleaseDestroyedPresenterVisualStableIds;
            _definitions = definitions ?? throw new ArgumentNullException(nameof(definitions));
            _requests = requests ?? throw new ArgumentNullException(nameof(requests));
            _globals = globals ?? new Dictionary<string, object>();
            _timingDiagnostics = timingDiagnostics;
            _stableDrawCache = stableDrawCache;
            _skinnedVisualBatchBuffer = skinnedVisualBatchBuffer;
            _worldHudBuffer = worldHudBuffer;
            _visualStableIds = visualStableIds;
            _runtime.BindDefinitions(_definitions);
            _assetEmitter = new PresenterAssetEmitRuntime(
                world, _runtime, requests, globals, animatorStates, soundRequests, visualStableIds);
        }

        public override void Update(in float dt)
        {
            _retainedHudPositionUpdates = 0;
            _retainedHudProjectionOwner = Entity.Null;
            _retainedHudProjectionRequiredAttributes = Array.Empty<int>();
            _retainedHudProjectionResolved = false;
            _retainedHudProjectionReuses = 0;
            long start = _timingDiagnostics != null ? Stopwatch.GetTimestamp() : 0L;
            float deltaTime = dt;
            _pendingDestroy.Clear();
            _skinnedVisualBatchBuffer?.Clear();
            int cachedDefId = -1;
            PresenterDefinition? cachedDefinition = null;
            bool cachedFastDefinition = false;
            SkinnedStaticBatchLane cachedSkinnedLane = default;
            MovableMeshFastTemplate cachedMovableMeshTemplate = default;
            JaggedArray<EntityData> entityData = World.GetEntityDataArray();
            int entityDataLength = entityData.Capacity;
            int emitChunkCount = 0;
            foreach (ref var chunk in World.Query(in EmitQuery))
            {
                if (emitChunkCount >= _emitChunks.Length)
                {
                    Array.Resize(ref _emitChunks, Math.Max(64, _emitChunks.Length * 2));
                }
                _emitChunks[emitChunkCount++] = chunk;
            }

            if (emitChunkCount >= 8 && World.SharedJobScheduler is { IsMainThread: true } scheduler)
            {
                EmitChunksParallelFirst(scheduler, emitChunkCount, deltaTime, entityData, entityDataLength);
            }
            else
            {
            for (int ci = 0; ci < emitChunkCount; ci++)
            {
                ref Chunk chunk = ref _emitChunks[ci];
                ref Entity entityFirst = ref chunk.Entity(0);
                Span<PresenterState> states = chunk.GetSpan<PresenterState>();
                Span<PresenterCullState> culls = chunk.GetSpan<PresenterCullState>();
                Span<PresenterWorldPosition> positions = chunk.GetSpan<PresenterWorldPosition>();
                Span<PresenterWorldRotation> rotations = chunk.GetSpan<PresenterWorldRotation>();
                Span<PresenterWorldFacing> facings = chunk.GetSpan<PresenterWorldFacing>();
                Span<PresenterWorldScale> scales = chunk.GetSpan<PresenterWorldScale>();
                Span<PresenterEmitCache> emitCaches = chunk.GetSpan<PresenterEmitCache>();
                bool hasAnimatorSlots = chunk.Has<PresenterAnimatorSlot>();
                Span<PresenterAnimatorSlot> animatorSlots = hasAnimatorSlots
                    ? chunk.GetSpan<PresenterAnimatorSlot>()
                    : default;
                bool hasVectorParams = chunk.Has<PresenterVectorParams>();
                Span<PresenterVectorParams> vectorParams = hasVectorParams
                    ? chunk.GetSpan<PresenterVectorParams>()
                    : default;
                bool hasVectorDefaults = chunk.Has<PresenterVectorDefaults>();
                Span<PresenterVectorDefaults> vectorDefaults = hasVectorDefaults
                    ? chunk.GetSpan<PresenterVectorDefaults>()
                    : default;
                bool hasParent = chunk.Has<PresenterParent>();

                foreach (int index in chunk)
                {
                    Entity entity = Unsafe.Add(ref entityFirst, index);
                    ref PresenterState state = ref states[index];
                    ResolveCachedDefinition(
                        state.DefId,
                        ref cachedDefId,
                        ref cachedDefinition,
                        ref cachedFastDefinition,
                        ref cachedSkinnedLane,
                        ref cachedMovableMeshTemplate);

                    if (cachedDefinition == null)
                    {
                        RemoveReplayCache(entity);
                        continue;
                    }

                    if (cachedFastDefinition)
                    {
                        if (cachedSkinnedLane.Valid)
                        {
                            ProcessSkinnedStaticBatchChunkEntity(
                                entity,
                                ref state,
                                cachedDefinition,
                                in cachedSkinnedLane,
                                ref culls[index],
                                ref positions[index],
                                ref rotations[index],
                                ref facings[index],
                                ref scales[index],
                                ref emitCaches[index],
                                deltaTime,
                                hasAnimatorSlots ? animatorSlots[index].Value : -1);
                        }
                        else if (cachedMovableMeshTemplate.Valid)
                        {
                            ProcessMovableMeshFastChunkEntity(
                                entity,
                                ref state,
                                in cachedMovableMeshTemplate,
                                ref culls[index],
                                ref positions[index],
                                ref rotations[index],
                                ref scales[index],
                                ref emitCaches[index],
                                deltaTime,
                                entityData,
                                entityDataLength,
                                hasVectorParams,
                                vectorParams,
                                hasVectorDefaults,
                                vectorDefaults,
                                hasParent,
                                index);
                        }
                        else
                        {
                            ProcessSingleVisualProxyFastChunkEntity(
                                entity,
                                ref state,
                                cachedDefinition,
                                ref culls[index],
                                ref positions[index],
                                ref rotations[index],
                                ref facings[index],
                                ref scales[index],
                                ref emitCaches[index],
                                deltaTime,
                                hasAnimatorSlots ? animatorSlots[index].Value : -1);
                        }

                        continue;
                    }

                    ProcessEmitEntity(
                        entity,
                        ref state,
                        ref culls[index],
                        ref positions[index],
                        ref rotations[index],
                        ref facings[index],
                        ref scales[index],
                        ref emitCaches[index],
                        deltaTime,
                        clearDirtyAfterProcessing: false);
                }
            }
            }

            ProcessDirtyStaticEmitEntities();
            ProcessDirtyRetainedPresentationRequestEntities();
            ProcessRetainedPresentationRequestLifecycleEntities(deltaTime);
            ProcessInlineHudPresenters();

            for (int i = 0; i < _pendingDestroy.Count; i++)
            {
                Entity presenter = _pendingDestroy[i];
                if (World.IsAlive(presenter))
                {
                    _runtime.Destroy(presenter, _onDestroyed);
                }
            }

            if (_timingDiagnostics != null)
            {
                _timingDiagnostics.ObservePresenterRetainedHudPositionUpdates(_retainedHudPositionUpdates);
                _timingDiagnostics.ObservePresenterRetainedHudProjectionReuses(_retainedHudProjectionReuses);
                _timingDiagnostics.ObservePresenterEmit((Stopwatch.GetTimestamp() - start) * 1000d / Stopwatch.Frequency);
            }
        }

        private void ReleaseDestroyedPresenterVisualStableIds(Entity presenter, PresenterState state)
        {
            if (_definitions.TryGet(state.DefId, out PresenterDefinition definition) &&
                World.IsAlive(presenter) &&
                World.Has<PresenterEmitCache>(presenter))
            {
                ref PresenterEmitCache emitCache = ref World.Get<PresenterEmitCache>(presenter);
                RemoveStableCacheIfPresent(in state, in definition, ref emitCache);
            }

            if (_worldHudBuffer != null &&
                World.IsAlive(presenter) &&
                World.TryGet<PresenterInlineHud>(presenter, out PresenterInlineHud inline))
            {
                foreach (PresenterInlineHudDescriptor descriptor in inline.Descriptors)
                {
                    _worldHudBuffer.Remove(HudItemIdentity.ComposePresenterStableId(
                        state.StableId, descriptor.Kind, descriptor.DefinitionId, descriptor.SlotIndex));
                }
            }

            _visualStableIds?.ReleasePresenter(state.StableId);
        }

        private void ResolveCachedDefinition(
            int definitionId,
            ref int cachedDefId,
            ref PresenterDefinition? cachedDefinition,
            ref bool cachedFastDefinition,
            ref SkinnedStaticBatchLane cachedSkinnedLane,
            ref MovableMeshFastTemplate cachedMovableMeshTemplate)
        {
            if (definitionId == cachedDefId)
            {
                return;
            }

            cachedDefId = definitionId;
            cachedDefinition = _definitions.TryGet(definitionId, out PresenterDefinition definition)
                ? definition
                : null;
            cachedFastDefinition = cachedDefinition != null && IsVisualProxyFastDefinition(cachedDefinition);
            cachedSkinnedLane = BuildSkinnedStaticBatchLane(definitionId, cachedDefinition, cachedFastDefinition);
            cachedMovableMeshTemplate = BuildMovableMeshFastTemplate(definitionId, cachedDefinition, cachedFastDefinition);
        }

        private MovableMeshFastTemplate BuildMovableMeshFastTemplate(
            int definitionId,
            PresenterDefinition? definition,
            bool fastDefinition)
        {
            MovableMeshFastTemplate fast = default;
            if (!fastDefinition || !definition!.SupportsSingleVisualProxyFastEmit)
            {
                return fast;
            }

            int behaviorIndex = definition.SingleVisualProxyFastBehaviorIndex;
            if ((uint)behaviorIndex >= (uint)definition.Behaviors.Length)
            {
                return fast;
            }

            ref readonly BehaviorSlot slot = ref definition.Behaviors[behaviorIndex];
            ref readonly AssetBindingConfig asset = ref slot.AssetBinding;
            if (asset.AssetKind != AssetKind.Mesh || asset.Mobility != VisualMobility.Movable)
            {
                return fast;
            }

            VisualRenderPath renderPath = asset.RenderPath;
            if (renderPath == VisualRenderPath.None ||
                renderPath.IsSkinnedLane() ||
                renderPath.SupportsAnimatorPackedState())
            {
                return fast;
            }

            if (asset.VisibilityParamKey >= 0 ||
                asset.AssetIdParamKey >= 0 ||
                asset.AssetSwapParamKey >= 0 ||
                asset.MaterialParamKey >= 0 ||
                asset.ScaleParamKey >= 0 ||
                slot.Style.AlphaPolicy == BehaviorAlphaPolicy.FadeOverLifetime)
            {
                return fast;
            }

            MaterialCustomDataSlotBinding[] customDataSlots = asset.MaterialCustomData.Slots;
            if (customDataSlots != null && customDataSlots.Length > 0)
            {
                return fast;
            }

            fast.Valid = true;
            fast.SlotIndex = slot.SlotIndex;
            fast.ColorParamKey = asset.ColorParamKey;
            fast.YDriftPerSecond = slot.Motion.YDriftPerSecond;
            fast.IsStaticInstanceLane = renderPath.IsStaticInstanceLane();
            fast.Asset = asset;
            fast.Template = new PrimitiveDrawItem
            {
                MeshAssetId = asset.AssetId,
                Color = ResolveAuthoredColor(in slot),
                MaterialId = asset.MaterialId,
                TemplateId = definitionId,
                AnimationProfileId = definition.AnimationProfileId,
                RenderPath = renderPath,
                AssetKind = asset.AssetKind,
                SurfaceLayerKey = asset.SurfaceLayerKey,
                SortId = asset.SortId,
                MaterialCustomData = default,
                Animator = default,
                AnimationOverlay = default,
                Visibility = VisualVisibility.Visible,
                Mobility = VisualMobility.Movable,
                Flags = VisualRuntimeFlags.Visible,
            };
            return fast;
        }

        private void ProcessMovableMeshFastChunkEntity(
            Entity entity,
            ref PresenterState state,
            in MovableMeshFastTemplate fast,
            ref PresenterCullState cull,
            ref PresenterWorldPosition position,
            ref PresenterWorldRotation rotation,
            ref PresenterWorldScale scale,
            ref PresenterEmitCache emitCache,
            float deltaTime,
            JaggedArray<EntityData> entityData,
            int entityDataLength,
            bool hasVectorParams,
            Span<PresenterVectorParams> vectorParams,
            bool hasVectorDefaults,
            Span<PresenterVectorDefaults> vectorDefaults,
            bool hasParent,
            int index)
        {
            state.Elapsed += deltaTime;

            if (state.AnchorKind == PresentationAnchorKind.Entity)
            {
                Entity owner = state.OwnerEntity;
                if ((uint)owner.Id >= (uint)entityDataLength ||
                    entityData[owner.Id].Archetype == null ||
                    entityData[owner.Id].Version != owner.Version)
                {
                    RemoveReplayCache(entity);
                    _pendingDestroy.Add(entity);
                    UpdateEmitCache(
                        ref emitCache,
                        state.Version,
                        position.Value,
                        ownerCullVisible: false,
                        cull.LOD,
                        stableVisualPresent: 0,
                        retainedRequestPresent: 0);
                    return;
                }
            }

            if (!cull.OwnerCullVisible)
            {
                RemoveReplayCache(entity);
                UpdateEmitCache(
                    ref emitCache,
                    state.Version,
                    position.Value,
                    ownerCullVisible: false,
                    cull.LOD,
                    stableVisualPresent: 0,
                    retainedRequestPresent: 0);
                return;
            }

            if (IsBehaviorActive(state.BehaviorActiveMask, fast.SlotIndex))
            {
                bool lodVisible = !fast.Asset.HasMaxLod || cull.LOD <= fast.Asset.MaxLod;
                if (lodVisible)
                {
                PrimitiveDrawItem item = fast.Template;
                Vector3 resolvedPosition = fast.YDriftPerSecond == 0f
                    ? position.Value
                    : PresenterAssetEmitRuntime.ResolvePosition(in state, position.Value, fast.YDriftPerSecond);
                item.Position = ResolveAssetPosition(resolvedPosition, rotation.Value, scale.Value, in fast.Asset);
                item.Rotation = ResolveAssetRotation(in fast.Asset, rotation.Value);
                item.Scale = AssetBindingVisualScale.Resolve(in fast.Asset, scale.Value, 1f);
                if (fast.ColorParamKey >= 0)
                {
                    if (hasVectorParams && vectorParams[index].TryGet(fast.ColorParamKey, out Vector4 overrideColor))
                    {
                        item.Color = overrideColor;
                    }
                    else if (hasVectorDefaults && vectorDefaults[index].TryGet(fast.ColorParamKey, out Vector4 defaultColor))
                    {
                        item.Color = defaultColor;
                    }
                    else if (hasParent && _runtime.TryResolveVector(entity, fast.ColorParamKey, out Vector4 inheritedColor))
                    {
                        item.Color = inheritedColor;
                    }
                    else
                    {
                        item.Color = RequireVectorParam(entity, fast.ColorParamKey, "AssetBinding.colorParamKey");
                    }
                }

                item.OwnerStableId = state.OwnerStableId;
                item.StableId = PresenterBehaviorRuntimeUtility.ComposeVisualStableId(
                    state.StableId,
                    fast.SlotIndex,
                    fast.Asset.AssetKind,
                    state.DefId);
                item.LOD = cull.LOD;
                var proxy = new PresentationVisualProxy
                {
                    ProxyKind = PresentationVisualProxyKind.Presenter,
                    Payload = item.Payload,
                    Mobility = item.Mobility,
                    Flags = item.Flags,
                    LOD = item.LOD,
                };
                _requests.AddVisualProxy(state.OwnerEntity, in proxy);
                }
            }

            UpdateEmitCache(
                ref emitCache,
                state.Version,
                position.Value,
                ownerCullVisible: true,
                cull.LOD,
                stableVisualPresent: 0,
                retainedRequestPresent: 0);
        }

        private void EmitChunksParallelFirst(
            JobScheduler scheduler,
            int emitChunkCount,
            float deltaTime,
            JaggedArray<EntityData> entityData,
            int entityDataLength)
        {
            int workers = Math.Min(Math.Clamp(Environment.ProcessorCount / 2, 2, 8), emitChunkCount);
            if (_movableEmitJobs.Length < workers)
            {
                var jobs = new ParallelMovableEmitJob[workers];
                for (int i = 0; i < _movableEmitJobs.Length; i++) jobs[i] = _movableEmitJobs[i];
                for (int i = _movableEmitJobs.Length; i < workers; i++) jobs[i] = new ParallelMovableEmitJob();
                _movableEmitJobs = jobs;
                _movableEmitHandles = new JobHandle[workers];
            }

            int baseLen = emitChunkCount / workers;
            int rem = emitChunkCount % workers;
            int start = 0;
            for (int w = 0; w < workers; w++)
            {
                int len = baseLen + (w < rem ? 1 : 0);
                var job = _movableEmitJobs[w];
                job.System = this;
                job.Chunks = _emitChunks;
                job.StartChunk = start;
                job.EndChunk = start + len;
                job.DeltaTime = deltaTime;
                job.EntityData = entityData;
                job.EntityDataLength = entityDataLength;
                job.ItemCount = 0;
                job.StaticLaneCount = 0;
                job.FallbackCount = 0;
                _movableEmitHandles[w] = scheduler.Schedule(job);
                start += len;
            }

            scheduler.Flush();
            int totalItems = 0;
            int totalStaticLane = 0;
            for (int w = 0; w < workers; w++)
            {
                _movableEmitHandles[w].Complete();
                totalItems += _movableEmitJobs[w].ItemCount;
                totalStaticLane += _movableEmitJobs[w].StaticLaneCount;
            }

            if (totalItems > 0)
            {
                Span<PrimitiveDrawItem> dst = _requests.ReserveDirectMovablePrimitives(totalItems, totalStaticLane);
                if (totalItems >= 4096)
                {
                    CopyWorkerItemsParallel(scheduler, workers, dst);
                }
                else
                {
                    int offset = 0;
                    for (int w = 0; w < workers; w++)
                    {
                        var job = _movableEmitJobs[w];
                        if (job.ItemCount > 0)
                        {
                            job.Items.AsSpan(0, job.ItemCount).CopyTo(dst.Slice(offset, job.ItemCount));
                            offset += job.ItemCount;
                        }
                    }
                }
            }

            int cachedDefId = -1;
            PresenterDefinition? cachedDefinition = null;
            bool cachedFastDefinition = false;
            SkinnedStaticBatchLane cachedSkinnedLane = default;
            MovableMeshFastTemplate cachedMovableMeshTemplate = default;
            for (int w = 0; w < workers; w++)
            {
                var job = _movableEmitJobs[w];
                int fallbackCount = job.FallbackCount;
                for (int f = 0; f < fallbackCount; f++)
                {
                    (int ci, int index) = job.Fallbacks[f];
                    ref Chunk chunk = ref _emitChunks[ci];
                    ref Entity entityFirst = ref chunk.Entity(0);
                    Span<PresenterState> states = chunk.GetSpan<PresenterState>();
                    Span<PresenterCullState> culls = chunk.GetSpan<PresenterCullState>();
                    Span<PresenterWorldPosition> positions = chunk.GetSpan<PresenterWorldPosition>();
                    Span<PresenterWorldRotation> rotations = chunk.GetSpan<PresenterWorldRotation>();
                    Span<PresenterWorldFacing> facings = chunk.GetSpan<PresenterWorldFacing>();
                    Span<PresenterWorldScale> scales = chunk.GetSpan<PresenterWorldScale>();
                    Span<PresenterEmitCache> emitCaches = chunk.GetSpan<PresenterEmitCache>();
                    bool hasAnimatorSlots = chunk.Has<PresenterAnimatorSlot>();
                    Span<PresenterAnimatorSlot> animatorSlots = hasAnimatorSlots ? chunk.GetSpan<PresenterAnimatorSlot>() : default;

                    Entity entity = Unsafe.Add(ref entityFirst, index);
                    ref PresenterState state = ref states[index];
                    ResolveCachedDefinition(
                        state.DefId,
                        ref cachedDefId,
                        ref cachedDefinition,
                        ref cachedFastDefinition,
                        ref cachedSkinnedLane,
                        ref cachedMovableMeshTemplate);
                    if (cachedDefinition == null)
                    {
                        RemoveReplayCache(entity);
                        continue;
                    }

                    if (cachedFastDefinition)
                    {
                        if (cachedSkinnedLane.Valid)
                        {
                            ProcessSkinnedStaticBatchChunkEntity(
                                entity, ref state, cachedDefinition, in cachedSkinnedLane,
                                ref culls[index], ref positions[index], ref rotations[index],
                                ref facings[index], ref scales[index], ref emitCaches[index],
                                deltaTime, hasAnimatorSlots ? animatorSlots[index].Value : -1);
                        }
                        else
                        {
                            ProcessSingleVisualProxyFastChunkEntity(
                                entity, ref state, cachedDefinition,
                                ref culls[index], ref positions[index], ref rotations[index],
                                ref facings[index], ref scales[index], ref emitCaches[index],
                                deltaTime, hasAnimatorSlots ? animatorSlots[index].Value : -1);
                        }
                        continue;
                    }

                    ProcessEmitEntity(
                        entity, ref state, ref culls[index], ref positions[index],
                        ref rotations[index], ref facings[index], ref scales[index],
                        ref emitCaches[index], deltaTime, clearDirtyAfterProcessing: false);
                }
            }
        }

        private sealed class ParallelMovableEmitJob : IJob
        {
            public PresenterEmitSystem System = null!;
            public Chunk[] Chunks = Array.Empty<Chunk>();
            public int StartChunk;
            public int EndChunk;
            public float DeltaTime;
            public JaggedArray<EntityData> EntityData = null!;
            public int EntityDataLength;
            public PrimitiveDrawItem[] Items = new PrimitiveDrawItem[1024];
            public int ItemCount;
            public int StaticLaneCount;
            public (int ChunkIndex, int Row)[] Fallbacks = new (int, int)[64];
            public int FallbackCount;

            public void Execute()
            {
                int itemCount = 0;
                int staticLaneCount = 0;
                int fallbackCount = 0;
                int cachedDefId = -1;
                MovableMeshFastTemplate fast = default;
                PresenterDefinitionRegistry definitions = System._definitions;

                for (int ci = StartChunk; ci < EndChunk; ci++)
                {
                    ref Chunk chunk = ref Chunks[ci];
                    int count = chunk.Count;
                    Span<PresenterState> states = chunk.GetSpan<PresenterState>();
                    Span<PresenterCullState> culls = chunk.GetSpan<PresenterCullState>();
                    Span<PresenterWorldPosition> positions = chunk.GetSpan<PresenterWorldPosition>();
                    Span<PresenterWorldRotation> rotations = chunk.GetSpan<PresenterWorldRotation>();
                    Span<PresenterWorldScale> scales = chunk.GetSpan<PresenterWorldScale>();
                    Span<PresenterEmitCache> emitCaches = chunk.GetSpan<PresenterEmitCache>();
                    bool hasVectorParams = chunk.Has<PresenterVectorParams>();
                    Span<PresenterVectorParams> vectorParams = hasVectorParams ? chunk.GetSpan<PresenterVectorParams>() : default;
                    bool hasVectorDefaults = chunk.Has<PresenterVectorDefaults>();
                    Span<PresenterVectorDefaults> vectorDefaults = hasVectorDefaults ? chunk.GetSpan<PresenterVectorDefaults>() : default;
                    bool hasParent = chunk.Has<PresenterParent>();
                    Span<PresenterParent> parents = hasParent ? chunk.GetSpan<PresenterParent>() : default;

                    for (int index = count - 1; index >= 0; index--)
                    {
                        ref PresenterState state = ref states[index];
                        if (state.DefId != cachedDefId)
                        {
                            cachedDefId = state.DefId;
                            PresenterDefinition? def = definitions.TryGet(cachedDefId, out PresenterDefinition found) ? found : null;
                            bool isFastDef = def != null && IsVisualProxyFastDefinition(def);
                            fast = System.BuildMovableMeshFastTemplate(cachedDefId, def, isFastDef);
                        }

                        if (!fast.Valid || (hasParent && parents[index].Parent != Entity.Null))
                        {
                            AddFallback(ci, index, ref fallbackCount);
                            continue;
                        }

                        if (state.AnchorKind == PresentationAnchorKind.Entity)
                        {
                            Entity owner = state.OwnerEntity;
                            if ((uint)owner.Id >= (uint)EntityDataLength ||
                                EntityData[owner.Id].Archetype == null ||
                                EntityData[owner.Id].Version != owner.Version)
                            {
                                AddFallback(ci, index, ref fallbackCount);
                                continue;
                            }
                        }

                        ref PresenterCullState cull = ref culls[index];
                        if (!cull.OwnerCullVisible)
                        {
                            AddFallback(ci, index, ref fallbackCount);
                            continue;
                        }

                        if (IsBehaviorActive(state.BehaviorActiveMask, fast.SlotIndex) &&
                            (!fast.Asset.HasMaxLod || cull.LOD <= fast.Asset.MaxLod))
                        {
                            PrimitiveDrawItem item = fast.Template;
                            if (fast.ColorParamKey >= 0)
                            {
                                if (hasVectorParams && vectorParams[index].TryGet(fast.ColorParamKey, out Vector4 overrideColor))
                                {
                                    item.Color = overrideColor;
                                }
                                else if (hasVectorDefaults && vectorDefaults[index].TryGet(fast.ColorParamKey, out Vector4 defaultColor))
                                {
                                    item.Color = defaultColor;
                                }
                                else
                                {
                                    AddFallback(ci, index, ref fallbackCount);
                                    continue;
                                }
                            }

                            state.Elapsed += DeltaTime;
                            Vector3 resolvedPosition = fast.YDriftPerSecond == 0f
                                ? positions[index].Value
                                : PresenterAssetEmitRuntime.ResolvePosition(in state, positions[index].Value, fast.YDriftPerSecond);
                            item.Position = ResolveAssetPosition(resolvedPosition, rotations[index].Value, scales[index].Value, in fast.Asset);
                            item.Rotation = ResolveAssetRotation(in fast.Asset, rotations[index].Value);
                            item.Scale = AssetBindingVisualScale.Resolve(in fast.Asset, scales[index].Value, 1f);

                            item.OwnerStableId = state.OwnerStableId;
                            item.StableId = PresenterBehaviorRuntimeUtility.ComposeVisualStableId(
                                state.StableId,
                                fast.SlotIndex,
                                fast.Asset.AssetKind,
                                state.DefId);
                            item.LOD = cull.LOD;
                            if (itemCount >= Items.Length)
                            {
                                Array.Resize(ref Items, Items.Length * 2);
                            }
                            Items[itemCount++] = item;
                            if (fast.IsStaticInstanceLane)
                            {
                                staticLaneCount++;
                            }
                        }
                        else
                        {
                            state.Elapsed += DeltaTime;
                        }

                        UpdateEmitCache(
                            ref emitCaches[index],
                            state.Version,
                            positions[index].Value,
                            ownerCullVisible: true,
                            cull.LOD,
                            stableVisualPresent: 0,
                            retainedRequestPresent: 0);
                    }
                }

                ItemCount = itemCount;
                StaticLaneCount = staticLaneCount;
                FallbackCount = fallbackCount;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private void AddFallback(int ci, int row, ref int fallbackCount)
            {
                if (fallbackCount >= Fallbacks.Length)
                {
                    Array.Resize(ref Fallbacks, Fallbacks.Length * 2);
                }
                Fallbacks[fallbackCount++] = (ci, row);
            }
        }

        private CopyWorkerItemsJob[] _workerCopyJobs = Array.Empty<CopyWorkerItemsJob>();
        private JobHandle[] _workerCopyHandles = Array.Empty<JobHandle>();

        private unsafe void CopyWorkerItemsParallel(JobScheduler scheduler, int workers, Span<PrimitiveDrawItem> dst)
        {
            if (_workerCopyJobs.Length < workers)
            {
                var jobs = new CopyWorkerItemsJob[workers];
                for (int i = 0; i < _workerCopyJobs.Length; i++) jobs[i] = _workerCopyJobs[i];
                for (int i = _workerCopyJobs.Length; i < workers; i++) jobs[i] = new CopyWorkerItemsJob();
                _workerCopyJobs = jobs;
                _workerCopyHandles = new JobHandle[workers];
            }

            fixed (PrimitiveDrawItem* pDst = dst)
            {
                int offset = 0;
                int scheduled = 0;
                for (int w = 0; w < workers; w++)
                {
                    var emitJob = _movableEmitJobs[w];
                    int count = emitJob.ItemCount;
                    if (count <= 0) continue;
                    var copyJob = _workerCopyJobs[scheduled];
                    copyJob.Source = emitJob.Items;
                    copyJob.Dst = pDst + offset;
                    copyJob.Count = count;
                    _workerCopyHandles[scheduled] = scheduler.Schedule(copyJob);
                    scheduled++;
                    offset += count;
                }

                scheduler.Flush();
                for (int i = 0; i < scheduled; i++) _workerCopyHandles[i].Complete();
            }
        }

        private sealed unsafe class CopyWorkerItemsJob : IJob
        {
            public PrimitiveDrawItem[] Source = Array.Empty<PrimitiveDrawItem>();
            public PrimitiveDrawItem* Dst;
            public int Count;

            public void Execute()
            {
                fixed (PrimitiveDrawItem* pSrc = Source)
                {
                    long bytes = (long)Count * sizeof(PrimitiveDrawItem);
                    Buffer.MemoryCopy(pSrc, Dst, bytes, bytes);
                }
            }
        }

        private SkinnedStaticBatchLane BuildSkinnedStaticBatchLane(
            int definitionId,
            PresenterDefinition? definition,
            bool fastDefinition)
        {
            SkinnedStaticBatchLane lane = default;
            if (_skinnedVisualBatchBuffer == null ||
                !fastDefinition ||
                !definition!.SupportsSingleVisualProxyFastEmit)
            {
                return lane;
            }

            int behaviorIndex = definition.SingleVisualProxyFastBehaviorIndex;
            if ((uint)behaviorIndex >= (uint)definition.Behaviors.Length)
            {
                return lane;
            }

            ref readonly BehaviorSlot slot = ref definition.Behaviors[behaviorIndex];
            ref readonly AssetBindingConfig asset = ref slot.AssetBinding;
            if (asset.AssetKind != AssetKind.SkinnedMesh)
            {
                return lane;
            }

            VisualRenderPath renderPath = asset.RenderPath;
            if (renderPath == VisualRenderPath.None || !renderPath.IsSkinnedLane())
            {
                return lane;
            }

            if (asset.VisibilityParamKey >= 0 ||
                asset.AssetIdParamKey >= 0 ||
                asset.AssetSwapParamKey >= 0 ||
                asset.ColorParamKey >= 0 ||
                asset.MaterialParamKey >= 0 ||
                asset.ScaleParamKey >= 0)
            {
                return lane;
            }

            MaterialCustomDataSlotBinding[] customDataSlots = asset.MaterialCustomData.Slots;
            if (customDataSlots != null && customDataSlots.Length > 0)
            {
                return lane;
            }

            lane.Valid = true;
            lane.SlotIndex = slot.SlotIndex;
            lane.YDriftPerSecond = slot.Motion.YDriftPerSecond;
            lane.Asset = asset;
            lane.Template = new SkinnedVisualBatchItem
            {
                MeshAssetId = asset.AssetId,
                Color = ResolveAuthoredColor(in slot),
                MaterialId = asset.MaterialId,
                TemplateId = definitionId,
                AnimationProfileId = definition.AnimationProfileId,
                RenderPath = renderPath,
                AssetKind = asset.AssetKind,
                SurfaceLayerKey = asset.SurfaceLayerKey,
                SortId = asset.SortId,
                MaterialCustomData = default,
                Visibility = VisualVisibility.Visible,
            };
            return lane;
        }

        private void ProcessSkinnedStaticBatchChunkEntity(
            Entity entity,
            ref PresenterState state,
            PresenterDefinition definition,
            in SkinnedStaticBatchLane lane,
            ref PresenterCullState cull,
            ref PresenterWorldPosition position,
            ref PresenterWorldRotation rotation,
            ref PresenterWorldFacing facing,
            ref PresenterWorldScale scale,
            ref PresenterEmitCache emitCache,
            float deltaTime,
            int animatorSlot)
        {
            state.Elapsed += deltaTime;

            if (state.AnchorKind == PresentationAnchorKind.Entity && !World.IsAlive(state.OwnerEntity))
            {
                RemoveReplayCache(entity);
                _pendingDestroy.Add(entity);
                UpdateEmitCache(
                    ref emitCache,
                    state.Version,
                    position.Value,
                    ownerCullVisible: false,
                    cull.LOD,
                    stableVisualPresent: 0,
                    retainedRequestPresent: 0);
                return;
            }

            if (!cull.OwnerCullVisible)
            {
                RemoveReplayCache(entity);
                UpdateEmitCache(
                    ref emitCache,
                    state.Version,
                    position.Value,
                    ownerCullVisible: false,
                    cull.LOD,
                    stableVisualPresent: 0,
                    retainedRequestPresent: 0);
                return;
            }

            bool behaviorActive = IsBehaviorActive(state.BehaviorActiveMask, lane.SlotIndex);
            bool lodCulled = lane.Asset.HasMaxLod && cull.LOD > lane.Asset.MaxLod;
            if (behaviorActive && animatorSlot >= 0 && !lodCulled)
            {
                if (!_skinnedVisualBatchBuffer!.TryReserveDirect(out int reservedIndex))
                {
                    throw new InvalidOperationException(
                        $"Skinned visual batch buffer overflowed while fast-emitting stableId={state.StableId}, definitionId={state.DefId}.");
                }

                ref SkinnedVisualBatchItem item = ref _skinnedVisualBatchBuffer.ReservedItem(reservedIndex);
                item = lane.Template;
                Vector3 resolvedPosition = PresenterAssetEmitRuntime.ResolvePosition(in state, position.Value, lane.YDriftPerSecond);
                item.Position = ResolveAssetPosition(resolvedPosition, rotation.Value, scale.Value, in lane.Asset);
                item.Rotation = ResolveAssetRotation(in lane.Asset, rotation.Value);
                item.Scale = AssetBindingVisualScale.Resolve(in lane.Asset, scale.Value, 1f);
                item.OwnerStableId = state.OwnerStableId;
                item.StableId = PresenterBehaviorRuntimeUtility.ComposeVisualStableId(
                    state.StableId,
                    lane.SlotIndex,
                    lane.Asset.AssetKind,
                    state.DefId);
                item.Animator = _assetEmitter.GetAnimatorPackedStateBySlot(animatorSlot);
                item.AnimationOverlay = _assetEmitter.GetAnimationOverlayBySlot(animatorSlot);
                item.LOD = cull.LOD;
            }
            else if (behaviorActive)
            {
                EmitVisualProxyFast(
                    entity,
                    in state,
                    definition,
                    cull.LOD,
                    ownerCullVisible: true,
                    position.Value,
                    rotation.Value,
                    in facing,
                    scale.Value,
                    animatorSlot);
            }

            UpdateEmitCache(
                ref emitCache,
                state.Version,
                position.Value,
                ownerCullVisible: true,
                cull.LOD,
                stableVisualPresent: 0,
                retainedRequestPresent: 0);
        }

        private void ProcessDirtyRetainedPresentationRequestEntities()
        {
            if (!_runtime.HasDirtyRetainedPresentationRequests)
            {
                _runtime.ClearConsumedRetainedPresentationDirtyEntities();
                _timingDiagnostics?.ObservePresenterEmitRetainedBreakdown(processMs: 0d, dirtyCount: 0);
                _timingDiagnostics?.ObservePresenterEmitRetainedDirectPath(directHits: 0, fullPathCount: 0, directMisses: 0);
                return;
            }

            long processStart = _timingDiagnostics != null ? Stopwatch.GetTimestamp() : 0L;
            ReadOnlySpan<Entity> dirtyEntities = _runtime.RetainedPresentationDirtyEntities;
            if (!dirtyEntities.IsEmpty)
            {
                int dirtyCount = ProcessRetainedPresentationDirtyList(
                    dirtyEntities,
                    out int directHits,
                    out int fullPathCount,
                    out int directMisses);
                _runtime.ClearConsumedRetainedPresentationDirtyEntities();
                if (_timingDiagnostics != null)
                {
                    _timingDiagnostics.ObservePresenterEmitRetainedBreakdown(
                        (Stopwatch.GetTimestamp() - processStart) * 1000d / Stopwatch.Frequency,
                        dirtyCount);
                    _timingDiagnostics.ObservePresenterEmitRetainedDirectPath(directHits, fullPathCount, directMisses);
                }

                return;
            }

            int cachedDefId = -1;
            PresenterDefinition? cachedDefinition = null;
            int scannedDirtyCount = 0;
            foreach (ref var chunk in World.Query(in DirtyRetainedRequestEmitQuery))
            {
                ref Entity entityFirst = ref chunk.Entity(0);
                var states = chunk.GetSpan<PresenterState>();
                var culls = chunk.GetSpan<PresenterCullState>();
                var positions = chunk.GetSpan<PresenterWorldPosition>();
                var rotations = chunk.GetSpan<PresenterWorldRotation>();
                var facings = chunk.GetSpan<PresenterWorldFacing>();
                var scales = chunk.GetSpan<PresenterWorldScale>();
                var emitCaches = chunk.GetSpan<PresenterEmitCache>();
                foreach (var index in chunk)
                {
                    if (emitCaches[index].RetainedDirty == 0)
                    {
                        continue;
                    }

                    scannedDirtyCount++;
                    Entity entity = Unsafe.Add(ref entityFirst, index);
                    ref PresenterState state = ref states[index];
                    if (state.DefId != cachedDefId)
                    {
                        cachedDefId = state.DefId;
                        cachedDefinition = _definitions.TryGet(state.DefId, out PresenterDefinition definition)
                            ? definition
                            : null;
                    }

                    if (cachedDefinition == null)
                    {
                        _runtime.ClearStaticDirty(entity);
                        continue;
                    }

                    ProcessEmitEntity(
                        entity,
                        ref state,
                        ref culls[index],
                        ref positions[index],
                        ref rotations[index],
                        ref facings[index],
                        ref scales[index],
                        ref emitCaches[index],
                        deltaTime: 0f,
                        clearDirtyAfterProcessing: true);
                }
            }

            if (_timingDiagnostics != null)
            {
                _timingDiagnostics.ObservePresenterEmitRetainedBreakdown(
                    (Stopwatch.GetTimestamp() - processStart) * 1000d / Stopwatch.Frequency,
                    scannedDirtyCount);
                _timingDiagnostics.ObservePresenterEmitRetainedDirectPath(directHits: 0, fullPathCount: scannedDirtyCount, directMisses: 0);
            }
        }

        private int ProcessRetainedPresentationDirtyList(
            ReadOnlySpan<Entity> dirtyEntities,
            out int directHits,
            out int fullPathCount,
            out int directMisses)
        {
            int cachedDefId = -1;
            PresenterDefinition? cachedDefinition = null;
            int dirtyCount = 0;
            directHits = 0;
            fullPathCount = 0;
            directMisses = 0;
            for (int i = 0; i < dirtyEntities.Length; i++)
            {
                Entity entity = dirtyEntities[i];
                if (!World.IsAlive(entity) ||
                    !World.Has<PresenterState>(entity) ||
                    !World.Has<PresenterEmitCache>(entity))
                {
                    continue;
                }

                ref PresenterEmitCache emitCache = ref World.Get<PresenterEmitCache>(entity);
                if (emitCache.RetainedDirty == 0)
                {
                    continue;
                }

                if (TryUpdateRetainedWorldHudPositionOnly(entity, ref emitCache))
                {
                    dirtyCount++;
                    directHits++;
                    continue;
                }

                ref PresenterState state = ref World.Get<PresenterState>(entity);
                if (state.DefId != cachedDefId)
                {
                    cachedDefId = state.DefId;
                    cachedDefinition = _definitions.TryGet(state.DefId, out PresenterDefinition definition)
                        ? definition
                        : null;
                }

                if (cachedDefinition == null)
                {
                    _runtime.ClearStaticDirty(entity);
                    continue;
                }

                if (!World.Has<PresenterCullState>(entity) ||
                    !World.Has<PresenterWorldPosition>(entity) ||
                    !World.Has<PresenterWorldRotation>(entity) ||
                    !World.Has<PresenterWorldFacing>(entity) ||
                    !World.Has<PresenterWorldScale>(entity))
                {
                    _runtime.ClearStaticDirty(entity);
                    continue;
                }

                ref PresenterCullState cull = ref World.Get<PresenterCullState>(entity);
                ref PresenterWorldPosition position = ref World.Get<PresenterWorldPosition>(entity);
                ref PresenterWorldRotation rotation = ref World.Get<PresenterWorldRotation>(entity);
                ref PresenterWorldFacing facing = ref World.Get<PresenterWorldFacing>(entity);
                ref PresenterWorldScale scale = ref World.Get<PresenterWorldScale>(entity);
                dirtyCount++;
                if (TryUpdateRetainedWorldHudDirect(
                        entity,
                        ref state,
                        cachedDefinition,
                        ref cull,
                        ref position,
                        ref scale,
                        ref emitCache))
                {
                    directHits++;
                    continue;
                }

                directMisses++;
                fullPathCount++;
                ProcessEmitEntity(entity, ref state, ref cull, ref position, ref rotation, ref facing, ref scale, ref emitCache, deltaTime: 0f, clearDirtyAfterProcessing: true);
            }

            return dirtyCount;
        }

        private bool TryUpdateRetainedWorldHudPositionOnly(Entity entity, ref PresenterEmitCache emitCache)
        {
            if (emitCache.RetainedPositionOnlyDirty == 0 ||
                emitCache.RetainedRequestPresent == 0 ||
                emitCache.RetainedWorldHudStableId <= 0)
            {
                return false;
            }

            if (_worldHudBuffer == null || !World.Has<PresenterWorldPosition>(entity))
            {
                throw new InvalidOperationException(
                    $"Retained world HUD presenter {entity.Id} cannot apply a position update because its buffer or position component is missing.");
            }

            ref readonly PresenterWorldPosition position = ref World.Get<PresenterWorldPosition>(entity);
            _worldHudBuffer.UpdatePosition(emitCache.RetainedWorldHudStableId, in position.Value);
            emitCache.LastEmitPosition = position.Value;
            _retainedHudPositionUpdates++;
            _runtime.ClearStaticDirty(entity);
            return true;
        }

        private bool TryUpdateRetainedWorldHudDirect(
            Entity entity,
            ref PresenterState state,
            PresenterDefinition definition,
            ref PresenterCullState cull,
            ref PresenterWorldPosition position,
            ref PresenterWorldScale scale,
            ref PresenterEmitCache emitCache)
        {
            if (_worldHudBuffer == null ||
                definition.HasSurfaceAuthoring ||
                definition.AssetBehaviorIndices.Length != 1)
            {
                return false;
            }

            int behaviorIndex = definition.AssetBehaviorIndices[0];
            if ((uint)behaviorIndex >= (uint)definition.Behaviors.Length)
            {
                return false;
            }

            ref readonly BehaviorSlot slot = ref definition.Behaviors[behaviorIndex];
            if ((slot.Kind != BehaviorKind.AssetBinding && slot.Kind != BehaviorKind.WorldText) ||
                !IsBehaviorActive(state.BehaviorActiveMask, slot.SlotIndex))
            {
                return false;
            }

            ref readonly AssetBindingConfig asset = ref slot.AssetBinding;
            WorldHudItemKind kind = asset.AssetKind switch
            {
                AssetKind.WorldHud => WorldHudItemKind.Bar,
                AssetKind.WorldText => WorldHudItemKind.Text,
                _ => default,
            };

            if (kind == default)
            {
                return false;
            }

            int stableId = HudItemIdentity.ComposePresenterStableId(state.StableId, kind, state.DefId, slot.SlotIndex);

            bool allowsVisibleTransientText = kind == WorldHudItemKind.Text && definition.RequiredAttributeIds.Length == 0;
            bool canReuseProjection =
                state.OwnerEntity == _retainedHudProjectionOwner &&
                cull.LOD == _retainedHudProjectionLod &&
                allowsVisibleTransientText == _retainedHudProjectionAllowsVisibleTransientText &&
                definition.RequiredAttributeIds.AsSpan().SequenceEqual(_retainedHudProjectionRequiredAttributes);
            bool hasProjection;
            PresentPhaseResult phaseResult;
            if (canReuseProjection)
            {
                hasProjection = _retainedHudProjectionResolved;
                phaseResult = _retainedHudProjectionResult;
                _retainedHudProjectionReuses++;
            }
            else
            {
                hasProjection = _worldHudBehavior.TryResolveProjection(
                    World,
                    _globals,
                    state.OwnerEntity,
                    cull.LOD,
                    kind,
                    definition.RequiredAttributeIds,
                    out phaseResult);
                _retainedHudProjectionOwner = state.OwnerEntity;
                _retainedHudProjectionRequiredAttributes = definition.RequiredAttributeIds;
                _retainedHudProjectionLod = cull.LOD;
                _retainedHudProjectionAllowsVisibleTransientText = allowsVisibleTransientText;
                _retainedHudProjectionResolved = hasProjection;
                _retainedHudProjectionResult = phaseResult;
            }
            bool visible = cull.OwnerCullVisible &&
                           hasProjection &&
                           IsWithinMaxLod(cull.LOD, in asset) &&
                           ResolveAssetVisibility(entity, in asset) &&
                           IsWorldHudDebugEnabled(kind);
            if (!visible)
            {
                _worldHudBuffer.Remove(stableId);
                emitCache.RetainedWorldHudStableId = 0;
                UpdateEmitCache(ref emitCache, state.Version, position.Value, cull.OwnerCullVisible, cull.LOD, emitCache.StableVisualPresent, retainedRequestPresent: 0);
                _runtime.ClearStaticDirty(entity);
                return true;
            }

            if (emitCache.RetainedRequestPresent != 0 &&
                emitCache.CachedVersion == state.Version &&
                emitCache.LastRetainedHudScale == scale.Value)
            {
                _worldHudBuffer.UpdatePosition(stableId, in position.Value);
                _retainedHudPositionUpdates++;
            }
            else
            {
                WorldHudItem next = kind == WorldHudItemKind.Bar
                    ? BuildWorldHudBarItemDirect(entity, in state, in definition, in slot, in asset, stableId, position.Value, in scale)
                    : BuildWorldHudTextItemDirect(entity, in state, in definition, in slot, in asset, stableId, position.Value);

                if (!_worldHudBuffer.TryAdd(in next))
                {
                    throw new InvalidOperationException(
                        $"WorldHudBatchBuffer overflowed while directly updating retained presenter HUD stableId={stableId}.");
                }
            }

            emitCache.LastRetainedHudScale = scale.Value;
            emitCache.RetainedWorldHudStableId = stableId;
            UpdateEmitCache(ref emitCache, state.Version, position.Value, cull.OwnerCullVisible, cull.LOD, emitCache.StableVisualPresent, retainedRequestPresent: 1);
            _runtime.ClearStaticDirty(entity);
            return true;
        }

        private bool IsWorldHudDebugEnabled(WorldHudItemKind kind)
        {
            if (!_globals.TryGetValue(CoreServiceKeys.RenderDebugState.Name, out object? obj) ||
                obj is not RenderDebugState state)
            {
                return true;
            }

            return kind switch
            {
                WorldHudItemKind.Bar => state.DrawWorldHudBars,
                WorldHudItemKind.Text => state.DrawWorldHudText,
                _ => throw new InvalidOperationException($"Unsupported world HUD item kind '{kind}'."),
            };
        }

        private WorldHudItem BuildWorldHudBarItemDirect(
            Entity entity,
            in PresenterState state,
            in PresenterDefinition definition,
            in BehaviorSlot slot,
            in AssetBindingConfig asset,
            int stableId,
            in Vector3 worldPosition,
            in PresenterWorldScale presenterScale)
        {
            Vector3 resolvedScale = ResolveAssetScale(entity, in asset, presenterScale.Value);
            Vector4 foreground = ResolveAssetColor(entity, in asset, ResolveAuthoredColor(in slot));
            Vector4 background = new(0.2f, 0.2f, 0.2f, foreground.W);
            float value = asset.MaterialParamKey >= 0
                ? ResolveWorldHudFloatParam(entity, asset.MaterialParamKey, "AssetBinding.materialParamKey")
                : 1f;
            float width = resolvedScale.X > 0f ? resolvedScale.X : 40f;
            float height = resolvedScale.Y > 0f ? resolvedScale.Y : 6f;

            return new WorldHudItem
            {
                Owner = state.OwnerEntity,
                StableId = stableId,
                DirtySerial = HudItemIdentity.ComposeBarDirtySerial(width, height, value, background, foreground),
                Kind = WorldHudItemKind.Bar,
                WorldPosition = worldPosition,
                Value0 = value,
                Width = width,
                Height = height,
                Color0 = background,
                Color1 = foreground,
            };
        }

        private WorldHudItem BuildWorldHudTextItemDirect(
            Entity entity,
            in PresenterState state,
            in PresenterDefinition definition,
            in BehaviorSlot slot,
            in AssetBindingConfig asset,
            int stableId,
            in Vector3 worldPosition)
        {
            Vector4 color = ResolveAssetColor(entity, in asset, ResolveAuthoredColor(in slot));
            int tokenId = ResolveAssetId(entity, in asset);
            if (tokenId <= 0)
            {
                throw new InvalidOperationException(
                    $"WorldText AssetBinding for presenter definition '{definition.Key}' resolved invalid asset id {tokenId}.");
            }

            float value0;
            float value1;
            int stringTableId;
            int valueModeId;
            bool valueBound;
            PresentationTextPacket packet;
            if (WorldTextArgs.UsesTemplateArgs(in slot.WorldText))
            {
                value0 = 0f;
                value1 = 0f;
                stringTableId = 0;
                valueModeId = 0;
                valueBound = false;
                packet = WorldTextArgs.Build(
                    in slot.WorldText,
                    tokenId,
                    entity,
                    state.OwnerEntity,
                    World,
                    _runtime,
                    _globals);
            }
            else
            {
                value0 = asset.ScaleParamKey >= 0
                    ? ResolveWorldHudFloatParam(entity, asset.ScaleParamKey, "AssetBinding.scaleParamKey")
                    : 0f;
                value1 = asset.MaterialParamKey >= 0
                    ? ResolveWorldHudFloatParam(entity, asset.MaterialParamKey, "AssetBinding.materialParamKey")
                    : 0f;
                WorldHudValueMode valueMode = slot.WorldText.Mode;
                stringTableId = valueMode == WorldHudValueMode.None ? tokenId : 0;
                valueModeId = (int)valueMode;
                valueBound = slot.WorldText.BoundAttributeId != WorldTextConfig.UnboundAttributeId &&
                    (valueMode == WorldHudValueMode.AttributeCurrentOverBase || valueMode == WorldHudValueMode.AttributeCurrent);
                // 值绑定条目不带 emit 期参数快照包：解析落屏幕数值车道，权威值由投影期现读。
                packet = valueBound
                    ? default
                    : PresentationTextPacket.FromWorldHudValueMode(tokenId, valueMode, value0, value1);
            }

            int fontSize = slot.WorldText.FontSize > 0 ? slot.WorldText.FontSize : 16;

            return new WorldHudItem
            {
                Owner = state.OwnerEntity,
                StableId = stableId,
                DirtySerial = HudItemIdentity.ComposeTextDirtySerial(fontSize, stringTableId, valueModeId, value0, value1, color, packet, valueBound),
                Kind = WorldHudItemKind.Text,
                WorldPosition = worldPosition,
                Value0 = value0,
                Value1 = value1,
                Id0 = stringTableId,
                Id1 = valueModeId,
                FontSize = fontSize,
                Color0 = color,
                ValueBound = valueBound ? (byte)1 : (byte)0,
                BoundAttributeId = valueBound ? slot.WorldText.BoundAttributeId : 0,
                Text = packet,
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool ResolveAssetVisibility(Entity entity, in AssetBindingConfig asset)
        {
            return asset.VisibilityParamKey < 0 ||
                RequireIntParam(entity, asset.VisibilityParamKey, "AssetBinding.visibilityParamKey") != 0;
        }

        private int ResolveAssetId(Entity entity, in AssetBindingConfig asset)
        {
            if (asset.AssetIdParamKey >= 0)
            {
                if (!_runtime.TryResolveInt(entity, asset.AssetIdParamKey, out int assetId) || assetId <= 0)
                {
                    throw new InvalidOperationException(
                        $"Presenter AssetBinding assetIdParamKey {asset.AssetIdParamKey} did not resolve to a registered asset id.");
                }

                return assetId;
            }

            if (asset.AssetSwapParamKey < 0)
            {
                return asset.AssetId;
            }

            if (!_runtime.TryResolveInt(entity, asset.AssetSwapParamKey, out int resolved))
            {
                throw new InvalidOperationException(
                    $"Presenter AssetBinding assetSwapParamKey {asset.AssetSwapParamKey} did not resolve to a swap value.");
            }

            AssetSwapEntry[] table = asset.AssetSwapTable ?? Array.Empty<AssetSwapEntry>();
            for (int i = 0; i < table.Length; i++)
            {
                ref readonly AssetSwapEntry entry = ref table[i];
                if (MathF.Abs(entry.ParamValue - resolved) <= 0.0001f)
                {
                    return entry.AssetId;
                }
            }

            throw new InvalidOperationException(
                $"Presenter AssetBinding assetSwapParamKey {asset.AssetSwapParamKey} resolved value {resolved} with no matching assetSwapTable entry.");
        }

        private Vector3 ResolveAssetScale(Entity entity, in AssetBindingConfig asset, Vector3 presenterWorldScale)
        {
            return _assetEmitter.ResolveScale(entity, in asset, presenterWorldScale);
        }

        private static Quaternion ResolveAssetRotation(in AssetBindingConfig asset, Quaternion presenterWorldRotation)
        {
            return WorldPlane2D.ResolveVisualAssetRotation(in presenterWorldRotation, in asset.LocalRotation);
        }

        private static Vector3 ResolveAssetPosition(
            Vector3 position,
            Quaternion presenterWorldRotation,
            Vector3 presenterWorldScale,
            in AssetBindingConfig asset)
        {
            return WorldPlane2D.ResolveVisualAssetPosition(
                in position,
                in presenterWorldRotation,
                in presenterWorldScale,
                in asset.LocalOffset);
        }

        private Vector4 ResolveAssetColor(Entity entity, in AssetBindingConfig asset, Vector4 defaultColor)
        {
            return asset.ColorParamKey >= 0
                ? RequireVectorParam(entity, asset.ColorParamKey, "AssetBinding.colorParamKey")
                : defaultColor;
        }

        private static Vector4 ResolveAuthoredColor(in BehaviorSlot slot)
        {
            return slot.Style.HasColor ? slot.Style.Color : Vector4.One;
        }

        private static Vector4 ApplyAuthoredAlpha(Vector4 color, in PresenterState state, in PresenterDefinition definition, BehaviorAlphaPolicy policy)
        {
            if (policy == BehaviorAlphaPolicy.FadeOverLifetime && definition.DefaultLifetime > 0f)
            {
                color.W *= Math.Clamp(1f - state.Elapsed / definition.DefaultLifetime, 0f, 1f);
            }

            return color;
        }

        private int ResolveMaterialId(Entity entity, in AssetBindingConfig asset)
        {
            if (asset.MaterialParamKey < 0)
            {
                return asset.MaterialId;
            }

            int materialId = RequireIntParam(entity, asset.MaterialParamKey, "AssetBinding.materialParamKey");
            if (materialId <= 0)
            {
                throw new InvalidOperationException(
                    $"AssetBinding.materialParamKey {asset.MaterialParamKey} resolved invalid material id {materialId}.");
            }

            return materialId;
        }

        private float ResolveWorldHudFloatParam(Entity entity, int paramKey, string context)
        {
            return RequireFloatParam(entity, paramKey, context);
        }

        private int RequireIntParam(Entity entity, int paramKey, string context)
        {
            if (!_runtime.TryResolveInt(entity, paramKey, out int value))
            {
                throw new InvalidOperationException($"{context} {paramKey} did not resolve to an int param value.");
            }

            return value;
        }

        private float RequireFloatParam(Entity entity, int paramKey, string context)
        {
            if (!_runtime.TryResolveFloat(entity, paramKey, out float value))
            {
                throw new InvalidOperationException($"{context} {paramKey} did not resolve to a float param value.");
            }

            return value;
        }

        private Vector4 RequireVectorParam(Entity entity, int paramKey, string context)
        {
            if (!_runtime.TryResolveVector(entity, paramKey, out Vector4 value))
            {
                throw new InvalidOperationException($"{context} {paramKey} did not resolve to a vector param value.");
            }

            return value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsWithinMaxLod(LODLevel lod, in AssetBindingConfig asset)
        {
            return !asset.HasMaxLod || lod <= asset.MaxLod;
        }

        /// <summary>
        /// HUD 内联专 lane：父 presenter 上的内联描述符直接合成 worldHud 条目（位置=父位置+
        /// 附件偏移按父旋转，值=属主 AttributeBuffer 现读）。可见性吃父剔除状态；父死亡时随
        /// ReleaseDestroyedPresenterVisualStableIds 的内联清理移除。v1 范围：不做知识投影门控
        /// （massnav 的 RequiredAttributeIds 为空且无 reveal hidden 语义）；LOD 门控未接。
        /// </summary>
        internal int InlineHudComposedLastUpdate;
        internal int InlineHudSkippedLastUpdate;

        private void ProcessInlineHudPresenters()
        {
            if (!PresenterInlineHudFeature.Enabled || _worldHudBuffer == null)
            {
                return;
            }

            InlineHudComposedLastUpdate = 0;
            InlineHudSkippedLastUpdate = 0;
            var query = new QueryDescription().WithAll<PresenterState, PresenterCullState, PresenterWorldPosition, PresenterWorldRotation, PresenterInlineHud>();
            foreach (ref var chunk in World.Query(in query))
            {
                var states = chunk.GetSpan<PresenterState>();
                var culls = chunk.GetSpan<PresenterCullState>();
                var positions = chunk.GetSpan<PresenterWorldPosition>();
                var rotations = chunk.GetSpan<PresenterWorldRotation>();
                var inlines = chunk.GetSpan<PresenterInlineHud>();
                ref Entity entityFirst = ref chunk.Entity(0);
                foreach (int index in chunk)
                {
                    ref readonly PresenterState state = ref states[index];
                    if (state.AnchorKind == PresentationAnchorKind.Entity && !World.IsAlive(state.OwnerEntity))
                    {
                        continue;
                    }

                    bool visible = culls[index].OwnerCullVisible;
                    ref readonly PresenterWorldPosition position = ref positions[index];
                    Quaternion rotation = rotations[index].Value;
                    PresenterInlineHud inlineHud = inlines[index];
                    bool descriptorsDirty = false;
                    bool attributesResolved = false;
                    ref AttributeBuffer ownerAttributes = ref Unsafe.NullRef<AttributeBuffer>();
                    for (int descriptorIndex = 0; descriptorIndex < inlineHud.Descriptors.Length; descriptorIndex++)
                    {
                        ref PresenterInlineHudDescriptor descriptor = ref inlineHud.Descriptors[descriptorIndex];
                        byte presentState = (byte)(visible ? 1 : 0);
                        if (presentState == descriptor.LastPresent &&
                            descriptor.LastAnchor == position.Value &&
                            descriptor.LastRotation == rotation &&
                            inlineHud.AttributeDirty == 0)
                        {
                            // 稳态快路径：可见性/锚点/属性脏位全未变——纯结构体比对，零实体查表。
                            InlineHudSkippedLastUpdate++;
                            continue;
                        }

                        if (!attributesResolved)
                        {
                            attributesResolved = true;
                            ownerAttributes = ref World.IsAlive(state.OwnerEntity) && World.Has<AttributeBuffer>(state.OwnerEntity)
                                ? ref World.Get<AttributeBuffer>(state.OwnerEntity)
                                : ref Unsafe.NullRef<AttributeBuffer>();
                        }

                        int stableId = HudItemIdentity.ComposePresenterStableId(
                            state.StableId, descriptor.Kind, descriptor.DefinitionId, descriptor.SlotIndex);
                        float current;
                        float baseValue;
                        if (!visible ||
                            Unsafe.IsNullRef(ref ownerAttributes))
                        {
                            if (descriptor.LastPresent != 0)
                            {
                                _worldHudBuffer.Remove(stableId);
                            }

                            descriptor.LastPresent = 0;
                            descriptor.LastAnchor = position.Value;
                            descriptor.LastRotation = rotation;
                            descriptorsDirty = true;
                            continue;
                        }

                        current = ownerAttributes.GetCurrent(descriptor.BoundAttributeId);
                        baseValue = ownerAttributes.GetBase(descriptor.BoundAttributeId);

                        Vector3 anchor = position.Value + Vector3.Transform(descriptor.Offset, rotation);
                        WorldHudItem item = default;
                        item.StableId = stableId;
                        item.Kind = descriptor.Kind;
                        item.WorldPosition = anchor;
                        item.Owner = state.OwnerEntity;
                        if (descriptor.Kind == WorldHudItemKind.Text)
                        {
                            item.FontSize = descriptor.FontSize;
                            item.Color0 = descriptor.Color;
                            item.Id1 = (int)descriptor.ValueMode;
                            item.Value0 = current;
                            item.Value1 = baseValue;
                            item.ValueBound = 1;
                            item.BoundAttributeId = descriptor.BoundAttributeId;
                            item.DirtySerial = HudItemIdentity.ComposeTextDirtySerial(
                                descriptor.FontSize, 0, (int)descriptor.ValueMode, current, baseValue, descriptor.Color, default, valueBound: true);
                        }
                        else
                        {
                            float ratio = baseValue > 0f ? Math.Clamp(current / baseValue, 0f, 1f) : 1f;
                            item.Width = descriptor.Width;
                            item.Height = descriptor.Height;
                            item.Value0 = ratio;
                            item.Color0 = new Vector4(0.2f, 0.2f, 0.2f, descriptor.Color.W);
                            item.Color1 = descriptor.Color;
                            item.DirtySerial = HudItemIdentity.ComposeBarDirtySerial(
                                descriptor.Width, descriptor.Height, ratio, item.Color0, descriptor.Color);
                        }

                        _worldHudBuffer.TryAdd(in item);
                        descriptor.LastPresent = 1;
                        descriptor.LastAnchor = position.Value;
                        descriptor.LastRotation = rotation;
                        descriptor.LastCurrent = current;
                        descriptor.LastBase = baseValue;
                        descriptorsDirty = true;
                        InlineHudComposedLastUpdate++;
                    }

                    if (descriptorsDirty || inlineHud.AttributeDirty != 0)
                    {
                        inlineHud.AttributeDirty = 0;
                        inlines[index] = inlineHud;
                    }
                }
            }
        }

        private bool TryReadOwnerAttributes(Entity owner, int attributeId, out float current, out float baseValue)
        {
            current = 0f;
            baseValue = 0f;
            if (attributeId < 0 || !World.IsAlive(owner) || !World.Has<AttributeBuffer>(owner))
            {
                return false;
            }

            ref AttributeBuffer attributes = ref World.Get<AttributeBuffer>(owner);
            current = attributes.GetCurrent(attributeId);
            baseValue = attributes.GetBase(attributeId);
            return true;
        }

        private void ProcessDirtyStaticEmitEntities()
        {
            if (!_runtime.HasDirtyStaticVisuals)
            {
                if (_timingDiagnostics != null)
                {
                    _timingDiagnostics.ObservePresenterEmitDirtyBreakdown(processMs: 0d, cleanupMs: 0d, dirtyCount: 0);
                }

                return;
            }

            if (_stableDrawCache == null)
            {
                foreach (ref var chunk in World.Query(in DirtyStaticEmitQuery))
                {
                    ref Entity entityFirst = ref chunk.Entity(0);
                    var states = chunk.GetSpan<PresenterState>();
                    var culls = chunk.GetSpan<PresenterCullState>();
                    var positions = chunk.GetSpan<PresenterWorldPosition>();
                    var rotations = chunk.GetSpan<PresenterWorldRotation>();
                    var facings = chunk.GetSpan<PresenterWorldFacing>();
                    var scales = chunk.GetSpan<PresenterWorldScale>();
                    var emitCaches = chunk.GetSpan<PresenterEmitCache>();
                    foreach (var index in chunk)
                    {
                        if (emitCaches[index].StaticDirty == 0)
                        {
                            continue;
                        }

                        Entity entity = Unsafe.Add(ref entityFirst, index);
                        ProcessEmitEntity(
                            entity,
                            ref states[index],
                            ref culls[index],
                            ref positions[index],
                            ref rotations[index],
                            ref facings[index],
                            ref scales[index],
                            ref emitCaches[index],
                            deltaTime: 0f,
                            clearDirtyAfterProcessing: true);
                    }
                }
                return;
            }

            long processStart = _timingDiagnostics != null ? Stopwatch.GetTimestamp() : 0L;
            int cachedDefId = -1;
            PresenterDefinition? cachedDefinition = null;
            int dirtyCount = 0;
            foreach (ref var chunk in World.Query(in DirtyStaticEmitQuery))
            {
                ref Entity entityFirst = ref chunk.Entity(0);
                var states = chunk.GetSpan<PresenterState>();
                var culls = chunk.GetSpan<PresenterCullState>();
                var positions = chunk.GetSpan<PresenterWorldPosition>();
                var rotations = chunk.GetSpan<PresenterWorldRotation>();
                var facings = chunk.GetSpan<PresenterWorldFacing>();
                var scales = chunk.GetSpan<PresenterWorldScale>();
                var emitCaches = chunk.GetSpan<PresenterEmitCache>();
                foreach (var index in chunk)
                {
                    if (emitCaches[index].StaticDirty == 0)
                    {
                        continue;
                    }

                    dirtyCount++;
                    Entity entity = Unsafe.Add(ref entityFirst, index);
                    ref PresenterState state = ref states[index];
                    if (state.DefId != cachedDefId)
                    {
                        cachedDefId = state.DefId;
                        cachedDefinition = _definitions.TryGet(state.DefId, out PresenterDefinition definition)
                            ? definition
                            : null;
                    }

                    if (cachedDefinition == null)
                    {
                        continue;
                    }

                    ProcessDirtyStaticStableEmit(
                        entity,
                        ref state,
                        ref culls[index],
                        ref positions[index],
                        ref rotations[index],
                        ref facings[index],
                        ref scales[index],
                        ref emitCaches[index],
                        cachedDefinition);
                }
            }

            double processMs = _timingDiagnostics != null
                ? (Stopwatch.GetTimestamp() - processStart) * 1000d / Stopwatch.Frequency
                : 0d;
            if (_timingDiagnostics != null)
            {
                _timingDiagnostics.ObservePresenterEmitDirtyBreakdown(processMs, cleanupMs: 0d, dirtyCount);
            }
        }

        private void ProcessRetainedPresentationRequestLifecycleEntities(float deltaTime)
        {
            int cachedDefId = -1;
            PresenterDefinition? cachedDefinition = null;
            foreach (ref var chunk in World.Query(in RetainedRequestLifecycleQuery))
            {
                ref Entity entityFirst = ref chunk.Entity(0);
                var states = chunk.GetSpan<PresenterState>();
                var emitCaches = chunk.GetSpan<PresenterEmitCache>();
                foreach (int index in chunk)
                {
                    ref PresenterEmitCache emitCache = ref emitCaches[index];
                    if (emitCache.RetainedRequestPresent == 0 || emitCache.RetainedDirty != 0)
                    {
                        continue;
                    }

                    Entity entity = Unsafe.Add(ref entityFirst, index);
                    ref PresenterState state = ref states[index];
                    if (state.DefId != cachedDefId)
                    {
                        cachedDefId = state.DefId;
                        cachedDefinition = _definitions.TryGet(state.DefId, out PresenterDefinition definition)
                            ? definition
                            : null;
                    }

                    if (cachedDefinition == null)
                    {
                        RemoveReplayCache(entity);
                        continue;
                    }

                    if (!cachedDefinition.UsesRetainedPresentationRequest)
                    {
                        continue;
                    }

                    bool ownerDead = state.AnchorKind == PresentationAnchorKind.Entity && !World.IsAlive(state.OwnerEntity);
                    if (!ownerDead)
                    {
                        continue;
                    }

                    RemoveRetainedPresentationRequestIfPresent(in state, in cachedDefinition, ref emitCache);
                    RemoveSurfaceSourceIfPresent(in state, in cachedDefinition, ref emitCache);
                    RemoveReplayCache(entity);
                    if (ownerDead)
                    {
                        _pendingDestroy.Add(entity);
                    }
                }
            }
        }

        private void ProcessEmitEntity(
            Entity entity,
            ref PresenterState state,
            ref PresenterCullState cull,
            ref PresenterWorldPosition position,
            ref PresenterWorldRotation rotation,
            ref PresenterWorldFacing facing,
            ref PresenterWorldScale scale,
            ref PresenterEmitCache emitCache,
            float deltaTime,
            bool clearDirtyAfterProcessing)
        {
            state.Elapsed += deltaTime;
            if (!_definitions.TryGet(state.DefId, out PresenterDefinition definition))
            {
                RemoveReplayCache(entity);
                ClearDirtyIfNeeded(entity, ref emitCache, clearDirtyAfterProcessing);
                return;
            }

            if (state.AnchorKind == PresentationAnchorKind.Entity && !World.IsAlive(state.OwnerEntity))
            {
                RemoveStableCacheIfPresent(in state, in definition, ref emitCache);
                RemoveRetainedPresentationRequestIfPresent(in state, in definition, ref emitCache);
                RemoveSurfaceSourceIfPresent(in state, in definition, ref emitCache);
                RemoveReplayCache(entity);
                _pendingDestroy.Add(entity);
                ClearDirtyIfNeeded(entity, ref emitCache, clearDirtyAfterProcessing);
                return;
            }

            bool ownerCullVisible = cull.OwnerCullVisible;
            if (TryProcessSingleVisualProxyFastEntity(
                    entity,
                    in state,
                    definition,
                    ref cull,
                    ref position,
                    ref rotation,
                    ref facing,
                    ref scale,
                    ref emitCache,
                    ownerCullVisible,
                    clearDirtyAfterProcessing))
            {
                return;
            }

            bool stableCacheEligible = _stableDrawCache != null && definition.UsesStableVisualCache;
            if (!stableCacheEligible && emitCache.StableVisualPresent != 0)
            {
                RemoveStableCacheIfPresent(in state, in definition, ref emitCache);
            }

            bool retainedCullState = stableCacheEligible || definition.UsesRetainedPresentationRequest;
            if (!ownerCullVisible && !retainedCullState)
            {
                RemoveReplayCache(entity);
                UpdateEmitCache(
                    ref emitCache,
                    state.Version,
                    position.Value,
                    ownerCullVisible,
                    cull.LOD,
                    stableVisualPresent: 0,
                    retainedRequestPresent: 0);
                ClearDirtyIfNeeded(entity, ref emitCache, clearDirtyAfterProcessing);
                return;
            }

            bool versionClean = emitCache.CachedVersion == state.Version;
            bool positionClean = emitCache.LastEmitPosition == position.Value;
            bool ownerCullClean = emitCache.LastOwnerCullVisible == (ownerCullVisible ? (byte)1 : (byte)0);
            bool lodClean = emitCache.LastLod == cull.LOD;
            bool replayEligible = definition.SupportsSingleRequestReplay;
            if (stableCacheEligible && emitCache.StableVisualPresent != 0)
            {
                if (versionClean && positionClean && ownerCullClean && lodClean)
                {
                    ClearDirtyIfNeeded(entity, ref emitCache, clearDirtyAfterProcessing);
                    return;
                }

                if (versionClean && !positionClean && ownerCullClean && lodClean)
                {
                    UpdateStableVisualPositions(in state, in definition, position.Value, rotation.Value, scale.Value);
                    UpdateEmitCache(ref emitCache, state.Version, position.Value, ownerCullVisible, cull.LOD, stableVisualPresent: 1, emitCache.RetainedRequestPresent);
                    ClearDirtyIfNeeded(entity, ref emitCache, clearDirtyAfterProcessing);
                    return;
                }
            }

            if (replayEligible &&
                !definition.UsesRetainedPresentationRequest &&
                versionClean &&
                positionClean &&
                ownerCullClean &&
                lodClean &&
                TryReplayCachedRequest(entity))
            {
                ClearDirtyIfNeeded(entity, ref emitCache, clearDirtyAfterProcessing);
                return;
            }

            int emitRequestStartCount = _requests.OpCount;
            if (ownerCullVisible && definition.HasSurfaceAuthoring)
            {
                EmitSurfaceSourceIfAny(in state, position.Value, definition, cull.LOD);
            }

            bool emittedStableVisual = false;
            int requestStartCount = replayEligible ? _requests.OpCount : -1;
            if (definition.HasAssetBindingBehavior)
            {
                emittedStableVisual =
                    stableCacheEligible &&
                    clearDirtyAfterProcessing &&
                    definition.UsesEventDrivenStaticEmit
                        ? _assetEmitter.EmitStaticStableVisualDirect(
                            entity,
                            in state,
                            in definition,
                            cull.LOD,
                            ownerCullVisible,
                            position.Value,
                            rotation.Value,
                            in facing,
                            scale.Value,
                            _stableDrawCache!,
                            addOnly: emitCache.StableVisualPresent == 0)
                        : definition.SupportsVisualProxyFastEmit
                            ? EmitVisualProxyFast(
                                entity,
                                in state,
                                definition,
                                cull.LOD,
                                ownerCullVisible,
                                position.Value,
                                rotation.Value,
                                in facing,
                                scale.Value)
                        : EmitAssetBindings(
                            entity,
                            in state,
                            definition,
                            cull.LOD,
                            ownerCullVisible,
                            position.Value,
                            rotation.Value,
                            in facing,
                            scale.Value);
            }

            byte retainedRequestPresent = definition.UsesRetainedPresentationRequest
                ? (_requests.OpCount > emitRequestStartCount ? (byte)1 : (byte)0)
                : (byte)0;
            if (definition.HasSurfaceAuthoring && emitCache.RetainedRequestPresent != 0)
            {
                retainedRequestPresent = 1;
            }

            if (ownerCullVisible && !emittedStableVisual && _requests.OpCount == emitRequestStartCount && emitCache.CachedVersion != 0)
            {
                if (definition.UsesRetainedPresentationRequest && emitCache.RetainedRequestPresent != 0)
                {
                    RemoveRetainedPresentationRequestIfPresent(in state, in definition, ref emitCache);
                    RemoveSurfaceSourceIfPresent(in state, in definition, ref emitCache);
                    retainedRequestPresent = 0;
                }
                else if (DefinitionHasTransientVisualBindings(definition))
                {
                    _requests.ClearTransientVisualProjection(state.OwnerEntity);
                }
            }

            UpdateReplayCache(entity, replayEligible, requestStartCount);

            if (stableCacheEligible && !emittedStableVisual && emitCache.StableVisualPresent != 0)
            {
                RemoveStableCacheIfPresent(in state, in definition, ref emitCache);
            }

            UpdateEmitCache(
                ref emitCache,
                state.Version,
                position.Value,
                ownerCullVisible,
                cull.LOD,
                stableCacheEligible && emittedStableVisual ? (byte)1 : (byte)0,
                retainedRequestPresent);
            ClearDirtyIfNeeded(entity, ref emitCache, clearDirtyAfterProcessing);
        }

        private bool TryProcessSingleVisualProxyFastEntity(
            Entity entity,
            in PresenterState state,
            PresenterDefinition definition,
            ref PresenterCullState cull,
            ref PresenterWorldPosition position,
            ref PresenterWorldRotation rotation,
            ref PresenterWorldFacing facing,
            ref PresenterWorldScale scale,
            ref PresenterEmitCache emitCache,
            bool ownerCullVisible,
            bool clearDirtyAfterProcessing)
        {
            if (!definition.SupportsVisualProxyFastEmit ||
                definition.HasSurfaceAuthoring ||
                definition.UsesStableVisualCache ||
                definition.UsesRetainedPresentationRequest ||
                definition.DefaultLifetime > 0f ||
                definition.HasOutputMotionOrFade)
            {
                return false;
            }

            if (!ownerCullVisible)
            {
                RemoveReplayCache(entity);
                UpdateEmitCache(
                    ref emitCache,
                    state.Version,
                    position.Value,
                    ownerCullVisible: false,
                    cull.LOD,
                    stableVisualPresent: 0,
                    retainedRequestPresent: 0);
                ClearDirtyIfNeeded(entity, ref emitCache, clearDirtyAfterProcessing);
                return true;
            }

            EmitVisualProxyFast(
                entity,
                in state,
                definition,
                cull.LOD,
                ownerCullVisible: true,
                position.Value,
                rotation.Value,
                in facing,
                scale.Value);
            UpdateEmitCache(
                ref emitCache,
                state.Version,
                position.Value,
                ownerCullVisible: true,
                cull.LOD,
                stableVisualPresent: 0,
                retainedRequestPresent: 0);
            ClearDirtyIfNeeded(entity, ref emitCache, clearDirtyAfterProcessing);
            return true;
        }

        private bool ProcessSingleVisualProxyFastChunkEntity(
            Entity entity,
            ref PresenterState state,
            PresenterDefinition definition,
            ref PresenterCullState cull,
            ref PresenterWorldPosition position,
            ref PresenterWorldRotation rotation,
            ref PresenterWorldFacing facing,
            ref PresenterWorldScale scale,
            ref PresenterEmitCache emitCache,
            float deltaTime,
            int animatorSlot)
        {
            state.Elapsed += deltaTime;

            if (state.AnchorKind == PresentationAnchorKind.Entity && !World.IsAlive(state.OwnerEntity))
            {
                RemoveReplayCache(entity);
                _pendingDestroy.Add(entity);
                UpdateEmitCache(
                    ref emitCache,
                    state.Version,
                    position.Value,
                    ownerCullVisible: false,
                    cull.LOD,
                    stableVisualPresent: 0,
                    retainedRequestPresent: 0);
                return true;
            }

            bool ownerCullVisible = cull.OwnerCullVisible;
            if (!ownerCullVisible)
            {
                RemoveReplayCache(entity);
                UpdateEmitCache(
                    ref emitCache,
                    state.Version,
                    position.Value,
                    ownerCullVisible: false,
                    cull.LOD,
                    stableVisualPresent: 0,
                    retainedRequestPresent: 0);
                return true;
            }

            EmitVisualProxyFast(
                entity,
                in state,
                definition,
                cull.LOD,
                ownerCullVisible: true,
                position.Value,
                rotation.Value,
                in facing,
                scale.Value,
                animatorSlot);

            UpdateEmitCache(
                ref emitCache,
                state.Version,
                position.Value,
                ownerCullVisible: true,
                cull.LOD,
                stableVisualPresent: 0,
                retainedRequestPresent: 0);
            return true;
        }

        private static bool IsVisualProxyFastDefinition(PresenterDefinition definition)
        {
            return definition.SupportsVisualProxyFastEmit &&
                   !definition.HasSurfaceAuthoring &&
                   !definition.UsesStableVisualCache &&
                   !definition.UsesRetainedPresentationRequest &&
                   definition.DefaultLifetime <= 0f &&
                   !definition.HasOutputMotionOrFade;
        }

        private static bool DefinitionHasTransientVisualBindings(PresenterDefinition definition)
        {
            int[] assetBehaviorIndices = definition.AssetBehaviorIndices;
            BehaviorSlot[] behaviors = definition.Behaviors;
            for (int i = 0; i < assetBehaviorIndices.Length; i++)
            {
                ref readonly BehaviorSlot slot = ref behaviors[assetBehaviorIndices[i]];
                if (slot.AssetBinding.Mobility == VisualMobility.Movable ||
                    slot.AssetBinding.AssetKind == AssetKind.SkinnedMesh ||
                    slot.AssetBinding.AssetKind == AssetKind.Mesh ||
                    slot.AssetBinding.AssetKind == AssetKind.Decal ||
                    slot.AssetBinding.AssetKind == AssetKind.VFX ||
                    slot.AssetBinding.AssetKind == AssetKind.Surface)
                {
                    return true;
                }
            }

            return false;
        }

        private void ClearDirtyIfNeeded(Entity entity, ref PresenterEmitCache emitCache, bool clearDirtyAfterProcessing)
        {
            if (clearDirtyAfterProcessing)
            {
                _runtime.ClearStaticDirty(entity);
            }
        }

        private void ProcessDirtyStaticStableEmit(
            Entity entity,
            ref PresenterState state,
            ref PresenterCullState cull,
            ref PresenterWorldPosition position,
            ref PresenterWorldRotation rotation,
            ref PresenterWorldFacing facing,
            ref PresenterWorldScale scale,
            ref PresenterEmitCache emitCache,
            PresenterDefinition definition)
        {
            if (state.AnchorKind == PresentationAnchorKind.Entity && !World.IsAlive(state.OwnerEntity))
            {
                RemoveStableCacheIfPresent(in state, in definition, ref emitCache);
                RemoveRetainedPresentationRequestIfPresent(in state, in definition, ref emitCache);
                RemoveSurfaceSourceIfPresent(in state, in definition, ref emitCache);
                RemoveReplayCache(entity);
                _pendingDestroy.Add(entity);
                _runtime.ClearStaticDirty(entity);
                return;
            }

            bool ownerCullVisible = cull.OwnerCullVisible;
            byte stableVisualPresent = emitCache.StableVisualPresent != 0
                ? (HasStaticStableVisuals(in state, in definition) ? (byte)1 : (byte)0)
                : (byte)0;
            emitCache.StableVisualPresent = stableVisualPresent;
            bool versionClean = emitCache.CachedVersion == state.Version;
            bool positionClean = emitCache.LastEmitPosition == position.Value;
            bool ownerCullClean = emitCache.LastOwnerCullVisible == (ownerCullVisible ? (byte)1 : (byte)0);
            bool lodClean = emitCache.LastLod == cull.LOD;

            if (stableVisualPresent != 0)
            {
                if (versionClean && positionClean && ownerCullClean && lodClean)
                {
                    _runtime.ClearStaticDirty(entity);
                    return;
                }

                if (versionClean && !positionClean && ownerCullClean && lodClean)
                {
                    UpdateStableVisualPositions(in state, in definition, position.Value, rotation.Value, scale.Value);
                    UpdateEmitCache(ref emitCache, state.Version, position.Value, ownerCullVisible, cull.LOD, stableVisualPresent: 1, emitCache.RetainedRequestPresent);
                    _runtime.ClearStaticDirty(entity);
                    return;
                }
            }

            bool emittedStableVisual = _assetEmitter.EmitStaticStableVisualDirect(
                entity,
                in state,
                in definition,
                cull.LOD,
                ownerCullVisible,
                position.Value,
                rotation.Value,
                in facing,
                scale.Value,
                _stableDrawCache!,
                addOnly: stableVisualPresent == 0);

            if (!emittedStableVisual && emitCache.StableVisualPresent != 0)
            {
                RemoveStableCacheIfPresent(in state, in definition, ref emitCache);
            }

            UpdateEmitCache(
                ref emitCache,
                state.Version,
                position.Value,
                ownerCullVisible,
                cull.LOD,
                emittedStableVisual ? (byte)1 : (byte)0,
                emitCache.RetainedRequestPresent);
            _runtime.ClearStaticDirty(entity);
        }

        private void EmitSurfaceSourceIfAny(in PresenterState state, Vector3 worldPos, PresenterDefinition definition, LODLevel lod)
        {
            int behaviorIndex = definition.SurfaceSourceBehaviorIndex;
            if (behaviorIndex < 0)
            {
                return;
            }

            BehaviorSlot[] behaviors = definition.Behaviors;
            if ((uint)behaviorIndex >= (uint)behaviors.Length)
            {
                return;
            }

            ref readonly BehaviorSlot slot = ref behaviors[behaviorIndex];
            if (slot.Kind != BehaviorKind.SurfaceSource ||
                slot.SurfaceSource == null ||
                !IsBehaviorActive(state.BehaviorActiveMask, slot.SlotIndex))
            {
                return;
            }

            SurfaceAuthoringBlock surface = slot.SurfaceSource;
            SurfaceSourceRequest request = new SurfaceSourceRequest
            {
                StableId = state.StableId,
                PresenterDefinitionId = state.DefId,
                ScopeId = state.ScopeId,
                SurfaceKind = surface.Kind,
                Authoring = surface,
                AnchorPosition = worldPos,
                LodSeed = lod,
            };
            _requests.AddSurfaceSource(state.OwnerEntity, in request, lod);
        }

        private bool EmitAssetBindings(
            Entity entity,
            in PresenterState state,
            PresenterDefinition definition,
            LODLevel lod,
            bool ownerCullVisible,
            Vector3 presenterWorldPosition,
            Quaternion presenterWorldRotation,
            in PresenterWorldFacing presenterWorldFacing,
            Vector3 presenterWorldScale,
            int animatorSlot = -1)
        {
            int[] assetBehaviorIndices = definition.AssetBehaviorIndices;
            if (assetBehaviorIndices.Length == 0)
            {
                return false;
            }

            bool emittedStableVisual = false;
            BehaviorSlot[] behaviors = definition.Behaviors;
            uint localOffsetConsumedMask = 0u;
            for (int i = 0; i < assetBehaviorIndices.Length; i++)
            {
                ref readonly BehaviorSlot slot = ref behaviors[assetBehaviorIndices[i]];
                if (!IsBehaviorActive(state.BehaviorActiveMask, slot.SlotIndex))
                {
                    continue;
                }

                ref readonly AssetBindingConfig asset = ref slot.AssetBinding;
                if (TryEmitSkinnedVisualBatchFast(
                        entity,
                        in state,
                        definition,
                        in slot,
                        in asset,
                        lod,
                        presenterWorldPosition,
                        presenterWorldRotation,
                        in presenterWorldFacing,
                        presenterWorldScale,
                        animatorSlot))
                {
                    // The skinned batch consumes localOffset directly; the Emit fall-through records its own consumption.
                    PresenterLocalOffsetConsumption.MarkSlotConsumed(slot.SlotIndex, in asset, state.DefId, ref localOffsetConsumedMask);
                    emittedStableVisual = true;
                    continue;
                }

                _assetEmitter.Emit(
                    entity,
                    in state,
                    in definition,
                    in slot,
                    in asset,
                    lod,
                    ownerCullVisible,
                    presenterWorldPosition,
                    presenterWorldRotation,
                    in presenterWorldFacing,
                    presenterWorldScale,
                    ref localOffsetConsumedMask);
                emittedStableVisual |= IsCacheableVisualKind(asset.AssetKind);
            }

            return emittedStableVisual;
        }

        private bool EmitVisualProxyFast(
            Entity entity,
            in PresenterState state,
            PresenterDefinition definition,
            LODLevel lod,
            bool ownerCullVisible,
            Vector3 presenterWorldPosition,
            Quaternion presenterWorldRotation,
            in PresenterWorldFacing presenterWorldFacing,
            Vector3 presenterWorldScale,
            int animatorSlot = -1)
        {
            int[] assetBehaviorIndices = definition.AssetBehaviorIndices;
            if (assetBehaviorIndices.Length == 0)
            {
                return false;
            }

            bool emittedStableVisual = false;
            BehaviorSlot[] behaviors = definition.Behaviors;
            uint localOffsetConsumedMask = 0u;
            for (int i = 0; i < assetBehaviorIndices.Length; i++)
            {
                ref readonly BehaviorSlot slot = ref behaviors[assetBehaviorIndices[i]];
                if (!IsBehaviorActive(state.BehaviorActiveMask, slot.SlotIndex))
                {
                    continue;
                }

                ref readonly AssetBindingConfig asset = ref slot.AssetBinding;
                PresenterLocalOffsetConsumption.MarkSlotConsumed(slot.SlotIndex, in asset, state.DefId, ref localOffsetConsumedMask);
                Vector3 resolvedPosition = PresenterAssetEmitRuntime.ResolvePosition(
                    in state,
                    presenterWorldPosition,
                    slot.Motion.YDriftPerSecond);
                VisualVisibility visibility = !ownerCullVisible
                    ? VisualVisibility.Hidden
                    : (asset.HasMaxLod && lod > asset.MaxLod
                        ? VisualVisibility.Culled
                        : VisualVisibility.Visible);
                if (visibility == VisualVisibility.Visible &&
                    TryEmitSkinnedVisualBatchFast(
                        entity,
                        in state,
                        definition,
                        in slot,
                        in asset,
                        lod,
                        resolvedPosition,
                        presenterWorldRotation,
                        in presenterWorldFacing,
                        presenterWorldScale,
                        animatorSlot))
                {
                    continue;
                }

                PresentationVisualProxy proxy = BuildVisualProxyFast(
                    entity,
                    in state,
                    definition,
                    in slot,
                    in asset,
                    lod,
                    resolvedPosition,
                    presenterWorldRotation,
                    in presenterWorldFacing,
                    presenterWorldScale,
                    visibility,
                    animatorSlot);
                _requests.AddVisualProxy(state.OwnerEntity, in proxy);
                emittedStableVisual |= IsCacheableVisualKind(asset.AssetKind);
            }

            return emittedStableVisual;
        }

        private bool TryEmitSkinnedVisualBatchFast(
            Entity entity,
            in PresenterState state,
            PresenterDefinition definition,
            in BehaviorSlot slot,
            in AssetBindingConfig asset,
            LODLevel lod,
            Vector3 resolvedPosition,
            Quaternion presenterWorldRotation,
            in PresenterWorldFacing presenterWorldFacing,
            Vector3 presenterWorldScale,
            int animatorSlot = -1)
        {
            if (_skinnedVisualBatchBuffer == null ||
                asset.AssetKind != AssetKind.SkinnedMesh ||
                (asset.HasMaxLod && lod > asset.MaxLod) ||
                !ResolveAssetVisibility(entity, in asset))
            {
                return false;
            }

            VisualRenderPath renderPath = asset.RenderPath;
            if (renderPath == VisualRenderPath.None)
            {
                throw new InvalidOperationException("SkinnedMesh AssetBinding requires an explicit skinned renderPath.");
            }

            if (!renderPath.IsSkinnedLane())
            {
                return false;
            }

            if (!_skinnedVisualBatchBuffer.TryAddDirect(new SkinnedVisualBatchItem
            {
                MeshAssetId = ResolveAssetId(entity, in asset),
                Position = ResolveAssetPosition(resolvedPosition, presenterWorldRotation, presenterWorldScale, in asset),
                Rotation = ResolveAssetRotation(in asset, presenterWorldRotation),
                Scale = ResolveAssetScale(entity, in asset, presenterWorldScale),
                Color = ApplyAuthoredAlpha(ResolveAssetColor(entity, in asset, ResolveAuthoredColor(in slot)), in state, in definition, slot.Style.AlphaPolicy),
                OwnerStableId = state.OwnerStableId,
                StableId = PresenterBehaviorRuntimeUtility.ComposeVisualStableId(state.StableId, slot.SlotIndex, asset.AssetKind, state.DefId),
                MaterialId = ResolveMaterialId(entity, in asset),
                TemplateId = state.DefId,
                AnimationProfileId = definition.AnimationProfileId,
                RenderPath = renderPath,
                AssetKind = asset.AssetKind,
                SurfaceLayerKey = asset.SurfaceLayerKey,
                SortId = asset.SortId,
                MaterialCustomData = PresenterMaterialCustomDataResolver.Resolve(_runtime, entity, in asset.MaterialCustomData),
                Animator = ResolveAnimatorFast(entity, animatorSlot),
                AnimationOverlay = ResolveAnimationOverlayFast(entity, renderPath, animatorSlot),
                Visibility = VisualVisibility.Visible,
                LOD = lod,
            }))
            {
                throw new InvalidOperationException(
                    $"Skinned visual batch buffer overflowed while fast-emitting stableId={state.StableId}, definitionId={state.DefId}.");
            }

            return true;
        }

        private PresentationVisualProxy BuildVisualProxyFast(
            Entity entity,
            in PresenterState state,
            PresenterDefinition definition,
            in BehaviorSlot slot,
            in AssetBindingConfig asset,
            LODLevel lod,
            Vector3 resolvedPosition,
            Quaternion presenterWorldRotation,
            in PresenterWorldFacing presenterWorldFacing,
            Vector3 presenterWorldScale,
            VisualVisibility visibility,
            int animatorSlot = -1)
        {
            VisualRenderPath renderPath = asset.RenderPath;
            if (renderPath == VisualRenderPath.None)
            {
                throw new InvalidOperationException(
                    $"Visual AssetBinding assetKind '{asset.AssetKind}' requires an explicit renderPath.");
            }

            return new PresentationVisualProxy
            {
                ProxyKind = PresentationVisualProxyKind.Presenter,
                MeshAssetId = ResolveAssetId(entity, in asset),
                Position = ResolveAssetPosition(resolvedPosition, presenterWorldRotation, presenterWorldScale, in asset),
                Rotation = ResolveAssetRotation(in asset, presenterWorldRotation),
                Scale = ResolveAssetScale(entity, in asset, presenterWorldScale),
                Color = ApplyAuthoredAlpha(ResolveAssetColor(entity, in asset, ResolveAuthoredColor(in slot)), in state, in definition, slot.Style.AlphaPolicy),
                OwnerStableId = state.OwnerStableId,
                StableId = PresenterBehaviorRuntimeUtility.ComposeVisualStableId(state.StableId, slot.SlotIndex, asset.AssetKind, state.DefId),
                MaterialId = ResolveMaterialId(entity, in asset),
                TemplateId = state.DefId,
                AnimationProfileId = definition.AnimationProfileId,
                RenderPath = renderPath,
                AssetKind = asset.AssetKind,
                SurfaceLayerKey = asset.SurfaceLayerKey,
                SortId = asset.SortId,
                MaterialCustomData = PresenterMaterialCustomDataResolver.Resolve(_runtime, entity, in asset.MaterialCustomData),
                Mobility = asset.Mobility,
                Flags = VisualRuntimeFlags.Visible,
                Animator = renderPath.SupportsAnimatorPackedState() ? ResolveAnimatorFast(entity, animatorSlot) : default,
                AnimationOverlay = ResolveAnimationOverlayFast(entity, renderPath, animatorSlot),
                Visibility = visibility,
                LOD = lod,
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private AnimatorPackedState ResolveAnimatorFast(Entity entity, int animatorSlot = -1)
        {
            if (animatorSlot >= 0)
            {
                return _assetEmitter.GetAnimatorPackedStateBySlot(animatorSlot);
            }

            return _assetEmitter.TryGetAnimatorPackedState(entity, out AnimatorPackedState state)
                ? state
                : default;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private AnimationOverlayRequest ResolveAnimationOverlayFast(Entity entity, VisualRenderPath renderPath, int animatorSlot = -1)
        {
            if (!renderPath.SupportsAnimatorPackedState())
            {
                return default;
            }

            if (animatorSlot >= 0)
            {
                return _assetEmitter.GetAnimationOverlayBySlot(animatorSlot);
            }

            return _assetEmitter.TryGetAnimationOverlay(entity, out AnimationOverlayRequest overlay)
                ? overlay
                : default;
        }

        private static bool IsBehaviorActive(uint mask, int slotIndex)
        {
            return slotIndex is >= 0 and < 32 && (mask & (1u << slotIndex)) != 0;
        }

        private static bool IsCacheableVisualKind(AssetKind kind)
        {
            return kind is AssetKind.Mesh or AssetKind.SkinnedMesh or AssetKind.Decal or AssetKind.VFX or AssetKind.Surface;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryReplayCachedRequest(Entity entity)
        {
            if (!_singleRequestReplayCache.TryGetValue(entity, out PresentationRequestReplay request))
            {
                return false;
            }

            _requests.Replay(in request);
            return true;
        }

        private void UpdateReplayCache(Entity entity, bool replayEligible, int requestStartCount)
        {
            if (!replayEligible)
            {
                RemoveReplayCache(entity);
                return;
            }

            int emittedCount = _requests.OpCount - requestStartCount;
            if (emittedCount != 1)
            {
                RemoveReplayCache(entity);
                return;
            }

            _singleRequestReplayCache[entity] = _requests.CaptureReplay(requestStartCount);
        }

        private void RemoveReplayCache(Entity entity)
        {
            _singleRequestReplayCache.Remove(entity);
        }

        private bool HasStaticStableVisuals(in PresenterState state, in PresenterDefinition definition)
        {
            if (_stableDrawCache == null)
            {
                return false;
            }

            BehaviorSlot[] behaviors = definition.Behaviors;
            int[] cacheableAssetBehaviorIndices = definition.CacheableAssetBehaviorIndices;
            for (int i = 0; i < cacheableAssetBehaviorIndices.Length; i++)
            {
                ref readonly BehaviorSlot slot = ref behaviors[cacheableAssetBehaviorIndices[i]];
                if (_assetEmitter.TryGetStaticStableVisualId(
                        in state,
                        slot.SlotIndex,
                        slot.AssetBinding.AssetKind,
                        state.DefId,
                        out int stableId) &&
                    _stableDrawCache.Contains(stableId))
                {
                    return true;
                }
            }

            return false;
        }

        private void RemoveStableCacheIfPresent(in PresenterState state, in PresenterDefinition definition, ref PresenterEmitCache emitCache)
        {
            if (_stableDrawCache == null)
            {
                emitCache.StableVisualPresent = 0;
                return;
            }

            _assetEmitter.RemoveStaticStableVisuals(in state, in definition, _stableDrawCache);
            emitCache.StableVisualPresent = 0;
        }

        private void RemoveRetainedPresentationRequestIfPresent(in PresenterState state, in PresenterDefinition definition)
        {
            if (!definition.UsesRetainedPresentationRequest ||
                definition.AssetBehaviorIndices.Length != 1 ||
                definition.Behaviors == null)
            {
                return;
            }

            ref readonly BehaviorSlot slot = ref definition.Behaviors[definition.AssetBehaviorIndices[0]];
            int stableId = slot.AssetBinding.AssetKind switch
            {
                AssetKind.WorldHud => HudItemIdentity.ComposePresenterStableId(state.StableId, WorldHudItemKind.Bar, definition.Id, slot.SlotIndex),
                AssetKind.WorldText => HudItemIdentity.ComposePresenterStableId(state.StableId, WorldHudItemKind.Text, definition.Id, slot.SlotIndex),
                AssetKind.Spline => PresenterBehaviorRuntimeUtility.ComposeVisualStableId(state.StableId, slot.SlotIndex, slot.AssetBinding.AssetKind, state.DefId),
                AssetKind.GroundOverlay => PresenterBehaviorRuntimeUtility.ComposeVisualStableId(state.StableId, slot.SlotIndex, slot.AssetBinding.AssetKind, state.DefId),
                _ => 0,
            };
            if (stableId <= 0)
            {
                return;
            }

            switch (slot.AssetBinding.AssetKind)
            {
                case AssetKind.WorldHud:
                case AssetKind.WorldText:
                    _requests.RemoveWorldHud(state.OwnerEntity, stableId);
                    break;
                case AssetKind.Spline:
                    _requests.RemoveSplineRibbon(state.OwnerEntity, stableId);
                    break;
                case AssetKind.GroundOverlay:
                    _requests.RemoveGroundOverlay(state.OwnerEntity, stableId);
                    break;
            }
        }

        private void RemoveRetainedPresentationRequestIfPresent(
            in PresenterState state,
            in PresenterDefinition definition,
            ref PresenterEmitCache emitCache)
        {
            if (emitCache.RetainedRequestPresent == 0)
            {
                return;
            }

            RemoveRetainedPresentationRequestIfPresent(in state, in definition);
            emitCache.RetainedRequestPresent = 0;
        }

        private void RemoveSurfaceSourceIfPresent(
            in PresenterState state,
            in PresenterDefinition definition,
            ref PresenterEmitCache emitCache)
        {
            if (!definition.HasSurfaceAuthoring)
            {
                return;
            }

            _requests.RemoveSurfaceSource(state.OwnerEntity, state.StableId);
            emitCache.RetainedRequestPresent = 0;
        }

        private void UpdateStableVisualPositions(in PresenterState state, in PresenterDefinition definition, Vector3 presenterWorldPosition, Quaternion presenterWorldRotation, Vector3 presenterWorldScale)
        {
            if (_stableDrawCache == null)
            {
                return;
            }

            BehaviorSlot[] behaviors = definition.Behaviors;
            int[] cacheableAssetBehaviorIndices = definition.CacheableAssetBehaviorIndices;
            uint localOffsetConsumedMask = 0u;
            for (int i = 0; i < cacheableAssetBehaviorIndices.Length; i++)
            {
                ref readonly BehaviorSlot slot = ref behaviors[cacheableAssetBehaviorIndices[i]];
                if (_assetEmitter.TryGetStaticStableVisualId(
                    in state,
                    slot.SlotIndex,
                    slot.AssetBinding.AssetKind,
                    state.DefId,
                    out int stableId))
                {
                    PresenterLocalOffsetConsumption.MarkSlotConsumed(slot.SlotIndex, in slot.AssetBinding, state.DefId, ref localOffsetConsumedMask);
                    Vector3 position = PresenterAssetEmitRuntime.ResolvePosition(in state, presenterWorldPosition, slot.Motion.YDriftPerSecond);
                    Vector3 assetPosition = ResolveAssetPosition(position, presenterWorldRotation, presenterWorldScale, in slot.AssetBinding);
                    _stableDrawCache.UpdatePosition(stableId, assetPosition);
                }
            }
        }

        private static void UpdateEmitCache(
            ref PresenterEmitCache emitCache,
            int version,
            Vector3 emitPosition,
            bool ownerCullVisible,
            LODLevel lod,
            byte stableVisualPresent,
            byte retainedRequestPresent)
        {
            emitCache.CachedVersion = version;
            emitCache.LastEmitPosition = emitPosition;
            emitCache.LastOwnerCullVisible = ownerCullVisible ? (byte)1 : (byte)0;
            emitCache.LastLod = lod;
            emitCache.StableVisualPresent = stableVisualPresent;
            emitCache.RetainedRequestPresent = retainedRequestPresent;
        }
    }
}
