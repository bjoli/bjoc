using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BjoString;

namespace Bjolang.Runtime.OrderedTrees.SetNodes
{
    [NonUserCode]
    public static class BTreeFunctions
    {
        // The vector scans order NaN below every other key, as the comparer does, but cannot
        // find NaN itself: no comparison with NaN is true. A NaN key goes through the comparer.
        // Returns the slot index if found, or -(insertIndex + 1) if absent.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int LeafFind<T>(LeafNode<T> node, T key, IComparer<T> comparer)
        {
            int count = node.Header.Count;
            if (count == 0) return -1;
            ReadOnlySpan<T> keys = new(node.Keys!, 0, count);

            // The fast paths order keys as the default comparer does, so another comparer
            // goes through the generic binary search.
            if (typeof(T).IsValueType && !ReferenceEquals(comparer, Comparer<T>.Default))
                return BinaryFindKeys(keys, key, comparer);

            if (typeof(T) == typeof(int))
            {
                ReadOnlySpan<int> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<T, int>(ref MemoryMarshal.GetReference(keys)), count);
                int target = Unsafe.As<T, int>(ref key);
                int i = Scanners.FindFirstGreaterOrEqualInt(typed, target);
                return i < count && typed[i] == target ? i : -(i + 1);
            }
            if (typeof(T) == typeof(uint))
            {
                ReadOnlySpan<uint> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<T, uint>(ref MemoryMarshal.GetReference(keys)), count);
                uint target = Unsafe.As<T, uint>(ref key);
                int i = Scanners.FindFirstGreaterOrEqualInt(typed, target);
                return i < count && typed[i] == target ? i : -(i + 1);
            }
            if (typeof(T) == typeof(long))
            {
                ReadOnlySpan<long> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<T, long>(ref MemoryMarshal.GetReference(keys)), count);
                long target = Unsafe.As<T, long>(ref key);
                int i = Scanners.FindFirstGreaterOrEqualInt(typed, target);
                return i < count && typed[i] == target ? i : -(i + 1);
            }
            if (typeof(T) == typeof(ulong))
            {
                ReadOnlySpan<ulong> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<T, ulong>(ref MemoryMarshal.GetReference(keys)), count);
                ulong target = Unsafe.As<T, ulong>(ref key);
                int i = Scanners.FindFirstGreaterOrEqualInt(typed, target);
                return i < count && typed[i] == target ? i : -(i + 1);
            }
            if (typeof(T) == typeof(short))
            {
                ReadOnlySpan<short> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<T, short>(ref MemoryMarshal.GetReference(keys)), count);
                short target = Unsafe.As<T, short>(ref key);
                int i = Scanners.FindFirstGreaterOrEqualInt(typed, target);
                return i < count && typed[i] == target ? i : -(i + 1);
            }
            if (typeof(T) == typeof(ushort))
            {
                ReadOnlySpan<ushort> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<T, ushort>(ref MemoryMarshal.GetReference(keys)), count);
                ushort target = Unsafe.As<T, ushort>(ref key);
                int i = Scanners.FindFirstGreaterOrEqualInt(typed, target);
                return i < count && typed[i] == target ? i : -(i + 1);
            }
            if (typeof(T) == typeof(float) && !float.IsNaN(Unsafe.As<T, float>(ref key)))
            {
                ReadOnlySpan<float> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<T, float>(ref MemoryMarshal.GetReference(keys)), count);
                float target = Unsafe.As<T, float>(ref key);
                int i = Scanners.FindFirstGreaterOrEqualFloat(typed, target);
                return i < count && typed[i] == target ? i : -(i + 1);
            }
            if (typeof(T) == typeof(double) && !double.IsNaN(Unsafe.As<T, double>(ref key)))
            {
                ReadOnlySpan<double> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<T, double>(ref MemoryMarshal.GetReference(keys)), count);
                double target = Unsafe.As<T, double>(ref key);
                int i = Scanners.FindFirstGreaterOrEqualFloat(typed, target);
                return i < count && typed[i] == target ? i : -(i + 1);
            }
            if (typeof(T) == typeof(Utf8String))
            {
                ref Utf8String keysRef = ref Unsafe.As<T, Utf8String>(ref MemoryMarshal.GetReference(keys));
                Utf8String target = Unsafe.As<T, Utf8String>(ref key);
                return BinaryFindUtf8(ref keysRef, count, target);
            }

            return BinaryFindKeys(keys, key, comparer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int FindRoutingIndex<T>(InternalNode<T> node, T key, IComparer<T> comparer)
        {
            int count = node.Header.Count;
            ReadOnlySpan<T> keys = MemoryMarshal.CreateReadOnlySpan(ref node.Keys[0], count);

            // As in LeafFind.
            if (typeof(T).IsValueType && !ReferenceEquals(comparer, Comparer<T>.Default))
                return BinaryRoutingKeys(keys, key, comparer);

            if (typeof(T) == typeof(int))
            {
                ReadOnlySpan<int> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<T, int>(ref MemoryMarshal.GetReference(keys)), count);
                int target = Unsafe.As<T, int>(ref key);
                return Scanners.FindFirstGreaterInt(typed, target);
            }
            if (typeof(T) == typeof(uint))
            {
                ReadOnlySpan<uint> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<T, uint>(ref MemoryMarshal.GetReference(keys)), count);
                uint target = Unsafe.As<T, uint>(ref key);
                return Scanners.FindFirstGreaterInt(typed, target);
            }
            if (typeof(T) == typeof(long))
            {
                ReadOnlySpan<long> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<T, long>(ref MemoryMarshal.GetReference(keys)), count);
                long target = Unsafe.As<T, long>(ref key);
                return Scanners.FindFirstGreaterInt(typed, target);
            }
            if (typeof(T) == typeof(ulong))
            {
                ReadOnlySpan<ulong> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<T, ulong>(ref MemoryMarshal.GetReference(keys)), count);
                ulong target = Unsafe.As<T, ulong>(ref key);
                return Scanners.FindFirstGreaterInt(typed, target);
            }
            if (typeof(T) == typeof(short))
            {
                ReadOnlySpan<short> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<T, short>(ref MemoryMarshal.GetReference(keys)), count);
                short target = Unsafe.As<T, short>(ref key);
                return Scanners.FindFirstGreaterInt(typed, target);
            }
            if (typeof(T) == typeof(ushort))
            {
                ReadOnlySpan<ushort> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<T, ushort>(ref MemoryMarshal.GetReference(keys)), count);
                ushort target = Unsafe.As<T, ushort>(ref key);
                return Scanners.FindFirstGreaterInt(typed, target);
            }
            if (typeof(T) == typeof(float) && !float.IsNaN(Unsafe.As<T, float>(ref key)))
            {
                ReadOnlySpan<float> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<T, float>(ref MemoryMarshal.GetReference(keys)), count);
                float target = Unsafe.As<T, float>(ref key);
                return Scanners.FindFirstGreaterFloat(typed, target);
            }
            if (typeof(T) == typeof(double) && !double.IsNaN(Unsafe.As<T, double>(ref key)))
            {
                ReadOnlySpan<double> typed = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<T, double>(ref MemoryMarshal.GetReference(keys)), count);
                double target = Unsafe.As<T, double>(ref key);
                return Scanners.FindFirstGreaterFloat(typed, target);
            }
            if (typeof(T) == typeof(Utf8String))
            {
                ref Utf8String keysRef = ref Unsafe.As<T, Utf8String>(ref MemoryMarshal.GetReference(keys));
                Utf8String target = Unsafe.As<T, Utf8String>(ref key);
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
        private static int BinaryFindKeys<T>(ReadOnlySpan<T> keys, T key, IComparer<T> comparer)
        {
            int low = 0;
            int high = keys.Length - 1;
            ref T keysRef = ref MemoryMarshal.GetReference(keys);

            while (low <= high)
            {
                int mid = low + ((high - low) >> 1);
                T midKey = Unsafe.Add(ref keysRef, mid);
                int cmp = comparer.Compare(midKey, key);

                if (cmp == 0) return mid;
                if (cmp < 0) low = mid + 1;
                else high = mid - 1;
            }
            return -(low + 1);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int BinaryRoutingKeys<T>(ReadOnlySpan<T> keys, T key, IComparer<T> comparer)
        {
            int low = 0;
            int high = keys.Length - 1;
            ref T keysRef = ref MemoryMarshal.GetReference(keys);

            while (low <= high)
            {
                int mid = low + ((high - low) >> 1);
                T midKey = Unsafe.Add(ref keysRef, mid);
                int cmp = comparer.Compare(midKey, key);

                if (cmp <= 0) low = mid + 1;
                else high = mid - 1;
            }
            return low;
        }
    }
}
