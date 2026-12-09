using System.Diagnostics;

namespace STool.Platform.Windows;

public static class WindowsShellHelper
{
    public static bool OpenFolder(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return false;
        }

        try
        {
            if (File.Exists(directoryPath))
            {
                return false;
            }

            Directory.CreateDirectory(directoryPath);
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = directoryPath,
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }
}
