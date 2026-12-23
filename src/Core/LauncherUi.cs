namespace SnowDepot;

public enum LogLevel { Info, Ok, Warn, Error, Critical, Command, Git, Detail }

public enum ConflictChoice { Server, Offline }

/// <summary>Один из двух вариантов сохранений при конфликте.</summary>
public sealed record SnapshotInfo(string Commit, string Date, string Description);

/// <summary>
/// Всё общение логики с пользователем. Консоль и окно реализуют его по-своему,
/// поэтому логика не знает, где показаны вопросы.
/// </summary>
public interface ILauncherUi
{
    void Report(LogLevel level, string message);

    /// <summary>Сервер недоступен. true — играть с последними локальными сохранениями.</summary>
    bool AskPlayOffline(string lastLocalSaveDate);

    /// <summary>Есть неотправленные офлайн-сохранения, а на сервере появились другие.</summary>
    ConflictChoice AskConflict(SnapshotInfo server, SnapshotInfo offline);
}
