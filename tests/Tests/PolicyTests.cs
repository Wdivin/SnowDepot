namespace SnowDepot.Tests;

/// <summary>Правила из настроек, которые заменяют вопросы или добавляют их.</summary>
public sealed class PolicyTests
{
    [Fact]
    public void Offline_can_be_allowed_without_a_question()
    {
        using var box = new Sandbox();
        box.Settings.Git.Offline = OfflinePolicy.Play;
        box.SaveSettings();
        box.Disconnect();
        Assert.DoesNotContain("Играть офлайн?", box.Run("play"));
        Assert.Equal("1", box.LocalSave);
        Assert.True(box.HasOfflineMark);
        box.AssertClean();
    }

    [Fact]
    public void Offline_can_be_forbidden()
    {
        using var box = new Sandbox();
        box.Settings.Git.Offline = OfflinePolicy.Cancel;
        box.SaveSettings();
        box.Disconnect();
        Assert.DoesNotContain("Играть офлайн?", box.Run("play", 1, "Y"));
        Assert.Equal("0", box.LocalSave);
        box.AssertClean();
    }

    [Fact]
    public void Newer_server_saves_can_be_confirmed()
    {
        using var box = new Sandbox();
        box.Settings.Git.NewerServer = NewerServerPolicy.Ask;
        box.SaveSettings();
        box.PushFromOther("50");

        box.Run("play", 1, "N");
        Assert.Equal("0", box.LocalSave);
        box.AssertClean();

        box.Run("play", 0, "Y");
        Assert.Equal("51", box.LocalSave);
        Assert.Equal("51", box.ServerSave);
        box.AssertClean();
    }

    [Fact]
    public void Newer_saves_are_confirmed_after_compaction_elsewhere()
    {
        using var box = new Sandbox();
        box.Settings.Git.NewerServer = NewerServerPolicy.Ask;
        box.SaveSettings();
        box.PushFromOther("50");
        // Другой компьютер сжал историю: общих снимков с сервером больше нет.
        var other = Path.Combine(box.Root, "other-clone");
        Sandbox.Git(other, "checkout", "--quiet", "--orphan", "compacted");
        Sandbox.Git(other, "commit", "--quiet", "-m", "compacted");
        Sandbox.Git(other, "push", "--quiet", "--force", "origin", "compacted:main");

        box.Run("play", 1, "N");
        Assert.Equal("0", box.LocalSave);
        box.Run("play", 0, "Y");
        Assert.Equal("51", box.ServerSave);
        box.AssertClean();
    }

    [Fact]
    public void Same_saves_need_no_confirmation()
    {
        using var box = new Sandbox();
        box.Settings.Git.NewerServer = NewerServerPolicy.Ask;
        box.SaveSettings();
        Assert.DoesNotContain("Заменить", box.Run("play"));
    }

    [Theory]
    [InlineData(CleanupMode.Full)]
    [InlineData(CleanupMode.Quick)]
    public void Compaction_keeps_dates_and_labels(CleanupMode cleanup)
    {
        using var box = new Sandbox();
        box.Settings.History.MinSnapshots = 2;
        box.Settings.History.MaxSnapshots = 4;
        box.Settings.History.Cleanup = cleanup;
        box.SaveSettings();
        box.Run("play");
        box.Run("play");
        // Старая дата показывает, что снимок не получил время сжатия.
        Sandbox.Git(box.Repo, "commit", "--amend", "--quiet", "--no-edit", "--date", "2020-02-03T04:05:06+00:00");
        Sandbox.Git(box.Repo, "push", "--quiet", "--force", "origin", "main");
        var before = Sandbox.Git(box.Repo, "log", "-1", "--format=%s|%cI");
        box.Run("play");

        Assert.Equal(2, box.SnapshotCount);
        Assert.Equal(before, Sandbox.Git(box.Repo, "log", "-1", "--skip=1", "--format=%s|%cI"));
        Assert.Equal("3", box.ServerSave);
    }
}
