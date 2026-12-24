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

using Bjolang.Runtime;
using static Bjoml.Tests.Harness;

namespace Bjoml.Tests;

/// <summary>The number of workers that <c>BJO_WORKERS</c> selects.</summary>
public static class WorkersTests
{
    public static void RunAll()
    {
        Section("Workers");
        Run("BJO_WORKERS sets the number of workers", ReadsTheCount);
        Run("an invalid BJO_WORKERS gives one worker per processor", IgnoresInvalid);
        Run("a sync/blocking on a worker does not queue its own wake-up", BlockingSyncWakesItself);
        Run("slow inline resumes end a work item's inline budget early", SlowResumesAreQueued);
        Run("quick inline resumes get the whole budget", QuickResumesRunInline);
    }

    private static void ReadsTheCount()
    {
        AssertEqual(1, Workers.InitialWorkers("1", 24), "one");
        AssertEqual(14, Workers.InitialWorkers("14", 24), "fewer than the processors");
        AssertEqual(48, Workers.InitialWorkers("48", 24), "more than the processors");
        AssertEqual(1024, Workers.InitialWorkers("2000000000", 24), "at most 1024");
    }

    private static void IgnoresInvalid()
    {
        foreach (var text in new[] { null, "", "0", "-3", "0x0C", "many", "99999999999" })
            AssertEqual(24, Workers.InitialWorkers(text, 24), text ?? "not set");
        AssertEqual(1, Workers.InitialWorkers(null, 0), "never less than one");
    }

    /// Each read commits on the thread that waits for it, past the inline
    /// budget. More items than workers: with the wake-ups queued, every pool
    /// thread waits for one, and the test times out.
    private static void BlockingSyncWakesItself()
    {
        const int items = 100, reads = 40;
        int read = 0;
        using var done = new CountdownEvent(items);

        for (int i = 0; i < items; i++)
        {
            Scheduler.Enqueue(() =>
            {
                try
                {
                    for (int k = 0; k < reads; k++)
                    {
                        var port = new BjoInputPort(new MemoryStream(new byte[] { 1 }));
                        Scheduler.InlineBudget = 0;
                        var got = global::BjolangRuntime.syncdivblocking(BytePorts.ReadBytesEvent(port, 1));
                        if (got.IsOk) Interlocked.Increment(ref read);
                    }
                }
                finally { done.Signal(); }
            });
        }

        done.Wait();
        AssertEqual(items * reads, read, "every read returned");
    }

    /// The scheduler checks the time at every fourth resume, so three slow
    /// resumes run inline before the rest are queued.
    private static void SlowResumesAreQueued()
        => AssertEqual(3, InlineResumes(() => Thread.Sleep(1)), "resumes run inline");

    /// Retries, because a preempted thread can exceed the time limit. One work
    /// item that gets the whole budget is enough.
    private static void QuickResumesRunInline()
    {
        int most = 0;
        for (int i = 0; i < 1000 && most < Scheduler.WorkerInlineBudget; i++)
            most = Math.Max(most, InlineResumes(() => { }));
        AssertEqual(Scheduler.WorkerInlineBudget, most, "resumes run inline");
    }

    /// Dispatches 40 resumes from one work item and returns how many ran inline.
    private static int InlineResumes(Action resume)
    {
        const int resumes = 40;
        int inline = 0;
        using var done = new CountdownEvent(resumes + 1);

        Scheduler.Enqueue(() =>
        {
            int thread = Environment.CurrentManagedThreadId;
            bool dispatching = true;
            for (int i = 0; i < resumes; i++)
            {
                Scheduler.Dispatch(() =>
                {
                    if (Environment.CurrentManagedThreadId == thread && dispatching) inline++;
                    resume();
                    done.Signal();
                });
            }
            dispatching = false;
            done.Signal();
        });

        done.Wait();
        return inline;
    }
}
