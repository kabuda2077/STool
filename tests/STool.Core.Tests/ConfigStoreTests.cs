using STool.Core.Configuration;
using Xunit;

namespace STool.Core.Tests;

public sealed class ConfigStoreTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "STool_Tests_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void SaveAndLoad_RoundtripsAtomicallyAndCreatesBackup()
    {
        var paths = new PortablePaths(_tempRoot);
        var store = new ConfigStore(paths);

        var first = AppConfig.CreateDefault();
        first.Clipboard.MaxHistoryItems = 3000;
        first.General.HideTrayIcon = true;
        store.Save(first);

        Assert.True(File.Exists(paths.ConfigPath));
        Assert.False(File.Exists(paths.ConfigPath + ".tmp"));

        var second = AppConfig.CreateDefault();
        second.Clipboard.MaxHistoryItems = 5000;
        store.Save(second);

        Assert.True(File.Exists(paths.ConfigBackupPath));
        Assert.False(File.Exists(paths.ConfigPath + ".tmp"));

        var reloader = new ConfigStore(paths);
        var loaded = reloader.Load();
        Assert.Equal(ConfigLoadStatus.Loaded, loaded.Status);
        Assert.Equal(5000, loaded.Config.Clipboard.MaxHistoryItems);
    }

    [Fact]
    public void Load_CorruptedPrimaryJson_FallsBackToBackup()
    {
        var paths = new PortablePaths(_tempRoot);
        var store = new ConfigStore(paths);

        var first = AppConfig.CreateDefault();
        first.Clipboard.MaxHistoryItems = 3000;
        store.Save(first);

        var second = AppConfig.CreateDefault();
        second.Clipboard.MaxHistoryItems = 5000;
        store.Save(second);

        // Corrupt primary config.json; backup still holds first (3000).
        File.WriteAllText(paths.ConfigPath, "{ not valid json !!!");

        var reloader = new ConfigStore(paths);
        var result = reloader.Load();

        Assert.Equal(ConfigLoadStatus.RecoveredFromBackup, result.Status);
        Assert.Equal(3000, result.Config.Clipboard.MaxHistoryItems);
        Assert.NotEmpty(Directory.GetFiles(paths.DataDirectory, "config.json.corrupt.*"));
    }

    [Fact]
    public void Load_TransientIoLock_ReturnsIoErrorWithoutOverwritingConfig()
    {
        var paths = new PortablePaths(_tempRoot);
        var store = new ConfigStore(paths);

        var cfg = AppConfig.CreateDefault();
        cfg.Clipboard.MaxHistoryItems = 5000;
        store.Save(cfg);

        var originalBytes = File.ReadAllBytes(paths.ConfigPath);

        using (var _ = new FileStream(paths.ConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var reloader = new ConfigStore(paths);
            var result = reloader.Load();
            Assert.Equal(ConfigLoadStatus.IoError, result.Status);
        }

        Assert.Equal(originalBytes, File.ReadAllBytes(paths.ConfigPath));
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
