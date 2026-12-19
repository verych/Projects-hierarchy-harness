using Harness.Core.Tools.Shell;

namespace Harness.Core.Tests;

public sealed class TestRunSummaryTests
{
    [Fact]
    public void RussianAndEnglishSummaries_AreSummedPerAssembly()
    {
        var output = "Пройден!   : не пройдено     0, пройдено    15, пропущено     0, всего    15, длительность 172 ms. - A.dll (net10.0)\n" +
            "Failed!  - Failed:     2, Passed:    40, Skipped:     1, Total:    43, Duration: 2 s - B.dll (net10.0)";
        var s = TestRunSummary.Parse(output)!;
        Assert.Equal(new TestRunSummary(2, 55, 1, 58), s);
        Assert.Equal("55 пройдено, 2 не пройдено, 1 пропущено из 58", s.ToString());
    }

    [Fact]
    public void BuildOutputWithoutTests_HasNoSummary() => Assert.Null(TestRunSummary.Parse("Сборка успешно завершена.\n    Ошибок: 0"));
}
