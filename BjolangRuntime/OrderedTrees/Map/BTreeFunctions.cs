using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BjoString;

namespace Bjolang.Runtime.OrderedTrees.MapNodes
{
    [NonUserCode]
    public static class BTreeFunctions
    {
        // The vector scans order NaN below every other key, as the comparer does, but cannot
        // find NaN itself: no comparison with NaN is true. A NaN key goes through the comparer.
        // Returns the slot index if found, or -(insertIndex + 1) if absent.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int LeafFind<TK, TV>(LeafNode<TK, TV> node, TK key, IComparer<TK> comparer)
        {
            int count = node.Header.Count;
            if (count == 0) return -1;
            ReadOnlySpan<TK> keys = new(node.Keys!, 0, count);

            // The fast paths order keys as the default comparer does, so another comparer
            // goes through the generic binary search.
            if (typeof(TK).IsValueType && !ReferenceEquals(comparer, Comparer<TK>.Default))
                return BinaryFindKeys(keys, key, comparer);

            if (typeof(TK) == typeof(int))
            {
                ReadOnlySpan<int> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<TK, int>(ref MemoryMarshal.GetReference(keys)), count);
                int target = Unsafe.As<TK, int>(ref key);
                int i = Scanners.FindFirstGreaterOrEqualInt(typed, target);
                return i < count && typed[i] == target ? i : -(i + 1);
            }
            if (typeof(TK) == typeof(uint))
            {
                ReadOnlySpan<uint> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<TK, uint>(ref MemoryMarshal.GetReference(keys)), count);
                uint target = Unsafe.As<TK, uint>(ref key);
                int i = Scanners.FindFirstGreaterOrEqualInt(typed, target);
                return i < count && typed[i] == target ? i : -(i + 1);
            }
            if (typeof(TK) == typeof(long))
            {
                ReadOnlySpan<long> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<TK, long>(ref MemoryMarshal.GetReference(keys)), count);
                long target = Unsafe.As<TK, long>(ref key);
                int i = Scanners.FindFirstGreaterOrEqualInt(typed, target);
                return i < count && typed[i] == target ? i : -(i + 1);
            }
            if (typeof(TK) == typeof(ulong))
            {
                ReadOnlySpan<ulong> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<TK, ulong>(ref MemoryMarshal.GetReference(keys)), count);
                ulong target = Unsafe.As<TK, ulong>(ref key);
                int i = Scanners.FindFirstGreaterOrEqualInt(typed, target);
                return i < count && typed[i] == target ? i : -(i + 1);
            }
            if (typeof(TK) == typeof(short))
            {
                ReadOnlySpan<short> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<TK, short>(ref MemoryMarshal.GetReference(keys)), count);
                short target = Unsafe.As<TK, short>(ref key);
                int i = Scanners.FindFirstGreaterOrEqualInt(typed, target);
                return i < count && typed[i] == target ? i : -(i + 1);
            }
            if (typeof(TK) == typeof(ushort))
            {
                ReadOnlySpan<ushort> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<TK, ushort>(ref MemoryMarshal.GetReference(keys)), count);
                ushort target = Unsafe.As<TK, ushort>(ref key);
                int i = Scanners.FindFirstGreaterOrEqualInt(typed, target);
                return i < count && typed[i] == target ? i : -(i + 1);
            }
            if (typeof(TK) == typeof(float) && !float.IsNaN(Unsafe.As<TK, float>(ref key)))
            {
                ReadOnlySpan<float> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<TK, float>(ref MemoryMarshal.GetReference(keys)), count);
                float target = Unsafe.As<TK, float>(ref key);
                int i = Scanners.FindFirstGreaterOrEqualFloat(typed, target);
                return i < count && typed[i] == target ? i : -(i + 1);
            }
            if (typeof(TK) == typeof(double) && !double.IsNaN(Unsafe.As<TK, double>(ref key)))
            {
                ReadOnlySpan<double> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<TK, double>(ref MemoryMarshal.GetReference(keys)), count);
                double target = Unsafe.As<TK, double>(ref key);
                int i = Scanners.FindFirstGreaterOrEqualFloat(typed, target);
                return i < count && typed[i] == target ? i : -(i + 1);
            }
            if (typeof(TK) == typeof(Utf8String))
            {
                ref Utf8String keysRef = ref Unsafe.As<TK, Utf8String>(ref MemoryMarshal.GetReference(keys));
                Utf8String target = Unsafe.As<TK, Utf8String>(ref key);
                return BinaryFindUtf8(ref keysRef, count, target);
            }

            return BinaryFindKeys(keys, key, comparer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int FindRoutingIndex<TK>(InternalNode<TK> node, TK key, IComparer<TK> comparer)
        {
            int count = node.Header.Count;
            ReadOnlySpan<TK> keys = MemoryMarshal.CreateReadOnlySpan(ref node.Keys[0], count);

            // As in LeafFind.
            if (typeof(TK).IsValueType && !ReferenceEquals(comparer, Comparer<TK>.Default))
                return BinaryRoutingKeys(keys, key, comparer);

            if (typeof(TK) == typeof(int))
            {
                ReadOnlySpan<int> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<TK, int>(ref MemoryMarshal.GetReference(keys)), count);
                int target = Unsafe.As<TK, int>(ref key);
                return Scanners.FindFirstGreaterInt(typed, target);
            }
            if (typeof(TK) == typeof(uint))
            {
                ReadOnlySpan<uint> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<TK, uint>(ref MemoryMarshal.GetReference(keys)), count);
                uint target = Unsafe.As<TK, uint>(ref key);
                return Scanners.FindFirstGreaterInt(typed, target);
            }
            if (typeof(TK) == typeof(long))
            {
                ReadOnlySpan<long> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<TK, long>(ref MemoryMarshal.GetReference(keys)), count);
                long target = Unsafe.As<TK, long>(ref key);
                return Scanners.FindFirstGreaterInt(typed, target);
            }
            if (typeof(TK) == typeof(ulong))
            {
                ReadOnlySpan<ulong> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<TK, ulong>(ref MemoryMarshal.GetReference(keys)), count);
                ulong target = Unsafe.As<TK, ulong>(ref key);
                return Scanners.FindFirstGreaterInt(typed, target);
            }
            if (typeof(TK) == typeof(short))
            {
                ReadOnlySpan<short> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<TK, short>(ref MemoryMarshal.GetReference(keys)), count);
                short target = Unsafe.As<TK, short>(ref key);
                return Scanners.FindFirstGreaterInt(typed, target);
            }
            if (typeof(TK) == typeof(ushort))
            {
                ReadOnlySpan<ushort> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<TK, ushort>(ref MemoryMarshal.GetReference(keys)), count);
                ushort target = Unsafe.As<TK, ushort>(ref key);
                return Scanners.FindFirstGreaterInt(typed, target);
            }
            if (typeof(TK) == typeof(float) && !float.IsNaN(Unsafe.As<TK, float>(ref key)))
            {
                ReadOnlySpan<float> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<TK, float>(ref MemoryMarshal.GetReference(keys)), count);
                float target = Unsafe.As<TK, float>(ref key);
                return Scanners.FindFirstGreaterFloat(typed, target);
            }
            if (typeof(TK) == typeof(double) && !double.IsNaN(Unsafe.As<TK, double>(ref key)))
            {
                ReadOnlySpan<double> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<TK, double>(ref MemoryMarshal.GetReference(keys)), count);
                double target = Unsafe.As<TK, double>(ref key);
                return Scanners.FindFirstGreaterFloat(typed, target);
            }
            if (typeof(TK) == typeof(Utf8String))
            {
                ref Utf8String keysRef = ref Unsafe.As<TK, Utf8String>(ref MemoryMarshal.GetReference(keys));
                Utf8String target = Unsafe.As<TK, Utf8String>(ref key);
                return BinaryRoutingUtf8(ref keysRef, count, target);
            }

            return BinaryRoutingKeys(keys, key, comparer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int BinaryFindUtf8(ref Utf8String keysRef, int count, Utf8String key)
        {
            int low = 0;
            int high = count - 1;

            while (low <= high)
            {
                int mid = low + ((high - low) >> 1);
                int cmp = Unsafe.Add(ref keysRef, mid).CompareTo(key);

                if (cmp == 0) return mid;
                if (cmp < 0) low = mid + 1;
                else high = mid - 1;
            }
            return -(low + 1);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int BinaryRoutingUtf8(ref Utf8String keysRef, int count, Utf8String key)
        {
            int low = 0;
            int high = count - 1;

            while (low <= high)
            {
                int mid = low + ((high - low) >> 1);
                int cmp = Unsafe.Add(ref keysRef, mid).CompareTo(key);

                if (cmp <= 0) low = mid + 1;
                else high = mid - 1;
            }
            return low;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int BinaryFindKeys<TK>(ReadOnlySpan<TK> keys, TK key, IComparer<TK> comparer)
        {
            int low = 0;
            int high = keys.Length - 1;
            ref TK keysRef = ref MemoryMarshal.GetReference(keys);

            while (low <= high)
            {
                int mid = low + ((high - low) >> 1);
                TK midKey = Unsafe.Add(ref keysRef, mid);
                int cmp = comparer.Compare(midKey, key);

                if (cmp == 0) return mid;
                if (cmp < 0) low = mid + 1;
                else high = mid - 1;
            }
            return -(low + 1);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int BinaryRoutingKeys<TK>(ReadOnlySpan<TK> keys, TK key, IComparer<TK> comparer)
        {
            int low = 0;
            int high = keys.Length - 1;
            ref TK keysRef = ref MemoryMarshal.GetReference(keys);

            while (low <= high)
            {
                int mid = low + ((high - low) >> 1);
                TK midKey = Unsafe.Add(ref keysRef, mid);
                int cmp = comparer.Compare(midKey, key);

                if (cmp <= 0) low = mid + 1;
                else high = mid - 1;
            }
            return low;
        }
    }
}
