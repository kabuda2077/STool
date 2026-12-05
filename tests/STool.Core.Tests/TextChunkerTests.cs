using System.Text;
using STool.Core.Translation;
using Xunit;

namespace STool.Core.Tests;

public sealed class TextChunkerTests
{
    [Fact]
    public void Split_EnforcesBothCharAndUtf8ByteLimits_OnCjkText()
    {
        var text = string.Concat(Enumerable.Repeat("中文测试句子。", 60)); // 420 chars, ~1260 UTF-8 bytes

        var chunks = TextChunker.Split(text, maxChars: 200, maxUtf8Bytes: 300);

        Assert.True(chunks.Count >= 5);
        Assert.Equal(text, string.Concat(chunks));
        Assert.All(chunks, c =>
        {
            Assert.True(c.Length <= 200);
            Assert.True(Encoding.UTF8.GetByteCount(c) <= 300);
        });
    }

    [Fact]
    public void Split_NeverSplitsSurrogatePairs()
    {
        var text = string.Concat(Enumerable.Repeat("🚀", 40)); // 80 UTF-16 chars, 160 UTF-8 bytes

        var chunks = TextChunker.Split(text, maxChars: 17, maxUtf8Bytes: 66);

        Assert.Equal(text, string.Concat(chunks));
        Assert.All(chunks, c =>
        {
            Assert.False(char.IsLowSurrogate(c[0]));
            Assert.False(char.IsHighSurrogate(c[^1]));
        });
    }

    [Fact]
    public void Split_PrefersParagraphBoundariesWhenAvailable()
    {
        var p1 = new string('a', 60) + "\n\n";
        var p2 = new string('b', 60);
        var chunks = TextChunker.Split(p1 + p2, maxChars: 80, maxUtf8Bytes: 200);

        Assert.Equal(2, chunks.Count);
        Assert.Equal(p1, chunks[0]);
        Assert.Equal(p2, chunks[1]);
    }
}
