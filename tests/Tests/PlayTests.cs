namespace SnowDepot.Tests;

public sealed class PlayTests : IDisposable
{
    readonly Sandbox box = new();
    public void Dispose() => box.Dispose();

    [Fact]
    public void Game_changes_are_saved_and_history_is_compacted()
    {
        box.Settings.Game.Arguments = "-first \"two words\"";
        box.SaveSettings();
        box.Run("play");
        box.AssertClean();
        Assert.Equal("1", box.LocalSave);
        Assert.Equal("1", box.ServerSave);
        Assert.True(File.Exists(Path.Combine(box.RepoSaves, "added.cfg")));
        Assert.False(File.Exists(Path.Combine(box.RepoSaves, "delete.cfg")));
        Assert.Equal("-first|two words", File.ReadAllText(Path.Combine(box.RepoSaves, "arguments.cfg")));

        box.Run("play");
        Assert.Equal(1, box.SnapshotCount);
        Assert.Equal("2", box.ServerSave);

        box.Run("play");
        Assert.Equal(2, box.SnapshotCount);
        Assert.Equal("3", box.ServerSave);
    }

    [Fact]
    public void Server_snapshot_replaces_dirty_local_files()
    {
        box.PushFromOther("700");
        File.WriteAllText(box.RepoSave, "600");
        File.WriteAllText(Path.Combine(box.RepoSaves, "local-only.cfg"), "x");
        box.Run("play");
        Assert.Equal("701", box.LocalSave);
        Assert.False(File.Exists(Path.Combine(box.RepoSaves, "local-only.cfg")));
    }

}

public sealed class SnapshotTests : IDisposable
{
    readonly Sandbox box = new();
    public void Dispose() => box.Dispose();

    [Fact]
    public void Empty_server_snapshot_does_not_start_the_game()
    {
        box.PushFromOther(saves =>
        {
            foreach (var file in Directory.GetFiles(saves, "*.cfg")) File.Delete(file);
        });
        box.Run("play", 1);
        box.AssertClean();
        Assert.Empty(Directory.GetFiles(box.RepoSaves, "*.cfg"));

        box.PushFromOther("800");
        box.Run("play");
        Assert.Equal("801", box.LocalSave);
    }

    [Fact]
    public void Line_endings_are_not_converted()
    {
        Sandbox.Git(box.Repo, "config", "core.autocrlf", "true");
        File.WriteAllText(Path.Combine(box.RepoSaves, "line-endings.dat"), "a\r\nb\r\n");
        box.Run("play");
        Assert.Equal("6", Sandbox.Git(box.Repo, "cat-file", "-s", "HEAD:remote/line-endings.dat"));
    }

}

public sealed class CompactTests : IDisposable
{
    readonly Sandbox box = new();
    public void Dispose() => box.Dispose();

    [Fact]
    public void Rejected_compact_keeps_the_ordinary_snapshot_and_played_copy()
    {
        Sandbox.Git(box.Server, "config", "receive.denyNonFastForwards", "true");
        box.Run("play");
        box.Run("play", 1);
        Assert.Equal(box.Head, Sandbox.Git(box.Server, "rev-parse", "main"));
        Assert.True(File.Exists(box.Manifest));
        Assert.Single(Directory.GetDirectories(box.SharedParent, "*.played.*"));

        Sandbox.Git(box.Server, "config", "receive.denyNonFastForwards", "false");
        box.Run("recover");
        box.AssertClean();
        Assert.Equal("2", box.ServerSave);
    }

    [Fact]
    public void Compacted_history_from_another_computer_is_accepted()
    {
        box.Run("play");
        Assert.Equal("1", box.LocalSave);
        // Другой компьютер сжал историю: родителя нет, а сами сейвы те же.
        var commit = Sandbox.Git(box.Repo, "commit-tree", "HEAD^{tree}", "-m", "Save snapshot 1 of 1");
        Sandbox.Git(box.Repo, "push", "--quiet", "--force", "origin", $"{commit}:refs/heads/main");
        Sandbox.Git(box.Repo, "fetch", "--quiet", "origin");
        box.Run("play");
        Assert.Equal("2", box.ServerSave);
        Assert.Equal(2, box.SnapshotCount);
    }
}

public sealed class InterruptedPlayTests : IDisposable
{
    readonly Sandbox box = new();
    public void Dispose() => box.Dispose();

    [Fact]
    public void Launcher_killed_during_the_game_does_not_lose_progress()
    {
        File.WriteAllText(box.HoldFile, "");
        using (var launcher = box.StartInBackground("play"))
        {
            Sandbox.WaitFor(() => File.Exists(Path.Combine(box.Shared, "added.cfg")), "запуск игры");
            Sandbox.WaitFor(() => ReadManifest().Contains("\"GameRunning\""), "стадия GameRunning");
            Assert.Contains("\"SchemaVersion\": 2", ReadManifest());
            launcher.Kill();
            launcher.WaitForExit();
        }

        // Игра ещё работает: трогать её папку нельзя.
        box.Run("recover", 1);
        box.Run("play", 1);
        Assert.Equal("1", File.ReadAllText(Path.Combine(box.Shared, "save.cfg")));

        File.Delete(box.HoldFile);
        Sandbox.WaitFor(() => !SessionFiles.IsRunning(Path.GetFileNameWithoutExtension(box.GameExe)), "завершение игры");
        box.Run("recover");
        box.AssertClean();
        Assert.Equal("1", box.ServerSave);
    }

    string ReadManifest()
    {
        try { return File.Exists(box.Manifest) ? File.ReadAllText(box.Manifest) : ""; }
        catch (IOException) { return ""; }
    }

}

public sealed class SingleLauncherTests : IDisposable
{
    readonly Sandbox box = new();
    public void Dispose() => box.Dispose();

    [Fact]
    public void Second_launcher_is_refused()
    {
        Directory.CreateDirectory(box.Paths.DataRoot);
        using (new FileStream(box.Paths.LockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Contains("уже выполняет", box.Run("play", 1));
            box.Run("recover", 1);
            box.Run("check");
        }
        Assert.Equal("0", box.LocalSave);
    }

    [Fact]
    public void Missing_game_leaves_everything_untouched()
    {
        File.Delete(box.GameExe);
        box.Run("play", 1);
        box.AssertClean();
        Assert.Equal("0", box.ServerSave);
    }
}
