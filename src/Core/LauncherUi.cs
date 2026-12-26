namespace SnowDepot;

public enum LogLevel { Info, Ok, Warn, Error, Critical, Command, Git, Detail }

public enum ConflictChoice { Server, Offline }

/// <summary>Чем закончилась сверка с сервером без игры.</summary>
public enum SyncOutcome { Same, Loaded, Sent, Offline }

/// <summary>Крупные шаги для показа хода работы. Стадии сессии подробнее и записываются в манифест.</summary>
public enum LauncherStep { Recover, Copy, Sync, Restore, Edit, Prepare, Game, Save, Upload, Compact, Switch, Download, Create, Separate, Connect }

/// <summary>Снимок сохранений: когда и где сделан и что внутри, если это удалось прочитать.</summary>
public sealed record SnapshotInfo(string Commit, string Date, string Origin, SaveSummary? Summary)
{
    /// <summary>В игре ещё не создано ни одного сохранения.</summary>
    public bool Fresh { get; init; }
}

/// <summary>
/// Всё общение логики с пользователем. Консоль и окно реализуют его по-своему,
/// поэтому логика не знает, где показаны вопросы. Вызовы идут из рабочего потока.
/// </summary>
public interface ILauncherUi
{
    void Report(LogLevel level, string message);

    void Progress(LauncherStep step);

    /// <summary>Сервер недоступен. true — играть с последними локальными сохранениями.</summary>
    bool AskPlayOffline(SnapshotInfo local);

    /// <summary>На сервере более новые сейвы. true — заменить ими локальные, false — не запускать игру.</summary>
    bool AskAcceptServer(SnapshotInfo server, SnapshotInfo local);

    /// <summary>Есть неотправленные офлайн-сохранения, а на сервере появились другие.</summary>
    ConflictChoice AskConflict(SnapshotInfo server, SnapshotInfo offline);
}

/// <summary>Для чтения состояния, когда показывать нечего и спрашивать некого.</summary>
sealed class SilentUi : ILauncherUi
{
    public void Report(LogLevel level, string message) { }
    public void Progress(LauncherStep step) { }
    public bool AskPlayOffline(SnapshotInfo local) => false;
    public bool AskAcceptServer(SnapshotInfo server, SnapshotInfo local) => false;
    public ConflictChoice AskConflict(SnapshotInfo server, SnapshotInfo offline) => ConflictChoice.Server;
}
