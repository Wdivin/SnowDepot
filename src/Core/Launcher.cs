using System.ComponentModel;
using System.Diagnostics;

namespace SnowDepot;

public enum LauncherResult { Success = 0, Failed = 1, RecoveryRequired = 2 }

/// <summary>Режимы работы: проверка, восстановление и игра. Порядок шагов перенесён из Snowrunner-Starter.</summary>
public sealed class Launcher(AppPaths paths, ILauncherUi ui)
{
    readonly LogWriter log = new(ui);
    SessionFiles? files;
    SessionManifest? session;
    bool originalRestored;
    Process? game;

    public string? LogFile => log.FilePath;

    /// <summary>Текст последней ошибки для показа игроку.</summary>
    public string? LastError { get; private set; }

    /// <summary>Операцию остановил сам игрок в диалоге.</summary>
    public bool Canceled { get; private set; }

    /// <summary>Проверяет готовность, ничего не меняя, кроме собственного лога.</summary>
    public LauncherResult Check() => Guarded("Проверка", exclusive: false, (config, error) =>
    {
        if (config is null) throw error!;
        ValidateFolders(config);
        ValidateGame(config);
        var repository = new SaveRepository(config, log, ui);
        repository.Validate(checkServer: true);
        repository.ValidateSnapshot();
        repository.ValidateIdentity();
        RequireGameStopped(config);

        var (location, _) = Locate(config);
        if (location.HasManifest)
        {
            var pending = SessionManifest.Read(location.ManifestPath);
            repository.ValidateFreeSpace(location.Parent, location.PlayedPath(pending));
            log.Warn($"Найдена незавершённая сессия пользователя '{pending.User}', стадия '{pending.Stage}'. Сначала нужно восстановление.");
            return LauncherResult.RecoveryRequired;
        }
        repository.ValidateFreeSpace(location.Parent);
        log.Ok("Проверка завершена: всё готово к игре.");
        return LauncherResult.Success;
    });

    /// <summary>Завершает прерванную сессию. Игру не запускает.</summary>
    public LauncherResult Recover() => Guarded("Восстановление", exclusive: true, (config, error) =>
    {
        if (config is null) RecoverWithoutSettings(error!);
        var recovered = RestoreFiles(config!);
        if (recovered is null)
        {
            log.Ok("Незавершённой сессии нет.");
            return LauncherResult.Success;
        }
        if (!recovered.Repair.HasPlayed)
        {
            FinishSession();
            return LauncherResult.Success;
        }
        ImportPlayed(OpenRepository(config! with { Repository = recovered.Repository }), recovered.Repair);
        return LauncherResult.Success;
    });

    /// <summary>Полный цикл: восстановление прошлой сессии, синхронизация, игра, сохранение.</summary>
    public LauncherResult Play() => Guarded("Игра", exclusive: true, (config, error) =>
    {
        if (config is null) RecoverWithoutSettings(error!);
        var recovered = RestoreFiles(config!);
        if (recovered is not null)
        {
            if (recovered.Repair.HasPlayed)
                ImportPlayed(OpenRepository(config! with { Repository = recovered.Repository }), recovered.Repair);
            else
                FinishSession();
        }
        ValidateFolders(config!);
        ValidateGame(config!);
        PlayNewSession(config!, OpenRepository(config!));
        return LauncherResult.Success;
    });

    /// <summary>После возврата: сейвы записаны, но ещё не отправлены.</summary>
    public bool Unsent { get; private set; }

    /// <summary>Делает выбранный вариант текущим. Игру не запускает.</summary>
    public LauncherResult Restore(HistoryItem item) => Guarded("Возврат к сейвам", exclusive: true, (config, error) =>
    {
        if (config is null) throw error!;
        if (Locate(config).Files.HasManifest)
            throw new LauncherException("Есть незавершённая игра. Сначала заверши её или восстанови на главной.");
        PathGuard.Check(config, paths).ThrowIfInvalid();
        var repository = OpenRepository(config);
        var copies = new SaveCopies(config.Backups, log);
        ui.Progress(LauncherStep.Copy);
        copies.Make(repository.Saves, CopyReason.Restore);

        var before = repository.CurrentTree;
        var offline = repository.Sync(beforeGame: false) == SyncResult.Offline;
        if (repository.CurrentTree != before)
            throw new LauncherException("На сервере были другие сейвы, теперь они загружены. Посмотри обновлённую историю и выбери ещё раз.");

        ui.Progress(LauncherStep.Restore);
        if (item.Kind == HistoryKind.Copy)
        {
            var folder = Path.Combine(paths.DataRoot, "restore-" + Guid.NewGuid().ToString("N")[..8]);
            var saves = Path.Combine(folder, "remote");
            try
            {
                copies.Extract(copies.Find(item.Id), saves);
                Unsent = !repository.RestoreFolder(saves, offline);
            }
            finally { FileTree.Delete(folder); }
        }
        else
        {
            Unsent = !repository.Restore(item.Kind == HistoryKind.Variant
                ? SaveRepository.VariantRef(config.Remote, item.Id)
                : item.Id, offline);
        }
        if (config.Copies) copies.Trim(config.CopyCount, config.CopyDays);
        return LauncherResult.Success;
    });

    LauncherResult Guarded(string mode, bool exclusive, Func<LauncherConfig?, LauncherException?, LauncherResult> action)
    {
        LauncherConfig? config = null;
        LauncherException? settingsError = null;
        try
        {
            config = LauncherConfig.Resolve(Settings.Load(paths.SettingsFile), paths);
        }
        catch (LauncherException ex) { settingsError = ex; }

        log.Open(config?.Logs ?? paths.DefaultLogs, config?.LogRetention ?? 20);
        FileStream? hold = null;
        try
        {
            log.Info($"SnowDepot {typeof(Launcher).Assembly.GetName().Version?.ToString(3)}. Режим: {mode}.");
            if (exclusive) hold = SessionLock.Acquire(paths);
            if (config is not null)
            {
                log.Info($"Игра: {config.GameExe}");
                log.Info($"Сейвы игры: {config.SharedSaves}");
                log.Info($"Личный репозиторий: {config.Repository} ({config.Remote}/{config.Branch})");
            }
            return action(config, settingsError);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Canceled = ex is LaunchCanceledException;
            log.Write(LogLevel.Error, ex.Message);
            WriteDiagnostics(ex);
            ProtectSaves();
            if (log.FilePath is not null) log.Warn($"Лог запуска: {log.FilePath}");
            return LauncherResult.Failed;
        }
        finally
        {
            game?.Dispose();
            hold?.Dispose();
        }
    }

    void ValidateFolders(LauncherConfig config)
    {
        var (location, _) = Locate(config);
        var report = PathGuard.Check(config, paths, checkSharedContent: !location.HasManifest);
        foreach (var warning in report.Warnings) log.Warn(warning);
        report.ThrowIfInvalid();
        var parent = Path.GetDirectoryName(config.SharedSaves)!;
        if (!Directory.Exists(parent)) throw new LauncherException($"Не найдена папка, в которой лежат сейвы игры: {parent}");
    }

    static void ValidateGame(LauncherConfig config)
    {
        if (config.GameExe.Length == 0) throw new LauncherException("Не указан файл игры.");
        if (!File.Exists(config.GameExe)) throw new LauncherException($"Файл игры не найден: {config.GameExe}");
        if (!Directory.Exists(config.GameWorkingDirectory))
            throw new LauncherException($"Рабочая папка игры не найдена: {config.GameWorkingDirectory}");
    }

    static void RequireGameStopped(LauncherConfig config)
    {
        if (SessionFiles.IsRunning(config.GameProcessName)) throw new LauncherException("SnowRunner уже запущен.");
    }

    SaveRepository OpenRepository(LauncherConfig config)
    {
        var repository = new SaveRepository(config, log, ui);
        repository.Validate(checkServer: false);
        repository.ValidateIdentity();
        repository.ApplyGitConfig();
        repository.RemoteAccepted = () =>
        {
            if (session is null) return;
            session.PlayedSuperseded = true;
            files!.Write(session);
        };
        return repository;
    }

    /// <summary>
    /// Папки незавершённой сессии берутся из личной записи: настройки могли измениться или потеряться.
    /// Сессию скрипта записи не имеет, для неё подходят папки из настроек.
    /// </summary>
    (SessionFiles Files, string? Repository) Locate(LauncherConfig? config)
    {
        var record = SessionFiles.FindRecord(paths, log);
        if (record is not null) return (new SessionFiles(record.SharedSaves, paths, log), record.Repository);
        var shared = config?.SharedSaves ?? paths.DefaultSharedSaves;
        PathGuard.RequireSafeShared(shared, paths);
        return (new SessionFiles(shared, paths, log), null);
    }

    sealed record Recovered(RepairResult Repair, string Repository);

    /// <summary>Возвращает общую папку на место. Выполняется раньше любых проверок Git и настроек.</summary>
    Recovered? RestoreFiles(LauncherConfig? config)
    {
        var (location, recordedRepository) = Locate(config);
        if (!location.HasManifest) return null;
        ui.Progress(LauncherStep.Recover);

        log.Warn("Обнаружена незавершённая сессия.");
        var pending = SessionManifest.Read(location.ManifestPath);
        if (!pending.User.Equals(SessionManifest.CurrentUser, StringComparison.OrdinalIgnoreCase))
            throw new LauncherException($"Сессия принадлежит '{pending.User}'. Восстановление должен выполнить этот пользователь.");
        if (SessionFiles.IsGameRunning(pending, config?.GameProcessName ?? "SnowRunner"))
            throw new LauncherException("Игра из незавершённой сессии ещё работает. Восстановление отменено.");

        files = location;
        session = pending;
        var alreadySynced = pending.CurrentStage >= SessionStage.RepositorySynced;
        var repair = location.Repair(pending);
        originalRestored = true;
        if (alreadySynced)
        {
            // Копия уже обработана и могла быть частично удалена, импортировать её нельзя.
            if (repair.HasPlayed)
            {
                log.Info("Сыгранная копия уже обработана, удаляю её остаток.");
                location.DeletePlayed(pending);
                repair = repair with { HasPlayed = false };
            }
        }
        else
        {
            location.Write(pending, SessionStage.OriginalRestored);
        }
        return new Recovered(repair, recordedRepository ?? config?.Repository ?? paths.DefaultRepository);
    }

    void RecoverWithoutSettings(LauncherException error)
    {
        var recovered = RestoreFiles(null);
        if (recovered is { Repair.HasPlayed: true })
            log.Warn("Общая папка восстановлена, но сыгранные сейвы ждут исправления настроек.");
        else if (recovered is not null)
            FinishSession();
        throw error;
    }

    void ImportPlayed(SaveRepository repository, RepairResult repair)
    {
        // Офлайн-сейвы сначала записываются: только тогда можно выбрать между ними и новыми сейвами с сервера.
        if (session!.PlayedSuperseded || !session.Offline)
        {
            if (repository.Sync(beforeGame: false) == SyncResult.Offline) session.Offline = true;
        }
        repository.ValidateSnapshot();
        repository.ValidateFreeSpace(files!.Parent, repair.PlayedPath);
        files.Write(session, SessionStage.RepositorySyncStarted);
        if (session.PlayedSuperseded)
        {
            log.Warn("На сервере есть более новые сейвы. Сыгранная копия прерванной сессии не импортируется.");
            // Больше нигде сыгранного не останется.
            new SaveCopies(repository.Copies, log).Make(repair.PlayedPath, CopyReason.Replaced);
        }
        else
            repository.Save(repair.PlayedPath, session.Offline, "[recovery]");
        files.Write(session, SessionStage.RepositorySynced);
        files.DeletePlayed(session);
        FinishSession();
    }

    void FinishSession()
    {
        files!.Complete(session!);
        session = null;
        log.Ok("Предыдущая сессия восстановлена.");
    }

    void PlayNewSession(LauncherConfig config, SaveRepository repository)
    {
        RequireGameStopped(config);
        if (config.Copies)
        {
            // До сверки: она может заменить сейвы этого компьютера вариантом с сервера.
            ui.Progress(LauncherStep.Copy);
            var copies = new SaveCopies(config.Backups, log);
            copies.Make(repository.Saves, CopyReason.Game);
            copies.Trim(config.CopyCount, config.CopyDays);
        }
        var offline = repository.Sync(beforeGame: true) == SyncResult.Offline;
        repository.ValidateSnapshot();

        files = new SessionFiles(config.SharedSaves, paths, log);
        repository.ValidateFreeSpace(files.Parent);
        if (files.HasManifest) throw new LauncherException("Другой пользователь уже начал игру. Дождись её завершения.");

        ui.Progress(LauncherStep.Prepare);
        originalRestored = false;
        session = new SessionManifest
        {
            SchemaVersion = PathGuard.IsDefaultShared(config.SharedSaves, paths)
                ? SessionManifest.ScriptSchema
                : SessionManifest.CustomFolderSchema,
            SessionId = Guid.NewGuid().ToString("N"),
            User = SessionManifest.CurrentUser,
            OriginalExisted = Directory.Exists(config.SharedSaves),
            GameProcessName = config.GameProcessName,
            Offline = offline,
            Started = DateTimeOffset.Now.ToString("o"),
        };
        files.SaveRecord(session, repository.Root);
        files.Write(session, SessionStage.Prepared);

        files.Write(session, SessionStage.OriginalMoveStarted);
        if (session.OriginalExisted) files.MoveSharedToOriginal(session);
        files.Write(session, SessionStage.OriginalMoved);

        files.Write(session, SessionStage.UserCopyStarted);
        files.LoadUserSaves(repository.Saves);
        files.Write(session, SessionStage.UserCopyCompleted);

        files.Write(session, SessionStage.GameStartRequested);
        ui.Progress(LauncherStep.Game);
        log.Info("Запускаю SnowRunner.");
        game = StartGame(config);
        session.GameProcessId = game.Id;
        files.Write(session, SessionStage.GameRunning);
        game.WaitForExit();
        log.Ok("Игра завершилась.");

        ui.Progress(LauncherStep.Save);
        files.Write(session, SessionStage.PlayedMoveStarted);
        files.MoveSharedToPlayed(session);
        files.Write(session, SessionStage.PlayedMoved);

        files.Write(session, SessionStage.OriginalRestoreStarted);
        files.RestoreOriginal(session);
        originalRestored = true;
        files.Write(session, SessionStage.OriginalRestored);

        files.Write(session, SessionStage.RepositorySyncStarted);
        repository.Save(files.PlayedPath(session), offline);
        files.Write(session, SessionStage.RepositorySynced);
        files.DeletePlayed(session);
        files.Complete(session);
        session = null;
        log.Ok("Готово: общая папка восстановлена, сохранения обработаны.");
    }

    static Process StartGame(LauncherConfig config)
    {
        try
        {
            // Через оболочку Windows: игра может требовать запроса прав.
            return Process.Start(new ProcessStartInfo(config.GameExe, config.GameArguments)
            {
                UseShellExecute = true,
                WorkingDirectory = config.GameWorkingDirectory,
            }) ?? throw new LauncherException("Windows не вернула процесс игры.");
        }
        catch (Win32Exception ex)
        {
            throw new LauncherException($"Не удалось запустить игру: {ex.Message}", ex);
        }
    }

    /// <summary>После ошибки возвращает общую папку, если игра уже не работает.</summary>
    void ProtectSaves()
    {
        if (session is null || originalRestored) return;
        if (IsGameAlive())
        {
            log.Warn("Игра продолжает работать. Общая папка оставлена ей, восстановление выполнится при следующем запуске.");
            return;
        }
        try
        {
            files!.Repair(session);
            originalRestored = true;
            files.Write(session, SessionStage.OriginalRestored);
            log.Warn("Общая папка восстановлена. Сыгранные сейвы оставлены для восстановления.");
        }
        catch (Exception ex)
        {
            log.Write(LogLevel.Critical, originalRestored
                ? $"Общая папка восстановлена, но манифест не обновлён: {ex.Message}"
                : $"Автовосстановление не удалось: {ex.Message}");
            log.Warn($"Не удаляй временные папки '{Path.GetFileName(files!.Shared)}.original.*', '{Path.GetFileName(files.Shared)}.played.*' и {files.ManifestPath}");
        }
    }

    bool IsGameAlive()
    {
        try { return game is { HasExited: false }; }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { return true; }
    }

    void WriteDiagnostics(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
            log.Detail($"ExceptionType: {current.GetType().FullName}; {current.Message}");
        log.Detail($"Stack: {ex.StackTrace}");
        if (session is null || files is null) return;
        log.Detail($"SessionId: {session.SessionId}; Stage: {session.Stage}");
        log.Detail($"Exists shared={Directory.Exists(files.Shared)}; original={Directory.Exists(files.OriginalPath(session))}; played={Directory.Exists(files.PlayedPath(session))}");
    }
}
