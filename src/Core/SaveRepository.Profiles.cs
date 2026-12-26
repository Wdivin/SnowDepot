namespace SnowDepot;

/// <summary>Профиль удалили на другом компьютере. Здесь его сейвы ещё есть.</summary>
sealed class ProfileRemovedException(Exception inner) : LauncherException(
    "Этого профиля на сервере больше нет: его удалили на другом компьютере. Здесь его сейвы целы. " +
    "Нажми «Вернуть на сервер» или выбери другой профиль.", inner);

/// <summary>Ветки профилей на сервере и последние снимки в них.</summary>
/// <param name="Profiles">Номер профиля и его последний снимок.</param>
/// <param name="Names">Последняя запись с именами профилей. null — имён ещё не давали.</param>
sealed record ServerHeads(IReadOnlyDictionary<string, string> Profiles, string? Names)
{
    /// <param name="git">Личный репозиторий.</param>
    /// <param name="config">Выбранный профиль.</param>
    /// <param name="all">true — все профили, false — только выбранный.</param>
    public static ServerHeads Read(GitClient git, LauncherConfig config, bool all)
    {
        const string root = "refs/heads/";
        string[] wanted = all ? [root + config.MainBranch, root + LauncherConfig.ProfilePrefix + "*"] : [root + config.Branch];
        var profiles = new Dictionary<string, string>();
        string? names = null;
        foreach (var line in git.RunNetwork(["ls-remote", "--heads", config.Remote, root + ProfileNames.Branch, .. wanted]).Split('\n'))
        {
            var parts = line.Trim().Split('\t');
            if (parts.Length != 2 || !parts[1].StartsWith(root, StringComparison.Ordinal)) continue;
            var branch = parts[1][root.Length..];
            if (branch == ProfileNames.Branch) names = parts[0];
            else if (branch == config.MainBranch) profiles[LauncherConfig.MainProfile] = parts[0];
            else if (LauncherConfig.IsProfileBranch(branch)) profiles[branch[LauncherConfig.ProfilePrefix.Length..]] = parts[0];
        }
        return new(profiles, names);
    }
}

/// <summary>Смена профиля: ветка и рабочие файлы меняются вместе.</summary>
sealed partial class SaveRepository
{
    /// <summary>Есть, пока профиль меняется. Прерванная смена заканчивается при следующем открытии репозитория.</summary>
    public const string SwitchFile = "snowdepot-switch";

    /// <summary>Лежит в папке сейвов профиля, в котором ещё не играли: пустую папку Git не хранит.</summary>
    public const string NewGameFile = "snowdepot-new-game";

    public bool HasBranch => git.TryRun("rev-parse", "--verify", "--quiet", RemoteBranch) is not null;

    /// <summary>Номера профилей, которые есть на этом компьютере.</summary>
    public IReadOnlyList<string> LocalProfiles() =>
    [
        .. HasMain() ? new[] { LauncherConfig.MainProfile } : [],
        .. Lines(git.Run("for-each-ref", "--format=%(refname:strip=2)", "refs/heads/" + LauncherConfig.ProfilePrefix))
            .Where(LauncherConfig.IsProfileBranch).Select(x => x[LauncherConfig.ProfilePrefix.Length..]),
    ];

    /// <summary>Первый профиль на этом компьютере ещё в main.</summary>
    public bool HasMain() => git.TryRun("rev-parse", "--verify", "--quiet", "refs/heads/" + config.MainBranch) is not null;

    /// <summary>Приводит рабочие файлы к профилю из настроек. Чужую ветку не трогает: о ней сообщит проверка.</summary>
    public void SelectProfile()
    {
        if (!Directory.Exists(GitFolder)) return;
        var marker = Path.Combine(GitFolder, SwitchFile);
        var current = git.Run("rev-parse", "--abbrev-ref", "HEAD");
        if (!File.Exists(marker) && (current == config.Branch || current != config.MainBranch && !LauncherConfig.IsProfileBranch(current))) return;
        if (!HasBranch) throw new LauncherException("Сейвов этого профиля на компьютере нет.");

        log.Info($"Меняю профиль: {current} -> {config.Branch}.");
        if (git.Run("status", "--porcelain", "--ignored").Length > 0)
            log.Warn("Несохранённые изменения в личном репозитории будут заменены.");
        AtomicFile.Write(marker, "ref: " + RemoteBranch);
        git.Run("config", "core.autocrlf", "false");
        git.Run("switch", "--quiet", "--discard-changes", "--no-guess", config.Branch);
        git.Run("clean", "-fdx");
        File.Delete(marker);
    }

    /// <summary>Загружает профиль, которого на этом компьютере ещё нет.</summary>
    public void Download()
    {
        FetchLatest();
        git.Run("update-ref", RemoteBranch, RemoteRef);
    }

    /// <summary>Загружает последние сейвы профиля, не меняя здешних.</summary>
    public void FetchLatest()
    {
        try { git.RunNetwork("fetch", "--progress", "--no-auto-maintenance", config.Remote, $"+{RemoteBranch}:{RemoteRef}"); }
        catch (GitException ex) when (ex.RemoteUnavailable) { throw new LauncherException("Нет связи с сервером, а сейвы этого профиля есть только там.", ex); }
        catch (GitException ex) { throw new LauncherException("Не удалось загрузить профиль: возможно, его только что удалили на другом компьютере. Подробности в журнале.", ex); }
    }

    /// <summary>Первый снимок нового профиля с сейвами из готового снимка. История прежнего профиля в него не попадает.</summary>
    public string StartFrom(string commit)
    {
        if (git.TryRun("cat-file", "-e", commit + "^{commit}") is null) FindBase();
        if (git.TryRun("rev-parse", "--verify", "--quiet", commit + ":remote") is not { } saves)
            throw new LauncherException("Этот снимок есть только на сервере, а загрузить его не удалось.");
        return InTemporaryIndex(index =>
        {
            git.RunWith(index, "read-tree", "--prefix=remote/", saves);
            return FirstCommit(git.RunWith(index, "write-tree"));
        });
    }

    /// <summary>То же для папки remote с сейвами.</summary>
    public string StartFromFolder(string saves)
    {
        var folder = Path.GetDirectoryName(saves)!;
        var temporary = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = Path.Combine(folder, "index"), ["GIT_WORK_TREE"] = folder };
        git.RunWith(temporary, "add", "-A", "-f", "--", Path.GetFileName(saves));
        return FirstCommit(git.RunWith(temporary, "write-tree"));
    }

    string FirstCommit(string tree) => git.Run("commit-tree", tree, "-m", CommitMessage(NewSuffix));

    T InTemporaryIndex<T>(Func<Dictionary<string, string>, T> action)
    {
        var index = Path.Combine(GitFolder, $"snowdepot-index-{Guid.NewGuid():N}");
        try { return action(new() { ["GIT_INDEX_FILE"] = index }); }
        finally { File.Delete(index); }
    }

    /// <summary>Записывает файлы снимка в папку, не меняя рабочих файлов. Папка remote окажется внутри.</summary>
    public void Extract(string commit, string folder)
    {
        Directory.CreateDirectory(folder);
        InTemporaryIndex(index =>
        {
            index["GIT_WORK_TREE"] = folder;
            git.RunWith(index, "read-tree", commit);
            return git.RunWith(index, "checkout-index", "--all", "--force");
        });
    }

    /// <summary>Разные сейвы профиля: здешние и последние известные с сервера.</summary>
    public IReadOnlyList<string> LatestSaves() => [.. new[] { RemoteBranch, RemoteRef }
        .Select(x => git.TryRun("rev-parse", "--verify", "--quiet", x)).OfType<string>().DistinctBy(Tree)];

    /// <summary>Убирает профиль с этого компьютера. На сервере его к этому времени уже нет.</summary>
    public void Forget()
    {
        if (IsMain) throw new InvalidOperationException();
        foreach (var name in Lines(git.Run("for-each-ref", "--format=%(refname)", RemoteBranch, RemoteRef, OfflineRef, VariantRef(config.Remote, VariantPrefix))))
            git.Run("update-ref", "-d", name);
    }

    /// <summary>Отложенные варианты этого профиля на сервере.</summary>
    public IReadOnlyList<string> ServerVariants() =>
        [.. Lines(git.RunNetwork("ls-remote", "--heads", config.Remote, $"refs/heads/{VariantPrefix}*")).Select(x => x.Split('\t')[1])];
}
