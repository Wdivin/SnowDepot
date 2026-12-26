using System.IO.Compression;

namespace SnowDepot.Tests;

public sealed class HistoryTests
{
    sealed class ChooseUi(ConflictChoice choice) : ILauncherUi
    {
        public void Report(LogLevel level, string message) { }
        public void Progress(LauncherStep step) { }
        public bool AskPlayOffline(SnapshotInfo local) => true;
        public bool AskAcceptServer(SnapshotInfo server, SnapshotInfo local) => true;
        public ConflictChoice AskConflict(SnapshotInfo server, SnapshotInfo offline) => choice;
    }

    static IReadOnlyList<HistoryItem> Read(Sandbox box, HistoryKind kind) => [.. History(box).Read().Where(x => x.Kind == kind)];
    static SaveHistory History(Sandbox box) => new(box.Paths, LauncherConfig.Resolve(box.Settings, box.Paths));

    static Launcher Restore(Sandbox box, HistoryItem item, bool expected = true)
    {
        var launcher = new Launcher(box.Paths, new SilentUi());
        var result = launcher.Restore(item);
        Assert.True(expected == (result == LauncherResult.Success), launcher.LastError ?? "возврат удался");
        return launcher;
    }

    static void Keep(Sandbox box, Action<HistorySettings> change)
    {
        change(box.Settings.History);
        box.SaveSettings();
    }

    /// <summary>Снимки 0, 1 и 2.</summary>
    static Sandbox Played()
    {
        var box = new Sandbox();
        Keep(box, x => x.Compact = false);
        box.Run("play");
        box.Run("play");
        return box;
    }

    [Fact]
    public void Snapshot_is_restored_on_top_of_history()
    {
        using var box = Played();
        var items = Read(box, HistoryKind.Snapshot);
        Assert.Equal(3, items.Count);
        Assert.Equal([true, false, false], items.Select(x => x.Current));
        Assert.Equal(Environment.MachineName, items[0].Origin);

        Assert.False(Restore(box, items[2]).Unsent);
        Assert.Equal("0", box.LocalSave);
        Assert.Equal("0", box.ServerSave);
        Assert.Equal(4, box.SnapshotCount);
        Assert.Equal(items[0].Id, Sandbox.Git(box.Repo, "rev-parse", "HEAD~1"));
        Assert.Contains("возврат", Read(box, HistoryKind.Snapshot)[0].Origin);
        box.AssertClean();

        // Возврат можно отменить возвратом, а игра продолжается с выбранного.
        Restore(box, items[0]);
        Assert.Equal("2", box.ServerSave);
        box.Run("play");
        Assert.Equal("3", box.ServerSave);
    }

    [Fact]
    public void Other_computer_receives_the_restored_saves()
    {
        using var box = Played();
        Restore(box, Read(box, HistoryKind.Snapshot)[1]);
        string? received = null;
        box.PushFromOther(saves =>
        {
            received = File.ReadAllText(Path.Combine(saves, "save.cfg"));
            File.WriteAllText(Path.Combine(saves, "note.cfg"), "x");
        });
        Assert.Equal("1", received);
    }

    [Fact]
    public void Offline_restore_is_sent_later()
    {
        using var box = Played();
        var first = Read(box, HistoryKind.Snapshot)[2];
        box.Disconnect();
        Assert.True(Restore(box, first).Unsent);
        Assert.Equal("0", box.LocalSave);
        Assert.True(box.HasOfflineMark);
        box.Connect();
        Assert.Equal("2", box.ServerSave);
        box.Run("play");
        Assert.Equal("1", box.ServerSave);
        Assert.False(box.HasOfflineMark);
    }

    [Fact]
    public void Chosen_snapshot_goes_on_top_of_newer_server_saves()
    {
        using var box = Played();
        var items = Read(box, HistoryKind.Snapshot);
        box.PushFromOther("50");
        var server = Sandbox.Git(box.Server, "rev-parse", "main");
        Assert.False(Restore(box, items[2]).Unsent);
        Assert.Equal("0", box.ServerSave);
        Assert.Equal("0", box.LocalSave);
        Assert.Equal(server, Sandbox.Git(box.Repo, "rev-parse", "HEAD~1"));
        // Отложенных нет: всё прежнее уже было на сервере.
        Assert.Empty(Read(box, HistoryKind.Variant));

        // Можно продолжить и с того, что играется здесь.
        box.PushFromOther("60");
        Restore(box, Read(box, HistoryKind.Snapshot)[0]);
        Assert.Equal("0", box.ServerSave);
        Assert.Equal(ServerState.Synchronized, View(box).State);
        box.AssertClean();
    }

    [Fact]
    public void Snapshot_known_only_to_the_server_can_be_chosen()
    {
        using var box = Played();
        box.PushFromOther("50");
        box.PushFromOther("60");
        var added = View(box).New;
        Assert.Equal(2, added.Count);
        Restore(box, added[1]);
        Assert.Equal("50", box.LocalSave);
        Assert.Equal("50", box.ServerSave);

        // Последний снимок сервера повторять незачем.
        box.PushFromOther("70");
        var count = int.Parse(Sandbox.Git(box.Server, "rev-list", "--count", "main"));
        Restore(box, View(box).New[0]);
        Assert.Equal("70", box.LocalSave);
        Assert.Equal(count, box.SnapshotCount);

        box.PushFromOther("80");
        added = View(box).New;
        box.Disconnect();
        Assert.Contains("только на сервере", Restore(box, added[0], expected: false).LastError);
        Assert.Equal("70", box.LocalSave);
        box.Connect();
    }

    [Fact]
    public void Unsent_saves_are_kept_when_another_snapshot_is_chosen()
    {
        using var box = Played();
        var items = Read(box, HistoryKind.Snapshot);
        box.Disconnect();
        Restore(box, items[2]);
        box.Connect();
        box.PushFromOther("50");
        var view = View(box);
        Assert.Equal(ServerState.Diverged, view.State);
        Assert.Single(view.New);
        Assert.Single(view.Unsent);

        Restore(box, items[1]);
        Assert.Equal("1", box.ServerSave);
        Assert.True(box.BackupContains("0"));
        Assert.Single(Read(box, HistoryKind.Variant));
        Assert.False(box.HasOfflineMark);
        Assert.Equal(ServerState.Synchronized, View(box).State);
    }

    static ServerView View(Sandbox box) => ServerView.Read(box.Paths, LauncherConfig.Resolve(box.Settings, box.Paths));

    [Fact]
    public void Server_is_viewed_without_changing_the_saves()
    {
        using var box = Played();
        // Настоящий сервер отдаёт список без содержимого, как и GitHub.
        Sandbox.Git(box.Server, "config", "uploadpack.allowFilter", "true");
        Sandbox.Git(box.Server, "config", "uploadpack.allowAnySHA1InWant", "true");
        var refs = Sandbox.Git(box.Repo, "for-each-ref");
        Assert.Equal(SnapshotPlace.Everywhere, View(box).PlaceOf(box.Head));
        Assert.False(Directory.Exists(box.Paths.ServerCatalog));

        for (var rank = 11; rank < 13; rank++)
        {
            var text = SummaryTests.SaveText(rank: rank);
            box.PushFromOther(saves =>
            {
                File.WriteAllText(Path.Combine(saves, "CompleteSave.cfg"), text);
                File.WriteAllText(Path.Combine(saves, "big.dat"), text + "много");
            });
        }
        var view = View(box);
        Assert.Equal(ServerState.NewerOnServer, view.State);
        Assert.Equal(2, view.New.Count);
        Assert.Equal(Sandbox.Git(box.Server, "rev-parse", "main"), view.Head);
        Assert.Equal([SnapshotPlace.Server, SnapshotPlace.Everywhere], [view.PlaceOf(view.New[0].Id), view.PlaceOf(box.Head)]);
        int Missing() => Sandbox.Git(box.Paths.ServerCatalog, "rev-list", "--objects", "--missing=print", "main").Split('\n').Count(x => x.StartsWith('?'));
        var missing = Missing();
        Assert.True(missing > 4, $"Не загружено объектов: {missing}");

        History(box).PrepareServerSummaries(view.New);
        Assert.Equal(missing - 2, Missing());
        Assert.Equal([12, 11], view.New.Select(x => History(box).ReadServerSummary(x)!.Rank));
        Assert.Equal(missing - 2, Missing());
        Assert.Equal("2", box.LocalSave);
        Assert.Equal(refs, Sandbox.Git(box.Repo, "for-each-ref"));

        // Известное о сервере помнится и без связи, пока эти сейвы не загружены.
        box.Disconnect();
        view = View(box);
        Assert.Equal(ServerState.Unavailable, view.State);
        Assert.True(view.HasNewer);
        Assert.Equal(SnapshotPlace.Unknown, view.PlaceOf(box.Head));
        box.Connect();
        Synchronize(box);
        box.Disconnect();
        Assert.False(View(box).HasNewer);
        box.Connect();
    }

    [Fact]
    public void Damaged_catalog_is_created_again()
    {
        using var box = Played();
        box.PushFromOther("50");
        Assert.Single(View(box).New);
        box.PushFromOther("60");
        File.WriteAllText(Path.Combine(box.Paths.ServerCatalog, "HEAD"), "x");
        Assert.Equal(2, View(box).New.Count);
    }

    [Fact]
    public void Compacted_history_of_another_computer_is_recognized()
    {
        using var box = Played();
        var items = Read(box, HistoryKind.Snapshot);
        // Другой компьютер оставил два последних снимка: коммиты новые, дата и содержимое прежние.
        string? parent = null;
        foreach (var item in items.Take(2).Reverse())
        {
            var date = Sandbox.Git(box.Repo, "log", "-1", "--format=%cI", item.Id);
            Environment.SetEnvironmentVariable("GIT_COMMITTER_DATE", date);
            try
            {
                parent = Sandbox.Git(box.Repo, ["commit-tree", item.Id + "^{tree}", "-m", "сжатый", .. parent is null ? Array.Empty<string>() : ["-p", parent]]);
            }
            finally { Environment.SetEnvironmentVariable("GIT_COMMITTER_DATE", null); }
        }
        Sandbox.Git(box.Repo, "update-ref", "refs/compact", parent!);
        Sandbox.Git(box.Server, "fetch", "--quiet", box.Repo, "+refs/compact:refs/heads/main");
        var view = View(box);
        Assert.Equal(ServerState.Synchronized, view.State);
        Assert.Empty(view.New);
        Assert.Equal([SnapshotPlace.Everywhere, SnapshotPlace.Everywhere, SnapshotPlace.Here], items.Select(x => view.PlaceOf(x.Id)));

        box.PushFromOther("50");
        // Переписанная история уже получена, но новые сейвы ещё не приняты: здешние не становятся неотправленными.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            view = View(box);
            Assert.Equal(ServerState.NewerOnServer, view.State);
            Assert.Single(view.New);
            Assert.Empty(view.Unsent);
            Sandbox.Git(box.Repo, "fetch", "--quiet", "origin");
        }
        Restore(box, items[1]);
        Assert.Equal("1", box.ServerSave);
        Assert.Empty(Read(box, HistoryKind.Variant));
    }

    [Fact]
    public void Only_the_confirmed_saves_are_loaded()
    {
        using var box = Played();
        box.PushFromOther("50");
        var shown = View(box).Head;
        box.PushFromOther("60");
        var launcher = new Launcher(box.Paths, new SilentUi());
        Assert.Equal(LauncherResult.Failed, launcher.Sync(shown));
        Assert.Contains("успели появиться другие", launcher.LastError);
        Assert.Equal("2", box.LocalSave);
        Assert.Equal(LauncherResult.Success, launcher.Sync(View(box).Head));
        Assert.Equal("60", box.LocalSave);
    }

    [Fact]
    public void Current_saves_and_unfinished_game_are_refused()
    {
        using var box = Played();
        var items = Read(box, HistoryKind.Snapshot);
        Assert.Contains("и так текущие", Restore(box, items[0], expected: false).LastError);
        box.WriteManifest(Sandbox.NewId(), "GameRunning");
        Assert.Contains("незавершённая игра", Restore(box, items[1], expected: false).LastError);
        Assert.Equal(items[0].Id, box.Head);
        Assert.Equal("2", box.ServerSave);
    }

    [Fact]
    public void Copy_is_made_before_the_game_and_restored()
    {
        using var box = new Sandbox();
        var binary = Enumerable.Range(0, 5000).Select(x => (byte)(x * 7)).Concat("\r\n\n"u8.ToArray()).ToArray();
        box.PushFromOther(saves => File.WriteAllBytes(Path.Combine(saves, "мир 1.dat"), binary));
        box.Run("play");
        box.Run("play");
        var copies = Read(box, HistoryKind.Copy);
        Assert.Equal(2, copies.Count);
        Assert.All(copies, x => Assert.Equal("Перед игрой", x.Origin));

        Restore(box, copies[0]);
        Assert.Equal("1", box.ServerSave);
        Assert.Equal(binary, File.ReadAllBytes(Path.Combine(box.RepoSaves, "мир 1.dat")));
        Assert.True(File.Exists(Path.Combine(box.RepoSaves, ".gitattributes")));
        Assert.Empty(Sandbox.Git(box.Repo, "status", "--porcelain"));
        // Файл, которого в копии ещё не было, исчезает и из сейвов.
        Restore(box, copies[1]);
        Assert.Equal("0", box.ServerSave);
        Assert.False(File.Exists(Path.Combine(box.RepoSaves, "мир 1.dat")));
        Assert.Equal("Перед возвратом", Read(box, HistoryKind.Copy)[0].Origin);
        Assert.Empty(Directory.GetDirectories(box.Paths.DataRoot, "restore-*"));
        box.AssertClean();
    }

    [Fact]
    public void Same_saves_are_copied_once()
    {
        using var box = new Sandbox();
        var copies = new SaveCopies(box.Paths.DefaultBackups, new LogWriter(new SilentUi()));
        copies.Make(box.RepoSaves, CopyReason.Game);
        copies.Make(box.RepoSaves, CopyReason.Restore);
        Assert.Single(copies.List());
    }

    [Fact]
    public void Damaged_copy_changes_nothing()
    {
        using var box = Played();
        var copy = Read(box, HistoryKind.Copy)[1];
        using (var archive = ZipFile.Open(copy.Id, ZipArchiveMode.Update))
        {
            archive.GetEntry("save.cfg")!.Delete();
            using var writer = new StreamWriter(archive.CreateEntry("save.cfg").Open());
            writer.Write("подмена");
        }
        Assert.Contains("повреждена", Restore(box, copy, expected: false).LastError);
        File.WriteAllText(copy.Id, "не архив");
        Assert.Contains("Не удалось прочитать", Restore(box, copy, expected: false).LastError);
        Assert.Null(History(box).ReadSummary(copy));
        Assert.Equal("2", box.LocalSave);
        Assert.Equal("2", box.ServerSave);
    }

    [Fact]
    public void Copies_are_limited_by_number_and_age()
    {
        using var box = new Sandbox();
        var folder = box.Paths.DefaultBackups;
        Directory.CreateDirectory(folder);
        string Add(DateTime made)
        {
            var file = Path.Combine(folder, $"{made:yyyy-MM-dd_HH-mm-ss}_game_0123456789ab.zip");
            File.WriteAllText(file, "x");
            return file;
        }
        var kept = new[] { Add(DateTime.Now.AddDays(-1)), Add(DateTime.Now.AddDays(-2)) };
        var extra = Add(DateTime.Now.AddDays(-3));
        var old = Add(DateTime.Now.AddDays(-40));
        var foreign = Path.Combine(folder, "мой архив.zip");
        File.WriteAllText(foreign, "x");

        var copies = new SaveCopies(folder, new LogWriter(new SilentUi()));
        copies.Trim(10, 30);
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(extra));
        copies.Trim(2, 30);
        Assert.False(File.Exists(extra));
        Assert.All(kept, x => Assert.True(File.Exists(x)));
        // Последняя копия остаётся, даже если давно не играли.
        File.Delete(kept[0]);
        File.Delete(kept[1]);
        old = Add(DateTime.Now.AddDays(-400));
        copies.Trim(1, 1);
        Assert.True(File.Exists(old));
        Assert.True(File.Exists(foreign));
    }

    [Fact]
    public void Copies_can_be_disabled_and_never_stop_the_game()
    {
        using var box = new Sandbox();
        Keep(box, x => x.Copies = false);
        box.Run("play");
        Assert.False(Directory.Exists(box.Paths.DefaultBackups));

        Keep(box, x => x.Copies = true);
        Directory.CreateDirectory(box.Paths.DefaultBackups);
        using (File.Create(Path.Combine(box.Paths.DefaultBackups, "занят.zip.tmp")))
            Assert.Contains("Копия сейвов не сделана", box.Run("play"));
        Assert.Equal("2", box.ServerSave);
        box.AssertClean();
    }

    [Fact]
    public void Superseded_game_after_a_crash_is_kept_as_a_copy()
    {
        using var box = new Sandbox();
        Keep(box, x => x.Copies = false);
        var id = Sandbox.NewId();
        Directory.Move(box.Shared, box.Temporary("original", id));
        box.CopySaves(box.Shared, "77");
        box.WriteManifest(id, "GameRunning");
        box.PushFromOther("50");
        box.Run("recover");
        Assert.Equal("50", box.LocalSave);

        var copy = Assert.Single(Read(box, HistoryKind.Copy));
        Assert.Contains("до сбоя", copy.Origin);
        Restore(box, copy);
        Assert.Equal("77", box.ServerSave);
    }

    [Theory]
    [InlineData(ConflictChoice.Server, "9", "1")]
    [InlineData(ConflictChoice.Offline, "1", "9")]
    public void Rejected_variant_can_be_restored_and_deleted(ConflictChoice choice, string kept, string rejected)
    {
        using var box = new Sandbox();
        box.Disconnect();
        box.Run("play", 0, "Y");
        box.Connect();
        box.PushFromOther("9");
        Synchronize(box, new ChooseUi(choice));
        Assert.Equal(kept, box.LocalSave);

        var variant = Assert.Single(Read(box, HistoryKind.Variant));
        Assert.StartsWith("backup/", variant.Id);
        Restore(box, variant);
        Assert.Equal(rejected, box.ServerSave);

        History(box).Delete(variant);
        Assert.Empty(Read(box, HistoryKind.Variant));
        Assert.False(box.BackupContains(rejected));
        Assert.Equal(rejected, box.ServerSave);
    }

    [Fact]
    public void Variants_of_another_computer_arrive_with_the_game()
    {
        using var box = new Sandbox();
        Sandbox.Git(box.Server, "branch", "backup/other-2026", "main");
        Assert.Empty(Read(box, HistoryKind.Variant));
        box.Run("play");
        var variant = Assert.Single(Read(box, HistoryKind.Variant));
        // Удалённый на другом компьютере вариант удаляется без ошибки, а без связи остаётся.
        box.Disconnect();
        Assert.Contains("Нет связи", Assert.Throws<LauncherException>(() => History(box).Delete(variant)).Message);
        Assert.Single(Read(box, HistoryKind.Variant));
        box.Connect();
        Sandbox.Git(box.Server, "branch", "-D", "backup/other-2026");
        History(box).Delete(variant);
        Assert.Empty(Read(box, HistoryKind.Variant));
    }

    [Fact]
    public void Summary_is_read_from_every_kind()
    {
        using var box = new Sandbox();
        box.PushFromOther(saves => File.WriteAllText(Path.Combine(saves, "CompleteSave.cfg"), SummaryTests.SaveText("level_us_16_01", rank: 27)));
        box.Run("play");
        box.Run("play");
        Sandbox.Git(box.Server, "branch", "backup/x", "main");
        box.Run("play");
        foreach (var kind in Enum.GetValues<HistoryKind>())
            Assert.Equal(27, History(box).ReadSummary(Read(box, kind)[0])?.Rank);
    }

    static SyncOutcome Synchronize(Sandbox box, ILauncherUi? ui = null)
    {
        var launcher = new Launcher(box.Paths, ui ?? new SilentUi());
        Assert.True(launcher.Sync() == LauncherResult.Success, launcher.LastError);
        return launcher.Outcome;
    }

    [Fact]
    public void Newer_saves_are_loaded_without_a_game()
    {
        using var box = Played();
        Assert.Equal(SyncOutcome.Same, Synchronize(box));
        var copies = Read(box, HistoryKind.Copy).Count;
        box.PushFromOther("50");
        Assert.Equal(SyncOutcome.Loaded, Synchronize(box));
        Assert.Equal("50", box.LocalSave);
        Assert.Equal(copies + 1, Read(box, HistoryKind.Copy).Count);
        Assert.Equal("Перед загрузкой с сервера", Read(box, HistoryKind.Copy)[0].Origin);
        Assert.Equal(SyncOutcome.Same, Synchronize(box));
        box.AssertClean();
    }

    [Fact]
    public void Unsent_saves_are_sent_without_a_game()
    {
        using var box = Played();
        box.Disconnect();
        Assert.True(Restore(box, Read(box, HistoryKind.Snapshot)[2]).Unsent);
        Assert.Equal(SyncOutcome.Offline, Synchronize(box));
        Assert.Equal("0", box.LocalSave);
        box.Connect();
        Assert.Equal(SyncOutcome.Sent, Synchronize(box));
        Assert.Equal("0", box.ServerSave);
        Assert.False(box.HasOfflineMark);
    }

    [Theory]
    [InlineData(ConflictChoice.Server, SyncOutcome.Loaded, "50")]
    [InlineData(ConflictChoice.Offline, SyncOutcome.Sent, "0")]
    public void Conflict_without_a_game_is_decided_by_the_player(ConflictChoice choice, SyncOutcome outcome, string kept)
    {
        using var box = Played();
        box.Disconnect();
        Restore(box, Read(box, HistoryKind.Snapshot)[2]);
        box.Connect();
        box.PushFromOther("50");
        Assert.Equal(outcome, Synchronize(box, new ChooseUi(choice)));
        Assert.Equal(kept, box.LocalSave);
        Assert.Equal(kept, box.ServerSave);
        Assert.Single(Read(box, HistoryKind.Variant));
    }

    [Fact]
    public void Unfinished_game_is_not_synchronized()
    {
        using var box = Played();
        box.PushFromOther("50");
        box.WriteManifest(Sandbox.NewId(), "GameRunning");
        var launcher = new Launcher(box.Paths, new SilentUi());
        Assert.Equal(LauncherResult.Failed, launcher.Sync());
        Assert.Contains("незавершённая игра", launcher.LastError);
        Assert.Equal("2", box.LocalSave);
    }
}
