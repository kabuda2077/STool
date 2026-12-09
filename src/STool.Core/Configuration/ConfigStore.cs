using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace STool.Core.Configuration;

public enum ConfigLoadStatus
{
    Loaded,
    CreatedDefault,
    RecoveredFromBackup,
    ResetAfterCorruption,
    IoError
}

public sealed record ConfigLoadResult(
    AppConfig Config,
    ConfigLoadStatus Status,
    string? WarningMessage = null);

public sealed class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly PortablePaths _paths;
    private readonly object _ioLock = new();
    private AppConfig _current = AppConfig.CreateDefault();

    public ConfigStore(PortablePaths paths)
    {
        _paths = paths;
    }

    public AppConfig Current
    {
        get
        {
            lock (_ioLock)
            {
                return _current;
            }
        }
    }

    public event Action<AppConfig>? ConfigChanged;

    public ConfigLoadResult Load()
    {
        lock (_ioLock)
        {
            if (!File.Exists(_paths.ConfigPath))
            {
                if (File.Exists(_paths.ConfigBackupPath))
                {
                    if (TryDeserializeFile(_paths.ConfigBackupPath, out var backupConfig, out var isJsonError))
                    {
                        _current = Normalize(backupConfig!);
                        return new ConfigLoadResult(
                            _current,
                            ConfigLoadStatus.RecoveredFromBackup,
                            "主配置缺失，已从备份恢复");
                    }

                    if (!isJsonError)
                    {
                        return new ConfigLoadResult(
                            _current,
                            ConfigLoadStatus.IoError,
                            "无法读取备份配置，请检查文件权限或占用");
                    }
                }

                _current = Normalize(AppConfig.CreateDefault());
                return new ConfigLoadResult(_current, ConfigLoadStatus.CreatedDefault);
            }

            if (TryDeserializeFile(_paths.ConfigPath, out var config, out var primaryJsonCorrupt))
            {
                _current = Normalize(config!);
                return new ConfigLoadResult(_current, ConfigLoadStatus.Loaded);
            }

            // Never overwrite a valid config on transient IO errors.
            if (!primaryJsonCorrupt)
            {
                return new ConfigLoadResult(
                    _current,
                    ConfigLoadStatus.IoError,
                    "配置文件不可访问，未覆盖磁盘文件");
            }

            // Only fall back to .bak when primary JSON is genuinely corrupted.
            if (File.Exists(_paths.ConfigBackupPath) &&
                TryDeserializeFile(_paths.ConfigBackupPath, out var recovered, out _))
            {
                BackupCorruptedFile(_paths.ConfigPath);
                _current = Normalize(recovered!);
                return new ConfigLoadResult(
                    _current,
                    ConfigLoadStatus.RecoveredFromBackup,
                    "配置损坏，已从备份恢复");
            }

            BackupCorruptedFile(_paths.ConfigPath);
            _current = Normalize(AppConfig.CreateDefault());
            return new ConfigLoadResult(
                _current,
                ConfigLoadStatus.ResetAfterCorruption,
                "配置损坏且无备份，已重置为默认");
        }
    }

    public void Save(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var normalized = Normalize(CloneConfig(config));

        lock (_ioLock)
        {
            SaveLocked(normalized);
        }

        ConfigChanged?.Invoke(normalized);
    }

    public AppConfig Update(Action<AppConfig> mutator)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        AppConfig updated;
        lock (_ioLock)
        {
            var copy = CloneConfig(_current);
            mutator(copy);
            updated = Normalize(copy);
            SaveLocked(updated);
        }

        ConfigChanged?.Invoke(updated);
        return updated;
    }

    private void SaveLocked(AppConfig normalized)
    {
        Directory.CreateDirectory(_paths.DataDirectory);
        var json = JsonSerializer.Serialize(normalized, JsonOptions);
        var tempPath = _paths.ConfigPath + ".tmp";

        using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
        {
            writer.Write(json);
            writer.Flush();
            fs.Flush(flushToDisk: true);
        }

        if (File.Exists(_paths.ConfigPath))
        {
            File.Replace(tempPath, _paths.ConfigPath, _paths.ConfigBackupPath, ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(tempPath, _paths.ConfigPath);
        }

        _current = normalized;
    }

    private static AppConfig CloneConfig(AppConfig source)
    {
        var json = JsonSerializer.Serialize(source, JsonOptions);
        return JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) ?? AppConfig.CreateDefault();
    }

    private static bool TryDeserializeFile(string path, out AppConfig? config, out bool isJsonCorruption)
    {
        config = null;
        isJsonCorruption = false;
        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(text))
            {
                isJsonCorruption = true;
                return false;
            }

            var parsed = JsonSerializer.Deserialize<AppConfig>(text, JsonOptions);
            if (parsed is null)
            {
                isJsonCorruption = true;
                return false;
            }

            config = parsed;
            return true;
        }
        catch (JsonException)
        {
            isJsonCorruption = true;
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            isJsonCorruption = false;
            return false;
        }
    }

    private static void BackupCorruptedFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                File.Copy(path, $"{path}.corrupt.{stamp}", overwrite: true);
            }
        }
        catch
        {
            // Best-effort backup of corrupted file.
        }
    }

    private static AppConfig Normalize(AppConfig config)
    {
        config.SchemaVersion = 2;
        config.General ??= new GeneralSettings();
        config.General.Hotkeys ??= HotkeySettings.CreateDefaults();
        config.Clipboard ??= new ClipboardSettings();
        config.Clipboard.ExcludedApps ??= [];
        config.Clipboard.MaxHistoryItems = config.Clipboard.MaxHistoryItems switch
        {
            500 or 1000 or 3000 or 5000 => config.Clipboard.MaxHistoryItems,
            <= 0 => 1000,
            _ => config.Clipboard.MaxHistoryItems
        };
        config.RecognitionTranslation ??= new RecognitionTranslationSettings();
        config.AiConnections ??= [];
        config.Lan ??= new LanSettings();
        if (config.Lan.PreferredPort is < 1024 or > 65535)
        {
            config.Lan.PreferredPort = 17654;
        }

        return config;
    }
}
