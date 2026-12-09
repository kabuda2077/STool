using Microsoft.Win32;

namespace STool.Platform.Windows;

public sealed class AutoStartManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "STool";

    public const string SilentArg = "--silent";

    public static string? GetCurrentExecutablePath() => Environment.ProcessPath;

    public static (bool Success, string? ErrorMessage) Sync(bool enabled)
    {
        try
        {
            if (!enabled)
            {
                using var existingKey = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
                if (existingKey?.GetValue(ValueName) is null)
                {
                    return (true, null);
                }
            }

            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                            ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key is null)
            {
                return (false, "无法打开注册表启动项");
            }

            if (enabled)
            {
                var exePath = GetCurrentExecutablePath();
                if (string.IsNullOrWhiteSpace(exePath))
                {
                    return (false, "无法获取当前可执行文件路径");
                }

                var fileName = Path.GetFileName(exePath);
                if (string.Equals(fileName, "dotnet.exe", StringComparison.OrdinalIgnoreCase))
                {
                    return (false, "仅打包后的独立程序支持开机自启");
                }

                var expectedValue = $"\"{exePath}\" {SilentArg}";
                var currentValue = key.GetValue(ValueName) as string;
                if (!string.Equals(currentValue, expectedValue, StringComparison.OrdinalIgnoreCase))
                {
                    key.SetValue(ValueName, expectedValue, RegistryValueKind.String);
                }
            }
            else
            {
                if (key.GetValue(ValueName) is not null)
                {
                    key.DeleteValue(ValueName, throwOnMissingValue: false);
                }
            }

            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, $"更新开机自启失败：{ex.Message}");
        }
    }
}
