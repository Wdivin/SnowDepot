namespace SnowDepot.Tests;

/// <summary>Перенос первого профиля из ветки main в свою.</summary>
public sealed class SeparateTests : ProfileBase
{
    static string First(Computer pc) => Assert.IsType<string>(ProfileNames.Known(pc.Paths).First);
    static string[] ServerRefs(Sandbox box) => Sandbox.Git(box.Server, "for-each-ref", "--format=%(refname:strip=2)").Split('\n');

    static void AssertReadme(Sandbox box)
    {
        Assert.Equal("README.md", Sandbox.Git(box.Server, "ls-tree", "-r", "--name-only", "main"));
        Assert.Equal("1", Sandbox.Git(box.Server, "rev-list", "--count", "main"));
    }

    [Fact]
    public void Profile_moves_with_everything_it_has()
    {
        using var box = new Sandbox();
        // Отложенный вариант: здесь и на сервере разные сейвы.
        box.Disconnect();
        box.Run("play", 0, "Y");
        box.Connect();
        box.PushFromOther("50");
        box.Run("play", 0, "1");
        var pc = First(box, out var other);
        pc.Do(x => x.RenameProfile("main", "Андрей"));
        Assert.True(Overview.Read(box.Paths).InMain);
        var (head, count, copies) = (box.Head, box.SnapshotCount, new SaveHistory(box.Paths, pc.Config).Read().Count(x => x.Kind == HistoryKind.Copy));
        Assert.True(copies > 0);

        pc.Do(x => x.Separate());
        var id = First(pc);
        AssertReadme(box);
        Assert.Equal((id, head, count, "51"), (pc.Config.ProfileId, box.Head, box.SnapshotCount, pc.Saved()));
        Assert.Equal((head, "51"), (Sandbox.Git(box.Server, "rev-parse", "profile/" + id), pc.OnServer(id)));
        Assert.DoesNotContain(ServerRefs(box), x => x.StartsWith("backup/", StringComparison.Ordinal));
        Assert.Single(ServerRefs(box), x => x.StartsWith($"profile-backup/{id}/", StringComparison.Ordinal));
        Assert.DoesNotContain("refs/heads/main", Sandbox.Git(box.Repo, "for-each-ref"));
        Assert.DoesNotContain("origin/backup", Sandbox.Git(box.Repo, "for-each-ref"));
        var history = new SaveHistory(box.Paths, pc.Config).Read();
        Assert.Equal((copies, 1), (history.Count(x => x.Kind == HistoryKind.Copy), history.Count(x => x.Kind == HistoryKind.Variant)));
        Assert.Empty(Directory.GetFiles(box.Paths.DefaultBackups, "*.zip"));
        Assert.True(Overview.Read(box.Paths) is { InMain: false, Profile: "Андрей", Profiles: 1, State: OverviewState.Ready });
        Assert.Equal(ServerState.Synchronized, pc.State);
        Assert.Equal([id], pc.List().Select(x => x.Id));

        // Повтор ничего не делает, игра и возврат к варианту идут как раньше.
        pc.Do(x => x.Separate());
        box.Run("check");
        box.Run("play");
        box.AssertClean();
        Assert.Equal("52", pc.OnServer(id));
        pc.Do(x => x.Restore(history.Single(y => y.Kind == HistoryKind.Variant)));
        Assert.Equal("1", pc.OnServer(id));
        AssertReadme(box);

        // Первый профиль теперь можно и удалить, а его прежнее имя свободно.
        pc.Create("Другой");
        pc.Do(x => x.DeleteProfile(id));
        pc.Create("Андрей");
        Assert.DoesNotContain(ServerRefs(box), x => x.Contains(id, StringComparison.Ordinal));
        Assert.Equal(2, pc.List().Length);
        // Новому компьютеру достаётся один из оставшихся.
        Assert.Contains(Clone(box, other).Config.ProfileId, pc.List().Select(x => x.Id));
    }

    static Computer First(Sandbox box, out AppPaths other)
    {
        other = new AppPaths(Path.Combine(box.Root, "Third"), Path.Combine(box.Root, "ThirdPublic"));
        return First(box);
    }

    static Computer Clone(Sandbox box, AppPaths paths)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(paths.DefaultSharedSaves)!);
        box.Settings.Save(paths.SettingsFile);
        new RepositorySetup(paths, new SilentUi()).Clone(box.Server, LauncherConfig.Resolve(box.Settings, paths));
        return new(box, paths);
    }

    [Fact]
    public void Other_computer_follows_and_keeps_unsent_saves()
    {
        using var box = new Sandbox();
        var first = First(box);
        var second = Second(box);
        first.Do(x => x.Separate());
        var id = First(first);
        second.Commit("70");

        Assert.Equal(ServerState.Moved, second.State);
        Assert.Throws<MainMovedException>(() => second.List());
        Assert.Equal(("main", "70"), (second.Config.ProfileId, second.Saved()));
        second.Do(x => x.FollowSeparation());
        Assert.Equal((id, "70", ServerState.Unsent), (second.Config.ProfileId, second.Saved(), second.State));
        second.Do(x => x.Sync());
        Assert.Equal("70", first.OnServer(id));
        Assert.Equal(ProfileState.NewerOnServer, first.Find(id).State);
        AssertReadme(box);
        box.Run("play");
        Assert.Equal("71", first.OnServer(id));
    }

    [Fact]
    public void Playing_without_looking_at_the_server_is_enough_to_follow()
    {
        using var box = new Sandbox();
        var second = Second(box);
        // Не отправлено здесь, а на сервере уже другое: выбирает игрок, как и до переноса.
        box.Disconnect();
        box.Run("play", 0, "Y");
        box.Connect();
        second.Commit("50");
        second.Do(x => x.Sync());
        second.Do(x => x.Separate());
        var pc = First(box);
        box.Run("play", 0, "2");
        Assert.Equal(First(second), pc.Config.ProfileId);
        Assert.Equal("2", pc.OnServer(pc.Config.ProfileId));
        Assert.Contains(new SaveHistory(box.Paths, pc.Config).Read(), x => x.Kind == HistoryKind.Variant);
        AssertReadme(box);
    }

    [Fact]
    public void Move_during_a_game_does_not_lose_it()
    {
        using var box = new Sandbox();
        var second = Second(box);
        File.WriteAllText(box.HoldFile, "");
        using (var play = box.StartInBackground("play"))
        {
            Sandbox.WaitFor(() => box.ReadManifest().Contains("GameRunning"), "игра");
            second.Do(x => x.Separate());
            File.Delete(box.HoldFile);
            Assert.True(play.WaitForExit(60000));
            Assert.Equal(0, play.ExitCode);
        }
        box.AssertClean();
        var pc = First(box);
        Assert.Equal((First(second), "1", ServerState.Synchronized), (pc.Config.ProfileId, pc.Saved(), pc.State));
        Assert.Equal("1", second.OnServer(pc.Config.ProfileId));
        AssertReadme(box);
    }

    [Fact]
    public void Interrupted_game_returns_to_the_moved_profile()
    {
        using var box = new Sandbox();
        var second = Second(box);
        File.WriteAllText(box.HoldFile, "");
        using (var play = box.StartInBackground("play"))
        {
            Sandbox.WaitFor(() => box.ReadManifest().Contains("GameRunning"), "игра");
            play.Kill();
        }
        second.Do(x => x.Separate());
        File.Delete(box.HoldFile);
        Sandbox.WaitFor(() => !SessionFiles.IsRunning(Path.GetFileNameWithoutExtension(box.GameExe)), "выход из игры");
        var pc = First(box);
        box.Run("play");
        box.AssertClean();
        var id = First(second);
        Assert.Equal((id, "2"), (pc.Config.ProfileId, pc.OnServer(id)));

        // Сессия скрипта тоже относится к бывшему main, даже если выбран другой профиль.
        var other = pc.Create("Другой");
        var session = Sandbox.NewId();
        box.CopySaves(box.Temporary("played", session), "60");
        box.WriteManifest(session, "OriginalRestored");
        box.Run("recover");
        Assert.Equal((other, "60"), (pc.Config.ProfileId, pc.OnServer(id)));
    }

    [Fact]
    public void Selected_profile_stays_selected()
    {
        using var box = new Sandbox();
        var pc = First(box);
        var second = Second(box);
        var other = pc.Create("Другой");
        pc.Do(x => x.DeleteProfile("main"), expected: false);
        Assert.Contains("вкладке «Сервер»", pc.Error);
        pc.Do(x => x.Separate());
        var id = First(pc);
        Assert.Equal(other, pc.Config.ProfileId);
        Assert.Equal(["Другой", "Основной"], pc.List().Select(x => x.Name));

        // Второй компьютер уже загрузил профиль под новым именем, а прежняя ветка со своими сейвами осталась.
        Sandbox.Git(second.Repo, "fetch", "-q", "origin", $"profile/{id}:profile/{id}");
        second.Commit("70");
        second.Do(x => x.Separate());
        Assert.Equal((id, "70"), (second.Config.ProfileId, second.Saved()));
        second.Do(x => x.Sync());
        pc.Select("main");
        Assert.Equal(id, pc.Config.ProfileId);
        box.Run("play");
        Assert.Equal("71", pc.OnServer(id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Older_version_may_have_taken_the_readme_for_saves(bool play)
    {
        using var box = new Sandbox();
        var second = Second(box);
        second.Do(x => x.Separate());
        // Так ведёт себя 1.1.0: принимает описание и не находит сейвов. Имён профилей она не знает.
        Sandbox.Git(box.Repo, "fetch", "-q", "origin", "main");
        Sandbox.Git(box.Repo, "reset", "-q", "--hard", "FETCH_HEAD");
        var pc = First(box);
        Assert.Equal(ServerState.Moved, pc.State);
        File.Delete(box.Paths.ProfilesFile);
        box.Disconnect();
        pc.Do(x => x.FollowSeparation(), expected: false);
        Assert.Contains("связи с ним нет", pc.Error);
        box.Connect();
        if (play) box.Run("play");
        else pc.Do(x => x.FollowSeparation());
        var id = First(second);
        Assert.Equal((id, play ? "1" : "0", ServerState.Synchronized), (pc.Config.ProfileId, pc.Saved(), pc.State));
        Assert.Equal(play ? "1" : "0", pc.OnServer(id));
        AssertReadme(box);
    }

    [Fact]
    public void Move_needs_connection_and_changes_nothing_without_it()
    {
        using var box = new Sandbox();
        var pc = First(box);
        box.Disconnect();
        pc.Do(x => x.Separate(), expected: false);
        box.Connect();
        Assert.Equal(("main", "0"), (pc.Config.ProfileId, box.ServerSave));

        // Сервер запретил отправку: ни одна ветка не меняется.
        File.WriteAllText(Path.Combine(box.Server, "hooks", "pre-receive"), "#!/bin/sh\nexit 1\n");
        var before = Sandbox.Git(box.Server, "for-each-ref");
        pc.Do(x => x.Separate(), expected: false);
        Assert.Equal((before, "main"), (Sandbox.Git(box.Server, "for-each-ref"), pc.Config.ProfileId));
        File.Delete(Path.Combine(box.Server, "hooks", "pre-receive"));
        pc.Do(x => x.Separate());
        AssertReadme(box);
    }
}
