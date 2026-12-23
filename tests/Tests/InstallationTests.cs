using Microsoft.Win32;

namespace SnowDepot.Tests;

public sealed class InstallationTests : IDisposable
{
    static readonly string NewExe = Path.Combine(AppContext.BaseDirectory, "snowdepot-cli.exe");
    static readonly string OldExe = Path.Combine(AppContext.BaseDirectory, "FakeGame.exe");

    // Кавычки и знаки командной строки не должны мешать удалению.
    readonly string root = Path.Combine(Path.GetTempPath(), "SnowDepot-tests-" + Guid.NewGuid().ToString("N") + " я & 100% ^x");
    readonly InstallLocations where;

    static string Current => typeof(Settings).Assembly.GetName().Version!.ToString(3);

    public InstallationTests() => where = new InstallLocations(Path.Combine(root, "Программы"), Path.Combine(root, "Пуск"),
        Path.Combine(root, "Стол"), @"Software\SnowDepot-tests-" + Guid.NewGuid().ToString("N"));

    string Installed => Path.Combine(where.Folder, "SnowDepot.exe");

    [Fact]
    public void Program_is_installed_and_removed()
    {
        var setup = new Installation(where, NewExe);
        Assert.False(setup.RunsInstalled);
        Assert.Null(setup.InstalledVersion);
        Assert.Equal(Installed, setup.Install(desktopShortcut: true));
        Assert.Equal(File.ReadAllBytes(NewExe), File.ReadAllBytes(Installed));
        Assert.Equal(Installed, Shortcut.Target(Path.Combine(where.StartMenu, "SnowDepot.lnk")));
        Assert.Equal(Installed, Shortcut.Target(Path.Combine(where.Desktop, "SnowDepot.lnk")));
        using (var key = Registry.CurrentUser.OpenSubKey(where.RegistryKey)!)
        {
            Assert.Equal($"\"{Installed}\" --uninstall", key.GetValue("UninstallString"));
            Assert.Equal(Current, key.GetValue("DisplayVersion"));
        }

        var foreign = Path.Combine(where.Folder, "чужое.txt");
        File.WriteAllText(foreign, "1");
        File.WriteAllText(Installed + ".previous", "1");
        Directory.CreateDirectory(Path.Combine(where.Folder, ".update"));
        File.WriteAllText(Path.Combine(where.Folder, ".update", "release.json"), "1");
        // Программа ещё закрывается: удаление должно её дождаться.
        using (File.OpenRead(Installed))
        {
            new Installation(where, Installed).Uninstall();
            Thread.Sleep(500);
            Assert.True(File.Exists(Installed));
        }
        Sandbox.WaitFor(() => Directory.GetFileSystemEntries(where.Folder).Length == 1, "удаление файлов программы");
        Assert.True(File.Exists(foreign));
        Assert.Empty(Directory.GetFiles(where.StartMenu));
        Assert.Empty(Directory.GetFiles(where.Desktop));
        Assert.Null(Registry.CurrentUser.OpenSubKey(where.RegistryKey));
    }

    [Fact]
    public void Older_copy_is_replaced_and_newer_is_kept()
    {
        var old = new Installation(where, OldExe);
        old.Install(desktopShortcut: false);
        Assert.False(Directory.Exists(where.Desktop));
        var fresh = new Installation(where, NewExe);
        Assert.True(fresh.InstalledIsOlder);
        fresh.Install(desktopShortcut: false);
        Assert.Equal(Version.Parse(Current + ".0"), fresh.InstalledVersion);
        old.Install(desktopShortcut: false);
        Assert.Equal(Version.Parse(Current + ".0"), old.InstalledVersion);
        Assert.Single(Directory.GetFiles(where.Folder));
    }

    [Fact]
    public void Version_in_the_program_list_follows_updates()
    {
        new Installation(where, NewExe).Install(desktopShortcut: false);
        using (var key = Registry.CurrentUser.OpenSubKey(where.RegistryKey, writable: true)!) key.SetValue("DisplayVersion", "0.0.1");
        new Installation(where, Installed).RefreshRegistration();
        using var after = Registry.CurrentUser.OpenSubKey(where.RegistryKey)!;
        Assert.Equal(Current, after.GetValue("DisplayVersion"));
    }

    [Fact]
    public void Foreign_shortcut_is_not_deleted()
    {
        new Installation(where, NewExe).Install(desktopShortcut: false);
        var link = Path.Combine(where.Desktop, "SnowDepot.lnk");
        Shortcut.Create(link, OldExe, "Другая программа");
        new Installation(where, Installed).Uninstall();
        Sandbox.WaitFor(() => !Directory.Exists(where.Folder), "удаление папки");
        Assert.True(File.Exists(link));
    }

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(where.RegistryKey, throwOnMissingSubKey: false);
        Directory.Delete(root, recursive: true);
    }
}
