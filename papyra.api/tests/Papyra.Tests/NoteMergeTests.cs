using System.Diagnostics;
using Papyra.Api.Storage;

namespace Papyra.Tests;

public sealed class NoteMergeTests
{
    private const string Base = "Intro\n\nMiddle\n\nOutro";

    private static void Same(string expected, bool conflicted, string from, string ours, string theirs) =>
        Assert.Equal(new NoteMerge.Result(expected, conflicted), NoteMerge.Merge(from, ours, theirs));

    [Fact]
    public void OneSideChanged() 
    {
        Same("Intro\n\nMiddle (b)\n\nOutro", false, Base, Base, "Intro\n\nMiddle (b)\n\nOutro");
        Same("Intro (a)\n\nMiddle\n\nOutro", false, Base, "Intro (a)\n\nMiddle\n\nOutro", Base);
        Same("Intro\n\nOutro", false, Base, "Intro\n\nOutro", Base);
        Same("Intro\n\nOutro", false, Base, Base, "Intro\n\nOutro");
        Same("Same", false, Base, "Same", "Same");
    }

    [Fact]
    public void DifferentPartsAreCombined()
    {
        Same("Intro (a)\n\nMiddle\n\nOutro (b)", false, Base, "Intro (a)\n\nMiddle\n\nOutro", "Intro\n\nMiddle\n\nOutro (b)");
        Same($"Head\n\n{Base}\n\nTail", false, Base, $"{Base}\n\nTail", $"Head\n\n{Base}");
    }

    [Fact]
    public void TheSamePartKeepsBothServerFirst() =>
        Same("Intro\n\nMiddle A\n\nMiddle B\n\nOutro", true, Base, "Intro\n\nMiddle A\n\nOutro", "Intro\n\nMiddle B\n\nOutro");

    [Fact]
    public void TextOneSideReplacedDoesNotComeBack() =>
        Same("A\n\nB\n\nC\n\nMiddle B", true, Base, "A\n\nB\n\nC", "Intro\n\nMiddle B\n\nOutro");

    [Fact]
    public void AnEditOutlivesADeletion()
    {
        Same("Intro\n\nMiddle B\n\nOutro", true, Base, "Intro\n\nOutro", "Intro\n\nMiddle B\n\nOutro");
        Same("Intro\n\nMiddle A\n\nOutro", false, Base, "Intro\n\nMiddle A\n\nOutro", "Intro\n\nOutro");
    }

    [Fact]
    public void ListsMergeLineByLine()
    {
        const string list = "# Shop\n\n- [ ] milk\n- [ ] eggs\n- [ ] tea\n\nBefore six";
        Same("# Shop\n\n- [x] milk\n- [x] eggs\n- [ ] tea\n\nBefore six", false, list,
            list.Replace("[ ] milk", "[x] milk"), list.Replace("[ ] eggs", "[x] eggs"));
        Same("# Shop\n\n- [ ] milk\n- [ ] eggs\n- [ ] tea\n- [ ] jam\n- [ ] rice\n\nBefore six", false, list,
            list.Replace("tea\n", "tea\n- [ ] jam\n"), list.Replace("tea\n", "tea\n- [ ] rice\n"));
        Same("# Shop\n\n- [ ] milk 2 l\n- [ ] oat milk\n- [ ] eggs\n- [ ] tea\n\nBefore six", true, list,
            list.Replace("milk", "milk 2 l"), list.Replace("milk", "oat milk"));
    }

    [Fact]
    public void NestedItemsAndTheirTextStayTogether()
    {
        const string list = "1. one\n   more about one\n   - inner\n2. two\n   ```\n   code\n\n   - not an item\n   ```\n3. three";
        Same(list.Replace("inner", "INNER").Replace("code", "CODE"), false, list,
            list.Replace("inner", "INNER"), list.Replace("code", "CODE"));
        Same(list.Replace("more about one", "MORE").Replace("three", "THREE"), false, list,
            list.Replace("more about one", "MORE"), list.Replace("three", "THREE"));
    }

    [Fact]
    public void CodeBlocksAreOnePart()
    {
        const string code = "a\n\n```js\nx\n\n- y\n```\n\nc";
        Same("A\n\n```js\nx\n\n- z\n```\n\nc", false, code, code.Replace("a\n", "A\n"), code.Replace("- y", "- z"));
        Same("a\n\n```js\nX\n\n- y\n```\n\n```js\nx\n\n- z\n```\n\nc", true, code, code.Replace("x", "X"), code.Replace("- y", "- z"));
    }

    [Fact]
    public void UntouchedPartsKeepTheirExactText()
    {
        const string odd = "\n\nIntro  \nstill intro\n\n\n\nMiddle\r\n   \nOutro\n\n\n";
        Same(odd.Replace("Middle", "M").Replace("Outro", "O"), false, odd, odd.Replace("Middle", "M"), odd.Replace("Outro", "O"));
        const string tight = "Heading\n- a\n- b\nlazy\n\n\nEnd\n";
        Same(tight.Replace("- a", "- A").Replace("End", "END"), false, tight, tight.Replace("- a", "- A"), tight.Replace("End", "END"));
    }

    [Fact]
    public void PartsFromBothSidesNeverRunTogether()
    {
        Same("a\n\nb\n\nc", false, "a", "a\n\nb", "a\n\nc");
        Same("- a\n\nb", true, "x", "- a", "b");
        Same("one\n\ntwo", false, "", "one", "two");
        Same("- a\n\n- b\n\n- c\n\n- d", false, "- a\n\n- b", "- a\n\n- b\n\n- c", "- a\n\n- b\n\n- d");
    }

    [Fact]
    public void AddingNextToAChangedPartIsNotAClash()
    {
        Same("Intro\n\nNew\n\nMiddle A\n\nOutro", false, Base, "Intro\n\nMiddle A\n\nOutro", "Intro\n\nNew\n\nMiddle\n\nOutro");
        Same("Intro\n\nMiddle A\n\nNew\n\nOutro", false, Base, "Intro\n\nMiddle A\n\nOutro", "Intro\n\nMiddle\n\nNew\n\nOutro");
    }

    [Fact]
    public void AVeryLongListStaysFastAndIsNotDoubled()
    {
        var items = Enumerable.Range(0, 20_000).Select(i => $"- [ ] item {i}").ToArray();
        string With(params int[] ticked) => string.Join("\n", items.Select((x, i) => ticked.Contains(i) ? x.Replace("[ ]", "[x]") : x));
        var watch = Stopwatch.StartNew();
        Same(With(0, 5, 10_000, 19_990, 19_999), false, With(), With(0, 10_000, 19_999), With(5, 19_990));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"{watch.Elapsed}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NothingWrittenIsLostAndRepeatingChangesNothing(bool list)
    {
        for (var seed = 0; seed < 4000; seed++)
        {
            var random = new Random(seed);
            var (mark, gap) = list ? ("- ", "\n") : ("", "\n\n");
            var start = Enumerable.Range(0, random.Next(0, 9)).Select(i => $"{mark}base {i}").ToList();
            List<string> Mutate(string tag)
            {
                var units = start.ToList();
                for (var k = 0; k < random.Next(1, 6); k++)
                {
                    var at = random.Next(units.Count + 1);
                    var roll = random.NextDouble();
                    if (roll < 0.4 || at == units.Count) units.Insert(at, $"{mark}{tag} new {k}");
                    else if (roll < 0.7) units[at] = $"{mark}{tag} edit {k}";
                    else units.RemoveAt(at);
                }
                return units;
            }
            var (ours, theirs) = (Mutate("ours"), Mutate("theirs"));
            var (b, o, t) = (string.Join(gap, start), string.Join(gap, ours), string.Join(gap, theirs));
            var merged = NoteMerge.Merge(b, o, t);
            var units = merged.Text.Split(gap);
            foreach (var unit in ours.Concat(theirs).Except(start))
                Assert.True(units.Count(u => u == unit) == 1, $"seed {seed}: '{unit}' in\n{merged.Text}\n--base\n{b}\n--ours\n{o}\n--theirs\n{t}");
            foreach (var unit in start.Where(u => !ours.Contains(u) || !theirs.Contains(u)))
                Assert.True(!units.Contains(unit), $"seed {seed}: '{unit}' came back");
            var again = NoteMerge.Merge(b, merged.Text, t);
            Assert.True(again.Text == merged.Text, $"seed {seed}: repeated\n{merged.Text}\n--then\n{again.Text}\n--base\n{b}\n--ours\n{o}\n--theirs\n{t}");
        }
    }
}
