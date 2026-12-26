using System.IO.Compression;

namespace SnowDepot.Tests;

/// <summary>Несколько профилей в одном репозитории. Проверки разнесены по классам, чтобы идти параллельно.</summary>
public abstract class ProfileBase
{
    /// <summary>Компьютер со своим репозиторием. Сервер у всех общий.</summary>
    protected sealed class Computer(Sandbox box, AppPaths paths)
    {
        public AppPaths Paths => paths;
        public LauncherConfig Config => LauncherConfig.Resolve(Settings.Load(paths.SettingsFile), paths);
        public string Repo => Config.Repository;
        public string? Error { get; private set; }

        public Launcher Do(Func<Launcher, LauncherResult> action, bool expected = true)
        {
            var launcher = new Launcher(paths, new SilentUi());
            var result = action(launcher);
            Error = launcher.LastError;
            Assert.True(expected == (result == LauncherResult.Success), launcher.LastError ?? "действие удалось");
            return launcher;
        }

        public string Create(string name, ProfileSource? source = null) =>
            Do(x => x.CreateProfile(name, source ?? new ProfileSource.NewGame(KeepSettings: true))).CreatedProfile!;

        public void Select(string id) => Do(x => x.SelectProfile(id));
        public ProfileInfo[] List() => [.. ProfileList.ReadServer(Config, paths)];
        public ProfileInfo Find(string id) => List().Single(x => x.Id == id);
        public string Saved(string file = "save.cfg") => File.ReadAllText(Path.Combine(Repo, "remote", file)).Trim();
        public bool Has(string file) => File.Exists(Path.Combine(Repo, "remote", file));
        public string OnServer(string id) => Sandbox.Git(box.Server, "show", $"{Config.ForProfile(id).Branch}:remote/save.cfg");
        public ServerState State => ServerView.Read(paths, Config).State;

        /// <summary>Правка сейвов без запуска игры: снимок остаётся здесь.</summary>
        public void Commit(string value)
        {
            File.WriteAllText(Path.Combine(Repo, "remote", "save.cfg"), value);
            Sandbox.Git(Repo, "-c", "user.name=T", "-c", "user.email=t@example.invalid", "commit", "-qam", "Integration");
        }
    }

    protected static Computer First(Sandbox box) => new(box, box.Paths);

    protected static Computer Second(Sandbox box)
    {
        var paths = new AppPaths(Path.Combine(box.Root, "Second"), Path.Combine(box.Root, "SecondPublic"));
        Directory.CreateDirectory(Path.GetDirectoryName(paths.DefaultSharedSaves)!);
        box.Settings.Save(paths.SettingsFile);
        new RepositorySetup(paths, new SilentUi()).Clone(box.Server, LauncherConfig.Resolve(box.Settings, paths));
        return new(box, paths);
    }

    protected static void AddGameSettings(Sandbox box) => box.PushFromOther(saves =>
    {
        File.WriteAllText(Path.Combine(saves, "CompleteSave.cfg"), SummaryTests.SaveText());
        File.WriteAllText(Path.Combine(saves, "user_settings.cfg"), "русский");
        File.WriteAllText(Path.Combine(saves, "video.cfg"), "графика");
        File.WriteAllText(Path.Combine(saves, "user_profile.cfg"), "прогресс");
    });
}

public sealed class ProfileTests : ProfileBase
{
    [Fact]
    public void New_game_starts_from_scratch_and_keeps_the_first_profile()
    {
        using var box = new Sandbox();
        AddGameSettings(box);
        box.Run("play");
        var pc = First(box);
        var main = box.Head;

        var id = pc.Create("  С   нуля ");
        Assert.Equal(id, pc.Config.ProfileId);
        Assert.Equal(["snowdepot-new-game", "user_settings.cfg", "video.cfg"], Directory.GetFiles(box.RepoSaves).Select(Path.GetFileName).Order());
        Assert.Equal("русский", pc.Saved("user_settings.cfg"));
        Assert.True(Overview.Read(box.Paths) is { State: OverviewState.Ready, Profile: "С нуля", Profiles: 2, Local.Fresh: true });
        Assert.Equal(ServerState.Synchronized, pc.State);

        box.Run("check");
        box.Run("play");
        box.AssertClean();
        Assert.Equal("1", pc.Saved());
        Assert.False(pc.Has("snowdepot-new-game"));
        Assert.Equal("1", pc.OnServer(id));
        Assert.Equal(main, Sandbox.Git(box.Server, "rev-parse", "main"));

        pc.Select("main");
        Assert.Equal("1", pc.Saved());
        Assert.True(pc.Has("CompleteSave.cfg"));
        Assert.Equal(main, box.Head);
        box.Run("play");
        Assert.Equal(("2", "1"), (box.ServerSave, pc.OnServer(id)));

        // Без настроек папка пустая, но играть всё равно можно.
        var empty = pc.Create("Пустой", new ProfileSource.NewGame(KeepSettings: false));
        Assert.Equal(["snowdepot-new-game"], Directory.GetFiles(box.RepoSaves).Select(Path.GetFileName));
        box.Run("play");
        Assert.Equal("1", pc.OnServer(empty));
    }

    [Fact]
    public void History_copies_and_compaction_are_separate()
    {
        using var box = new Sandbox();
        box.Run("play");
        var pc = First(box);
        var id = pc.Create("Копия", new ProfileSource.Saves());
        Assert.Equal(1, box.SnapshotCount);
        Assert.Contains("начало профиля", new SaveHistory(box.Paths, pc.Config).Read()[0].Origin);
        // Три снимка — предел из настроек проверки: история сжимается до одного.
        box.Run("play");
        Assert.Equal(2, box.SnapshotCount);
        box.Run("play");
        Assert.Equal((1, "3"), (box.SnapshotCount, pc.OnServer(id)));
        Assert.Equal("1", box.ServerSave);
        Assert.Equal(2, new SaveHistory(box.Paths, pc.Config).Read().Count(x => x.Kind == HistoryKind.Copy));

        pc.Select("main");
        Assert.Equal(2, box.SnapshotCount);
        Assert.Equal(1, new SaveHistory(box.Paths, pc.Config).Read().Count(x => x.Kind == HistoryKind.Copy));
        Assert.Equal(ServerState.Synchronized, pc.State);
    }

    [Fact]
    public void Repository_is_copied_with_its_profile()
    {
        using var box = new Sandbox();
        var pc = First(box);
        var id = pc.Create("Переезд", new ProfileSource.Saves());
        var target = pc.Config.ForRepository(Path.Combine(box.Root, "moved"));
        Assert.Equal("main", target.ProfileId);
        var setup = new RepositorySetup(box.Paths, new SilentUi());
        setup.CopyFrom(box.Repo, target);
        Assert.Equal(id, target.ForRepository(target.Repository).ProfileId);

        // Неотправленное есть не в выбранном профиле: копия всё равно раздвоила бы его.
        pc.Commit("9");
        pc.Select("main");
        Assert.Contains("неотправленные", Assert.Throws<LauncherException>(() => setup.CopyFrom(box.Repo, target.ForRepository(Path.Combine(box.Root, "again")))).Message);
    }
}

public sealed class ProfileSourceTests : ProfileBase
{
    [Fact]
    public void Profile_starts_from_any_saves()
    {
        using var box = new Sandbox();
        box.Settings.History.Compact = false;
        box.SaveSettings();
        box.Run("play");
        box.Run("play");
        var pc = First(box);
        var items = new SaveHistory(box.Paths, pc.Config).Read();

        pc.Create("Снимок", new ProfileSource.Saves(items.Single(x => x.Kind == HistoryKind.Snapshot && x.Id == Sandbox.Git(box.Repo, "rev-parse", "HEAD~2"))));
        Assert.Equal("0", pc.Saved());
        pc.Select("main");
        pc.Create("Архив", new ProfileSource.Saves(items.First(x => x.Kind == HistoryKind.Copy)));
        Assert.Equal("1", pc.Saved());

        // Снимок, который есть только на сервере, загружается по просьбе. Текущие сейвы первого профиля прежние.
        pc.Select("main");
        box.PushFromOther("90");
        var added = ServerView.Read(box.Paths, pc.Config).New.Single();
        pc.Create("Сервер", new ProfileSource.Saves(added));
        Assert.Equal("90", pc.Saved());
        pc.Select("main");
        Assert.Equal("2", pc.Saved());

        var folder = Path.Combine(box.Root, "мои сейвы");
        pc.Do(x => x.CreateProfile("Папка", new ProfileSource.Folder(folder)), expected: false);
        Directory.CreateDirectory(Path.Combine(folder, "remote", "deep"));
        File.WriteAllText(Path.Combine(folder, "remote", "save.cfg"), "7");
        pc.Do(x => x.CreateProfile("Папка", new ProfileSource.Folder(folder)), expected: false);
        Assert.Contains("нет сейвов", pc.Error);
        File.WriteAllText(Path.Combine(folder, "remote", "CompleteSave1.cfg"), "{}");
        File.WriteAllText(Path.Combine(folder, "remote", "deep", "more.cfg"), "x");
        pc.Create("Папка", new ProfileSource.Folder(folder));
        Assert.Equal(("7", "x"), (pc.Saved(), pc.Saved(@"deep\more.cfg")));
        ZipFile.CreateFromDirectory(folder, folder + ".zip", CompressionLevel.Fastest, includeBaseDirectory: true);
        pc.Create("Zip", new ProfileSource.Folder(folder + ".zip"));
        Assert.Equal(("7", "x"), (pc.Saved(), pc.Saved(@"deep\more.cfg")));
        Assert.Equal(6, pc.List().Length);
        Assert.Empty(Directory.GetDirectories(box.Paths.DataRoot, "restore-*"));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(box.Repo, ".git"), "snowdepot-*"));
    }

    [Fact]
    public void Names_are_shared_and_unique()
    {
        using var box = new Sandbox();
        var first = First(box);
        var second = Second(box);
        Assert.Equal("Основной", first.Find("main").Name);
        var id = first.Create("Андрей");
        first.Do(x => x.CreateProfile("андрей", new ProfileSource.NewGame(true)), expected: false);
        Assert.Contains("уже есть", first.Error);
        first.Do(x => x.CreateProfile("основной", new ProfileSource.NewGame(true)), expected: false);
        first.Do(x => x.CreateProfile(" ", new ProfileSource.NewGame(true)), expected: false);
        first.Do(x => x.CreateProfile(new string('я', ProfileNames.MaxLength + 1), new ProfileSource.NewGame(true)), expected: false);

        // Второй компьютер об этом ещё не знает, но чужое имя не теряется.
        second.Do(x => x.RenameProfile("main", "Папа"));
        Assert.Equal(["Папа", "Андрей"], first.List().Select(x => x.Name));
        first.Do(x => x.RenameProfile(id, "Андрей 2"));
        Assert.Equal("Андрей 2", Overview.Read(box.Paths).Profile);
        Assert.Equal(["Папа", "Андрей 2"], second.List().Select(x => x.Name));
        Assert.Equal(1, box.SnapshotCount);
        Assert.DoesNotContain("Андрей 2", ErrorReport.Build(box.Paths, "Профиль «Андрей 2» занят", null));

        // Без связи имя помнит этот компьютер.
        box.Disconnect();
        Assert.Equal("Андрей 2", ProfileList.Read(first.Config, box.Paths).Single(x => x.Selected).Name);
        box.Connect();
    }
}

public sealed class ProfileServerTests : ProfileBase
{
    [Fact]
    public void Another_computer_sees_and_downloads_the_profile()
    {
        using var box = new Sandbox();
        AddGameSettings(box);
        box.Run("play");
        var first = First(box);
        var id = first.Create("Маша", new ProfileSource.Saves());

        var second = Second(box);
        // Чужие сейвы сами не загружаются.
        Assert.DoesNotContain("profile", Sandbox.Git(second.Repo, "for-each-ref"));
        Assert.Equal(["main"], ProfileList.Read(second.Config, second.Paths).Select(x => x.Id));
        var item = second.Find(id);
        Assert.Equal(("Маша", ProfileState.ServerOnly, 27, false), (item.Name, item.State, item.Snapshot!.Summary!.Rank, item.Selected));
        Assert.Equal(ProfileState.Synchronized, second.Find("main").State);
        Assert.DoesNotContain("profile", Sandbox.Git(second.Repo, "for-each-ref"));

        second.Select(id);
        Assert.Equal(("1", ServerState.Synchronized), (second.Saved(), second.State));
        Assert.Equal("Маша", Overview.Read(second.Paths).Profile);

        // Играют разными профилями одновременно: никто никому не мешает.
        first.Select("main");
        box.Run("play");
        second.Commit("70");
        Assert.Equal(ProfileState.Unsent, second.Find(id).State);
        second.Do(x => x.Sync());
        Assert.Equal(("2", "70"), (box.ServerSave, first.OnServer(id)));
        Assert.Equal(ProfileState.NewerOnServer, first.Find(id).State);
        first.Select(id);
        Assert.Equal(ServerState.NewerOnServer, first.State);
        box.Run("play");
        Assert.Equal("71", first.OnServer(id));
    }

    [Fact]
    public void Compacted_profile_is_not_newer()
    {
        using var box = new Sandbox();
        var first = First(box);
        var id = first.Create("Сжатый", new ProfileSource.Saves());
        box.Run("play");
        box.Settings.History.Compact = false;
        var second = Second(box);
        second.Select(id);
        box.Run("play");
        // На сервере остался один снимок с прежними датой и содержимым, а здесь их два.
        second.Do(x => x.Sync());
        Assert.Equal(ProfileState.Synchronized, second.Find(id).State);
        Assert.Equal("2", second.Saved());
    }

    [Fact]
    public void Offline_saves_and_conflicts_stay_in_their_profile()
    {
        using var box = new Sandbox();
        var pc = First(box);
        var id = pc.Create("Офлайн", new ProfileSource.Saves());
        box.Disconnect();
        box.Run("play", 0, "Y");
        Assert.False(box.HasOfflineMark);
        pc.Do(x => x.CreateProfile("Ещё", new ProfileSource.NewGame(true)), expected: false);
        Assert.Contains("Нет связи с сервером", pc.Error);
        pc.Select("main");
        Assert.Equal("0", pc.Saved());
        Assert.Equal(ServerState.Unavailable, pc.State);
        box.Connect();

        box.Run("play");
        Assert.Equal(("1", "0"), (box.ServerSave, pc.OnServer(id)));
        Assert.Equal(ProfileState.Unsent, pc.Find(id).State);

        // На сервере появились другие сейвы профиля: выбирает игрок, второй вариант виден только здесь.
        var second = Second(box);
        second.Select(id);
        second.Commit("50");
        second.Do(x => x.Sync());
        pc.Select(id);
        Assert.Equal(ServerState.Diverged, pc.State);
        box.Run("play", 0, "1");
        Assert.Equal("51", pc.OnServer(id));
        Assert.Single(new SaveHistory(box.Paths, pc.Config).Read(), x => x.Kind == HistoryKind.Variant);
        pc.Select("main");
        box.Run("play");
        Assert.DoesNotContain(new SaveHistory(box.Paths, pc.Config).Read(), x => x.Kind == HistoryKind.Variant);
    }
}

public sealed class ProfileSessionTests : ProfileBase
{
    [Fact]
    public void Deleted_profile_leaves_copies()
    {
        using var box = new Sandbox();
        var first = First(box);
        var id = first.Create("Лишний: 1", new ProfileSource.Saves());
        box.Run("play");
        var second = Second(box);
        Assert.Equal("Лишний: 1", second.Find(id).Name);
        second.Select(id);
        first.Do(x => x.DeleteProfile(id), expected: false);
        Assert.Contains("Сначала выбери другой", first.Error);
        first.Do(x => x.DeleteProfile("main"), expected: false);

        first.Select("main");
        var folder = first.Do(x => x.DeleteProfile(id)).DeletedCopies!;
        Assert.StartsWith("Лишний_ 1", Path.GetFileName(folder));
        Assert.Equal(2, Directory.GetFiles(folder, "*.zip").Length);
        Assert.Equal(["main"], first.List().Select(x => x.Id));
        Assert.DoesNotContain(id, Sandbox.Git(box.Server, "for-each-ref"));
        Assert.DoesNotContain(id, Sandbox.Git(box.Repo, "for-each-ref"));
        // Удалённый профиль можно вернуть из копии.
        var copy = Directory.GetFiles(folder, "*_profile_*.zip").Single();
        using (var archive = ZipFile.OpenRead(copy)) Assert.Contains(archive.Entries, x => x.Name == "save.cfg");

        // На другом компьютере сейвы целы, но сами на сервер не возвращаются.
        Assert.Equal((ServerState.Removed, ProfileState.Removed), (second.State, second.Find(id).State));
        Assert.Equal("Лишний: 1", second.Find(id).Name);
        second.Do(x => x.Play(), expected: false);
        Assert.Contains("удалили на другом компьютере", second.Error);
        Assert.Equal("1", second.Saved());
        second.Do(x => x.Sync());
        Assert.Equal(("1", ServerState.Synchronized), (first.OnServer(id), second.State));

        // Профиль, которого нет на сервере, убирается и отсюда.
        Sandbox.Git(box.Server, "update-ref", "-d", "refs/heads/profile/" + id);
        second.Select("main");
        Assert.Equal(ProfileState.Removed, second.Find(id).State);
        second.Do(x => x.DeleteProfile(id));
        Assert.Equal(["main"], second.List().Select(x => x.Id));
    }

    [Fact]
    public void Played_saves_return_to_the_profile_of_the_game()
    {
        using var box = new Sandbox();
        var pc = First(box);
        var id = pc.Create("Игрок", new ProfileSource.Saves());

        // Программа закрылась во время игры, запись о сессии осталась.
        File.WriteAllText(box.HoldFile, "");
        using (var play = box.StartInBackground("play"))
        {
            Sandbox.WaitFor(() => File.Exists(box.Manifest) && File.ReadAllText(box.Manifest).Contains("GameRunning"), "игра");
            play.Kill();
        }
        pc.Do(x => x.SelectProfile("main"), expected: false);
        Assert.Equal(id, pc.Config.ProfileId);
        File.Delete(box.HoldFile);
        Sandbox.WaitFor(() => !SessionFiles.IsRunning(Path.GetFileNameWithoutExtension(box.GameExe)), "выход из игры");
        Assert.True(Overview.Read(box.Paths) is { State: OverviewState.Interrupted, Profile: "Игрок" });

        // Даже если выбран другой профиль.
        Sandbox.Git(box.Repo, "switch", "-q", "main");
        box.Run("recover");
        box.AssertClean();
        Assert.Equal(("0", "1"), (box.ServerSave, pc.OnServer(id)));
        Assert.Equal("main", pc.Config.ProfileId);

        // Скрипт знает только первый профиль, выбранный при этом остаётся выбранным.
        pc.Select(id);
        var session = Sandbox.NewId();
        box.CopySaves(box.Temporary("played", session), "60");
        box.WriteManifest(session, "OriginalRestored");
        box.Run("recover");
        box.AssertClean();
        Assert.Equal(("60", "1", id), (box.ServerSave, pc.OnServer(id), pc.Config.ProfileId));
        Assert.Equal("1", pc.Saved());
    }

    [Fact]
    public void Interrupted_switch_is_finished()
    {
        using var box = new Sandbox();
        var pc = First(box);
        box.Run("play");
        var id = pc.Create("Новый");
        pc.Select("main");
        // Файлы сменились не полностью, ветка прежняя.
        File.WriteAllText(Path.Combine(box.Repo, ".git", "snowdepot-switch"), "ref: refs/heads/profile/" + id);
        File.Delete(box.RepoSave);
        Assert.Equal(id, pc.Config.ProfileId);
        box.Run("play");
        Assert.Equal(("1", "1"), (pc.OnServer(id), box.ServerSave));
        Assert.Equal("profile/" + id, Sandbox.Git(box.Repo, "branch", "--show-current"));
        Assert.False(File.Exists(Path.Combine(box.Repo, ".git", "snowdepot-switch")));
    }
}
