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

public enum ServerState { Synchronized, Unsent, NewerOnServer, Unavailable }

/// <summary>Состояние для главного экрана.</summary>
public sealed record Overview(OverviewState State, string? Message, SnapshotInfo? Local, LauncherConfig? Config)
{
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
                return new(OverviewState.Interrupted, null, null, config);
            }

            if (!configured) return new(OverviewState.NotConfigured, null, null, null);
            var report = PathGuard.Check(config!, paths);
            if (report.Errors.Count > 0) return new(OverviewState.Problem, report.Errors[0], null, config);
            if (config!.GameExe.Length == 0) return new(OverviewState.Problem, "Не указан файл игры.", null, config);
            if (!File.Exists(config.GameExe)) return new(OverviewState.Problem, $"Файл игры не найден: {config.GameExe}", null, config);
            if (!Directory.Exists(Path.Combine(config.Repository, ".git")))
                return new(OverviewState.Problem, $"Нет личного репозитория: {config.Repository}", null, config);
            return new(OverviewState.Ready, null, new SaveRepository(config, log, new SilentUi()).Describe("HEAD"), config);
        }
        catch (Exception ex) when (ex is LauncherException or GitException or IOException or UnauthorizedAccessException)
        {
            return new(OverviewState.Problem, ex.Message, null, config);
        }
    }

    /// <summary>Обращается к серверу, может занять несколько секунд.</summary>
    public ServerState ReadServer() =>
        new SaveRepository(Config ?? throw new InvalidOperationException(), new LogWriter(new SilentUi()), new SilentUi()).CompareWithServer();

    public string? ReadServerAddress()
    {
        try
        {
            return Config is null ? null
                : new SaveRepository(Config, new LogWriter(new SilentUi()), new SilentUi()).ServerAddress();
        }
        catch (Exception ex) when (ex is LauncherException or GitException) { return null; }
    }
}
