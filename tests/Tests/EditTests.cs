using System.Text;

namespace SnowDepot.Tests;

/// <summary>Изменение денег, ранга и опыта.</summary>
public sealed class EditTests
{
    static readonly SaveProgress Shown = new(1234567, 27, 5);

    /// <summary>Те же имена встречаются до и после нужного места, как в настоящем файле.</summary>
    const string Real = """
        {"money":1,"CompleteSave":{"SslType":"SaveObject","SslValue":{"money":2,"gameDifficultySettings":{"overrideStartingProfileData":{"money":0,"experience":0,"rank":1}},
        "persistentProfileData" : {"money": 959773241 ,"имя":"Кольский \"rank\":7","ownedTrucks":{"money":3},"list":[{"money":4,"rank":5}],"experience":1758714,"rank":30},"rank":6}},"cfg_version":1}
        """;

    static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text + "\0");

    [Fact]
    public void Only_the_three_numbers_change()
    {
        var edited = SaveEditor.Apply(Bytes(Real), new(959773241, 30, 1758714), new(5000, 7, 6900));
        Assert.Equal(Bytes(Real.Replace("959773241", "5000").Replace("1758714,\"rank\":30", "6900,\"rank\":7")), edited);
        // Знак порядка байтов в начале файла остаётся на месте.
        byte[] marked = [0xEF, 0xBB, 0xBF, .. Bytes(Real)];
        Assert.Equal([0xEF, 0xBB, 0xBF, .. edited], SaveEditor.Apply(marked, new(959773241, 30, 1758714), new(5000, 7, 6900)));
    }

    [Theory]
    [InlineData("не JSON")]
    [InlineData("{}")]
    [InlineData("""{"CompleteSave":{"SslValue":{"persistentProfileData":{"money":1234567,"rank":27}}}}""")]
    [InlineData("""{"CompleteSave":{"SslValue":{"persistentProfileData":{"money":1234567.5,"rank":27,"experience":5}}}}""")]
    [InlineData("""{"CompleteSave":{"SslValue":{"persistentProfileData":{"money":"1234567","rank":27,"experience":5}}}}""")]
    [InlineData("""{"CompleteSave":{"SslValue":{"persistentProfileData":{"money":1234567,"money":1234567,"rank":27,"experience":5}}}}""")]
    [InlineData("""{"CompleteSave":{"SslValue":{"persistentProfileData":{"money":1234567,"rank":27,"experience":5}}}""")]
    public void Unknown_format_is_not_touched(string text) =>
        Assert.Contains("незнаком", Assert.Throws<LauncherException>(() => SaveEditor.Apply(Bytes(text), Shown, Shown with { Money = 1 })).Message);

    [Fact]
    public void Wrong_values_are_refused()
    {
        var save = Bytes(SummaryTests.SaveText());
        SaveProgress[] wrong = [Shown with { Money = -1 }, Shown with { Money = SaveEditor.Limit + 1 }, Shown with { Rank = 0 }, Shown with { Rank = 31 }, Shown with { Experience = -1 }];
        Assert.All(wrong, x => Assert.Contains("не подходят", Assert.Throws<LauncherException>(() => SaveEditor.Apply(save, Shown, x)).Message));
        Assert.Contains("успели измениться", Assert.Throws<LauncherException>(() => SaveEditor.Apply(save, Shown with { Money = 7 }, Shown)).Message);
        // Необычное прежнее значение не мешает менять остальные.
        var rich = Shown with { Money = 5_000_000_000 };
        Assert.Contains("\"experience\":10", Encoding.UTF8.GetString(SaveEditor.Apply(Bytes(SummaryTests.SaveText(money: rich.Money)), rich, rich with { Experience = 10 })));
    }

    [Theory]
    [InlineData(-5, 1)]
    [InlineData(0, 1)]
    [InlineData(699, 1)]
    [InlineData(700, 2)]
    [InlineData(68999, 29)]
    [InlineData(69000, 30)]
    [InlineData(1758714, 30)]
    public void Rank_follows_experience(long experience, int rank) => Assert.Equal(rank, SaveEditor.RankOf(experience));

    [Fact]
    public void Every_rank_starts_at_its_threshold() =>
        Assert.All(Enumerable.Range(1, SaveEditor.MaxRank), x => Assert.Equal(x, SaveEditor.RankOf(SaveEditor.ExperienceOf(x))));

    static Launcher Edit(Sandbox box, SaveProgress wanted, bool expected = true, SaveProgress? shown = null)
    {
        var launcher = new Launcher(box.Paths, new SilentUi());
        var result = launcher.Edit(shown ?? Shown, wanted);
        Assert.True(expected == (result == LauncherResult.Success), launcher.LastError ?? "правка удалась");
        return launcher;
    }

    /// <summary>Два сейва игры: меняться должен более свежий.</summary>
    static Sandbox WithSaves()
    {
        var box = new Sandbox();
        box.PushFromOther(saves =>
        {
            File.WriteAllText(Path.Combine(saves, "completesave.cfg"), SummaryTests.SaveText());
            File.WriteAllText(Path.Combine(saves, "completesave1.cfg"), SummaryTests.SaveText("level_us_01_01", rank: 3, time: "0x000000a2b3c4d5e6"));
        });
        box.Run("play");
        return box;
    }

    static SaveHistory History(Sandbox box) => new(box.Paths, LauncherConfig.Resolve(box.Settings, box.Paths));
    static HistoryItem[] Read(Sandbox box, HistoryKind kind) => [.. History(box).Read().Where(x => x.Kind == kind)];

    [Fact]
    public void Edit_becomes_a_new_snapshot_and_can_be_undone()
    {
        using var box = WithSaves();
        var before = Read(box, HistoryKind.Snapshot)[0];
        var other = File.ReadAllBytes(Path.Combine(box.RepoSaves, "completesave1.cfg"));
        var wanted = new SaveProgress(500, 10, 11800);
        Assert.False(Edit(box, wanted).Unsent);

        var current = Read(box, HistoryKind.Snapshot)[0];
        Assert.Contains("изменены вручную", current.Origin);
        Assert.Equal(wanted, History(box).ReadSummary(current)!.Progress);
        Assert.Equal(before.Id, Sandbox.Git(box.Repo, "rev-parse", "HEAD~1"));
        Assert.Equal("remote/completesave.cfg", Sandbox.Git(box.Repo, "diff", "--name-only", "HEAD~1", "HEAD"));
        Assert.Contains("\"money\":500,\"rank\":10,\"experience\":11800", Sandbox.Git(box.Server, "show", "main:remote/completesave.cfg"));
        Assert.Equal(other, File.ReadAllBytes(Path.Combine(box.RepoSaves, "completesave1.cfg")));
        var copy = Read(box, HistoryKind.Copy)[0];
        Assert.Contains("Перед изменением", copy.Origin);
        Assert.Equal(Shown, History(box).ReadSummary(copy)!.Progress);
        Assert.Empty(Directory.GetDirectories(box.Paths.DataRoot, "restore-*"));
        box.AssertClean();

        // Игра начинается с новых значений, а правку можно отменить.
        box.Run("play");
        Assert.Equal(wanted, History(box).ReadSummary(Read(box, HistoryKind.Snapshot)[0])!.Progress);
        Assert.Equal(LauncherResult.Success, new Launcher(box.Paths, new SilentUi()).Restore(copy));
        Assert.Equal(Shown, History(box).ReadSummary(Read(box, HistoryKind.Snapshot)[0])!.Progress);
    }

    [Fact]
    public void Offline_edit_is_sent_later()
    {
        using var box = WithSaves();
        box.Disconnect();
        Assert.True(Edit(box, Shown with { Money = 42 }).Unsent);
        Assert.True(box.HasOfflineMark);
        box.Connect();
        box.Run("play");
        Assert.Contains("\"money\":42,", Sandbox.Git(box.Server, "show", "main:remote/completesave.cfg"));
        Assert.False(box.HasOfflineMark);
    }

    [Fact]
    public void Nothing_changes_when_it_is_not_safe()
    {
        using var box = WithSaves();
        var wanted = Shown with { Money = 42 };
        var head = box.Head;
        Assert.Contains("и так текущие", Edit(box, Shown, expected: false).LastError);
        Assert.Contains("успели измениться", Edit(box, wanted, expected: false, shown: Shown with { Money = 7 }).LastError);

        // Без копии правка не делается.
        foreach (var file in Directory.GetFiles(box.Paths.DefaultBackups)) File.Delete(file);
        using (File.Create(Path.Combine(box.Paths.DefaultBackups, "занят.zip.tmp")))
            Assert.Contains("Не удалось сделать копию", Edit(box, wanted, expected: false).LastError);

        box.WriteManifest(Sandbox.NewId(), "GameRunning");
        Assert.Contains("незавершённая игра", Edit(box, wanted, expected: false).LastError);
        File.Delete(box.Manifest);
        Assert.Equal(head, box.Head);

        box.PushFromOther("50");
        Assert.Contains("На сервере есть более новые сейвы", Edit(box, wanted, expected: false).LastError);
        Assert.Equal(head, box.Head);
        Assert.Equal("50", box.ServerSave);
        Assert.Empty(Sandbox.Git(box.Repo, "status", "--porcelain"));
    }

    [Fact]
    public void Running_game_stops_the_edit()
    {
        using var box = WithSaves();
        File.WriteAllText(box.HoldFile, "");
        using var game = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(box.GameExe) { UseShellExecute = false, CreateNoWindow = true })!;
        try { Assert.Contains("уже запущен", Edit(box, Shown with { Money = 42 }, expected: false).LastError); }
        finally
        {
            game.Kill();
            game.WaitForExit();
        }
    }
}
