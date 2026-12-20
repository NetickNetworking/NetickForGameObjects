using System;
using System.Runtime.CompilerServices;

namespace Netick
{
    /// <summary>An unmanaged map from a long key to an int index, in native memory, so a struct holding it stays usable
    /// from Burst and ECS components.</summary>
    internal unsafe struct IndexMap
    {
        // Open addressing with linear probing and backward-shift deletion.

        private NativeBytes _slots;   // Slot[capacity], capacity a power of two
        private int         _count, _mask;

        private struct Slot
        {
            public long Key;
            public int  Value;   // -1: empty
        }

        public int Count { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _count; }

        public bool TryGet(long key, out int value)
        {
            if (_count > 0)
            {
                Slot* s = (Slot*)_slots.Ptr;
                for (int i = Hash(key) & _mask; ; i = (i + 1) & _mask)
                {
                    if (s[i].Value < 0)
                        break;
                    if (s[i].Key == key)
                    {
                        value = s[i].Value;
                        return true;
                    }
                }
            }

            value = -1;
            return false;
        }

        public void Set(long key, int value)
        {
            if ((_count + 1) * 2 > _mask + 1)
                Grow();
            Slot* s = (Slot*)_slots.Ptr;
            int   i = Hash(key) & _mask;
            while (s[i].Value >= 0 && s[i].Key != key)
                i = (i + 1) & _mask;
            if (s[i].Value < 0)
                _count++;
            s[i].Key   = key;
            s[i].Value = value;
        }

        public bool Remove(long key)
        {
            if (_count == 0)
                return false;
            Slot* s = (Slot*)_slots.Ptr;
            int   i = Hash(key) & _mask;
            while (s[i].Key != key || s[i].Value < 0)
            {
                if (s[i].Value < 0)
                    return false;
                i = (i + 1) & _mask;
            }

            for (int j = (i + 1) & _mask; s[j].Value >= 0; j = (j + 1) & _mask)
            {
                int home = Hash(s[j].Key) & _mask;
                if (((j - home) & _mask) >= ((j - i) & _mask))
                {
                    s[i] = s[j];
                    i    = j;
                }
            }

            s[i].Value = -1;
            _count--;
            return true;
        }

        public void Clear()
        {
            Slot* s = (Slot*)_slots.Ptr;
            for (int i = 0; _slots.Length > 0 && i <= _mask; i++)
                s[i].Value = -1;
            _count = 0;
        }

        public void Free()
        {
            _slots.Free();
            this = default;
        }

        private void Grow()
        {
            int old = _slots.Length > 0 ? _mask + 1 : 0;
            if (old > int.MaxValue / (2 * sizeof(Slot)))
                throw new OverflowException("IndexMap capacity exceeded.");
            int capacity = old == 0 ? 16 : old * 2;
            var next     = new NativeBytes();
            next.Resize(capacity * sizeof(Slot));
            Slot* s = (Slot*)next.Ptr;
            for (int i = 0; i < capacity; i++)
                s[i].Value = -1;

            var   was  = _slots;
            Slot* from = (Slot*)was.Ptr;
            _slots = next;
            _mask  = capacity - 1;
            _count = 0;
            for (int i = 0; i < old; i++)
                if (from[i].Value >= 0)
                    Set(from[i].Key, from[i].Value);
            was.Free();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Hash(long key)
        {
            ulong h = (ulong)key * 0x9E3779B97F4A7C15ul;
            return (int)(h >> 33);
        }
    }
}
