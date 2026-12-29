using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Bjolang.Runtime.OrderedTrees;

[NonUserCode]
public static class Scanners
{
    // Generic linear scan fallback
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int LinearScanGreaterOrEqual<T>(ReadOnlySpan<T> keys, T target) where T : unmanaged, IComparisonOperators<T, T, bool>
    {
        ref T first = ref MemoryMarshal.GetReference(keys);
        int len = keys.Length;
        for (var i = 0; i < len; i++)
        {
            if (Unsafe.Add(ref first, i) >= target) return i;
        }
        return len;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int LinearScanGreater<T>(ReadOnlySpan<T> keys, T target) where T : unmanaged, IComparisonOperators<T, T, bool>
    {
        ref T first = ref MemoryMarshal.GetReference(keys);
        int len = keys.Length;
        for (var i = 0; i < len; i++)
        {
            if (Unsafe.Add(ref first, i) > target) return i;
        }
        return len;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ScanAvx2GreaterOrEqual<T>(ReadOnlySpan<T> keys, T target) where T : unmanaged, IComparisonOperators<T, T, bool>
    {
        var vTarget = Vector256.Create(target);
        ref T first = ref MemoryMarshal.GetReference(keys);
        var i = 0;
        var len = keys.Length;
        int step = Vector256<T>.Count;

        for (; i <= len - step; i += step)
        {
            var vData = Vector256.LoadUnsafe(ref first, (nuint)i);
            var mask = Vector256.GreaterThanOrEqual(vData, vTarget);
            uint m = mask.ExtractMostSignificantBits();

            if (m != 0)
            {
                return i + BitOperations.TrailingZeroCount(m);
            }
        }
        for (; i < len; i++)
        {
            if (Unsafe.Add(ref first, i) >= target) return i;
        }
        return len;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ScanAvx512GreaterOrEqual<T>(ReadOnlySpan<T> keys, T target) where T : unmanaged, IComparisonOperators<T, T, bool>
    {
        var vTarget = Vector512.Create(target);
        ref T first = ref MemoryMarshal.GetReference(keys);
        var i = 0;
        var len = keys.Length;
        int step = Vector512<T>.Count;

        for (; i <= len - step; i += step)
        {
            var vData = Vector512.LoadUnsafe(ref first, (nuint)i);
            var mask = Vector512.GreaterThanOrEqual(vData, vTarget);

            if (mask != Vector512<T>.Zero)
            {
                uint m = (uint)mask.ExtractMostSignificantBits();
                return i + BitOperations.TrailingZeroCount(m);
            }
        }
        for (; i < len; i++)
        {
            if (Unsafe.Add(ref first, i) >= target) return i;
        }
        return len;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ScanAvx2Greater<T>(ReadOnlySpan<T> keys, T target) where T : unmanaged, IComparisonOperators<T, T, bool>
    {
        var vTarget = Vector256.Create(target);
        ref T first = ref MemoryMarshal.GetReference(keys);
        var i = 0;
        var len = keys.Length;
        int step = Vector256<T>.Count;

        for (; i <= len - step; i += step)
        {
            var vData = Vector256.LoadUnsafe(ref first, (nuint)i);
            var mask = Vector256.GreaterThan(vData, vTarget);
            uint m = mask.ExtractMostSignificantBits();

            if (m != 0)
            {
                return i + BitOperations.TrailingZeroCount(m);
            }
        }
        for (; i < len; i++)
        {
            if (Unsafe.Add(ref first, i) > target) return i;
        }
        return len;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ScanAvx512Greater<T>(ReadOnlySpan<T> keys, T target) where T : unmanaged, IComparisonOperators<T, T, bool>
    {
        var vTarget = Vector512.Create(target);
        ref T first = ref MemoryMarshal.GetReference(keys);
        var i = 0;
        var len = keys.Length;
        int step = Vector512<T>.Count;

        for (; i <= len - step; i += step)
        {
            var vData = Vector512.LoadUnsafe(ref first, (nuint)i);
            var mask = Vector512.GreaterThan(vData, vTarget);

            if (mask != Vector512<T>.Zero)
            {
                uint m = (uint)mask.ExtractMostSignificantBits();
                return i + BitOperations.TrailingZeroCount(m);
            }
        }
        for (; i < len; i++)
        {
            if (Unsafe.Add(ref first, i) > target) return i;
        }
        return len;
    }

    // Public API for Integer types
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int FindFirstGreaterOrEqualInt<T>(ReadOnlySpan<T> keys, T target) where T : unmanaged, IComparisonOperators<T, T, bool>
    {
        if (!Vector256.IsHardwareAccelerated || keys.Length < Vector256<T>.Count)
            return LinearScanGreaterOrEqual(keys, target);

        return Vector512.IsHardwareAccelerated
            ? ScanAvx512GreaterOrEqual(keys, target)
            : ScanAvx2GreaterOrEqual(keys, target);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int FindFirstGreaterInt<T>(ReadOnlySpan<T> keys, T target) where T : unmanaged, IComparisonOperators<T, T, bool>
    {
        if (!Vector256.IsHardwareAccelerated || keys.Length < Vector256<T>.Count)
            return LinearScanGreater(keys, target);

        return Vector512.IsHardwareAccelerated
            ? ScanAvx512Greater(keys, target)
            : ScanAvx2Greater(keys, target);
    }

    // Public API for Float/Double
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int FindFirstGreaterOrEqualFloat<T>(ReadOnlySpan<T> keys, T target) where T : unmanaged, IComparisonOperators<T, T, bool>
    {
        if (!Vector256.IsHardwareAccelerated || keys.Length < Vector256<T>.Count)
            return LinearScanGreaterOrEqual(keys, target);

        return Vector512.IsHardwareAccelerated
            ? ScanAvx512GreaterOrEqual(keys, target)
            : ScanAvx2GreaterOrEqual(keys, target);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int FindFirstGreaterFloat<T>(ReadOnlySpan<T> keys, T target) where T : unmanaged, IComparisonOperators<T, T, bool>
    {
        if (!Vector256.IsHardwareAccelerated || keys.Length < Vector256<T>.Count)
            return LinearScanGreater(keys, target);

        return Vector512.IsHardwareAccelerated
            ? ScanAvx512Greater(keys, target)
            : ScanAvx2Greater(keys, target);
    }
}
