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
        // Сессия скрипта относится к первому профилю, а выбран мог быть другой.
        var selected = new SaveRepository(SaveRepository.Locate(config!, log), log, ui).Config;
        var played = OpenRepository(recovered.For(config!));
        var switched = played.Config.Branch != selected.Branch;
        ImportPlayed(played, recovered.Repair);
        if (switched && played.Root == selected.Repository) OpenRepository(selected);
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
                ImportPlayed(OpenRepository(recovered.For(config!)), recovered.Repair);
            else
                FinishSession();
        }
        ValidateFolders(config!);
        ValidateGame(config!);
        PlayNewSession(config!, OpenRepository(config!));
        return LauncherResult.Success;
    });

    /// <summary>Чем закончилась последняя сверка <see cref="Sync"/>.</summary>
    public SyncOutcome Outcome { get; private set; }

    /// <summary>Загружает более новые сейвы с сервера или отправляет туда неотправленные. Игру не запускает.</summary>
    /// <param name="expected">Снимок сервера, который видел игрок. Если там уже другой, ничего не меняется.</param>
    public LauncherResult Sync(string? expected = null) => Guarded("Сверка с сервером", exclusive: true, (config, error) =>
    {
        if (config is null) throw error!;
        var repository = OpenWithoutGame(config);
        // Копия нужна, только если сейвы сейчас заменятся. Старые здесь не удаляются: одну из них игрок мог выбрать для возврата.
        var state = repository.CompareWithServer(out _).State;
        if (config.Copies && state is ServerState.NewerOnServer or ServerState.Diverged)
        {
            ui.Progress(LauncherStep.Copy);
            new SaveCopies(repository.Copies, log).Make(repository.Saves, CopyReason.Sync);
        }
        var before = repository.CurrentTree;
        // Если разное есть и здесь, и на сервере, решает игрок.
        repository.UpdateOfflineMark();
        var result = repository.Sync(beforeGame: false, expected);
        Outcome = result == SyncResult.Offline ? SyncOutcome.Offline
            : repository.CurrentTree != before ? SyncOutcome.Loaded
            : result is SyncResult.LocalAhead or SyncResult.OfflineChosen ? SyncOutcome.Sent
            : SyncOutcome.Same;
        if (state == ServerState.Removed && result == SyncResult.LocalAhead) RestoreName(repository.Config);
        return LauncherResult.Success;
    });

    /// <summary>Профиль вернулся на сервер, а имя пропало вместе с ним. Неудача не важна: переименовать можно и позже.</summary>
    void RestoreName(LauncherConfig config)
    {
        try { new ProfileStore(paths, config, log).Rename(config.ProfileId, ProfileNames.Known(paths).Of(config.ProfileId)); }
        catch (LauncherException ex) { log.Warn(ex.Message); }
    }

    /// <summary>После возврата или правки: сейвы записаны, но ещё не отправлены.</summary>
    public bool Unsent { get; private set; }

    /// <summary>Делает выбранный вариант текущим. Игру не запускает.</summary>
    public LauncherResult Restore(HistoryItem item) => ChangeSaves("Возврат к сейвам", CopyReason.Restore, (config, repository, copies, root) =>
    {
        ui.Progress(LauncherStep.Restore);
        if (item.Kind != HistoryKind.Copy)
            return repository.Restore(item.Kind == HistoryKind.Variant ? SaveRepository.VariantRef(config.Remote, item.Id) : item.Id, root);
        return InTemporaryFolder(saves =>
        {
            copies.Extract(copies.Find(item.Id), saves);
            return repository.RestoreFolder(saves, root);
        });
    });

    /// <summary>Меняет деньги, ранг и опыт в текущих сейвах. Игру не запускает.</summary>
    /// <param name="shown">Значения, которые видел игрок. Если они уже другие, ничего не меняется.</param>
    /// <param name="wanted">Новые значения.</param>
    public LauncherResult Edit(SaveProgress shown, SaveProgress wanted) => ChangeSaves("Изменение денег и опыта", CopyReason.Edit, (_, repository, _, root) =>
    {
        if (root is not null && !repository.HasSameSaves(root))
            throw new LauncherException("На сервере есть более новые сейвы, поэтому правка остановлена. Ничего не изменено. Сначала выбери, с чего играть.");
        ui.Progress(LauncherStep.Edit);
        log.Info($"Было: {shown}. Станет: {wanted}.");
        return InTemporaryFolder(saves =>
        {
            new FileTree(log).Mirror(repository.Saves, saves);
            SaveEditor.Edit(saves, shown, wanted);
            return repository.RestoreFolder(saves, root, edited: true);
        });
    });

    /// <summary>Общие правила замены текущих сейвов вне игры: копия, история сервера и новый снимок поверх неё.</summary>
    /// <param name="mode">Название для журнала.</param>
    /// <param name="reason">Почему делается копия.</param>
    /// <param name="change">Получает основу нового снимка, null без связи. Возвращает true, если снимок уже на сервере.</param>
    LauncherResult ChangeSaves(string mode, CopyReason reason, Func<LauncherConfig, SaveRepository, SaveCopies, string?, bool> change) =>
        Guarded(mode, exclusive: true, (config, error) =>
        {
            if (config is null) throw error!;
            if (reason == CopyReason.Edit) RequireGameStopped(config);
            var repository = OpenWithoutGame(config);
            // Сейвы это не меняет, а папка копий может смениться вместе с веткой.
            var root = repository.FindBase();
            var copies = new SaveCopies(repository.Copies, log);
            ui.Progress(LauncherStep.Copy);
            // Возврат ведёт к уже игравшему сейву, а правка — к новому, поэтому без копии она не делается.
            if (!copies.Make(repository.Saves, reason) && reason == CopyReason.Edit)
                throw new LauncherException("Не удалось сделать копию сейвов, поэтому ничего не изменено. Причина в журнале.");

            Unsent = !change(config, repository, copies, root);
            if (config.Copies) copies.Trim(config.CopyCount, config.CopyDays);
            return LauncherResult.Success;
        });

    // ---- профили ----

    /// <summary>Номер профиля, созданного последним.</summary>
    public string? CreatedProfile { get; private set; }

    /// <summary>Папка с копиями сейвов удалённого профиля.</summary>
    public string? DeletedCopies { get; private set; }

    /// <summary>
    /// Профиль по номеру. Номер «main» после переноса означает новую ветку, но на сервере прежней версии профиль
    /// может лежать в main, а здесь его ещё нет.
    /// </summary>
    LauncherConfig FindProfile(LauncherConfig config, string id)
    {
        var target = config.ForProfile(id);
        return id == LauncherConfig.MainProfile && new SaveRepository(config, log, ui).Names(paths).First is null ? target : SaveRepository.Locate(target, log);
    }

    /// <summary>Делает профиль текущим. Если на этом компьютере его нет, загружает с сервера.</summary>
    public LauncherResult SelectProfile(string id) => Guarded("Смена профиля", exclusive: true, (config, error) =>
    {
        if (config is null) throw error!;
        OpenWithoutGame(config);
        Select(FindProfile(config, id));
        return LauncherResult.Success;
    });

    /// <summary>
    /// Переносит первый профиль из ветки main в свою. Сейвы не меняются, в main остаётся описание репозитория.
    /// Другие компьютеры переключатся сами, но прежние версии программы и скрипт с ним работать уже не смогут.
    /// </summary>
    public LauncherResult Separate() => Guarded("Перенос профиля из main", exclusive: true, (config, error) =>
    {
        if (config is null) throw error!;
        var repository = OpenWithoutGame(config);
        if (!repository.HasMain()) return LauncherResult.Success;
        ui.Progress(LauncherStep.Separate);
        var first = new SaveRepository(config.ForProfile(LauncherConfig.MainProfile), log, ui);
        try { repository.Adopt(new ProfileStore(paths, config, log).Separate(first)); }
        // Другой компьютер успел раньше.
        catch (MainMovedException) { repository.FollowFirst(); }
        return LauncherResult.Success;
    });

    /// <summary>Переключает этот компьютер, если первый профиль перенесли на другом. Сервер и сейвы не меняются.</summary>
    public LauncherResult FollowSeparation() => Guarded("Переключение на новую ветку", exclusive: true, (config, error) =>
    {
        if (config is null) throw error!;
        OpenWithoutGame(config);
        return LauncherResult.Success;
    });

    /// <summary>Вход в аккаунт и первая отправка идут дольше обычного.</summary>
    static readonly TimeSpan ConnectTime = TimeSpan.FromMinutes(5);

    /// <summary>Что отправлено и найдено при последнем подключении.</summary>
    public ConnectResult? Connected { get; private set; }

    /// <summary>Подключает сервер и отправляет туда все профили. До успешной отправки ничего не меняется.</summary>
    public LauncherResult Connect(string address) => Guarded("Подключение сервера", exclusive: true, (config, error) =>
    {
        if (config is null) throw error!;
        config = config with { NetworkTimeout = ConnectTime };
        var repository = OpenWithoutGame(config);
        if (!repository.IsLocal) throw new LauncherException("Сервер уже подключён.");
        repository.RequireRealIdentity();
        ui.Progress(LauncherStep.Connect);
        Connected = new ProfileStore(paths, repository.Config, log).Connect(address);
        return LauncherResult.Success;
    });

    /// <summary>Отключает сервер. Сейвы, история и профили этого компьютера остаются, на сервере ничего не меняется.</summary>
    public LauncherResult Disconnect() => Guarded("Отключение сервера", exclusive: true, (config, error) =>
    {
        if (config is null) throw error!;
        var repository = OpenWithoutGame(config);
        if (!repository.IsLocal) new ProfileStore(paths, repository.Config, log).Disconnect();
        return LauncherResult.Success;
    });

    void Select(LauncherConfig target)
    {
        var repository = new SaveRepository(target, log, ui);
        if (!repository.HasBranch)
        {
            ui.Progress(LauncherStep.Download);
            repository.Download();
        }
        ui.Progress(LauncherStep.Switch);
        OpenRepository(target);
        log.Ok("Профиль выбран.");
    }

    /// <summary>Создаёт профиль и делает его текущим.</summary>
    public LauncherResult CreateProfile(string name, ProfileSource source) => Guarded("Новый профиль", exclusive: true, (config, error) =>
    {
        if (config is null) throw error!;
        name = ProfileNames.Check(name);
        var repository = OpenWithoutGame(config);
        ui.Progress(LauncherStep.Create);
        var copies = new SaveCopies(repository.Copies, log);
        var commit = source switch
        {
            ProfileSource.NewGame x => FromFolder(saves => StartNewGame(repository.Saves, saves, x.KeepSettings)),
            ProfileSource.Folder x => FromFolder(saves => ProfileImport.Read(x.Path, saves, log)),
            ProfileSource.Saves { Item.Kind: HistoryKind.Copy } x => FromFolder(saves => copies.Extract(copies.Find(x.Item.Id), saves)),
            ProfileSource.Saves { Item.Kind: HistoryKind.Variant } x => repository.StartFrom(SaveRepository.VariantRef(config.Remote, x.Item.Id)),
            ProfileSource.Saves x => repository.StartFrom(x.Item?.Id ?? "HEAD"),
            _ => throw new InvalidOperationException(),
        };
        ui.Progress(LauncherStep.Upload);
        CreatedProfile = new ProfileStore(paths, config, log).Create(name, commit);
        Select(config.ForProfile(CreatedProfile));
        return LauncherResult.Success;

        string FromFolder(Action<string> fill) => InTemporaryFolder(saves =>
        {
            Directory.CreateDirectory(saves);
            fill(saves);
            return repository.StartFromFolder(saves);
        });
    });

    /// <summary>Язык, графика, мышь и руль. Прогресс и достижения лежат в других файлах.</summary>
    static readonly string[] GameSettingsFiles = ["user_settings.cfg", "video.cfg"];

    static void StartNewGame(string current, string saves, bool keepSettings)
    {
        foreach (var name in GameSettingsFiles.Where(x => keepSettings && File.Exists(Path.Combine(current, x))))
            File.Copy(Path.Combine(current, name), Path.Combine(saves, name));
        File.WriteAllText(Path.Combine(saves, SaveRepository.NewGameFile), "");
    }

    public LauncherResult RenameProfile(string id, string name) => Guarded("Переименование профиля", exclusive: true, (config, error) =>
    {
        if (config is null) throw error!;
        name = ProfileNames.Check(name);
        OpenWithoutGame(config);
        new ProfileStore(paths, config, log).Rename(FindProfile(config, id).ProfileId, name);
        log.Ok("Профиль переименован.");
        return LauncherResult.Success;
    });

    /// <summary>Меняет правила сжатия истории. Они действуют на всех компьютерах, сама история сейчас не меняется.</summary>
    public LauncherResult SetLimits(IReadOnlyDictionary<string, SnapshotLimits> limits) => Guarded("Настройки снимков", exclusive: true, (config, error) =>
    {
        if (config is null) throw error!;
        foreach (var value in limits.Values) value.Check();
        new ProfileStore(paths, OpenWithoutGame(config).Config, log).SetLimits(limits);
        log.Ok("Настройки снимков записаны.");
        return LauncherResult.Success;
    });

    /// <summary>Удаляет профиль здесь и на сервере. Его последние сейвы и прежние копии остаются в папке копий.</summary>
    public LauncherResult DeleteProfile(string id) => Guarded("Удаление профиля", exclusive: true, (config, error) =>
    {
        if (config is null) throw error!;
        var selected = OpenWithoutGame(config).Config;
        var target = FindProfile(config, id);
        id = target.ProfileId;
        if (id == LauncherConfig.MainProfile) throw new LauncherException("Профиль из ветки main удалить нельзя. Сначала перенеси его в отдельную ветку: кнопка в настройках, на вкладке «Сервер».");
        if (id == selected.ProfileId) throw new LauncherException("Этот профиль сейчас выбран. Сначала выбери другой.");
        var repository = new SaveRepository(target, log, ui);
        var store = new ProfileStore(paths, config, log);
        var server = store.ReadServer().Profiles.GetValueOrDefault(id);
        if (server is not null)
        {
            ui.Progress(LauncherStep.Download);
            repository.FetchLatest();
        }

        ui.Progress(LauncherStep.Copy);
        var copies = new SaveCopies(target.ProfileBackups, log);
        foreach (var commit in repository.LatestSaves())
        {
            InTemporaryFolder(saves =>
            {
                repository.Extract(commit, Path.GetDirectoryName(saves)!);
                if (FileTree.HasSaves(saves) && !copies.Make(saves, CopyReason.Profile))
                    throw new LauncherException("Не удалось сделать копию сейвов, поэтому профиль не удалён. Причина в журнале.");
                return true;
            });
        }
        var name = ProfileNames.Known(paths).Of(id);
        ui.Progress(LauncherStep.Upload);
        store.Delete(id, server, server is null ? [] : repository.ServerVariants());
        repository.Forget();
        DeletedCopies = KeepCopies(config, target.ProfileBackups, name);
        log.Ok($"Профиль {id} удалён.");
        return LauncherResult.Success;
    });

    /// <summary>Переносит копии удалённого профиля в папку с понятным именем.</summary>
    string? KeepCopies(LauncherConfig config, string folder, string name)
    {
        if (!Directory.Exists(folder)) return null;
        var target = Path.Combine(config.Backups, "Удалённые профили",
            $"{string.Concat(name.Select(x => Path.GetInvalidFileNameChars().Contains(x) ? '_' : x)).TrimEnd('.', ' ')} {DateTime.Now:yyyy-MM-dd HH-mm-ss}");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            Directory.Move(folder, target);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Warn($"Копии удалённого профиля остались в прежней папке: {ex.Message}");
            return folder;
        }
    }

    SaveRepository OpenWithoutGame(LauncherConfig config)
    {
        if (Locate(config).Files.HasManifest)
            throw new LauncherException("Есть незавершённая игра. Сначала заверши её или восстанови на главной.");
        PathGuard.Check(config, paths).ThrowIfInvalid();
        return OpenRepository(config);
    }

    /// <summary>Даёт папку remote для подготовки сейвов и потом убирает её.</summary>
    T InTemporaryFolder<T>(Func<string, T> action)
    {
        var folder = Path.Combine(paths.DataRoot, "restore-" + Guid.NewGuid().ToString("N")[..8]);
        try { return action(Path.Combine(folder, "remote")); }
        finally { FileTree.Delete(folder); }
    }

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
        config = SaveRepository.Locate(config, log);
        var repository = new SaveRepository(config, log, ui);
        repository.SelectProfile();
        // Первый профиль могли перенести из main на другом компьютере.
        if (repository.HasMain()) repository.FollowIfMoved(repository.Names(paths).First);
        repository.Validate(checkServer: false);
        repository.ValidateIdentity();
        repository.ApplyGitConfig();
        repository.RemoteAccepted = () =>
        {
            if (session is null) return;
            session.PlayedSuperseded = true;
            files!.Write(session);
        };
        repository.SharedLimits = fresh =>
            (fresh ? new ProfileStore(paths, repository.Config, log).ReadNames() : repository.Names(paths)).LimitsOf(repository.Config.ProfileId);
        return repository;
    }

    /// <summary>
    /// Папки незавершённой сессии берутся из личной записи: настройки могли измениться или потеряться.
    /// Сессию скрипта записи не имеет, для неё подходят папки из настроек.
    /// </summary>
    (SessionFiles Files, SessionRecord? Record) Locate(LauncherConfig? config)
    {
        var record = SessionFiles.FindRecord(paths, log);
        if (record is not null) return (new SessionFiles(record.SharedSaves, paths, log), record);
        var shared = config?.SharedSaves ?? paths.DefaultSharedSaves;
        PathGuard.RequireSafeShared(shared, paths);
        return (new SessionFiles(shared, paths, log), null);
    }

    sealed record Recovered(RepairResult Repair, SessionRecord? Record)
    {
        /// <summary>Сыгранное возвращается в тот репозиторий и профиль, с которыми началась игра.</summary>
        public LauncherConfig For(LauncherConfig config) => config with { Repository = Record?.Repository ?? config.Repository, Branch = Record?.Branch ?? config.MainBranch };
    }

    /// <summary>Возвращает общую папку на место. Выполняется раньше любых проверок Git и настроек.</summary>
    Recovered? RestoreFiles(LauncherConfig? config)
    {
        var (location, record) = Locate(config);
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
        return new Recovered(repair, record);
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
            var copies = new SaveCopies(repository.Copies, log);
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
        files.SaveRecord(session, repository.Root, repository.Config.Branch);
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
        if (repository.IsLocal && config.Copies)
        {
            // Без сервера копия — единственная замена на случай поломки диска, ждать следующей игры ей нельзя.
            ui.Progress(LauncherStep.Copy);
            var copies = new SaveCopies(repository.Copies, log);
            copies.Make(repository.Saves, CopyReason.Played);
            copies.Trim(config.CopyCount, config.CopyDays);
        }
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
