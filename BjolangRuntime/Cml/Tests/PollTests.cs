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
using System.Collections.Generic;
using System.Threading;
using static Bjoml.Tests.Harness;

namespace Bjoml.Tests;

/// <summary>
/// <c>IEvent.Poll</c>: a sync asks the branches of a <c>choose</c> in order
/// before it publishes any. These tests check that the winner is the one the
/// publish would find, and that a branch before it leaves nothing behind.
/// </summary>
public static class PollTests
{
    public static void RunAll()
    {
        Section("Poll");
        Run("a branch before the ready one is not parked", LoserIsNotParked);
        Run("the first ready branch wins", FirstReadyWins);
        Run("a guard is not passed over", GuardKeepsPriority);
        Run("a with-nack before the ready branch is nacked", WithNackIsNacked);
        Run("a guard after the ready branch does not run", LaterGuardDoesNotRun);
        Run("nested chooses and wraps are polled in order", Nested);
        Run("a parked partner on a later branch is taken", TakesAParkedPartner);
        Run("a miss leaves a once event to be published", OnceMissThenPublish);
        Run("a throwing function raises, and the once event is free again", Throws);
        Run("a function that syncs again gets a once event of its own", FunctionSyncs);
        Run("a random choice reaches every branch", RandomReachesAll);
        Run("a sync that polls a hit allocates only its events", Allocates);
        Run("two chooses that offer both ways keep every value", BothWays, 60_000);
    }

    private static T Sync<T>(Func<IEvent<T>> make) =>
        Bjo.RunToCompletion(async () => await global::BjolangRuntime.sync(make()));

    private static void LoserIsNotParked()
    {
        var a = new Channel<int>();
        AssertEqual(1, Sync(() => Cml.Choose<int>(a, Cml.Always(1))), "pair");
        AssertEqual(1, Sync(() => Cml.Choose<int>(a, a, Cml.Always(1))), "triple");
        AssertEqual(1, Sync(() => Cml.Choose<int>(a, a, a, Cml.Always(1))), "array");
        AssertEqual(1, Sync(() => Cml.WrapChooseOnce<int, int, int>(a, v => v, Cml.Always(1), v => v)), "wraps");
        AssertEqual(0, a.RawPendingReceiveCount, "receives left in the channel");
    }

    private static void FirstReadyWins()
    {
        var p = new Promise<int>();
        p.TrySetResult(3);
        AssertEqual(3, Sync(() => Cml.Choose<int>(Cml.Never<int>(), p.ValueEvent(), Cml.Always(1))), "a landed promise");
        AssertEqual(2, Sync(() => Cml.WrapChoose<Unit, int, int>(Cml.Timeout(0), _ => 2, Cml.Always(1), v => v)), "a timeout of 0");
        AssertEqual(1, Sync(() => Cml.WrapChoose<Unit, int, int>(Cml.Timeout(60_000), _ => 2, Cml.Always(1), v => v)), "a long timeout");
        AssertEqual(2, Sync(() => Cml.WrapChoose<Unit, int, int>(
            Cml.At(DateTime.UtcNow.AddSeconds(-1)), _ => 2, Cml.Always(1), v => v)), "a deadline that has passed");
    }

    private static void GuardKeepsPriority() =>
        AssertEqual(1, Sync(() => Cml.Choose<int>(Cml.Guard(() => Cml.Always(1)), Cml.Always(2))), "the guard is first");

    private static void WithNackIsNacked()
    {
        IEvent<Unit>? nack = null;
        AssertEqual(2, Sync(() => Cml.Choose<int>(
            Cml.WithNack<int>(n => { nack = n; return Cml.Never<int>(); }), Cml.Always(2))), "the winner");
        Assert(nack is not null, "the generator did not run");
        AssertEqual(5, Sync(() => Cml.WrapChoose<Unit, int, int>(nack!, _ => 5, Cml.Always(6), v => v)), "the nack fired");
    }

    private static void LaterGuardDoesNotRun()
    {
        bool ran = false;
        Sync(() => Cml.Choose<int>(Cml.Always(1), Cml.Guard(() => { ran = true; return Cml.Always(2); })));
        Assert(!ran, "the guard ran");
    }

    private static void Nested()
    {
        var a = new Channel<int>();
        AssertEqual(31, Sync(() => Cml.Choose<int>(
            Cml.Choose<int>(a, Cml.Wrap<int, int>(a, v => v)),
            Cml.Wrap(Cml.Wrap<int, int>(Cml.Always(3), v => v * 10), v => v + 1),
            Cml.Always(9))), "inner wrap, then outer");
        AssertEqual(0, a.RawPendingReceiveCount, "receives left in the channel");

        // The inner choose stops at its guard, and the outer one with it.
        AssertEqual(7, Sync(() => Cml.Choose<int>(
            Cml.Choose<int>(a, Cml.Guard(() => Cml.Always(7))), Cml.Always(9))), "a nested guard");
    }

    private static void TakesAParkedPartner()
    {
        var a = new Channel<int>();
        var b = new Channel<int>();
        var sent = new ManualResetEventSlim(false);
        Cml.Sync(new ChannelSendEvent<int>(b, 4), _ => sent.Set());
        AssertEqual(4, Sync(() => Cml.Choose<int>(a, b)), "the value");
        Await(sent, "the sender to complete");

        int got = 0;
        var received = new ManualResetEventSlim(false);
        Cml.Sync<int>(b, v => { got = v; received.Set(); });
        Sync(() => Cml.Choose<Unit>(new ChannelSendEvent<int>(a, 1), new ChannelSendEvent<int>(b, 8)));
        Await(received, "the receiver to complete");
        AssertEqual(8, got, "the value sent");
        AssertEqual(0, a.RawPendingReceiveCount, "receives left in the channel");
    }

    private static void OnceMissThenPublish()
    {
        var a = new Channel<int>();
        var b = new Channel<int>();
        var p = Bjo.Spawn(async () => await global::BjolangRuntime.sync(
            Cml.WrapChooseOnce<int, int, int>(a, v => v, b, v => v * 2)));
        AwaitPark(() => b.RawPendingReceiveCount, "the receive to park");
        Cml.Sync(new ChannelSendEvent<int>(b, 21), _ => { });
        AssertEqual(42, p.ToTask().GetAwaiter().GetResult(), "the published branch");
    }

    private static void Throws()
    {
        var r = Bjo.RunToCompletion(async () =>
        {
            string message = "none";
            try
            {
                await global::BjolangRuntime.sync(Cml.WrapChooseOnce<int, int, int>(
                    Cml.Never<int>(), v => v, Cml.Always(1), v => throw new InvalidOperationException("mapper")));
            }
            catch (InvalidOperationException e) { message = e.Message; }
            int next = await global::BjolangRuntime.sync(Cml.WrapChooseOnce<int, int, int>(
                Cml.Never<int>(), v => v, Cml.Always(5), v => v));
            return message + next;
        });
        AssertEqual("mapper5", r, "the exception, then the next sync");
    }

    private static void FunctionSyncs()
    {
        static IEvent<int> Inner() => Cml.WrapChooseOnce<int, int, int>(Cml.Never<int>(), v => v, Cml.Always(3), v => v);
        var r = Sync(() => Cml.WrapChooseOnce<int, int, int>(Cml.Never<int>(), v => v, Cml.Always(4), v =>
        {
            Assert(((INowable<int>)Inner()).TryNow(out int inner), "the inner choose was not available");
            return v * 10 + inner;
        }));
        AssertEqual(43, r, "outer and inner");
    }

    private static void RandomReachesAll()
    {
        Cml.RandomizeChoice = true;
        try
        {
            var seen = new HashSet<int>();
            for (int i = 0; i < 300; i++)
                seen.Add(Sync(() => Cml.WrapChoose<int, int, int, int>(
                    Cml.Always(1), v => v, Cml.Always(2), v => v, Cml.Always(3), v => v)));
            AssertEqual(3, seen.Count, "branches that won");
        }
        finally { Cml.RandomizeChoice = false; }
    }

    private static void Allocates()
    {
        var a = new Channel<int>();
        var one = Cml.Always(1);
        var late = Cml.Timeout(60_000);
        Func<int, int> f = v => v;
        Func<Unit, int> g = _ => 0;
        long bytes = Bjo.RunToCompletion(async () =>
        {
            for (int i = 0; i < 100; i++)
                await global::BjolangRuntime.sync(Cml.WrapChooseOnce<int, Unit, int, int>(a, f, late, g, one, f));
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++)
                await global::BjolangRuntime.sync(Cml.WrapChooseOnce<int, Unit, int, int>(a, f, late, g, one, f));
            return GC.GetAllocatedBytesForCurrentThread() - before;
        });
        Assert(bytes < 1000, $"{bytes} B in 1000 syncs");
    }

    private static void AwaitPark(Func<int> parked, string what)
    {
        Assert(SpinWait.SpinUntil(() => parked() > 0, 10_000), "timed out waiting for " + what);
    }

    /// Two fibers that each offer a send and a receive on the same two
    /// channels, so that a poll races the other side's publish.
    private static void BothWays()
    {
        const int Rounds = 100_000;
        var a = new Channel<int>();
        var b = new Channel<int>();

        async System.Threading.Tasks.ValueTask<(long, long)> Side(Channel<int> outgoing, Channel<int> incoming)
        {
            long sent = 0, got = 0;
            for (int i = 1; i <= Rounds; i++)
            {
                int k = i;
                int r = await global::BjolangRuntime.sync(Cml.WrapChooseOnce<int, Unit, int>(
                    incoming, v => v, new ChannelSendEvent<int>(outgoing, k), _ => -1));
                if (r < 0) sent += k; else got += r;
            }
            return (sent, got);
        }

        var p = Bjo.Spawn(() => Side(a, b));
        var q = Bjo.Spawn(() => Side(b, a));
        var (s1, g1) = p.ToTask().GetAwaiter().GetResult();
        var (s2, g2) = q.ToTask().GetAwaiter().GetResult();
        AssertEqual(s1, g2, "one way");
        AssertEqual(s2, g1, "the other way");
    }
}
