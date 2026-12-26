namespace SnowDepot.Tests;

public sealed class OverviewTests
{
    [Fact]
    public void New_profile_is_not_configured()
    {
        using var box = new Sandbox();
        File.Delete(box.Paths.SettingsFile);
        Assert.Equal(OverviewState.NotConfigured, Overview.Read(box.Paths).State);
    }

    [Fact]
    public void Ready_state_describes_the_save()
    {
        using var box = new Sandbox();
        box.PushFromOther(saves => File.WriteAllText(Path.Combine(saves, "CompleteSave.cfg"), SummaryTests.SaveText()));
        box.Run("play");

        var overview = Overview.Read(box.Paths);
        Assert.Equal(OverviewState.Ready, overview.State);
        Assert.Equal(27, overview.Local!.Summary!.Rank);
        Assert.Equal(Environment.MachineName, overview.Local.Origin);
        Assert.Equal(ServerState.Synchronized, ServerView.Read(box.Paths, overview.Config!).State);
        Assert.Equal(box.Server, Overview.ReadServer(overview.Config!).Address);
    }

    [Fact]
    public void Server_state_is_recognized()
    {
        using var box = new Sandbox();
        var overview = Overview.Read(box.Paths);
        Assert.Equal(ServerState.Synchronized, ServerView.Read(box.Paths, overview.Config!).State);

        box.PushFromOther("50");
        var head = box.Head;
        Assert.Equal(ServerState.NewerOnServer, ServerView.Read(box.Paths, overview.Config!).State);
        Assert.Equal(head, box.Head);

        box.Disconnect();
        Assert.Equal(ServerState.Unavailable, ServerView.Read(box.Paths, overview.Config!).State);
        box.Connect();
    }

    [Fact]
    public void Offline_session_is_unsent()
    {
        using var box = new Sandbox();
        box.Disconnect();
        box.Run("play", 0, "Y");
        box.Connect();
        Assert.Equal(ServerState.Unsent, ServerView.Read(box.Paths, Overview.Read(box.Paths).Config!).State);
    }

    [Fact]
    public void Problems_are_explained()
    {
        using var box = new Sandbox();
        File.Delete(box.GameExe);
        var missing = Overview.Read(box.Paths);
        Assert.Equal(OverviewState.Problem, missing.State);
        Assert.Contains(box.GameExe, missing.Message);

        File.WriteAllText(box.Paths.SettingsFile, "{");
        Assert.Equal(OverviewState.Problem, Overview.Read(box.Paths).State);
    }

    [Fact]
    public void Interrupted_and_foreign_sessions_differ()
    {
        using var box = new Sandbox();
        box.WriteManifest(Sandbox.NewId(), "Prepared");
        Assert.Equal(OverviewState.Interrupted, Overview.Read(box.Paths).State);
        box.WriteManifest(Sandbox.NewId(), "Prepared", user: @"OTHER\player");
        Assert.Equal(OverviewState.Busy, Overview.Read(box.Paths).State);
    }
}
