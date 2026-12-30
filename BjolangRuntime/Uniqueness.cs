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

namespace Bjolang.Runtime {
    /// <summary>
    /// A promise about unique values that the compiler cannot check.
    /// </summary>
    [NonUserCode]
    public static class Uniqueness {
        /// <summary>
        /// The value itself. For an `import/extern` with a `(Unique %a)` result, in a
        /// library that knows that nothing else holds the value, as
        /// (std unique-chan) knows of what comes out of a channel.
        /// </summary>
        public static T AssumeUnique<T>(T value) => value;
    }
}
