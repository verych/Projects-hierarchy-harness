using System.Text.RegularExpressions;

namespace Harness.Core.Tools.Files;

/// <summary>
/// Size of a text in the units people ask about ("1500-2500 слов"). Markup tags are not words: an HTML article is
/// counted by its visible text.
/// </summary>
public sealed partial record TextStats(int Chars, int Words, int Lines)
{
    public static TextStats Of(string text)
    {
        var visible = Tags().Replace(text, " ");
        var lines = text.Length == 0 ? 0 : text.Count(c => c == '\n') + (text.EndsWith('\n') ? 0 : 1);
        return new TextStats(text.Length, Word().Count(visible), lines);
    }

    [GeneratedRegex(@"<[^<>]{0,2000}>")]
    private static partial Regex Tags();

    [GeneratedRegex(@"\p{L}[\p{L}\p{M}\p{N}'’-]*|\p{N}+(?:[.,]\p{N}+)*")]
    private static partial Regex Word();
}
