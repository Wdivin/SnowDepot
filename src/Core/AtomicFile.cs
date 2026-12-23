using System.Text;

namespace SnowDepot;

static class AtomicFile
{
    /// <summary>Записывает файл целиком: при сбое остаётся либо старое, либо новое содержимое.</summary>
    public static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = $"{path}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(new UTF8Encoding(false).GetBytes(text));
                stream.Flush(flushToDisk: true);
            }
            NativeMethods.ReplaceFile(temporary, path);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
