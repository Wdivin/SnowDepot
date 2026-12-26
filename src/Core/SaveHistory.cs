namespace SnowDepot;

public enum HistoryKind
{
    /// <summary>Снимок в основной ветке личного репозитория.</summary>
    Snapshot,
    /// <summary>Архив на этом компьютере.</summary>
    Copy,
    /// <summary>Вариант, который не выбрали при конфликте: ветка backup/...</summary>
    Variant,
}

/// <param name="Kind">Откуда вариант.</param>
/// <param name="Id">Коммит, файл архива или имя ветки.</param>
/// <param name="Date">Когда сделан, для показа.</param>
/// <param name="Origin">Кем или почему сделан.</param>
/// <param name="Current">Совпадает с тем, что загрузится в игру.</param>
public sealed record HistoryItem(HistoryKind Kind, string Id, string Date, string Origin, bool Current);

/// <summary>Все варианты сейвов, к которым можно вернуться. Список читается с этого компьютера, без сети.</summary>
public sealed class SaveHistory(AppPaths paths, LauncherConfig config)
{
    readonly LogWriter log = new(new SilentUi());

    public IReadOnlyList<HistoryItem> Read() =>
    [
        .. new SaveRepository(config, log, new SilentUi()).History(),
        .. new SaveCopies(config.ProfileBackups, log).List().Select(x => new HistoryItem(HistoryKind.Copy, x.File, $"{x.Made:dd.MM.yyyy HH:mm}", x.Reason switch
        {
            CopyReason.Played => "После игры",
            CopyReason.Restore => "Перед возвратом",
            CopyReason.Edit => "Перед изменением денег и опыта",
            CopyReason.Sync => "Перед загрузкой с сервера",
            CopyReason.Profile => "Перед удалением профиля",
            CopyReason.Replaced => "Сыграно до сбоя, на сервере были новее",
            _ => "Перед игрой",
        }, false)),
    ];

    /// <summary>Когда сделана последняя копия выбранного профиля. null — копий нет.</summary>
    public string? LastCopy => new SaveCopies(config.ProfileBackups, log).List().FirstOrDefault() is { } copy ? $"{copy.Made:dd.MM.yyyy HH:mm}" : null;

    /// <summary>Ранг, деньги и карта. Отдельно от списка: чтение сейва занимает заметное время.</summary>
    public SaveSummary? ReadSummary(HistoryItem item) => item.Kind == HistoryKind.Copy
        ? SaveCopies.ReadSummary(item.Id)
        : new SaveRepository(config, log, new SilentUi()).ReadSummary(item.Kind == HistoryKind.Variant
            ? SaveRepository.VariantRef(config.Remote, item.Id)
            : item.Id);

    /// <summary>То же для снимков, которых здесь ещё нет. Обращается к серверу.</summary>
    public SaveSummary? ReadServerSummary(HistoryItem item) => Catalog().ReadSummary(item.Id);

    /// <summary>Загружает подробности снимков сервера одним запросом, чтобы не ждать каждый отдельно.</summary>
    public void PrepareServerSummaries(IEnumerable<HistoryItem> items) => Catalog().Prepare(items.Select(x => x.Id));

    ServerCatalog Catalog() => new(paths, config, new SaveRepository(config, log, new SilentUi()).ServerAddress(), log);

    /// <summary>Удаляет копию или отложенный вариант. Снимки удаляет только сжатие истории.</summary>
    public void Delete(HistoryItem item)
    {
        using var hold = SessionLock.Acquire(paths);
        switch (item.Kind)
        {
            case HistoryKind.Copy:
                File.Delete(new SaveCopies(config.ProfileBackups, log).Find(item.Id).File);
                break;
            case HistoryKind.Variant:
                new SaveRepository(config, log, new SilentUi()).DeleteVariant(item.Id);
                break;
            default:
                throw new InvalidOperationException();
        }
    }
}
