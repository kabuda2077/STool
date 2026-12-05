using System.Diagnostics;

namespace STool.Platform.Windows;

public static class WindowsShellHelper
{
    public static void OpenFolder(string directoryPath)
    {
        Directory.CreateDirectory(directoryPath);
        Process.Start(new ProcessStartInfo
        {
            FileName = directoryPath,
            UseShellExecute = true
        });
    }
}
