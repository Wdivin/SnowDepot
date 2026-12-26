namespace SnowDepot;

public enum SnapshotKind
{
    Game,
    /// <summary>Первый снимок профиля.</summary>
    Start,
    /// <summary>Деньги и опыт изменил сам игрок.</summary>
    Edit,
    /// <summary>Возврат к прежним сейвам.</summary>
    Restore,
    /// <summary>При расхождении с сервером выбраны сейвы этого компьютера.</summary>
    Chosen,
}

/// <summary>Одна строка списка последних игр.</summary>
/// <param name="Date">Когда сделан снимок, для показа.</param>
/// <param name="Computer">Где играли.</param>
/// <param name="Kind">Игра или действие с сейвами.</param>
/// <param name="Summary">Что внутри. null — прочитать не удалось или игра ещё не начата.</param>
/// <param name="Before">С чего игра началась. null — неизвестно.</param>
/// <param name="Fresh">В игре ещё не создано ни одного сохранения.</param>
public sealed record RecentGame(string Date, string Computer, SnapshotKind Kind, SaveSummary? Summary, SaveProgress? Before, bool Fresh);

/// <summary>Последние снимки профиля на этом компьютере и короткие сведения о них. Сеть не нужна.</summary>
/// <param name="ProfileId">Чьи это игры.</param>
/// <param name="Items">От новых к старым.</param>
/// <param name="Snapshots">Сколько снимков у профиля всего.</param>
/// <param name="Limits">Когда история сожмётся.</param>
/// <param name="LastCopy">Когда сделана последняя копия. null — копий нет.</param>
public sealed record RecentGames(string ProfileId, IReadOnlyList<RecentGame> Items, int Snapshots, SnapshotLimits Limits, string? LastCopy)
{
    const int Shown = 3;

    public static RecentGames Read(LauncherConfig config, AppPaths paths)
    {
        var log = new LogWriter(new SilentUi());
        var repository = new SaveRepository(config, log, new SilentUi());
        var snapshots = repository.Snapshots();
        // Ещё один снимок нужен, чтобы узнать, с чего началась самая ранняя из показанных игр.
        var slots = snapshots.Take(Shown + 1).Select(x => repository.ReadSlots(x.Commit)).ToArray();
        return new(config.ProfileId, [.. snapshots.Take(Shown).Select((x, i) => Describe(x, slots[i], slots.ElementAtOrDefault(i + 1)))], snapshots.Count,
            ProfileNames.Known(paths).LimitsOf(config.ProfileId) ?? new(config.Compact, config.MaxSnapshots, config.MinSnapshots),
            new SaveHistory(paths, config).LastCopy);
    }

    static RecentGame Describe(SnapshotRecord snapshot, IReadOnlyDictionary<string, SaveSummary?> now, IReadOnlyDictionary<string, SaveSummary?>? before)
    {
        // В игре несколько ячеек сохранения, сравнивать можно только одну и ту же.
        var last = now.Where(x => x.Value is not null).Aggregate((KeyValuePair<string, SaveSummary?>?)null,
            (best, x) => best is { } known && SaveSummary.Newest(known.Value, x.Value) == known.Value ? best : x);
        return new(snapshot.Date, SaveRepository.Computer(snapshot.Message), SaveRepository.KindOf(snapshot.Message), last?.Value,
            last is not { } slot || before is null ? null
                // Ячейки раньше не было: её начали с нуля.
                : before.TryGetValue(slot.Key, out var old) ? old?.Progress : new SaveProgress(0, 1, 0),
            Fresh: now.Count == 0);
    }
}
