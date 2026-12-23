using System.Diagnostics;
using Microsoft.Win32;

namespace SnowDepot;

/// <summary>Куда ставится программа. Тесты подставляют свои папки и раздел реестра.</summary>
public sealed record InstallLocations(string Folder, string StartMenu, string Desktop, string RegistryKey)
{
    public static InstallLocations Default(AppPaths paths) => new(
        Path.Combine(paths.LocalAppData, "Programs", "SnowDepot"),
        Environment.GetFolderPath(Environment.SpecialFolder.Programs),
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        @"Software\Microsoft\Windows\CurrentVersion\Uninstall\SnowDepot");
}

/// <summary>
/// Установка для текущего пользователя без прав администратора: копия файла, ярлыки и запись
/// в списке программ Windows. Настройки и сейвы лежат отдельно и при удалении остаются.
/// </summary>
public sealed class Installation(InstallLocations where, string currentExe)
{
    const string ShortcutName = "SnowDepot.lnk";

    public string Target => Path.Combine(where.Folder, UpdateService.ExeName);
    string StartShortcut => Path.Combine(where.StartMenu, ShortcutName);
    string DesktopShortcut => Path.Combine(where.Desktop, ShortcutName);

    public bool RunsInstalled => Path.GetFullPath(currentExe).Equals(Path.GetFullPath(Target), StringComparison.OrdinalIgnoreCase);
    public Version? InstalledVersion => File.Exists(Target) ? VersionOf(Target) : null;
    public bool InstalledIsOlder => InstalledVersion is { } installed && UpdateService.Newer(VersionOf(currentExe), installed);

    static Version VersionOf(string file) =>
        Version.TryParse(FileVersionInfo.GetVersionInfo(file).FileVersion, out var version) ? version : new Version(0, 0, 0, 0);

    /// <summary>Ставит текущий файл. Более новую установленную версию не заменяет.</summary>
    public string Install(bool desktopShortcut)
    {
        if (RunsInstalled) return Target;
        Directory.CreateDirectory(where.Folder);
        if (InstalledVersion is null || InstalledIsOlder)
        {
            var temporary = $"{Target}.{Guid.NewGuid():N}.new";
            try
            {
                using (var source = File.OpenRead(currentExe))
                using (var copy = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
                {
                    source.CopyTo(copy);
                    copy.Flush(flushToDisk: true);
                }
                File.Move(temporary, Target, overwrite: true);
            }
            finally { File.Delete(temporary); }
        }
        Shortcut.Create(StartShortcut, Target, "Сейвы SnowRunner");
        if (desktopShortcut) Shortcut.Create(DesktopShortcut, Target, "Сейвы SnowRunner");
        Register();
        return Target;
    }

    /// <summary>После обновления в списке программ должна стоять новая версия.</summary>
    public void RefreshRegistration()
    {
        if (!RunsInstalled) return;
        using var key = Registry.CurrentUser.OpenSubKey(where.RegistryKey);
        if (key is null || key.GetValue("DisplayVersion") as string == UpdateService.Display(VersionOf(Target))) return;
        Register();
    }

    void Register()
    {
        using var key = Registry.CurrentUser.CreateSubKey(where.RegistryKey);
        key.SetValue("DisplayName", "SnowDepot");
        key.SetValue("DisplayVersion", UpdateService.Display(VersionOf(Target)));
        key.SetValue("Publisher", "Wdivin");
        key.SetValue("DisplayIcon", Target);
        key.SetValue("InstallLocation", where.Folder);
        key.SetValue("URLInfoAbout", "https://github.com/Wdivin/SnowDepot");
        key.SetValue("UninstallString", $"\"{Target}\" --uninstall");
        key.SetValue("EstimatedSize", (int)(new FileInfo(Target).Length / 1024), RegistryValueKind.DWord);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    /// <summary>
    /// Убирает ярлыки и запись, а файлы программы удаляет отдельный процесс после её выхода:
    /// работающий exe удалить нельзя. Чужие файлы в папке остаются.
    /// </summary>
    public void Uninstall()
    {
        foreach (var shortcut in new[] { StartShortcut, DesktopShortcut })
            if (string.Equals(Shortcut.Target(shortcut), Target, StringComparison.OrdinalIgnoreCase)) File.Delete(shortcut);
        Registry.CurrentUser.DeleteSubKeyTree(where.RegistryKey, throwOnMissingSubKey: false);

        // Пути передаются через среду: в тексте команды их пришлось бы экранировать.
        const string script = "for /l %i in (1,1,60) do @(del /f /q \"%SD_EXE%\" 2>nul & if exist \"%SD_EXE%\" (ping -n 2 127.0.0.1 >nul) else " +
            "(del /f /q \"%SD_EXE%.previous\" 2>nul & rd /s /q \"%SD_DIR%\\.update\" 2>nul & rd \"%SD_DIR%\" 2>nul & exit))";
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/d /v:off /c \"{script}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath(),
        };
        start.Environment["SD_EXE"] = Target;
        start.Environment["SD_DIR"] = where.Folder;
        Process.Start(start)?.Dispose();
    }
}
