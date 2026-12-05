using System.Text;

namespace STool.Core.Translation;

/// <summary>
/// Splits long text under dual UTF-8 byte length and UTF-16 character length caps
/// without splitting surrogate pairs or losing paragraph separators.
/// </summary>
public static class TextChunker
{
    public static IReadOnlyList<string> Split(string text, int maxChars = 2000, int maxUtf8Bytes = 4000)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(maxChars, 16);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxUtf8Bytes, 64);

        if (Fits(text, maxChars, maxUtf8Bytes))
        {
            return [text];
        }

        var result = new List<string>();
        var pos = 0;

        while (pos < text.Length)
        {
            var maxEnd = FindMaxFittingEnd(text, pos, maxChars, maxUtf8Bytes);
            if (maxEnd >= text.Length)
            {
                result.Add(text[pos..]);
                break;
            }

            var splitAt = FindNaturalBreak(text, pos, maxEnd);
            if (splitAt <= pos)
            {
                splitAt = maxEnd;
            }

            result.Add(text[pos..splitAt]);
            pos = splitAt;
        }

        return result;
    }

    private static bool Fits(string value, int maxChars, int maxUtf8Bytes) =>
        value.Length <= maxChars && Encoding.UTF8.GetByteCount(value) <= maxUtf8Bytes;

    private static int FindMaxFittingEnd(string text, int start, int maxChars, int maxUtf8Bytes)
    {
        var limit = Math.Min(text.Length, start + maxChars);
        var bytes = 0;
        var i = start;

        while (i < limit)
        {
            var step = 1;
            int runeBytes;

            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                if (i + 2 > limit)
                {
                    break;
                }

                step = 2;
                runeBytes = 4;
            }
            else
            {
                runeBytes = GetUtf8ByteCount(text[i]);
            }

            if (bytes + runeBytes > maxUtf8Bytes)
            {
                break;
            }

            bytes += runeBytes;
            i += step;
        }

        return i == start ? Math.Min(text.Length, start + 1) : i;
    }

    private static int FindNaturalBreak(string text, int start, int maxEnd)
    {
        var minAcceptable = start + (maxEnd - start) / 3;

        // 1. Prefer paragraph break (\n\n)
        for (var i = maxEnd - 1; i >= minAcceptable + 1; i--)
        {
            if (text[i] == '\n' && text[i - 1] == '\n')
            {
                return i + 1;
            }
        }

        // 2. Prefer line break (\n)
        for (var i = maxEnd - 1; i >= minAcceptable; i--)
        {
            if (text[i] == '\n')
            {
                return i + 1;
            }
        }

        // 3. Prefer sentence boundary
        for (var i = maxEnd - 1; i >= minAcceptable; i--)
        {
            var c = text[i];
            if (c is '。' or '！' or '？' or '；' ||
                ((c is '.' or '!' or '?' or ';') && (i + 1 >= text.Length || char.IsWhiteSpace(text[i + 1]))))
            {
                return i + 1;
            }
        }

        // 4. Prefer whitespace
        for (var i = maxEnd - 1; i >= minAcceptable; i--)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                return i + 1;
            }
        }

        return maxEnd;
    }

    private static int GetUtf8ByteCount(char ch) => ch switch
    {
        <= '\u007F' => 1,
        <= '\u07FF' => 2,
        _ => 3
    };
}
