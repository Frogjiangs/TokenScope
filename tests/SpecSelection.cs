internal static class SpecSelection
{
    public static bool TrySelect(
        IEnumerable<(string Name, Func<Task> Run)> specs,
        string[] args,
        string suite,
        out List<(string Name, Func<Task> Run)> selected)
    {
        const string prefix = "--part=";
        var filters = new List<string>();
        var part = 1;
        var count = 1;
        var hasPart = false;
        foreach (var arg in args)
        {
            if (string.IsNullOrWhiteSpace(arg))
                continue;
            if (!arg.StartsWith(prefix, StringComparison.Ordinal))
            {
                filters.Add(arg);
                continue;
            }

            if (hasPart || arg[prefix.Length..].Split('/') is not [var k, var n]
                || !int.TryParse(k, out part) || !int.TryParse(n, out count)
                || part < 1 || part > count)
            {
                Console.Error.WriteLine("Expected one --part=k/n with 1 <= k <= n.");
                selected = [];
                return false;
            }
            hasPart = true;
        }

        if (filters.Count > 0)
            specs = specs.Where(spec => filters.Any(filter =>
                spec.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)));
        // For example, --part=2/4 runs the second match and every fourth match after it.
        selected = specs.Where((_, index) => index % count == part - 1).ToList();
        if (selected.Count > 0)
            return true;

        Console.Error.WriteLine($"No {suite} spec matched the requested filter.");
        return false;
    }
}
