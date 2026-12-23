using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace SnowDepot;

sealed record ProcessResult(int ExitCode, string Output, string Error, bool TimedOut);

static class ProcessRunner
{
    static readonly TimeSpan DrainLimit = TimeSpan.FromSeconds(5);

    /// <param name="idle">Предел тишины: процесс, который дольше ничего не выводит, завершается.</param>
    public static ProcessResult Run(string file, IEnumerable<string> arguments, TimeSpan? idle = null,
        Encoding? encoding = null, Action<ProcessStartInfo>? configure = null)
    {
        var start = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = encoding ?? new UTF8Encoding(false),
            StandardErrorEncoding = encoding ?? new UTF8Encoding(false),
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        configure?.Invoke(start);

        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            throw new LauncherException($"Не удалось запустить '{file}': {ex.Message}", ex);
        }
        process.StandardInput.Close();

        var last = Environment.TickCount64;
        var output = new StringBuilder();
        var error = new StringBuilder();
        // Отдельные потоки: при занятом пуле задержка чтения выглядела бы как молчание процесса.
        var pumps = new[] { Pump(process.StandardOutput, output), Pump(process.StandardError, error) };

        var timedOut = false;
        while (!process.WaitForExit(100))
        {
            if (idle is null || Environment.TickCount64 - Interlocked.Read(ref last) < idle.Value.TotalMilliseconds) continue;
            timedOut = true;
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            break;
        }
        // Дочерний фоновый процесс мог унаследовать вывод и держать его открытым.
        foreach (var pump in pumps) pump.Join(DrainLimit);
        return new ProcessResult(process.ExitCode, Text(output), Text(error), timedOut);

        Thread Pump(StreamReader reader, StringBuilder target)
        {
            var thread = new Thread(() =>
            {
                var buffer = new char[4096];
                try
                {
                    int count;
                    while ((count = reader.Read(buffer)) > 0)
                    {
                        lock (target) target.Append(buffer, 0, count);
                        Interlocked.Exchange(ref last, Environment.TickCount64);
                    }
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { /* Процесс уже завершён. */ }
            }) { IsBackground = true, Name = "Process output" };
            thread.Start();
            return thread;
        }

        static string Text(StringBuilder builder)
        {
            lock (builder) return builder.ToString();
        }
    }

    /// <summary>Ищет программу только в PATH: текущая папка намеренно не учитывается.</summary>
    public static string? FindInPath(string name)
    {
        foreach (var part in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var folder = Environment.ExpandEnvironmentVariables(part.Trim().Trim('"'));
            if (!Path.IsPathFullyQualified(folder)) continue;
            var file = Path.Combine(folder, name);
            if (File.Exists(file)) return file;
        }
        return null;
    }
}
