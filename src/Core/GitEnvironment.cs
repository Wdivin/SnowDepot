namespace SnowDepot;

/// <summary>Установленный Git и подпись автора из его общих настроек.</summary>
public sealed record GitEnvironment(string? Version, string? UserName, string? UserEmail)
{
    public const string DownloadPage = "https://git-scm.com/download/win";

    public static GitEnvironment Read()
    {
        if (Find() is not { } git) return new(null, null, null);
        return new(Ask(git, "--version")?.Replace("git version ", ""), Ask(git, "config", "--global", "--get", "user.name"),
            Ask(git, "config", "--global", "--get", "user.email"));
    }

    /// <summary>В тестах установленного Git не видно.</summary>
    internal static bool SearchWindows { get; set; } = true;

    public static string? Find()
    {
        if (ProcessRunner.FindInPath("git.exe") is { } known) return known;
        if (!SearchWindows) return null;
        // Git могли установить уже после запуска программы: тогда новый путь есть только в настройках Windows.
        var current = Environment.GetEnvironmentVariable("PATH") ?? "";
        var fresh = new[] { EnvironmentVariableTarget.Machine, EnvironmentVariableTarget.User }
            .Select(x => Environment.GetEnvironmentVariable("PATH", x)).Where(x => !string.IsNullOrWhiteSpace(x));
        Environment.SetEnvironmentVariable("PATH", string.Join(Path.PathSeparator, fresh.Prepend(current)));
        return ProcessRunner.FindInPath("git.exe");
    }

    static string? Ask(string git, params string[] arguments)
    {
        ProcessResult result;
        try { result = ProcessRunner.Run(git, arguments, TimeSpan.FromSeconds(15)); }
        catch (LauncherException) { return null; }
        var text = result.Output.Trim();
        return result.ExitCode == 0 && text.Length > 0 ? text : null;
    }
}
