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
        if (origin.HasUnsentWork() || origin.LocalProfiles().Any(x => new SaveRepository(from.ForProfile(x), log, ui).UnsentSnapshots().Count > 0))
            throw new LauncherException("В исходном репозитории есть неотправленные сейвы. Сначала отправь их: " +
                "запусти игру прежним способом с интернетом и дождись завершения.");
        var size = FileTree.Size(source);
        if (FileTree.FreeBytes(target.Repository) < size + (64L << 20))
            throw new LauncherException($"Недостаточно места для копии репозитория. Нужно не менее {FileTree.FormatBytes(size + (64L << 20))}.");

        Place(target.Repository, folder => new FileTree(log).Mirror(source, folder));
        new SaveRepository(target.ForRepository(target.Repository), log, ui).Validate(checkServer: false);
        log.Ok("Личный репозиторий скопирован и проверен. Прежняя папка не изменена.");
    }

    /// <summary>Загружает репозиторий с сервера.</summary>
    public void Clone(string address, LauncherConfig target)
    {
        address = CheckAddress(address);
        using var hold = SessionLock.Acquire(paths);
        RequireNoSession(target);
        RequireTarget(target);
        Place(target.Repository, folder =>
        {
            Directory.CreateDirectory(folder);
            // Преобразование строк отключается до первой записи файлов на диск.
            try
            {
                new GitClient(folder, target.Remote, SignInTime, log).RunNetworkDirect(
                    "clone", "--progress", "--config", "core.autocrlf=false", "--origin", target.Remote,
                    "--single-branch", "--no-tags", "--branch", target.Branch, "--", address, ".");
            }
            catch (GitException ex) { throw Unreachable(ex); }
            // Остальные профили загрузятся, когда их выберут. Но отправленное должно запоминаться для любой ветки.
            new GitClient(folder, target.Remote, target.NetworkTimeout, log).Run("config", $"remote.{target.Remote}.fetch", $"+refs/heads/*:refs/remotes/{target.Remote}/*");
        });
        var repository = new SaveRepository(target, log, ui);
        repository.Validate(checkServer: false);
        repository.ValidateSnapshot();
        log.Ok("Личный репозиторий загружен.");
    }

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
        if (!Directory.Exists(target.SharedSaves) || !FileTree.HasSaves(target.SharedSaves))
            throw new LauncherException($"В папке игры пока нет сохранений: {target.SharedSaves}");

        Place(target.Repository, folder =>
        {
            Directory.CreateDirectory(folder);
            var git = new GitClient(folder, target.Remote, SignInTime, log);
            git.Run("init", "--quiet", "-b", target.Branch);
            git.Run("remote", "add", target.Remote, address);
            string heads;
            try { heads = git.RunNetworkDirect("ls-remote", "--heads", target.Remote); }
            catch (GitException ex) { throw Unreachable(ex); }
            if (heads.Length > 0)
                throw new LauncherException("Репозиторий на сервере не пустой. Если в нём твои сейвы, выбери загрузку с сервера, иначе создай новый пустой репозиторий.");

            var repository = new SaveRepository(target with { Repository = folder }, log, ui);
            repository.ApplyGitConfig();
            repository.ValidateIdentity();
            new FileTree(log).Mirror(target.SharedSaves, repository.Saves);
            repository.CommitAll();
            try { git.RunNetworkDirect("push", "--progress", "--set-upstream", target.Remote, target.Branch); }
            catch (GitException ex) { throw Unreachable(ex); }
        });
        new SaveRepository(target, log, ui).Validate(checkServer: false);
        log.Ok("Личный репозиторий создан, сейвы отправлены.");
    }

    static string CheckAddress(string address)
    {
        address = address.Trim();
        if (address.Length == 0 || address.StartsWith('-')) throw new LauncherException("Укажи адрес репозитория.");
        return address;
    }

    static LauncherException Unreachable(GitException ex) =>
        new("Сервер не принял запрос. Проверь адрес репозитория, ветку, интернет и вход в аккаунт. Подробности в журнале.", ex);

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
