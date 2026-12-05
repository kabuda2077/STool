using STool.Core.Clipboard;
using STool.Core.Configuration;
using STool.Core.Diagnostics;
using Xunit;

namespace STool.Core.Tests;

public sealed class ClipboardRepositoryTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "STool_ClipTests_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void AddOrBump_DeduplicatesAndPreservesFavoriteWhileBumpingToTop()
    {
        var paths = new PortablePaths(_tempRoot);
        using var repo = new ClipboardRepository(paths, new DiagnosticLogger(paths));
        Assert.True(repo.Initialize());

        var first = repo.AddOrBump(ClipboardCapturePayload.FromText("alpha note", "Code.exe"), 100);
        Assert.NotNull(first);
        Assert.True(repo.SetFavorite(first!.Id, true));

        Thread.Sleep(15);
        _ = repo.AddOrBump(ClipboardCapturePayload.FromText("beta note", "Notepad.exe"), 100);

        Thread.Sleep(15);
        var bumped = repo.AddOrBump(ClipboardCapturePayload.FromText("alpha note", "Terminal.exe"), 100);
        Assert.NotNull(bumped);
        Assert.Equal(first.Id, bumped!.Id);
        Assert.True(bumped.IsFavorite);

        var rows = repo.Query(ClipboardFilterKind.All, null);
        Assert.Equal(2, rows.Count);
        Assert.Equal(first.Id, rows[0].Id);
    }

    [Fact]
    public void Query_SupportsFts5AndCjkSubstringSearch()
    {
        var paths = new PortablePaths(_tempRoot);
        using var repo = new ClipboardRepository(paths, new DiagnosticLogger(paths));
        Assert.True(repo.Initialize());

        repo.AddOrBump(ClipboardCapturePayload.FromText("重构 STool 剪贴板全文索引模块", "Code.exe"), 100);
        repo.AddOrBump(ClipboardCapturePayload.FromText("Hello Avalonia design system", "Rider.exe"), 100);

        var cjkHits = repo.Query(ClipboardFilterKind.All, "全文索引");
        var enHits = repo.Query(ClipboardFilterKind.All, "Avalonia");
        var appHits = repo.Query(ClipboardFilterKind.All, "Rider.exe");

        Assert.Single(cjkHits);
        Assert.Single(enHits);
        Assert.Single(appHits);
    }

    [Fact]
    public void PruningAndClearNonFavorites_PreserveFavoriteRecords()
    {
        var paths = new PortablePaths(_tempRoot);
        using var repo = new ClipboardRepository(paths, new DiagnosticLogger(paths));
        Assert.True(repo.Initialize());

        var fav = repo.AddOrBump(ClipboardCapturePayload.FromText("keep forever", "Code.exe"), 2);
        Assert.NotNull(fav);
        repo.SetFavorite(fav!.Id, true);

        Thread.Sleep(10);
        repo.AddOrBump(ClipboardCapturePayload.FromText("item 1", "Code.exe"), 2);
        Thread.Sleep(10);
        repo.AddOrBump(ClipboardCapturePayload.FromText("item 2", "Code.exe"), 2);
        Thread.Sleep(10);
        repo.AddOrBump(ClipboardCapturePayload.FromText("item 3", "Code.exe"), 2);

        // 1 favorite + 2 capped non-favorites = 3 total
        Assert.Equal(3, repo.GetTotalCount());

        var cleared = repo.ClearNonFavorites();
        Assert.Equal(2, cleared);
        Assert.Equal(1, repo.GetTotalCount());
        Assert.Equal(fav.Id, repo.Query(ClipboardFilterKind.Favorites, null)[0].Id);
    }

    [Fact]
    public void Initialize_CorruptedDatabase_BacksUpAndDisablesWithoutDeletingImages()
    {
        var paths = new PortablePaths(_tempRoot);
        Directory.CreateDirectory(paths.DataDirectory);
        Directory.CreateDirectory(paths.ClipboardImagesDirectory);

        var protectedImage = Path.Combine(paths.ClipboardImagesDirectory, "precious.png");
        File.WriteAllBytes(protectedImage, [0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4]);
        File.WriteAllText(paths.ClipboardDbPath, "THIS IS NOT A VALID SQLITE DATABASE FILE!!!");

        using var repo = new ClipboardRepository(paths, new DiagnosticLogger(paths));
        var ok = repo.Initialize();

        Assert.False(ok);
        Assert.True(repo.IsDisabledDueToCorruption);
        Assert.NotNull(repo.CorruptionWarning);
        Assert.NotEmpty(Directory.GetFiles(paths.DataDirectory, "clipboard.db.corrupt.*"));
        // Disk images MUST NEVER be touched or deleted when DB is corrupt.
        Assert.True(File.Exists(protectedImage));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }
}
