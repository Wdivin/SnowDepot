namespace SnowDepot.Tests;

public sealed class ReportTests
{
    [Fact]
    public void Personal_data_is_replaced()
    {
        using var box = new Sandbox();
        box.Settings.Git.ComputerName = "Домашний";
        box.Settings.Git.UserName = "Вася Пупкин";
        box.SaveSettings();
        var log = Path.Combine(box.Root, "x.log");
        File.WriteAllText(log, $"""
            [1] Игра: {box.GameExe}
            [1] Репозиторий: {box.Repo.Replace('\\', '/')}/remote/save.cfg
            [1] git -C "{box.Repo}" commit -m Auto-save [Домашний] [{Environment.UserName}] [2026-12-23_10-00-00]
            [1] remote: https://user:token@github.com/someone/secret-saves.git not found
            [1] git@github.com:someone/secret-saves.git
            [1] Author: Вася Пупкин <vasya@example.com> on {Environment.MachineName}
            [1] fatal: cannot open 'D:\Личное\Моя папка\file.txt': Permission denied
            [1] \\server\share\файл
            """);
        var report = ErrorReport.Build(box.Paths, $"Нет доступа к '{box.Shared}\\save.cfg'.", log);

        foreach (var secret in new[] { box.Root, "Домашний", "Пупкин", "vasya", "example.com", "someone", "token", "Личное", "Моя папка", "server", Environment.MachineName })
            Assert.DoesNotContain(secret, report, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain($"[{Environment.UserName}]", report, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SnowDepot " + typeof(Settings).Assembly.GetName().Version!.ToString(3), report);
        Assert.Contains("Нет доступа к '<сейвы игры>", report);
        Assert.Contains("Permission denied", report);
        Assert.Contains("[2026-12-23_10-00-00]", report);
    }

    [Fact]
    public void Real_failure_report_has_no_folders()
    {
        using var box = new Sandbox();
        box.Run("play");
        var log = Directory.GetFiles(box.Paths.DefaultLogs).Single();
        var report = ErrorReport.Build(box.Paths, null, log);
        Assert.Contains("Запускаю SnowRunner.", report);
        Assert.DoesNotContain(box.Root, report, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(box.Root.Replace('\\', '/'), report, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Environment.MachineName, report, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Missing_log_and_settings_are_not_a_problem()
    {
        using var box = new Sandbox();
        File.Delete(box.Paths.SettingsFile);
        Assert.Contains("Сбой", ErrorReport.Build(box.Paths, "Сбой", Path.Combine(box.Root, "нет.log")));
    }
}
