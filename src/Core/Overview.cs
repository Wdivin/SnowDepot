namespace SnowDepot;

public enum OverviewState
{
    /// <summary>Настроек ещё нет.</summary>
    NotConfigured,
    /// <summary>Настройки есть, но с ними нельзя работать.</summary>
    Problem,
    /// <summary>Прошлая сессия прервана, нужно восстановление.</summary>
    Interrupted,
    /// <summary>Играет этот или другой пользователь.</summary>
    Busy,
    Ready,
}

/// <summary>Состояние для главного экрана.</summary>
public sealed record Overview(OverviewState State, string? Message, SnapshotInfo? Local, LauncherConfig? Config)
{
    /// <summary>Выбранный профиль, а после сбоя — тот, в котором играли.</summary>
    public string Profile { get; init; } = ProfileNames.MainName;

    /// <summary>Первый профиль ещё лежит в ветке main, его можно перенести в свою.</summary>
    public bool InMain { get; init; }

    /// <summary>Сейвы хранятся только на этом компьютере.</summary>
    public bool OnlyHere { get; init; }

    /// <summary>На компьютере нет Git.</summary>
    public bool GitMissing { get; init; }

    /// <summary>Сколько профилей известно на этом компьютере.</summary>
    public int Profiles { get; init; } = 1;

    /// <summary>Читает состояние без сети и ничего не меняет.</summary>
    public static Overview Read(AppPaths paths)
    {
        LauncherConfig? config = null;
        try
        {
            var configured = File.Exists(paths.SettingsFile);
            if (configured) config = LauncherConfig.Resolve(Settings.Load(paths.SettingsFile), paths);

            var log = new LogWriter(new SilentUi());
            var record = SessionFiles.FindRecord(paths, log);
            var files = new SessionFiles(record?.SharedSaves ?? config?.SharedSaves ?? paths.DefaultSharedSaves, paths, log);
            if (files.HasManifest)
            {
                var session = SessionManifest.Read(files.ManifestPath);
                if (!session.User.Equals(SessionManifest.CurrentUser, StringComparison.OrdinalIgnoreCase))
                    return new(OverviewState.Busy, $"Игру начал пользователь {session.User}. Дождись, пока он закончит.", null, config);
                if (SessionFiles.IsGameRunning(session, config?.GameProcessName ?? "SnowRunner"))
                    return new(OverviewState.Busy, "SnowRunner уже запущен.", null, config);
                var known = ProfileNames.Known(paths);
                return new(OverviewState.Interrupted, null, null, config)
                {
                    Profile = known.Of(record?.Branch is { } branch && LauncherConfig.IsProfileBranch(branch)
                        ? branch[LauncherConfig.ProfilePrefix.Length..] : LauncherConfig.MainProfile),
                    Profiles = known.Count,
                };
            }

            if (!configured) return new(OverviewState.NotConfigured, null, null, null);
            var report = PathGuard.Check(config!, paths);
            if (report.Errors.Count > 0) return new(OverviewState.Problem, report.Errors[0], null, config);
            if (config!.GameExe.Length == 0) return new(OverviewState.Problem, "Не указан файл игры.", null, config);
            if (!File.Exists(config.GameExe)) return new(OverviewState.Problem, $"Файл игры не найден: {config.GameExe}", null, config);
            if (!Directory.Exists(Path.Combine(config.Repository, ".git")))
                return new(OverviewState.Problem, $"Нет личного репозитория: {config.Repository}", null, config);
            if (!PortableGit.HasGit) return new(OverviewState.Problem, "На компьютере нет Git, а сейвы хранит он.", null, config) { GitMissing = true };
            var repository = new SaveRepository(config, log, new SilentUi());
            var names = repository.Names(paths);
            return new(OverviewState.Ready, null, repository.Describe("HEAD"), config)
            {
                Profile = names.Of(config.ProfileId),
                Profiles = names.Count,
                OnlyHere = repository.IsLocal,
                InMain = names.First is null && repository.HasMain(),
            };
        }
        catch (Exception ex) when (ex is LauncherException or GitException or IOException or UnauthorizedAccessException)
        {
            return new(OverviewState.Problem, ex.Message, null, config);
        }
    }

    /// <summary>Адрес сервера, а без него — прежний адрес, если он был.</summary>
    public static (bool OnlyHere, string? Address) ReadServer(LauncherConfig config)
    {
        try
        {
            var repository = new SaveRepository(config, new LogWriter(new SilentUi()), new SilentUi());
            return repository.IsLocal ? (true, repository.PreviousServer) : (false, repository.ServerAddress());
        }
        catch (Exception ex) when (ex is LauncherException or GitException) { return (false, null); }
    }
}
