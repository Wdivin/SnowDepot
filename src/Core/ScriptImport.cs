using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SnowDepot;

/// <summary>Настройки и репозиторий скрипта Snowrunner-Starter на этом компьютере.</summary>
public sealed class ScriptImport(AppPaths paths)
{
    string Root => Path.Combine(paths.LocalAppData, "SnowRunner-Starter");
    public string ConfigFile => Path.Combine(Root, "SRunner_Start.config.psd1");
    public string Repository => Path.Combine(Root, "SavesRepo");

    public bool HasConfig => File.Exists(ConfigFile);
    public bool HasRepository => Directory.Exists(Path.Combine(Repository, ".git"));

    public Settings ReadSettings() => ReadSettings(ConfigFile);

    /// <summary>
    /// Файл разбирает сам PowerShell командой для данных: код из него не выполняется.
    /// </summary>
    public static Settings ReadSettings(string file)
    {
        const string script = """
            $ErrorActionPreference = 'Stop'
            [Console]::OutputEncoding = New-Object Text.UTF8Encoding $false
            Import-Module Microsoft.PowerShell.Utility
            Import-PowerShellDataFile -LiteralPath $env:SNOWDEPOT_IMPORT | ConvertTo-Json -Compress
            """;
        var powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var result = ProcessRunner.Run(powershell,
            ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script))],
            TimeSpan.FromSeconds(30),
            configure: start =>
            {
                start.Environment["SNOWDEPOT_IMPORT"] = file;
                // Модули PowerShell 7 из унаследованного пути не подходят Windows PowerShell.
                start.Environment.Remove("PSModulePath");
            });
        Values values;
        try
        {
            if (result.ExitCode != 0 || result.TimedOut) throw new JsonException("PowerShell не смог прочитать файл.");
            values = JsonSerializer.Deserialize<Values>(result.Output, Settings.Json) ?? throw new JsonException("Файл пуст.");
        }
        catch (JsonException ex)
        {
            throw new LauncherException($"Не удалось прочитать настройки скрипта '{file}': {ex.Message}", ex);
        }

        var settings = new Settings();
        settings.Folders.GameExe = values.GameExePath;
        var folder = string.IsNullOrWhiteSpace(values.GameExePath) ? null : Path.GetDirectoryName(values.GameExePath);
        if (!string.Equals(folder, values.GameWorkingDir?.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            settings.Folders.GameWorkingDirectory = values.GameWorkingDir;
        settings.Git.Remote = values.Remote ?? settings.Git.Remote;
        settings.Git.Branch = values.Branch ?? settings.Git.Branch;
        settings.Git.UserName = values.GitUserName;
        settings.Git.UserEmail = values.GitUserEmail;
        settings.Git.CommitMessage = values.CommitMessageBase ?? settings.Git.CommitMessage;
        // Без параметра скрипт историю не сжимает.
        settings.History.Compact = values.CompactHistory ?? false;
        settings.History.MinSnapshots = values.MinRetainedCommitCount ?? settings.History.MinSnapshots;
        settings.History.MaxSnapshots = values.MaxRetainedCommitCount ?? settings.History.MaxSnapshots;
        settings.Logs.Retention = values.LogRetentionCount ?? settings.Logs.Retention;
        return settings;
    }

    sealed class Values
    {
        public string? Remote { get; set; }
        public string? Branch { get; set; }
        public string? GameExePath { get; set; }
        public string? GameWorkingDir { get; set; }
        public string? CommitMessageBase { get; set; }
        public string? GitUserName { get; set; }
        public string? GitUserEmail { get; set; }
        public bool? CompactHistory { get; set; }
        [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] public int? MinRetainedCommitCount { get; set; }
        [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] public int? MaxRetainedCommitCount { get; set; }
        [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] public int? LogRetentionCount { get; set; }
    }
}
