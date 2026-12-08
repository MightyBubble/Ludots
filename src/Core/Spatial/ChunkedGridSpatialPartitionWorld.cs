using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using Arch.Core;
using Ludots.Core.Mathematics;

namespace Ludots.Core.Spatial
{
    public sealed class ChunkedGridSpatialPartitionWorld : ISpatialPartitionWorld
    {
        private const int EmptyIndex = -1;
        private const int StackSortLimit = 256;
        private const int InitialNodeCapacity = 256;
        private const int InitialChunkPoolCapacity = 16;
        private const int InitialChunkItemCapacity = 16;

        private readonly int _chunkShift;
        private readonly int _chunkSize;
        private readonly int _chunkMask;
        private readonly Dictionary<long, Chunk> _chunks;
        private Chunk?[] _chunkTable;
        private int _chunkTableCount;
        private int[] _freeChunkSlots = new int[InitialChunkPoolCapacity];
        private int _freeChunkSlotCount;
        private Chunk?[] _pooledChunks = new Chunk[InitialChunkPoolCapacity];
        private int _pooledChunkCount;

        private NodeEntry[] _nodes = new NodeEntry[InitialNodeCapacity];
        private int _nodeCount;
        private int _freeNodeHead = EmptyIndex;
        private int[] _entityToNode = Array.Empty<int>();
        private Dictionary<Entity, List<int>>? _extraNodes;
        private uint _nextSeq;

        public ChunkedGridSpatialPartitionWorld(int chunkSizeCells = 64, int initialChunkCapacity = 1024)
        {
            if (chunkSizeCells <= 0) throw new ArgumentOutOfRangeException(nameof(chunkSizeCells));
            if ((chunkSizeCells & (chunkSizeCells - 1)) != 0) throw new ArgumentException("chunkSizeCells must be a power of two.", nameof(chunkSizeCells));
            if (initialChunkCapacity < 0) throw new ArgumentOutOfRangeException(nameof(initialChunkCapacity));

            _chunkSize = chunkSizeCells;
            _chunkMask = chunkSizeCells - 1;
            _chunkShift = BitOperations.TrailingZeroCount((uint)chunkSizeCells);
            _chunks = new Dictionary<long, Chunk>(initialChunkCapacity);
            _chunkTable = new Chunk?[Math.Max(InitialChunkPoolCapacity, initialChunkCapacity)];
        }

        public void Clear()
        {
            foreach (var chunk in _chunks.Values)
            {
                chunk.Count = 0;
                ReleaseChunkToPool(chunk);
            }

            _chunks.Clear();
            for (int i = 0; i < _nodeCount; i++)
            {
                if (_nodes[i].ChunkSlot >= 0)
                {
                    int eid = _nodes[i].Entity.Id;
                    if ((uint)eid < (uint)_entityToNode.Length && _entityToNode[eid] == i)
                    {
                        _entityToNode[eid] = EmptyIndex;
                    }

                    _nodes[i].ChunkSlot = EmptyIndex;
                }
            }

            _nodeCount = 0;
            _freeNodeHead = EmptyIndex;
            _extraNodes?.Clear();
        }

        public void Add(Entity entity, int cellX, int cellY)
        {
            long key = GetChunkKey(cellX >> _chunkShift, cellY >> _chunkShift);
            if (!_chunks.TryGetValue(key, out var chunk))
            {
                chunk = AcquireChunk(key);
                _chunks[key] = chunk;
            }

            int localIdx = ((cellY & _chunkMask) << _chunkShift) | (cellX & _chunkMask);
            int eid = entity.Id;
            if (eid >= 0)
            {
                EnsureEntityIndexCapacity(eid);
                int existing = _entityToNode[eid];
                if (existing >= 0)
                {
                    ref NodeEntry existingNode = ref _nodes[existing];
                    if (existingNode.Entity == entity &&
                        existingNode.ChunkSlot == chunk.TableSlot &&
                        chunk.Items[existingNode.ItemSlot].LocalIdx == localIdx)
                    {
                        return;
                    }

                    if (chunk.Contains(entity, localIdx))
                    {
                        return;
                    }
                }
                else if (_extraNodes != null && _extraNodes.Count > 0 && chunk.Contains(entity, localIdx))
                {
                    return;
                }
            }
            else if (chunk.Contains(entity, localIdx))
            {
                return;
            }

            int nodeId = AllocateNode();
            int itemSlot = chunk.Append(entity, nodeId, localIdx, unchecked(++_nextSeq));
            ref NodeEntry node = ref _nodes[nodeId];
            node.Entity = entity;
            node.ChunkSlot = chunk.TableSlot;
            node.ItemSlot = itemSlot;
            if (eid >= 0 && _entityToNode[eid] < 0)
            {
                _entityToNode[eid] = nodeId;
            }
            else
            {
                _extraNodes ??= new Dictionary<Entity, List<int>>();
                if (!_extraNodes.TryGetValue(entity, out List<int>? extras))
                {
                    extras = new List<int>(2);
                    _extraNodes[entity] = extras;
                }
                extras.Add(nodeId);
            }
        }

        public void Remove(Entity entity, int cellX, int cellY)
        {
            long key = GetChunkKey(cellX >> _chunkShift, cellY >> _chunkShift);
            if (!_chunks.TryGetValue(key, out var chunk)) return;
            int localIdx = ((cellY & _chunkMask) << _chunkShift) | (cellX & _chunkMask);
            int nodeId = FindNodeInChunk(entity, chunk, localIdx);
            if (nodeId < 0) return;

            bool emptied = chunk.SwapRemove(_nodes[nodeId].ItemSlot, _nodes);
            FreeNode(nodeId, entity);
            if (emptied)
            {
                _chunks.Remove(key);
                ReleaseChunkToPool(chunk);
            }
        }

        public void Move(Entity entity, int oldCellX, int oldCellY, int newCellX, int newCellY)
        {
            if (oldCellX == newCellX && oldCellY == newCellY)
            {
                return;
            }

            int eid = entity.Id;
            if ((uint)eid < (uint)_entityToNode.Length)
            {
                int nodeId = _entityToNode[eid];
                if (nodeId >= 0)
                {
                    ref NodeEntry node = ref _nodes[nodeId];
                    int chunkSlot = node.ChunkSlot;
                    if (chunkSlot >= 0 && node.Entity == entity)
                    {
                        int oldChunkX = oldCellX >> _chunkShift;
                        int oldChunkY = oldCellY >> _chunkShift;
                        long oldKey = GetChunkKey(oldChunkX, oldChunkY);
                        Chunk oldChunk = _chunkTable[chunkSlot]!;
                        int oldLocalIdx = ((oldCellY & _chunkMask) << _chunkShift) | (oldCellX & _chunkMask);
                        int itemSlot = node.ItemSlot;
                        if (oldChunk.Key == oldKey &&
                            (uint)itemSlot < (uint)oldChunk.Count &&
                            oldChunk.Items[itemSlot].LocalIdx == oldLocalIdx)
                        {
                            int newChunkX = newCellX >> _chunkShift;
                            int newChunkY = newCellY >> _chunkShift;
                            int newLocalIdx = ((newCellY & _chunkMask) << _chunkShift) | (newCellX & _chunkMask);
                            bool hasMultiCellEntries = _extraNodes != null && _extraNodes.Count > 0;
                            if (oldChunkX == newChunkX && oldChunkY == newChunkY)
                            {
                                if (hasMultiCellEntries && oldChunk.Contains(entity, newLocalIdx))
                                {
                                    Remove(entity, oldCellX, oldCellY);
                                    return;
                                }

                                ref ChunkItem item = ref oldChunk.Items[itemSlot];
                                item.LocalIdx = newLocalIdx;
                                item.Seq = unchecked(++_nextSeq);
                                return;
                            }

                            long newKey = GetChunkKey(newChunkX, newChunkY);
                            if (hasMultiCellEntries &&
                                _chunks.TryGetValue(newKey, out Chunk? existingDest) &&
                                existingDest.Contains(entity, newLocalIdx))
                            {
                                Remove(entity, oldCellX, oldCellY);
                                return;
                            }

                            bool oldEmptied = oldChunk.SwapRemove(itemSlot, _nodes);
                            if (oldEmptied)
                            {
                                _chunks.Remove(oldKey);
                                ReleaseChunkToPool(oldChunk);
                            }

                            if (!_chunks.TryGetValue(newKey, out Chunk? newChunk))
                            {
                                newChunk = AcquireChunk(newKey);
                                _chunks[newKey] = newChunk;
                            }

                            node.ChunkSlot = newChunk.TableSlot;
                            node.ItemSlot = newChunk.Append(entity, nodeId, newLocalIdx, unchecked(++_nextSeq));
                            return;
                        }
                    }
                }
            }

            Remove(entity, oldCellX, oldCellY);
            Add(entity, newCellX, newCellY);
        }

        public int Query(in IntRect cellRect, Span<Entity> buffer, out int dropped)
        {
            int count = 0;
            dropped = 0;

            int minCellX = cellRect.X;
            int minCellY = cellRect.Y;
            int maxCellX = cellRect.X + cellRect.Width;
            int maxCellY = cellRect.Y + cellRect.Height;

            int minChunkX = MathUtil.FloorDiv(minCellX, _chunkSize);
            int minChunkY = MathUtil.FloorDiv(minCellY, _chunkSize);
            int maxChunkX = MathUtil.FloorDiv(maxCellX, _chunkSize);
            int maxChunkY = MathUtil.FloorDiv(maxCellY, _chunkSize);

            long coveredChunks = (long)(maxChunkX - minChunkX + 1) * (maxChunkY - minChunkY + 1);
            if (coveredChunks > _chunks.Count)
            {
                long[] rented = ArrayPool<long>.Shared.Rent(_chunks.Count);
                try
                {
                    int stored = 0;
                    foreach (long key in _chunks.Keys)
                    {
                        int cx = (int)(key >> 32);
                        int cy = (int)(key & 0xFFFFFFFFL);
                        if (cx < minChunkX || cx > maxChunkX || cy < minChunkY || cy > maxChunkY) continue;
                        rented[stored++] = ((long)cy << 32) | (uint)(cx ^ int.MinValue);
                    }
                    Array.Sort(rented, 0, stored);
                    for (int i = 0; i < stored; i++)
                    {
                        int cx = (int)((rented[i] & 0xFFFFFFFFL) ^ 0x80000000L);
                        int cy = (int)(rented[i] >> 32);
                        QueryChunk(_chunks[GetChunkKey(cx, cy)], cx, cy, minCellX, minCellY, maxCellX, maxCellY, buffer, ref count, ref dropped);
                    }
                }
                finally
                {
                    ArrayPool<long>.Shared.Return(rented);
                }
                return count;
            }

            for (int cy = minChunkY; cy <= maxChunkY; cy++)
            {
                for (int cx = minChunkX; cx <= maxChunkX; cx++)
                {
                    if (!_chunks.TryGetValue(GetChunkKey(cx, cy), out var chunk)) continue;
                    QueryChunk(chunk, cx, cy, minCellX, minCellY, maxCellX, maxCellY, buffer, ref count, ref dropped);
                }
            }

            return count;
        }

        private void QueryChunk(Chunk chunk, int cx, int cy,
            int minCellX, int minCellY, int maxCellX, int maxCellY,
            Span<Entity> buffer, ref int count, ref int dropped)
        {
            int itemCount = chunk.Count;
            if (itemCount <= 0)
            {
                return;
            }

            int chunkMinCellX = cx * _chunkSize;
            int chunkMinCellY = cy * _chunkSize;

            int startX = Math.Max(minCellX - chunkMinCellX, 0);
            int startY = Math.Max(minCellY - chunkMinCellY, 0);
            int endX = Math.Min(maxCellX - chunkMinCellX, _chunkSize - 1);
            int endY = Math.Min(maxCellY - chunkMinCellY, _chunkSize - 1);

            ulong[]? rentedKeys = null;
            Entity[]? rentedEntities = null;
            Span<ulong> keys = itemCount <= StackSortLimit
                ? stackalloc ulong[StackSortLimit]
                : (rentedKeys = ArrayPool<ulong>.Shared.Rent(itemCount));
            Span<Entity> entities = itemCount <= StackSortLimit
                ? stackalloc Entity[StackSortLimit]
                : (rentedEntities = ArrayPool<Entity>.Shared.Rent(itemCount));
            try
            {
                int hitCount = 0;
                ChunkItem[] items = chunk.Items;
                int mask = _chunkMask;
                int shift = _chunkShift;
                for (int i = 0; i < itemCount; i++)
                {
                    ref readonly ChunkItem item = ref items[i];
                    int localIdx = item.LocalIdx;
                    int x = localIdx & mask;
                    int y = localIdx >> shift;
                    if (x < startX || x > endX || y < startY || y > endY)
                    {
                        continue;
                    }

                    keys[hitCount] = ((ulong)(uint)localIdx << 32) | item.Seq;
                    entities[hitCount] = item.Entity;
                    hitCount++;
                }

                if (hitCount == 0)
                {
                    return;
                }

                if (hitCount > 1)
                {
                    keys.Slice(0, hitCount).Sort(entities.Slice(0, hitCount));
                }

                int room = buffer.Length - count;
                int take = hitCount <= room ? hitCount : room;
                if (take > 0)
                {
                    entities.Slice(0, take).CopyTo(buffer.Slice(count, take));
                    count += take;
                }

                if (hitCount > take)
                {
                    dropped += hitCount - take;
                }
            }
            finally
            {
                if (rentedKeys != null) ArrayPool<ulong>.Shared.Return(rentedKeys);
                if (rentedEntities != null) ArrayPool<Entity>.Shared.Return(rentedEntities);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static long GetChunkKey(int chunkX, int chunkY) => ((long)chunkX << 32) | (uint)chunkY;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int FindNodeInChunk(Entity entity, Chunk chunk, int localIdx)
        {
            int eid = entity.Id;
            if ((uint)eid < (uint)_entityToNode.Length)
            {
                int candidate = _entityToNode[eid];
                if (candidate >= 0)
                {
                    ref readonly NodeEntry node = ref _nodes[candidate];
                    if (node.Entity == entity &&
                        node.ChunkSlot == chunk.TableSlot &&
                        (uint)node.ItemSlot < (uint)chunk.Count &&
                        chunk.Items[node.ItemSlot].LocalIdx == localIdx)
                    {
                        return candidate;
                    }
                }
            }

            ChunkItem[] items = chunk.Items;
            int count = chunk.Count;
            for (int i = 0; i < count; i++)
            {
                if (items[i].LocalIdx == localIdx && items[i].Entity == entity)
                {
                    return items[i].NodeId;
                }
            }

            return EmptyIndex;
        }

        private void EnsureEntityIndexCapacity(int entityId)
        {
            if (entityId < _entityToNode.Length)
            {
                return;
            }

            int oldLen = _entityToNode.Length;
            int nextLen = Math.Max(InitialNodeCapacity, oldLen * 2);
            while (nextLen <= entityId) nextLen *= 2;
            Array.Resize(ref _entityToNode, nextLen);
            Array.Fill(_entityToNode, EmptyIndex, oldLen, nextLen - oldLen);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int AllocateNode()
        {
            if (_freeNodeHead >= 0)
            {
                int id = _freeNodeHead;
                _freeNodeHead = _nodes[id].ItemSlot;
                return id;
            }

            if (_nodeCount >= _nodes.Length)
            {
                Array.Resize(ref _nodes, _nodes.Length * 2);
            }

            return _nodeCount++;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void FreeNode(int nodeId, Entity entity)
        {
            int eid = entity.Id;
            if ((uint)eid < (uint)_entityToNode.Length && _entityToNode[eid] == nodeId)
            {
                if (_extraNodes != null && _extraNodes.TryGetValue(entity, out List<int>? extras) && extras.Count > 0)
                {
                    int lastIndex = extras.Count - 1;
                    int promotedNodeId = extras[lastIndex];
                    extras.RemoveAt(lastIndex);
                    if (extras.Count == 0)
                    {
                        _extraNodes.Remove(entity);
                    }
                    _entityToNode[eid] = promotedNodeId;
                }
                else
                {
                    _entityToNode[eid] = EmptyIndex;
                }
            }
            else if (_extraNodes != null && _extraNodes.TryGetValue(entity, out List<int>? extras))
            {
                extras.Remove(nodeId);
                if (extras.Count == 0)
                {
                    _extraNodes.Remove(entity);
                }
            }

            _nodes[nodeId].ChunkSlot = EmptyIndex;
            _nodes[nodeId].ItemSlot = _freeNodeHead;
            _freeNodeHead = nodeId;
        }

        private Chunk AcquireChunk(long key)
        {
            Chunk chunk;
            if (_pooledChunkCount > 0)
            {
                chunk = _pooledChunks[--_pooledChunkCount]!;
                _pooledChunks[_pooledChunkCount] = null;
            }
            else
            {
                chunk = new Chunk(InitialChunkItemCapacity);
            }

            int slot;
            if (_freeChunkSlotCount > 0)
            {
                slot = _freeChunkSlots[--_freeChunkSlotCount];
            }
            else
            {
                if (_chunkTableCount >= _chunkTable.Length)
                {
                    Array.Resize(ref _chunkTable, _chunkTable.Length * 2);
                }
                slot = _chunkTableCount++;
            }

            chunk.Key = key;
            chunk.TableSlot = slot;
            chunk.Count = 0;
            _chunkTable[slot] = chunk;
            return chunk;
        }

        private void ReleaseChunkToPool(Chunk chunk)
        {
            int slot = chunk.TableSlot;
            if (slot >= 0)
            {
                _chunkTable[slot] = null;
                if (_freeChunkSlotCount >= _freeChunkSlots.Length)
                {
                    Array.Resize(ref _freeChunkSlots, _freeChunkSlots.Length * 2);
                }
                _freeChunkSlots[_freeChunkSlotCount++] = slot;
                chunk.TableSlot = EmptyIndex;
            }

            if (_pooledChunkCount >= _pooledChunks.Length)
            {
                Array.Resize(ref _pooledChunks, _pooledChunks.Length * 2);
            }
            _pooledChunks[_pooledChunkCount++] = chunk;
        }

        private struct NodeEntry
        {
            public Entity Entity;
            public int ChunkSlot;
            public int ItemSlot;
        }

        private struct ChunkItem
        {
            public Entity Entity;
            public int NodeId;
            public int LocalIdx;
            public uint Seq;
        }

        private sealed class Chunk
        {
            public int TableSlot = EmptyIndex;
            public long Key;
            public ChunkItem[] Items;
            public int Count;

            public Chunk(int initialCapacity)
            {
                Items = new ChunkItem[initialCapacity];
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool Contains(Entity entity, int localIdx)
            {
                ChunkItem[] items = Items;
                int count = Count;
                for (int i = 0; i < count; i++)
                {
                    if (items[i].LocalIdx == localIdx && items[i].Entity == entity)
                    {
                        return true;
                    }
                }

                return false;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int Append(Entity entity, int nodeId, int localIdx, uint seq)
            {
                int slot = Count;
                if (slot >= Items.Length)
                {
                    Array.Resize(ref Items, Items.Length * 2);
                }

                Items[slot] = new ChunkItem
                {
                    Entity = entity,
                    NodeId = nodeId,
                    LocalIdx = localIdx,
                    Seq = seq,
                };
                Count = slot + 1;
                return slot;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool SwapRemove(int slot, NodeEntry[] nodes)
            {
                int last = --Count;
                if (slot != last)
                {
                    ChunkItem moved = Items[last];
                    Items[slot] = moved;
                    nodes[moved.NodeId].ItemSlot = slot;
                }

                return last == 0;
            }
        }
    }
}
