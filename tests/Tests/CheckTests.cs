namespace SnowDepot.Tests;

public sealed class CheckTests : IDisposable
{
    readonly Sandbox box = new();
    public void Dispose() => box.Dispose();

    FileInfo[] Logs => new DirectoryInfo(box.Paths.DefaultLogs).GetFiles("SnowDepot_*.log");

    [Fact]
    public void Ready_profile_passes_and_old_logs_are_removed()
    {
        Directory.CreateDirectory(box.Paths.DefaultLogs);
        for (var i = 0; i < 25; i++) File.WriteAllText(Path.Combine(box.Paths.DefaultLogs, $"SnowDepot_seed_{i}.log"), "");
        var foreign = Path.Combine(box.Paths.DefaultLogs, "notes.txt");
        File.WriteAllText(foreign, "");
        box.Settings.Logs.Retention = 30;
        box.SaveSettings();
        var head = box.Head;
        box.Run("check");
        Assert.Equal(26, Logs.Length);

        box.Settings.Logs.Retention = 2;
        box.SaveSettings();
        box.Run("check");
        Assert.Equal(2, Logs.Length);
        Assert.True(File.Exists(foreign));
        box.AssertClean();
        Assert.Equal(head, box.Head);
    }

    [Fact]
    public void Pending_session_returns_its_own_code_and_is_not_touched()
    {
        box.WriteManifest(Sandbox.NewId(), "Completed");
        var before = File.ReadAllBytes(box.Manifest);
        box.Run("check", 2);
        Assert.Equal(before, File.ReadAllBytes(box.Manifest));
    }

    [Fact]
    public void Broken_repository_is_reported()
    {
        var git = Path.Combine(box.Repo, ".git");
        Directory.Move(git, git + ".away");
        box.Run("check", 1);
        Directory.Move(git + ".away", git);
        box.Run("check");

        foreach (var file in Directory.GetFiles(box.RepoSaves, "*.cfg")) File.Delete(file);
        box.Run("check", 1);
    }

    [Fact]
    public void Unavailable_server_is_reported()
    {
        box.Disconnect();
        box.Run("check", 1);
    }
}
