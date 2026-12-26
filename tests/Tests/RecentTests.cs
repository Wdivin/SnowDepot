namespace SnowDepot.Tests;

/// <summary>Последние игры на главной: заработок считается от предыдущего снимка.</summary>
public sealed class RecentTests : ProfileBase
{
    static void Commit(Sandbox box, string suffix, long? money = null, int rank = 1, string slot = "CompleteSave.cfg", string time = "0x000001a2b3c4d5e6")
    {
        if (money is { } value) File.WriteAllText(Path.Combine(box.RepoSaves, slot), SummaryTests.SaveText(money: value, rank: rank, time: time));
        Sandbox.Git(box.Repo, "add", "-A");
        Sandbox.Git(box.Repo, "-c", "user.name=T", "-c", "user.email=t@example.invalid", "commit", "-q", "--allow-empty", "-m",
            $"SnowRunner [ДОМ] [player] [2026-12-01_12-00-00] {suffix}".TrimEnd());
    }

    static RecentGames Read(Sandbox box) => RecentGames.Read(First(box).Config, box.Paths);

    [Fact]
    public void Earnings_are_counted_from_the_previous_snapshot()
    {
        using var box = new Sandbox();
        Commit(box, "[new]");
        Assert.True(Read(box).Items[0] is { Kind: SnapshotKind.Start, Fresh: true, Summary: null, Before: null, Computer: "ДОМ" });

        Commit(box, "", 900);
        Assert.True(Read(box).Items[0] is { Kind: SnapshotKind.Game, Fresh: false, Summary.Money: 900, Before.Money: 0 });

        // Правка — не заработок, а следующая игра считается уже от неё.
        Commit(box, "[edit]", 5000);
        Commit(box, "", 4000, rank: 2);
        var recent = Read(box);
        Assert.Equal([SnapshotKind.Game, SnapshotKind.Edit, SnapshotKind.Game], recent.Items.Select(x => x.Kind));
        Assert.Equal((4000, 5000, 1), (recent.Items[0].Summary!.Money, recent.Items[0].Before!.Money, recent.Items[0].Before!.Rank));
        Assert.Equal(box.SnapshotCount, recent.Snapshots);

        // Другая ячейка сохранения сравнивается только сама с собой.
        Commit(box, "[recovery]", 100, slot: "CompleteSave1.cfg", time: "0x000001a2b3c4d5e7");
        Assert.True(Read(box).Items[0] is { Kind: SnapshotKind.Game, Summary.Money: 100, Before.Money: 0 });
        Commit(box, "", 300, slot: "CompleteSave1.cfg", time: "0x000001a2b3c4d5e8");
        Assert.True(Read(box).Items[0] is { Summary.Money: 300, Before.Money: 100 });

        Commit(box, "[restore]", 1);
        Commit(box, "[offline]", 2);
        Assert.Equal([SnapshotKind.Chosen, SnapshotKind.Restore], Read(box).Items.Take(2).Select(x => x.Kind));
    }

    [Fact]
    public void Oldest_game_has_no_starting_point()
    {
        using var box = new Sandbox();
        File.WriteAllText(Path.Combine(box.RepoSaves, "CompleteSave.cfg"), SummaryTests.SaveText());
        Sandbox.Git(box.Repo, "add", "-A");
        Sandbox.Git(box.Repo, "-c", "user.name=T", "-c", "user.email=t@example.invalid", "commit", "-q", "--amend", "-m", "чужая подпись");
        Assert.True(Assert.Single(Read(box).Items) is { Before: null, Summary: not null, Computer: "чужая подпись" });

        File.WriteAllText(Path.Combine(box.RepoSaves, "CompleteSave.cfg"), "повреждено");
        Commit(box, "");
        Commit(box, "", 10);
        var items = Read(box).Items;
        Assert.True(items[0] is { Summary.Money: 10, Before: null });
        Assert.True(items[1] is { Summary: null, Before: null, Fresh: false });
    }

    [Fact]
    public void Facts_describe_the_selected_profile()
    {
        using var box = new Sandbox();
        var pc = First(box);
        Assert.Equal((3, null), (Read(box).Limits.Max, Read(box).LastCopy));
        pc.Do(x => x.SetLimits(new Dictionary<string, SnapshotLimits> { ["main"] = new(true, 20, 5) }));
        box.Run("play");
        var recent = Read(box);
        Assert.Equal(("main", 20, 2), (recent.ProfileId, recent.Limits.Max, recent.Snapshots));
        Assert.NotNull(recent.LastCopy);
    }
}
