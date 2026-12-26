namespace SnowDepot;

/// <summary>
/// Перенос первого профиля из ветки main в свою. На сервере его делает один компьютер, остальные переименовывают
/// ветку у себя. Сейвы и рабочие файлы при этом не меняются.
/// </summary>
sealed partial class SaveRepository
{
    /// <summary>Сюда на этом компьютере перешёл первый профиль.</summary>
    const string FirstKey = "snowdepot.first";

    public const string Readme = """
        # Сейвы SnowRunner

        Здесь [SnowDepot](https://github.com/Wdivin/SnowDepot) хранит сохранения игры и их историю.

        Эта ветка только для описания, сейвы лежат в других:

        - `profile/…` — по одной ветке на каждый игровой профиль;
        - `profile-backup/…` — варианты сейвов, которые не выбрали при расхождении;
        - `snowdepot/profiles` — имена профилей.

        Не меняй и не удаляй ветки вручную: выбирать, переименовывать и удалять профили нужно в программе.

        Чтобы играть на другом компьютере, установи там SnowDepot и укажи адрес этого репозитория.
        """;

    /// <summary>Настройки с веткой профиля, который открыт сейчас. После переноса она отличается от исходной.</summary>
    public LauncherConfig Config => config;

    /// <summary>Снимок с одним README для ветки main.</summary>
    public string ReadmeCommit()
    {
        var folder = Path.Combine(GitFolder, $"snowdepot-readme-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, "README.md"), Readme.ReplaceLineEndings("\n") + "\n");
            var temporary = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = Path.Combine(folder, "index"), ["GIT_WORK_TREE"] = folder };
            git.RunWith(temporary, "add", "-f", "--", "README.md");
            return git.Run("commit-tree", git.RunWith(temporary, "write-tree"), "-m", "SnowDepot: описание");
        }
        finally { FileTree.Delete(folder); }
    }

    /// <summary>Загружает первый профиль и его отложенные варианты, чтобы отправить их под новыми именами.</summary>
    public (string Head, IReadOnlyDictionary<string, string> Variants) FetchFirst()
    {
        if (!IsMain) throw new InvalidOperationException();
        // До загрузки: после неё не видно, что отправлено отсюда.
        UpdateOfflineMark();
        var before = git.TryRun("rev-parse", "--verify", "--quiet", RemoteRef);
        git.RunNetwork("fetch", "--progress", "--no-auto-maintenance", "--prune", config.Remote,
            $"+{RemoteBranch}:{RemoteRef}", $"+refs/heads/{VariantPrefix}*:{VariantRef(config.Remote, VariantPrefix)}*");
        RequireSaves(before);
        var variants = Lines(git.Run("for-each-ref", "--format=%(refname:strip=3) %(objectname)", VariantRef(config.Remote, VariantPrefix)))
            .Select(x => x.Split(' ')).ToDictionary(x => x[0][VariantPrefix.Length..], x => x[1]);
        return (git.Run("rev-parse", RemoteRef), variants);
    }

    /// <summary>В main может оказаться только описание. Принять его за более новые сейвы нельзя.</summary>
    /// <param name="before">Что было известно о сервере до загрузки.</param>
    void RequireSaves(string? before)
    {
        if (!IsMain || HasSavesFolder(RemoteRef)) return;
        // Иначе уже отправленное выглядело бы неотправленным.
        if (before is not null) git.Run("update-ref", RemoteRef, before);
        throw new MainMovedException();
    }

    bool HasSavesFolder(string commit) => git.TryRun("rev-parse", "--verify", "--quiet", commit + ":remote") is not null;

    /// <summary>Переключает этот компьютер, если первый профиль уже не в main.</summary>
    /// <param name="known">Номер профиля, если он уже известен: тогда связь не нужна.</param>
    public void FollowIfMoved(string? known)
    {
        var main = new SaveRepository(config.ForProfile(LauncherConfig.MainProfile), log, ui);
        if (!main.HasBranch) return;
        if (main.HasSavesFolder(main.RemoteBranch))
        {
            if (known is not null) Adopt(known);
            return;
        }
        // Прежняя версия программы приняла описание из main за более новые сейвы. Настоящие лежат на сервере.
        try { FollowFirst(); }
        catch (GitException ex) when (ex.RemoteUnavailable)
        {
            throw new LauncherException("Сейвы перенесли в отдельную ветку, и этому компьютеру нужно загрузить их с сервера, а связи с ним нет.", ex);
        }
    }

    /// <summary>Спрашивает сервер, куда перешёл первый профиль, и переименовывает ветку здесь.</summary>
    public void FollowFirst()
    {
        git.RunNetwork("fetch", "--no-tags", "--refmap=", "--no-auto-maintenance", config.Remote, "refs/heads/" + ProfileNames.Branch);
        var id = ProfileNames.Parse(git.Run("cat-file", "blob", "FETCH_HEAD:" + ProfileNames.FileName)).First;
        if (id is null) throw new MainMovedException();
        Adopt(id);
    }

    /// <summary>
    /// Переименовывает на этом компьютере ветку первого профиля. Связь не нужна, неотправленное остаётся неотправленным.
    /// Имя ветки меняется последним, поэтому прерванный перенос просто повторится.
    /// </summary>
    public void Adopt(string id)
    {
        var target = config.ForProfile(id);
        var main = new SaveRepository(config.ForProfile(LauncherConfig.MainProfile), log, ui);
        if (!main.HasBranch) return;
        var moved = new SaveRepository(target, log, ui);
        log.Info($"Первый профиль теперь в ветке {target.Branch}.");

        new SaveCopies(main.Copies, log).MoveTo(moved.Copies);
        if (git.TryRun("rev-parse", "--verify", "--quiet", moved.RemoteRef) is null && HasSavesFolder(main.RemoteRef))
            git.Run("update-ref", moved.RemoteRef, git.Run("rev-parse", main.RemoteRef));
        git.Run("config", FirstKey, id);

        if (!main.HasSavesFolder(main.RemoteBranch))
        {
            if (!moved.HasBranch) moved.Download();
            main.DropFor(moved);
        }
        else if (!moved.HasBranch)
        {
            if (main.HasOfflineMark()) git.Run("update-ref", moved.OfflineRef, main.RemoteBranch);
            git.Run("branch", "-m", config.MainBranch, target.Branch);
            git.TryRun("branch", "--unset-upstream", target.Branch);
        }
        else main.MergeInto(moved);

        foreach (var name in Lines(git.Run("for-each-ref", "--format=%(refname)", main.OfflineRef, main.RemoteRef, VariantRef(config.Remote, main.VariantPrefix))))
            git.Run("update-ref", "-d", name);
        if (IsMain) config = target;
    }

    /// <summary>Профиль уже загрузили под новым именем, а прежняя ветка осталась. Новое из неё не должно пропасть.</summary>
    void MergeInto(SaveRepository moved)
    {
        if (git.TryRun("merge-base", "--is-ancestor", moved.RemoteBranch, RemoteBranch) is not null)
        {
            // Рабочие файлы ветки, если открыта она, приведёт в порядок смена профиля.
            git.Run("update-ref", moved.RemoteBranch, RemoteBranch);
            if (HasOfflineMark()) git.Run("update-ref", moved.OfflineRef, RemoteBranch);
        }
        else if (git.TryRun("merge-base", "--is-ancestor", RemoteBranch, moved.RemoteBranch) is null && Tree(RemoteBranch) != Tree(moved.RemoteBranch))
        {
            var folder = Path.Combine(GitFolder, $"snowdepot-merge-{Guid.NewGuid():N}");
            try
            {
                Extract(RemoteBranch, folder);
                if (!new SaveCopies(moved.Copies, log).Make(Path.Combine(folder, "remote"), CopyReason.Replaced))
                    throw new LauncherException("Не удалось сделать копию сейвов, поэтому профиль не переключён. Причина в журнале.");
            }
            finally { FileTree.Delete(folder); }
        }
        DropFor(moved);
    }

    /// <summary>Удаляет прежнюю ветку первого профиля. Если открыта она, сначала открывает новую.</summary>
    void DropFor(SaveRepository moved)
    {
        if (git.Run("rev-parse", "--abbrev-ref", "HEAD") == config.MainBranch) moved.SelectProfile();
        git.Run("branch", "-D", config.MainBranch);
    }

    /// <summary>
    /// Прежние настройки и записи о сессии называют первый профиль веткой main. После переноса её на этом
    /// компьютере нет, вместо неё нужна новая.
    /// </summary>
    public static LauncherConfig Locate(LauncherConfig config, LogWriter log)
    {
        if (config.Branch != config.MainBranch || !Directory.Exists(Path.Combine(config.Repository, ".git"))) return config;
        var git = new GitClient(config.Repository, config.Remote, config.NetworkTimeout, log);
        if (git.TryRun("rev-parse", "--verify", "--quiet", "refs/heads/" + config.MainBranch) is not null) return config;
        return git.TryRun("config", "--get", FirstKey) is { } id && LauncherConfig.IsProfileBranch(LauncherConfig.ProfilePrefix + id) &&
            git.TryRun("rev-parse", "--verify", "--quiet", "refs/heads/" + LauncherConfig.ProfilePrefix + id) is not null
            ? config.ForProfile(id) : config.ForRepository(config.Repository);
    }
}

/// <summary>Первый профиль на сервере уже в своей ветке, а в main только описание.</summary>
public sealed class MainMovedException() : LauncherException(
    "Сейвы на сервере перенесли из ветки main в отдельную. Обнови состояние и повтори: этот компьютер переключится сам.");
