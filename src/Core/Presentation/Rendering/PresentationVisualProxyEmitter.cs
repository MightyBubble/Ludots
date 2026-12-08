using System;
using Arch.Core;
using Ludots.Core.Presentation.Components;
using Ludots.Core.Presentation.Requests;
using Ludots.Platform.Abstractions;
using Schedulers;

namespace Ludots.Core.Presentation.Rendering
{
    public sealed class PresentationVisualProxyEmitter
    {
        private readonly PresentationVisualProxyBuffer? _proxyBuffer;
        private readonly PrimitiveDrawBuffer _drawBuffer;
        private readonly PrimitiveDrawBuffer? _snapshotBuffer;
        private readonly SkinnedVisualBatchBuffer? _skinnedBatchBuffer;
        private CopyTransientBatchJob[] _copyJobs = Array.Empty<CopyTransientBatchJob>();
        private JobHandle[] _copyHandles = Array.Empty<JobHandle>();

        public PresentationVisualProxyEmitter(
            PrimitiveDrawBuffer drawBuffer,
            PrimitiveDrawBuffer? snapshotBuffer = null,
            PresentationVisualProxyBuffer? proxyBuffer = null,
            SkinnedVisualBatchBuffer? skinnedBatchBuffer = null)
        {
            _drawBuffer = drawBuffer ?? throw new ArgumentNullException(nameof(drawBuffer));
            _snapshotBuffer = snapshotBuffer;
            _proxyBuffer = proxyBuffer;
            _skinnedBatchBuffer = skinnedBatchBuffer;
        }

        public void ClearProjectionTargets()
        {
            _drawBuffer.Clear();
            _snapshotBuffer?.Clear();
            _proxyBuffer?.Clear();
            _skinnedBatchBuffer?.ClearProjection();
        }

        public void ClearTransientProjection()
        {
            _drawBuffer.ClearTransientProjection();
            _snapshotBuffer?.ClearTransientProjection();
            _proxyBuffer?.ClearTransientProjection();
            _skinnedBatchBuffer?.ClearProjection();
        }

        public void MarkStaticProjectionBoundary()
        {
            _drawBuffer.MarkStaticProjectionBoundary();
            _snapshotBuffer?.MarkStaticProjectionBoundary();
            _proxyBuffer?.MarkStaticProjectionBoundary();
        }

        public void ApplyStaticInstanceDelta(ReadOnlySpan<PrimitiveDrawItem> changedItems, ReadOnlySpan<int> removedStableIds)
        {
            _snapshotBuffer?.ApplyStaticMeshDelta(changedItems, removedStableIds, visibleOnly: false);
            _drawBuffer.ApplyStaticMeshDelta(changedItems, removedStableIds, visibleOnly: true);
        }

        public void Emit(in PresentationVisualProxy proxy)
        {
            var primitive = new PrimitiveDrawItem
            {
                Payload = proxy.Payload,
                Mobility = proxy.Mobility,
                Flags = proxy.Flags,
                LOD = proxy.LOD,
            };

            if (proxy.Visibility == VisualVisibility.Visible &&
                _drawBuffer.Count >= _drawBuffer.Capacity)
            {
                throw _drawBuffer.CreateOverflowException(proxy.StableId, proxy.RenderPath);
            }

            if (_proxyBuffer != null && _proxyBuffer.Count >= _proxyBuffer.Capacity)
            {
                throw new InvalidOperationException(
                    $"Presentation visual proxy buffer overflowed while emitting stableId={proxy.StableId}, renderPath={proxy.RenderPath}.");
            }

            if (_snapshotBuffer != null && _snapshotBuffer.Count >= _snapshotBuffer.Capacity)
            {
                throw new InvalidOperationException(
                    $"Presentation visual snapshot buffer overflowed while emitting stableId={proxy.StableId}, renderPath={proxy.RenderPath}.");
            }

            if (proxy.RenderPath.IsSkinnedLane() &&
                _skinnedBatchBuffer != null &&
                _skinnedBatchBuffer.Count >= _skinnedBatchBuffer.Capacity)
            {
                throw new InvalidOperationException(
                    $"Skinned visual batch buffer overflowed while emitting stableId={proxy.StableId}, controllerId={proxy.Animator.GetControllerId()}.");
            }

            if (_proxyBuffer != null && !_proxyBuffer.TryAdd(proxy))
            {
                throw new InvalidOperationException(
                    $"Presentation visual proxy buffer overflowed while emitting stableId={proxy.StableId}, renderPath={proxy.RenderPath}.");
            }

            if (_snapshotBuffer != null && !_snapshotBuffer.TryAdd(primitive))
            {
                throw new InvalidOperationException(
                    $"Presentation visual snapshot buffer overflowed while emitting stableId={proxy.StableId}, renderPath={proxy.RenderPath}.");
            }

            if (proxy.RenderPath.IsSkinnedLane() &&
                _skinnedBatchBuffer != null &&
                !_skinnedBatchBuffer.TryAdd(new SkinnedVisualBatchItem
                {
                    Payload = proxy.Payload,
                    LOD = proxy.LOD,
                }))
            {
                throw new InvalidOperationException(
                    $"Skinned visual batch buffer overflowed while emitting stableId={proxy.StableId}, controllerId={proxy.Animator.GetControllerId()}.");
            }

            if (proxy.Visibility == VisualVisibility.Visible)
            {
                _drawBuffer.Add(primitive);
            }
        }

        internal void EmitTransientNonSkinnedVisualProxyBatch(ReadOnlySpan<VisualProxyChannelItem> items)
        {
            int count = items.Length;
            if (count == 0)
            {
                return;
            }

            int visibleCount = 0;
            int staticLaneTotal = 0;
            int staticLaneVisible = 0;
            for (int i = 0; i < count; i++)
            {
                ref readonly PresentationVisualProxy proxy = ref items[i].VisualProxy;
                bool isStaticLane = proxy.RenderPath.IsStaticInstanceLane();
                if (isStaticLane)
                {
                    staticLaneTotal++;
                }

                if (proxy.Visibility == VisualVisibility.Visible)
                {
                    visibleCount++;
                    if (isStaticLane)
                    {
                        staticLaneVisible++;
                    }
                }
            }

            if (visibleCount > 0 && _drawBuffer.Count + visibleCount > _drawBuffer.Capacity)
            {
                ref readonly PresentationVisualProxy first = ref items[0].VisualProxy;
                throw _drawBuffer.CreateOverflowException(first.StableId, first.RenderPath);
            }

            if (_proxyBuffer != null && _proxyBuffer.Count + count > _proxyBuffer.Capacity)
            {
                ref readonly PresentationVisualProxy first = ref items[0].VisualProxy;
                throw new InvalidOperationException(
                    $"Presentation visual proxy buffer overflowed while emitting stableId={first.StableId}, renderPath={first.RenderPath}.");
            }

            if (_snapshotBuffer != null && _snapshotBuffer.Count + count > _snapshotBuffer.Capacity)
            {
                ref readonly PresentationVisualProxy first = ref items[0].VisualProxy;
                throw new InvalidOperationException(
                    $"Presentation visual snapshot buffer overflowed while emitting stableId={first.StableId}, renderPath={first.RenderPath}.");
            }

            Span<PresentationVisualProxy> proxyDst = _proxyBuffer != null
                ? _proxyBuffer.ReserveTransientSpan(count)
                : Span<PresentationVisualProxy>.Empty;
            Span<PrimitiveDrawItem> snapshotDst = _snapshotBuffer != null
                ? _snapshotBuffer.ReserveTransientMovableSpan(count, staticLaneTotal)
                : Span<PrimitiveDrawItem>.Empty;
            Span<PrimitiveDrawItem> drawDst = visibleCount > 0
                ? _drawBuffer.ReserveTransientMovableSpan(visibleCount, staticLaneVisible)
                : Span<PrimitiveDrawItem>.Empty;

            bool writeProxy = !proxyDst.IsEmpty;
            bool writeSnapshot = !snapshotDst.IsEmpty;
            bool writeDraw = !drawDst.IsEmpty;
            if (visibleCount == count &&
                count >= 4096 &&
                World.SharedJobScheduler is { IsMainThread: true } scheduler)
            {
                EmitAllVisibleTransientBatchParallel(
                    scheduler,
                    items,
                    proxyDst,
                    snapshotDst,
                    drawDst,
                    writeProxy,
                    writeSnapshot,
                    writeDraw);
                return;
            }

            int drawIndex = 0;
            for (int i = 0; i < count; i++)
            {
                ref readonly PresentationVisualProxy proxy = ref items[i].VisualProxy;
                if (writeProxy)
                {
                    proxyDst[i] = proxy;
                }

                PrimitiveDrawItem primitive = new PrimitiveDrawItem
                {
                    Payload = proxy.Payload,
                    Mobility = proxy.Mobility,
                    Flags = proxy.Flags,
                    LOD = proxy.LOD,
                };
                if (writeSnapshot)
                {
                    snapshotDst[i] = primitive;
                }

                if (writeDraw && proxy.Visibility == VisualVisibility.Visible)
                {
                    drawDst[drawIndex++] = primitive;
                }
            }
        }

        internal void EmitDirectMovablePrimitiveBatch(PrimitiveDrawItem[] sourceArray, int count, int staticLaneCount, bool allowZeroCopyBind)
        {
            if (count == 0)
            {
                return;
            }

            ReadOnlySpan<PrimitiveDrawItem> items = sourceArray.AsSpan(0, count);
            if (_drawBuffer.Count + count > _drawBuffer.Capacity)
            {
                ref readonly PrimitiveDrawItem first = ref items[0];
                throw _drawBuffer.CreateOverflowException(first.StableId, first.RenderPath);
            }

            if (_snapshotBuffer != null && _snapshotBuffer.Count + count > _snapshotBuffer.Capacity)
            {
                ref readonly PrimitiveDrawItem first = ref items[0];
                throw new InvalidOperationException(
                    $"Presentation visual snapshot buffer overflowed while emitting stableId={first.StableId}, renderPath={first.RenderPath}.");
            }

            if (_proxyBuffer != null && _proxyBuffer.Count + count > _proxyBuffer.Capacity)
            {
                ref readonly PrimitiveDrawItem first = ref items[0];
                throw new InvalidOperationException(
                    $"Presentation visual proxy buffer overflowed while emitting stableId={first.StableId}, renderPath={first.RenderPath} (count={_proxyBuffer.Count + count}, capacity={_proxyBuffer.Capacity}).");
            }

            if (allowZeroCopyBind &&
                _drawBuffer.TryBindZeroCopyTransientMovableSource(sourceArray, count, staticLaneCount))
            {
                _proxyBuffer?.BindDeferredTransientPrimitives(sourceArray, count);
                if (_snapshotBuffer == null ||
                    _snapshotBuffer.TryBindZeroCopyTransientMovableSource(sourceArray, count, staticLaneCount))
                {
                    return;
                }

                Span<PrimitiveDrawItem> snapOnly = _snapshotBuffer.ReserveTransientMovableSpan(count, staticLaneCount);
                items.CopyTo(snapOnly);
                return;
            }

            if (_proxyBuffer != null)
            {
                Span<PresentationVisualProxy> proxyDst = _proxyBuffer.ReserveTransientSpan(count);
                if (!proxyDst.IsEmpty)
                {
                    for (int index = 0; index < count; index++)
                    {
                        ref readonly PrimitiveDrawItem item = ref items[index];
                        proxyDst[index] = new PresentationVisualProxy
                        {
                            ProxyKind = PresentationVisualProxyKind.Presenter,
                            Payload = item.Payload,
                            Mobility = item.Mobility,
                            Flags = item.Flags,
                            LOD = item.LOD,
                        };
                    }
                }
            }

            Span<PrimitiveDrawItem> drawDst = _drawBuffer.ReserveTransientMovableSpan(count, staticLaneCount);
            Span<PrimitiveDrawItem> snapshotDst = _snapshotBuffer != null
                ? _snapshotBuffer.ReserveTransientMovableSpan(count, staticLaneCount)
                : Span<PrimitiveDrawItem>.Empty;

            if (count >= 4096 && World.SharedJobScheduler is { IsMainThread: true } scheduler)
            {
                CopyDirectPrimitivesParallel(scheduler, items, drawDst, snapshotDst);
                return;
            }

            items.CopyTo(drawDst);
            if (!snapshotDst.IsEmpty)
            {
                items.CopyTo(snapshotDst);
            }
        }

        private CopyDirectPrimitivesJob[] _directCopyJobs = Array.Empty<CopyDirectPrimitivesJob>();
        private JobHandle[] _directCopyHandles = Array.Empty<JobHandle>();

        private unsafe void CopyDirectPrimitivesParallel(
            JobScheduler scheduler,
            ReadOnlySpan<PrimitiveDrawItem> source,
            Span<PrimitiveDrawItem> drawDst,
            Span<PrimitiveDrawItem> snapshotDst)
        {
            int count = source.Length;
            int workers = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
            if (_directCopyJobs.Length < workers)
            {
                var jobs = new CopyDirectPrimitivesJob[workers];
                for (int i = 0; i < _directCopyJobs.Length; i++) jobs[i] = _directCopyJobs[i];
                for (int i = _directCopyJobs.Length; i < workers; i++) jobs[i] = new CopyDirectPrimitivesJob();
                _directCopyJobs = jobs;
                _directCopyHandles = new JobHandle[workers];
            }

            bool hasSnapshot = !snapshotDst.IsEmpty;
            fixed (PrimitiveDrawItem* pSrc = source)
            fixed (PrimitiveDrawItem* pDraw = drawDst)
            fixed (PrimitiveDrawItem* pSnap = snapshotDst)
            {
                int baseLen = count / workers;
                int rem = count % workers;
                int start = 0;
                for (int w = 0; w < workers; w++)
                {
                    int len = baseLen + (w < rem ? 1 : 0);
                    var job = _directCopyJobs[w];
                    job.Src = pSrc + start;
                    job.DrawDst = pDraw + start;
                    job.SnapDst = hasSnapshot ? pSnap + start : null;
                    job.Count = len;
                    _directCopyHandles[w] = scheduler.Schedule(job);
                    start += len;
                }

                scheduler.Flush();
                for (int w = 0; w < workers; w++) _directCopyHandles[w].Complete();
            }
        }

        private sealed unsafe class CopyDirectPrimitivesJob : IJob
        {
            public PrimitiveDrawItem* Src;
            public PrimitiveDrawItem* DrawDst;
            public PrimitiveDrawItem* SnapDst;
            public int Count;

            public void Execute()
            {
                long bytes = (long)Count * sizeof(PrimitiveDrawItem);
                Buffer.MemoryCopy(Src, DrawDst, bytes, bytes);
                if (SnapDst != null)
                {
                    Buffer.MemoryCopy(Src, SnapDst, bytes, bytes);
                }
            }
        }

        private unsafe void EmitAllVisibleTransientBatchParallel(
            JobScheduler scheduler,
            ReadOnlySpan<VisualProxyChannelItem> items,
            Span<PresentationVisualProxy> proxyDst,
            Span<PrimitiveDrawItem> snapshotDst,
            Span<PrimitiveDrawItem> drawDst,
            bool writeProxy,
            bool writeSnapshot,
            bool writeDraw)
        {
            int count = items.Length;
            int workers = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
            if (_copyJobs.Length < workers)
            {
                var jobs = new CopyTransientBatchJob[workers];
                for (int i = 0; i < _copyJobs.Length; i++) jobs[i] = _copyJobs[i];
                for (int i = _copyJobs.Length; i < workers; i++) jobs[i] = new CopyTransientBatchJob();
                _copyJobs = jobs;
                _copyHandles = new JobHandle[workers];
            }

            fixed (VisualProxyChannelItem* pItems = items)
            fixed (PresentationVisualProxy* pProxy = proxyDst)
            fixed (PrimitiveDrawItem* pSnapshot = snapshotDst)
            fixed (PrimitiveDrawItem* pDraw = drawDst)
            {
                int baseLen = count / workers;
                int rem = count % workers;
                int start = 0;
                for (int w = 0; w < workers; w++)
                {
                    int len = baseLen + (w < rem ? 1 : 0);
                    var job = _copyJobs[w];
                    job.Items = pItems;
                    job.ProxyDst = writeProxy ? pProxy : null;
                    job.SnapshotDst = writeSnapshot ? pSnapshot : null;
                    job.DrawDst = writeDraw ? pDraw : null;
                    job.Start = start;
                    job.End = start + len;
                    _copyHandles[w] = scheduler.Schedule(job);
                    start += len;
                }

                scheduler.Flush();
                for (int w = 0; w < workers; w++)
                {
                    _copyHandles[w].Complete();
                }
            }
        }

        private sealed unsafe class CopyTransientBatchJob : IJob
        {
            public VisualProxyChannelItem* Items;
            public PresentationVisualProxy* ProxyDst;
            public PrimitiveDrawItem* SnapshotDst;
            public PrimitiveDrawItem* DrawDst;
            public int Start;
            public int End;

            public void Execute()
            {
                VisualProxyChannelItem* items = Items;
                PresentationVisualProxy* proxyDst = ProxyDst;
                PrimitiveDrawItem* snapshotDst = SnapshotDst;
                PrimitiveDrawItem* drawDst = DrawDst;
                for (int i = Start; i < End; i++)
                {
                    ref readonly PresentationVisualProxy proxy = ref items[i].VisualProxy;
                    if (proxyDst != null)
                    {
                        proxyDst[i] = proxy;
                    }

                    PrimitiveDrawItem primitive = new PrimitiveDrawItem
                    {
                        Payload = proxy.Payload,
                        Mobility = proxy.Mobility,
                        Flags = proxy.Flags,
                        LOD = proxy.LOD,
                    };
                    if (snapshotDst != null)
                    {
                        snapshotDst[i] = primitive;
                    }

                    if (drawDst != null)
                    {
                        drawDst[i] = primitive;
                    }
                }
            }
        }
    }
}
