using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Input;

namespace SnowDepot.App;

public partial class App : System.Windows.Application
{
    Mutex? single;
    EventWaitHandle? signal;
    RegisteredWaitHandle? listener;
    Tray? tray;
    PowerGuard? power;

    /// <summary>WPF запускает OnStartup сам, как только создан объект App. Тестам настоящее окно не нужно.</summary>
    internal static bool SkipStartup { get; set; }

    /// <summary>Над любой доступной кнопкой указатель превращается в руку. Над недоступной остаётся стрелка.</summary>
    static App() => EventManager.RegisterClassHandler(typeof(System.Windows.Controls.Button), Mouse.QueryCursorEvent, new QueryCursorEventHandler((_, e) =>
    {
        if (e.Handled) return;
        e.Cursor = Cursors.Hand;
        e.Handled = true;
    }));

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

        // Установленная копия открывается, когда скачанная уже закрылась.
        if (e.Args is ["--wait", var previous, ..] && int.TryParse(previous, out var id0)) WaitFor(id0);

        // Одно окно на пользователя: повторный запуск показывает уже открытое.
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(paths.DataRoot.ToUpperInvariant())))[..16];
        signal = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\SnowDepot-Show-{id}");
        single = new Mutex(true, $@"Local\SnowDepot-{id}", out var first);
        if (e.Args is ["--uninstall", ..])
        {
            Uninstall(paths, first);
            Shutdown();
            return;
        }
        if (!first)
        {
            signal.Set();
            Shutdown();
            return;
        }

        PortableGit.Use(paths);
        var host = new AppHost(paths, UpdateController.Create(paths));
        try { host.Setup.RefreshRegistration(); }
        catch (Exception ex) when (AppHost.IsExpected(ex) || ex is System.Security.SecurityException) { /* Повторится при следующем запуске. */ }
        AppHost.ApplyTheme(host.LoadSettings().App.Theme);
        var window = new MainWindow(host);
        MainWindow = window;
        tray = new Tray(host);
        host.Tray = tray;
        power = new PowerGuard(host, window);
        listener = ThreadPool.RegisterWaitForSingleObject(signal, (_, _) => Dispatcher.BeginInvoke(window.BringForward), null, Timeout.Infinite, false);
        DispatcherUnhandledException += (_, x) =>
        {
            x.Handled = true;
            if (AppDialog.Ask(window, "Непредвиденная ошибка", x.Exception.Message, null, "Закрыть", "Отчёт об ошибке") == 1)
                host.Report(x.Exception.ToString(), null);
        };
        // Второй рубеж к PowerGuard: этот запрос WPF получает на своё служебное окно.
        SessionEnding += (_, x) => x.Cancel = host.Busy;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        tray?.Dispose();
        power?.Dispose();
        listener?.Unregister(null);
        signal?.Dispose();
        single?.Dispose();
        base.OnExit(e);
    }

    static void WaitFor(int id)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(id);
            process.WaitForExit(15000);
        }
        catch (ArgumentException) { /* Уже завершён. */ }
    }

    static void Uninstall(AppPaths paths, bool alone)
    {
        var setup = new Installation(InstallLocations.Default(paths), Environment.ProcessPath!);
        AppHost.ApplyTheme(new AppHost(paths, new UpdateController(null)).LoadSettings().App.Theme);
        if (!alone || File.Exists(paths.SessionRecordFile))
        {
            AppDialog.Tell(null, "Пока нельзя удалить", alone
                ? "Прошлая игра не завершена. Открой SnowDepot и восстанови её, иначе сыгранное может потеряться."
                : "Сначала закрой SnowDepot.");
            return;
        }
        if (AppDialog.Ask(null, "Удалить SnowDepot?",
                $"Настройки и сейвы останутся в папке {paths.DataRoot}. Если они не нужны, удали её сам.", null, "Удалить", "Отмена") != 0) return;
        try { setup.Uninstall(); }
        catch (Exception ex) when (AppHost.IsExpected(ex)) { AppDialog.Tell(null, "Не удалось удалить", ex.Message); }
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
