using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;

namespace SnowDepot.App;

public partial class App : Application
{
    Mutex? single;
    EventWaitHandle? signal;
    RegisteredWaitHandle? listener;

    /// <summary>WPF запускает OnStartup сам, как только создан объект App. Тестам настоящее окно не нужно.</summary>
    internal static bool SkipStartup { get; set; }

    public static Version CurrentVersion => typeof(App).Assembly.GetName().Version!;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (SkipStartup) return;
        AppPaths paths;
        try { paths = AppPaths.FromEnvironment(); }
        catch (LauncherException ex)
        {
            MessageBox.Show(ex.Message, "SnowDepot");
            Shutdown(1);
            return;
        }

        if (e.Args is ["--install", var parent, var name, ..])
        {
            InstallUpdate(paths, int.Parse(parent), name, e.Args.Contains("--restart"));
            Shutdown();
            return;
        }

        // Одно окно на пользователя: повторный запуск показывает уже открытое.
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(paths.DataRoot.ToUpperInvariant())))[..16];
        signal = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\SnowDepot-Show-{id}");
        single = new Mutex(true, $@"Local\SnowDepot-{id}", out var first);
        if (!first)
        {
            signal.Set();
            Shutdown();
            return;
        }

        var host = new AppHost(paths, UpdateController.Create(paths));
        AppHost.ApplyTheme(host.LoadSettings().App.Theme);
        var window = new MainWindow(host);
        MainWindow = window;
        listener = ThreadPool.RegisterWaitForSingleObject(signal, (_, _) => Dispatcher.BeginInvoke(window.BringForward), null, Timeout.Infinite, false);
        DispatcherUnhandledException += (_, x) =>
        {
            x.Handled = true;
            AppDialog.Tell(window, "Непредвиденная ошибка", x.Exception.Message);
        };
        // Windows покажет, что программа занята, и даст отменить выключение.
        SessionEnding += (_, x) => x.Cancel = host.Busy;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        listener?.Unregister(null);
        signal?.Dispose();
        single?.Dispose();
        base.OnExit(e);
    }

    static void InstallUpdate(AppPaths paths, int parent, string name, bool restart)
    {
        var target = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(Environment.ProcessPath!)!)!, Path.GetFileName(name));
        try { target = UpdateService.Install(paths, Environment.ProcessPath!, parent, name); }
        catch (Exception ex)
        {
            MessageBox.Show($"Обновление не установлено, осталась прежняя версия.\n\n{ex.Message}", "SnowDepot");
        }
        if (restart && File.Exists(target))
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(target)!,
            })?.Dispose();
    }
}
