namespace SnowDepot.Tests;

public sealed class OfflineTests : IDisposable
{
    readonly Sandbox box = new();
    public void Dispose() => box.Dispose();

    [Fact]
    public void Offline_game_is_optional_and_is_sent_later()
    {
        box.Disconnect();
        box.Run("play", 1);
        box.AssertClean();
        Assert.Equal("0", box.LocalSave);

        box.Run("play", 0, "Д");
        box.Run("play", 0, "what", "y");
        box.AssertClean();
        Assert.Equal("2", box.LocalSave);
        Assert.True(box.HasOfflineMark);

        box.Connect();
        box.Run("play");
        Assert.Equal("3", box.ServerSave);
        Assert.False(box.HasOfflineMark);
    }

}

public sealed class ConnectionLossTests : IDisposable
{
    readonly Sandbox box = new();
    public void Dispose() => box.Dispose();

    [Fact]
    public void Connection_lost_during_the_game_keeps_saves_locally()
    {
        File.WriteAllText(Path.Combine(box.Paths.PublicRoot, "disconnect.txt"), box.Server);
        box.Run("play");
        box.AssertClean();
        Assert.Equal("1", box.LocalSave);
        Assert.True(box.HasOfflineMark);
        box.Connect();
        Assert.Equal("0", box.ServerSave);
    }

    [Fact]
    public void Recovery_without_connection_commits_locally_without_questions()
    {
        var id = Sandbox.NewId();
        box.CopySaves(box.Temporary("played", id), "8500");
        box.WriteManifest(id, "OriginalRestored");
        box.Disconnect();
        box.Run("recover");
        box.AssertClean();
        Assert.Equal("8500", box.LocalSave);
        Assert.True(box.HasOfflineMark);
    }
}

public sealed class ConflictTests : IDisposable
{
    readonly Sandbox box = new();
    public void Dispose() => box.Dispose();

    [Theory]
    [InlineData("", "4001", "1")]
    [InlineData("2", "2", "4000")]
    public void Player_chooses_before_the_game(string answer, string expected, string backup)
    {
        box.Disconnect();
        box.Run("play", 0, "Y");
        box.Connect();
        box.PushFromOther("4000");
        box.Run("play", 0, answer);
        Assert.Equal(expected, box.ServerSave);
        Assert.Equal(expected, box.LocalSave);
        Assert.True(box.BackupContains(backup));
        Assert.False(box.HasOfflineMark);
    }
}

public sealed class RecoveryConflictTests : IDisposable
{
    readonly Sandbox box = new();
    public void Dispose() => box.Dispose();

    [Theory]
    [InlineData("1", "7000", "6000")]
    [InlineData("2", "6000", "7000")]
    public void Player_chooses_during_recovery(string answer, string expected, string backup)
    {
        var id = Sandbox.NewId();
        box.CopySaves(box.Temporary("played", id), "6000");
        box.WriteManifest(id, "OriginalRestored", offline: true);
        box.PushFromOther("7000");
        box.Run("recover", 0, answer);
        box.AssertClean();
        Assert.Equal(expected, box.ServerSave);
        Assert.Equal(expected, box.LocalSave);
        Assert.True(box.BackupContains(backup));
    }
}
