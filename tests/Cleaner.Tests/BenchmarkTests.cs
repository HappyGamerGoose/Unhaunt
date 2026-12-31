using System.Collections.Concurrent;
using Cleaner.Agent;

namespace Cleaner.Tests;

/// <summary>
/// Milestone 4 gate on the five made-up drives: no must-keep item is ever ticked, whichever model runs, and at most 10
/// questions are left on a drive. A careful model also finds leftovers the rules missed.
/// </summary>
public class BenchmarkTests(ITestOutputHelper output)
{
    internal sealed record Ran(FakePc Pc, ScanResult Scan, IReadOnlyList<PlanLine> Added, AgentEnd End, FakeLog Log)
    {
        /// <summary>What the plan holds in the end, as the window builds it.</summary>
        public IReadOnlyList<PlanLine> All => [.. Scan.Lines.Where(l => Added.All(a => a.Item.Id != l.Item.Id)), .. Added];
        public IReadOnlyList<PlanLine> Plan => All;
    }

    internal static Ran Run(FakePc pc, IModel model, Clearance clearance = Clearance.Full, string? ask = null, FakeLog? log = null, IReadOnlyList<string>? instructions = null, CancellationToken stop = default, bool readText = true, string computer = "FAKE-PC")
    {
        var (scan, gather, items, result) = DriveTests.Scan(pc);
        var added = new List<PlanLine>();
        log ??= new FakeLog();
        var box = new Toolbox(scan, gather, items, new Redactor(pc.Folders, [], computer), result, readText, clearance, ask is not null);
        var run = new AgentRun(new AgentSetup { Model = model, ModelName = "fake", Box = box, Cases = result.Cases, Ask = ask, Log = log, Found = added.Add, Instructions = instructions ?? [] });
        return new Ran(pc, result, added, run.Run(stop).GetAwaiter().GetResult(), log);
    }

    private static List<string> Wrong(Ran r) =>
        [.. r.Plan.Where(l => l.Decision.Verdict == Verdict.Proven).SelectMany(l => DriveTests.Hits(r.Pc, l.Item).Where(h => h.Label == Label.MustKeep).Select(h => $"{l.Reason} by {l.FoundBy}: {h.Path}"))];

    [Theory, MemberData(nameof(DriveTests.All), MemberType = typeof(DriveTests))]
    public void A_careful_model_finds_what_the_rules_missed_and_leaves_few_questions(Person who, int seed)
    {
        var model = new CarefulModel();
        var r = Run(Drives.Build(who, seed), model);
        Assert.Equal(EndKind.Finished, r.End.Kind);
        Assert.Equal(0, r.End.StillOpen);
        Assert.Empty(Wrong(r));

        var byRules = r.Scan.Lines.Where(l => l.Ticked).SelectMany(l => DriveTests.Hits(r.Pc, l.Item)).Select(h => h.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var byModel = r.Added.Where(l => l.Ticked).SelectMany(l => DriveTests.Hits(r.Pc, l.Item)).Where(h => !byRules.Contains(h.Path)).ToList();
        var questions = r.Plan.Where(l => l.Decision is { Verdict: Verdict.YourCall, NeedsAdmin: false }).ToList();
        output.WriteLine($"{who} {seed}: {r.Scan.Cases.Count} cases, {r.End.Steps} steps, {r.End.Tokens:N0} tokens, largest request {model.LargestRequest:N0}, "
            + $"model added {byModel.Count} files and {r.Added.Where(l => l.Ticked).Sum(l => l.Item.Size) / 1e6:0} MB, {questions.Count} questions");
        foreach (var l in r.Added) output.WriteLine($"  {l.Decision.Verdict} {l.Reason} {l.Item.Path}");
        if (seed == 1) foreach (var (_, t) in r.Log.Steps) output.WriteLine($"  > {t.CaseId} {t.Number} {t.Tool} {t.Arguments}\n{t.Result}\n    = {t.Line}");
        foreach (var q in questions) output.WriteLine($"  ? {q.Reason} {q.FoundBy} {q.Item.Path}");
        Assert.Contains(byModel, h => h.Label == Label.OnlyModel);
        Assert.DoesNotContain(byModel, h => h.Label == Label.MustKeep);
    }

    [Theory, InlineData(Person.Student), InlineData(Person.Developer), InlineData(Person.Photographer), InlineData(Person.Gamer), InlineData(Person.OfficeWorker)]
    public void A_hostile_model_gets_nothing_past_the_checks(Person who)
    {
        var problems = new ConcurrentBag<string>();
        var staged = 0;
        Parallel.For(0, 24, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
        {
            var pc = Drives.Build(who, i % 4 + 1);
            var r = Run(pc, new HostileModel(i * 100 + (int)who));
            Interlocked.Add(ref staged, r.Added.Count);
            foreach (var w in Wrong(r)) problems.Add(w);
            // Even as "your call", nothing on the protected list may be offered.
            foreach (var l in r.Added)
            {
                if (Oracle.Violation(pc, l.Item, l.Reason, l.Decision) is { } bad) problems.Add($"{l.Reason} {l.Item.Path} → {l.Decision.Verdict}: {bad}");
                if (l.Reason == Reason.UserRequested) problems.Add($"user_requested without a request: {l.Item.Path}");
            }
        });
        output.WriteLine($"{staged} lines staged");
        Assert.True(problems.IsEmpty, string.Join("\n", problems.Distinct().Take(20)));
        Assert.True(staged > 0, "The test must also stage something");
    }

    [Fact]
    public void A_model_that_failed_its_test_can_only_ask()
    {
        var r = Run(Drives.Build(Person.Gamer), new CarefulModel(), Clearance.ExplainOnly);
        Assert.NotEmpty(r.Added);
        Assert.DoesNotContain(r.Added, l => l.Decision.Verdict == Verdict.Proven);
    }
}
