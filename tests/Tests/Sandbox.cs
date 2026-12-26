using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SnowDepot.Tests;

/// <summary>
/// Изолированный профиль: собственные LOCALAPPDATA и PUBLIC, локальный «сервер» и поддельная игра
/// с уникальным именем процесса. Настоящие сохранения не затрагиваются.
/// </summary>
public sealed class Sandbox : IDisposable
{
    public Sandbox(string? sharedSaves = null, string? repository = null)
    {
        Root = Path.Combine(Path.GetTempPath(), "SnowDepot-tests-" + Guid.NewGuid().ToString("N"));
        Paths = new AppPaths(Path.Combine(Root, "LocalAppData"), Path.Combine(Root, "Public"));
        Shared = sharedSaves is null ? Paths.DefaultSharedSaves : Path.GetFullPath(Path.Combine(Root, sharedSaves));
        Repo = repository is null ? Paths.DefaultRepository : Path.Combine(Root, repository);

        CopyFolder(Path.Combine(Template.Value, "repo"), Repo);
        CopyFolder(Path.Combine(Template.Value, "server.git"), Server);
        Git(Repo, "remote", "set-url", "origin", Server);
        Directory.CreateDirectory(Shared);
        Directory.CreateDirectory(Paths.PublicRoot);
        File.WriteAllText(OtherUserFile, "original");
        if (sharedSaves is not null)
        {
            // Нестандартная папка должна быть узнаваемой, а игра — знать, где она.
            File.WriteAllText(Path.Combine(Shared, "CompleteSave.cfg"), "{}");
            File.WriteAllText(Path.Combine(Paths.PublicRoot, "saves-path.txt"), Shared);
        }
        foreach (var file in Directory.GetFiles(AppContext.BaseDirectory, "FakeGame.*"))
            File.Copy(file, Path.Combine(Root, Path.GetFileName(file)));
        GameExe = Path.Combine(Root, $"Game{Guid.NewGuid():N}.exe");
        File.Move(Path.Combine(Root, "FakeGame.exe"), GameExe);

        Settings = new Settings
        {
            Folders =
            {
                GameExe = GameExe,
                SharedSaves = sharedSaves is null ? null : Shared,
                Repository = repository is null ? null : Repo,
            },
            Git = { UserName = "Integration Test", UserEmail = "test@example.invalid", CommitMessage = "Integration" },
            History = { MinSnapshots = 1, MaxSnapshots = 3 },
            Logs = { Retention = 2 },
        };
        SaveSettings();
    }

    /// <summary>Готовые репозиторий и «сервер». Создаются один раз и копируются в каждый профиль.</summary>
    static readonly Lazy<string> Template = new(() =>
    {
        var root = Path.Combine(Path.GetTempPath(), "SnowDepot-tests-" + Guid.NewGuid().ToString("N"));
        var repo = Path.Combine(root, "repo");
        var server = Path.Combine(root, "server.git");
        var saves = Path.Combine(repo, "remote");
        Directory.CreateDirectory(saves);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DeleteFolder(root);
        File.WriteAllText(Path.Combine(saves, "save.cfg"), "0");
        File.WriteAllText(Path.Combine(saves, "delete.cfg"), "delete-me");
        File.WriteAllText(Path.Combine(saves, ".gitattributes"), "*.cfg diff=json");
        Git(root, "init", "--quiet", "--bare", server);
        Git(repo, "init", "--quiet", "-b", "main");
        Git(repo, "config", "user.name", "Integration Test");
        Git(repo, "config", "user.email", "test@example.invalid");
        Git(repo, "add", "-A");
        Git(repo, "commit", "--quiet", "-m", "initial");
        Git(repo, "remote", "add", "origin", server);
        Git(repo, "push", "--quiet", "-u", "origin", "main");
        return root;
    });

    static void CopyFolder(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var folder in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, folder)));
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(destination, Path.GetRelativePath(source, file)));
    }

    public string Root { get; }
    public AppPaths Paths { get; }
    public Settings Settings { get; }
    public string Shared { get; }
    public string Repo { get; }
    public string GameExe { get; }

    public string RepoSaves => Path.Combine(Repo, "remote");
    public string RepoSave => Path.Combine(RepoSaves, "save.cfg");
    public string SharedParent => Path.GetDirectoryName(Shared)!;
    public string OtherUserFile => Path.Combine(Shared, "other-user.cfg");
    public string Manifest => Path.Combine(SharedParent, "SRunner_Session.json");
    public string Server => Path.Combine(Root, "server.git");
    public string HoldFile => Path.Combine(Paths.PublicRoot, "hold.txt");
    string OtherClone => Path.Combine(Root, "other-clone");

    public void SaveSettings() => Settings.Save(Paths.SettingsFile);

    public string Temporary(string kind, string id) => Path.Combine(SharedParent, $"{Path.GetFileName(Shared)}.{kind}.{id}");

    // ---- запуск консольной программы ----

    /// <summary>Запуск без ожидания. Вывод вычитывается, иначе заполненный канал остановит программу.</summary>
    public Process StartInBackground(string mode)
    {
        var process = Start(mode);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    Process Start(string mode, params string[] answers)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "snowdepot-cli.exe"), mode)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Root,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        start.Environment["LOCALAPPDATA"] = Paths.LocalAppData;
        start.Environment["PUBLIC"] = Paths.PublicRoot;
        var process = Process.Start(start)!;
        foreach (var answer in answers) process.StandardInput.WriteLine(answer);
        process.StandardInput.Close();
        return process;
    }

    public string Run(string mode, int expected = 0, params string[] answers)
    {
        using var process = Start(mode, answers);
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == expected,
            $"'{mode}': ожидался код {expected}, получен {process.ExitCode}.\n{output}\n{error.Result}");
        return output;
    }

    // ---- git и «второй компьютер» ----

    public static string Git(string folder, params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add("-C");
        start.ArgumentList.Add(folder);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)}: {error.Result}");
        return output.Trim();
    }

    public void PushFromOther(string value) => PushFromOther(saves =>
        File.WriteAllText(Path.Combine(saves, "save.cfg"), value));

    public void PushFromOther(Action<string> change)
    {
        if (!Directory.Exists(OtherClone))
        {
            Git(Root, "clone", "--quiet", "--branch", "main", Server, OtherClone);
            Git(OtherClone, "config", "user.name", "Other");
            Git(OtherClone, "config", "user.email", "other@example.invalid");
        }
        Git(OtherClone, "fetch", "--quiet", "origin");
        Git(OtherClone, "reset", "--quiet", "--hard", "origin/main");
        change(Path.Combine(OtherClone, "remote"));
        Git(OtherClone, "add", "-A");
        Git(OtherClone, "commit", "--quiet", "-m", "other computer");
        Git(OtherClone, "push", "--quiet", "origin", "main");
    }

    public void Disconnect() => Directory.Move(Server, Server + ".offline");
    public void Connect() => Directory.Move(Server + ".offline", Server);

    public string LocalSave => File.ReadAllText(RepoSave).Trim();
    public string ServerSave => Git(Server, "show", "main:remote/save.cfg");
    public string Head => Git(Repo, "rev-parse", "HEAD");
    public int SnapshotCount => int.Parse(Git(Repo, "rev-list", "--count", "HEAD"));
    public bool HasOfflineMark => Git(Repo, "for-each-ref", "refs/srunner/offline").Length > 0;

    public bool BackupContains(string value) =>
        Git(Server, "for-each-ref", "--format=%(refname)", "refs/heads/backup")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Any(x => Git(Server, "show", $"{x.Trim()}:remote/save.cfg") == value);

    // ---- подготовка прерванных сессий ----

    /// <summary>Манифест идущей сессии. Пусто, если его сейчас нет или он как раз меняется.</summary>
    public string ReadManifest()
    {
        try { return File.Exists(Manifest) ? File.ReadAllText(Manifest) : ""; }
        catch (IOException) { return ""; }
    }

    /// <summary>Манифест в том виде, в каком его пишет скрипт, включая BOM.</summary>
    public void WriteManifest(string id, string stage, bool originalExisted = true, int schema = 2, bool offline = false, string? user = null)
    {
        var json = new JsonObject
        {
            ["SchemaVersion"] = schema,
            ["SessionId"] = id,
            ["User"] = user ?? SessionManifest.CurrentUser,
            ["Stage"] = stage,
            ["OriginalExisted"] = originalExisted,
            ["Offline"] = offline,
            ["Started"] = DateTimeOffset.Now.ToString("o"),
        };
        File.WriteAllText(Manifest, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(true));
    }

    public void CopySaves(string destination, string? value = null)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(RepoSaves)) File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        if (value is not null) File.WriteAllText(Path.Combine(destination, "save.cfg"), value);
    }

    public static string NewId() => Guid.NewGuid().ToString("N");

    /// <summary>Сессия закончена: общая папка прежняя, временных папок и записей нет.</summary>
    public void AssertClean()
    {
        Assert.Equal("original", File.ReadAllText(OtherUserFile));
        AssertNoSession();
    }

    public void AssertNoSession()
    {
        Assert.False(File.Exists(Manifest), "Манифест не удалён.");
        Assert.False(File.Exists(Paths.SessionRecordFile), "Личная запись о сессии не удалена.");
        Assert.Empty(Directory.GetDirectories(SharedParent, "*.original.*"));
        Assert.Empty(Directory.GetDirectories(SharedParent, "*.played.*"));
    }

    public static void WaitFor(Func<bool> condition, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromMinutes(1), $"Не дождались: {what}");
            Thread.Sleep(50);
        }
    }

    public void Dispose()
    {
        File.Delete(HoldFile);
        DeleteFolder(Root);
    }

    static void DeleteFolder(string root)
    {
        // Объекты Git доступны только для чтения, а завершающаяся игра может ещё держать файлы.
        for (var attempt = 0; attempt < 20 && Directory.Exists(root); attempt++)
        {
            try
            {
                foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", SearchOption.AllDirectories))
                    if (file.IsReadOnly) file.IsReadOnly = false;
                Directory.Delete(root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Thread.Sleep(200); }
        }
    }
}
