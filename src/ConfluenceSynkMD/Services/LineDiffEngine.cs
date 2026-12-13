using ConfluenceSynkMD.Models;

namespace ConfluenceSynkMD.Services;

/// <summary>
/// Dependency-free line-based diff engine producing unified diff entries and
/// added/removed line counts. Used by <c>--dry-run</c> planning and designed
/// to power side-by-side / unified diff views in the upcoming Web UI.
/// </summary>
public static class LineDiffEngine
{
    private const int MaxLcsMatrixCells = 2_000_000;

    /// <summary>
    /// Computes line-level diff entries between <paramref name="oldText"/> and <paramref name="newText"/>.
    /// Returns only changed hunks with <paramref name="contextLines"/> surrounding context lines.
    /// </summary>
    public static (IReadOnlyList<DiffLine> Lines, int AddedCount, int RemovedCount) ComputeDiff(
        string? oldText,
        string? newText,
        int contextLines = 3)
    {
        var oldLines = SplitLines(oldText);
        var newLines = SplitLines(newText);

        if (oldLines.Length == 0 && newLines.Length == 0)
        {
            return (Array.Empty<DiffLine>(), 0, 0);
        }

        var rawDiff = ComputeRawDiff(oldLines, newLines);
        var added = 0;
        var removed = 0;

        foreach (var line in rawDiff)
        {
            if (line.Kind == DiffLineKind.Added) added++;
            else if (line.Kind == DiffLineKind.Removed) removed++;
        }

        if (added == 0 && removed == 0)
        {
            return (Array.Empty<DiffLine>(), 0, 0);
        }

        if (contextLines < 0)
        {
            return (rawDiff, added, removed);
        }

        var filtered = FilterContext(rawDiff, contextLines);
        return (filtered, added, removed);
    }

    private static List<DiffLine> ComputeRawDiff(string[] oldLines, string[] newLines)
    {
        // Trim common prefix and suffix to keep the DP table tiny on real documents.
        var prefix = 0;
        var minLen = Math.Min(oldLines.Length, newLines.Length);
        while (prefix < minLen && string.Equals(oldLines[prefix], newLines[prefix], StringComparison.Ordinal))
        {
            prefix++;
        }

        var oldEnd = oldLines.Length - 1;
        var newEnd = newLines.Length - 1;
        while (oldEnd >= prefix && newEnd >= prefix
               && string.Equals(oldLines[oldEnd], newLines[newEnd], StringComparison.Ordinal))
        {
            oldEnd--;
            newEnd--;
        }

        var result = new List<DiffLine>(oldLines.Length + newLines.Length);

        for (var i = 0; i < prefix; i++)
        {
            result.Add(new DiffLine(DiffLineKind.Context, oldLines[i], i + 1, i + 1));
        }

        var midOldLen = oldEnd - prefix + 1;
        var midNewLen = newEnd - prefix + 1;

        if (midOldLen > 0 && midNewLen > 0)
        {
            if ((long)midOldLen * midNewLen <= MaxLcsMatrixCells)
            {
                AppendLcsDiff(result, oldLines, newLines, prefix, midOldLen, midNewLen);
            }
            else
            {
                // Fallback for gigantic documents: emit removals followed by additions.
                for (var i = 0; i < midOldLen; i++)
                    result.Add(new DiffLine(DiffLineKind.Removed, oldLines[prefix + i], prefix + i + 1, null));
                for (var j = 0; j < midNewLen; j++)
                    result.Add(new DiffLine(DiffLineKind.Added, newLines[prefix + j], null, prefix + j + 1));
            }
        }
        else if (midOldLen > 0)
        {
            for (var i = 0; i < midOldLen; i++)
                result.Add(new DiffLine(DiffLineKind.Removed, oldLines[prefix + i], prefix + i + 1, null));
        }
        else if (midNewLen > 0)
        {
            for (var j = 0; j < midNewLen; j++)
                result.Add(new DiffLine(DiffLineKind.Added, newLines[prefix + j], null, prefix + j + 1));
        }

        var suffixCount = oldLines.Length - 1 - oldEnd;
        for (var s = 0; s < suffixCount; s++)
        {
            var oldIdx = oldEnd + 1 + s;
            var newIdx = newEnd + 1 + s;
            result.Add(new DiffLine(DiffLineKind.Context, oldLines[oldIdx], oldIdx + 1, newIdx + 1));
        }

        return result;
    }

    private static void AppendLcsDiff(
        List<DiffLine> result,
        string[] oldLines,
        string[] newLines,
        int offset,
        int m,
        int n)
    {
        var dp = new int[m + 1, n + 1];
        for (var i = m - 1; i >= 0; i--)
        {
            for (var j = n - 1; j >= 0; j--)
            {
                if (string.Equals(oldLines[offset + i], newLines[offset + j], StringComparison.Ordinal))
                {
                    dp[i, j] = dp[i + 1, j + 1] + 1;
                }
                else
                {
                    dp[i, j] = dp[i + 1, j] >= dp[i, j + 1] ? dp[i + 1, j] : dp[i, j + 1];
                }
            }
        }

        var x = 0;
        var y = 0;
        while (x < m && y < n)
        {
            if (string.Equals(oldLines[offset + x], newLines[offset + y], StringComparison.Ordinal))
            {
                result.Add(new DiffLine(DiffLineKind.Context, oldLines[offset + x], offset + x + 1, offset + y + 1));
                x++;
                y++;
            }
            else if (dp[x + 1, y] >= dp[x, y + 1])
            {
                result.Add(new DiffLine(DiffLineKind.Removed, oldLines[offset + x], offset + x + 1, null));
                x++;
            }
            else
            {
                result.Add(new DiffLine(DiffLineKind.Added, newLines[offset + y], null, offset + y + 1));
                y++;
            }
        }

        while (x < m)
        {
            result.Add(new DiffLine(DiffLineKind.Removed, oldLines[offset + x], offset + x + 1, null));
            x++;
        }

        while (y < n)
        {
            result.Add(new DiffLine(DiffLineKind.Added, newLines[offset + y], null, offset + y + 1));
            y++;
        }
    }

    private static List<DiffLine> FilterContext(List<DiffLine> raw, int contextLines)
    {
        var keep = new bool[raw.Count];
        for (var i = 0; i < raw.Count; i++)
        {
            if (raw[i].Kind != DiffLineKind.Context)
            {
                var start = Math.Max(0, i - contextLines);
                var end = Math.Min(raw.Count - 1, i + contextLines);
                for (var k = start; k <= end; k++)
                {
                    keep[k] = true;
                }
            }
        }

        var filtered = new List<DiffLine>();
        for (var i = 0; i < raw.Count; i++)
        {
            if (keep[i])
            {
                filtered.Add(raw[i]);
            }
        }

        return filtered;
    }

    private static string[] SplitLines(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return Array.Empty<string>();

        if (text.IndexOf('\r') < 0)
            return text.Split('\n');

        return text.Replace("\r\n", "\n", StringComparison.Ordinal)
                   .Replace('\r', '\n')
                   .Split('\n');
    }
}
