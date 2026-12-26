using System.Security.Cryptography;

namespace SnowDepot;

public enum ProfileState
{
    /// <summary>Сервер ещё не ответил.</summary>
    Unknown,
    Synchronized,
    /// <summary>Здесь есть неотправленные сейвы.</summary>
    Unsent,
    NewerOnServer,
    /// <summary>Разные сейвы здесь и на сервере.</summary>
    Diverged,
    /// <summary>На этом компьютере профиля ещё нет.</summary>
    ServerOnly,
    /// <summary>На сервере профиля уже нет.</summary>
    Removed,
}

/// <param name="Id">Постоянный номер, не зависит от имени.</param>
/// <param name="Name">Имя для показа.</param>
/// <param name="Selected">Этот профиль загрузится в игру.</param>
/// <param name="State">Что с его сейвами на сервере.</param>
/// <param name="Snapshot">Последние сейвы: с сервера, если они новее.</param>
public sealed record ProfileInfo(string Id, string Name, bool Selected, ProfileState State, SnapshotInfo? Snapshot);

/// <param name="Id">Номер профиля.</param>
/// <param name="Name">Имя для показа.</param>
/// <param name="Selected">Этот профиль загрузится в игру.</param>
/// <param name="Limits">Общие правила сжатия. null — ещё не заданы.</param>
public sealed record ProfileLimits(string Id, string Name, bool Selected, SnapshotLimits? Limits);

/// <summary>Список профилей для показа. Ничего не меняет.</summary>
public static class ProfileList
{
    /// <summary>Профили этого компьютера, без сети.</summary>
    public static IReadOnlyList<ProfileInfo> Read(LauncherConfig config, AppPaths paths)
    {
        var log = new LogWriter(new SilentUi());
        var repository = new SaveRepository(config, log, new SilentUi());
        var names = repository.Names(paths);
        return Sort(repository.LocalProfiles().Select(id =>
            new ProfileInfo(id, names.Of(id), id == config.ProfileId, ProfileState.Unknown, Describe(config, id, log))));
    }

    /// <summary>
    /// Профили здесь и на сервере. Сами сейвы не загружаются: только список снимков и файлы с картой, рангом и деньгами.
    /// </summary>
    public static IReadOnlyList<ProfileInfo> ReadServer(LauncherConfig config, AppPaths paths)
    {
        var log = new LogWriter(new SilentUi());
        var repository = new SaveRepository(config, log, new SilentUi());
        if (repository.IsLocal) return Read(config, paths);
        var heads = ServerHeads.Read(new GitClient(config.Repository, config.Remote, config.NetworkTimeout, log), config, all: true);
        var address = repository.ServerAddress();
        var names = ProfileNames.Refresh(paths, config, address, heads.Names, log);
        var local = repository.LocalProfiles();
        if (names.First is not null)
        {
            if (local.Contains(LauncherConfig.MainProfile)) throw new MainMovedException();
            // В main только описание.
            heads = heads with { Profiles = heads.Profiles.Where(x => x.Key != LauncherConfig.MainProfile).ToDictionary() };
        }
        var states = local.ToDictionary(x => x, x => new SaveRepository(config.ForProfile(x), log, new SilentUi()).CompareWith(heads).State switch
        {
            ServerState.Synchronized => ProfileState.Synchronized,
            ServerState.Unsent => ProfileState.Unsent,
            ServerState.NewerOnServer => ProfileState.NewerOnServer,
            ServerState.Diverged => ProfileState.Diverged,
            _ => ProfileState.Removed,
        });
        foreach (var id in heads.Profiles.Keys.Except(local)) states[id] = ProfileState.ServerOnly;

        var remote = states.Where(x => x.Value is ProfileState.ServerOnly or ProfileState.NewerOnServer or ProfileState.Diverged).Select(x => x.Key).ToArray();
        var catalog = new ServerCatalog(paths, config, address, log);
        var latest = remote.Length == 0 ? null : catalog.Latest(remote.ToDictionary(x => config.ForProfile(x).Branch, x => heads.Profiles[x]));
        return Sort(states.Select(x =>
        {
            var (id, state) = x;
            var here = local.Contains(id) ? Describe(config, id, log) : null;
            if (latest?.GetValueOrDefault(config.ForProfile(id).Branch) is { } record)
            {
                // Сжатие истории на другом компьютере меняет коммиты, но не сейвы.
                if (here is not null && record.Tree == repository.TreeOf(here.Commit)) state = ProfileState.Synchronized;
                else here = catalog.Describe(record);
            }
            return new ProfileInfo(id, names.Of(id), id == config.ProfileId, state, here);
        }));
    }

    /// <summary>Имена профилей, которые при последней проверке были только на сервере. Без сети.</summary>
    public static IReadOnlyList<string> OnlyOnServer(LauncherConfig config, AppPaths paths)
    {
        var repository = new SaveRepository(config, new LogWriter(new SilentUi()), new SilentUi());
        var local = repository.LocalProfiles();
        var names = repository.Names(paths);
        return [.. names.Names.Where(x => x.Key != LauncherConfig.MainProfile && !local.Contains(x.Key)).Select(x => x.Value)];
    }

    /// <summary>Правила сжатия всех профилей.</summary>
    /// <param name="config">Настройки.</param>
    /// <param name="paths">Папки программы.</param>
    /// <param name="refresh">Спросить сервер. Иначе показать известное с прошлой проверки.</param>
    public static IReadOnlyList<ProfileLimits> ReadLimits(LauncherConfig config, AppPaths paths, bool refresh)
    {
        var log = new LogWriter(new SilentUi());
        config = SaveRepository.Locate(config, log);
        var names = refresh ? new ProfileStore(paths, config, log).ReadNames() : new SaveRepository(config, log, new SilentUi()).Names(paths);
        bool Selected(string id) => id == config.ProfileId || config.ProfileId == LauncherConfig.MainProfile && id == names.First;
        return [.. names.Ids.Select(x => new ProfileLimits(x, names.Of(x), Selected(x), names.LimitsOf(x)))
            .OrderBy(x => x.Id != LauncherConfig.MainProfile).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    static SnapshotInfo Describe(LauncherConfig config, string id, LogWriter log) =>
        new SaveRepository(config, log, new SilentUi()).Describe("refs/heads/" + config.ForProfile(id).Branch);

    static ProfileInfo[] Sort(IEnumerable<ProfileInfo> items) =>
        [.. items.OrderBy(x => x.Id != LauncherConfig.MainProfile).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)];
}

/// <summary>
/// Создание, переименование и удаление профилей. Сервер меняется одной отправкой: ветка профиля и имена
/// появляются или исчезают вместе. Поэтому нужна связь.
/// </summary>
sealed partial class ProfileStore(AppPaths paths, LauncherConfig config, LogWriter log)
{
    const string NamesRef = "refs/heads/" + ProfileNames.Branch;
    readonly GitClient git = new(config.Repository, config.Remote, config.NetworkTimeout, log);

    readonly SaveRepository repository = new(config, log, new SilentUi());

    string Address => git.Run("remote", "get-url", config.Remote);

    /// <summary>Отправляет первый снимок профиля. Возвращает номер.</summary>
    public string Create(string name, string commit)
    {
        var id = NewId();
        var profile = config.ForProfile(id);
        var branch = "refs/heads/" + profile.Branch;
        Publish(names =>
        {
            Rename(names, id, name);
            names.SetLimits(id, names.LimitsOf(config.ProfileId));
        }, [$"--force-with-lease={branch}:"], [$"{commit}:{branch}"]);
        if (!repository.IsLocal) git.Run("update-ref", branch, commit);
        if (!repository.IsLocal) git.Run("update-ref", $"refs/remotes/{config.Remote}/{profile.Branch}", commit);
        log.Ok($"Профиль {id} создан.");
        return id;
    }

    /// <summary>Первый профиль нового репозитория. В main сразу попадает только описание.</summary>
    /// <param name="id">Номер профиля, его ветка уже есть здесь.</param>
    /// <param name="commit">Его первый снимок.</param>
    /// <param name="readme">Снимок с описанием.</param>
    public void Found(string id, string commit, string readme)
    {
        var (main, branch) = ("refs/heads/" + config.MainBranch, "refs/heads/" + config.ForProfile(id).Branch);
        Publish(names => names.Separate(id), [$"--force-with-lease={main}:", $"--force-with-lease={branch}:"], [$"{readme}:{main}", $"{commit}:{branch}"]);
    }

    /// <summary>
    /// Переносит на сервере первый профиль из main в свою ветку вместе с историей и отложенными вариантами.
    /// Всё меняется одной отправкой: если на сервере успело появиться новое, не меняется ничего.
    /// </summary>
    /// <returns>Номер, который получил профиль.</returns>
    public string Separate(SaveRepository first)
    {
        var (head, variants) = first.FetchFirst();
        var id = NewId();
        var (main, branch, backup) = ("refs/heads/" + config.MainBranch, "refs/heads/" + config.ForProfile(id).Branch, $"refs/heads/profile-backup/{id}/");
        Publish(names => names.Separate(id),
            [$"--force-with-lease={main}:{head}", $"--force-with-lease={branch}:", .. variants.Select(x => $"--force-with-lease=refs/heads/backup/{x.Key}:{x.Value}")],
            [$"{first.ReadmeCommit()}:{main}", $"{head}:{branch}", .. variants.SelectMany(x => new[] { $"{x.Value}:{backup}{x.Key}", $":refs/heads/backup/{x.Key}" })]);
        log.Ok($"Первый профиль перенесён в ветку {config.ForProfile(id).Branch}.");
        return id;
    }

    public static string NewId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));

    public void Rename(string id, string name) => Publish(names => Rename(names, id, name), [], []);

    static void Rename(ProfileNames names, string id, string name)
    {
        if (names.IsTaken(name, except: id)) throw new LauncherException($"Профиль «{name}» уже есть. Выбери другое имя.");
        // Профиль, удалённый на другом компьютере, возвращается со своими правилами сжатия.
        var limits = names.LimitsOf(id);
        names.Names[id] = name;
        names.SetLimits(id, limits);
    }

    /// <summary>Записывает общие для всех компьютеров правила сжатия.</summary>
    public void SetLimits(IReadOnlyDictionary<string, SnapshotLimits> limits) => Publish(names =>
    {
        foreach (var (id, value) in limits)
        {
            if (!names.Ids.Contains(id) && !(id == LauncherConfig.MainProfile && names.First is not null))
                throw new LauncherException($"Профиль «{names.Of(id)}» уже удалён на другом компьютере.");
            names.SetLimits(id, value);
        }
    }, [], []);

    /// <summary>Имена и правила сжатия с сервера. Без связи — ошибка.</summary>
    public ProfileNames ReadNames() => repository.IsLocal ? repository.Names(paths)
        : ProfileNames.Refresh(paths, config, Address, ReadServer().Names, log);

    /// <summary>Удаляет профиль на сервере вместе с его отложенными вариантами.</summary>
    /// <param name="id">Номер профиля.</param>
    /// <param name="expected">Снимок на сервере, для которого уже есть копия. null — ветки там нет.</param>
    /// <param name="variants">Ветки отложенных вариантов.</param>
    public void Delete(string id, string? expected, IReadOnlyList<string> variants)
    {
        var branch = "refs/heads/" + config.ForProfile(id).Branch;
        string[] refs = expected is null ? [] : [":" + branch];
        string[] leases = expected is null ? [] : [$"--force-with-lease={branch}:{expected}"];
        Publish(names => names.Remove(id), leases, [.. refs, .. variants.Select(x => ":" + x)]);
    }

    public ServerHeads ReadServer()
    {
        if (repository.IsLocal) return new(new Dictionary<string, string>(), null);
        try { return ServerHeads.Read(git, config, all: true); }
        catch (GitException ex) when (ex.RemoteUnavailable) { throw NoConnection(ex); }
    }

    static LauncherException NoConnection(GitException ex) =>
        new("Нет связи с сервером, а без неё это не сделать.", ex);

    void Publish(Action<ProfileNames> change, string[] leases, string[] refs)
    {
        if (repository.IsLocal) PublishHere(change, refs);
        else PublishToServer(change, leases, refs);
    }

    ProfileNames PublishToServer(Action<ProfileNames> change, string[] leases, string[] refs)
    {
        ServerHeads Heads()
        {
            try { return ServerHeads.Read(git, config, all: true); }
            catch (GitException ex) when (ex.RemoteUnavailable) { throw NoConnection(ex); }
        }

        for (var attempt = 1; ; attempt++)
        {
            var server = Heads();
            var names = ProfileNames.Refresh(paths, config, Address, server.Names, log);
            names.RequireKnownSchema();
            change(names);
            var commit = Commit(names);
            try
            {
                // Имена могли успеть измениться на другом компьютере: тогда сервер откажет и всё повторится с новыми.
                git.RunNetwork(["push", "--atomic", "--progress", $"--force-with-lease={NamesRef}:{server.Names}", .. leases,
                    config.Remote, $"{commit}:{NamesRef}", .. refs]);
            }
            catch (GitException ex) when (ex.RemoteUnavailable) { throw NoConnection(ex); }
            catch (GitException) when (attempt < 3 && Heads().Names != server.Names) { continue; }
            return names.Remember(paths, Address, commit);
        }
    }

    /// <summary>Запись без истории: прежние имена никому не нужны.</summary>
    string Commit(ProfileNames names)
    {
        var folder = Path.Combine(config.Repository, ".git", $"snowdepot-names-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, ProfileNames.FileName), names.ToJson());
            var temporary = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = Path.Combine(folder, "index"), ["GIT_WORK_TREE"] = folder };
            git.RunWith(temporary, "add", "-f", "--", ProfileNames.FileName);
            return git.Run("commit-tree", git.RunWith(temporary, "write-tree"), "-m", "SnowDepot: профили");
        }
        finally { FileTree.Delete(folder); }
    }
}
