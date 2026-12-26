namespace SnowDepot;

/// <summary>
/// Репозиторий без сервера: сейвы, история и профили есть только на этом компьютере. Это отмечено в самом
/// репозитории. По отсутствию адреса судить нельзя: из-за ошибки в настройках сейвы молча перестали бы отправляться.
/// </summary>
sealed partial class SaveRepository
{
    public const string LocalKey = "snowdepot.local";

    /// <summary>Прежний адрес: по нему видно, к тому же серверу подключаются снова или к другому.</summary>
    public const string ServerKey = "snowdepot.server";

    /// <summary>Без сервера имена профилей хранятся здесь.</summary>
    public const string LocalNamesRef = "refs/srunner/profiles";

    /// <summary>Заменяет адрес сервера там, где по нему различаются сведения.</summary>
    public const string LocalAddress = "local";

    /// <summary>Без сервера подпись никто не видит, но Git без неё снимок не сделает.</summary>
    const string LocalName = "SnowDepot";
    const string LocalEmail = "snowdepot@localhost";

    bool? local;

    public bool IsLocal => local ??= git.TryRun("config", "--bool", "--get", LocalKey) == "true";

    public string? PreviousServer => git.TryRun("config", "--get", ServerKey);

    /// <summary>Имена профилей, известные без сети.</summary>
    public ProfileNames Names(AppPaths paths)
    {
        if (!IsLocal) return ProfileNames.Known(paths, ServerAddress());
        var head = git.TryRun("rev-parse", "--verify", "--quiet", LocalNamesRef);
        return ProfileNames.Refresh(paths, LocalAddress, head, () =>
            ProfileNames.Parse(git.Run("cat-file", "blob", $"{LocalNamesRef}:{ProfileNames.FileName}")));
    }

    void ApplyLocalIdentity()
    {
        if (git.TryRun("config", "--get", "user.name") is null) git.Run("config", "user.name", LocalName);
        if (git.TryRun("config", "--get", "user.email") is null) git.Run("config", "user.email", LocalEmail);
    }

    /// <summary>На сервер снимки уходят с настоящей подписью.</summary>
    public void RequireRealIdentity()
    {
        foreach (var (key, value) in new[] { ("user.name", LocalName), ("user.email", LocalEmail) })
            if (git.TryRun("config", "--local", "--get", key) == value) git.Run("config", "--local", "--unset", key);
        CheckIdentity();
        ApplyGitConfig(real: true);
    }

    /// <summary>Отложенные варианты всех профилей: ссылка здесь и имя ветки на сервере.</summary>
    public IEnumerable<(string Ref, string Branch)> KnownVariants()
    {
        var root = VariantRef(config.Remote, "");
        return Lines(git.Run("for-each-ref", "--format=%(refname)", root + "profile-backup/")).Select(x => (x, x[root.Length..]));
    }

    /// <summary>Забывает, что было на прежнем сервере: на другом этого нет.</summary>
    public void ForgetSent()
    {
        foreach (var name in Lines(git.Run("for-each-ref", "--format=%(refname)", VariantRef(config.Remote, LauncherConfig.ProfilePrefix))))
            git.Run("update-ref", "-d", name);
    }
}
