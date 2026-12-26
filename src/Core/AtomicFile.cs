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
            Replace(temporary, path);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    /// <summary>Файл мог на мгновение открыть антивирус или другая программа. Из-за этого игра не должна останавливаться.</summary>
    static void Replace(string temporary, string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                NativeMethods.ReplaceFile(temporary, path);
                return;
            }
            catch (IOException) when (attempt < 20) { Thread.Sleep(50); }
        }
    }
}
