using System.Text.RegularExpressions;

namespace SnowDepot;

public sealed record PathReport(IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings)
{
    public void ThrowIfInvalid()
    {
        if (Errors.Count > 0) throw new LauncherException(string.Join(Environment.NewLine, Errors));
    }
}

/// <summary>
/// Проверяет папки до опасных операций. Зеркалирование удаляет в целевой папке всё лишнее,
/// поэтому ошибка в пути может стоить чужих файлов.
/// </summary>
public static partial class PathGuard
{
    public const string SharedName = "Папка сейвов игры";
    public const string RepositoryName = "Личный репозиторий";

    /// <param name="config">Проверяемые настройки.</param>
    /// <param name="paths">Папки приложения.</param>
    /// <param name="checkSharedContent">
    /// false при незавершённой сессии: в общей папке тогда временная копия или её остаток.
    /// </param>
    public static PathReport Check(LauncherConfig config, AppPaths paths, bool checkSharedContent = true)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var folders = new (string Name, string Path)[]
        {
            (SharedName, config.SharedSaves),
            (RepositoryName, config.Repository),
            ("Папка локальных копий", config.Backups),
            ("Папка логов", config.Logs),
        };

        var resolved = new List<(string Name, string Path)>();
        foreach (var (name, path) in folders)
        {
            var problem = CheckFolder(name, path, paths, out var final);
            if (problem is not null) errors.Add(problem);
            else resolved.Add((name, final));
        }

        for (var i = 0; i < resolved.Count; i++)
        for (var j = i + 1; j < resolved.Count; j++)
        {
            if (Overlap(resolved[i].Path, resolved[j].Path))
                errors.Add($"«{resolved[i].Name}» и «{resolved[j].Name}» не должны совпадать или лежать одна в другой.");
        }

        if (config.GameExe.Length > 0 && TryFinal(config.GameExe, out var exe))
        {
            foreach (var (name, path) in resolved)
                if (Contains(path, exe)) errors.Add($"«{name}» не может содержать саму игру: {path}");
        }

        if (checkSharedContent && !IsDefaultShared(config.SharedSaves, paths) &&
            Directory.Exists(config.SharedSaves) && !LooksLikeSaves(config.SharedSaves))
            errors.Add($"В папке нет сохранений SnowRunner, хотя она не пустая: {config.SharedSaves}");

        foreach (var (name, path) in resolved)
            if (InsideOneDrive(path))
                warnings.Add($"«{name}» находится в OneDrive: параллельная синхронизация может повредить файлы.");

        return new PathReport(errors, warnings);
    }

    /// <summary>Проверка одной общей папки: нужна восстановлению, когда остальные настройки недоступны.</summary>
    public static void RequireSafeShared(string path, AppPaths paths)
    {
        if (CheckFolder(SharedName, path, paths, out _) is { } problem) throw new LauncherException(problem);
    }

    public static bool IsDefaultShared(string path, AppPaths paths) =>
        string.Equals(Path.TrimEndingDirectorySeparator(path), paths.DefaultSharedSaves, StringComparison.OrdinalIgnoreCase);

    static string? CheckFolder(string name, string path, AppPaths paths, out string final)
    {
        final = path;
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
            return $"«{name}» должна быть на локальном диске: {path}";
        var root = Path.GetPathRoot(path)!;
        if (string.Equals(Path.TrimEndingDirectorySeparator(root), Path.TrimEndingDirectorySeparator(path), StringComparison.OrdinalIgnoreCase))
            return $"«{name}» не может быть корнем диска: {path}";
        if (TempName().IsMatch(Path.GetFileName(path)))
            return $"«{name}» похожа на временную папку сессии: {path}";
        if (File.Exists(path))
            return $"«{name}» указывает на файл: {path}";
        if (!Directory.Exists(root))
            return $"Диск для «{name}» недоступен: {path}";
        if (new DriveInfo(root).DriveType is DriveType.Network or DriveType.CDRom or DriveType.NoRootDirectory)
            return $"«{name}» должна быть на локальном диске: {path}";
        if (new DirectoryInfo(path).LinkTarget is not null)
            return $"«{name}» не может быть ссылкой на другую папку: {path}";
        try
        {
            final = Final(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"«{name}» недоступна: {ex.Message}";
        }
        if (final.StartsWith(@"\\", StringComparison.Ordinal))
            return $"«{name}» должна быть на локальном диске: {path}";
        if (string.Equals(Path.TrimEndingDirectorySeparator(Path.GetPathRoot(final)!), Path.TrimEndingDirectorySeparator(final), StringComparison.OrdinalIgnoreCase))
            return $"«{name}» не может быть корнем диска: {path}";

        foreach (var folder in SystemFolders())
            if (TryFinal(folder, out var system) && Overlap(final, system))
                return $"«{name}» не может быть системной папкой, содержать её или лежать в ней: {path}";
        foreach (var folder in PersonalFolders(paths))
            if (TryFinal(folder, out var personal) && Contains(final, personal))
                return $"«{name}» не может быть общей папкой с другими данными: {path}";
        return null;
    }

    static IEnumerable<string> SystemFolders() => new[]
    {
        Environment.SpecialFolder.Windows,
        Environment.SpecialFolder.ProgramFiles,
        Environment.SpecialFolder.ProgramFilesX86,
        Environment.SpecialFolder.CommonApplicationData,
    }.Select(Environment.GetFolderPath).Where(x => x.Length > 0);

    static IEnumerable<string> PersonalFolders(AppPaths paths)
    {
        var known = new[]
        {
            Environment.SpecialFolder.UserProfile,
            Environment.SpecialFolder.MyDocuments,
            Environment.SpecialFolder.DesktopDirectory,
            Environment.SpecialFolder.MyPictures,
            Environment.SpecialFolder.MyMusic,
            Environment.SpecialFolder.MyVideos,
            Environment.SpecialFolder.ApplicationData,
            Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolder.CommonDocuments,
            Environment.SpecialFolder.CommonDesktopDirectory,
        }.Select(Environment.GetFolderPath).Where(x => x.Length > 0);
        return known.Concat([
            paths.LocalAppData,
            paths.PublicRoot,
            Path.Combine(paths.PublicRoot, "Documents"),
            paths.DataRoot,
        ]).Concat(OneDriveRoots());
    }

    static IEnumerable<string> OneDriveRoots() =>
        new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" }
            .Select(Environment.GetEnvironmentVariable)
            .Where(x => !string.IsNullOrWhiteSpace(x) && Path.IsPathFullyQualified(x))
            .Select(x => x!);

    static bool InsideOneDrive(string final) =>
        OneDriveRoots().Any(x => TryFinal(x, out var root) && Contains(root, final));

    /// <summary>Пустая папка годится: игра создаст в ней сохранения.</summary>
    static bool LooksLikeSaves(string path)
    {
        if (!Directory.EnumerateFileSystemEntries(path).Any()) return true;
        return Directory.EnumerateFiles(path).Any(x => SaveFileName().IsMatch(Path.GetFileName(x)));
    }

    /// <summary>true, если child — это сама папка parent или что-то внутри неё.</summary>
    internal static bool Contains(string parent, string child)
    {
        var p = Path.TrimEndingDirectorySeparator(parent) + Path.DirectorySeparatorChar;
        var c = Path.TrimEndingDirectorySeparator(child) + Path.DirectorySeparatorChar;
        return c.StartsWith(p, StringComparison.OrdinalIgnoreCase);
    }

    static bool Overlap(string a, string b) => Contains(a, b) || Contains(b, a);

    static bool TryFinal(string path, out string final)
    {
        try
        {
            final = Final(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            final = path;
            return false;
        }
    }

    /// <summary>Настоящий путь; несуществующий хвост добавляется к ближайшей существующей папке.</summary>
    internal static string Final(string path)
    {
        var tail = new Stack<string>();
        var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        while (!Directory.Exists(current) && !File.Exists(current))
        {
            var parent = Path.GetDirectoryName(current)
                ?? throw new IOException($"Диск недоступен: {path}");
            tail.Push(Path.GetFileName(current));
            current = parent;
        }
        var result = NativeMethods.FinalPath(current);
        while (tail.Count > 0) result = Path.Combine(result, tail.Pop());
        return Path.TrimEndingDirectorySeparator(result);
    }

    [GeneratedRegex(@"\.(original|played)\.[0-9a-f]{8,32}$", RegexOptions.IgnoreCase)]
    private static partial Regex TempName();

    [GeneratedRegex(@"^(completesave\d*|commonsslsave|user_profile|user_settings|user_social_data|(fog|sts|field)_level_.*)\.(cfg|dat)$", RegexOptions.IgnoreCase)]
    private static partial Regex SaveFileName();
}
