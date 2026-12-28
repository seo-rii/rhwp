namespace Rhwp.WinUI;

internal static class StatusNavigation
{
    // Sections are ordered by physical page. Lower-bound search also handles a section
    // spanning thousands of pages without asking the native worker to lay out every page.
    internal static async Task<uint?> FindSectionStartAsync(uint count, uint section, Func<uint, Task<uint?>> read)
    {
        uint low = 0, high = count;
        uint? result = null;
        while (low < high)
        {
            uint middle = low + (high - low) / 2;
            if (await read(middle) is not uint found)
                return null;
            if (found < section)
                low = middle + 1;
            else
            {
                if (found == section)
                    result = middle;
                high = middle;
            }
        }
        return result;
    }
}
