namespace SnowDepot;

/// <param name="Sent">Имена профилей, которые отправлены.</param>
/// <param name="Found">Имена профилей, которые уже были на сервере и которых здесь нет.</param>
/// <param name="Renamed">Прежнее и новое имя, если прежнее на сервере занято.</param>
public sealed record ConnectResult(IReadOnlyList<string> Sent, IReadOnlyList<string> Found, IReadOnlyList<(string Old, string New)> Renamed);

/// <summary>Подключение сервера к репозиторию, который жил без него, и отключение.</summary>
sealed partial class ProfileStore
{
    string RemoteSection => "remote." + config.Remote;

    /// <summary>
    /// Отправляет профили с историей и отложенными вариантами одной отправкой. Если на сервере уже есть профили,
    /// они остаются как есть, а здешние добавляются к ним. До успешной отправки репозиторий остаётся местным.
    /// </summary>
    public ConnectResult Connect(string address)
    {
        address = RepositorySetup.CheckAddress(address);
        var mine = repository.Names(paths);
        git.Run("config", RemoteSection + ".url", address);
        git.Run("config", RemoteSection + ".fetch", $"+refs/heads/*:refs/remotes/{config.Remote}/*");
        try
        {
            var result = Send(address, mine);
            git.Run("config", "--unset", SaveRepository.LocalKey);
            git.TryRun("update-ref", "-d", SaveRepository.LocalNamesRef);
            log.Ok("Сервер подключён.");
            return result;
        }
        catch
        {
            git.TryRun("config", "--remove-section", RemoteSection);
            throw;
        }
    }

    ConnectResult Send(string address, ProfileNames mine)
    {
        HashSet<string> branches;
        ServerHeads server;
        try
        {
            (branches, _) = RepositorySetup.ReadHeads(git, config.Remote);
            server = ServerHeads.Read(git, config, all: true);
        }
        catch (GitException ex) { throw RepositorySetup.Unreachable(ex); }
        var fresh = branches.Count == 0;
        if (!fresh && server.Names is null && !server.Profiles.Keys.Any(x => x != LauncherConfig.MainProfile) &&
            !(server.Profiles.TryGetValue(LauncherConfig.MainProfile, out var main) && new ServerCatalog(paths, config, address, log).HasSaves(config.MainBranch, main)))
            throw new LauncherException("Репозиторий на сервере не пустой, но сейвов SnowRunner в нём нет. Создай новый пустой репозиторий, без README и других файлов.");

        var local = repository.LocalProfiles();
        var added = local.Where(x => !server.Profiles.ContainsKey(x)).ToArray();
        var variants = repository.KnownVariants().Where(x => !branches.Contains(x.Branch)).ToArray();
        var renamed = new List<(string, string)>();
        ProfileNames names;
        if (added.Length + variants.Length == 0) names = ProfileNames.Refresh(paths, config, address, server.Names, log);
        else
        {
            var readme = "refs/heads/" + config.MainBranch;
            var heads = added.Select(x => "refs/heads/" + config.ForProfile(x).Branch).ToArray();
            var refs = heads.Select(x => $"{x}:{x}").Concat(variants.Select(x => $"{x.Ref}:refs/heads/{x.Branch}"));
            var created = heads.Concat(variants.Select(x => "refs/heads/" + x.Branch));
            if (fresh) (refs, created) = (refs.Append($"{repository.ReadmeCommit()}:{readme}"), created.Append(readme));
            try
            {
                names = PublishToServer(x =>
                {
                    renamed.Clear();
                    if (fresh) x.StartFrom(mine);
                    foreach (var id in added)
                    {
                        var (old, name) = (mine.Of(id), x.FreeName(mine.Of(id), config.ComputerName));
                        x.Names[id] = name;
                        x.SetLimits(id, mine.LimitsOf(id));
                        if (name != old) renamed.Add((old, name));
                    }
                }, [.. created.Select(x => $"--force-with-lease={x}:")], [.. refs]);
            }
            catch (GitException ex) { throw RepositorySetup.Unreachable(ex); }
        }

        // Другой сервер мог не видеть того, что отправлено на прежний.
        if (git.TryRun("config", "--get", SaveRepository.ServerKey) != address) repository.ForgetSent();
        foreach (var id in local)
        {
            var profile = config.ForProfile(id);
            if (added.Contains(id)) git.Run("update-ref", $"refs/remotes/{config.Remote}/{profile.Branch}", "refs/heads/" + profile.Branch);
            // Профиль есть и там, и здесь. Сыгранное без сервера не должно молча уступить его сейвам.
            else new SaveRepository(profile, log, new SilentUi()).UpdateOfflineMark();
        }
        return new([.. added.Select(names.Of)], [.. server.Profiles.Keys.Where(x => !local.Contains(x) && (x != LauncherConfig.MainProfile || names.First is null)).Select(names.Of)], renamed);
    }

    /// <summary>
    /// Дальше всё хранится только здесь. На сервере ничего не меняется, поэтому связь не нужна.
    /// Отметки об отправленном остаются: по ним при новом подключении видно, что сыграно без сервера.
    /// </summary>
    public void Disconnect()
    {
        if (repository.HasMain())
            throw new LauncherException("Первый профиль ещё лежит в ветке main. Сначала перенеси его в отдельную: кнопка в настройках, на вкладке «Сервер».");
        var known = repository.Names(paths);
        var names = new ProfileNames();
        var local = repository.LocalProfiles();
        names.Begin(known.First ?? local[0]);
        foreach (var id in local)
        {
            names.Names[id] = known.Of(id);
            names.SetLimits(id, known.LimitsOf(id));
        }
        WriteLocal(names, () =>
        {
            git.Run("config", SaveRepository.ServerKey, Address);
            git.Run("config", SaveRepository.LocalKey, "true");
            git.TryRun("config", "--remove-section", RemoteSection);
        });
        try { FileTree.Delete(paths.ServerCatalog); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.Warn(ex.Message); }
        log.Ok("Сервер отключён, сейвы хранятся на этом компьютере.");
    }

    /// <summary>Записывает имена в сам репозиторий.</summary>
    /// <param name="names">Имена профилей.</param>
    /// <param name="then">Выполняется, когда имена уже записаны.</param>
    public void WriteLocal(ProfileNames names, Action? then = null)
    {
        var commit = Commit(names);
        git.Run("update-ref", SaveRepository.LocalNamesRef, commit);
        then?.Invoke();
        names.Remember(paths, SaveRepository.LocalAddress, commit);
    }

    void PublishHere(Action<ProfileNames> change, string[] refs)
    {
        var names = repository.Names(paths);
        names.RequireKnownSchema();
        change(names);
        foreach (var pair in refs.Select(x => x.Split(':', 2)).Where(x => x[0].Length > 0)) git.Run("update-ref", pair[1], pair[0]);
        WriteLocal(names);
    }
}
