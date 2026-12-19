using System.Text.RegularExpressions;

namespace Harness.Core.Tools.Shell;

/// <summary>Totals of a `dotnet test` run taken from its summary lines (Russian or English output).</summary>
public sealed partial record TestRunSummary(int Failed, int Passed, int Skipped, int Total)
{
    /// <summary>Sums every summary line (one per test assembly); null when the output has none.</summary>
    public static TestRunSummary? Parse(string output)
    {
        var lines = Line().Matches(output);
        if (lines.Count == 0)
            return null;
        int Sum(string group) => lines.Sum(m => int.Parse(m.Groups[group].Value));
        return new TestRunSummary(Sum("failed"), Sum("passed"), Sum("skipped"), Sum("total"));
    }

    public override string ToString() => $"{Passed} пройдено, {Failed} не пройдено, {Skipped} пропущено из {Total}";

    // "Пройден!   : не пройдено     0, пройдено    15, пропущено     0, всего    15" or "Passed!  - Failed:     0, Passed:    15, Skipped:     0, Total:    15"
    [GeneratedRegex(@"(?:не пройдено|Failed):?\s*(?<failed>\d+),\s*(?:пройдено|Passed):?\s*(?<passed>\d+),\s*(?:пропущено|Skipped):?\s*(?<skipped>\d+),\s*(?:всего|Total):?\s*(?<total>\d+)",
        RegexOptions.IgnoreCase)]
    private static partial Regex Line();
}
