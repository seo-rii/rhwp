using Rhwp.WinUI;

internal static class StatusNavigationSmoke
{
    internal static async Task RunAsync()
    {
        const uint count = 80_000;
        uint probes = 0;
        Task<uint?> Section(uint index)
        {
            if (index >= count || ++probes > 17)
                throw new InvalidOperationException("Section search exceeded the binary-search bound.");
            return Task.FromResult<uint?>(index < 35_909 ? 0u : index == 35_909 ? 1u : 3u);
        }
        foreach ((uint section, uint? first) in new (uint, uint?)[] { (0, 0), (1, 35909), (2, null), (3, 35910), (4, null) })
        {
            probes = 0;
            if (await StatusNavigation.FindSectionStartAsync(count, section, Section) != first)
                throw new InvalidOperationException($"Incorrect first page for section {section}.");
        }
        if (await StatusNavigation.FindSectionStartAsync(1, 0, _ => Task.FromResult<uint?>(null)) is not null)
            throw new InvalidOperationException("Missing native section metadata was treated as a navigable page.");
        Console.WriteLine("Status navigation: first, middle, skipped, last and missing sections within 17 probes for 80,000 pages.");
    }
}
