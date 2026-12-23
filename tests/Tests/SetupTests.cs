namespace SnowDepot.Tests;

/// <summary>Перенос из скрипта и появление личного репозитория на новом месте.</summary>
public sealed class SetupTests
{
    static LauncherConfig Config(Sandbox box, string repository)
    {
        box.Settings.Folders.Repository = Path.Combine(box.Root, repository);
        return LauncherConfig.Resolve(box.Settings, box.Paths);
    }

    static void Copy(Sandbox box, LauncherConfig target) => new RepositorySetup(box.Paths, new SilentUi()).CopyFrom(box.Repo, target);

    [Fact]
    public void Script_settings_are_read()
    {
        using var box = new Sandbox();
        var script = new ScriptImport(box.Paths);
        Assert.False(script.HasConfig);
        Directory.CreateDirectory(Path.GetDirectoryName(script.ConfigFile)!);
        File.WriteAllText(script.ConfigFile, """
            @{
                Remote = 'origin'
                Branch = 'сейвы'
                GameExePath = 'D:\Игры\SnowRunner''s\SnowRunner.exe'
                GameWorkingDir = 'D:\Игры\SnowRunner''s'
                CommitMessageBase = 'Привет'
                CompactHistory = $true
                MinRetainedCommitCount = 3
                MaxRetainedCommitCount = 12
                LogRetentionCount = 7
                GitUserName = 'Игрок'
            }
            """, new System.Text.UTF8Encoding(true));

        var settings = script.ReadSettings();
        Assert.Equal(@"D:\Игры\SnowRunner's\SnowRunner.exe", settings.Folders.GameExe);
        Assert.Null(settings.Folders.GameWorkingDirectory);
        Assert.Equal(("сейвы", "Привет", "Игрок"), (settings.Git.Branch, settings.Git.CommitMessage, settings.Git.UserName));
        Assert.Equal((true, 3, 12, 7), (settings.History.Compact, settings.History.MinSnapshots, settings.History.MaxSnapshots, settings.Logs.Retention));
    }

    [Fact]
    public void Script_file_cannot_run_code()
    {
        using var box = new Sandbox();
        var file = Path.Combine(box.Root, "bad.psd1");
        var trace = Path.Combine(box.Root, "trace.txt");
        File.WriteAllText(file, $"@{{ Remote = (Set-Content -LiteralPath '{trace}' -Value 1) }}");
        Assert.Throws<LauncherException>(() => ScriptImport.ReadSettings(file));
        Assert.False(File.Exists(trace));
    }

    [Fact]
    public void Repository_is_copied_and_playable()
    {
        using var box = new Sandbox();
        var head = box.Head;
        var target = Config(box, "copied");
        Copy(box, target);

        Assert.Equal(head, Sandbox.Git(target.Repository, "rev-parse", "HEAD"));
        Assert.Equal(head, box.Head);
        Assert.Empty(Directory.GetDirectories(box.Root, "copied.new-*"));
        box.SaveSettings();
        box.Run("play");
        Assert.Equal("1", box.ServerSave);
        Assert.Equal("0", box.LocalSave);
    }

    [Fact]
    public void Unsent_saves_block_the_copy()
    {
        using var box = new Sandbox();
        box.Disconnect();
        box.Run("play", 0, "Y");
        var target = Config(box, "copied");
        Assert.Contains("неотправленные", Assert.Throws<LauncherException>(() => Copy(box, target)).Message);
        Assert.False(Directory.Exists(target.Repository));
    }

    [Fact]
    public void Changed_files_block_the_copy()
    {
        using var box = new Sandbox();
        File.WriteAllText(box.RepoSave, "7");
        var target = Config(box, "copied");
        Assert.Throws<LauncherException>(() => Copy(box, target));
        Assert.False(Directory.Exists(target.Repository));
    }

    [Fact]
    public void Used_folder_is_not_overwritten()
    {
        using var box = new Sandbox();
        var target = Config(box, "used");
        Directory.CreateDirectory(target.Repository);
        var file = Path.Combine(target.Repository, "important.txt");
        File.WriteAllText(file, "1");
        Assert.Throws<LauncherException>(() => Copy(box, target));
        Assert.Throws<LauncherException>(() => new RepositorySetup(box.Paths, new SilentUi()).Clone(box.Server, target));
        Assert.Equal("1", File.ReadAllText(file));
    }

    [Fact]
    public void Interrupted_session_blocks_the_copy()
    {
        using var box = new Sandbox();
        box.WriteManifest(Sandbox.NewId(), "Prepared");
        Assert.Throws<LauncherException>(() => Copy(box, Config(box, "copied")));
    }

    [Fact]
    public void Repository_is_cloned()
    {
        using var box = new Sandbox();
        var target = Config(box, "cloned");
        new RepositorySetup(box.Paths, new SilentUi()).Clone(" " + box.Server + " ", target);
        Assert.Equal(box.Head, Sandbox.Git(target.Repository, "rev-parse", "HEAD"));
        box.SaveSettings();
        box.Run("play");
        Assert.Equal("1", box.ServerSave);
    }

    static LauncherConfig Fresh(Sandbox box, out string server)
    {
        server = Path.Combine(box.Root, "empty.git");
        Sandbox.Git(box.Root, "init", "--quiet", "--bare", server);
        return Config(box, "created");
    }

    [Fact]
    public void First_repository_is_created_from_the_game()
    {
        using var box = new Sandbox();
        var target = Fresh(box, out var server);
        File.WriteAllBytes(Path.Combine(box.Shared, "save.cfg"), "5\r\n\n"u8.ToArray());
        new RepositorySetup(box.Paths, new SilentUi()).Create(server, target);

        Assert.Equal(Sandbox.Git(server, "rev-parse", "main"), Sandbox.Git(target.Repository, "rev-parse", "HEAD"));
        Assert.Equal("5\r\n\n"u8.ToArray(), File.ReadAllBytes(Path.Combine(target.Repository, "remote", "save.cfg")));
        Assert.Equal("original", File.ReadAllText(box.OtherUserFile));
        box.SaveSettings();
        box.Run("play");
        Assert.Equal("6", Sandbox.Git(server, "show", "main:remote/save.cfg"));
    }

    [Fact]
    public void Used_server_is_not_overwritten_by_a_new_repository()
    {
        using var box = new Sandbox();
        File.WriteAllText(Path.Combine(box.Shared, "save.cfg"), "5");
        var target = Config(box, "created");
        Assert.Contains("не пустой", Assert.Throws<LauncherException>(() => new RepositorySetup(box.Paths, new SilentUi()).Create(box.Server, target)).Message);
        Assert.Equal("0", box.ServerSave);
        Assert.False(Directory.Exists(target.Repository));
    }

    [Fact]
    public void Repository_needs_game_saves()
    {
        using var box = new Sandbox();
        var target = Fresh(box, out var server);
        Directory.Delete(box.Shared, recursive: true);
        Directory.CreateDirectory(box.Shared);
        Assert.Throws<LauncherException>(() => new RepositorySetup(box.Paths, new SilentUi()).Create(server, target));
        Assert.Empty(Sandbox.Git(server, "for-each-ref"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("--upload-pack=calc")]
    [InlineData(@"C:\нет такого репозитория")]
    public void Bad_address_leaves_nothing(string address)
    {
        using var box = new Sandbox();
        var target = Config(box, "cloned");
        Assert.ThrowsAny<Exception>(() => new RepositorySetup(box.Paths, new SilentUi()).Clone(address, target));
        Assert.Empty(Directory.GetDirectories(box.Root, "cloned*"));
    }
}
