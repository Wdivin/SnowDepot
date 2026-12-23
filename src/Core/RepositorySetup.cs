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

        var origin = new SaveRepository(target with { Repository = source }, log, ui);
        origin.Validate(checkServer: false);
        origin.ValidateSnapshot();
        if (origin.HasUnsentWork())
            throw new LauncherException("В исходном репозитории есть неотправленные сейвы. Сначала отправь их: " +
                "запусти игру прежним способом с интернетом и дождись завершения.");
        var size = FileTree.Size(source);
        if (FileTree.FreeBytes(target.Repository) < size + (64L << 20))
            throw new LauncherException($"Недостаточно места для копии репозитория. Нужно не менее {FileTree.FormatBytes(size + (64L << 20))}.");

        Place(target.Repository, folder => new FileTree(log).Mirror(source, folder));
        new SaveRepository(target, log, ui).Validate(checkServer: false);
        log.Ok("Личный репозиторий скопирован и проверен. Прежняя папка не изменена.");
    }

    /// <summary>Загружает репозиторий с сервера.</summary>
    public void Clone(string address, LauncherConfig target)
    {
        address = address.Trim();
        if (address.Length == 0 || address.StartsWith('-'))
            throw new LauncherException("Укажи адрес репозитория.");
        using var hold = SessionLock.Acquire(paths);
        RequireNoSession(target);
        RequireTarget(target);
        Place(target.Repository, folder =>
        {
            Directory.CreateDirectory(folder);
            // Преобразование строк отключается до первой записи файлов на диск.
            new GitClient(folder, target.Remote, SignInTime, log).RunNetworkDirect(
                "clone", "--progress", "--config", "core.autocrlf=false", "--origin", target.Remote,
                "--branch", target.Branch, "--", address, ".");
        });
        var repository = new SaveRepository(target, log, ui);
        repository.Validate(checkServer: false);
        repository.ValidateSnapshot();
        log.Ok("Личный репозиторий загружен.");
    }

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
