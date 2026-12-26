namespace SnowDepot;

/// <summary>Появление личного репозитория на новом месте: копия существующего или загрузка с сервера.</summary>
public sealed class RepositorySetup(AppPaths paths, ILauncherUi ui)
{
    readonly LogWriter log = new(ui);

    /// <summary>При первой загрузке Git может ждать входа в аккаунт в отдельном окне.</summary>
    static readonly TimeSpan SignInTime = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Копирует репозиторий и сверяет копию. Источник остаётся на месте: удалять его решает пользователь.
    /// </summary>
    public void CopyFrom(string source, LauncherConfig target)
    {
        using var hold = SessionLock.Acquire(paths);
        RequireNoSession(target);
        RequireTarget(target);

        var from = target.ForRepository(source);
        var origin = new SaveRepository(from, log, ui);
        origin.Validate(checkServer: false);
        origin.ValidateSnapshot();
        if (origin.HasUnsentWork() || !origin.IsLocal && origin.LocalProfiles().Any(x => new SaveRepository(from.ForProfile(x), log, ui).UnsentSnapshots().Count > 0))
            throw new LauncherException("В исходном репозитории есть неотправленные сейвы. Сначала отправь их: " +
                "запусти игру прежним способом с интернетом и дождись завершения.");
        var size = FileTree.Size(source);
        if (FileTree.FreeBytes(target.Repository) < size + (64L << 20))
            throw new LauncherException($"Недостаточно места для копии репозитория. Нужно не менее {FileTree.FormatBytes(size + (64L << 20))}.");

        Place(target.Repository, folder => new FileTree(log).Mirror(source, folder));
        new SaveRepository(target.ForRepository(target.Repository), log, ui).Validate(checkServer: false);
        log.Ok("Личный репозиторий скопирован и проверен. Прежняя папка не изменена.");
    }

    /// <summary>Загружает репозиторий с сервера. Из нескольких профилей — первый, остальные загрузятся, когда их выберут.</summary>
    /// <returns>Ветка для настроек: она нужна, если сейвы лежат не в своей ветке профиля.</returns>
    public string Clone(string address, LauncherConfig target)
    {
        address = CheckAddress(address);
        using var hold = SessionLock.Acquire(paths);
        RequireNoSession(target);
        RequireTarget(target);
        var main = target.MainBranch;
        Place(target.Repository, folder =>
        {
            Directory.CreateDirectory(folder);
            var git = new GitClient(folder, target.Remote, SignInTime, log);
            git.Run("init", "--quiet", "-b", main);
            // Преобразование строк отключается до первой записи файлов на диск.
            git.Run("config", "core.autocrlf", "false");
            git.Run("remote", "add", target.Remote, address);
            try
            {
                var (heads, usual) = ReadHeads(git, target.Remote);
                if (heads.Count == 0) throw new LauncherException("Репозиторий на сервере пустой. Чтобы отправить в него сейвы игры, выбери «Репозиторий новый и пустой».");
                string branch;
                if (heads.Contains(ProfileNames.Branch) && ReadNames(git, target.Remote) is { First: { } first } names)
                    branch = names.Names.OrderBy(x => x.Key != first).ThenBy(x => x.Value, StringComparer.CurrentCultureIgnoreCase)
                        .Select(x => LauncherConfig.ProfilePrefix + x.Key).FirstOrDefault(heads.Contains) ?? throw NoSaves();
                else
                {
                    // Основную ветку могли назвать и по-другому.
                    if (!heads.Contains(main) && usual is not null && heads.Contains(usual)) main = usual;
                    branch = heads.Contains(main) ? main : throw NoSaves();
                }
                var remote = $"refs/remotes/{target.Remote}/{branch}";
                git.RunNetworkDirect("fetch", "--progress", "--no-tags", target.Remote, $"+refs/heads/{branch}:{remote}");
                if (git.TryRun("rev-parse", "--verify", "--quiet", remote + ":remote") is null) throw NoSaves();
                git.Run("symbolic-ref", "HEAD", "refs/heads/" + branch);
                git.Run("reset", "--quiet", "--hard", remote);
            }
            catch (GitException ex) { throw Unreachable(ex); }
        });
        var repository = new SaveRepository((target with { MainBranch = main }).ForRepository(target.Repository), log, ui);
        repository.Validate(checkServer: false);
        repository.ValidateSnapshot();
        log.Ok("Личный репозиторий загружен.");
        return main;
    }

    /// <summary>Ветки сервера и та из них, которая там считается основной.</summary>
    internal static (HashSet<string> Heads, string? Usual) ReadHeads(GitClient git, string remote)
    {
        const string root = "refs/heads/";
        var heads = new HashSet<string>();
        string? usual = null;
        foreach (var line in git.RunNetworkDirect("ls-remote", "--symref", remote, "HEAD", root + "*").Split('\n'))
        {
            var parts = line.Trim().Split('\t');
            if (parts.Length != 2) continue;
            if (parts[0].StartsWith("ref: " + root, StringComparison.Ordinal)) usual = parts[0][("ref: " + root).Length..];
            else if (parts[1].StartsWith(root, StringComparison.Ordinal)) heads.Add(parts[1][root.Length..]);
        }
        return (heads, usual);
    }

    static ProfileNames ReadNames(GitClient git, string remote)
    {
        git.RunNetworkDirect("fetch", "--no-tags", "--refmap=", remote, "refs/heads/" + ProfileNames.Branch);
        return ProfileNames.Parse(git.Run("cat-file", "blob", "FETCH_HEAD:" + ProfileNames.FileName));
    }

    static LauncherException NoSaves() => new("В этом репозитории нет сейвов SnowRunner. Проверь адрес.");

    /// <summary>
    /// Первый репозиторий игрока: сейвы берутся из общей папки игры и отправляются на пустой сервер.
    /// </summary>
    public void Create(string address, LauncherConfig target)
    {
        address = CheckAddress(address);
        using var hold = SessionLock.Acquire(paths);
        RequireNoSession(target);
        RequireTarget(target);
        if (SessionFiles.IsRunning(target.GameProcessName)) throw new LauncherException("Сначала закрой SnowRunner.");
        if (!HasGameSaves(target))
            throw new LauncherException($"В папке игры пока нет сохранений: {target.SharedSaves}");

        Place(target.Repository, folder =>
        {
            Directory.CreateDirectory(folder);
            var git = new GitClient(folder, target.Remote, SignInTime, log);
            var id = ProfileStore.NewId();
            var created = target.ForProfile(id) with { Repository = folder };
            git.Run("init", "--quiet", "-b", created.Branch);
            git.Run("remote", "add", target.Remote, address);
            string heads;
            try { heads = git.RunNetworkDirect("ls-remote", "--heads", target.Remote); }
            catch (GitException ex) { throw Unreachable(ex); }
            if (heads.Length > 0)
                throw new LauncherException("Репозиторий на сервере не пустой. Если в нём твои сейвы, выбери загрузку с сервера, иначе создай новый пустой репозиторий.");

            var repository = new SaveRepository(created, log, ui);
            repository.ApplyGitConfig();
            repository.ValidateIdentity();
            new FileTree(log).Mirror(target.SharedSaves, repository.Saves);
            repository.CommitAll();
            try { new ProfileStore(paths, created, log).Found(id, git.Run("rev-parse", "HEAD"), repository.ReadmeCommit()); }
            catch (GitException ex) { throw Unreachable(ex); }
        });
        new SaveRepository(target.ForRepository(target.Repository), log, ui).Validate(checkServer: false);
        log.Ok("Личный репозиторий создан, сейвы отправлены.");
    }

    /// <summary>
    /// Репозиторий без сервера: сейвы игры становятся первым профилем. Если их ещё нет, он начнётся с новой игры.
    /// </summary>
    public void CreateLocal(LauncherConfig target)
    {
        using var hold = SessionLock.Acquire(paths);
        RequireNoSession(target);
        RequireTarget(target);
        if (SessionFiles.IsRunning(target.GameProcessName)) throw new LauncherException("Сначала закрой SnowRunner.");
        // Если с папкой копий что-то не так, лучше узнать об этом сразу.
        Directory.CreateDirectory(target.Backups);

        Place(target.Repository, folder =>
        {
            Directory.CreateDirectory(folder);
            var git = new GitClient(folder, target.Remote, target.NetworkTimeout, log);
            var id = ProfileStore.NewId();
            var created = target.ForProfile(id) with { Repository = folder };
            git.Run("init", "--quiet", "-b", created.Branch);
            git.Run("config", SaveRepository.LocalKey, "true");
            var repository = new SaveRepository(created, log, ui);
            repository.ApplyGitConfig();
            if (HasGameSaves(target)) new FileTree(log).Mirror(target.SharedSaves, repository.Saves);
            else
            {
                Directory.CreateDirectory(repository.Saves);
                File.WriteAllText(Path.Combine(repository.Saves, SaveRepository.NewGameFile), "");
            }
            repository.CommitAll();
            var names = new ProfileNames();
            names.Separate(id);
            new ProfileStore(paths, created, log).WriteLocal(names);
        });
        new SaveRepository(target.ForRepository(target.Repository), log, ui).Validate(checkServer: false);
        log.Ok("Личный репозиторий создан.");
    }

    /// <summary>Есть ли сейвы в папке игры.</summary>
    public static bool HasGameSaves(LauncherConfig target) => Directory.Exists(target.SharedSaves) && FileTree.HasSaves(target.SharedSaves);

    internal static string CheckAddress(string address)
    {
        address = address.Trim();
        if (address.Length == 0 || address.StartsWith('-')) throw new LauncherException("Укажи адрес репозитория.");
        return address;
    }

    internal static LauncherException Unreachable(GitException ex) =>
        new("Сервер не принял запрос. Проверь адрес репозитория, интернет и вход в аккаунт. Подробности в журнале.", ex);

    void RequireNoSession(LauncherConfig target)
    {
        var record = SessionFiles.FindRecord(paths, log);
        if (record is not null || new SessionFiles(target.SharedSaves, paths, log).HasManifest ||
            new SessionFiles(paths.DefaultSharedSaves, paths, log).HasManifest)
            throw new LauncherException("Есть незавершённая игровая сессия. Сначала заверши игру или выполни восстановление.");
    }

    void RequireTarget(LauncherConfig target)
    {
        PathGuard.Check(target, paths).ThrowIfInvalid();
        if (Directory.Exists(target.Repository) && Directory.EnumerateFileSystemEntries(target.Repository).Any())
            throw new LauncherException($"Папка для личного репозитория не пустая: {target.Repository}");
    }

    /// <summary>Готовит папку рядом и ставит на место только целиком.</summary>
    void Place(string target, Action<string> fill)
    {
        var temporary = $"{target}.new-{Guid.NewGuid().ToString("N")[..8]}";
        try
        {
            fill(temporary);
            if (Directory.Exists(target)) Directory.Delete(target);
            new FileTree(log).Move(temporary, target);
        }
        finally
        {
            FileTree.Delete(temporary);
        }
    }
}
