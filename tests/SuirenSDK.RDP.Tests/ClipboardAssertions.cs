// The clipboard suites run serially. Count successful behavior checks, never PASS summaries,
// fixture/event plumbing, individual packet fragments or repeated checks of the same prefix.
internal static class ClipboardAssertions
{
    private static readonly SortedDictionary<string, int> Counts = new(StringComparer.Ordinal);

    internal static void Require(bool condition, string category)
    {
        if (!condition) throw new Exception($"Clipboard assertion failed ({category}).");
        Counts[category] = checked(Counts.GetValueOrDefault(category) + 1);
    }

    internal static void Report()
    {
        foreach (var (category, count) in Counts) Console.WriteLine($"ASSERT {category} {count}");
        Counts.Clear();
    }
}
