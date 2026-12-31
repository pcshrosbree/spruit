using System.Globalization;
using System.Text.Json;
using Spruit.Envelopes.Checking;
using Spruit.Envelopes.Reading;

namespace Spruit.Envelopes.Tests.Checking;

/// <summary>What a check said, as short texts, so that a wrong answer can be read in a test's output.</summary>
internal static class Said
{
    /// <summary>Gives the event to the check. The last text is the answer, and the findings stand before it.</summary>
    internal static List<string> Play(
        this PartitionCheck check,
        Step step,
        List<Finding> findings,
        bool asBytes = false
    )
    {
        Answer answer = check.Take(step.Read(asBytes), 0, findings);
        return [.. findings.Select(Text), Text(answer)];
    }

    internal static List<string> Play(this PartitionCheck check, Step step) => check.Play(step, []);

    internal static string Text(Answer answer) =>
        answer switch
        {
            Answer.New => "new",
            Answer.CameBefore => "came-before",
            Answer.CannotTell => "cannot-tell",
            _ => "none",
        };

    internal static string Text(Finding finding) => Kind(finding) + (finding.MayHaveFailed ? " or-failed" : "");

    private static string Kind(Finding finding) =>
        finding.Kind switch
        {
            FindingKind.Missing => Text("missing", finding),
            FindingKind.GivenUp => Text("given-up", finding),
            FindingKind.NotChecked => Text("not-checked", finding),
            FindingKind.MoreRuns => Text("more-runs", finding),
            FindingKind.NumberUsedTwice => Text("number-used-twice", finding),
            _ => "failed",
        };

    internal static string Text(string kind, int run, long from, long to) =>
        string.Create(CultureInfo.InvariantCulture, $"{kind} {run}:{from}-{to}");

    /// <summary>What a step of a shared list gives, in the same form.</summary>
    internal static List<string> Wanted(JsonElement gives)
    {
        string answer = gives.GetProperty("answer").GetString()!; // Each list has it. Without it, the test fails.
        List<string> wanted = [];
        foreach (JsonElement one in gives.GetProperty("findings").Deserialize<JsonElement[]>() ?? [])
        {
            string text = one.GetProperty("find").GetString() ?? "";
            if (one.TryGetProperty("from", out JsonElement from))
            {
                text = Text(text, one.GetProperty("run").GetInt32(), from.GetInt64(), one.GetProperty("to").GetInt64());
            }
            else if (one.TryGetProperty("number", out JsonElement number))
            {
                text = Text(text, one.GetProperty("run").GetInt32(), number.GetInt64(), number.GetInt64());
            }
            else if (one.TryGetProperty("run", out JsonElement run))
            {
                text = $"{text} {run.GetInt32()}";
            }
            wanted.Add(one.TryGetProperty("or-failed", out _) ? text + " or-failed" : text);
        }
        wanted.Add(answer is "new" or "came-before" or "cannot-tell" ? answer : "none");
        return wanted;
    }

    private static string Text(string kind, Finding finding)
    {
        int run = Step.RunOf(finding.Run?.ToString() ?? "");
        return finding.Numbers is NumberRange numbers ? Text(kind, run, numbers.From, numbers.To) : $"{kind} {run}";
    }
}
