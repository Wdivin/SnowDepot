using System.IO.Compression;
using System.Security.Cryptography;

namespace SnowDepot;

/// <param name="Url">Откуда загружается архив.</param>
/// <param name="Size">Точный размер.</param>
/// <param name="Hash">SHA-256.</param>
public sealed record GitPackage(string Url, long Size, string Hash)
{
    /// <summary>
    /// Официальный MinGit вместе с окном входа в GitHub. Версия и сумма записаны здесь, поэтому подменить
    /// файл по дороге нельзя. Новая версия приходит вместе с обновлением SnowDepot.
    /// </summary>
    public static GitPackage Official { get; } = new(
        "https://github.com/git-for-windows/git/releases/download/v2.56.1.windows.2/MinGit-2.56.1.2-64-bit.zip",
        52686313, "E9A9CAD9BE796C049D2BF709AADB728D85615011675B8E0C67548BDA66F30D28");

    public string SizeText => FileTree.FormatBytes(Size);
}

/// <summary>
/// Git в папке данных SnowDepot для тех, у кого он не установлен. В системе ничего не меняется,
/// а если Git потом установят, будет использоваться он.
/// </summary>
public sealed class PortableGit(AppPaths paths, UpdateTransfer transfer, GitPackage package)
{
    public static PortableGit CreateDefault(AppPaths paths) => new(paths, UpdateTransfer.CreateDefault(), GitPackage.Official);

    public GitPackage Package => package;

    static string Commands(AppPaths paths) => Path.Combine(paths.PortableGit, "cmd");

    /// <summary>Есть ли на компьютере какой-нибудь Git.</summary>
    public static bool HasGit => ProcessRunner.FindInPath("git.exe") is not null;

    /// <summary>Подключает скачанный Git к этой программе, если другого нет.</summary>
    public static void Use(AppPaths paths)
    {
        var folder = Commands(paths);
        if (HasGit || !File.Exists(Path.Combine(folder, "git.exe"))) return;
        Environment.SetEnvironmentVariable("PATH", Environment.GetEnvironmentVariable("PATH") + Path.PathSeparator + folder);
    }

    /// <summary>Скачивает, проверяет и ставит на место только целиком.</summary>
    public async Task Install(IProgress<DownloadProgress>? progress = null, CancellationToken token = default)
    {
        var temporary = $"{paths.PortableGit}.new-{Guid.NewGuid().ToString("N")[..8]}";
        try
        {
            Directory.CreateDirectory(temporary);
            if (FileTree.FreeBytes(temporary) < package.Size * 4) throw new LauncherException("Недостаточно места, чтобы скачать и распаковать Git.");
            var archive = Path.Combine(temporary, "git.zip");
            await using (var file = new FileStream(archive, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, useAsync: true))
            {
                await transfer.Download(package.Url, file, package.Size, token, progress).ConfigureAwait(false);
                file.Position = 0;
                if (file.Length != package.Size || Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false)) != package.Hash)
                    throw new LauncherException("Скачанный Git не прошёл проверку, поэтому не установлен. Повтори позже.");
            }
            var folder = Path.Combine(temporary, "git");
            await Task.Run(() => ZipFile.ExtractToDirectory(archive, folder), token).ConfigureAwait(false);
            if (!File.Exists(Path.Combine(folder, "cmd", "git.exe"))) throw new LauncherException("В скачанном архиве нет Git.");
            FileTree.Delete(paths.PortableGit);
            new FileTree(new LogWriter(new SilentUi())).Move(folder, paths.PortableGit);
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or InvalidDataException)
        {
            throw new LauncherException("Не удалось скачать Git. Проверь интернет и повтори.", ex);
        }
        finally { FileTree.Delete(temporary); }
        Use(paths);
    }
}
