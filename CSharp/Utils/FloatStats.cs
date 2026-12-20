using System;
using System.Runtime.CompilerServices;

namespace Netick
{
    /// <summary>The last samples of one figure, over a fixed rolling window.</summary>
    public sealed class FloatStats
    {
        private readonly float[] _samples;
        private int              _next, _count;

        public FloatStats(int window) => _samples = new float[Math.Max(1, window)];

        /// <summary>Samples held, up to the window.</summary>
        public int Count { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _count; }

        /// <summary>The newest sample; 0 before the first.</summary>
        public float Latest
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _count == 0 ? 0f : _samples[(_next + _samples.Length - 1) % _samples.Length];
        }

        public float Average
        {
            get
            {
                float sum = 0f;
                for (int i = 0; i < _count; i++)
                    sum += _samples[i];
                return _count == 0 ? 0f : sum / _count;
            }
        }

        public float Max
        {
            get
            {
                float max = 0f;
                for (int i = 0; i < _count; i++)
                    max = i == 0 ? _samples[0] : Math.Max(max, _samples[i]);
                return max;
            }
        }

        public float Min
        {
            get
            {
                float min = 0f;
                for (int i = 0; i < _count; i++)
                    min = i == 0 ? _samples[0] : Math.Min(min, _samples[i]);
                return min;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(float sample)
        {
            _samples[_next] = sample;
            _next           = (_next + 1) % _samples.Length;
            _count          = Math.Min(_count + 1, _samples.Length);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Clear() => _next = _count = 0;
    }
}
