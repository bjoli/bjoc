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
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Bjoml;

// ---------------------------------------------------------------------------
// Fibers on Runtime Async
//
// A bjoroutine is an `async ValueTask<T>` method compiled with Runtime Async:
// the method itself is marked for the runtime to suspend and resume, and there
// is no state machine and no builder. What the runtime owns here is what the
// method cannot do for itself:
//
// - Resuming with the fiber's context. `FiberContext.Current` is a thread
//   static, so every awaiter of this runtime parks an `ActionResume`, which
//   captures the context at the park and installs it around the resume.
// - Spawning. A spawned fiber is a `FiberCore<T>`: a promise and a work item
//   that runs the body and settles from the `ValueTask<T>` it returns.
// - Foreign awaits. `Foreign.Of` wraps a .NET task so that its resume also
//   installs the context.
// ---------------------------------------------------------------------------

/// <summary>
/// What a parked fiber, or any other waiter, is resumed through: run it here,
/// or queue it as the work item it is.
/// </summary>
public interface IResume : IThreadPoolWorkItem
{
    /// <summary>Resume on this thread. The caller owns the inline budget.</summary>
    void Resume();
}

[NonUserCode]
internal static class Resumes
{
    /// <summary>
    /// The resume for a continuation the runtime handed an awaiter of this
    /// runtime. Call it at the park, on the parking thread: it captures the
    /// fiber's context there.
    /// - <paramref name="traceTarget"/> is what the fiber waits on, for the
    ///   fiber trace. Read only when the trace is on.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static IResume Of(Action continuation, object? traceTarget = null) =>
        ActionResume.Rent(continuation, traceTarget);
}

/// <summary>
/// A continuation with the fiber context it was parked under.
/// - Pooled per thread. A resume runs once; it is returned to the pool before
///   the continuation runs, so the continuation may park again at once.
/// - <c>Resume</c> and <c>Execute</c> install the context and restore the
///   thread's own afterwards.
/// </summary>
[NonUserCode]
internal sealed class ActionResume : IResume
{
    private const int MaxCached = 64;
    [ThreadStatic] private static ActionResume? t_free;

    private ActionResume? _next;
    private int _depth;
    private Action? _action;
    private object? _context;

    /// <summary>The fiber's key in the trace. Null while the trace is off.</summary>
    private object? _fiber;

    private ActionResume() { }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ActionResume Rent(Action action, object? traceTarget)
    {
        var r = t_free;
        if (r is null)
        {
            r = new ActionResume();
        }
        else
        {
            t_free = r._next;
            r._next = null;
        }

        r._action = action;
        r._context = FiberContext.Current;
        if (FiberTrace.Enabled) r._fiber = FiberTrace.Parked(traceTarget);
        return r;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Return()
    {
        _action = null;
        _context = null;
        _fiber = null;
        var head = t_free;
        int depth = head is null ? 0 : head._depth;
        if (depth >= MaxCached) return;
        _next = head;
        _depth = depth + 1;
        t_free = this;
    }

    public void Resume()
    {
        var action = _action!;
        var context = _context;
        var fiber = _fiber;
        Return();
        if (FiberTrace.Enabled) Traced(action, context, fiber);
        else Run(action, context);
    }

    public void Execute()
    {
        var action = _action!;
        var context = _context;
        var fiber = _fiber;
        Return();

        Scheduler.InlineDepth = 0;
        try
        {
            if (FiberTrace.Enabled) Traced(action, context, fiber);
            else Run(action, context);
        }
        catch (Exception ex)
        {
            Scheduler.ReportUnhandled(ex);
        }
        finally
        {
            // The fiber has run to its next suspension and this thread is about
            // to go back to the pool, so publish anything it spawned.
            Scheduler.OnWorkItemComplete();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Traced(Action action, object? context, object? fiber)
    {
        FiberTrace.Resumed(fiber);
        var prev = FiberTrace.EnterFiber(fiber);
        try
        {
            Run(action, context);
        }
        finally
        {
            FiberTrace.LeaveFiber(prev);
        }
    }

    /// <summary>The resume as a delegate, for an awaiter outside this runtime.</summary>
    internal Action AsAction() => Resume;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Run(Action action, object? context)
    {
        var prev = FiberContext.Current;
        FiberContext.Current = context;
        try
        {
            action();
        }
        finally
        {
            FiberContext.Current = prev;
        }
    }
}

// ---------------------------------------------------------------------------
// Spawned fibers
// ---------------------------------------------------------------------------

/// <summary>
/// Told when a spawned fiber lands, with its failure if it failed. Runs on the
/// thread the fiber's promise lands on.
/// </summary>
public interface IFiberLanding
{
    void Landed(System.Runtime.ExceptionServices.ExceptionDispatchInfo? error);
}

/// <summary>
/// The promise of a spawned fiber, and the work item that runs its body.
/// - This class runs a <c>Func&lt;Fiber&lt;T&gt;&gt;</c>;
///   <see cref="TaskFiberCore{T}"/> runs a <c>Func&lt;ValueTask&lt;T&gt;&gt;</c>.
/// - The body runs with the context the spawn inherited.
/// - Before the promise lands, the fiber's context is told the fiber ended
///   (<see cref="IFiberContext.FiberEnded"/>), then <see cref="Landing"/> is.
/// </summary>
[NonUserCode]
public class FiberCore<T> : Promise<T>, IThreadPoolWorkItem
{
    /// <summary>
    /// The core whose body is starting on this thread. The builder of the body
    /// takes it (<see cref="TakeSpawning"/>) and completes it directly.
    /// </summary>
    [ThreadStatic] private static FiberCore<T>? t_spawning;

    /// <summary>
    /// Who to tell when this fiber lands, or null for a fiber nobody owns.
    /// Assigned before the core is enqueued, because the fiber can be running
    /// on another thread by the time <c>EnqueueSpawn</c> returns.
    /// </summary>
    internal IFiberLanding? Landing;

    protected override void OnLanded(System.Runtime.ExceptionServices.ExceptionDispatchInfo? error)
    {
        var landing = Landing;
        if (landing is null) return;

        // Cleared before the call so that an owner which completes this promise
        // again from inside Landed cannot be told twice.
        Landing = null;

        try { landing.Landed(error); }
        catch (Exception ex) { Scheduler.ReportUnhandled(ex); }
    }

    /// <summary>
    /// The body until the fiber starts, then the box of its state machine from
    /// the first suspension.
    /// </summary>
    private object? _bodyOrBox;

    /// <summary>The context the fiber starts with, until it ends.</summary>
    private object? _root;

    internal FiberCore(object body, object? inherited)
    {
        _bodyOrBox = body;
        _root = inherited;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static FiberCore<T>? TakeSpawning()
    {
        ref var slot = ref t_spawning;
        var core = slot;
        if (core is not null) slot = null;
        return core;
    }

    /// <summary>Runs the body, and settles from what it returns.</summary>
    private protected virtual void RunBody(object body) => RunFiber((Func<Fiber<T>>)body);

    private void RunFiber(Func<Fiber<T>> body)
    {
        t_spawning = this;
        Fiber<T> fiber;
        try
        {
            fiber = body();
        }
        finally
        {
            t_spawning = null;
        }

        // The body's builder took this core, and completes it.
        if (ReferenceEquals(fiber.Core, this)) return;

        // The body is not itself a bjoroutine, and returned the fiber of a call.
        SettleFrom(fiber);
    }

    private void SettleFrom(Fiber<T> fiber)
    {
        var source = fiber.Core;
        if (source is null)
        {
            BodyEnded();
            TrySetResult(fiber.Result);
            return;
        }

        source.OnCompleted([NonUserCode] () =>
        {
            var outcome = source.Outcome;
            BodyEnded();
            if (outcome.IsError) TrySetException(outcome.Error!);
            else TrySetResult(outcome.Value);
        });
    }

    /// <summary>
    /// The box that resumes this fiber. The first suspension boxes the state
    /// machine. Every suspension captures the current context.
    /// </summary>
    internal IFiberResume GetResumeBox<TStateMachine>(ref TStateMachine stateMachine)
        where TStateMachine : IAsyncStateMachine
    {
        if (_bodyOrBox is FiberStateMachineBox<TStateMachine> existing)
        {
            existing.Context = FiberContext.Current;
            return existing;
        }

        var box = new FiberStateMachineBox<TStateMachine>
        {
            StateMachine = stateMachine,
            Context = FiberContext.Current,
        };
        _bodyOrBox = box;
        return box;
    }

    internal override void BodyEnded()
    {
        var root = _root;
        _root = null;
        if (root is IFiberContext context) context.FiberEnded();
        if (FiberTrace.Enabled) FiberTrace.Ended(this);
    }

    void IThreadPoolWorkItem.Execute()
    {
        var body = _bodyOrBox;

        // Cleared before the body runs: the box takes the same slot, and a
        // long-lived promise must not pin the body.
        _bodyOrBox = null;

        var root = _root;
        var prev = FiberContext.Current;
        bool hasContextChange = !ReferenceEquals(prev, root);
        if (hasContextChange) FiberContext.Current = root;
        var prevFiber = FiberTrace.Enabled ? FiberTrace.EnterFiber(this) : null;

        try
        {
            if (body is not null) RunBody(body);
        }
        catch (Exception e)
        {
            BodyEnded();
            TrySetException(e);
        }
        finally
        {
            if (FiberTrace.Enabled) FiberTrace.LeaveFiber(prevFiber);
            if (hasContextChange) FiberContext.Current = prev;
            Scheduler.OnWorkItemComplete();
        }
    }
}

/// <summary>A spawned fiber whose body is a <c>Func&lt;ValueTask&lt;T&gt;&gt;</c>.</summary>
[NonUserCode]
internal class TaskFiberCore<T> : FiberCore<T>
{
    /// <summary>The body's value task while it is suspended.</summary>
    private ValueTask<T> _pending;

    internal TaskFiberCore(object body, object? inherited) : base(body, inherited) { }

    private protected override void RunBody(object body) => Settle(((Func<ValueTask<T>>)body)());

    /// <summary>
    /// Lands now if the body completed, or when it completes. A callback
    /// rather than an async method: a suspended runtime-async method costs a
    /// task object, the callback only a delegate.
    /// </summary>
    private protected void Settle(ValueTask<T> task)
    {
        if (task.IsCompleted)
        {
            Land(task);
            return;
        }

        _pending = task;
        task.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(LandPending);
    }

    private void LandPending()
    {
        var task = _pending;
        _pending = default;
        Land(task);
    }

    private void Land(ValueTask<T> task)
    {
        T value;
        try
        {
            value = task.GetAwaiter().GetResult();
        }
        catch (Exception e)
        {
            BodyEnded();
            TrySetException(e);
            return;
        }

        BodyEnded();
        TrySetResult(value);
    }
}

/// <summary>
/// A spawned fiber that carries caller state, stored inline and typed, so that
/// a value-tuple state is not boxed. <c>RunBody</c> clears the slot before the
/// body starts, so the promise does not pin the spawn arguments.
/// </summary>
[NonUserCode]
internal sealed class StatefulFiberCore<TState, T> : TaskFiberCore<T>
{
    internal TState SpawnState;

    internal StatefulFiberCore(object body, TState state, object? inherited)
        : base(body, inherited)
    {
        SpawnState = state;
    }

    private protected override void RunBody(object body)
    {
        var state = SpawnState;
        SpawnState = default!;
        Settle(((Func<TState, ValueTask<T>>)body)(state));
    }
}

// ---------------------------------------------------------------------------
// Foreign awaits
// ---------------------------------------------------------------------------

/// <summary>
/// Awaits a .NET task from a fiber.
/// - Emitted around every <c>#:async</c> call as
///   <c>await Bjoml.Foreign.Of(Bjoml.FiberContext.Current, call)</c>. The
///   context is read before the call is made.
/// - Reinstalls that context when the call returns. A runtime method can run
///   a bjoroutine, and one that suspended returns with its own context still
///   installed.
/// - The resume installs the fiber's context, which a .NET awaiter does not.
/// - Never captures a synchronization context.
/// </summary>
[NonUserCode]
public static class Foreign
{
    public static ForeignAwaiter<T> Of<T>(object? context, Task<T> task)
    {
        FiberContext.Current = context;
        return new(new ValueTask<T>(task));
    }

    public static ForeignAwaiter<T> Of<T>(object? context, ValueTask<T> task)
    {
        FiberContext.Current = context;
        return new(task);
    }

    public static ForeignAwaiter Of(object? context, Task task)
    {
        FiberContext.Current = context;
        return new(new ValueTask(task));
    }

    public static ForeignAwaiter Of(object? context, ValueTask task)
    {
        FiberContext.Current = context;
        return new(task);
    }
}

[NonUserCode]
public readonly struct ForeignAwaiter<T> : ICriticalNotifyCompletion, IFiberAwaiter
{
    private readonly ConfiguredValueTaskAwaitable<T>.ConfiguredValueTaskAwaiter _inner;

    internal ForeignAwaiter(ValueTask<T> task) => _inner = task.ConfigureAwait(false).GetAwaiter();

    public ForeignAwaiter<T> GetAwaiter() => this;

    public bool IsCompleted
    {
        get
        {
            bool done = _inner.IsCompleted;
            if (!done && FiberTrace.Enabled) FiberTrace.NoteFrames();
            return done;
        }
    }

    public T GetResult() => _inner.GetResult();

    public void OnCompleted(Action continuation) => UnsafeOnCompleted(continuation);

    public void UnsafeOnCompleted(Action continuation) =>
        _inner.UnsafeOnCompleted(ActionResume.Rent(continuation, null).AsAction());

    // The box installs the fiber's context itself.
    void IFiberAwaiter.ParkFiber(IFiberResume box) => _inner.UnsafeOnCompleted(box.MoveNextAction);
}

[NonUserCode]
public readonly struct ForeignAwaiter : ICriticalNotifyCompletion, IFiberAwaiter
{
    private readonly ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter _inner;

    internal ForeignAwaiter(ValueTask task) => _inner = task.ConfigureAwait(false).GetAwaiter();

    public ForeignAwaiter GetAwaiter() => this;

    public bool IsCompleted
    {
        get
        {
            bool done = _inner.IsCompleted;
            if (!done && FiberTrace.Enabled) FiberTrace.NoteFrames();
            return done;
        }
    }

    public void GetResult() => _inner.GetResult();

    public void OnCompleted(Action continuation) => UnsafeOnCompleted(continuation);

    public void UnsafeOnCompleted(Action continuation) =>
        _inner.UnsafeOnCompleted(ActionResume.Rent(continuation, null).AsAction());

    // The box installs the fiber's context itself.
    void IFiberAwaiter.ParkFiber(IFiberResume box) => _inner.UnsafeOnCompleted(box.MoveNextAction);
}
