using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SnowDepot;

/// <summary>Что осталось после возврата исходной общей папки.</summary>
sealed record RepairResult(string PlayedPath, bool HasPlayed);

/// <summary>Не даёт двум копиям программы одновременно работать с сейвами одного пользователя.</summary>
static class SessionLock
{
    public static FileStream Acquire(AppPaths paths)
    {
        Directory.CreateDirectory(paths.DataRoot);
        try
        {
            return new FileStream(paths.LockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new LauncherException("SnowDepot уже выполняет игру или восстановление. Дождись завершения.", ex);
        }
    }
}

/// <summary>Общая папка сейвов, временные папки рядом с ней и манифест.</summary>
sealed class SessionFiles(string sharedSaves, AppPaths paths, LogWriter log)
{
    readonly FileTree files = new(log);

    public string Shared { get; } = Path.TrimEndingDirectorySeparator(sharedSaves);
    public string Parent => Path.GetDirectoryName(Shared)!;
    public string ManifestPath => Path.Combine(Parent, SessionManifest.FileName);
    public bool HasManifest => File.Exists(ManifestPath);

    public string OriginalPath(SessionManifest session) => TemporaryPath(session, "original");
    public string PlayedPath(SessionManifest session) => TemporaryPath(session, "played");

    string TemporaryPath(SessionManifest session, string kind)
    {
        var id = session.SessionId.ToLowerInvariant();
        if (session.SchemaVersion == 1) id = id[..8];
        return Path.Combine(Parent, $"{Path.GetFileName(Shared)}.{kind}.{id}");
    }

    public void Write(SessionManifest session, SessionStage stage)
    {
        session.CurrentStage = stage;
        Write(session);
        log.Info($"Стадия сессии: {stage}");
    }

    public void Write(SessionManifest session)
    {
        session.Updated = DateTimeOffset.Now.ToString("o");
        AtomicFile.Write(ManifestPath, JsonSerializer.Serialize(session, Settings.Json));
    }

    public void Complete(SessionManifest session)
    {
        Write(session, SessionStage.Completed);
        File.Delete(ManifestPath);
        File.Delete(paths.SessionRecordFile);
    }

    public void SaveRecord(SessionManifest session, string repository, string branch) =>
        AtomicFile.Write(paths.SessionRecordFile, JsonSerializer.Serialize(new SessionRecord
        {
            SessionId = session.SessionId,
            SharedSaves = Shared,
            Repository = repository,
            Branch = branch,
        }, Settings.Json));

    /// <summary>Папки незавершённой сессии из личной записи, если она ещё действительна.</summary>
    public static SessionRecord? FindRecord(AppPaths paths, LogWriter log)
    {
        if (!File.Exists(paths.SessionRecordFile)) return null;
        SessionRecord record;
        try
        {
            record = JsonSerializer.Deserialize<SessionRecord>(File.ReadAllText(paths.SessionRecordFile), Settings.Json)
                ?? throw new JsonException("Запись пуста.");
            if (!Path.IsPathFullyQualified(record.SharedSaves) || !Path.IsPathFullyQualified(record.Repository))
                throw new JsonException("Пути должны быть полными.");
        }
        catch (JsonException ex)
        {
            log.Warn($"Запись о сессии повреждена, использую папки из настроек: {ex.Message}");
            return null;
        }
        PathGuard.RequireSafeShared(record.SharedSaves, paths);
        var files = new SessionFiles(record.SharedSaves, paths, log);
        if (!Directory.Exists(files.Parent))
            throw new LauncherException($"Недоступна папка незавершённой сессии: {files.Parent}. Подключи диск и повтори восстановление.");
        // Запись создаётся до манифеста. Без него ничего ещё не перемещалось.
        if (!files.HasManifest) return null;
        // Другой номер означает, что сессию на этом месте начал скрипт или другой пользователь.
        return SessionManifest.Read(files.ManifestPath).SessionId.Equals(record.SessionId, StringComparison.OrdinalIgnoreCase)
            ? record
            : null;
    }

    public void MoveSharedToOriginal(SessionManifest session) => files.Move(Shared, OriginalPath(session));
    public void MoveSharedToPlayed(SessionManifest session) => files.Move(Shared, PlayedPath(session));

    public void LoadUserSaves(string source)
    {
        Directory.CreateDirectory(Shared);
        files.Mirror(source, Shared);
    }

    public void RestoreOriginal(SessionManifest session)
    {
        if (Directory.Exists(Shared))
            throw new LauncherException($"Путь уже занят, исходную папку восстановить нельзя: {Shared}");
        if (!session.OriginalExisted)
        {
            log.Ok("Восстановлено исходное отсутствие общей папки.");
            return;
        }
        var original = OriginalPath(session);
        if (!Directory.Exists(original)) throw new LauncherException($"Исходная папка не найдена: {original}");
        files.Move(original, Shared);
        log.Ok("Исходное состояние общей папки восстановлено.");
    }

    public void DeletePlayed(SessionManifest session)
    {
        var path = PlayedPath(session);
        var name = Path.GetFileName(path);
        if (!Regex.IsMatch(name, "^" + Regex.Escape(Path.GetFileName(Shared)) + @"\.played\.[0-9a-f]{8,32}$"))
            throw new LauncherException($"Отказ от небезопасного удаления: {path}");
        FileTree.Delete(path);
    }

    /// <summary>Работает ли ещё игра из этой сессии.</summary>
    public static bool IsGameRunning(SessionManifest session, string fallbackName)
    {
        if (session.CurrentStage is not (SessionStage.GameStartRequested or SessionStage.GameRunning or SessionStage.PlayedMoveStarted))
            return false;
        var name = string.IsNullOrWhiteSpace(session.GameProcessName) ? fallbackName : session.GameProcessName;
        return IsRunning(name);
    }

    public static bool IsRunning(string processName)
    {
        var found = Process.GetProcessesByName(processName);
        foreach (var process in found) process.Dispose();
        return found.Length > 0;
    }

    /// <summary>
    /// Возвращает общую папку в состояние до сессии. Не зависит от Git и настроек,
    /// при неоднозначной картине ничего не удаляет.
    /// </summary>
    public RepairResult Repair(SessionManifest session)
    {
        var original = OriginalPath(session);
        var played = PlayedPath(session);
        var stage = session.CurrentStage;
        var sharedExists = Directory.Exists(Shared);
        var originalExists = Directory.Exists(original);

        if (stage <= SessionStage.OriginalMoveStarted)
        {
            if (originalExists)
            {
                if (sharedExists) throw new LauncherException("Одновременно найдены общая и исходная временная папки.");
                RestoreOriginal(session);
            }
            return new RepairResult(played, false);
        }

        if (stage <= SessionStage.UserCopyStarted)
        {
            if (session.OriginalExisted && !originalExists)
                throw new LauncherException($"Не найдена сохранённая исходная папка: {original}");
            if (!session.OriginalExisted && originalExists)
                throw new LauncherException("Найдена неожиданная исходная временная папка.");
            if (sharedExists)
            {
                log.Warn("Удаляю неполную пользовательскую копию.");
                FileTree.Delete(Shared);
            }
            RestoreOriginal(session);
            return new RepairResult(played, false);
        }

        var playedExists = Directory.Exists(played);
        if (stage <= SessionStage.PlayedMoveStarted && !playedExists && sharedExists)
        {
            // Если исходную папку уже вернули, в общей лежит она, а не сыгранная копия.
            if (session.OriginalExisted && !originalExists)
                throw new LauncherException($"Не найдена исходная папка: {original}. Состояние неоднозначно, ничего не изменено.");
            files.Move(Shared, played);
            playedExists = true;
            sharedExists = false;
            log.Ok("Сыгранные сейвы сохранены во временную папку.");
        }

        if (session.OriginalExisted)
        {
            if (sharedExists && originalExists)
                throw new LauncherException("Найдены одновременно общая и исходная временная папки; автоматическое восстановление небезопасно.");
            if (!sharedExists && !originalExists)
                throw new LauncherException("Не найдены ни общая, ни исходная временная папки.");
            if (originalExists) RestoreOriginal(session);
            else log.Ok("Исходная общая папка уже восстановлена.");
        }
        else
        {
            if (originalExists) throw new LauncherException("Найдена неожиданная исходная временная папка.");
            if (sharedExists) throw new LauncherException("До сессии общей папки не было, но после восстановления она существует.");
        }
        return new RepairResult(played, playedExists);
    }
}
