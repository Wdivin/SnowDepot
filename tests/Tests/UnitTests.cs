using System.Diagnostics;

namespace SnowDepot.Tests;

public sealed class ProcessRunnerTests
{
    [Fact]
    public void Silent_process_is_stopped()
    {
        var watch = Stopwatch.StartNew();
        var result = ProcessRunner.Run("cmd.exe", ["/c", "ping -n 30 127.0.0.1 >nul"], TimeSpan.FromSeconds(1));
        Assert.True(result.TimedOut);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Slow_process_with_progress_is_not_stopped()
    {
        // Вывод идёт раз в секунду, поэтому предел тишины в две с половиной не наступает.
        var result = ProcessRunner.Run("ping.exe", ["-n", "5", "127.0.0.1"], TimeSpan.FromSeconds(2.5));
        Assert.False(result.TimedOut);
        Assert.Equal(0, result.ExitCode);
    }
}

public sealed class LogTests
{
    sealed class Recorder : ILauncherUi
    {
        public List<string> Messages { get; } = [];
        public void Report(LogLevel level, string message) => Messages.Add(message);
        public void Progress(LauncherStep step) { }
        public bool AskPlayOffline(SnapshotInfo local) => false;
        public bool AskAcceptServer(SnapshotInfo server, SnapshotInfo local) => false;
        public ConflictChoice AskConflict(SnapshotInfo server, SnapshotInfo offline) => ConflictChoice.Server;
    }

    [Fact]
    public void Credentials_are_hidden()
    {
        var ui = new Recorder();
        new LogWriter(ui).Info("fatal: https://name:secret@github.com/x/y.git not found");
        Assert.Equal("fatal: https://***@github.com/x/y.git not found", Assert.Single(ui.Messages));
    }

    [Fact]
    public async Task Briefly_opened_file_is_still_replaced()
    {
        var file = Path.Combine(Path.GetTempPath(), "SnowDepot-tests-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            // Запись повторяется около секунды. Если компьютер задержал сам тест дольше, попытка ничего не доказывает.
            for (var attempt = 1; ; attempt++)
            {
                AtomicFile.Write(file, "1");
                Task write;
                var held = Stopwatch.StartNew();
                using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    write = Task.Run(() => AtomicFile.Write(file, "2"));
                    await Task.Delay(200);
                    Assert.True(!write.IsCompleted || held.ElapsedMilliseconds > 800);
                }
                if (held.ElapsedMilliseconds > 800 && attempt < 10)
                {
                    await Task.WhenAny(write);
                    continue;
                }
                await write;
                Assert.Equal("2", File.ReadAllText(file));
                break;
            }
        }
        finally { File.Delete(file); }
    }
}
