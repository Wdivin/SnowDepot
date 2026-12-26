namespace SnowDepot;

public enum ServerState
{
    Synchronized,
    /// <summary>Здесь есть снимки, которых ещё нет на сервере.</summary>
    Unsent,
    NewerOnServer,
    /// <summary>Новое есть и здесь, и на сервере.</summary>
    Diverged,
    Unavailable,
    /// <summary>Профиль удалили на другом компьютере.</summary>
    Removed,
    /// <summary>На другом компьютере первый профиль перенесли из main в свою ветку, а здесь ещё нет.</summary>
    Moved,
    /// <summary>Сервера нет: сейвы хранятся только на этом компьютере.</summary>
    Local,
}

/// <summary>Где лежит снимок. Unknown — сервер не ответил.</summary>
public enum SnapshotPlace { Unknown, Everywhere, Here, Server }

/// <summary>Что лежит на сервере по сравнению с этим компьютером. Сами сейвы при этом не меняются.</summary>
/// <param name="State">Итог сравнения.</param>
/// <param name="New">Снимки, которых здесь ещё нет, от новых к старым. Без связи — известные с прошлой проверки.</param>
/// <param name="Unsent">Снимки этого компьютера, которые ещё не отправлены.</param>
/// <param name="Head">Последний снимок на сервере.</param>
/// <param name="Problem">Почему список новых снимков не прочитан.</param>
public sealed record ServerView(ServerState State, IReadOnlyList<HistoryItem> New, IReadOnlySet<string> Unsent, string? Head, string? Problem)
{
    /// <summary>Снимки этого компьютера, которых на сервере уже нет: их убрало сжатие истории.</summary>
    public IReadOnlySet<string> Removed { get; init; } = new HashSet<string>();

    /// <summary>Известно, что на сервере есть более новые сейвы, даже если связи сейчас нет.</summary>
    public bool HasNewer => State is ServerState.NewerOnServer or ServerState.Diverged || State == ServerState.Unavailable && New.Count > 0;

    public SnapshotPlace PlaceOf(string commit) =>
        New.Any(x => x.Id == commit) ? SnapshotPlace.Server
        : Unsent.Contains(commit) || Removed.Contains(commit) ? SnapshotPlace.Here
        : State is ServerState.Unavailable or ServerState.Local ? SnapshotPlace.Unknown
        : SnapshotPlace.Everywhere;

    /// <summary>Обращается к серверу, может занять несколько секунд.</summary>
    public static ServerView Read(AppPaths paths, LauncherConfig config)
    {
        var log = new LogWriter(new SilentUi());
        var repository = new SaveRepository(config, log, new SilentUi());
        if (repository.IsLocal) return new(ServerState.Local, [], new HashSet<string>(), null, null);
        var address = repository.ServerAddress();
        var catalog = new ServerCatalog(paths, config, address, log);
        var unsent = repository.UnsentSnapshots();
        var (state, head) = repository.CompareWithServer(out var names);
        if (state != ServerState.Unavailable)
        {
            try
            {
                if (ProfileNames.Refresh(paths, config, address, names, log).First is not null && config.Branch == config.MainBranch)
                    return new(ServerState.Moved, [], unsent, null, null);
            }
            catch (Exception ex) when (ex is GitException or LauncherException or IOException or UnauthorizedAccessException) { /* Имена останутся прежними. */ }
        }
        if (state == ServerState.Removed) return new(state, [], repository.Snapshots().Select(x => x.Commit).ToHashSet(), null, null);
        if (state is ServerState.Synchronized or ServerState.Unsent)
        {
            catalog.Forget();
            return new(state, [], unsent, head, null);
        }

        IReadOnlyList<SnapshotRecord>? server;
        string? problem = null;
        try { server = head is null ? catalog.Known() : catalog.Update(head); }
        catch (Exception ex) when (ex is GitException or LauncherException or IOException or UnauthorizedAccessException)
        {
            (server, problem) = (null, ex.Message);
        }
        if (server is null or []) return new(state, [], unsent, head, problem);

        // После сжатия истории на другом компьютере коммиты другие, а содержимое и дата прежние.
        var local = repository.Snapshots();
        var here = local.Select(x => x.Key).ToHashSet();
        var there = server.Select(x => x.Key).ToHashSet();
        var added = server.Where(x => !here.Contains(x.Key)).Select(x => x.ToItem(current: false)).ToArray();
        // Без связи список старый: он годится, только чтобы помнить о более новых сейвах.
        if (state == ServerState.Unavailable) return new(state, here.Contains(server[0].Key) ? [] : added, unsent, server[0].Commit, null);
        if (server[0].Tree == local[0].Tree) state = ServerState.Synchronized;
        return new(state, added, unsent, head, null)
        {
            Removed = local.Where(x => !there.Contains(x.Key) && !unsent.Contains(x.Commit)).Select(x => x.Commit).ToHashSet(),
        };
    }
}

/// <summary>Одна запись истории.</summary>
sealed record SnapshotRecord(string Commit, string Tree, string Time, string Date, string Message)
{
    public const string Format = "--format=%H%x1f%T%x1f%ct%x1f%cd%x1f%s";
    public const string DateFormat = "--date=format:%d.%m.%Y %H:%M";

    /// <summary>Одинаков у снимка до и после сжатия истории.</summary>
    public string Key => $"{Tree} {Time}";

    public static SnapshotRecord[] Parse(string log) =>
        [.. log.Split('\n').Select(x => x.TrimEnd('\r').Split('\x1f', 5)).Where(x => x.Length == 5).Select(x => new SnapshotRecord(x[0], x[1], x[2], x[3], x[4]))];

    public HistoryItem ToItem(bool current) => new(HistoryKind.Snapshot, Commit, Date, SaveRepository.Origin(Message), current);
}

/// <summary>
/// Список снимков сервера в отдельной служебной папке. Содержимое сейвов в неё не загружается:
/// сервер отдаёт только историю, а файл с картой, рангом и деньгами читается по запросу.
/// Личный репозиторий не затрагивается, папку можно удалить в любой момент.
/// </summary>
sealed class ServerCatalog(AppPaths paths, LauncherConfig config, string address, LogWriter log)
{
    /// <summary>Подробности более старых снимков читаются по одному.</summary>
    const int Prepared = 30;

    // Главная и история могут проверять сервер одновременно.
    static readonly Lock gate = new();

    string Ref => $"refs/heads/{config.Branch}";
    GitClient Git => new(paths.ServerCatalog, "origin", config.NetworkTimeout, log);

    /// <summary>Снимки на сервере от новых к старым.</summary>
    public IReadOnlyList<SnapshotRecord> Update(string head)
    {
        lock (gate)
        {
            Fetch(new Dictionary<string, string> { [config.Branch] = head });
            return Read();
        }
    }

    /// <summary>Последние снимки нескольких веток. Загружаются одним запросом, их подробности — вторым.</summary>
    public IReadOnlyDictionary<string, SnapshotRecord> Latest(IReadOnlyDictionary<string, string> heads)
    {
        lock (gate)
        {
            Fetch(heads);
            Prepare(heads.Values);
            return heads.Keys.ToDictionary(x => x, x => SnapshotRecord.Parse(Git.Run("log", "-1", SnapshotRecord.DateFormat, SnapshotRecord.Format, "refs/heads/" + x))[0]);
        }
    }

    public SnapshotInfo Describe(SnapshotRecord record)
    {
        lock (gate)
            return new(record.Commit, record.Date, SaveRepository.Origin(record.Message), SaveRepository.ReadSummary(Git, record.Commit))
            {
                Fresh = !SaveRepository.SaveSlots(Git, record.Commit).Any(),
            };
    }

    /// <summary>Есть ли в последнем снимке ветки папка с сейвами.</summary>
    public bool HasSaves(string branch, string head)
    {
        lock (gate)
        {
            Fetch(new Dictionary<string, string> { [branch] = head });
            return Git.TryRun("rev-parse", "--verify", "--quiet", head + ":remote") is not null;
        }
    }

    /// <summary>Последняя версия небольшого файла из служебной ветки.</summary>
    public string ReadFile(string branch, string file)
    {
        lock (gate)
        {
            Retry(() => FetchNow("--no-filter", branch));
            return Git.Run("cat-file", "blob", $"refs/heads/{branch}:{file}");
        }
    }

    /// <summary>То, что известно с прошлой проверки, без сети. null — ничего.</summary>
    public IReadOnlyList<SnapshotRecord>? Known()
    {
        lock (gate) return Matches() && Head() is not null ? Read() : null;
    }

    /// <summary>На сервере больше нет ничего нового.</summary>
    public void Forget()
    {
        lock (gate)
        {
            if (Matches()) Git.TryRun("update-ref", "-d", Ref);
        }
    }

    /// <summary>Загружает подробности нескольких снимков одним запросом. Неудача означает, что они прочитаются по одному.</summary>
    public void Prepare(IEnumerable<string> commits)
    {
        lock (gate)
        {
            if (!Matches()) return;
            var offline = new Dictionary<string, string> { ["GIT_NO_LAZY_FETCH"] = "1" };
            var missing = new HashSet<string>();
            foreach (var commit in commits.Take(Prepared))
                foreach (var (_, blob) in SaveRepository.SaveSlots(Git, commit))
                {
                    try { Git.RunWith(offline, "cat-file", "-e", blob); }
                    catch (GitException) { missing.Add(blob); }
                }
            if (missing.Count == 0) return;
            try
            {
                Git.RunNetworkDirect(["-c", "fetch.negotiationAlgorithm=noop", "fetch", "--quiet", "--no-tags", "--no-write-fetch-head",
                    "--no-auto-maintenance", "--filter=blob:none", "origin", .. missing]);
            }
            catch (GitException) { /* Прочитаются по одному. */ }
        }
    }

    public SaveSummary? ReadSummary(string commit)
    {
        lock (gate) return Matches() ? SaveRepository.ReadSummary(Git, commit) : null;
    }

    /// <summary>Папка относится к этому серверу. Файл записывается последним при её создании.</summary>
    bool Matches() => File.Exists(AddressFile) && File.ReadAllText(AddressFile) == address;

    string AddressFile => Path.Combine(paths.ServerCatalog, "snowdepot-address");

    string? Head() => Git.TryRun("rev-parse", "--verify", "--quiet", Ref);

    SnapshotRecord[] Read() => SnapshotRecord.Parse(Git.Run("log", SnapshotRecord.DateFormat, SnapshotRecord.Format, Ref));

    /// <summary>Загружает ветки, которые изменились.</summary>
    void Fetch(IReadOnlyDictionary<string, string> heads)
    {
        var known = Matches();
        var changed = heads.Where(x => !known || Git.TryRun("rev-parse", "--verify", "--quiet", "refs/heads/" + x.Key) != x.Value).Select(x => x.Key).ToArray();
        if (changed.Length > 0) Retry(() => FetchNow("--filter=blob:none", changed));
    }

    void Retry(Action fetch)
    {
        try { fetch(); }
        // Служебная папка могла остаться недописанной после сбоя.
        catch (GitException) when (Directory.Exists(paths.ServerCatalog))
        {
            FileTree.Delete(paths.ServerCatalog);
            fetch();
        }
    }

    void FetchNow(string filter, params string[] branches)
    {
        if (!Matches())
        {
            if (Directory.Exists(paths.ServerCatalog)) FileTree.Delete(paths.ServerCatalog);
            Directory.CreateDirectory(paths.ServerCatalog);
            var git = Git;
            git.Run("init", "--quiet", "--bare");
            git.Run("config", "remote.origin.url", address);
            git.Run("config", "remote.origin.promisor", "true");
            git.Run("config", "remote.origin.partialclonefilter", "blob:none");
            File.WriteAllText(AddressFile, address);
        }
        Git.RunNetworkDirect(["fetch", "--quiet", "--no-tags", filter, "origin", .. branches.Select(x => $"+refs/heads/{x}:refs/heads/{x}")]);
    }
}
