namespace STool.Core.Configuration;

public sealed class PortablePaths
{
    public PortablePaths(string? baseDirectory = null)
    {
        BaseDirectory = string.IsNullOrWhiteSpace(baseDirectory)
            ? AppContext.BaseDirectory
            : Path.GetFullPath(baseDirectory);

        DataDirectory = Path.Combine(BaseDirectory, "Data");
        ConfigPath = Path.Combine(DataDirectory, "config.json");
        ConfigBackupPath = Path.Combine(DataDirectory, "config.json.bak");
        SecureKeyPath = Path.Combine(DataDirectory, "secure.key");
        LogsDirectory = Path.Combine(DataDirectory, "logs");
        ClipboardDbPath = Path.Combine(DataDirectory, "clipboard.db");
        ClipboardImagesDirectory = Path.Combine(DataDirectory, "clipboard_images");
    }

    public string BaseDirectory { get; }
    public string DataDirectory { get; }
    public string ConfigPath { get; }
    public string ConfigBackupPath { get; }
    public string SecureKeyPath { get; }
    public string LogsDirectory { get; }
    public string ClipboardDbPath { get; }
    public string ClipboardImagesDirectory { get; }

    public (bool Writable, string? ErrorMessage) EnsureDataDirectoryWritable()
    {
        try
        {
            Directory.CreateDirectory(DataDirectory);
            var probePath = Path.Combine(DataDirectory, $".write-probe-{Guid.NewGuid():N}.tmp");
            using (var fs = new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.WriteByte(0x53);
                fs.Flush(true);
            }

            File.Delete(probePath);
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, $"数据目录不可写（{DataDirectory}）：{ex.Message}");
        }
    }
}
