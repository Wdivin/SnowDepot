using System.Diagnostics;
using System.Text.RegularExpressions;

namespace SnowDepot;

enum SyncResult { Equal, LocalAhead, RemoteAhead, Diverged, RemoteChosen, OfflineChosen, Offline }

/// <summary>Личный репозиторий сохранений: проверка, синхронизация, запись снимков и сжатие истории.</summary>
sealed partial class SaveRepository
{
    /// <summary>Отмечает локальные коммиты, сделанные без связи и ещё не отправленные. Общая со скриптом.</summary>
    const string OfflineRef = "refs/srunner/offline";

    /// <summary>Ветки с вариантами, которые не выбрали при конфликте.</summary>
    const string VariantPrefix = "backup/";

    /// <summary>Пометка снимка, сделанного возвратом к прежним сейвам.</summary>
    const string RestoreSuffix = "[restore]";

    /// <summary>Пометка снимка, в котором деньги и опыт изменил сам игрок.</summary>
    const string EditSuffix = "[edit]";

    readonly LauncherConfig config;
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
    public string Copies => config.Backups;
    string GitFolder => Path.Combine(Root, ".git");
    string RemoteRef => $"refs/remotes/{config.Remote}/{config.Branch}";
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
        if (!git.Run("remote").Split('\n').Any(x => x.Trim() == config.Remote))
            throw new LauncherException($"В репозитории нет remote '{config.Remote}'.");
        if (checkServer)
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
        var name = config.UserName ?? git.TryRun("config", "--get", "user.name");
        var email = config.UserEmail ?? git.TryRun("config", "--get", "user.email");
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(email))
            throw new LauncherException("Не указаны имя и email для Git ни в настройках, ни в самом Git.");
        log.Ok("Имя и email для Git указаны.");
    }

    public void ApplyGitConfig()
    {
        // Сейвы — непрозрачные байты, а Git for Windows по умолчанию меняет переводы строк.
        git.Run("config", "core.autocrlf", "false");
        if (config.UserName is not null) git.Run("config", "user.name", config.UserName);
        if (config.UserEmail is not null) git.Run("config", "user.email", config.UserEmail);
    }

    public void ValidateSnapshot()
    {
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
    public SyncResult Sync(bool beforeGame)
    {
        ui.Progress(LauncherStep.Sync);
        try
        {
            var result = SyncWithServer(beforeGame);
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

    SyncResult SyncWithServer(bool beforeGame)
    {
        git.RunNetwork("fetch", "--progress", "--no-auto-maintenance", "--prune", config.Remote,
            $"+{RemoteBranch}:{RemoteRef}", $"+refs/heads/{VariantPrefix}*:{VariantRef(config.Remote, VariantPrefix)}*");
        RequireBranch();
        var local = git.Run("rev-parse", "HEAD");
        var server = git.Run("rev-parse", RemoteRef);
        log.Info($"Локальный снимок: {local}; на сервере: {server}.");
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
        var commit = git.Run("commit-tree", $"{local}^{{tree}}", "-p", server, "-m", CommitMessage("[offline]"));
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
            Origin(git.Run("log", "-1", "--format=%s", commit)), ReadSummary(commit));
    }

    public SaveSummary? ReadSummary(string commit)
    {
        SaveSummary? summary = null;
        foreach (var file in git.Run("ls-tree", "--name-only", "-z", commit, "remote/").Split('\0'))
        {
            if (!SaveSummary.IsSaveSlot(Path.GetFileName(file))) continue;
            summary = SaveSummary.Newest(summary, SaveSummary.TryParse(git.TryRun("show", $"{commit}:{file}")));
        }
        return summary;
    }

    /// <summary>Компьютер из подписи снимка. Чужая подпись показывается целиком.</summary>
    static string Origin(string message)
    {
        var computer = CommitLabels().Match(message);
        var origin = computer.Success ? computer.Groups[1].Value : message;
        return message.EndsWith(RestoreSuffix, StringComparison.Ordinal) ? origin + ", возврат к прежним сейвам"
            : message.EndsWith(EditSuffix, StringComparison.Ordinal) ? origin + ", деньги и опыт изменены вручную"
            : origin;
    }

    public static string VariantRef(string remote, string name) => $"refs/remotes/{remote}/{name}";

    /// <summary>Снимки от новых к старым и отложенные варианты, известные с последней сверки.</summary>
    public IReadOnlyList<HistoryItem> History()
    {
        const string format = "%H%x1f%cd%x1f%s";
        const string date = "--date=format:%d.%m.%Y %H:%M";
        var items = new List<HistoryItem>();
        foreach (var line in Lines(git.Run("log", date, "--format=" + format, "HEAD")))
        {
            var parts = line.Split('\x1f', 3);
            items.Add(new(HistoryKind.Snapshot, parts[0], parts[1], Origin(parts[2]), items.Count == 0));
        }
        var root = VariantRef(config.Remote, "");
        foreach (var name in Lines(git.Run("for-each-ref", "--sort=-committerdate", "--format=%(refname)", root + VariantPrefix)))
        {
            var parts = git.Run("log", "-1", date, "--format=" + format, name).Split('\x1f', 3);
            items.Add(new(HistoryKind.Variant, name[root.Length..], parts[1], Origin(parts[2]), false));
        }
        return items;
    }

    static IEnumerable<string> Lines(string text) => text.Split('\n').Select(x => x.TrimEnd('\r')).Where(x => x.Length > 0);

    public void DeleteVariant(string name)
    {
        if (!name.StartsWith(VariantPrefix, StringComparison.Ordinal)) throw new InvalidOperationException(name);
        try { git.RunNetwork("push", config.Remote, "--delete", "refs/heads/" + name); }
        catch (GitException ex) when (ex.RemoteUnavailable) { throw new LauncherException("Нет связи с сервером, вариант не удалён.", ex); }
        // Ветку могли уже удалить с другого компьютера. Тогда устарела только местная запись о ней.
        catch (GitException) when (git.RunNetwork("ls-remote", "--heads", config.Remote, "refs/heads/" + name).Length == 0) { }
        git.TryRun("update-ref", "-d", VariantRef(config.Remote, name));
    }

    /// <summary>
    /// Возвращает содержимое снимка новым снимком поверх истории: текущие сейвы остаются в ней,
    /// а другой компьютер получит возврат как обычные новые сейвы.
    /// </summary>
    /// <returns>true, если снимок уже на сервере.</returns>
    public bool Restore(string commit, bool offline) => Replace(Tree(commit), offline, RestoreSuffix);

    /// <summary>То же для папки с сейвами. Рабочие файлы не меняются, пока снимок не готов целиком.</summary>
    public bool RestoreFolder(string saves, bool offline, bool edited = false)
    {
        var root = Path.GetDirectoryName(saves)!;
        var temporary = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = Path.Combine(root, "index"), ["GIT_WORK_TREE"] = root };
        git.RunWith(temporary, "read-tree", "HEAD");
        git.RunWith(temporary, "add", "-A", "-f", "--", Path.GetFileName(saves));
        return Replace(git.RunWith(temporary, "write-tree"), offline, edited ? EditSuffix : RestoreSuffix);
    }

    bool Replace(string tree, bool offline, string suffix)
    {
        if (git.Run("ls-tree", "--name-only", tree, "remote/").Length == 0) throw new LauncherException("В этом варианте нет сейвов.");
        if (tree == Tree("HEAD")) throw new LauncherException("Эти сейвы и так текущие.");
        var commit = git.Run("commit-tree", tree, "-p", "HEAD", "-m", CommitMessage(suffix));
        ResetTo(commit);
        log.Ok(suffix == EditSuffix ? "Деньги и опыт изменены." : "Выбранные сейвы возвращены.");
        if (!offline)
        {
            ui.Progress(LauncherStep.Upload);
            try
            {
                git.RunNetwork("push", "--progress", config.Remote, $"{RemoteBranch}:{RemoteBranch}");
                return true;
            }
            catch (GitException ex) when (ex.RemoteUnavailable) { log.Warn("Связь пропала."); }
        }
        UpdateOfflineMark();
        log.Info("Сейвы отправятся при следующем запуске с интернетом.");
        return false;
    }

    /// <summary>Содержимое текущего снимка: меняется, только если изменились сами сейвы.</summary>
    public string CurrentTree => Tree("HEAD");

    /// <summary>Сравнивает личный репозиторий с сервером, ничего не загружая.</summary>
    public ServerState CompareWithServer()
    {
        string server;
        try
        {
            server = git.RunNetwork("ls-remote", "--exit-code", "--heads", config.Remote, RemoteBranch).Split('\t')[0];
        }
        catch (GitException) { return ServerState.Unavailable; }
        if (server == git.Run("rev-parse", "HEAD")) return ServerState.Synchronized;
        return git.TryRun("merge-base", "--is-ancestor", server, "HEAD") is null ? ServerState.NewerOnServer : ServerState.Unsent;
    }

    /// <summary>Есть ли сейвы, которых ещё нет на сервере.</summary>
    public bool HasUnsentWork() => HasOfflineMark() || git.Run("status", "--porcelain").Length > 0 ||
        git.Run("rev-list", "--count", "HEAD", "--not", $"--remotes={config.Remote}") != "0";

    public string ServerAddress() => git.Run("remote", "get-url", config.Remote);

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
    void UpdateOfflineMark()
    {
        if (git.Run("rev-list", "--count", "HEAD", "--not", $"--remotes={config.Remote}") != "0")
            git.Run("update-ref", OfflineRef, "HEAD");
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
        var changed = git.Run("status", "--porcelain").Length > 0;
        if (changed)
        {
            CommitAll(suffix);
        }
        else
        {
            log.Ok("Изменений сохранений нет.");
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
                git.RunNetwork("push", "--progress", config.Remote, $"{RemoteBranch}:{RemoteBranch}");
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

    void CompactHistory(string expectedServerHead)
    {
        if (!config.Compact)
        {
            log.Info("Сжатие истории отключено.");
            return;
        }
        var count = int.Parse(git.Run("rev-list", "--count", "HEAD"));
        if (count < config.MaxSnapshots)
        {
            log.Info($"Сжатие не нужно: снимков {count} из {config.MaxSnapshots}.");
            return;
        }
        if (git.Run("status", "--porcelain").Length > 0)
            throw new LauncherException("Сжатие отменено: в репозитории есть незаписанные изменения.");

        ui.Progress(LauncherStep.Compact);
        var kept = git.Run("rev-list", $"--max-count={config.MinSnapshots}", "--reverse", "HEAD")
            .Split('\n').Select(x => x.Trim()).Where(x => Sha().IsMatch(x)).ToArray();
        if (kept.Length != config.MinSnapshots)
            throw new LauncherException($"Сжатие отменено: ожидалось снимков {config.MinSnapshots}, получено {kept.Length}.");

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
            git.RunNetwork("push", "--progress", $"--force-with-lease={RemoteBranch}:{expectedServerHead}",
                config.Remote, $"{parent}:{RemoteBranch}");
            git.Run("update-ref", RemoteBranch, parent!, expectedServerHead);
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
        log.Ok($"История сокращена, снимков: {config.MinSnapshots}.");
    }

    [GeneratedRegex("^([0-9a-f]{40}|[0-9a-f]{64})$")]
    private static partial Regex Sha();

    /// <summary>Подпись вида «сообщение [компьютер] [пользователь] [время]», общая со скриптом.</summary>
    [GeneratedRegex(@"\[([^\]]+)\] \[[^\]]*\] \[\d{4}-\d\d-\d\d_[\d-]+\]")]
    private static partial Regex CommitLabels();

    [GeneratedRegex("[^A-Za-z0-9_-]")]
    private static partial Regex UnsafeName();
}
