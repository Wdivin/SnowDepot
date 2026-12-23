namespace SnowDepot.Tests;

/// <summary>Прерывание на каждой стадии. Наборы разнесены по классам, чтобы идти параллельно.</summary>
public abstract class StageTests : IDisposable
{
    protected readonly Sandbox box = new();
    public void Dispose() => box.Dispose();

    protected void Recover(SessionStage stage, string layout)
    {
        var id = Sandbox.NewId();
        var expected = "0";
        if (layout != "Restored") Directory.Move(box.Shared, box.Temporary("original", id));
        switch (layout)
        {
            case "Partial":
                Directory.CreateDirectory(box.Shared);
                File.WriteAllText(Path.Combine(box.Shared, "partial.cfg"), "partial");
                break;
            case "SharedPlayed":
                box.CopySaves(box.Shared, expected = "50");
                break;
            case "Played" or "Restored":
                box.CopySaves(box.Temporary("played", id), "50");
                // После RepositorySynced копия уже обработана и второй раз не импортируется.
                if (stage < SessionStage.RepositorySynced) expected = "50";
                break;
        }
        box.WriteManifest(id, stage.ToString());
        box.Run("recover");
        box.AssertClean();
        Assert.Equal(expected, box.LocalSave);
        Assert.Equal(expected, box.ServerSave);
    }
}

public sealed class EarlyStageTests : StageTests
{
    [Theory]
    [InlineData(SessionStage.Prepared, "Early")]
    [InlineData(SessionStage.OriginalMoveStarted, "Early")]
    [InlineData(SessionStage.OriginalMoved, "Early")]
    [InlineData(SessionStage.UserCopyStarted, "Partial")]
    public void Original_folder_returns(SessionStage stage, string layout) => Recover(stage, layout);
}

public sealed class GameStageTests : StageTests
{
    [Theory]
    [InlineData(SessionStage.UserCopyCompleted, "SharedPlayed")]
    [InlineData(SessionStage.GameStartRequested, "SharedPlayed")]
    [InlineData(SessionStage.GameRunning, "SharedPlayed")]
    [InlineData(SessionStage.PlayedMoveStarted, "SharedPlayed")]
    public void Played_saves_are_imported(SessionStage stage, string layout) => Recover(stage, layout);
}

public sealed class LateStageTests : StageTests
{
    [Theory]
    [InlineData(SessionStage.PlayedMoveStarted, "Played")]
    [InlineData(SessionStage.PlayedMoved, "Played")]
    [InlineData(SessionStage.OriginalRestoreStarted, "Played")]
    public void Moved_copy_is_imported(SessionStage stage, string layout) => Recover(stage, layout);
}

public sealed class SyncedStageTests : StageTests
{
    [Theory]
    [InlineData(SessionStage.OriginalRestored, "Restored")]
    [InlineData(SessionStage.RepositorySyncStarted, "Restored")]
    [InlineData(SessionStage.RepositorySynced, "Restored")]
    [InlineData(SessionStage.Completed, "Restored")]
    public void Played_copy_is_processed_once(SessionStage stage, string layout) => Recover(stage, layout);
}

public sealed class RecoveryTests : IDisposable
{
    readonly Sandbox box = new();
    readonly string id = Sandbox.NewId();
    public void Dispose() => box.Dispose();

    [Fact]
    public void First_script_schema_is_supported()
    {
        Directory.Move(box.Shared, box.Temporary("original", id[..8]));
        box.WriteManifest(id, "Preparing", schema: 1);
        box.Run("recover");
        box.AssertClean();
    }

    [Fact]
    public void Absent_shared_folder_stays_absent()
    {
        Directory.Delete(box.Shared, true);
        box.CopySaves(box.Shared, "50");
        box.WriteManifest(id, "GameRunning", originalExisted: false);
        box.Run("recover");
        Assert.False(Directory.Exists(box.Shared));
        box.AssertNoSession();
        Assert.Equal("50", box.ServerSave);
    }

    [Fact]
    public void Broken_repository_does_not_block_the_shared_folder()
    {
        Directory.Move(box.Shared, box.Temporary("original", id));
        box.CopySaves(box.Shared, "123");
        box.WriteManifest(id, "GameRunning");
        Directory.Move(box.Repo, box.Repo + ".away");
        box.Run("recover", 1);
        Assert.True(File.Exists(box.OtherUserFile));
        Assert.True(Directory.Exists(box.Temporary("played", id)));
        Assert.True(File.Exists(box.Manifest));

        Directory.Move(box.Repo + ".away", box.Repo);
        box.Run("recover");
        box.AssertClean();
        Assert.Equal("123", box.ServerSave);
    }

    [Fact]
    public void Missing_settings_do_not_block_the_shared_folder()
    {
        Directory.Move(box.Shared, box.Temporary("original", id));
        box.WriteManifest(id, "OriginalMoveStarted");
        File.Delete(box.Paths.SettingsFile);
        box.Run("recover", 1);
        box.AssertClean();
    }

    [Theory]
    [InlineData(99, "Completed")]
    [InlineData(2, "Unknown")]
    [InlineData(2, "3")]
    public void Unknown_manifest_is_left_alone(int schema, string stage)
    {
        box.WriteManifest(id, stage, schema: schema);
        box.Run("recover", 1);
        Assert.True(File.Exists(box.Manifest));
        Assert.True(File.Exists(box.OtherUserFile));
        var log = new DirectoryInfo(box.Paths.DefaultLogs).GetFiles().MaxBy(x => x.LastWriteTimeUtc)!;
        Assert.Contains("[DETAIL] ExceptionType", File.ReadAllText(log.FullName));
    }

    [Fact]
    public void Session_of_another_user_is_left_alone()
    {
        Directory.Move(box.Shared, box.Temporary("original", id));
        box.WriteManifest(id, "OriginalMoved", user: @"HOME\somebody");
        box.Run("play", 1);
        Assert.False(Directory.Exists(box.Shared));
        Assert.True(File.Exists(box.Manifest));
    }

    [Fact]
    public void Ambiguous_folders_are_left_alone()
    {
        Directory.CreateDirectory(box.Temporary("original", id));
        box.WriteManifest(id, "PlayedMoved");
        box.Run("recover", 1);
        Assert.True(File.Exists(box.OtherUserFile));
        Assert.True(Directory.Exists(box.Temporary("original", id)));
    }

    [Fact]
    public void Lost_original_folder_does_not_empty_the_shared_one()
    {
        box.WriteManifest(id, "GameRunning");
        box.Run("recover", 1);
        Assert.True(File.Exists(box.OtherUserFile));
        Assert.True(File.Exists(box.Manifest));
    }
}

public sealed class RecoveryPriorityTests : IDisposable
{
    readonly Sandbox box = new();
    readonly string id = Sandbox.NewId();
    public void Dispose() => box.Dispose();

    [Fact]
    public void Newer_server_snapshot_wins_over_the_played_copy()
    {
        box.PushFromOther("1000");
        Directory.Move(box.Shared, box.Temporary("original", id));
        box.CopySaves(box.Shared, "900");
        box.WriteManifest(id, "GameRunning");
        box.Run("recover");
        box.AssertClean();
        Assert.Equal("1000", box.LocalSave);
        Assert.Equal("1000", box.ServerSave);
    }

    [Fact]
    public void Accepted_server_snapshot_still_wins_after_a_failed_retry()
    {
        box.PushFromOther("2000");
        box.CopySaves(box.Temporary("played", id), "1900");
        Directory.Move(box.Shared, box.Temporary("original", id));
        box.WriteManifest(id, "PlayedMoved");
        var hook = Path.Combine(box.Repo, ".git", "hooks", "post-index-change");
        Directory.CreateDirectory(Path.GetDirectoryName(hook)!);
        File.WriteAllText(hook, "#!/bin/sh\nrm -f remote/*.cfg\n");
        box.Run("recover", 1);
        Assert.True(Directory.Exists(box.Temporary("played", id)));

        File.Delete(hook);
        Sandbox.Git(box.Repo, "reset", "--quiet", "--hard", "HEAD");
        box.Run("recover");
        box.AssertClean();
        Assert.Equal("2000", box.LocalSave);
    }

    [Fact]
    public void Partially_deleted_played_copy_is_never_imported()
    {
        var played = box.Temporary("played", id);
        box.CopySaves(played);
        File.Delete(Path.Combine(played, "save.cfg"));
        box.WriteManifest(id, "RepositorySynced");
        var head = box.Head;
        box.Run("recover");
        box.AssertClean();
        Assert.True(File.Exists(box.RepoSave));
        Assert.Equal(head, box.Head);
    }
}
