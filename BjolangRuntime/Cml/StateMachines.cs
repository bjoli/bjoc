/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at http://mozilla.org/MPL/2.0/.
 *
 * As a special exception to the Mozilla Public License, version 2.0, if you
 * compile your application source code and portions of this software are
 * embedded into the generated object code or executable form as a normal
 * consequence of the compilation process (such as inline functions,
 * templates, generics, or macros), you may redistribute such embedded portions
 * in such object code or executable form without complying with the source code
 * availability requirements or notice obligations of Section 3 of the MPL 2.0.
 */

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Bjoml;

// ---------------------------------------------------------------------------
// Bjoroutines as state machines
//
// A method that returns `Fiber<T>` is compiled to a state machine with
// `FiberMethodBuilder<T>` as its builder.
//
// - A call that completes without suspending allocates nothing: the result is
//   in the `Fiber<T>`.
// - A call that suspends has one object, its `CalledFiber`: the promise its
//   caller waits on and the box of its state machine. The object is pooled.
// - The body of a spawned fiber completes the spawn's `FiberCore<T>`, and has
//   a separate box.
// - The awaiters of this runtime take the box itself (`IFiberAwaiter`). Any
//   other awaiter takes a delegate, made at the await.
// - The types here are hidden from the text of a stack trace, which then has
//   one line per bjoroutine.
// ---------------------------------------------------------------------------

/// <summary>The box of a suspended state machine, which resumes with its own context.</summary>
public interface IFiberResume : IResume
{
    /// <summary>The resume as a delegate, made at each call.</summary>
    Action MoveNextAction { get; }
}

/// <summary>
/// An awaiter that takes the box of the fiber that awaits it. Public because
/// compiled code calls <see cref="FiberMethodBuilder{T}.AwaitFiber"/>.
/// </summary>
public interface IFiberAwaiter
{
    void ParkFiber(IFiberResume box);
}

/// <summary>Resumes a boxed state machine, for both kinds of box.</summary>
[NonUserCode]
[StackTraceHidden]
internal static class FiberResume
{
    /// <summary>
    /// Resumes with <paramref name="context"/> installed, and restores the
    /// thread's own context: the thread may be inside another fiber.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Run<TStateMachine>(ref TStateMachine stateMachine, object? context)
        where TStateMachine : IAsyncStateMachine
    {
        var prev = FiberContext.Current;
        FiberContext.Current = context;
        try
        {
            stateMachine.MoveNext();
        }
        finally
        {
            FiberContext.Current = prev;
        }
    }

    /// <summary>Resumes as a work item of the scheduler.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Execute<TStateMachine>(ref TStateMachine stateMachine, object? context)
        where TStateMachine : IAsyncStateMachine
    {
        Scheduler.InlineDepth = 0;
        try
        {
            Run(ref stateMachine, context);
        }
        catch (Exception ex)
        {
            // MoveNext passes the body's exceptions to SetException, so this is
            // a failure of the state machine itself.
            Scheduler.ReportUnhandled(ex);
        }
        finally
        {
            Scheduler.OnWorkItemComplete();
        }
    }
}

/// <summary>
/// The state machine of a suspended spawned fiber. Made at the first
/// suspension. <c>MoveNext</c> then runs on this copy.
/// </summary>
[NonUserCode]
[StackTraceHidden]
internal sealed class FiberStateMachineBox<TStateMachine> : IFiberResume
    where TStateMachine : IAsyncStateMachine
{
    public TStateMachine StateMachine = default!;

    /// <summary>The fiber's context, captured at every suspension.</summary>
    public object? Context;

    public Action MoveNextAction => Resume;

    public void Resume()
    {
        if (FiberTrace.Enabled) FiberTrace.Resumed(this);
        FiberResume.Run(ref StateMachine, Context);
    }

    public void Execute()
    {
        if (FiberTrace.Enabled) FiberTrace.Resumed(this);
        FiberResume.Execute(ref StateMachine, Context);
    }
}

/// <summary>
/// A suspended call of a bjoroutine: its promise and its state machine.
///
/// Pooled per thread. <see cref="FiberAwaiter{T}.GetResult"/> returns it to the
/// pool after it reads the outcome, which is safe because:
/// - Compiled code awaits a call once and reads it once. A promise read in any
///   other way is not released.
/// - The outcome is readable only after the call has ended, so no awaiter holds
///   the box as a resume.
/// - The completing thread touches only <c>_drained</c> and a virtual method
///   without a body after it publishes the outcome.
/// </summary>
[NonUserCode]
[StackTraceHidden]
internal sealed class CalledFiber<TStateMachine, T> : Promise<T>, IFiberResume
    where TStateMachine : IAsyncStateMachine
{
    private const int MaxCached = 16;

    [ThreadStatic] private static CalledFiber<TStateMachine, T>? t_free;

    /// <summary>The number of boxes on the free list from this one down.</summary>
    private int _freeDepth;

    public TStateMachine StateMachine = default!;

    /// <summary>
    /// The fiber's context, captured at every suspension. On the free list,
    /// the next box.
    /// </summary>
    public object? Context;

    private CalledFiber() { }

    internal static CalledFiber<TStateMachine, T> Rent()
    {
        ref var free = ref t_free;
        var box = free;
        if (box is null) return new CalledFiber<TStateMachine, T>();
        free = Unsafe.As<CalledFiber<TStateMachine, T>?>(box.Context);
        box.Context = null;
        return box;
    }

    internal override void ReleaseAfterRead()
    {
        StateMachine = default!;
        Context = null;
        ResetForReuse();

        ref var free = ref t_free;
        var head = free;
        int depth = head is null ? 0 : head._freeDepth;
        if (depth >= MaxCached) return;
        Context = head;
        _freeDepth = depth + 1;
        free = this;
    }

    public Action MoveNextAction => Resume;

    public void Resume()
    {
        if (FiberTrace.Enabled) FiberTrace.Resumed(this);
        FiberResume.Run(ref StateMachine, Context);
    }

    public void Execute()
    {
        if (FiberTrace.Enabled) FiberTrace.Resumed(this);
        FiberResume.Execute(ref StateMachine, Context);
    }
}

/// <summary>
/// The return type of a bjoroutine. Not a value of the language: a spawn hands
/// out a <see cref="Promise{T}"/>.
/// - <see cref="Core"/> is null for a call that completed without suspending,
///   and the value is <see cref="Result"/>.
/// - <c>default</c> is a call that returned <c>default</c>.
/// - Await it at most once.
/// </summary>
[AsyncMethodBuilder(typeof(FiberMethodBuilder<>))]
[NonUserCode]
public readonly struct Fiber<T>
{
    internal readonly Promise<T>? Core;
    internal readonly T Result;

    internal Fiber(Promise<T> core)
    {
        Core = core;
        Result = default!;
    }

    public Fiber(T result)
    {
        Core = null;
        Result = result;
    }

    public FiberAwaiter<T> GetAwaiter() => new(Core, Result);
}

/// <summary>Awaits the result, or the promise of a call that suspended.</summary>
[NonUserCode]
[StackTraceHidden]
public readonly struct FiberAwaiter<T> : ICriticalNotifyCompletion, IFiberAwaiter, ITraceAwaiter
{
    private readonly Promise<T>? _p;
    private readonly T _result;

    object? ITraceAwaiter.TraceTarget => _p;

    internal FiberAwaiter(Promise<T>? p, T result)
    {
        _p = p;
        _result = result;
    }

    public bool IsCompleted => _p is null || _p.IsCompleted;

    /// <summary>The result. Call it once: it releases the call's box.</summary>
    public T GetResult()
    {
        if (_p is null) return _result;
        var outcome = _p.Outcome;
        _p.ReleaseAfterRead();
        return outcome.Unwrap();
    }

    public void OnCompleted(Action continuation) => UnsafeOnCompleted(continuation);

    public void UnsafeOnCompleted(Action continuation)
    {
        if (_p is null) continuation();
        else _p.OnCompleted(Resumes.Of(continuation));
    }

    void IFiberAwaiter.ParkFiber(IFiberResume box)
    {
        if (_p is null) box.Resume();
        else _p.OnCompleted(box);
    }
}

/// <summary>The builder of a bjoroutine's state machine.</summary>
[NonUserCode]
[StackTraceHidden]
public struct FiberMethodBuilder<T>
{
    /// <summary>
    /// Null until the call suspends, then its <see cref="CalledFiber{TStateMachine, T}"/>.
    /// From the start, the <see cref="FiberCore{T}"/> of a spawned fiber.
    /// </summary>
    private Promise<T>? _core;

    /// <summary>The value of a call that completed without suspending.</summary>
    private T _result;

    public static FiberMethodBuilder<T> Create()
    {
        var b = default(FiberMethodBuilder<T>);
        b._core = FiberCore<T>.TakeSpawning();
        return b;
    }

    public readonly Fiber<T> Task => _core is null ? new Fiber<T>(_result) : new Fiber<T>(_core);

    /// <summary>
    /// Runs the body on the caller's thread with the caller's context, and
    /// restores that context: a body that suspended returns here with its own.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Start<TStateMachine>(ref TStateMachine stateMachine)
        where TStateMachine : IAsyncStateMachine
    {
        var caller = FiberContext.Current;
        try
        {
            stateMachine.MoveNext();
        }
        finally
        {
            FiberContext.Current = caller;
        }
    }

    public void SetStateMachine(IAsyncStateMachine stateMachine) { }

    public void SetResult(T result)
    {
        var core = _core;
        if (core is null)
        {
            _result = result;
            return;
        }

        core.BodyEnded();
        core.TrySetResult(result);
    }

    /// <summary>Makes a promise for a call that fails before it suspends.</summary>
    public void SetException(Exception exception)
    {
        var core = _core ??= new Promise<T>();
        core.BodyEnded();
        core.TrySetException(exception);
    }

    public void AwaitOnCompleted<TAwaiter, TStateMachine>(
        ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : INotifyCompletion
        where TStateMachine : IAsyncStateMachine
    {
        var box = GetResumeBox(ref stateMachine);
        if (FiberTrace.Enabled) FiberTrace.Parked(box, ref awaiter, ref stateMachine);
        if (awaiter is IFiberAwaiter)
            ((IFiberAwaiter)awaiter).ParkFiber(box);
        else
            awaiter.OnCompleted(box.MoveNextAction);
    }

    /// <summary>
    /// Parks the fiber on <paramref name="awaiter"/>. The type test and the cast
    /// allocate nothing in optimized code, where the JIT knows the type in each
    /// instantiation. Unoptimized code boxes the awaiter.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(
        ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : ICriticalNotifyCompletion
        where TStateMachine : IAsyncStateMachine
    {
        var box = GetResumeBox(ref stateMachine);
        if (FiberTrace.Enabled) FiberTrace.Parked(box, ref awaiter, ref stateMachine);
        if (awaiter is IFiberAwaiter)
            ((IFiberAwaiter)awaiter).ParkFiber(box);
        else
            awaiter.UnsafeOnCompleted(box.MoveNextAction);
    }

    /// <summary>
    /// <see cref="AwaitUnsafeOnCompleted"/> for an awaiter known to be an
    /// <see cref="IFiberAwaiter"/>. The constrained call boxes nothing in
    /// unoptimized code either.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AwaitFiber<TAwaiter, TStateMachine>(
        ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : IFiberAwaiter
        where TStateMachine : IAsyncStateMachine
    {
        var box = GetResumeBox(ref stateMachine);
        if (FiberTrace.Enabled) FiberTrace.Parked(box, ref awaiter, ref stateMachine);
        awaiter.ParkFiber(box);
    }

    /// <summary>
    /// The box that resumes the fiber, with the current context captured.
    ///
    /// This builder is a field of <paramref name="stateMachine"/>. The first
    /// suspension stores the new box in <see cref="_core"/> before it copies the
    /// state machine, so that both copies refer to the promise.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private IFiberResume GetResumeBox<TStateMachine>(ref TStateMachine stateMachine)
        where TStateMachine : IAsyncStateMachine
    {
        var current = _core;

        if (current is null)
        {
            var called = CalledFiber<TStateMachine, T>.Rent();
            called.Context = FiberContext.Current;
            _core = called;
            called.StateMachine = stateMachine;
            return called;
        }

        if (current is CalledFiber<TStateMachine, T> existing)
        {
            existing.Context = FiberContext.Current;
            return existing;
        }

        return Unsafe.As<FiberCore<T>>(current).GetResumeBox(ref stateMachine);
    }
}
