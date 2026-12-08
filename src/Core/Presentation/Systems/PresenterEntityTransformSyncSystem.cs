using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using Arch.Core;
using Arch.Core.Extensions.Dangerous;
using Arch.LowLevel.Jagged;
using Arch.System;
using Ludots.Core.Components;
using Ludots.Core.Mathematics;
using Ludots.Core.Presentation.Commands;
using Ludots.Core.Presentation.Components;
using Ludots.Core.Presentation.Hud;
using Ludots.Core.Presentation.Presenters;
using Ludots.Platform.Abstractions;
using Schedulers;

namespace Ludots.Core.Presentation.Systems
{
    public sealed class PresenterEntityTransformSyncSystem : BaseSystem<World, float>
    {
        private static readonly QueryDescription OwnerPayloadTransformSyncQuery = new QueryDescription()
            .WithAll<WorldPositionCm, VisualTransform, PresentationOwnerHasPresenterPayload>()
            .WithNone<PresentationStaticTransform>();

        private static readonly QueryDescription EntityAnchoredQuery = new QueryDescription()
            .WithAll<PresenterState, PresenterWorldPosition, PresenterWorldPlanePosition, PresenterWorldRotation, PresenterWorldFacing, PresenterWorldScale, PresenterTransformSource, PresenterEmitCache, PerfTransformSyncTick>()
            .WithNone<PresenterBootstrapPending, PerfStaticStableVisual, PerfOwnerPayloadTransformSync>();

        private static readonly QueryDescription OwnerPayloadAttachedTransformSyncQuery = new QueryDescription()
            .WithAll<PresenterState, PresenterParent, PresenterTransformSource, PresenterWorldPosition, PresenterWorldPlanePosition, PresenterWorldRotation, PresenterWorldFacing, PresenterWorldScale, PresenterEmitCache, PerfOwnerPayloadAttachedTransformSync>()
            .WithNone<PresenterBootstrapPending>();

        private static readonly QueryDescription DebugSyncPathQuery = new QueryDescription()
            .WithAll<PresenterState, PresenterTransformSource, PresenterWorldPosition, PerfTransformSyncTick>()
            .WithNone<PresenterBootstrapPending, PerfStaticStableVisual>();

        private readonly PresentationTimingDiagnostics? _timingDiagnostics;
        private readonly PresenterEntityRuntime _runtime;
        private readonly PresenterDefinitionRegistry? _definitions;
        private Chunk[] _ownerSyncChunks = Array.Empty<Chunk>();
        private OwnerTransformSyncJob[] _ownerSyncJobs = Array.Empty<OwnerTransformSyncJob>();
        private JobHandle[] _ownerSyncHandles = Array.Empty<JobHandle>();

        public bool DebugSyncPathAssertionsEnabled { get; set; }

        public PresenterEntityTransformSyncSystem(
            World world,
            PresenterEntityRuntime runtime,
            PresenterDefinitionRegistry definitions,
            PresentationTimingDiagnostics? timingDiagnostics = null)
            : base(world)
        {
            _timingDiagnostics = timingDiagnostics;
            _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
            _definitions = definitions;
            if (definitions != null)
            {
                _runtime.BindDefinitions(definitions);
            }
        }

        public override void Update(in float dt)
        {
            long start = _timingDiagnostics != null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;

            bool ownerPayloadTransformsChanged = SyncSingleRootOwnerPayloads();

            // Presenters anchored to the same owner are created consecutively and stay adjacent in
            // iteration order; resolving each owner once per Update is bit-identical because nothing
            // mutates VisualTransform/FacingDirection while this system runs.
            Entity resolvedOwner = Entity.Null;
            bool resolvedOwnerAlive = false;
            bool resolvedOwnerHasTransform = false;
            VisualTransform resolvedOwnerTransform = default;
            PresenterWorldFacing resolvedOwnerFacing = default;

            foreach (ref var chunk in World.Query(in EntityAnchoredQuery))
            {
                ref Entity entityFirst = ref chunk.Entity(0);
                Span<PresenterState> states = chunk.GetSpan<PresenterState>();
                Span<PresenterWorldPosition> positions = chunk.GetSpan<PresenterWorldPosition>();
                Span<PresenterWorldPlanePosition> planePositions = chunk.GetSpan<PresenterWorldPlanePosition>();
                Span<PresenterWorldRotation> rotations = chunk.GetSpan<PresenterWorldRotation>();
                Span<PresenterWorldFacing> facings = chunk.GetSpan<PresenterWorldFacing>();
                Span<PresenterWorldScale> scales = chunk.GetSpan<PresenterWorldScale>();
                Span<PresenterTransformSource> sources = chunk.GetSpan<PresenterTransformSource>();
                Span<PresenterEmitCache> emitCaches = chunk.GetSpan<PresenterEmitCache>();
                bool hasRetainedPresentationRequest = chunk.Has<PerfRetainedPresentationRequest>();
                bool hasEmitWorkMarker = chunk.Has<PerfHasEmitWork>();

                foreach (int index in chunk)
                {
                    ref PresenterState state = ref states[index];
                    if (state.AnchorKind != PresentationAnchorKind.Entity ||
                        sources[index].Value != TransformSource.EntityTransform)
                    {
                        continue;
                    }

                    Entity owner = state.OwnerEntity;
                    if (owner != resolvedOwner)
                    {
                        resolvedOwner = owner;
                        resolvedOwnerAlive = World.IsAlive(owner);
                        resolvedOwnerHasTransform = false;
                        resolvedOwnerFacing = default;
                        if (resolvedOwnerAlive)
                        {
                            ref VisualTransform ownerTransformRef = ref World.TryGetRef<VisualTransform>(owner, out bool hasOwnerTransform);
                            resolvedOwnerHasTransform = hasOwnerTransform;
                            if (hasOwnerTransform)
                            {
                                resolvedOwnerTransform = ownerTransformRef;
                                ref FacingDirection ownerFacingRef = ref World.TryGetRef<FacingDirection>(owner, out bool hasOwnerFacing);
                                resolvedOwnerFacing = hasOwnerFacing
                                    ? new PresenterWorldFacing { AngleRad = ownerFacingRef.AngleRad, HasValue = 1 }
                                    : default;
                            }
                        }
                    }

                    if (!resolvedOwnerAlive ||
                        !resolvedOwnerHasTransform ||
                        !_definitions.TryGet(state.DefId, out PresenterDefinition definition))
                    {
                        continue;
                    }

                    VisualTransform ownerTransform = resolvedOwnerTransform;
                    Vector3 newPosition = ownerTransform.Position + definition.PositionOffset;
                    Vector2 newPlanePosition = WorldPlane2D.VisualMetersToLogicCm(in newPosition);
                    Quaternion newRotation = VisualMath.NormalizeOrIdentity(ownerTransform.Rotation);
                    PresenterWorldFacing newFacing = resolvedOwnerFacing;
                    Vector3 newScale = VisualMath.NormalizeScale(ownerTransform.Scale);

                    bool changed =
                        positions[index].Value != newPosition ||
                        planePositions[index].ValueCm != newPlanePosition ||
                        rotations[index].Value != newRotation ||
                        facings[index].AngleRad != newFacing.AngleRad ||
                        facings[index].HasValue != newFacing.HasValue ||
                        scales[index].Value != newScale;
                    if (!changed)
                    {
                        continue;
                    }

                    bool positionOnly = scales[index].Value == newScale;
                    positions[index].Value = newPosition;
                    planePositions[index].ValueCm = newPlanePosition;
                    rotations[index].Value = newRotation;
                    facings[index] = newFacing;
                    scales[index].Value = newScale;
                    Entity presenter = Unsafe.Add(ref entityFirst, index);
                    if (hasEmitWorkMarker)
                    {
                        _runtime.MarkCompiledTransformDrivenEmitDirty(
                            presenter,
                            ref emitCaches[index],
                            hasStaticStableVisual: false,
                            hasRetainedPresentationRequest,
                            positionOnly);
                    }
                    else
                    {
                        _runtime.MarkCompiledTransformDrivenEmitDirty(
                            presenter,
                            ref emitCaches[index],
                            definition,
                            state.BehaviorActiveMask,
                            hasEmitWorkMarker: false,
                            hasRetainedPresentationRequest,
                            positionOnly);
                    }
                    if (SyncFastAttachedChildren(presenter, in newPosition, in newRotation, in newFacing, in newScale))
                    {
                        PropagateInheritedChildTransforms(presenter);
                    }
                }
            }

            if (ownerPayloadTransformsChanged)
            {
                SyncOwnerPayloadAttachedChildren();
            }

            RunDebugSyncPathAssertions();

            if (_timingDiagnostics != null)
            {
                _timingDiagnostics.ObservePresenterEntityTransformSync(
                    (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000d / System.Diagnostics.Stopwatch.Frequency);
            }
        }

        [System.Diagnostics.Conditional("DEBUG")]
        private void RunDebugSyncPathAssertions()
        {
            if (!DebugSyncPathAssertionsEnabled)
            {
                return;
            }

            foreach (ref var chunk in World.Query(in DebugSyncPathQuery))
            {
                Span<PresenterState> states = chunk.GetSpan<PresenterState>();
                Span<PresenterTransformSource> sources = chunk.GetSpan<PresenterTransformSource>();
                Span<PresenterWorldPosition> positions = chunk.GetSpan<PresenterWorldPosition>();
                ref Entity entityFirst = ref chunk.Entity(0);
                foreach (int index in chunk)
                {
                    ref readonly PresenterState state = ref states[index];
                    if (state.AnchorKind != PresentationAnchorKind.Entity ||
                        sources[index].Value != TransformSource.EntityTransform ||
                        !World.IsAlive(state.OwnerEntity))
                    {
                        continue;
                    }

                    Entity presenter = Unsafe.Add(ref entityFirst, index);
                    bool ownerNamesPresenterAsSingleRoot = World.TryGet(
                        state.OwnerEntity,
                        out PresentationOwnerHasPresenterPayload payload) &&
                        payload.RootCount == 1 &&
                        payload.SingleRootPresenter == presenter &&
                        payload.SingleRootTransformSync != 0;
                    System.Diagnostics.Debug.Assert(
                        World.Has<PerfOwnerPayloadTransformSync>(presenter) == ownerNamesPresenterAsSingleRoot,
                        $"Presenter {presenter.Id} fast-path marker disagrees with owner {state.OwnerEntity.Id} payload; the owner payload write is the single sync-path decision point.");

                    if (!World.Has<VisualTransform>(state.OwnerEntity))
                    {
                        continue;
                    }

                    VisualTransform ownerTransform = World.Get<VisualTransform>(state.OwnerEntity);
                    if (!_definitions.TryGet(state.DefId, out PresenterDefinition assertionDefinition))
                    {
                        continue;
                    }

                    Vector3 ownerPosition = ownerTransform.Position + assertionDefinition.PositionOffset;
                    Vector3 presenterPosition = positions[index].Value;
                    System.Diagnostics.Debug.Assert(
                        Math.Abs(presenterPosition.X - ownerPosition.X) <= 0.001f &&
                        Math.Abs(presenterPosition.Y - ownerPosition.Y) <= 0.001f &&
                        Math.Abs(presenterPosition.Z - ownerPosition.Z) <= 0.001f,
                        $"Presenter {presenter.Id} at {presenterPosition} did not catch up to owner {state.OwnerEntity.Id} VisualTransform {ownerPosition}; neither the single-root fast path nor the per-presenter anchored path covered it.");
                }
            }
        }

        private bool SyncSingleRootOwnerPayloads()
        {
            int chunkCount = 0;
            foreach (ref var chunk in World.Query(in OwnerPayloadTransformSyncQuery))
            {
                if (chunkCount >= _ownerSyncChunks.Length)
                {
                    Array.Resize(ref _ownerSyncChunks, Math.Max(64, _ownerSyncChunks.Length * 2));
                }
                _ownerSyncChunks[chunkCount++] = chunk;
            }

            if (chunkCount >= 8 && World.SharedJobScheduler is { IsMainThread: true } scheduler)
            {
                return SyncSingleRootOwnerPayloadsParallel(scheduler, chunkCount);
            }

            bool anyChanged = false;
            JaggedArray<EntityData> entityData = World.GetEntityDataArray();
            int entityDataLength = entityData.Capacity;
            Archetype? cachedArchetype = null;
            bool cachedArchetypeEligible = false;
            bool cachedHasState = false;
            bool cachedHasChildren = false;
            bool cachedHasStaticStable = false;
            bool cachedHasRetained = false;
            bool cachedHasEmitWork = false;
            int cachedChunkIndex = -1;
            PresenterWorldPosition[]? cachedPositions = null;
            PresenterWorldPlanePosition[]? cachedPlanePositions = null;
            PresenterWorldRotation[]? cachedRotations = null;
            PresenterWorldFacing[]? cachedFacings = null;
            PresenterWorldScale[]? cachedScales = null;
            PresenterEmitCache[]? cachedEmitCaches = null;
            PresenterState[]? cachedStates = null;
            int cachedDefId = int.MinValue;
            bool cachedHasDefOffset = false;
            Vector3 cachedDefOffset = default;

            for (int ci = 0; ci < chunkCount; ci++)
            {
                ref Chunk chunk = ref _ownerSyncChunks[ci];
                Span<WorldPositionCm> worldPositions = chunk.GetSpan<WorldPositionCm>();
                Span<VisualTransform> visuals = chunk.GetSpan<VisualTransform>();
                Span<PresentationOwnerHasPresenterPayload> payloads = chunk.GetSpan<PresentationOwnerHasPresenterPayload>();
                bool hasFacings = chunk.Has<FacingDirection>();
                Span<FacingDirection> ownerFacings = hasFacings ? chunk.GetSpan<FacingDirection>() : default;

                foreach (int index in chunk)
                {
                    ref readonly PresentationOwnerHasPresenterPayload payload = ref payloads[index];
                    if (payload.RootCount != 1 ||
                        payload.SingleRootTransformSync == 0 ||
                        payload.SingleRootPresenter == Entity.Null)
                    {
                        continue;
                    }

                    Entity presenter = payload.SingleRootPresenter;
                    if ((uint)presenter.Id >= (uint)entityDataLength)
                    {
                        continue;
                    }

                    ref readonly EntityData data = ref entityData[presenter.Id];
                    Archetype? archetype = data.Archetype;
                    if (archetype == null || data.Version != presenter.Version)
                    {
                        continue;
                    }

                    if (!ReferenceEquals(archetype, cachedArchetype))
                    {
                        cachedArchetype = archetype;
                        cachedChunkIndex = -1;
                        cachedArchetypeEligible =
                            archetype.Has<PresenterWorldPosition>() &&
                            archetype.Has<PresenterWorldPlanePosition>() &&
                            archetype.Has<PresenterWorldRotation>() &&
                            archetype.Has<PresenterWorldFacing>() &&
                            archetype.Has<PresenterWorldScale>() &&
                            archetype.Has<PresenterEmitCache>();
                        if (cachedArchetypeEligible)
                        {
                            cachedHasState = archetype.Has<PresenterState>();
                            cachedHasChildren = archetype.Has<PresenterChildren>();
                            cachedHasStaticStable = archetype.Has<PerfStaticStableVisual>();
                            cachedHasRetained = archetype.Has<PerfRetainedPresentationRequest>();
                            cachedHasEmitWork = archetype.Has<PerfHasEmitWork>();
                        }
                    }

                    if (!cachedArchetypeEligible)
                    {
                        continue;
                    }

                    int chunkIndex = data.Slot.ChunkIndex;
                    if (chunkIndex != cachedChunkIndex)
                    {
                        cachedChunkIndex = chunkIndex;
                        ref Chunk presenterChunk = ref archetype.GetChunk(chunkIndex);
                        cachedPositions = presenterChunk.GetArray<PresenterWorldPosition>();
                        cachedPlanePositions = presenterChunk.GetArray<PresenterWorldPlanePosition>();
                        cachedRotations = presenterChunk.GetArray<PresenterWorldRotation>();
                        cachedFacings = presenterChunk.GetArray<PresenterWorldFacing>();
                        cachedScales = presenterChunk.GetArray<PresenterWorldScale>();
                        cachedEmitCaches = presenterChunk.GetArray<PresenterEmitCache>();
                        cachedStates = cachedHasState ? presenterChunk.GetArray<PresenterState>() : null;
                    }

                    int row = data.Slot.Index;
                    VisualTransform ownerTransform = visuals[index];
                    Vector3 newPosition = ownerTransform.Position;
                    Vector2 newPlanePosition = worldPositions[index].Value.ToVector2();
                    Quaternion newRotation = VisualMath.NormalizeOrIdentity(ownerTransform.Rotation);
                    PresenterWorldFacing newFacing = hasFacings
                        ? new PresenterWorldFacing
                        {
                            AngleRad = ownerFacings[index].AngleRad,
                            HasValue = 1,
                        }
                        : default;
                    Vector3 newScale = VisualMath.NormalizeScale(ownerTransform.Scale);
                    if (cachedStates != null)
                    {
                        int defId = cachedStates[row].DefId;
                        if (defId != cachedDefId)
                        {
                            cachedDefId = defId;
                            if (_definitions.TryGet(defId, out PresenterDefinition singleRootDefinition))
                            {
                                cachedHasDefOffset = true;
                                cachedDefOffset = singleRootDefinition.PositionOffset;
                            }
                            else
                            {
                                cachedHasDefOffset = false;
                                cachedDefOffset = default;
                            }
                        }

                        if (cachedHasDefOffset)
                        {
                            newPosition += cachedDefOffset;
                            newPlanePosition = WorldPlane2D.VisualMetersToLogicCm(in newPosition);
                        }
                    }

                    ref PresenterWorldPosition position = ref cachedPositions![row];
                    ref PresenterWorldPlanePosition planePosition = ref cachedPlanePositions![row];
                    ref PresenterWorldRotation rotation = ref cachedRotations![row];
                    ref PresenterWorldFacing facing = ref cachedFacings![row];
                    ref PresenterWorldScale scale = ref cachedScales![row];
                    bool changed =
                        position.Value != newPosition ||
                        planePosition.ValueCm != newPlanePosition ||
                        rotation.Value != newRotation ||
                        facing.AngleRad != newFacing.AngleRad ||
                        facing.HasValue != newFacing.HasValue ||
                        scale.Value != newScale;
                    if (!changed)
                    {
                        continue;
                    }

                    anyChanged = true;
                    bool positionOnly = scale.Value == newScale;
                    position.Value = newPosition;
                    planePosition.ValueCm = newPlanePosition;
                    rotation.Value = newRotation;
                    facing = newFacing;
                    scale.Value = newScale;
                    if (cachedHasStaticStable || cachedHasRetained || !cachedHasEmitWork)
                    {
                        _runtime.MarkCompiledTransformDrivenEmitDirty(
                            presenter,
                            ref cachedEmitCaches![row],
                            cachedHasStaticStable,
                            cachedHasRetained,
                            positionOnly);
                    }

                    if (cachedHasChildren &&
                        SyncFastAttachedChildren(presenter, in newPosition, in newRotation, in newFacing, in newScale))
                    {
                        PropagateInheritedChildTransforms(presenter);
                    }

                    if (!cachedHasEmitWork)
                    {
                        entityData = World.GetEntityDataArray();
                        entityDataLength = entityData.Capacity;
                        cachedArchetype = null;
                        cachedChunkIndex = -1;
                    }
                }
            }

            return anyChanged;
        }

        private bool SyncSingleRootOwnerPayloadsParallel(JobScheduler scheduler, int chunkCount)
        {
            int workers = Math.Min(Math.Clamp(Environment.ProcessorCount / 2, 2, 8), chunkCount);
            if (_ownerSyncJobs.Length < workers)
            {
                var jobs = new OwnerTransformSyncJob[workers];
                for (int i = 0; i < _ownerSyncJobs.Length; i++) jobs[i] = _ownerSyncJobs[i];
                for (int i = _ownerSyncJobs.Length; i < workers; i++) jobs[i] = new OwnerTransformSyncJob();
                _ownerSyncJobs = jobs;
                _ownerSyncHandles = new JobHandle[workers];
            }

            JaggedArray<EntityData> entityData = World.GetEntityDataArray();
            int entityDataCapacity = entityData.Capacity;
            int baseLen = chunkCount / workers;
            int rem = chunkCount % workers;
            int start = 0;
            for (int w = 0; w < workers; w++)
            {
                int len = baseLen + (w < rem ? 1 : 0);
                var job = _ownerSyncJobs[w];
                job.Chunks = _ownerSyncChunks;
                job.StartChunk = start;
                job.EndChunk = start + len;
                job.EntityData = entityData;
                job.EntityDataCapacity = entityDataCapacity;
                job.Definitions = _definitions;
                job.AnyChanged = false;
                job.DeferredCount = 0;
                _ownerSyncHandles[w] = scheduler.Schedule(job);
                start += len;
            }

            scheduler.Flush();
            bool anyChanged = false;
            for (int w = 0; w < workers; w++)
            {
                _ownerSyncHandles[w].Complete();
                anyChanged |= _ownerSyncJobs[w].AnyChanged;
            }

            for (int w = 0; w < workers; w++)
            {
                var job = _ownerSyncJobs[w];
                int deferred = job.DeferredCount;
                for (int i = 0; i < deferred; i++)
                {
                    ref readonly DeferredSingleRootSync item = ref job.Deferred[i];
                    if (item.HasStaticStable || item.HasRetained || !item.HasEmitWork)
                    {
                        MarkEmitDirty(item.Presenter, item.PositionOnly);
                    }

                    if (item.HasChildren &&
                        SyncFastAttachedChildren(item.Presenter, in item.Position, in item.Rotation, in item.Facing, in item.Scale))
                    {
                        PropagateInheritedChildTransforms(item.Presenter);
                    }
                }
            }

            return anyChanged;
        }

        private struct DeferredSingleRootSync
        {
            public Entity Presenter;
            public Vector3 Position;
            public Quaternion Rotation;
            public PresenterWorldFacing Facing;
            public Vector3 Scale;
            public bool PositionOnly;
            public bool HasStaticStable;
            public bool HasRetained;
            public bool HasEmitWork;
            public bool HasChildren;
        }

        private sealed class OwnerTransformSyncJob : IJob
        {
            public Chunk[] Chunks = Array.Empty<Chunk>();
            public int StartChunk;
            public int EndChunk;
            public JaggedArray<EntityData> EntityData = null!;
            public int EntityDataCapacity;
            public PresenterDefinitionRegistry? Definitions;
            public bool AnyChanged;
            public DeferredSingleRootSync[] Deferred = new DeferredSingleRootSync[64];
            public int DeferredCount;

            public void Execute()
            {
                bool anyChanged = false;
                int deferred = 0;
                JaggedArray<EntityData> entityData = EntityData;
                int entityDataLength = EntityDataCapacity;
                PresenterDefinitionRegistry? definitions = Definitions;
                Archetype? cachedArchetype = null;
                bool cachedArchetypeEligible = false;
                bool cachedHasState = false;
                bool cachedHasChildren = false;
                bool cachedHasStaticStable = false;
                bool cachedHasRetained = false;
                bool cachedHasEmitWork = false;
                int cachedChunkIndex = -1;
                PresenterWorldPosition[]? cachedPositions = null;
                PresenterWorldPlanePosition[]? cachedPlanePositions = null;
                PresenterWorldRotation[]? cachedRotations = null;
                PresenterWorldFacing[]? cachedFacings = null;
                PresenterWorldScale[]? cachedScales = null;
                PresenterState[]? cachedStates = null;
                int cachedDefId = int.MinValue;
                bool cachedHasDefOffset = false;
                Vector3 cachedDefOffset = default;

                for (int ci = StartChunk; ci < EndChunk; ci++)
                {
                    ref Chunk chunk = ref Chunks[ci];
                    int count = chunk.Count;
                    Span<WorldPositionCm> worldPositions = chunk.GetSpan<WorldPositionCm>();
                    Span<VisualTransform> visuals = chunk.GetSpan<VisualTransform>();
                    Span<PresentationOwnerHasPresenterPayload> payloads = chunk.GetSpan<PresentationOwnerHasPresenterPayload>();
                    bool hasFacings = chunk.Has<FacingDirection>();
                    Span<FacingDirection> ownerFacings = hasFacings ? chunk.GetSpan<FacingDirection>() : default;

                    for (int index = 0; index < count; index++)
                    {
                        ref readonly PresentationOwnerHasPresenterPayload payload = ref payloads[index];
                        if (payload.RootCount != 1 ||
                            payload.SingleRootTransformSync == 0 ||
                            payload.SingleRootPresenter == Entity.Null)
                        {
                            continue;
                        }

                        Entity presenter = payload.SingleRootPresenter;
                        if ((uint)presenter.Id >= (uint)entityDataLength)
                        {
                            continue;
                        }

                        ref readonly EntityData data = ref entityData[presenter.Id];
                        Archetype? archetype = data.Archetype;
                        if (archetype == null || data.Version != presenter.Version)
                        {
                            continue;
                        }

                        if (!ReferenceEquals(archetype, cachedArchetype))
                        {
                            cachedArchetype = archetype;
                            cachedChunkIndex = -1;
                            cachedArchetypeEligible =
                                archetype.Has<PresenterWorldPosition>() &&
                                archetype.Has<PresenterWorldPlanePosition>() &&
                                archetype.Has<PresenterWorldRotation>() &&
                                archetype.Has<PresenterWorldFacing>() &&
                                archetype.Has<PresenterWorldScale>() &&
                                archetype.Has<PresenterEmitCache>();
                            if (cachedArchetypeEligible)
                            {
                                cachedHasState = archetype.Has<PresenterState>();
                                cachedHasChildren = archetype.Has<PresenterChildren>();
                                cachedHasStaticStable = archetype.Has<PerfStaticStableVisual>();
                                cachedHasRetained = archetype.Has<PerfRetainedPresentationRequest>();
                                cachedHasEmitWork = archetype.Has<PerfHasEmitWork>();
                            }
                        }

                        if (!cachedArchetypeEligible)
                        {
                            continue;
                        }

                        int chunkIndex = data.Slot.ChunkIndex;
                        if (chunkIndex != cachedChunkIndex)
                        {
                            cachedChunkIndex = chunkIndex;
                            ref Chunk presenterChunk = ref archetype.GetChunk(chunkIndex);
                            cachedPositions = presenterChunk.GetArray<PresenterWorldPosition>();
                            cachedPlanePositions = presenterChunk.GetArray<PresenterWorldPlanePosition>();
                            cachedRotations = presenterChunk.GetArray<PresenterWorldRotation>();
                            cachedFacings = presenterChunk.GetArray<PresenterWorldFacing>();
                            cachedScales = presenterChunk.GetArray<PresenterWorldScale>();
                            cachedStates = cachedHasState ? presenterChunk.GetArray<PresenterState>() : null;
                        }

                        int row = data.Slot.Index;
                        VisualTransform ownerTransform = visuals[index];
                        Vector3 newPosition = ownerTransform.Position;
                        Vector2 newPlanePosition = worldPositions[index].Value.ToVector2();
                        Quaternion newRotation = VisualMath.NormalizeOrIdentity(ownerTransform.Rotation);
                        PresenterWorldFacing newFacing = hasFacings
                            ? new PresenterWorldFacing
                            {
                                AngleRad = ownerFacings[index].AngleRad,
                                HasValue = 1,
                            }
                            : default;
                        Vector3 newScale = VisualMath.NormalizeScale(ownerTransform.Scale);
                        if (cachedStates != null && definitions != null)
                        {
                            int defId = cachedStates[row].DefId;
                            if (defId != cachedDefId)
                            {
                                cachedDefId = defId;
                                if (definitions.TryGet(defId, out PresenterDefinition singleRootDefinition))
                                {
                                    cachedHasDefOffset = true;
                                    cachedDefOffset = singleRootDefinition.PositionOffset;
                                }
                                else
                                {
                                    cachedHasDefOffset = false;
                                    cachedDefOffset = default;
                                }
                            }

                            if (cachedHasDefOffset)
                            {
                                newPosition += cachedDefOffset;
                                newPlanePosition = WorldPlane2D.VisualMetersToLogicCm(in newPosition);
                            }
                        }

                        ref PresenterWorldPosition position = ref cachedPositions![row];
                        ref PresenterWorldPlanePosition planePosition = ref cachedPlanePositions![row];
                        ref PresenterWorldRotation rotation = ref cachedRotations![row];
                        ref PresenterWorldFacing facing = ref cachedFacings![row];
                        ref PresenterWorldScale scale = ref cachedScales![row];
                        bool changed =
                            position.Value != newPosition ||
                            planePosition.ValueCm != newPlanePosition ||
                            rotation.Value != newRotation ||
                            facing.AngleRad != newFacing.AngleRad ||
                            facing.HasValue != newFacing.HasValue ||
                            scale.Value != newScale;
                        if (!changed)
                        {
                            continue;
                        }

                        anyChanged = true;
                        bool positionOnly = scale.Value == newScale;
                        position.Value = newPosition;
                        planePosition.ValueCm = newPlanePosition;
                        rotation.Value = newRotation;
                        facing = newFacing;
                        scale.Value = newScale;
                        if (cachedHasStaticStable || cachedHasRetained || !cachedHasEmitWork || cachedHasChildren)
                        {
                            if (deferred >= Deferred.Length)
                            {
                                Array.Resize(ref Deferred, Deferred.Length * 2);
                            }
                            Deferred[deferred++] = new DeferredSingleRootSync
                            {
                                Presenter = presenter,
                                Position = newPosition,
                                Rotation = newRotation,
                                Facing = newFacing,
                                Scale = newScale,
                                PositionOnly = positionOnly,
                                HasStaticStable = cachedHasStaticStable,
                                HasRetained = cachedHasRetained,
                                HasEmitWork = cachedHasEmitWork,
                                HasChildren = cachedHasChildren,
                            };
                        }
                    }
                }

                AnyChanged = anyChanged;
                DeferredCount = deferred;
            }
        }

        private void SyncOwnerPayloadAttachedChildren()
        {
            int cachedDefinitionId = -1;
            PresenterDefinition? cachedDefinition = null;
            foreach (ref var chunk in World.Query(in OwnerPayloadAttachedTransformSyncQuery))
            {
                ref Entity entityFirst = ref chunk.Entity(0);
                Span<PresenterState> states = chunk.GetSpan<PresenterState>();
                Span<PresenterParent> parents = chunk.GetSpan<PresenterParent>();
                Span<PresenterTransformSource> sources = chunk.GetSpan<PresenterTransformSource>();
                Span<PresenterWorldPosition> positions = chunk.GetSpan<PresenterWorldPosition>();
                Span<PresenterWorldPlanePosition> planePositions = chunk.GetSpan<PresenterWorldPlanePosition>();
                Span<PresenterWorldRotation> rotations = chunk.GetSpan<PresenterWorldRotation>();
                Span<PresenterWorldFacing> facings = chunk.GetSpan<PresenterWorldFacing>();
                Span<PresenterWorldScale> scales = chunk.GetSpan<PresenterWorldScale>();
                Span<PresenterEmitCache> emitCaches = chunk.GetSpan<PresenterEmitCache>();
                bool hasStaticStableVisual = chunk.Has<PerfStaticStableVisual>();
                bool hasRetainedPresentationRequest = chunk.Has<PerfRetainedPresentationRequest>();
                bool hasTransformOverride = chunk.Has<PresenterInstanceTransformOverride>();
                Span<PresenterInstanceTransformOverride> transformOverrides = hasTransformOverride
                    ? chunk.GetSpan<PresenterInstanceTransformOverride>()
                    : default;

                foreach (int index in chunk)
                {
                    Entity parent = parents[index].Parent;
                    if (parent == Entity.Null || !World.IsAlive(parent))
                    {
                        continue;
                    }

                    ref PresenterState state = ref states[index];
                    if (state.DefId != cachedDefinitionId)
                    {
                        cachedDefinitionId = state.DefId;
                        cachedDefinition = _definitions != null && _definitions.TryGet(state.DefId, out PresenterDefinition definition)
                            ? definition
                            : null;
                    }

                    if (cachedDefinition == null ||
                        !cachedDefinition.SupportsFastParentAttachmentTick ||
                        (uint)cachedDefinition.FastParentAttachmentBehaviorIndex >= (uint)cachedDefinition.Behaviors.Length)
                    {
                        throw new InvalidOperationException(
                            $"Presenter {Unsafe.Add(ref entityFirst, index).Id} has the owner-payload attachment marker without a compiled fast attachment definition.");
                    }

                    ref readonly BehaviorSlot slot = ref cachedDefinition.Behaviors[cachedDefinition.FastParentAttachmentBehaviorIndex];
                    if (!IsBehaviorActive(state.BehaviorActiveMask, slot.SlotIndex))
                    {
                        continue;
                    }

                    var parentTransform = World.Get<PresenterWorldPosition, PresenterWorldRotation, PresenterWorldFacing, PresenterWorldScale>(parent);
                    Entity child = Unsafe.Add(ref entityFirst, index);
                    ApplyFastParentAttachment(
                        child,
                        in slot.Attachment,
                        in parentTransform.t0.Value,
                        in parentTransform.t1.Value,
                        in parentTransform.t2,
                        in parentTransform.t3.Value,
                        ref sources[index],
                        ref positions[index],
                        ref planePositions[index],
                        ref rotations[index],
                        ref facings[index],
                        ref scales[index],
                        ref emitCaches[index],
                        hasStaticStableVisual,
                        hasRetainedPresentationRequest,
                        hasTransformOverride ? transformOverrides[index] : default);
                }
            }
        }

        private bool SyncFastAttachedChildren(
            Entity parent,
            in Vector3 parentPosition,
            in Quaternion parentRotation,
            in PresenterWorldFacing parentFacing,
            in Vector3 parentScale)
        {
            if (_definitions == null ||
                parent == Entity.Null ||
                !World.IsAlive(parent))
            {
                return false;
            }

            ref PresenterChildren children = ref World.TryGetRef<PresenterChildren>(parent, out bool hasChildren);
            if (!hasChildren)
            {
                return false;
            }

            bool requiresInheritedPropagation = false;
            for (int i = 0; i < children.Count; i++)
            {
                Entity child = children.Get(i);
                if (!World.IsAlive(child) ||
                    World.Has<PerfOwnerPayloadAttachedTransformSync>(child))
                {
                    continue;
                }

                if (!World.Has<PresenterState, PresenterParent, PerfHasAttachmentTick>(child))
                {
                    if (World.Has<PresenterState, PresenterParent>(child) &&
                        World.Get<PresenterParent>(child).Parent == parent)
                    {
                        requiresInheritedPropagation = true;
                    }

                    continue;
                }

                Components<PresenterState, PresenterParent> childCore = World.Get<PresenterState, PresenterParent>(child);
                if (childCore.t1.Parent != parent)
                {
                    continue;
                }

                ref PresenterState state = ref childCore.t0;
                if (!_definitions.TryGet(state.DefId, out PresenterDefinition definition) ||
                    !definition.SupportsFastParentAttachmentTick ||
                    (uint)definition.FastParentAttachmentBehaviorIndex >= (uint)definition.Behaviors.Length)
                {
                    continue;
                }

                ref readonly BehaviorSlot slot = ref definition.Behaviors[definition.FastParentAttachmentBehaviorIndex];
                if (!IsBehaviorActive(state.BehaviorActiveMask, slot.SlotIndex))
                {
                    continue;
                }

                if (!World.Has<PresenterTransformSource, PresenterWorldPosition, PresenterWorldPlanePosition, PresenterWorldRotation, PresenterWorldFacing, PresenterWorldScale, PresenterEmitCache>(child))
                {
                    continue;
                }

                Components<PresenterTransformSource, PresenterWorldPosition, PresenterWorldPlanePosition, PresenterWorldRotation, PresenterWorldFacing, PresenterWorldScale, PresenterEmitCache> childTransforms =
                    World.Get<PresenterTransformSource, PresenterWorldPosition, PresenterWorldPlanePosition, PresenterWorldRotation, PresenterWorldFacing, PresenterWorldScale, PresenterEmitCache>(child);
                PresenterInstanceTransformOverride instanceOverride = World.Has<PresenterInstanceTransformOverride>(child)
                    ? World.Get<PresenterInstanceTransformOverride>(child)
                    : default;
                ApplyFastParentAttachment(
                    child,
                    in slot.Attachment,
                    in parentPosition,
                    in parentRotation,
                    in parentFacing,
                    in parentScale,
                    ref childTransforms.t0,
                    ref childTransforms.t1,
                    ref childTransforms.t2,
                    ref childTransforms.t3,
                    ref childTransforms.t4,
                    ref childTransforms.t5,
                    ref childTransforms.t6,
                    World.Has<PerfStaticStableVisual>(child),
                    World.Has<PerfRetainedPresentationRequest>(child),
                    in instanceOverride);
            }

            return requiresInheritedPropagation;
        }

        // 无 Attachment 行为、未挂快速标记的 InheritParent 子级只能经完整传播跟随父级；
        // 缺这一步时它们的稳定可视层会冻结在创建时的变换上。
        private void PropagateInheritedChildTransforms(Entity parent)
        {
            if (_definitions == null ||
                parent == Entity.Null ||
                !World.IsAlive(parent) ||
                !World.Has<PresenterChildren>(parent))
            {
                return;
            }

            ref PresenterChildren children = ref World.Get<PresenterChildren>(parent);
            for (int i = 0; i < children.Count; i++)
            {
                Entity child = children.Get(i);
                if (!World.IsAlive(child) ||
                    World.Has<PerfOwnerPayloadAttachedTransformSync>(child) ||
                    World.Has<PerfHasAttachmentTick>(child) ||
                    !World.Has<PresenterState>(child) ||
                    !World.Has<PresenterTransformSource>(child) ||
                    !World.Has<PresenterParent>(child) ||
                    World.Get<PresenterParent>(child).Parent != parent)
                {
                    continue;
                }

                TransformSource source = World.Get<PresenterTransformSource>(child).Value;
                if (source != TransformSource.InheritParent && source != TransformSource.AttachedToParent)
                {
                    continue;
                }

                _runtime.PropagateParentDrivenTransforms(parent);
                return;
            }
        }

        private void ApplyFastParentAttachment(
            Entity child,
            in AttachmentConfig config,
            in Vector3 parentPosition,
            in Quaternion parentRotation,
            in PresenterWorldFacing parentFacing,
            in Vector3 parentScale,
            ref PresenterTransformSource source,
            ref PresenterWorldPosition position,
            ref PresenterWorldPlanePosition planePosition,
            ref PresenterWorldRotation rotation,
            ref PresenterWorldFacing facing,
            ref PresenterWorldScale scale,
            ref PresenterEmitCache emitCache,
            bool hasStaticStableVisual,
            bool hasRetainedPresentationRequest,
            in PresenterInstanceTransformOverride instanceOverride)
        {
            Quaternion normalizedParentRotation = VisualMath.NormalizeOrIdentity(parentRotation);
            Vector3 normalizedParentScale = VisualMath.NormalizeScale(parentScale);
            Vector3 scaledOffset = config.InheritScale
                ? normalizedParentScale * config.Offset
                : config.Offset;
            Vector3 nextPosition = parentPosition + Vector3.Transform(scaledOffset, normalizedParentRotation);
            Quaternion nextRotation = VisualMath.NormalizeOrIdentity(
                normalizedParentRotation * VisualMath.NormalizeOrIdentity(config.RotationOffset));
            Vector3 nextScale = config.InheritScale ? normalizedParentScale : Vector3.One;
            if (instanceOverride.HasOverride)
            {
                PresenterGroundingUtility.ComposeAttachmentSpaceOverride(
                    in instanceOverride,
                    ref nextPosition,
                    ref nextRotation,
                    ref nextScale);
            }

            Vector2 nextPlanePosition = WorldPlane2D.VisualMetersToLogicCm(in nextPosition);
            bool changed =
                source.Value != TransformSource.AttachedToParent ||
                position.Value != nextPosition ||
                planePosition.ValueCm != nextPlanePosition ||
                rotation.Value != nextRotation ||
                facing.AngleRad != parentFacing.AngleRad ||
                facing.HasValue != parentFacing.HasValue ||
                scale.Value != nextScale;
            if (!changed)
            {
                return;
            }

            bool positionOnly = scale.Value == nextScale;
            source.Value = TransformSource.AttachedToParent;
            position.Value = nextPosition;
            planePosition.ValueCm = nextPlanePosition;
            rotation.Value = nextRotation;
            facing = parentFacing;
            scale.Value = nextScale;
            _runtime.MarkCompiledTransformDrivenEmitDirty(
                child,
                ref emitCache,
                hasStaticStableVisual,
                hasRetainedPresentationRequest,
                positionOnly);
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void MarkEmitDirty(Entity presenter, bool positionOnly = false)
        {
            if (positionOnly)
            {
                _runtime.MarkTransformPositionDrivenEmitDirty(presenter);
                return;
            }

            _runtime.MarkTransformDrivenEmitDirty(presenter);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsBehaviorActive(uint mask, int slotIndex)
        {
            return slotIndex is >= 0 and < 32 && (mask & (1u << slotIndex)) != 0;
        }

    }
}
