using System.Text.Json.Nodes;

namespace SnowDepot.Tests;

/// <summary>Нестандартные папки: игра, прерывание и восстановление.</summary>
public sealed class CustomFolderTests : IDisposable
{
    readonly Sandbox box = new("My games/saves", "My repo");
    public void Dispose() => box.Dispose();

    [Fact]
    public void Game_uses_custom_folders()
    {
        box.Run("check");
        box.Run("play");
        box.AssertClean();
        Assert.Equal("1", box.ServerSave);
        Assert.Equal("1", box.LocalSave);
        Assert.False(Directory.Exists(box.Paths.DefaultRepository));
        Assert.False(Directory.Exists(box.Paths.DefaultSharedSaves));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Recovery_uses_the_folders_of_the_session(bool settingsLost)
    {
        File.WriteAllText(box.HoldFile, "");
        using (var launcher = box.StartInBackground("play"))
        {
            Sandbox.WaitFor(() => File.Exists(Path.Combine(box.Shared, "added.cfg")), "запуск игры");
            launcher.Kill();
            launcher.WaitForExit();
        }
        // Скрипт с фиксированными путями не должен браться за такую сессию.
        Assert.Equal(3, (int)JsonNode.Parse(File.ReadAllText(box.Manifest))!["SchemaVersion"]!);
        File.Delete(box.HoldFile);
        Sandbox.WaitFor(() => !SessionFiles.IsRunning(Path.GetFileNameWithoutExtension(box.GameExe)), "завершение игры");

        if (settingsLost)
        {
            var settings = File.ReadAllText(box.Paths.SettingsFile);
            File.Delete(box.Paths.SettingsFile);
            box.Run("recover", 1);
            Assert.Equal("original", File.ReadAllText(box.OtherUserFile));
            Assert.Single(Directory.GetDirectories(box.SharedParent, "*.played.*"));
            File.WriteAllText(box.Paths.SettingsFile, settings);
        }
        else
        {
            // В настройках уже другие папки, но прерванная сессия принадлежит прежним.
            box.Settings.Folders.SharedSaves = null;
            box.Settings.Folders.Repository = null;
            box.SaveSettings();
        }
        box.Run("recover");
        box.AssertClean();
        Assert.Equal("1", box.LocalSave);
        Assert.Equal("1", box.ServerSave);
    }

    [Fact]
    public void Folder_with_unrelated_files_is_refused()
    {
        var photos = Path.Combine(box.Root, "Photos");
        Directory.CreateDirectory(photos);
        File.WriteAllText(Path.Combine(photos, "photo.jpg"), "photo");
        box.Settings.Folders.SharedSaves = photos;
        box.SaveSettings();
        box.Run("check", 1);
        box.Run("play", 1);
        Assert.Equal("photo", File.ReadAllText(Path.Combine(photos, "photo.jpg")));
        Assert.Single(Directory.GetFileSystemEntries(photos));
        Assert.Equal("0", box.ServerSave);
    }

    [Fact]
    public void Folders_command_shows_problems()
    {
        Assert.Contains(box.Shared, box.Run("folders"));
        box.Settings.Folders.Repository = box.Shared;
        box.SaveSettings();
        Assert.Contains("Ошибка", box.Run("folders", 1));
    }
}

public sealed class PathGuardTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "SnowDepot-tests-" + Guid.NewGuid().ToString("N"));
    readonly AppPaths paths;

    public PathGuardTests()
    {
        paths = new AppPaths(Path.Combine(root, "LocalAppData"), Path.Combine(root, "Public"));
        Directory.CreateDirectory(paths.DataRoot);
        Directory.CreateDirectory(Path.Combine(paths.PublicRoot, "Documents"));
    }

    public void Dispose() => Directory.Delete(root, true);

    PathReport Check(Action<FolderSettings> change)
    {
        var settings = new Settings();
        change(settings.Folders);
        return PathGuard.Check(LauncherConfig.Resolve(settings, paths), paths);
    }

    string In(string name) => Path.Combine(root, name);

    [Fact]
    public void Default_folders_are_valid()
    {
        var report = Check(_ => { });
        Assert.Empty(report.Errors);
    }

    [Fact]
    public void Separate_new_folders_are_valid() =>
        Assert.Empty(Check(x => { x.SharedSaves = In("a"); x.Repository = In("b"); x.Backups = In("c"); x.Logs = In("d"); }).Errors);

    public static TheoryData<string> Dangerous => new()
    {
        @"%SystemDrive%\", "%SystemRoot%", @"%SystemRoot%\Temp\saves", @"%ProgramFiles%\saves", @"%ProgramData%\saves",
        "%USERPROFILE%", "%APPDATA%", @"%SystemDrive%\Users", @"\\server\share\saves", @"%SystemDrive%\remote.original.0123456789abcdef0123456789abcdef",
    };

    [Theory, MemberData(nameof(Dangerous))]
    public void Dangerous_folders_are_refused(string path)
    {
        Assert.NotEmpty(Check(x => x.SharedSaves = path).Errors);
        Assert.NotEmpty(Check(x => x.Repository = path).Errors);
    }

    [Fact]
    public void Application_and_public_folders_are_refused()
    {
        foreach (var path in new[] { paths.DataRoot, paths.LocalAppData, paths.PublicRoot, Path.Combine(paths.PublicRoot, "Documents"), root })
        {
            Assert.NotEmpty(Check(x => x.SharedSaves = path).Errors);
            Assert.NotEmpty(Check(x => x.Repository = path).Errors);
        }
    }

    [Fact]
    public void Nested_folders_are_refused()
    {
        Assert.NotEmpty(Check(x => { x.SharedSaves = In("a"); x.Repository = In("a"); }).Errors);
        Assert.NotEmpty(Check(x => { x.SharedSaves = In("a"); x.Repository = In(@"a\b"); }).Errors);
        Assert.NotEmpty(Check(x => { x.SharedSaves = In(@"A\b"); x.Repository = In("a"); }).Errors);
        Assert.NotEmpty(Check(x => x.Logs = Path.Combine(paths.DefaultRepository, "logs")).Errors);
        // Общая часть имени не означает вложенность.
        Assert.Empty(Check(x => { x.SharedSaves = In("save"); x.Repository = In("saves"); }).Errors);
    }

    [Fact]
    public void Links_are_followed_when_folders_are_compared()
    {
        Directory.CreateDirectory(In(@"real\inner"));
        Junction(In("link"), In("real"));
        Assert.NotEmpty(Check(x => x.SharedSaves = In("link")).Errors);
        Assert.NotEmpty(Check(x => { x.SharedSaves = In(@"link\inner"); x.Repository = In(@"real\inner"); }).Errors);
        Directory.Delete(In("link"));
    }

    [Fact]
    public void Folder_with_the_game_is_refused()
    {
        Directory.CreateDirectory(In("game"));
        File.WriteAllText(In(@"game\SnowRunner.exe"), "");
        Assert.NotEmpty(Check(x => { x.GameExe = In(@"game\SnowRunner.exe"); x.SharedSaves = In("game"); }).Errors);
    }

    [Theory]
    [InlineData("CompleteSave1.cfg", true)]
    [InlineData("completesave.dat", true)]
    [InlineData("field_level_ru_08_01.cfg", true)]
    [InlineData("web.cfg", false)]
    [InlineData("photo.jpg", false)]
    public void Existing_files_must_look_like_saves(string file, bool valid)
    {
        Directory.CreateDirectory(In("saves"));
        File.WriteAllText(Path.Combine(In("saves"), file), "");
        Assert.Equal(valid, Check(x => x.SharedSaves = In("saves")).Errors.Count == 0);
    }

    static void Junction(string link, string target)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true,
        })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }
}
