namespace SnowDepot;

/// <summary>Запуск внешнего Git в личном репозитории.</summary>
sealed class GitClient(string repository, string remote, TimeSpan networkTimeout, LogWriter log)
{
    static readonly string[] InheritedState =
        ["GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_OBJECT_DIRECTORY", "GIT_COMMON_DIR", "GIT_NAMESPACE", "GIT_PREFIX"];

    readonly string git = ProcessRunner.FindInPath("git.exe")
        ?? throw new LauncherException("Git не найден в PATH.");

    public string Repository { get; } = repository;

    /// <summary>Локальная команда. Возвращает стандартный вывод без пробелов по краям.</summary>
    public string Run(params string[] arguments) => Execute(arguments, null);

    /// <summary>Локальная команда с дополнительными переменными среды.</summary>
    public string RunWith(IReadOnlyDictionary<string, string> environment, params string[] arguments) =>
        Execute(arguments, null, environment);

    public string? TryRun(params string[] arguments)
    {
        try { return Run(arguments); }
        catch (GitException) { return null; }
    }

    /// <summary>
    /// Команда с обращением к серверу. Сетевой сбой и отказ сервера у Git неотличимы по коду
    /// и тексту, поэтому доступность проверяется отдельным запросом.
    /// </summary>
    public string RunNetwork(params string[] arguments)
    {
        try
        {
            return Execute(arguments, networkTimeout);
        }
        catch (GitException ex) when (!IsRemoteReachable())
        {
            throw new GitException(ex.Message, remoteUnavailable: true, ex);
        }
    }

    /// <summary>Сетевая команда без отдельной проверки доступности: репозитория ещё нет.</summary>
    public string RunNetworkDirect(params string[] arguments) => Execute(arguments, networkTimeout);

    bool IsRemoteReachable()
    {
        try
        {
            Execute(["ls-remote", "--heads", remote], networkTimeout);
            return true;
        }
        catch (GitException) { return false; }
    }

    string Execute(string[] arguments, TimeSpan? idle, IReadOnlyDictionary<string, string>? environment = null)
    {
        log.Write(LogLevel.Command, $"git -C \"{Repository}\" {string.Join(' ', arguments)}");
        // Фоновая уборка Git пересеклась бы с нашей и держала бы вывод открытым.
        var result = ProcessRunner.Run(git,
            ["-C", Repository, "-c", "gc.autoDetach=false", "-c", "maintenance.autoDetach=false", .. arguments],
            idle,
            configure: start =>
            {
                start.Environment["GIT_TERMINAL_PROMPT"] = "0";
                foreach (var name in InheritedState) start.Environment.Remove(name);
                foreach (var (name, value) in environment ?? new Dictionary<string, string>()) start.Environment[name] = value;
            });
        if (result.TimedOut)
        {
            LogError(result.Error);
            throw new GitException($"Git не отвечает {idle!.Value.TotalSeconds:0} сек., команда '{arguments[0]}' остановлена.");
        }
        if (result.ExitCode != 0)
        {
            LogError(result.Error.Length > 0 ? result.Error : result.Output);
            throw new GitException($"Git завершил команду '{arguments[0]}' с кодом {result.ExitCode}.");
        }
        return result.Output.Trim();
    }

    void LogError(string text)
    {
        if (!string.IsNullOrWhiteSpace(text)) log.Write(LogLevel.Git, text.Trim());
    }
}
