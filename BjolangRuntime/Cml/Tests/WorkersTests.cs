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
}
