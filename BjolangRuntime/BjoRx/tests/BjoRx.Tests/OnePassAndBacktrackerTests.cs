using System.Text;
using BjoRx.Nfa;
using BjoRx.Search;
using BjoRx.Tests.Harness;

namespace BjoRx.Tests;

public static class OnePassAndBacktrackerTests
{
    private static NFA Compile(string pattern) => Compiler.Compile(TestParser.Parse(pattern));

    [Test]
    public static void OnePassAcceptsAndRejectsExpectedPatterns()
    {
        // Classic one-pass patterns including AoC instructions with overlapping literal prefixes.
        Check.True(OnePass.TryBuild(Compile(@"mul\(([0-9]{1,3}),([0-9]{1,3})\)|do\(\)|don't\(\)")) is not null, "instructions");
        Check.True(OnePass.TryBuild(Compile(@"([0-9]{4})-([0-9]{2})-([0-9]{2})")) is not null, "iso date");
        Check.True(OnePass.TryBuild(Compile(@"(a|ab)c")) is not null, "disambiguated prefix");
        Check.True(OnePass.TryBuild(Compile(@"a(b)|a(c)")) is not null, "deferred capture");
        Check.True(OnePass.TryBuild(Compile(@"((a)b)?")) is not null, "optional nested capture");
        Check.True(OnePass.TryBuild(Compile(@"(?:(a)|(b))+")) is not null, "repeated alternation captures");

        // Genuinely non-one-pass capture patterns must be rejected cleanly.
        Check.True(OnePass.TryBuild(Compile(@"(a+)(a+)")) is null, "ambiguous split");
        Check.True(OnePass.TryBuild(Compile(@"(a)b|ac")) is null, "conflicting capture on shared prefix");
        Check.True(OnePass.TryBuild(Compile(@"a(b)c|ab(d)")) is null, "conflicting inner capture");
    }

    [Test]
    public static void OnePassMatchesPikeVMOnUpstreamAnchoredTests()
    {
        var loaded = UpstreamTests.Load();
        int built = 0;
        var failures = new List<string>();
        foreach (var t in loaded.Accepted)
        {
            var nfa = Compiler.Compile(t.Hir);
            var onePass = OnePass.TryBuild(nfa);
            if (onePass is null) continue;
            built++;

            var vm = new PikeVM(nfa);
            var vmCache = vm.CreateCache();
            int slotCount = nfa.GroupInfo.SlotLength;
            int[] vmSlots = new int[slotCount];
            int[] opSlots = new int[slotCount];

            // Test anchored search at every byte offset of the haystack.
            for (int start = 0; start <= t.Haystack.Length; start++)
            {
                var input = new Input(t.Haystack) { Start = start, End = t.Haystack.Length, Anchored = Anchored.Yes };
                bool vmOk = vm.SearchSlots(vmCache, input, vmSlots);
                bool opOk = onePass.SearchSlots(input, opSlots);
                if (vmOk != opOk || (vmOk && !vmSlots.SequenceEqual(opSlots)))
                {
                    failures.Add($"{t.FullName} /{t.Pattern}/ at {start}: vm={vmOk}[{string.Join(",", vmSlots)}] op={opOk}[{string.Join(",", opSlots)}]");
                    break;
                }
            }
        }
        foreach (var f in failures.Take(20)) Console.WriteLine("    " + f);
        Console.WriteLine($"  OnePass: built for {built}/{loaded.Accepted.Count} upstream patterns, {failures.Count} failures");
        Check.True(built > 300, $"expected OnePass to build for most upstream patterns, got {built}");
        Check.Equal(0, failures.Count, "OnePass upstream failures");
    }

    [Test]
    public static void BoundedBacktrackerMatchesPikeVMOnAllUpstreamTests()
    {
        var loaded = UpstreamTests.Load();
        int checkedCount = 0;
        var failures = new List<string>();
        foreach (var t in loaded.Accepted)
        {
            var nfa = Compiler.Compile(t.Hir);
            var vm = new PikeVM(nfa);
            var bt = new BoundedBacktracker(nfa);
            var vmCache = vm.CreateCache();
            var btCache = bt.CreateCache();
            int slotCount = nfa.GroupInfo.SlotLength;
            int[] vmSlots = new int[slotCount];
            int[] btSlots = new int[slotCount];

            var input = new Input(t.Haystack) { Anchored = t.Anchored ? Anchored.Yes : Anchored.No };
            if (!bt.TrySearchSlots(btCache, input, btSlots, out bool btOk)) continue;
            checkedCount++;
            bool vmOk = vm.SearchSlots(vmCache, input, vmSlots);
            if (vmOk != btOk || (vmOk && !vmSlots.SequenceEqual(btSlots)))
            {
                failures.Add($"{t.FullName} /{t.Pattern}/: vm={vmOk}[{string.Join(",", vmSlots)}] bt={btOk}[{string.Join(",", btSlots)}]");
            }
        }
        foreach (var f in failures.Take(20)) Console.WriteLine("    " + f);
        Console.WriteLine($"  BoundedBacktracker: {checkedCount - failures.Count}/{checkedCount} upstream tests pass");
        Check.Equal(0, failures.Count, "BoundedBacktracker upstream failures");
    }

    [Test]
    public static void OnePassHandlesFailedGreedyBranchWithoutStaleSlots()
    {
        var nfa = Compile(@"((a)b)?");
        var op = OnePass.TryBuild(nfa);
        Check.True(op is not null, "one-pass");
        int[] slots = new int[nfa.GroupInfo.SlotLength];
        Check.True(op!.SearchSlots(new Input(Encoding.UTF8.GetBytes("a")) { Anchored = Anchored.Yes }, slots), "matches empty");
        Check.SequenceEqual([0, 0, -1, -1, -1, -1], slots, "no stale slots from failed 'a' branch");
    }
}
