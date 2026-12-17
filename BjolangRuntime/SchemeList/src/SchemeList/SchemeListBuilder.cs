using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace SchemeList;

/// <summary>
/// A mutable builder for constructing <see cref="SchemeList{T}"/> instances efficiently from front to back
/// by mutating the tail cons cell until converted.
/// </summary>
/// <typeparam name="T">The type of elements in the list.</typeparam>
/// <remarks>
/// The last cell has a null cdr until <see cref="ToSchemeList"/> sets it to the
/// empty list. Each <see cref="Add"/> thus writes one reference less than
/// with the empty list in the cdr: a null store needs no GC write barrier.
/// It also does not read <c>Nil&lt;T&gt;.Instance</c>, which in shared generic
/// code needs a runtime type lookup.
/// </remarks>
[NonUserCode]
public sealed class SchemeListBuilder<T> : IEnumerable<T>, IReadOnlyCollection<T>
{
    private Cons<T>? _head;
    private Cons<T>? _tail;
    private int _count;

    /// <summary>
    /// Initializes a new empty instance of <see cref="SchemeListBuilder{T}"/>.
    /// </summary>
    public SchemeListBuilder()
    {
    }

    /// <summary>
    /// Initializes a new instance of <see cref="SchemeListBuilder{T}"/> populated with items from the specified collection.
    /// </summary>
    public SchemeListBuilder(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        AddRange(items);
    }

    /// <summary>
    /// Gets the number of elements contained in the builder.
    /// </summary>
    public int Count => _count;

    /// <summary>
    /// Returns true if the builder contains no elements.
    /// </summary>
    public bool IsEmpty => Count == 0;

    /// <summary>
    /// Adds an element to the end of the list being built.
    /// Mutates the last pair so that the list is constructed front-to-back in O(1) time per item.
    /// </summary>
    /// <param name="item">The element to add.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(T item)
    {
        var node = new Cons<T>(item);
        if (_head is null)
        {
            _head = node;
            _tail = node;
        }
        else
        {
            _tail!._cdr = node;
            _tail = node;
        }
        _count++;
    }

    /// <summary>
    /// Adds the elements of the specified span to the end of the list being built.
    /// </summary>
    /// <param name="items">The span of elements to add.</param>
    public void AddRange(ReadOnlySpan<T> items)
    {
        for (int i = 0; i < items.Length; i++)
        {
            Add(items[i]);
        }
    }

    /// <summary>
    /// Adds the elements of the specified sequence to the end of the list being built.
    /// </summary>
    /// <param name="items">The collection of elements to add.</param>
    public void AddRange(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        if (items is T[] array)
        {
            AddRange(array.AsSpan());
            return;
        }
        if (items is List<T> list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                Add(list[i]);
            }
            return;
        }

        foreach (var item in items)
        {
            Add(item);
        }
    }

    /// <summary>
    /// Returns the elements added so far as an immutable <see cref="SchemeList{T}"/>.
    /// Empties the builder: the list keeps its cells, and the builder starts a new list.
    /// </summary>
    /// <returns>The resulting <see cref="SchemeList{T}"/>.</returns>
    public SchemeList<T> ToSchemeList()
    {
        if (_head is null)
        {
            return SchemeList<T>.Empty;
        }

        _tail!._cdr = SchemeList<T>.Empty;
        var result = _head;
        _head = null;
        _tail = null;
        _count = 0;
        return result;
    }

    /// <summary>
    /// Removes all elements from the builder.
    /// </summary>
    public void Clear()
    {
        _head = null;
        _tail = null;
        _count = 0;
    }

    /// <summary>
    /// Returns an enumerator that iterates through the builder.
    /// </summary>
    public IEnumerator<T> GetEnumerator()
    {
        // The cells do not end in the empty list yet, so the walk reads the
        // fields and stops at the null cdr of the last cell.
        SchemeList<T>? current = _head;
        while (current is not null)
        {
            yield return current._car;
            current = current._cdr;
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
