using System;
using System.Collections.Generic;
using Arch.Core;
using Ludots.Core.Mathematics;
using Ludots.Core.Spatial;
using NUnit.Framework;
using static NUnit.Framework.Assert;
using Ludots.Platform.Abstractions;

namespace Ludots.Tests.GAS
{
    [TestFixture]
    public sealed class ChunkedSpatialQueryTests
    {
        [Test]
        public void QueryAabb_SortsStable_And_Dedups_ForChunkedBackend()
        {
            var world = World.Create();
            try
            {
                var spec = new WorldSizeSpec(new WorldAabbCm(0, 0, 100000, 100000), gridCellSizeCm: 100);
                var partition = new ChunkedGridSpatialPartitionWorld(chunkSizeCells: 64);
                var spatial = new SpatialQueryService(new ChunkedGridSpatialPartitionBackend(partition, spec));

                var e2 = world.Create();
                var e1 = world.Create();
                var e3 = world.Create();

                partition.Add(e2, cellX: 0, cellY: 0);
                partition.Add(e1, cellX: 0, cellY: 0);
                partition.Add(e3, cellX: 0, cellY: 0);
                partition.Add(e3, cellX: 0, cellY: 0);

                Span<Entity> buffer = stackalloc Entity[256];
                var r = spatial.QueryAabb(new WorldAabbCm(0, 0, 100, 100), buffer);

                That(r.Dropped, Is.EqualTo(0));
                That(r.Count, Is.EqualTo(3));
                That(buffer[0].Id, Is.LessThan(buffer[1].Id));
                That(buffer[1].Id, Is.LessThan(buffer[2].Id));
            }
            finally
            {
                world.Dispose();
            }
        }

        [Test]
        public void QueryAabb_CrossesChunkBoundary()
        {
            var world = World.Create();
            try
            {
                var spec = new WorldSizeSpec(new WorldAabbCm(-100000, -100000, 200000, 200000), gridCellSizeCm: 100);
                var partition = new ChunkedGridSpatialPartitionWorld(chunkSizeCells: 64);
                var spatial = new SpatialQueryService(new ChunkedGridSpatialPartitionBackend(partition, spec));

                var left = world.Create();
                var right = world.Create();

                partition.Add(left, cellX: 63, cellY: 0);
                partition.Add(right, cellX: 64, cellY: 0);

                Span<Entity> buffer = stackalloc Entity[8];
                var r = spatial.QueryAabb(new WorldAabbCm(6300, 0, 200, 100), buffer);

                That(r.Count, Is.EqualTo(2));
            }
            finally
            {
                world.Dispose();
            }
        }

        [Test]
        public void Query_WorldSizedRect_EnumeratesStoredChunksInRowMajorOrder()
        {
            var world = World.Create();
            try
            {
                var partition = new ChunkedGridSpatialPartitionWorld(chunkSizeCells: 64);

                // Scattered chunks across all four quadrants, one entity per occupied cell.
                // Row chunkY=0 mixes negative and non-negative chunkX: the sparse path's
                // sort must keep signed column order across the sign boundary.
                (int cellX, int cellY)[] cells =
                {
                    (-70, 66), (-5, 66), (0, -130), (100, -130), (-1, 0), (63, 0), (64, 0), (65, 1), (-200, 90),
                };
                var cellByEntity = new Dictionary<Entity, (int cellX, int cellY)>();
                foreach ((int cellX, int cellY) in cells)
                {
                    Entity entity = world.Create();
                    cellByEntity[entity] = (cellX, cellY);
                    partition.Add(entity, cellX, cellY);
                }

                // A world-sized rect covers billions of chunk addresses but stores nine
                // chunks; the query must enumerate stored chunks, in the dense path's order.
                var worldRect = new IntRect(-3_456_000, -3_456_000, 6_912_000, 6_912_000);
                Span<Entity> buffer = stackalloc Entity[cells.Length];
                int count = partition.Query(in worldRect, buffer, out int dropped);

                That(dropped, Is.EqualTo(0));
                That(count, Is.EqualTo(cellByEntity.Count));
                // Row-major chunk order (chunkY asc, chunkX asc), then cell order inside.
                (int cellX, int cellY)[] expectedOrder =
                {
                    (0, -130), (100, -130), (-1, 0), (63, 0), (64, 0), (65, 1), (-200, 90), (-70, 66), (-5, 66),
                };
                for (int i = 0; i < expectedOrder.Length; i++)
                {
                    That(cellByEntity[buffer[i]], Is.EqualTo(expectedOrder[i]),
                        $"result[{i}] must follow row-major chunk order");
                }
            }
            finally
            {
                world.Dispose();
            }
        }

        [TestCase(40)]
        [TestCase(400)]
        [TestCase(2000)]
        public void Query_SparseChunks_AfterChurn_MatchesCellByCellScanOrder(int entityCount)
        {
            var world = World.Create();
            try
            {
                var partition = new ChunkedGridSpatialPartitionWorld(chunkSizeCells: 64);
                var random = new Random(1337);
                var placed = new List<(Entity Entity, int CellX, int CellY)>();
                for (int i = 0; i < entityCount; i++)
                {
                    Entity entity = world.Create();
                    int cellX = random.Next(-64, 128);
                    int cellY = random.Next(-64, 64);
                    partition.Add(entity, cellX, cellY);
                    placed.Add((entity, cellX, cellY));
                }

                for (int i = 0; i < entityCount * 2; i++)
                {
                    int pick = random.Next(placed.Count);
                    (Entity entity, int oldX, int oldY) = placed[pick];
                    partition.Remove(entity, oldX, oldY);
                    int cellX = random.Next(-64, 128);
                    int cellY = random.Next(-64, 64);
                    partition.Add(entity, cellX, cellY);
                    placed[pick] = (entity, cellX, cellY);
                }

                IntRect[] rects =
                {
                    new IntRect(-64, -64, 191, 127),
                    new IntRect(-30, -20, 100, 70),
                    new IntRect(0, 0, 63, 63),
                    new IntRect(10, 10, 3, 3),
                };
                var buffer = new Entity[entityCount];
                var cell = new Entity[entityCount];
                foreach (IntRect rect in rects)
                {
                    int count = partition.Query(in rect, buffer, out int dropped);
                    That(dropped, Is.Zero);

                    var expected = new List<Entity>();
                    int maxX = rect.X + rect.Width;
                    int maxY = rect.Y + rect.Height;
                    for (int chunkY = MathUtil.FloorDiv(rect.Y, 64); chunkY <= MathUtil.FloorDiv(maxY, 64); chunkY++)
                    for (int chunkX = MathUtil.FloorDiv(rect.X, 64); chunkX <= MathUtil.FloorDiv(maxX, 64); chunkX++)
                    for (int y = Math.Max(rect.Y, chunkY * 64); y <= Math.Min(maxY, chunkY * 64 + 63); y++)
                    for (int x = Math.Max(rect.X, chunkX * 64); x <= Math.Min(maxX, chunkX * 64 + 63); x++)
                    {
                        var single = new IntRect(x, y, 0, 0);
                        int n = partition.Query(in single, cell, out _);
                        for (int i = 0; i < n; i++) expected.Add(cell[i]);
                    }

                    That(buffer[..count], Is.EqualTo(expected.ToArray()),
                        $"rect {rect.X},{rect.Y} {rect.Width}x{rect.Height} must list entities in the cell-by-cell order");
                }

                var whole = new IntRect(0, -64, 63, 63);
                partition.Query(in whole, buffer, out _);
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 100; i++)
                {
                    partition.Query(in whole, buffer, out _);
                }

                That(GC.GetAllocatedBytesForCurrentThread() - bytes, Is.Zero,
                    "the occupied-cell path must not allocate once warm");
            }
            finally
            {
                world.Dispose();
            }
        }

        [Test]
        public void Query_WorldSizedRect_TruncatesWithDroppedCount_AndIsWarmAllocationFree()
        {
            var world = World.Create();
            try
            {
                var partition = new ChunkedGridSpatialPartitionWorld(chunkSizeCells: 64);
                for (int i = 0; i < 6; i++)
                {
                    Entity entity = world.Create();
                    partition.Add(entity, cellX: i, cellY: 0);
                }

                var worldRect = new IntRect(-1_000_000, -1_000_000, 2_000_000, 2_000_000);
                Span<Entity> small = stackalloc Entity[4];
                int count = partition.Query(in worldRect, small, out int dropped);

                That(count, Is.EqualTo(4));
                That(dropped, Is.EqualTo(2));

                Entity[] full = new Entity[6];
                partition.Query(in worldRect, full, out _);
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 100; i++)
                {
                    partition.Query(in worldRect, full, out _);
                }
                That(GC.GetAllocatedBytesForCurrentThread() - bytes, Is.Zero,
                    "the sparse enumeration path must rent from the array pool, not allocate");
            }
            finally
            {
                world.Dispose();
            }
        }

        [Test]
        public void MultiCellRemovePrimaryAndMoveIntoOccupiedCell_PreservesExactCellUniqueness()
        {
            var world = World.Create();
            try
            {
                var partition = new ChunkedGridSpatialPartitionWorld(chunkSizeCells: 64);
                Entity alpha = world.Create();
                Entity beta = world.Create();

                partition.Add(alpha, cellX: 1, cellY: 1);
                partition.Add(alpha, cellX: 2, cellY: 1);
                partition.Remove(alpha, cellX: 1, cellY: 1);
                partition.Add(alpha, cellX: 2, cellY: 1);

                Span<Entity> hits = stackalloc Entity[8];
                var cellTwoRect = new IntRect(2, 1, 0, 0);
                int countAfterReadd = partition.Query(in cellTwoRect, hits, out int droppedAfterReadd);
                That(countAfterReadd, Is.EqualTo(1));
                That(droppedAfterReadd, Is.Zero);
                That(hits[0], Is.EqualTo(alpha));

                partition.Add(alpha, cellX: 3, cellY: 1);
                partition.Move(alpha, oldCellX: 2, oldCellY: 1, newCellX: 3, newCellY: 1);
                var cellThreeRect = new IntRect(3, 1, 0, 0);
                int countAfterMove = partition.Query(in cellThreeRect, hits, out int droppedAfterMove);
                That(countAfterMove, Is.EqualTo(1));
                That(droppedAfterMove, Is.Zero);
                That(hits[0], Is.EqualTo(alpha));

                partition.Add(beta, cellX: 4, cellY: 1);
                partition.Move(alpha, oldCellX: 3, oldCellY: 1, newCellX: 4, newCellY: 1);
                var cellFourRect = new IntRect(4, 1, 0, 0);
                Span<Entity> singleHit = stackalloc Entity[1];
                int singleCount = partition.Query(in cellFourRect, singleHit, out int singleDropped);
                That(singleCount, Is.EqualTo(1));
                That(singleDropped, Is.EqualTo(1));
                That(singleHit[0], Is.EqualTo(beta), "Moved entity must receive a newer sequence number than earlier occupant.");
            }
            finally
            {
                world.Dispose();
            }
        }
    }
}

