using System.Text.RegularExpressions;
using System.Windows;

namespace NT.App;

/// <summary>Categories for changelog release changes.</summary>
public enum ChangeCategory
{
    Feature,
    Engine,
    Improvement,
    BugFix,
    Security,
    Update
}

/// <summary>A single parsed change item. Zero brush dependencies for dynamic runtime theme safety.</summary>
public sealed record ReleaseChangeItem(
    ChangeCategory Category,
    string Title,
    string Description,
    bool IsHero = false)
{
    public string CategoryText => Category switch
    {
        ChangeCategory.Feature => "FEATURE",
        ChangeCategory.Engine => "ENGINE",
        ChangeCategory.Improvement => "IMPROVEMENT",
        ChangeCategory.BugFix => "FIX",
        ChangeCategory.Security => "SECURITY",
        _ => "UPDATE"
    };

    public FlowDirection Direction => Ui.DirectionOf(string.IsNullOrEmpty(Description) ? Title : Description);
}

/// <summary>Parses Markdown release notes into structured change items with Hero extraction and fallback rules.</summary>
public static class ChangelogParser
{
    private static readonly string[] TitleSeparators = new[] { ": ", " — ", " - " };

    public static string CleanMarkdown(string s) =>
        Regex.Replace(Regex.Replace(s, @"\[([^\]]+)\]\([^)]+\)", "$1"), @"[`*_]{1,3}", "").Trim();

    /// <summary>Splits a bullet line into title and description using space-delimited separators (": ", " — ", " - ").</summary>
    public static (string Title, string Description) SplitTitleAndDescription(string text)
    {
        int bestIndex = -1;
        string? bestSep = null;

        foreach (var sep in TitleSeparators)
        {
            int idx = text.IndexOf(sep, StringComparison.Ordinal);
            if (idx >= 0 && (bestIndex == -1 || idx < bestIndex))
            {
                bestIndex = idx;
                bestSep = sep;
            }
        }

        if (bestIndex >= 0 && bestSep != null)
        {
            string title = CleanMarkdown(text[..bestIndex]);
            string desc = CleanMarkdown(text[(bestIndex + bestSep.Length)..]);
            return (title, desc);
        }

        return (CleanMarkdown(text), string.Empty);
    }

    /// <summary>
    /// Parses Markdown release body into a hero item and list of change items.
    /// The hero item (if any) is extracted and removed from the list to avoid duplicate display.
    /// </summary>
    public static (ReleaseChangeItem? Hero, List<ReleaseChangeItem> Items) Parse(string? markdown)
    {
        var items = new List<ReleaseChangeItem>();
        if (string.IsNullOrWhiteSpace(markdown)) return (null, items);

        var rawLines = markdown.Replace("\r", "").Split('\n');
        ChangeCategory currentCat = ChangeCategory.Update;

        // Pre-process: join wrapped bullet lines (lines that start with 2+ spaces or tabs following a bullet)
        var processedLines = new List<(string Line, bool IsBullet)>();
        foreach (var raw in rawLines)
        {
            var line = raw.TrimEnd();
            if (line.Trim().Length == 0) continue;

            var bullet = Regex.Match(line, @"^\s*[-*+]\s+(.*)$");
            if (bullet.Success)
            {
                processedLines.Add((bullet.Groups[1].Value, true));
            }
            else if (processedLines.Count > 0 && processedLines[^1].IsBullet && (raw.StartsWith("  ") || raw.StartsWith("\t")))
            {
                var prev = processedLines[^1];
                processedLines[^1] = (prev.Line + " " + line.Trim(), true);
            }
            else
            {
                processedLines.Add((line.Trim(), false));
            }
        }

        foreach (var (line, isBullet) in processedLines)
        {
            if (line.StartsWith('#'))
            {
                var h = line.TrimStart('#').Trim();
                if (h.StartsWith("What's new", StringComparison.OrdinalIgnoreCase) ||
                    h.StartsWith("Changelog", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (h.Contains("Feature", StringComparison.OrdinalIgnoreCase) ||
                    h.Contains("Added", StringComparison.OrdinalIgnoreCase) ||
                    h.Contains("New", StringComparison.OrdinalIgnoreCase))
                {
                    currentCat = ChangeCategory.Feature;
                }
                else if (h.Contains("Engine", StringComparison.OrdinalIgnoreCase) ||
                         h.Contains("Core", StringComparison.OrdinalIgnoreCase) ||
                         h.Contains("Torrent", StringComparison.OrdinalIgnoreCase))
                {
                    currentCat = ChangeCategory.Engine;
                }
                else if (h.Contains("Fix", StringComparison.OrdinalIgnoreCase) ||
                         h.Contains("Bug", StringComparison.OrdinalIgnoreCase))
                {
                    currentCat = ChangeCategory.BugFix;
                }
                else if (h.Contains("Security", StringComparison.OrdinalIgnoreCase))
                {
                    currentCat = ChangeCategory.Security;
                }
                else if (h.Contains("Improve", StringComparison.OrdinalIgnoreCase) ||
                         h.Contains("Perf", StringComparison.OrdinalIgnoreCase))
                {
                    currentCat = ChangeCategory.Improvement;
                }
                continue;
            }

            if (isBullet)
            {
                var (title, desc) = SplitTitleAndDescription(line);
                if (!string.IsNullOrEmpty(title) || !string.IsNullOrEmpty(desc))
                {
                    items.Add(new ReleaseChangeItem(currentCat, title, desc));
                }
            }
        }

        // Fallback Rule: If no items were parsed from bullets, fall back to treating non-empty non-header lines as items
        if (items.Count == 0)
        {
            foreach (var (line, _) in processedLines)
            {
                if (line.StartsWith('#')) continue;
                var cleaned = CleanMarkdown(line);
                if (string.IsNullOrWhiteSpace(cleaned)) continue;
                if (cleaned.StartsWith("See the", StringComparison.OrdinalIgnoreCase) && cleaned.Contains("changelog", StringComparison.OrdinalIgnoreCase)) continue;

                var (title, desc) = SplitTitleAndDescription(cleaned);
                items.Add(new ReleaseChangeItem(ChangeCategory.Update, title, desc));
            }
        }

        // Hero Selection: Pick first Feature, mark as Hero, and remove from items so it is never displayed twice!
        ReleaseChangeItem? hero = null;
        int heroIndex = items.FindIndex(i => i.Category == ChangeCategory.Feature);
        if (heroIndex >= 0)
        {
            hero = items[heroIndex] with { IsHero = true };
            items.RemoveAt(heroIndex);
        }

        return (hero, items);
    }
}
