using System;
using System.Runtime.CompilerServices;
using Ludots.Platform.Abstractions;

namespace Ludots.Core.Presentation.Rendering
{
    public sealed class PresentationVisualProxyBuffer
    {
        private readonly PresentationVisualProxy[] _buffer;
        private int _count;
        private int _staticBaseCount;
        private PrimitiveDrawItem[]? _deferredPrimitiveSource;
        private int _deferredPrimitiveCount;

        public int Count => _count + _deferredPrimitiveCount;
        public int StaticBaseCount => _staticBaseCount;
        public int Capacity => _buffer.Length;
        public int DroppedSinceClear { get; private set; }
        public int DroppedTotal { get; private set; }

        public PresentationVisualProxyBuffer(int capacity = 8192)
        {
            if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
            _buffer = new PresentationVisualProxy[capacity];
        }

        public bool TryAdd(in PresentationVisualProxy proxy)
        {
            MaterializeDeferredIfNeeded();
            if (_count >= _buffer.Length)
            {
                DroppedSinceClear++;
                DroppedTotal++;
                return false;
            }

            _buffer[_count++] = proxy;
            return true;
        }

        public ReadOnlySpan<PresentationVisualProxy> GetSpan()
        {
            MaterializeDeferredIfNeeded();
            return new ReadOnlySpan<PresentationVisualProxy>(_buffer, 0, _count);
        }

        public void Clear()
        {
            _deferredPrimitiveSource = null;
            _deferredPrimitiveCount = 0;
            _count = 0;
            _staticBaseCount = 0;
            DroppedSinceClear = 0;
        }

        public void ClearTransientProjection()
        {
            _deferredPrimitiveSource = null;
            _deferredPrimitiveCount = 0;
            if (RuntimeHelpers.IsReferenceOrContainsReferences<PresentationVisualProxy>())
            {
                Array.Clear(_buffer, _staticBaseCount, _count - _staticBaseCount);
            }
            _count = _staticBaseCount;
        }

        internal Span<PresentationVisualProxy> ReserveTransientSpan(int count)
        {
            MaterializeDeferredIfNeeded();
            if (count <= 0)
            {
                return Span<PresentationVisualProxy>.Empty;
            }

            if (_count + count > _buffer.Length)
            {
                int overflow = (_count + count) - _buffer.Length;
                DroppedSinceClear += overflow;
                DroppedTotal += overflow;
                return Span<PresentationVisualProxy>.Empty;
            }

            int start = _count;
            _count += count;
            return _buffer.AsSpan(start, count);
        }

        internal void BindDeferredTransientPrimitives(PrimitiveDrawItem[] sourceArray, int count)
        {
            if (count <= 0)
            {
                return;
            }

            if (_deferredPrimitiveSource != null)
            {
                MaterializeDeferredIfNeeded();
            }

            if (_count + count > _buffer.Length)
            {
                int overflow = (_count + count) - _buffer.Length;
                DroppedSinceClear += overflow;
                DroppedTotal += overflow;
                return;
            }

            _deferredPrimitiveSource = sourceArray;
            _deferredPrimitiveCount = count;
        }

        private void MaterializeDeferredIfNeeded()
        {
            PrimitiveDrawItem[]? source = _deferredPrimitiveSource;
            int count = _deferredPrimitiveCount;
            if (source == null || count <= 0)
            {
                return;
            }

            _deferredPrimitiveSource = null;
            _deferredPrimitiveCount = 0;
            int writable = Math.Min(count, _buffer.Length - _count);
            int dstIndex = _count;
            for (int index = 0; index < writable; index++)
            {
                ref readonly PrimitiveDrawItem item = ref source[index];
                _buffer[dstIndex++] = new PresentationVisualProxy
                {
                    ProxyKind = PresentationVisualProxyKind.Presenter,
                    Payload = item.Payload,
                    Mobility = item.Mobility,
                    Flags = item.Flags,
                    LOD = item.LOD,
                };
            }
            _count = dstIndex;
        }

        public void MarkStaticProjectionBoundary()
        {
            MaterializeDeferredIfNeeded();
            _staticBaseCount = _count;
        }
    }
}
