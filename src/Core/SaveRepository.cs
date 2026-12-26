using System.Diagnostics;
using System.Text.RegularExpressions;

namespace SnowDepot;

enum SyncResult { Equal, LocalAhead, RemoteAhead, Diverged, RemoteChosen, OfflineChosen, Offline }

/// <summary>Личный репозиторий сохранений: проверка, синхронизация, запись снимков и сжатие истории.</summary>
sealed partial class SaveRepository
{
    /// <summary>
    /// Отмечает локальные коммиты, сделанные без связи и ещё не отправленные. У первого профиля общая со скриптом.
    /// </summary>
    string OfflineRef => "refs/srunner/offline" + (IsMain ? "" : "-" + config.ProfileId);

    /// <summary>Ветки с вариантами, которые не выбрали при конфликте. У каждого профиля свои.</summary>
    string VariantPrefix => IsMain ? "backup/" : $"profile-backup/{config.ProfileId}/";

    /// <summary>Пометка снимка, сделанного возвратом к прежним сейвам.</summary>
    const string RestoreSuffix = "[restore]";

    /// <summary>Пометка снимка, в котором деньги и опыт изменил сам игрок.</summary>
    const string EditSuffix = "[edit]";

    /// <summary>Пометка первого снимка профиля.</summary>
    const string NewSuffix = "[new]";

    /// <summary>Пометка снимка, выбранного при расхождении с сервером.</summary>
    const string ChosenSuffix = "[offline]";

    /// <summary>Меняется один раз: когда первый профиль переходит из main в свою ветку.</summary>
    LauncherConfig config;
    readonly LogWriter log;
    readonly ILauncherUi ui;
    readonly GitClient git;
    readonly FileTree files;

    public SaveRepository(LauncherConfig config, LogWriter log, ILauncherUi ui)
    {
        this.config = config;
        this.log = log;
        this.ui = ui;
        git = new GitClient(config.Repository, config.Remote, config.NetworkTimeout, log);
        files = new FileTree(log);
    }

    public string Root => config.Repository;
    public string Saves => Path.Combine(Root, "remote");
    public string Copies => config.ProfileBackups;
    bool IsMain => config.Branch == config.MainBranch;
    string GitFolder => Path.Combine(Root, ".git");
    string RemoteRef => $"refs/remotes/{config.Remote}/{config.Branch}";

    /// <summary>Одинаковое имя ветки здесь и на сервере.</summary>
    string RemoteBranch => $"refs/heads/{config.Branch}";

    /// <summary>
    /// Вызывается до замены файлов серверным снимком. После неё оба HEAD равны, и повторное
    /// восстановление уже не узнало бы, что выбран сервер.
    /// </summary>
    public Action? RemoteAccepted { get; set; }

    public void Validate(bool checkServer)
    {
        if (!File.Exists(FileTree.RobocopyPath)) throw new LauncherException("Robocopy не найден.");
        if (!Directory.Exists(Root)) throw new LauncherException($"Репозиторий не найден: {Root}");
        if (!Directory.Exists(Saves)) throw new LauncherException($"Папка сейвов не найдена: {Saves}");
        if (!Directory.Exists(GitFolder))
            throw new LauncherException($"Ожидался обычный отдельный clone с каталогом '{GitFolder}'.");
        if (git.Run("rev-parse", "--is-inside-work-tree") != "true")
            throw new LauncherException($"Это не Git-репозиторий: {Root}");
        var actual = PathGuard.Final(git.Run("rev-parse", "--show-toplevel"));
        if (!actual.Equals(PathGuard.Final(Root), StringComparison.OrdinalIgnoreCase))
            throw new LauncherException($"Нужен корень отдельного репозитория. Фактический корень: {actual}");
        git.Run("check-ref-format", "--branch", config.Branch);
        RequireBranch();
        git.Run("rev-parse", "HEAD");
        if (IsLocal) log.Ok("Сейвы хранятся только на этом компьютере.");
        else if (!git.Run("remote").Split('\n').Any(x => x.Trim() == config.Remote))
            throw new LauncherException($"В репозитории нет remote '{config.Remote}'.");
        if (checkServer && !IsLocal)
        {
            git.RunNetwork("ls-remote", "--exit-code", "--heads", config.Remote, RemoteBranch);
            log.Ok($"Ветка '{config.Remote}/{config.Branch}' на сервере доступна.");
        }
        foreach (var marker in new[] { "MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD", "rebase-apply", "rebase-merge" })
        {
            if (Path.Exists(Path.Combine(GitFolder, marker)))
                throw new LauncherException($"В репозитории обнаружена незавершённая Git-операция: {marker}");
        }
    }

    void RequireBranch()
    {
        var current = git.Run("rev-parse", "--abbrev-ref", "HEAD");
        if (current != config.Branch)
            throw new LauncherException($"Текущая ветка '{current}', требуется '{config.Branch}'.");
    }

    public void ValidateIdentity()
    {
        if (!IsLocal) CheckIdentity();
    }

    void CheckIdentity()
    {
        var name = config.UserName ?? git.TryRun("config", "--get", "user.name");
        var email = config.UserEmail ?? git.TryRun("config", "--get", "user.email");
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(email))
            throw new LauncherException("Не указаны имя и email для Git ни в настройках, ни в самом Git.");
        log.Ok("Имя и email для Git указаны.");
    }

    public void ApplyGitConfig() => ApplyGitConfig(real: !IsLocal);

    void ApplyGitConfig(bool real)
    {
        // Сейвы — непрозрачные байты, а Git for Windows по умолчанию меняет переводы строк.
        git.Run("config", "core.autocrlf", "false");
        if (config.UserName is not null) git.Run("config", "user.name", config.UserName);
        if (config.UserEmail is not null) git.Run("config", "user.email", config.UserEmail);
        if (!real) ApplyLocalIdentity();
    }

    public void ValidateSnapshot()
    {
        if (File.Exists(Path.Combine(Saves, NewGameFile)))
        {
            log.Ok("Профиль новый: игра начнётся с нуля.");
            return;
        }
        if (!FileTree.HasSaves(Saves))
            throw new LauncherException($"В '{Saves}' не найдено ни одного файла сохранений *.cfg.");
        log.Ok($"Снимок проверен: найдено файлов *.cfg — {FileTree.CountSaves(Saves)}.");
    }

    public void ValidateFreeSpace(string sharedParent, string? played = null)
    {
        const long reserve = 64L << 20;
        var size = Math.Max(FileTree.Size(Saves), played is null ? 0 : FileTree.Size(played));
        var gitSize = FileTree.Size(GitFolder);
        var sharedFree = FileTree.FreeBytes(sharedParent);
        var repositoryFree = FileTree.FreeBytes(Root);
        var recommended = Math.Max(gitSize * 2, 512L << 20);

        log.Info($"Размер сейвов: {FileTree.FormatBytes(size)}, размер .git: {FileTree.FormatBytes(gitSize)}.");
        log.Info($"Свободно для общей папки: {FileTree.FormatBytes(sharedFree)}, для репозитория: {FileTree.FormatBytes(repositoryFree)}.");
        if (sharedFree < size + reserve)
            throw new LauncherException($"Недостаточно места для рабочей копии сейвов. Нужно не менее {FileTree.FormatBytes(size + reserve)}.");
        if (repositoryFree < size + reserve)
            throw new LauncherException($"Недостаточно места для сохранения сыгранных сейвов. Нужно не менее {FileTree.FormatBytes(size + reserve)}.");
        if (repositoryFree < recommended)
            log.Warn($"Для очистки Git желательно не менее {FileTree.FormatBytes(recommended)} свободного места.");
    }

    /// <summary>Синхронизация перед игрой или импортом. Без связи возвращает <see cref="SyncResult.Offline"/>.</summary>
    /// <param name="beforeGame">true — игрока можно спросить, действуют правила из настроек.</param>
    /// <param name="expected">Снимок сервера, на который согласился игрок. Другой не загружается.</param>
    public SyncResult Sync(bool beforeGame, string? expected = null)
    {
        if (IsLocal) return SyncResult.Equal;
        ui.Progress(LauncherStep.Sync);
        try
        {
            var result = SyncWithServer(beforeGame, expected);
            ClearOfflineMark();
            return result;
        }
        catch (GitException ex) when (ex.RemoteUnavailable) { /* Решение об игре офлайн ниже. */ }

        log.Warn("Не удалось связаться с сервером.");
        if (beforeGame)
        {
            var play = config.Offline switch
            {
                OfflinePolicy.Play => true,
                OfflinePolicy.Cancel => false,
                _ => ui.AskPlayOffline(Describe("HEAD")),
            };
            if (!play)
                throw config.Offline == OfflinePolicy.Cancel
                    ? new LauncherException("Нет связи с сервером, а играть офлайн запрещено в настройках.")
                    : new LaunchCanceledException("Запуск отменён: нет связи с сервером.");
            log.Info("Выбрана игра офлайн.");
        }
        UpdateOfflineMark();
        return SyncResult.Offline;
    }

    /// <summary>Загружает историю сервера. Текущие сейвы не меняются.</summary>
    (string Local, string Server) Fetch()
    {
        try { return FetchBranch(); }
        catch (MainMovedException)
        {
            FollowFirst();
            return FetchBranch();
        }
    }

    (string Local, string Server) FetchBranch()
    {
        var before = IsMain ? git.TryRun("rev-parse", "--verify", "--quiet", RemoteRef) : null;
        try
        {
            git.RunNetwork("fetch", "--progress", "--no-auto-maintenance", "--prune", config.Remote,
                $"+{RemoteBranch}:{RemoteRef}", $"+refs/heads/{VariantPrefix}*:{VariantRef(config.Remote, VariantPrefix)}*");
        }
        catch (GitException ex) when (!ex.RemoteUnavailable && !IsMain && git.RunNetwork("ls-remote", "--heads", config.Remote, RemoteBranch).Length == 0)
        {
            throw new ProfileRemovedException(ex);
        }
        RequireSaves(before);
        RequireBranch();
        var local = git.Run("rev-parse", "HEAD");
        var server = git.Run("rev-parse", RemoteRef);
        log.Info($"Локальный снимок: {local}; на сервере: {server}.");
        return (local, server);
    }

    SyncResult SyncWithServer(bool beforeGame, string? expected)
    {
        string local, server;
        try { (local, server) = Fetch(); }
        catch (ProfileRemovedException) when (!beforeGame)
        {
            // Уже сыгранное или явно отправленное важнее удаления на другом компьютере: профиль возвращается на сервер.
            log.Warn("Профиля на сервере нет, отправляю его заново.");
            git.RunNetwork("push", "--progress", config.Remote, $"{RemoteBranch}:{RemoteBranch}");
            return SyncResult.LocalAhead;
        }
        if (expected is not null && server != expected)
            throw new LauncherException("На сервере успели появиться другие сейвы. Ничего не изменено, посмотри на них и повтори.");
        if (local == server)
        {
            log.Ok("Личный репозиторий актуален.");
            return SyncResult.Equal;
        }

        var counts = git.Run("rev-list", "--left-right", "--count", $"HEAD...{RemoteRef}")
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
        var (ahead, behind) = (counts[0], counts[1]);
        if (behind == 0)
        {
            log.Info($"На сервере нет новых сейвов, локальных снимков к отправке: {ahead}.");
            git.RunNetwork("push", "--progress", config.Remote, $"{RemoteBranch}:{RemoteBranch}");
            return SyncResult.LocalAhead;
        }

        var changed = Tree("HEAD") != Tree(RemoteRef);
        if (ahead == 0)
        {
            if (changed) ConfirmReplacement();
            log.Warn($"На сервере есть более новые сейвы (снимков: {behind}), локальные будут заменены.");
            if (changed) RemoteAccepted?.Invoke();
            ResetTo(server);
            return SyncResult.RemoteAhead;
        }

        if (changed && HasOfflineMark()) return ResolveConflict(local, server);
        if (changed)
        {
            // Так выглядят и новые сейвы после сжатия истории на другом компьютере.
            ConfirmReplacement();
            log.Warn("Истории разошлись и содержат разные сейвы. Принимаю вариант с сервера.");
            RemoteAccepted?.Invoke();
        }
        else
        {
            log.Info("История на сервере переписана, сами сейвы одинаковы. Принимаю историю с сервера.");
        }
        ResetTo(server);
        return SyncResult.Diverged;

        void ConfirmReplacement()
        {
            if (beforeGame && config.NewerServer == NewerServerPolicy.Ask && !ui.AskAcceptServer(Describe(server), Describe(local)))
                throw new LaunchCanceledException("Запуск отменён: сейвы с сервера не приняты.");
        }
    }

    SyncResult ResolveConflict(string local, string server)
    {
        log.Warn("Есть офлайн-сейвы, но на сервере появились другие.");
        var choice = ui.AskConflict(Describe(server), Describe(local));

        // Невыбранный вариант уходит в резервную ветку раньше, чем что-либо заменяется.
        if (choice == ConflictChoice.Server)
        {
            log.Info("Выбраны сейвы с сервера.");
            Backup(local, config.ComputerName);
            RemoteAccepted?.Invoke();
            ResetTo(server);
            return SyncResult.RemoteChosen;
        }

        log.Info("Выбраны офлайн-сейвы.");
        Backup(server, "server");
        var commit = git.Run("commit-tree", $"{local}^{{tree}}", "-p", server, "-m", CommitMessage(ChosenSuffix));
        git.RunNetwork("push", "--progress", config.Remote, $"{commit}:{RemoteBranch}");
        git.Run("reset", "--hard", commit);
        return SyncResult.OfflineChosen;
    }

    void Backup(string commit, string owner)
    {
        // Имя зависит только от коммита, поэтому повтор после сбоя отправит ту же ветку.
        var name = $"{VariantPrefix}{UnsafeName().Replace(owner, "_")}-{CommitDate(commit, "%Y-%m-%d_%H-%M")}-{commit[..7]}";
        git.RunNetwork("push", "--progress", config.Remote, $"{commit}:refs/heads/{name}");
        git.Run("update-ref", VariantRef(config.Remote, name), commit);
        log.Ok($"Второй вариант сохранён в ветке {name}.");
    }

    void ResetTo(string commit)
    {
        if (git.Run("status", "--porcelain", "--ignored").Length > 0)
            log.Warn("Несохранённые изменения в личном репозитории будут заменены.");
        git.Run("reset", "--hard", commit);
        git.Run("clean", "-fdx");
    }

    /// <summary>Дата, компьютер и содержимое снимка для показа игроку.</summary>
    public SnapshotInfo Describe(string commit)
    {
        return new SnapshotInfo(git.Run("rev-parse", commit), CommitDate(commit),
            Origin(git.Run("log", "-1", "--format=%s", commit)), ReadSummary(commit)) { Fresh = !SaveSlots(git, commit).Any() };
    }

    public SaveSummary? ReadSummary(string commit)
    {
        return ReadSummary(git, commit);
    }

    /// <summary>То же по отдельным ячейкам сохранения.</summary>
    public IReadOnlyDictionary<string, SaveSummary?> ReadSlots(string commit) =>
        SaveSlots(git, commit).ToDictionary(x => x.File, x => SaveSummary.TryParse(git.TryRun("cat-file", "blob", x.Blob)));

    public static SaveSummary? ReadSummary(GitClient git, string commit)
    {
        SaveSummary? summary = null;
        foreach (var (_, blob) in SaveSlots(git, commit))
            summary = SaveSummary.Newest(summary, SaveSummary.TryParse(git.TryRun("cat-file", "blob", blob)));
        return summary;
    }

    /// <summary>Файлы снимка с прогрессом игрока и их содержимое в Git.</summary>
    public static IEnumerable<(string File, string Blob)> SaveSlots(GitClient git, string commit) =>
        from line in git.Run("ls-tree", "-z", commit, "remote/").Split('\0')
        let parts = line.Split('\t', 2)
        where parts.Length == 2 && SaveSummary.IsSaveSlot(Path.GetFileName(parts[1]))
        select (parts[1], parts[0].Split(' ')[2]);

    /// <summary>Компьютер из подписи снимка. Чужая подпись показывается целиком.</summary>
    public static string Computer(string message) => CommitLabels().Match(message) is { Success: true } label ? label.Groups[1].Value : message;

    public static SnapshotKind KindOf(string message) =>
        message.EndsWith(RestoreSuffix, StringComparison.Ordinal) ? SnapshotKind.Restore
        : message.EndsWith(NewSuffix, StringComparison.Ordinal) ? SnapshotKind.Start
        : message.EndsWith(EditSuffix, StringComparison.Ordinal) ? SnapshotKind.Edit
        : message.EndsWith(ChosenSuffix, StringComparison.Ordinal) ? SnapshotKind.Chosen
        : SnapshotKind.Game;

    /// <summary>Компьютер и пометка снимка, если она есть.</summary>
    public static string Origin(string message) => Computer(message) + KindOf(message) switch
    {
        SnapshotKind.Restore => ", возврат к прежним сейвам",
        SnapshotKind.Start => ", начало профиля",
        SnapshotKind.Edit => ", деньги и опыт изменены вручную",
        _ => "",
    };

    public static string VariantRef(string remote, string name) => $"refs/remotes/{remote}/{name}";

    /// <summary>Снимки от новых к старым и отложенные варианты, известные с последней сверки.</summary>
    public IReadOnlyList<HistoryItem> History()
    {
        var items = Snapshots().Select((x, i) => x.ToItem(current: i == 0)).ToList();
        var root = VariantRef(config.Remote, "");
        foreach (var name in Lines(git.Run("for-each-ref", "--sort=-committerdate", "--format=%(refname)", root + VariantPrefix)))
        {
            var variant = Records("-1", name)[0];
            items.Add(new(HistoryKind.Variant, name[root.Length..], variant.Date, Origin(variant.Message), false));
        }
        return items;
    }

    /// <summary>Снимки этого компьютера от новых к старым.</summary>
    public IReadOnlyList<SnapshotRecord> Snapshots() => Records(RemoteBranch);

    SnapshotRecord[] Records(params string[] range) =>
        SnapshotRecord.Parse(git.Run(["log", SnapshotRecord.DateFormat, SnapshotRecord.Format, .. range]));

    /// <summary>Снимки, которых не было на сервере при последней сверке.</summary>
    public IReadOnlySet<string> UnsentSnapshots()
    {
        var candidates = Records(RemoteBranch, "--not", $"--remotes={config.Remote}");
        if (candidates.Length == 0 || git.TryRun("rev-parse", "--verify", "--quiet", RemoteRef) is null) return candidates.Select(x => x.Commit).ToHashSet();
        // Сжатие истории заменяет коммиты, но не сами снимки: уже отправленное остаётся отправленным.
        var sent = Records(RemoteRef).Select(x => x.Key).ToHashSet();
        return candidates.TakeWhile(x => !sent.Contains(x.Key)).Select(x => x.Commit).ToHashSet();
    }

    static IEnumerable<string> Lines(string text) => text.Split('\n').Select(x => x.TrimEnd('\r')).Where(x => x.Length > 0);

    public void DeleteVariant(string name)
    {
        if (!name.StartsWith(VariantPrefix, StringComparison.Ordinal)) throw new InvalidOperationException(name);
        try { if (!IsLocal) git.RunNetwork("push", config.Remote, "--delete", "refs/heads/" + name); }
        catch (GitException ex) when (ex.RemoteUnavailable) { throw new LauncherException("Нет связи с сервером, вариант не удалён.", ex); }
        // Ветку могли уже удалить с другого компьютера. Тогда устарела только местная запись о ней.
        catch (GitException) when (git.RunNetwork("ls-remote", "--heads", config.Remote, "refs/heads/" + name).Length == 0) { }
        git.TryRun("update-ref", "-d", VariantRef(config.Remote, name));
    }

    /// <summary>
    /// Снимок, поверх которого можно записать выбранные сейвы. Загружает историю сервера, но текущие сейвы не меняет:
    /// до готовности нового снимка остаётся то, что было.
    /// </summary>
    /// <returns>null, если связи нет: тогда основой служит текущий снимок, а сервер узнает о нём позже.</returns>
    public string? FindBase()
    {
        if (IsLocal) return git.Run("rev-parse", "HEAD");
        ui.Progress(LauncherStep.Sync);
        // До загрузки: после неё видно не то, что отправлено отсюда, а то, что есть на сервере.
        UpdateOfflineMark();
        try
        {
            var (local, server) = Fetch();
            return git.TryRun("merge-base", "--is-ancestor", server, local) is null ? server : local;
        }
        catch (GitException ex) when (ex.RemoteUnavailable)
        {
            log.Warn("Не удалось связаться с сервером.");
            return null;
        }
    }

    /// <summary>
    /// Делает содержимое снимка новым снимком поверх <paramref name="root"/>: более новые сейвы остаются в истории,
    /// а другой компьютер получит возврат как обычные новые сейвы.
    /// </summary>
    /// <returns>true, если снимок уже на сервере.</returns>
    public bool Restore(string commit, string? root)
    {
        if (git.TryRun("cat-file", "-e", commit + "^{commit}") is null)
            throw new LauncherException(root is null
                ? "Этот снимок есть только на сервере, а связи с ним нет."
                : "Этого снимка на сервере уже нет. Посмотри обновлённый список и выбери снова.");
        return Replace(Tree(commit), root, RestoreSuffix);
    }

    /// <summary>То же для папки с сейвами. Рабочие файлы не меняются, пока снимок не готов целиком.</summary>
    public bool RestoreFolder(string saves, string? root, bool edited = false)
    {
        var folder = Path.GetDirectoryName(saves)!;
        var temporary = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = Path.Combine(folder, "index"), ["GIT_WORK_TREE"] = folder };
        git.RunWith(temporary, "read-tree", root ?? "HEAD");
        git.RunWith(temporary, "add", "-A", "-f", "--", Path.GetFileName(saves));
        return Replace(git.RunWith(temporary, "write-tree"), root, edited ? EditSuffix : RestoreSuffix);
    }

    bool Replace(string tree, string? root, string suffix)
    {
        if (git.Run("ls-tree", "--name-only", tree, "remote/").Length == 0) throw new LauncherException("В этом варианте нет сейвов.");
        var local = git.Run("rev-parse", "HEAD");
        var parent = root ?? local;
        if (parent == local && tree == Tree(local)) throw new LauncherException("Эти сейвы и так текущие.");

        // Неотправленное не входит в историю сервера и без этого пропало бы.
        if (parent != local && HasOfflineMark() && Tree(local) != Tree(parent)) Backup(local, config.ComputerName);
        // Последний снимок сервера уже готов, повторять его незачем.
        var same = tree == Tree(parent);
        ResetTo(same ? parent : git.Run("commit-tree", tree, "-p", parent, "-m", CommitMessage(suffix)));
        log.Ok(suffix == EditSuffix ? "Деньги и опыт изменены." : "Выбранные сейвы возвращены.");
        if (IsLocal) return true;
        if (root is not null)
        {
            ui.Progress(LauncherStep.Upload);
            try
            {
                if (!same) git.RunNetwork("push", "--progress", config.Remote, $"{RemoteBranch}:{RemoteBranch}");
                ClearOfflineMark();
                return true;
            }
            catch (GitException ex) when (ex.RemoteUnavailable) { log.Warn("Связь пропала."); }
        }
        UpdateOfflineMark();
        log.Info("Сейвы отправятся при следующем запуске с интернетом.");
        return false;
    }

    public bool HasSameSaves(string commit) => Tree(commit) == Tree("HEAD");

    /// <summary>Содержимое текущего снимка: меняется, только если изменились сами сейвы.</summary>
    public string CurrentTree => Tree("HEAD");

    /// <summary>
    /// Сравнивает личный репозиторий с сервером, ничего не загружая. Переписанная история выглядит
    /// как более новая, даже если сейвы в ней те же.
    /// </summary>
    /// <param name="names">Последняя запись с именами профилей: приходит тем же ответом.</param>
    public (ServerState State, string? Head) CompareWithServer(out string? names)
    {
        names = null;
        if (IsLocal) return (ServerState.Local, null);
        ServerHeads heads;
        try { heads = ServerHeads.Read(git, config, all: false); }
        catch (GitException) { return (ServerState.Unavailable, null); }
        names = heads.Names;
        return CompareWith(heads);
    }

    /// <summary>То же для уже полученного ответа сервера. Профиль может быть не выбран.</summary>
    public (ServerState State, string? Head) CompareWith(ServerHeads heads)
    {
        if (!heads.Profiles.TryGetValue(config.ProfileId, out var server))
            return (IsMain ? ServerState.Unavailable : ServerState.Removed, null);
        if (server == git.Run("rev-parse", RemoteBranch)) return (ServerState.Synchronized, server);
        if (git.TryRun("merge-base", "--is-ancestor", server, RemoteBranch) is not null) return (ServerState.Unsent, server);
        return (UnsentSnapshots().Count > 0 ? ServerState.Diverged : ServerState.NewerOnServer, server);
    }

    /// <summary>Есть ли сейвы, которых ещё нет на сервере.</summary>
    public bool HasUnsentWork() => git.Run("status", "--porcelain").Length > 0 ||
        !IsLocal && (HasOfflineMark() || UnsentSnapshots().Count > 0);

    public string ServerAddress() => git.Run("remote", "get-url", config.Remote);

    /// <summary>Содержимое снимка.</summary>
    public string TreeOf(string commit) => Tree(commit);

    string Tree(string commit) => git.Run("rev-parse", $"{commit}^{{tree}}");

    string CommitDate(string commit, string format = "%d.%m.%Y %H:%M") =>
        git.Run("log", "-1", $"--date=format:{format}", "--format=%cd", commit);

    /// <summary>Репозиторий выделен только под сейвы, поэтому в снимок попадает всё.</summary>
    public void CommitAll(string suffix = "")
    {
        git.Run("add", "-A");
        git.Run("commit", "-m", CommitMessage(suffix));
    }

    string CommitMessage(string suffix) =>
        $"{config.CommitMessage} [{config.ComputerName}] [{Environment.UserName}] [{DateTime.Now:yyyy-MM-dd_HH-mm-ss}] {suffix}".TrimEnd();

    bool HasOfflineMark() => git.Run("for-each-ref", "--format=%(objectname)", OfflineRef).Length > 0;

    /// <summary>Вызывать до fetch, пока ссылка на сервер ещё показывает отправленное.</summary>
    public void UpdateOfflineMark()
    {
        if (UnsentSnapshots().Count > 0)
            git.Run("update-ref", OfflineRef, RemoteBranch);
    }

    void ClearOfflineMark()
    {
        if (HasOfflineMark()) git.Run("update-ref", "-d", OfflineRef);
    }

    /// <summary>Записывает сыгранные сейвы новым снимком и отправляет их.</summary>
    public void Save(string source, bool offlineSession, string suffix = "")
    {
        ui.Progress(LauncherStep.Save);
        files.Mirror(source, Saves);
        if (FileTree.HasSaves(Saves)) File.Delete(Path.Combine(Saves, NewGameFile));
        var changed = git.Run("status", "--porcelain").Length > 0;
        if (changed)
        {
            CommitAll(suffix);
        }
        else
        {
            log.Ok("Изменений сохранений нет.");
        }

        if (IsLocal)
        {
            if (!changed) return;
            log.Ok("Сейвы сохранены на этом компьютере.");
            CompactHistory(git.Run("rev-parse", "HEAD"));
            return;
        }
        if (offlineSession)
        {
            // Состояние сервера при запуске игры было неизвестно, нужна полная синхронизация.
            UpdateOfflineMark();
            if (!HasOfflineMark()) return;
            if (Sync(beforeGame: false) == SyncResult.Offline)
            {
                log.Ok("Сейвы сохранены локально и будут отправлены при следующем запуске с интернетом.");
                return;
            }
        }
        else
        {
            if (!changed) return;
            ui.Progress(LauncherStep.Upload);
            try
            {
                try { git.RunNetwork("push", "--progress", config.Remote, $"{RemoteBranch}:{RemoteBranch}"); }
                catch (GitException ex) when (!ex.RemoteUnavailable && IsMain)
                {
                    // Пока шла игра, на другом компьютере первый профиль могли перенести в свою ветку.
                    var (_, server) = Fetch();
                    if (IsMain || git.TryRun("merge-base", "--is-ancestor", server, "HEAD") is null) throw;
                    git.RunNetwork("push", "--progress", config.Remote, $"{RemoteBranch}:{RemoteBranch}");
                }
            }
            catch (GitException ex) when (ex.RemoteUnavailable)
            {
                UpdateOfflineMark();
                log.Warn("Связь пропала. Сейвы сохранены локально и будут отправлены при следующем запуске с интернетом.");
                return;
            }
        }

        var head = git.Run("rev-parse", "HEAD");
        log.Ok($"Личные сохранения синхронизированы: {head}");
        try
        {
            CompactHistory(head);
        }
        catch (GitException ex) when (ex.RemoteUnavailable)
        {
            log.Warn("Связь пропала, сжатие истории отложено.");
        }
    }

    /// <summary>Общие правила сжатия профиля: известные здесь или свежие с сервера. null — у профиля их нет.</summary>
    public Func<bool, SnapshotLimits?>? SharedLimits { get; set; }

    SnapshotLimits ReadLimits(bool fresh) =>
        SharedLimits?.Invoke(fresh) ?? new(config.Compact, config.MaxSnapshots, config.MinSnapshots);

    bool NeedsCompaction(SnapshotLimits limits, int count)
    {
        if (limits.Compact && count >= limits.Max) return true;
        log.Info(limits.Compact ? $"Сжатие не нужно: снимков {count} из {limits.Max}." : "Сжатие истории отключено.");
        return false;
    }

    void CompactHistory(string expectedHead)
    {
        var count = int.Parse(git.Run("rev-list", "--count", "HEAD"));
        if (!NeedsCompaction(ReadLimits(fresh: false), count)) return;
        // Снимки не вернуть, поэтому перед сжатием правила сверяются с сервером: их могли изменить на другом компьютере.
        SnapshotLimits limits;
        try { limits = ReadLimits(fresh: true); }
        catch (Exception ex) when (ex is LauncherException or GitException or IOException or UnauthorizedAccessException)
        {
            log.Warn($"Сжатие истории отложено: не удалось проверить настройки профиля. {ex.Message}");
            return;
        }
        if (!NeedsCompaction(limits, count)) return;
        if (git.Run("status", "--porcelain").Length > 0)
            throw new LauncherException("Сжатие отменено: в репозитории есть незаписанные изменения.");

        ui.Progress(LauncherStep.Compact);
        var kept = git.Run("rev-list", $"--max-count={limits.Min}", "--reverse", "HEAD")
            .Split('\n').Select(x => x.Trim()).Where(x => Sha().IsMatch(x)).ToArray();
        if (kept.Length != limits.Min)
            throw new LauncherException($"Сжатие отменено: ожидалось снимков {limits.Min}, получено {kept.Length}.");

        string? parent = null;
        for (var i = 0; i < kept.Length; i++)
        {
            string[] link = parent is null ? [] : ["-p", parent];
            // Дата и подпись снимка остаются прежними: по ним игрок узнаёт свои сейвы.
            var date = git.Run("log", "-1", "--format=%cI", kept[i]);
            var times = new Dictionary<string, string> { ["GIT_AUTHOR_DATE"] = date, ["GIT_COMMITTER_DATE"] = date };
            parent = git.RunWith(times, ["commit-tree", Tree(kept[i]), "-m", git.Run("log", "-1", "--format=%s", kept[i]), .. link]);
        }

        var temporary = $"refs/srunner/compact/{Guid.NewGuid():N}";
        git.Run("update-ref", temporary, parent!);
        try
        {
            if (!IsLocal) git.RunNetwork("push", "--progress", $"--force-with-lease={RemoteBranch}:{expectedHead}",
                config.Remote, $"{parent}:{RemoteBranch}");
            git.Run("update-ref", RemoteBranch, parent!, expectedHead);
            git.Run("reset", "--hard", parent!);
        }
        finally
        {
            git.TryRun("update-ref", "-d", temporary);
        }

        var before = FileTree.Size(GitFolder);
        log.Info($"Очистка Git началась, не закрывай приложение. Размер .git: {FileTree.FormatBytes(before)}.");
        var watch = Stopwatch.StartNew();
        git.Run("reflog", "expire", "--expire=now", "--all");
        string[] thorough = config.Cleanup == CleanupMode.Full ? ["--aggressive"] : [];
        git.Run(["gc", "--quiet", "--prune=now", .. thorough]);
        log.Info($"Очистка завершена за {watch.Elapsed.TotalSeconds:0.0} сек.: " +
            $"{FileTree.FormatBytes(before)} -> {FileTree.FormatBytes(FileTree.Size(GitFolder))}.");
        log.Ok($"История сокращена, снимков: {limits.Min}.");
    }

    [GeneratedRegex("^([0-9a-f]{40}|[0-9a-f]{64})$")]
    private static partial Regex Sha();

    /// <summary>Подпись вида «сообщение [компьютер] [пользователь] [время]», общая со скриптом.</summary>
    [GeneratedRegex(@"\[([^\]]+)\] \[[^\]]*\] \[\d{4}-\d\d-\d\d_[\d-]+\]")]
    private static partial Regex CommitLabels();

    [GeneratedRegex("[^A-Za-z0-9_-]")]
    private static partial Regex UnsafeName();
}
