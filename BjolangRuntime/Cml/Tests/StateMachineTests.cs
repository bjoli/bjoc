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
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using static Bjoml.Tests.Harness;

namespace Bjoml.Tests;

/// <summary>
/// Bjoroutines compiled to state machines. An <c>async Fiber&lt;T&gt;</c> method
/// is one; an <c>async ValueTask&lt;T&gt;</c> method is not.
/// </summary>
public static class StateMachineTests
{
    public static void RunAll()
    {
        Section("State machine calls");
        Run("a call that does not suspend allocates nothing", CompletedCallAllocatesNothing);
        Run("a call that suspends returns its value", () => AssertEqual(42, RunMain(AddsAcrossSuspension), "value"));
        Run("suspended calls reuse their boxes", SuspendedCallsArePooled);
        Run("a failure before the first suspension reaches the caller", () => Fails(ThrowsAtOnce));
        Run("a failure after a suspension reaches the caller", () => Fails(ThrowsLater));
        Run("a deep chain of suspended calls returns", () => AssertEqual(500, RunMain(() => Deep(500)), "depth"));
        Run("many concurrent calls each get their own value", ConcurrentCalls);

        Section("State machine context");
        Run("a callee's context ends when it returns or suspends", CalleeContext);
        Run("the context survives a suspension", ContextSurvives);
        Run("a .NET task resumes with the fiber's context", ForeignTask);
        Run("an AsyncLocal does not survive a channel await", AsyncLocalAcrossChannel);
        Run("an AsyncLocal does not survive a .NET task", AsyncLocalAcrossTask);

        Section("State machine spawns");
        Run("a spawned fiber returns its value", SpawnReturns);
        Run("a spawned fiber's failure is raised at the join", SpawnFails);
        Run("a body that is not async still lands", SpawnPlainBody);
        Run("a spawn inside a spawned body gets its own core", NestedSpawns);
        Run("a spawned fiber ping-pongs over channels", PingPong);

        Section("State machine scopes");
        Run("main waits for the fibers it spawned", MainWaits);
        Run("main's failure is raised after its scope closes", MainFails);
        Run("a main with another result exits with 0", MainUnit);
        Run("LiftFiber returns the value and raises through the fiber", Lifted);
        Run("ports made from state machines read and write", Ports);
    }

    private static readonly AsyncLocal<string?> s_ambient = new();

    /// The value of <see cref="s_ambient"/> after an await, and whether the
    /// fiber was resumed on another thread than it set it on.
    private static async Fiber<(string? Seen, bool Moved)> SetsAmbient(Channel<int> ch)
    {
        s_ambient.Value = "set in the fiber";
        int thread = Environment.CurrentManagedThreadId;
        await ch.Receive();
        return (s_ambient.Value, Environment.CurrentManagedThreadId != thread);
    }

    /// <summary>
    /// The runtime does not flow an ExecutionContext. Only a fiber that was
    /// resumed on another thread shows it, so the test repeats until one is.
    /// </summary>
    private static void AsyncLocalAcrossChannel()
    {
        int moved = 0;
        for (int i = 0; i < 200 && moved < 5; i++)
        {
            var ch = new Channel<int>();
            var p = Bjo.SpawnFiber(() => SetsAmbient(ch));
            Thread.Sleep(1);
            var sender = new Thread(() => Cml.Sync(new ChannelSendEvent<int>(ch, 1), _ => { }));
            sender.UnsafeStart();
            sender.Join();
            var (seen, other) = Join(p);
            if (!other) continue;
            moved++;
            AssertEqual(null, seen, "the AsyncLocal after the await");
        }
        Assert(moved > 0, "no fiber was resumed on another thread");
    }

    private static async Fiber<string?> SetsAmbientBeforeTask()
    {
        s_ambient.Value = "set in the fiber";
        await Task.Yield();
        return s_ambient.Value;
    }

    private static void AsyncLocalAcrossTask() =>
        AssertEqual(null, Join(Bjo.SpawnFiber(() => SetsAmbientBeforeTask())), "the AsyncLocal after the task");

    private static T RunMain<T>(Func<Fiber<T>> body) => Bjo.RunFiberToCompletion(body);

    private static T Join<T>(Promise<T> p) => Bjo.RunFiberToCompletion(async Fiber<T> () => await p);

    /// Suspends, and is resumed by a pool thread.
    private static async Fiber<int> Later(int v)
    {
        var ch = new Channel<int>();
        ThreadPool.UnsafeQueueUserWorkItem(_ => Cml.Sync(new ChannelSendEvent<int>(ch, v), _ => { }), null);
        return await ch.Receive();
    }

    private static async Fiber<int> Now(int v) => v;

    private static async Fiber<int> AddsAcrossSuspension()
    {
        int a = await Later(20);
        int b = await Now(2);
        return a + b + await Later(20);
    }

    private static void CompletedCallAllocatesNothing()
    {
        long bytes = RunMain(async Fiber<long> () =>
        {
            int sum = 0;
            for (int i = 0; i < 10_000; i++) sum += await Now(i);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10_000; i++) sum += await Now(i);
            long after = GC.GetAllocatedBytesForCurrentThread();
            GC.KeepAlive(sum);
            return after - before;
        });
        Assert(bytes < 1000, $"{bytes} bytes for 10,000 calls");
    }

    private static async Fiber<int> Receives(Channel<int> ch) => await ch.Receive();

    private static void SuspendedCallsArePooled()
    {
        var ch = new Channel<int>();
        var ack = new Channel<int>();
        const int rounds = 20_000;

        async Fiber<int> Consumer()
        {
            int sum = 0;
            for (int i = 0; i < rounds; i++) { sum += await Receives(ch); await ack.Send(i); }
            return sum;
        }
        async Fiber<int> Producer()
        {
            for (int i = 0; i < rounds; i++) { await ch.Send(1); await Receives(ack); }
            return 0;
        }

        // Unoptimized code boxes each awaiter, so repeat until the JIT has
        // optimized the state machines.
        double perRound = double.MaxValue;
        for (int i = 0; i < 200 && perRound >= 10; i++)
        {
            long before = GC.GetTotalAllocatedBytes(true);
            Round();
            perRound = (GC.GetTotalAllocatedBytes(true) - before) / (double)rounds;
        }
        Assert(perRound < 10, $"{perRound:F1} bytes a round");

        void Round()
        {
            var c = Bjo.SpawnFiber(Consumer);
            var p = Bjo.SpawnFiber(Producer);
            AssertEqual(rounds, Join(c), "received");
            Join(p);
        }
    }

    private static async Fiber<int> ThrowsAtOnce() => throw new InvalidOperationException("boom");

    private static async Fiber<int> ThrowsLater()
    {
        await Later(1);
        throw new InvalidOperationException("boom");
    }

    private static void Fails(Func<Fiber<int>> body)
    {
        AssertEqual("boom", RunMain(async Fiber<string> () =>
        {
            try { await body(); return "no failure"; }
            catch (InvalidOperationException e) { return e.Message; }
        }), "caught in the caller");
        try { RunMain(body); }
        catch (InvalidOperationException) { return; }
        throw new AssertionException("the failure was lost");
    }

    private static async Fiber<int> Deep(int n) => n == 0 ? await Later(0) : 1 + await Deep(n - 1);

    private static void ConcurrentCalls()
    {
        const int fibers = 2_000;
        var all = new Promise<int>[fibers];
        for (int i = 0; i < fibers; i++)
        {
            int n = i;
            all[i] = Bjo.SpawnFiber(async Fiber<int> () =>
            {
                int sum = 0;
                for (int k = 0; k < 20; k++) sum += await Later(n + k);
                return sum;
            });
        }
        for (int i = 0; i < fibers; i++) AssertEqual(20 * i + 190, Join(all[i]), $"fiber {i}");
    }

    private static async Fiber<int> Installs(object context, bool suspend)
    {
        FiberContext.Current = context;
        if (suspend) await Later(1);
        Assert(ReferenceEquals(FiberContext.Current, context), "the callee lost its context");
        return 1;
    }

    private static void CalleeContext()
    {
        var saved = FiberContext.Current;
        RunMain(async Fiber<int> () =>
        {
            object mine = new();
            FiberContext.Current = mine;
            await Installs(new object(), suspend: false);
            Assert(ReferenceEquals(FiberContext.Current, mine), "after a completed call");
            await Installs(new object(), suspend: true);
            Assert(ReferenceEquals(FiberContext.Current, mine), "after a suspended call");
            return 0;
        });
        Assert(ReferenceEquals(FiberContext.Current, saved), "the calling thread's context");
    }

    private static void ContextSurvives()
    {
        RunMain(async Fiber<int> () =>
        {
            object mine = new();
            FiberContext.Current = mine;
            for (int i = 0; i < 200; i++)
            {
                await Later(i);
                Assert(ReferenceEquals(FiberContext.Current, mine), $"suspension {i}");
            }
            return 0;
        });
    }

    private static void ForeignTask()
    {
        RunMain(async Fiber<int> () =>
        {
            object mine = new();
            FiberContext.Current = mine;
            await Foreign.Of(FiberContext.Current, Task.Delay(5));
            Assert(ReferenceEquals(FiberContext.Current, mine), "after Task.Delay");
            int v = await Foreign.Of(FiberContext.Current, Task.Run(() => 3));
            Assert(ReferenceEquals(FiberContext.Current, mine), "after Task.Run");
            return v;
        });
    }

    private static void SpawnReturns()
    {
        AssertEqual(5, Join(Bjo.SpawnFiber(() => Now(5))), "without a suspension");
        AssertEqual(6, Join(Bjo.SpawnFiber(() => Later(6))), "with a suspension");
    }

    private static void SpawnFails()
    {
        foreach (var body in new Func<Fiber<int>>[] { ThrowsAtOnce, ThrowsLater })
        {
            var p = Bjo.SpawnFiber(body);
            try { Join(p); }
            catch (InvalidOperationException e) when (e.Message == "boom") { continue; }
            throw new AssertionException("the failure was lost");
        }
    }

    private static void SpawnPlainBody()
    {
        AssertEqual(8, Join(Bjo.SpawnFiber(() => new Fiber<int>(8))), "a value");
        var p = Bjo.SpawnFiber<int>(() => throw new InvalidOperationException("boom"));
        try { Join(p); }
        catch (InvalidOperationException) { return; }
        throw new AssertionException("the failure was lost");
    }

    private static void NestedSpawns()
    {
        // The first call of each body has the same result type as the spawn.
        int total = Join(Bjo.SpawnFiber(async Fiber<int> () =>
        {
            var inner = Bjo.SpawnFiber(async Fiber<int> () => await Now(1) + await Later(10));
            return await Now(100) + await inner + await Later(1000);
        }));
        AssertEqual(1111, total, "the sum");
    }

    private static void PingPong()
    {
        var a = new Channel<int>();
        var b = new Channel<int>();
        const int rounds = 5_000;
        var ping = Bjo.SpawnFiber(async Fiber<int> () =>
        {
            int sum = 0;
            for (int i = 0; i < rounds; i++) { await a.Send(i); sum += await b.Receive() - i; }
            return sum;
        });
        var pong = Bjo.SpawnFiber(async Fiber<int> () =>
        {
            for (int i = 0; i < rounds; i++) await b.Send(await a.Receive() + 1);
            return 0;
        });
        AssertEqual(rounds, Join(ping), "the sum of the increments");
        Join(pong);
    }

    private static void MainWaits()
    {
        int landed = 0;
        int code = RunMain(() => global::BjolangRuntime.RunMainBjoroutine(async Fiber<int> () =>
        {
            for (int i = 0; i < 10; i++)
                global::BjolangRuntime.ScopeSpawnUnitFiber(async Fiber<int> () =>
                {
                    await Later(1);
                    return Interlocked.Increment(ref landed);
                });
            global::BjolangRuntime.ScopeSpawnIgnoredFiber(async Fiber<int> () =>
            {
                await Later(1);
                return Interlocked.Increment(ref landed);
            });
            var joined = global::BjolangRuntime.ScopeSpawnFiber(() => Later(7));
            return await joined;
        }));
        AssertEqual(7, code, "main's result");
        AssertEqual(11, Volatile.Read(ref landed), "fibers that ended before main did");
    }

    private static void MainFails()
    {
        try
        {
            RunMain(() => global::BjolangRuntime.RunMainBjoroutine(ThrowsLater));
        }
        catch (InvalidOperationException e) when (e.Message == "boom") { return; }
        throw new AssertionException("the failure was lost");
    }

    private static void MainUnit() =>
        AssertEqual(0, RunMain(() => global::BjolangRuntime.RunMainBjoroutineUnit(() => Later(9))), "exit code");

    private static void Lifted()
    {
        AssertEqual(6, RunMain(() => Bjolang.Runtime.Colour.LiftFiber<int, int, int>((a, b) => a * b)(2, 3)), "value");
        var failing = Bjolang.Runtime.Colour.LiftFiber<int>(() => throw new InvalidOperationException("boom"));
        var fiber = failing();
        AssertEqual("boom", RunMain(async Fiber<string> () =>
        {
            try { await fiber; return "no failure"; }
            catch (InvalidOperationException e) { return e.Message; }
        }), "raised at the await");
    }

    private static void Ports()
    {
        int left = 3;
        var input = Bjolang.Runtime.FnPorts.InputStream(
            async Fiber<global::BjolangRuntime.Option<byte[]>> () =>
            {
                if (left == 0) return default;
                await Later(1);
                return new global::BjolangRuntime.Option<byte[]>(new[] { (byte)left-- });
            },
            () => default);
        AssertEqual("3,2,1", string.Join(",", new[] { input.ReadByte(), input.ReadByte(), input.ReadByte() }), "bytes");
        AssertEqual(-1, input.ReadByte(), "the end");

        var written = new MemoryStream();
        int closed = 0;
        var output = Bjolang.Runtime.FnPorts.OutputStream(
            async Fiber<Unit> (byte[] bytes) => { await Later(1); written.Write(bytes); return default; },
            async Fiber<Unit> () => default,
            async Fiber<Unit> () => { closed++; return default; });
        output.Write(new byte[] { 1, 2, 3 });
        output.Dispose();
        AssertEqual(3L, written.Length, "bytes written");
        AssertEqual(1, closed, "closes");
    }
}
