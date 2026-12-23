using System.ComponentModel;
using System.Diagnostics;

namespace SnowDepot;

public static class GameLocator
{
    /// <summary>Файл игры, если он известен без поиска по дискам: из запущенной игры.</summary>
    public static string? FromRunningGame()
    {
        foreach (var process in Process.GetProcessesByName("SnowRunner"))
        {
            using (process)
            {
                try
                {
                    if (process.MainModule?.FileName is { } file) return file;
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { /* Нет доступа к процессу. */ }
            }
        }
        return null;
    }
}
