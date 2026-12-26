using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;

namespace SnowDepot.Tests;

/// <summary>Сейвы только на этом компьютере.</summary>
public abstract class LocalBase : ProfileBase
{
    /// <summary>Вместо общего репозитория — свой, из сейвов игры и без сервера. Пустой сервер ждёт подключения.</summary>
    protected static Computer Alone(Sandbox box, bool saves = true)
    {
        Directory.Move(box.Repo, Path.Combine(box.Root, "unused"));
        Directory.Move(box.Server, Path.Combine(box.Root, "unused.git"));
        Sandbox.Git(box.Root, "init", "--quiet", "--bare", "-b", "main", box.Server);
        if (saves)
        {
            File.WriteAllText(Path.Combine(box.Shared, "save.cfg"), "5");
            File.WriteAllText(Path.Combine(box.Shared, "CompleteSave.cfg"), SummaryTests.SaveText());
            File.WriteAllText(Path.Combine(box.Shared, "user_settings.cfg"), "русский");
        }
        else File.Delete(box.OtherUserFile);
        new RepositorySetup(box.Paths, new SilentUi()).CreateLocal(LauncherConfig.Resolve(box.Settings, box.Paths));
        return First(box);
    }

    protected static string[] Heads(string server) =>
        [.. Sandbox.Git(server, "for-each-ref", "--format=%(refname:strip=2)").Split('\n', StringSplitOptions.RemoveEmptyEntries)];

    protected static bool IsLocal(Computer pc) => Overview.ReadServer(pc.Config).OnlyHere;

    protected static Computer Join(Sandbox box, string folder)
    {
        var paths = new AppPaths(Path.Combine(box.Root, folder), Path.Combine(box.Root, folder + "Public"));
        Directory.CreateDirectory(Path.GetDirectoryName(paths.DefaultSharedSaves)!);
        box.Settings.Save(paths.SettingsFile);
        new RepositorySetup(paths, new SilentUi()).Clone(box.Server, LauncherConfig.Resolve(box.Settings, paths));
        return new(box, paths);
    }
}

public sealed class LocalTests : LocalBase
{
    [Fact]
    public void Everything_works_without_a_server()
    {
        using var box = new Sandbox();
        var pc = Alone(box);
        var first = pc.Config.ProfileId;
        Assert.Equal(("5", ServerState.Local), (pc.Saved(), pc.State));
        Assert.True(Overview.Read(box.Paths) is { State: OverviewState.Ready, OnlyHere: true, InMain: false, Profile: "Основной", Profiles: 1 });
        box.Run("check");
        var output = box.Run("play");
        box.AssertClean();
        Assert.Equal("6", pc.Saved());
        foreach (var command in new[] { "fetch", "push", "ls-remote" }) Assert.DoesNotContain($"\" {command} ", output);

        // Копия делается сразу после игры, а не перед следующей.
        var copies = new SaveHistory(box.Paths, pc.Config).Read().Where(x => x.Kind == HistoryKind.Copy).ToArray();
        Assert.Equal(["После игры", "Перед игрой"], copies.Select(x => x.Origin));
        // Сжатие идёт и без сервера.
        for (var i = 0; i < 3; i++) box.Run("play");
        Assert.Equal("9", pc.Saved());
        Assert.InRange(box.SnapshotCount, 1, 2);

        // Возврат и правка.
        var oldest = new SaveHistory(box.Paths, pc.Config).Read().Last(x => x.Kind == HistoryKind.Copy);
        Assert.False(pc.Do(x => x.Restore(oldest)).Unsent);
        Assert.Equal("5", pc.Saved());
        var shown = Overview.Read(box.Paths).Local!.Summary!.Progress;
        Assert.False(pc.Do(x => x.Edit(shown, shown with { Money = 77 })).Unsent);
        Assert.Equal(77, Overview.Read(box.Paths).Local!.Summary!.Money);

        // Профили.
        var second = pc.Create("Маша");
        Assert.Equal((second, "русский", false), (pc.Config.ProfileId, pc.Saved("user_settings.cfg"), pc.Has("save.cfg")));
        box.Run("play");
        Assert.Equal("1", pc.Saved());
        pc.Do(x => x.CreateProfile("маша", new ProfileSource.Saves()), expected: false);
        Assert.Contains("уже есть", pc.Error);
        pc.Do(x => x.RenameProfile(first, "Андрей"));
        // Имена хранит сам репозиторий, а не только служебный файл.
        File.Delete(box.Paths.ProfilesFile);
        Assert.Equal(["Андрей", "Маша"], pc.List().Select(x => x.Name));
        Assert.Equal("Маша", Overview.Read(box.Paths).Profile);
        pc.Select(first);
        Assert.Equal("5", pc.Saved());
        Assert.NotNull(pc.Do(x => x.DeleteProfile(second)).DeletedCopies);
        Assert.Equal(["Андрей"], pc.List().Select(x => x.Name));
        pc.Do(x => x.Sync());
        Assert.Empty(Heads(box.Server));
    }

    [Fact]
    public void Profile_can_start_before_the_first_game()
    {
        using var box = new Sandbox();
        var pc = Alone(box, saves: false);
        Assert.True(Overview.Read(box.Paths) is { State: OverviewState.Ready, Local.Fresh: true });
        box.Run("play");
        Assert.Equal(("1", false), (pc.Saved(), pc.Has("snowdepot-new-game")));
        box.AssertNoSession();
    }

    [Fact]
    public void Interrupted_game_is_recovered_without_a_server()
    {
        using var box = new Sandbox();
        var pc = Alone(box);
        File.WriteAllText(box.HoldFile, "");
        using (var launcher = box.StartInBackground("play"))
        {
            Sandbox.WaitFor(() => box.ReadManifest().Contains("GameRunning"), "игра");
            Sandbox.WaitFor(() => File.Exists(Path.Combine(box.Shared, "added.cfg")), "сыгранное");
            launcher.Kill();
            launcher.WaitForExit();
        }
        File.Delete(box.HoldFile);
        Sandbox.WaitFor(() => !SessionFiles.IsRunning(Path.GetFileNameWithoutExtension(box.GameExe)), "конец игры");
        box.Run("recover");
        box.AssertClean();
        Assert.Equal("6", pc.Saved());
    }

    [Fact]
    public void Missing_server_is_still_an_error_when_it_was_not_turned_off()
    {
        using var box = new Sandbox();
        Sandbox.Git(box.Repo, "remote", "remove", "origin");
        Assert.Contains("нет remote", box.Run("check", 1));
        box.Run("play", 1);
        box.AssertClean();
    }

    [Fact]
    public void Repository_can_be_copied_to_another_folder()
    {
        using var box = new Sandbox();
        var pc = Alone(box);
        box.Run("play");
        var target = pc.Config.ForRepository(Path.Combine(box.Root, "Перенесённый"));
        new RepositorySetup(box.Paths, new SilentUi()).CopyFrom(box.Repo, target);
        Assert.Equal("6", File.ReadAllText(Path.Combine(target.Repository, "remote", "save.cfg")));
        Assert.True(Overview.ReadServer(target).OnlyHere);
    }
}

public sealed class ConnectTests : LocalBase
{
    [Fact]
    public void Everything_goes_to_an_empty_server()
    {
        using var box = new Sandbox();
        var pc = Alone(box);
        var first = pc.Config.ProfileId;
        box.Run("play");
        // Без сервера снимки могла подписать сама программа. На сервер идёт подпись игрока.
        Sandbox.Git(box.Repo, "config", "user.name", "SnowDepot");
        var second = pc.Create("Маша", new ProfileSource.Saves());
        box.Run("play");
        var (head, count) = (box.Head, box.SnapshotCount);

        var result = pc.Do(x => x.Connect(box.Server)).Connected!;
        Assert.Equal(["Маша", "Основной"], result.Sent.Order());
        Assert.Empty(result.Found);
        Assert.Empty(result.Renamed);
        Assert.Equal(new[] { "main", "profile/" + first, "profile/" + second, "snowdepot/profiles" }.Order(StringComparer.Ordinal), Heads(box.Server));
        Assert.Equal("README.md", Sandbox.Git(box.Server, "ls-tree", "-r", "--name-only", "main"));
        Assert.Equal((head, count, second, ServerState.Synchronized), (box.Head, box.SnapshotCount, pc.Config.ProfileId, pc.State));
        Assert.All(pc.List(), x => Assert.Equal(ProfileState.Synchronized, x.State));
        Assert.Equal("Integration Test", Sandbox.Git(box.Repo, "config", "user.name"));
        box.Run("play");
        Assert.Equal("8", pc.OnServer(second));

        // Другой компьютер получает всё как обычно.
        var other = Join(box, "Second");
        Assert.Equal(["Маша", "Основной"], other.List().Select(x => x.Name).Order());
        other.Select(second);
        Assert.Equal("8", other.Saved());
        pc.Do(x => x.Connect(box.Server), expected: false);
        Assert.Contains("уже подключён", pc.Error);
    }

    [Fact]
    public void Profiles_join_those_already_on_the_server()
    {
        using var box = new Sandbox();
        var pc = Alone(box);
        var mine = pc.Config.ProfileId;
        // Второй компьютер завёл свой репозиторий раньше.
        var paths = new AppPaths(Path.Combine(box.Root, "Second"), Path.Combine(box.Root, "SecondPublic"));
        Directory.CreateDirectory(paths.DefaultSharedSaves);
        File.WriteAllText(Path.Combine(paths.DefaultSharedSaves, "save.cfg"), "40");
        File.WriteAllText(Path.Combine(paths.DefaultSharedSaves, "CompleteSave.cfg"), SummaryTests.SaveText());
        box.Settings.Git.ComputerName = "Дом";
        box.Settings.Save(paths.SettingsFile);
        box.SaveSettings();
        new RepositorySetup(paths, new SilentUi()).Create(box.Server, LauncherConfig.Resolve(box.Settings, paths));
        var other = new Computer(box, paths);
        var theirs = other.Config.ProfileId;
        var before = Sandbox.Git(box.Server, "rev-parse", "main", "profile/" + theirs);

        var result = pc.Do(x => x.Connect(box.Server)).Connected!;
        Assert.Equal([("Основной", "Основной (Дом)")], result.Renamed);
        Assert.Equal(["Основной (Дом)"], result.Sent);
        Assert.Equal(["Основной"], result.Found);
        Assert.Equal(before, Sandbox.Git(box.Server, "rev-parse", "main", "profile/" + theirs));
        Assert.Equal((mine, "5", ServerState.Synchronized), (pc.Config.ProfileId, pc.Saved(), pc.State));
        Assert.Equal(ProfileState.ServerOnly, pc.Find(theirs).State);
        Assert.Equal("Основной (Дом)", other.Find(mine).Name);
        pc.Select(theirs);
        Assert.Equal("40", pc.Saved());
    }

    [Fact]
    public void Profiles_join_an_old_repository_with_saves_in_main()
    {
        using var box = new Sandbox();
        var pc = Alone(box);
        var mine = pc.Config.ProfileId;
        Directory.Delete(box.Server, true);
        Directory.Move(Path.Combine(box.Root, "unused.git"), box.Server);
        var result = pc.Do(x => x.Connect(box.Server)).Connected!;
        Assert.Equal(["Основной"], result.Found);
        Assert.Equal("0", box.ServerSave);
        Assert.Equal("5", pc.OnServer(mine));
        Assert.False(Overview.Read(box.Paths).InMain);
        pc.Do(x => x.RenameProfile("main", "Старый"));
        Assert.Equal(("Старый", "Основной ("), (pc.Find("main").Name, pc.Find(mine).Name[..10]));
        pc.Select("main");
        Assert.Equal("0", pc.Saved());
    }

    [Fact]
    public void Failed_connection_changes_nothing()
    {
        using var box = new Sandbox();
        var pc = Alone(box);
        var refs = Sandbox.Git(box.Repo, "for-each-ref");
        pc.Do(x => x.Connect(Path.Combine(box.Root, "нет.git")), expected: false);
        Assert.Contains("Сервер не принял запрос", pc.Error);
        Unchanged();

        // Репозиторий с одним README, как его предлагает создать GitHub.
        var clone = Path.Combine(box.Root, "readme");
        Sandbox.Git(box.Root, "clone", "--quiet", box.Server, clone);
        File.WriteAllText(Path.Combine(clone, "README.md"), "x");
        Sandbox.Git(clone, "add", "-A");
        Sandbox.Git(clone, "-c", "user.name=T", "-c", "user.email=t@example.invalid", "commit", "-qm", "x");
        Sandbox.Git(clone, "push", "--quiet", "origin", "HEAD:main");
        pc.Do(x => x.Connect(box.Server), expected: false);
        Assert.Contains("не пустой", pc.Error);
        Unchanged();
        Assert.Equal(["main"], Heads(box.Server));

        // Сервер отвечает, но отправку отклоняет.
        Directory.Delete(Path.Combine(box.Server, "refs", "heads"), true);
        Directory.CreateDirectory(Path.Combine(box.Server, "refs", "heads"));
        File.WriteAllText(Path.Combine(box.Server, "hooks", "pre-receive"), "#!/bin/sh\nexit 1\n");
        pc.Do(x => x.Connect(box.Server), expected: false);
        Unchanged();
        Assert.Empty(Heads(box.Server));

        File.Delete(Path.Combine(box.Server, "hooks", "pre-receive"));
        pc.Do(x => x.Connect(box.Server));
        Assert.Equal(ServerState.Synchronized, pc.State);

        void Unchanged()
        {
            Assert.True(IsLocal(pc));
            Assert.Equal("", Sandbox.Git(box.Repo, "remote"));
            Assert.Equal(refs, Sandbox.Git(box.Repo, "for-each-ref"));
            Assert.Equal("Основной", Overview.Read(box.Paths).Profile);
            box.Run("check");
        }
    }

    [Fact]
    public void Disconnected_computer_returns_with_its_own_saves()
    {
        using var box = new Sandbox();
        var pc = Alone(box);
        var id = pc.Config.ProfileId;
        pc.Do(x => x.Connect(box.Server));
        var other = Join(box, "Second");
        var masha = other.Create("Маша");
        pc.List();
        Assert.Equal(["Маша"], ProfileList.OnlyOnServer(pc.Config, box.Paths));

        // Связь для отключения не нужна.
        box.Disconnect();
        pc.Do(x => x.Disconnect());
        box.Connect();
        Assert.Equal((true, box.Server), Overview.ReadServer(pc.Config));
        Assert.Equal(["Основной"], pc.List().Select(x => x.Name));
        Assert.False(Directory.Exists(box.Paths.ServerCatalog));
        box.Run("play");
        var here = pc.Create("Новый");
        pc.Select(id);
        Assert.Equal(("6", "5"), (pc.Saved(), other.OnServer(id)));

        // Пока сервера не было, на другом компьютере тоже играли.
        other.Select(id);
        other.Commit("90");
        other.Do(x => x.Sync());
        var result = pc.Do(x => x.Connect(box.Server)).Connected!;
        Assert.Equal(["Новый"], result.Sent);
        Assert.Equal(["Маша"], result.Found);
        Assert.Equal(("6", ServerState.Diverged), (pc.Saved(), pc.State));
        // Молча сейвы не заменяются: невыбранный вариант остаётся.
        box.Run("play", 0, "1");
        Assert.Equal("91", pc.OnServer(id));
        var variant = Assert.Single(new SaveHistory(box.Paths, pc.Config).Read(), x => x.Kind == HistoryKind.Variant);
        Assert.Equal(3, pc.List().Length);

        // Отложенный вариант переживает и отключение, и переезд на другой сервер.
        pc.Do(x => x.Disconnect());
        var next = Path.Combine(box.Root, "next.git");
        Sandbox.Git(box.Root, "init", "--quiet", "--bare", "-b", "main", next);
        pc.Do(x => x.Connect(next));
        Assert.Equal(new[] { "main", "profile/" + id, "profile/" + here, variant.Id, "snowdepot/profiles" }.Order(StringComparer.Ordinal), Heads(next));
        Assert.Equal(ServerState.Synchronized, pc.State);
        pc.Do(x => x.Disconnect());
        new SaveHistory(box.Paths, pc.Config).Delete(variant);
        Assert.DoesNotContain(new SaveHistory(box.Paths, pc.Config).Read(), x => x.Kind == HistoryKind.Variant);
        Assert.Contains(variant.Id, Heads(next));
        Assert.DoesNotContain(masha, Sandbox.Git(box.Repo, "for-each-ref"));
    }

    [Fact]
    public void Same_server_after_a_pause_just_gets_new_saves()
    {
        using var box = new Sandbox();
        var pc = Alone(box);
        var id = pc.Config.ProfileId;
        pc.Do(x => x.Connect(box.Server));
        pc.Do(x => x.Disconnect());
        box.Run("play");
        var result = pc.Do(x => x.Connect(box.Server)).Connected!;
        Assert.Empty(result.Sent);
        Assert.Equal(ServerState.Unsent, pc.State);
        pc.Do(x => x.Sync());
        Assert.Equal(("6", ServerState.Synchronized), (pc.OnServer(id), pc.State));
    }

    [Fact]
    public void Profile_in_main_has_to_move_first()
    {
        using var box = new Sandbox();
        var pc = First(box);
        pc.Do(x => x.Disconnect(), expected: false);
        Assert.Contains("ветке main", pc.Error);
        Assert.False(IsLocal(pc));
        box.Run("play");
        pc.Do(x => x.Separate());
        pc.Do(x => x.Disconnect());
        box.Run("play");
        Assert.Equal(("2", ServerState.Local), (pc.Saved(), pc.State));
    }

    [Fact]
    public void Taken_names_get_a_mark()
    {
        var names = new ProfileNames { Names = { ["a"] = "Маша", ["b"] = "Маша (Дом)", ["c"] = new string('я', 30) } };
        names.Begin("a");
        Assert.Equal("Андрей", names.FreeName("Андрей", "Дом"));
        Assert.Equal("Маша 2", names.FreeName("маша", "Дом").Replace("маша", "Маша"));
        Assert.Equal("Маша (Ноутбук)", names.FreeName("Маша", "Ноутбук"));
        Assert.Equal("Маша (DESKTOP-ABC1234)", names.FreeName("Маша", "DESKTOP-ABC1234"));
        Assert.Equal(new string('я', 12) + " (DESKTOP-ABC1234)", names.FreeName(new string('я', 30), "DESKTOP-ABC1234"));
        Assert.Equal(new string('я', 24) + " (Дом)", names.FreeName(new string('я', 30), "Дом"));
        Assert.Equal("Маша 2", names.FreeName("Маша", new string('к', 40)));
    }
}

public sealed class PortableGitTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "SnowDepot-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => Directory.Delete(root, true);

    sealed class Server(byte[]? data) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(data is null
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) });
    }

    static byte[] Archive(string file)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(archive.CreateEntry(file).Open())) writer.Write("git");
        return stream.ToArray();
    }

    PortableGit Create(byte[]? sent, byte[] expected, out AppPaths paths)
    {
        paths = new AppPaths(root, root);
        return new(paths, new UpdateTransfer(new HttpClient(new Server(sent)), TimeSpan.FromSeconds(5), TimeSpan.Zero),
            new("https://example.invalid/git.zip", expected.Length, Convert.ToHexString(SHA256.HashData(expected))));
    }

    [Fact]
    public async Task Git_is_placed_only_after_verification()
    {
        var good = Archive("cmd/git.exe");
        var bad = good.ToArray();
        bad[^1] ^= 1;
        foreach (var (sent, expected, message) in new[] { (null, good, "Не удалось скачать"), (bad, good, "не прошёл проверку"), (good[..^5], good, "не прошёл проверку"), (Archive("readme.txt"), Archive("readme.txt"), "нет Git") })
        {
            var git = Create(sent, expected, out var target);
            Assert.Contains(message, (await Assert.ThrowsAsync<LauncherException>(() => git.Install())).Message);
            Assert.False(Directory.Exists(target.PortableGit));
            Assert.Empty(Directory.GetFileSystemEntries(target.DataRoot));
        }
        for (var i = 0; i < 2; i++)
        {
            await Create(good, good, out var paths).Install();
            Assert.True(File.Exists(Path.Combine(paths.PortableGit, "cmd", "git.exe")));
            Assert.Equal([paths.PortableGit], Directory.GetFileSystemEntries(paths.DataRoot));
        }
    }
}
