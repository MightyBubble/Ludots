using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Arch.Buffer;
using Arch.Core;
using Arch.System;
using Ludots.Core.Components;
using Ludots.Core.Mathematics;
using Ludots.Core.Presentation.Components;
using Ludots.Core.Spatial;
using Ludots.Platform.Abstractions;
using Schedulers;

namespace Ludots.Core.Systems
{
    public sealed class SpatialPartitionUpdateSystem : BaseSystem<World, float>, ISpatialPartitionMembership
    {
        private const int SpatialCellEdgeEpsilonCm = 1;

        private ISpatialPartitionWorld _partition;
        private WorldSizeSpec _spec;
        private readonly QueryDescription _trackedQuery = new QueryDescription()
            .WithAll<WorldPositionCm, SpatialCellRef>()
            .WithNone<PresentationStaticTransform, SpatialPartitionExcluded, PresentationDestroyPending, SuspendedTag>();
        private readonly QueryDescription _untrackedQuery = new QueryDescription()
            .WithAll<WorldPositionCm>()
            // Static presentation entities are indexed once (they never move, so the tracked
            // move queries keep excluding them); removing them here made static targets
            // invisible to every partition consumer (auto-target, projectile collision).
            .WithNone<SpatialCellRef, SpatialPartitionExcluded, PresentationDestroyPending, SuspendedTag>();
        private readonly QueryDescription _excludedTrackedQuery = new QueryDescription()
            .WithAll<SpatialPartitionExcluded, SpatialCellRef>();
        private readonly QueryDescription _destroyPendingTrackedQuery = new QueryDescription()
            .WithAll<PresentationDestroyPending, SpatialCellRef>();
        private readonly QueryDescription _suspendedTrackedQuery = new QueryDescription()
            .WithAll<SuspendedTag, SpatialCellRef>();
        private readonly QueryDescription _activeMembershipQuery = new QueryDescription()
            .WithAll<SpatialCellRef>();
        private readonly QueryDescription _rebuildEligibleQuery = new QueryDescription()
            .WithAll<WorldPositionCm>()
            .WithNone<PresentationStaticTransform, SpatialPartitionExcluded, PresentationDestroyPending, SuspendedTag>();

        private readonly CommandBuffer _commandBuffer = new();
        private Chunk[] _trackedChunks = Array.Empty<Chunk>();
        private MoveScanJob[] _moveScanJobs = Array.Empty<MoveScanJob>();
        private JobHandle[] _moveScanHandles = Array.Empty<JobHandle>();

        public SpatialPartitionUpdateSystem(World world, ISpatialPartitionWorld partition, WorldSizeSpec spec) : base(world)
        {
            _partition = partition ?? throw new ArgumentNullException(nameof(partition));
            _spec = spec;
        }

        /// <summary>
        /// Hot-swap the spatial partition and world spec when the spatial config changes (e.g. on map load).
        /// ECS remains the SSOT: validate eligible entities, clear old memberships, then rebuild into the new partition.
        /// Called by GameEngine.ApplyMapSpatialConfig to prevent stale references.
        /// </summary>
        internal void SetPartition(ISpatialPartitionWorld partition, WorldSizeSpec spec)
        {
            ArgumentNullException.ThrowIfNull(partition);

            ValidateMembershipStates();
            ValidateEligiblePositions(in spec);

            ISpatialPartitionWorld oldPartition = _partition;
            ClearActiveMemberships(oldPartition);
            oldPartition.Clear();

            _partition = partition;
            _spec = spec;
            if (!ReferenceEquals(oldPartition, partition))
            {
                partition.Clear();
            }

            RebuildEligibleMemberships();
        }

        public override void Update(in float dt)
        {
            RemoveSpatialRefs(in _excludedTrackedQuery);
            RemoveSpatialRefs(in _destroyPendingTrackedQuery);
            ResetSuspendedMemberships();
            AddMissingSpatialRefs();

            MoveTracked();
        }

        public SpatialMembershipValidationResult ValidateSynchronize(Entity entity)
        {
            SpatialMembershipValidationResult entityValidation = ValidateEntityAndState(entity);
            if (entityValidation != SpatialMembershipValidationResult.Success)
            {
                return entityValidation;
            }

            if (!World.TryGet(entity, out WorldPositionCm position) ||
                IsSynchronizationExcluded(entity))
            {
                return SpatialMembershipValidationResult.Success;
            }

            WorldCmInt2 worldCm = position.Value.ToWorldCmInt2();
            return _spec.Contains(worldCm)
                ? SpatialMembershipValidationResult.Success
                : SpatialMembershipValidationResult.PositionOutOfBounds;
        }

        public SpatialMembershipValidationResult ValidateSynchronize(
            Entity entity,
            in SpatialMembershipTarget target)
        {
            if (entity != Entity.Null)
            {
                SpatialMembershipValidationResult entityValidation = ValidateEntityAndState(entity);
                if (entityValidation != SpatialMembershipValidationResult.Success)
                {
                    return entityValidation;
                }
            }

            return target.Kind switch
            {
                SpatialMembershipTargetKind.NoMembership => SpatialMembershipValidationResult.Success,
                SpatialMembershipTargetKind.Position => _spec.Contains(target.PositionCm)
                    ? SpatialMembershipValidationResult.Success
                    : SpatialMembershipValidationResult.PositionOutOfBounds,
                _ => SpatialMembershipValidationResult.InvalidTarget,
            };
        }

        public SpatialMembershipValidationResult ValidateDeactivate(Entity entity) =>
            ValidateEntityAndState(entity);

        public SpatialMembershipValidationResult ValidateRemove(Entity entity) =>
            ValidateEntityAndState(entity);

        public void Synchronize(Entity entity)
        {
            RequireLiveEntity(entity);
            if (!World.TryGet(entity, out WorldPositionCm position) ||
                World.Has<PresentationStaticTransform>(entity) ||
                World.Has<SpatialPartitionExcluded>(entity) ||
                World.Has<PresentationDestroyPending>(entity) ||
                World.Has<SuspendedTag>(entity))
            {
                Remove(entity);
                return;
            }

            if (World.Has<SpatialCellRef>(entity))
            {
                ref SpatialCellRef cellRef = ref World.Get<SpatialCellRef>(entity);
                SynchronizeTracked(_partition, in _spec, entity, in position, ref cellRef, reactivateDeactivated: true);
                return;
            }

            SpatialCellRef created = CreateMembership(_partition, in _spec, entity, in position);
            World.Add(entity, in created);
        }

        public void Deactivate(Entity entity)
        {
            RequireLiveEntity(entity);
            if (!World.Has<SpatialCellRef>(entity))
            {
                SpatialCellRef deactivated = new SpatialCellRef
                {
                    CellX = 0,
                    CellY = 0,
                    State = SpatialMembershipState.Deactivated,
                };
                World.Add(entity, in deactivated);
                return;
            }

            ref SpatialCellRef cellRef = ref World.Get<SpatialCellRef>(entity);
            switch (cellRef.State)
            {
                case SpatialMembershipState.Active:
                    RemoveTracked(_partition, entity, in cellRef);
                    break;
                case SpatialMembershipState.Uninitialized:
                case SpatialMembershipState.Deactivated:
                    break;
                default:
                    ThrowInvalidMembershipState(entity, cellRef.State);
                    break;
            }

            cellRef.State = SpatialMembershipState.Deactivated;
            World.NotifyComponentChanged<SpatialCellRef>(entity);
        }

        public void Remove(Entity entity)
        {
            RequireLiveEntity(entity);
            if (!World.TryGet(entity, out SpatialCellRef cellRef))
            {
                return;
            }

            RemoveTracked(_partition, entity, in cellRef);
            World.Remove<SpatialCellRef>(entity);
        }

        private void ValidateMembershipStates()
        {
            foreach (ref var chunk in World.Query(in _activeMembershipQuery))
            {
                ref var entityFirst = ref chunk.Entity(0);
                var refs = chunk.GetSpan<SpatialCellRef>();

                foreach (var index in chunk)
                {
                    SpatialMembershipState state = refs[index].State;
                    if (state != SpatialMembershipState.Uninitialized &&
                        state != SpatialMembershipState.Active &&
                        state != SpatialMembershipState.Deactivated)
                    {
                        var entity = Unsafe.Add(ref entityFirst, index);
                        ThrowInvalidMembershipState(entity, state);
                    }
                }
            }
        }

        private SpatialMembershipValidationResult ValidateEntityAndState(Entity entity)
        {
            if (entity == Entity.Null || !World.IsAlive(entity))
            {
                return SpatialMembershipValidationResult.EntityUnavailable;
            }

            if (!World.TryGet(entity, out SpatialCellRef cellRef))
            {
                return SpatialMembershipValidationResult.Success;
            }

            return cellRef.State == SpatialMembershipState.Uninitialized ||
                cellRef.State == SpatialMembershipState.Active ||
                cellRef.State == SpatialMembershipState.Deactivated
                    ? SpatialMembershipValidationResult.Success
                    : SpatialMembershipValidationResult.InvalidState;
        }

        private bool IsSynchronizationExcluded(Entity entity) =>
            World.Has<PresentationStaticTransform>(entity) ||
            World.Has<SpatialPartitionExcluded>(entity) ||
            World.Has<PresentationDestroyPending>(entity) ||
            World.Has<SuspendedTag>(entity);

        private void ValidateEligiblePositions(in WorldSizeSpec spec)
        {
            foreach (ref var chunk in World.Query(in _rebuildEligibleQuery))
            {
                var positions = chunk.GetSpan<WorldPositionCm>();
                bool hasCellRefs = chunk.Has<SpatialCellRef>();
                var cellRefs = hasCellRefs ? chunk.GetSpan<SpatialCellRef>() : default;
                ref var entityFirst = ref chunk.Entity(0);

                foreach (var index in chunk)
                {
                    if (hasCellRefs && cellRefs[index].State == SpatialMembershipState.Deactivated)
                    {
                        continue;
                    }

                    var entity = Unsafe.Add(ref entityFirst, index);
                    WorldCmInt2 worldCm = positions[index].Value.ToWorldCmInt2();
                    if (!spec.Contains(worldCm))
                    {
                        ThrowWorldPositionOutOfBounds(entity, worldCm, spec);
                    }
                }
            }
        }

        private void ClearActiveMemberships(ISpatialPartitionWorld partition)
        {
            foreach (ref var chunk in World.Query(in _activeMembershipQuery))
            {
                ref var entityFirst = ref chunk.Entity(0);
                var refs = chunk.GetSpan<SpatialCellRef>();

                foreach (var index in chunk)
                {
                    ref SpatialCellRef cellRef = ref refs[index];
                    if (cellRef.State != SpatialMembershipState.Active)
                    {
                        continue;
                    }

                    var entity = Unsafe.Add(ref entityFirst, index);
                    RemoveTracked(partition, entity, in cellRef);
                    cellRef.State = SpatialMembershipState.Uninitialized;
                }
            }
        }

        private void RebuildEligibleMemberships()
        {
            foreach (ref var chunk in World.Query(in _rebuildEligibleQuery))
            {
                ref var entityFirst = ref chunk.Entity(0);
                var positions = chunk.GetSpan<WorldPositionCm>();
                bool hasCellRefs = chunk.Has<SpatialCellRef>();
                var cellRefs = hasCellRefs ? chunk.GetSpan<SpatialCellRef>() : default;

                foreach (var index in chunk)
                {
                    var entity = Unsafe.Add(ref entityFirst, index);
                    if (hasCellRefs)
                    {
                        ref SpatialCellRef cellRef = ref cellRefs[index];
                        if (cellRef.State == SpatialMembershipState.Deactivated)
                        {
                            continue;
                        }

                        ActivateMembership(_partition, in _spec, entity, in positions[index], ref cellRef);
                        continue;
                    }

                    SpatialCellRef created = CreateMembership(
                        _partition,
                        in _spec,
                        entity,
                        in positions[index]);
                    _commandBuffer.Add(entity, created);
                }
            }

            if (_commandBuffer.Size > 0)
            {
                _commandBuffer.Playback(World);
            }
        }

        private void RemoveSpatialRefs(in QueryDescription queryDescription)
        {
            foreach (ref var chunk in World.Query(in queryDescription))
            {
                ref var entityFirst = ref chunk.Entity(0);
                var refs = chunk.GetSpan<SpatialCellRef>();

                foreach (var index in chunk)
                {
                    var entity = Unsafe.Add(ref entityFirst, index);
                    ref SpatialCellRef cellRef = ref refs[index];
                    RemoveTracked(_partition, entity, in cellRef);

                    _commandBuffer.Remove<SpatialCellRef>(in entity);
                }
            }

            if (_commandBuffer.Size > 0)
            {
                _commandBuffer.Playback(World);
            }
        }

        private void ResetSuspendedMemberships()
        {
            foreach (ref var chunk in World.Query(in _suspendedTrackedQuery))
            {
                ref var entityFirst = ref chunk.Entity(0);
                var refs = chunk.GetSpan<SpatialCellRef>();

                foreach (var index in chunk)
                {
                    ref SpatialCellRef cellRef = ref refs[index];
                    switch (cellRef.State)
                    {
                        case SpatialMembershipState.Active:
                        {
                            var entity = Unsafe.Add(ref entityFirst, index);
                            RemoveTracked(_partition, entity, in cellRef);
                            cellRef.State = SpatialMembershipState.Uninitialized;
                            break;
                        }
                        case SpatialMembershipState.Uninitialized:
                        case SpatialMembershipState.Deactivated:
                            break;
                        default:
                        {
                            var entity = Unsafe.Add(ref entityFirst, index);
                            ThrowInvalidMembershipState(entity, cellRef.State);
                            break;
                        }
                    }
                }
            }
        }

        private void AddMissingSpatialRefs()
        {
            foreach (ref var chunk in World.Query(in _untrackedQuery))
            {
                ref var entityFirst = ref chunk.Entity(0);
                var positions = chunk.GetSpan<WorldPositionCm>();

                foreach (var index in chunk)
                {
                    var entity = Unsafe.Add(ref entityFirst, index);
                    SpatialCellRef created = CreateMembership(
                        _partition,
                        in _spec,
                        entity,
                        in positions[index]);
                    _commandBuffer.Add(entity, created);
                }
            }

            if (_commandBuffer.Size > 0)
            {
                _commandBuffer.Playback(World);
            }
        }

        // Membership follows the stored cell, never PreviousWorldPositionCm: position
        // writers run after this system, so a previous/current snapshot taken here
        // reads as unmoved for every entity. SynchronizeTracked returns early while
        // the position stays inside the stored cell.
        private void MoveTracked()
        {
            int chunkCount = 0;
            foreach (ref var chunk in World.Query(in _trackedQuery))
            {
                if (chunkCount >= _trackedChunks.Length)
                {
                    Array.Resize(ref _trackedChunks, Math.Max(64, _trackedChunks.Length * 2));
                }
                _trackedChunks[chunkCount++] = chunk;
            }

            if (chunkCount >= 8 && World.SharedJobScheduler is { IsMainThread: true } scheduler)
            {
                MoveTrackedParallel(scheduler, chunkCount);
                return;
            }

            for (int ci = 0; ci < chunkCount; ci++)
            {
                ref Chunk chunk = ref _trackedChunks[ci];
                ref var entityFirst = ref chunk.Entity(0);
                var positions = chunk.GetSpan<WorldPositionCm>();
                var cellRefs = chunk.GetSpan<SpatialCellRef>();

                foreach (var index in chunk)
                {
                    ref SpatialCellRef cellRef = ref cellRefs[index];
                    var entity = Unsafe.Add(ref entityFirst, index);
                    switch (cellRef.State)
                    {
                        case SpatialMembershipState.Uninitialized:
                        case SpatialMembershipState.Active:
                            SynchronizeTracked(_partition, in _spec, entity, in positions[index], ref cellRef, reactivateDeactivated: false);
                            break;
                        case SpatialMembershipState.Deactivated:
                            break;
                        default:
                            ThrowInvalidMembershipState(entity, cellRef.State);
                            break;
                    }
                }
            }
        }

        private void MoveTrackedParallel(JobScheduler scheduler, int chunkCount)
        {
            int workers = Math.Min(Math.Clamp(Environment.ProcessorCount / 2, 2, 8), chunkCount);
            if (_moveScanJobs.Length < workers)
            {
                var jobs = new MoveScanJob[workers];
                for (int i = 0; i < _moveScanJobs.Length; i++) jobs[i] = _moveScanJobs[i];
                for (int i = _moveScanJobs.Length; i < workers; i++) jobs[i] = new MoveScanJob();
                _moveScanJobs = jobs;
                _moveScanHandles = new JobHandle[workers];
            }

            int baseLen = chunkCount / workers;
            int rem = chunkCount % workers;
            int start = 0;
            WorldSizeSpec spec = _spec;
            for (int w = 0; w < workers; w++)
            {
                int len = baseLen + (w < rem ? 1 : 0);
                var job = _moveScanJobs[w];
                job.Chunks = _trackedChunks;
                job.StartChunk = start;
                job.EndChunk = start + len;
                job.Spec = spec;
                job.MoveCount = 0;
                job.DirtyCount = 0;
                _moveScanHandles[w] = scheduler.Schedule(job);
                start += len;
            }

            scheduler.Flush();
            for (int w = 0; w < workers; w++)
            {
                _moveScanHandles[w].Complete();
            }

            for (int w = 0; w < workers; w++)
            {
                var job = _moveScanJobs[w];
                int moveCount = job.MoveCount;
                int fallbackCount = job.DirtyCount;
                int moveIndex = 0;
                int dirtyIndex = 0;
                while (moveIndex < moveCount || dirtyIndex < fallbackCount)
                {
                    bool takeMove = dirtyIndex >= fallbackCount;
                    if (!takeMove && moveIndex < moveCount)
                    {
                        ref readonly FastMoveEntry nextMove = ref job.Moves[moveIndex];
                        (int nextDirtyChunk, int nextDirtyRow) = job.DirtyEntries[dirtyIndex];
                        takeMove = nextMove.ChunkIndex < nextDirtyChunk ||
                                   (nextMove.ChunkIndex == nextDirtyChunk && nextMove.Row < nextDirtyRow);
                    }

                    if (takeMove)
                    {
                        ref readonly FastMoveEntry move = ref job.Moves[moveIndex++];
                        _partition.Move(move.Entity, move.OldCellX, move.OldCellY, move.NewCellX, move.NewCellY);
                        ref SpatialCellRef movedRef = ref _trackedChunks[move.ChunkIndex].GetSpan<SpatialCellRef>()[move.Row];
                        movedRef.CellX = move.NewCellX;
                        movedRef.CellY = move.NewCellY;
                        continue;
                    }

                    (int ci, int row) = job.DirtyEntries[dirtyIndex++];
                    ref Chunk chunk = ref _trackedChunks[ci];
                    ref var entityFirst = ref chunk.Entity(0);
                    var positions = chunk.GetSpan<WorldPositionCm>();
                    var cellRefs = chunk.GetSpan<SpatialCellRef>();
                    ref SpatialCellRef cellRef = ref cellRefs[row];
                    Entity entity = Unsafe.Add(ref entityFirst, row);
                    switch (cellRef.State)
                    {
                        case SpatialMembershipState.Uninitialized:
                        case SpatialMembershipState.Active:
                            SynchronizeTracked(_partition, in _spec, entity, in positions[row], ref cellRef, reactivateDeactivated: false);
                            break;
                        case SpatialMembershipState.Deactivated:
                            break;
                        default:
                            ThrowInvalidMembershipState(entity, cellRef.State);
                            break;
                    }
                }
            }
        }

        private struct FastMoveEntry
        {
            public int ChunkIndex;
            public int Row;
            public Entity Entity;
            public int OldCellX;
            public int OldCellY;
            public int NewCellX;
            public int NewCellY;
        }

        private sealed class MoveScanJob : IJob
        {
            public Chunk[] Chunks = Array.Empty<Chunk>();
            public int StartChunk;
            public int EndChunk;
            public WorldSizeSpec Spec;
            public FastMoveEntry[] Moves = new FastMoveEntry[256];
            public int MoveCount;
            public (int ChunkIndex, int Row)[] DirtyEntries = new (int, int)[128];
            public int DirtyCount;

            public void Execute()
            {
                int cellSize = Spec.GridCellSizeCm;
                WorldAabbCm bounds = Spec.Bounds;
                int dirty = 0;
                int moves = 0;
                for (int ci = StartChunk; ci < EndChunk; ci++)
                {
                    ref Chunk chunk = ref Chunks[ci];
                    int count = chunk.Count;
                    ref Entity entityFirst = ref chunk.Entity(0);
                    Span<WorldPositionCm> positions = chunk.GetSpan<WorldPositionCm>();
                    Span<SpatialCellRef> cellRefs = chunk.GetSpan<SpatialCellRef>();
                    for (int row = 0; row < count; row++)
                    {
                        ref readonly SpatialCellRef cellRef = ref cellRefs[row];
                        SpatialMembershipState state = cellRef.State;
                        if (state == SpatialMembershipState.Deactivated)
                        {
                            continue;
                        }

                        if (state != SpatialMembershipState.Active)
                        {
                            AddDirty(ci, row, ref dirty);
                            continue;
                        }

                        WorldCmInt2 worldCm = positions[row].Value.ToWorldCmInt2();
                        if (worldCm.X < bounds.Left || worldCm.X >= bounds.Right ||
                            worldCm.Y < bounds.Top || worldCm.Y >= bounds.Bottom)
                        {
                            AddDirty(ci, row, ref dirty);
                            continue;
                        }

                        (int cellX, int cellY) = WorldToCell(worldCm, cellSize);
                        if (cellX != cellRef.CellX || cellY != cellRef.CellY)
                        {
                            Entity entity = Unsafe.Add(ref entityFirst, row);
                            if (moves >= Moves.Length)
                            {
                                Array.Resize(ref Moves, Moves.Length * 2);
                            }
                            Moves[moves++] = new FastMoveEntry
                            {
                                ChunkIndex = ci,
                                Row = row,
                                Entity = entity,
                                OldCellX = cellRef.CellX,
                                OldCellY = cellRef.CellY,
                                NewCellX = cellX,
                                NewCellY = cellY,
                            };
                        }
                    }
                }
                MoveCount = moves;
                DirtyCount = dirty;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private void AddDirty(int ci, int row, ref int dirty)
            {
                if (dirty >= DirtyEntries.Length)
                {
                    Array.Resize(ref DirtyEntries, DirtyEntries.Length * 2);
                }
                DirtyEntries[dirty++] = (ci, row);
            }
        }

        private static SpatialCellRef CreateMembership(
            ISpatialPartitionWorld partition,
            in WorldSizeSpec spec,
            Entity entity,
            in WorldPositionCm position)
        {
            WorldCmInt2 worldCm = position.Value.ToWorldCmInt2();
            if (!spec.Contains(worldCm)) ThrowWorldPositionOutOfBounds(entity, worldCm, spec);
            (int cellX, int cellY) = WorldToCell(worldCm, spec.GridCellSizeCm);
            partition.Add(entity, cellX, cellY);
            return new SpatialCellRef
            {
                CellX = cellX,
                CellY = cellY,
                State = SpatialMembershipState.Active,
            };
        }

        private static void ActivateMembership(
            ISpatialPartitionWorld partition,
            in WorldSizeSpec spec,
            Entity entity,
            in WorldPositionCm position,
            ref SpatialCellRef cellRef)
        {
            WorldCmInt2 worldCm = position.Value.ToWorldCmInt2();
            if (!spec.Contains(worldCm)) ThrowWorldPositionOutOfBounds(entity, worldCm, spec);
            (int cellX, int cellY) = WorldToCell(worldCm, spec.GridCellSizeCm);
            partition.Add(entity, cellX, cellY);
            cellRef.CellX = cellX;
            cellRef.CellY = cellY;
            cellRef.State = SpatialMembershipState.Active;
        }

        private static void SynchronizeTracked(
            ISpatialPartitionWorld partition,
            in WorldSizeSpec spec,
            Entity entity,
            in WorldPositionCm position,
            ref SpatialCellRef cellRef,
            bool reactivateDeactivated)
        {
            if (cellRef.State == SpatialMembershipState.Deactivated)
            {
                if (!reactivateDeactivated)
                {
                    return;
                }

                ActivateMembership(partition, in spec, entity, in position, ref cellRef);
                return;
            }

            if (cellRef.State != SpatialMembershipState.Uninitialized &&
                cellRef.State != SpatialMembershipState.Active)
            {
                ThrowInvalidMembershipState(entity, cellRef.State);
            }

            WorldCmInt2 worldCm = position.Value.ToWorldCmInt2();
            if (!spec.Contains(worldCm)) ThrowWorldPositionOutOfBounds(entity, worldCm, spec);

            if (cellRef.State == SpatialMembershipState.Uninitialized)
            {
                (int initialCellX, int initialCellY) = WorldToCell(worldCm, spec.GridCellSizeCm);
                partition.Add(entity, initialCellX, initialCellY);
                cellRef.CellX = initialCellX;
                cellRef.CellY = initialCellY;
                cellRef.State = SpatialMembershipState.Active;
                return;
            }

            if (IsInsideCell(worldCm, cellRef.CellX, cellRef.CellY, spec.GridCellSizeCm))
            {
                return;
            }

            (int nextCellX, int nextCellY) = WorldToCell(worldCm, spec.GridCellSizeCm);
            if (cellRef.CellX == nextCellX && cellRef.CellY == nextCellY) return;

            partition.Move(entity, cellRef.CellX, cellRef.CellY, nextCellX, nextCellY);
            cellRef.CellX = nextCellX;
            cellRef.CellY = nextCellY;
        }

        private static void RemoveTracked(
            ISpatialPartitionWorld partition,
            Entity entity,
            in SpatialCellRef cellRef)
        {
            switch (cellRef.State)
            {
                case SpatialMembershipState.Active:
                    partition.Remove(entity, cellRef.CellX, cellRef.CellY);
                    return;
                case SpatialMembershipState.Uninitialized:
                case SpatialMembershipState.Deactivated:
                    return;
                default:
                    ThrowInvalidMembershipState(entity, cellRef.State);
                    return;
            }
        }

        private static (int x, int y) WorldToCell(in WorldCmInt2 world, int cellSizeCm)
        {
            return (MathUtil.FloorDiv(world.X, cellSizeCm), MathUtil.FloorDiv(world.Y, cellSizeCm));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsInsideCell(in WorldCmInt2 world, int cellX, int cellY, int cellSizeCm)
        {
            long minX = (long)cellX * cellSizeCm;
            long minY = (long)cellY * cellSizeCm;
            long maxX = minX + cellSizeCm;
            long maxY = minY + cellSizeCm;
            return world.X >= minX + SpatialCellEdgeEpsilonCm &&
                   world.X < maxX - SpatialCellEdgeEpsilonCm &&
                   world.Y >= minY + SpatialCellEdgeEpsilonCm &&
                   world.Y < maxY - SpatialCellEdgeEpsilonCm;
        }

        private static void ThrowWorldPositionOutOfBounds(Entity entity, in WorldCmInt2 worldCm, in WorldSizeSpec spec)
        {
            throw new InvalidOperationException(
                $"SPATIAL.ERR.WorldPositionOutOfBounds entity={entity.Id}:{entity.WorldId} pos=({worldCm.X},{worldCm.Y}) bounds={spec.Bounds} cell={spec.GridCellSizeCm}");
        }

        private static void ThrowInvalidMembershipState(Entity entity, SpatialMembershipState state)
        {
            throw new InvalidOperationException(
                $"SPATIAL.ERR.InvalidMembershipState entity={entity.Id}:{entity.WorldId} state={(byte)state}");
        }

        private void RequireLiveEntity(Entity entity)
        {
            if (entity == Entity.Null || !World.IsAlive(entity))
            {
                throw new InvalidOperationException(
                    $"SPATIAL.ERR.MembershipRequiresLiveEntity entity={entity.Id}:{entity.WorldId}");
            }
        }
    }
}
