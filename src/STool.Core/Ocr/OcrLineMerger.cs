using System.Text;

namespace STool.Core.Ocr;

/// <summary>
/// Merges spatially adjacent OCR lines into coherent paragraph blocks
/// so translation preserves full sentence context and renders cleanly in-place.
/// </summary>
public static class OcrLineMerger
{
    public static IReadOnlyList<MergedOcrBlock> Merge(IReadOnlyList<OcrTextLine> lines)
    {
        if (lines.Count == 0) return [];

        var sorted = lines
            .Where(l => !string.IsNullOrWhiteSpace(l.Text) && l.Bounds.Width > 0 && l.Bounds.Height > 0)
            .OrderBy(l => l.Bounds.Y)
            .ThenBy(l => l.Bounds.X)
            .ToList();

        if (sorted.Count == 0) return [];

        var groups = new List<LineGroup>();

        foreach (var line in sorted)
        {
            LineGroup? best = null;
            var bestScore = double.MaxValue;

            foreach (var group in groups)
            {
                if (!CanMerge(group, line)) continue;

                var vGap = Math.Max(0, line.Bounds.Y - group.LastLineBounds.Bottom);
                if (vGap < bestScore)
                {
                    bestScore = vGap;
                    best = group;
                }
            }

            if (best is not null)
            {
                best.Add(line);
            }
            else
            {
                groups.Add(new LineGroup(line));
            }
        }

        return groups
            .OrderBy(g => g.UnionBounds.Y)
            .ThenBy(g => g.UnionBounds.X)
            .Select(g => new MergedOcrBlock(g.JoinText(), g.UnionBounds))
            .ToList();
    }

    private static bool CanMerge(LineGroup group, OcrTextLine candidate)
    {
        var prev = group.LastLineBounds;
        var avgHeight = (prev.Height + candidate.Bounds.Height) * 0.5;
        if (avgHeight <= 0) return false;

        // Height ratio must be reasonably consistent (prevents merging heading with body).
        var heightRatio = Math.Max(prev.Height, candidate.Bounds.Height) / Math.Max(1.0, Math.Min(prev.Height, candidate.Bounds.Height));
        if (heightRatio > 1.75) return false;

        // Vertical gap must be tight enough to belong to the same paragraph.
        var vGap = candidate.Bounds.Y - prev.Bottom;
        if (vGap < -avgHeight * 0.4 || vGap > avgHeight * 0.85) return false;

        // Horizontal alignment or significant X overlap (prevents merging side-by-side columns).
        var overlap = Math.Min(group.UnionBounds.Right, candidate.Bounds.Right) - Math.Max(group.UnionBounds.X, candidate.Bounds.X);
        var minWidth = Math.Min(group.UnionBounds.Width, candidate.Bounds.Width);
        var leftDiff = Math.Abs(group.UnionBounds.X - candidate.Bounds.X);

        return (minWidth > 0 && overlap / minWidth >= 0.25) || leftDiff <= avgHeight * 2.0;
    }

    private sealed class LineGroup
    {
        private readonly List<OcrTextLine> _lines = [];
        public OcrBoundingBox UnionBounds { get; private set; }
        public OcrBoundingBox LastLineBounds { get; private set; }

        public LineGroup(OcrTextLine first)
        {
            _lines.Add(first);
            UnionBounds = first.Bounds;
            LastLineBounds = first.Bounds;
        }

        public void Add(OcrTextLine line)
        {
            _lines.Add(line);
            UnionBounds = UnionBounds.Union(line.Bounds);
            LastLineBounds = line.Bounds;
        }

        public string JoinText()
        {
            var sb = new StringBuilder();
            for (var i = 0; i < _lines.Count; i++)
            {
                var part = _lines[i].Text.Trim();
                if (part.Length == 0) continue;
                if (sb.Length > 0)
                {
                    var lastChar = sb[^1];
                    var nextChar = part[0];
                    if (NeedsSpaceBetween(lastChar, nextChar))
                    {
                        sb.Append(' ');
                    }
                }

                sb.Append(part);
            }

            return sb.ToString();
        }

        private static bool NeedsSpaceBetween(char a, char b) =>
            !(IsCjk(a) && IsCjk(b)) && !char.IsWhiteSpace(a) && !char.IsWhiteSpace(b);

        private static bool IsCjk(char c) =>
            (c >= '\u4E00' && c <= '\u9FFF') ||
            (c >= '\u3040' && c <= '\u30FF');
    }
}
