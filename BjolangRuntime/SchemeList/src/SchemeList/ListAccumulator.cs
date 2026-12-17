using System.Runtime.CompilerServices;

namespace SchemeList;

/// <summary>
/// The accumulator of a list built front to back by a loop: the first and
/// the last cell of the list so far. A struct, so a loop that builds a list
/// allocates only its cells.
/// </summary>
/// <remarks>
/// <para>
/// A value-returning protocol: <see cref="ListAccumulatorModule.Add{T}"/>
/// returns the accumulator with the item added, and the caller keeps that
/// one. A copy of an older accumulator must not be added to again: it still
/// holds an older last cell, whose cdr the next add would overwrite.
/// </para>
/// <para>
/// The last cell has a null cdr until <see cref="ListAccumulatorModule.ToList{T}"/>
/// sets it to the empty list, as in <see cref="SchemeListBuilder{T}"/>. The
/// cells must not be visible outside the accumulator before then.
/// </para>
/// </remarks>
[NonUserCode]
public readonly struct ListAccumulator<T>
{
    internal readonly Cons<T>? _head;
    internal readonly Cons<T>? _last;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ListAccumulator(Cons<T> head, Cons<T> last)
    {
        _head = head;
        _last = last;
    }
}

/// <summary>
/// The operations of <see cref="ListAccumulator{T}"/>, as static methods
/// that Bjolang code imports.
/// </summary>
[NonUserCode]
public static class ListAccumulatorModule
{
    /// <summary>Returns an accumulator of no items.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ListAccumulator<T> Empty<T>() => default;

    /// <summary>
    /// Returns <paramref name="acc"/> with <paramref name="item"/> added at
    /// the end. Links the new cell from the last one.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ListAccumulator<T> Add<T>(ListAccumulator<T> acc, T item)
    {
        var node = new Cons<T>(item);
        var last = acc._last;
        if (last is null)
        {
            return new ListAccumulator<T>(node, node);
        }
        last.SetCdr(node);
        return new ListAccumulator<T>(acc._head!, node);
    }

    /// <summary>
    /// Returns the list of the items added, in order. Ends the last cell with
    /// the empty list. The accumulator must not be added to after this.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static SchemeList<T> ToList<T>(ListAccumulator<T> acc)
    {
        var last = acc._last;
        if (last is null)
        {
            return SchemeList<T>.Empty;
        }
        last.SetCdr(SchemeList<T>.Empty);
        return acc._head!;
    }
}
