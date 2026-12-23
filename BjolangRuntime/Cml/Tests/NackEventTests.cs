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
using System.Threading;
using System.Threading.Tasks;
using static Bjoml.Tests.Harness;

namespace Bjoml.Tests;

/// <summary>
/// <see cref="NackEvent"/>: the nack of a <c>with-nack</c>, which is one object
/// and holds its first listener itself. These tests check that it stays a
/// persistent event however many listeners it has and whenever they come.
/// </summary>
public static class NackEventTests
{
    public static void RunAll()
    {
        Section("NackEvent");
        Run("every listener hears it, and a late one too", EveryListener);
        Run("it is available once fired", AvailableOnceFired);
        Run("a listener that lost its sync does not take the place of a live one", AbandonedListener);
        Run("abandoned listeners do not accumulate", AbandonedAreBounded);
        Run("a listener that registers while it fires is not lost", RegisterDuringFire, 60_000);
        Run("a losing with-nack allocates one object", AllocatesOneObject);
    }

    private static void EveryListener()
    {
        foreach (int listeners in new[] { 1, 2, 3, 100 })
        {
            var nack = new NackEvent();
            var heard = new CountdownEvent(listeners);
            for (int i = 0; i < listeners; i++) Cml.Sync(nack, _ => heard.Signal());
            Assert(!heard.Wait(20), "a nack was heard before it fired");
            nack.Fire();
            nack.Fire();
            Assert(heard.Wait(5000), $"{heard.CurrentCount} of {listeners} listeners did not hear the nack");

            var late = new ManualResetEventSlim(false);
            Cml.Sync(nack, _ => late.Set());
            Await(late, "a listener that came after the nack fired");
        }
    }

    private static void AvailableOnceFired()
    {
        var nack = new NackEvent();
        Assert(!nack.TryNow(out _), "available before it fired");
        nack.Fire();
        Assert(nack.TryNow(out _), "not available after it fired");
        var r = Bjo.RunToCompletion(async () =>
            await global::BjolangRuntime.sync(Cml.Choose(
                Cml.Wrap(nack, _ => "nack"), Cml.Always("second"))));
        AssertEqual("nack", r, "the first ready branch");
    }

    private static void AbandonedListener()
    {
        var nack = new NackEvent();
        var wrong = new ManualResetEventSlim(false);
        Cml.Sync(Cml.Choose(Cml.Wrap(nack, _ => 1), Cml.Always(2)), v => { if (v == 1) wrong.Set(); });
        var heard = new ManualResetEventSlim(false);
        Cml.Sync(nack, _ => heard.Set());
        nack.Fire();
        Await(heard, "the live listener");
        AssertNoSignal(wrong, "the nack resumed a sync that another branch had won", 50);
    }

    /// <summary>
    /// A server's loop that syncs on a nack and a channel leaves one abandoned
    /// listener a round for as long as the nack does not fire.
    /// </summary>
    private static void AbandonedAreBounded()
    {
        var nack = new NackEvent();
        var ch = new Channel<int>();
        var heard = new ManualResetEventSlim(false);
        Cml.Sync(nack, _ => heard.Set());
        long before = GC.GetTotalMemory(true);
        for (int i = 0; i < 100_000; i++)
        {
            var got = 0;
            Cml.Sync(Cml.Choose(Cml.Wrap(nack, _ => -1), ch.Receive()), v => Volatile.Write(ref got, v));
            Cml.Sync(ch.Send(1), _ => { });
        }
        long grown = GC.GetTotalMemory(true) - before;
        Assert(grown < 2_000_000, $"100,000 abandoned listeners kept {grown} B");
        nack.Fire();
        Await(heard, "the first listener");
        GC.KeepAlive(nack);
    }

    /// <summary>
    /// Two threads register a listener each while a third fires. Each listener
    /// must hear the nack exactly once, on whichever side of it it came.
    /// </summary>
    private static void RegisterDuringFire()
    {
        const int Rounds = 50_000;
        int heard = 0;
        NackEvent nack = new();
        using var barrier = new Barrier(3, _ => { });
        void Loop(Action<NackEvent> step)
        {
            for (int i = 0; i < Rounds; i++)
            {
                barrier.SignalAndWait();
                step(Volatile.Read(ref nack));
                barrier.SignalAndWait();
            }
        }
        void Listen(NackEvent n) => Cml.Sync(n, _ => Interlocked.Increment(ref heard));
        var a = Task.Factory.StartNew(() => Loop(Listen), TaskCreationOptions.LongRunning);
        var b = Task.Factory.StartNew(() => Loop(Listen), TaskCreationOptions.LongRunning);
        for (int i = 0; i < Rounds; i++)
        {
            Volatile.Write(ref nack, new NackEvent());
            barrier.SignalAndWait();
            nack.Fire();
            barrier.SignalAndWait();
        }
        Task.WaitAll(a, b);
        SpinWait.SpinUntil(() => Volatile.Read(ref heard) >= 2 * Rounds, 5000);
        Thread.Sleep(50);
        AssertEqual(2 * Rounds, Volatile.Read(ref heard), "nacks heard");
    }

    private static void AllocatesOneObject()
    {
        long perSync = Bjo.RunToCompletion(() => AllocLoop());
        // The event is 40 B on x64. A promise, a closure or a delegate beside
        // it would each add 24 B or more.
        Assert(perSync < 64, $"a losing with-nack allocated {perSync} B");
    }

    private static async ValueTask<long> AllocLoop()
    {
        // Events made once, so that only the publishes allocate.
        var never = Cml.Never<int>();
        var ev = Cml.Choose(Cml.WithNack<int>(_ => never), Cml.Always(1));
        for (int i = 0; i < 1000; i++) await global::BjolangRuntime.sync(ev);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++) await global::BjolangRuntime.sync(ev);
        return (GC.GetAllocatedBytesForCurrentThread() - before) / 10_000;
    }
}
