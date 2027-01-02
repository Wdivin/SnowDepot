using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Microsoft.Win32;
using SnowDepot.App;

namespace SnowDepot.Tests;

/// <summary>Вкладки, мастер, установка, поведение окна во время игры и отчёт.</summary>
public sealed partial class WindowTests
{
    sealed class NoReleases : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    /// <summary>Как у готовой программы, но без сети.</summary>
    static UpdateController Released(Sandbox box) => new(new UpdateService(box.Paths, box.GameExe, new Version(0, 3, 0, 0),
        new UpdateTransfer(new HttpClient(new NoReleases()), TimeSpan.FromSeconds(5), TimeSpan.Zero)));

    [Fact]
    public Task Every_settings_tab_fits_without_scrolling() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        using var screen = new Screen(box, Released(box), []);
        await screen.OpenSettings("Игра");
        var tabs = screen.All<TabControl>().Single();
        foreach (var tab in tabs.Items.Cast<TabItem>().ToList())
        {
            var name = (string)tab.Header;
            screen.Tab(name);
            await UiThread.Shot(screen.Window, "tab-" + name);
            var scroll = (ScrollViewer)tab.Content;
            Assert.True(scroll.ScrollableHeight < 1, $"Вкладка «{name}» не помещается: лишние {scroll.ScrollableHeight:0} точек.");
        }
    });

    [Fact]
    public Task Author_and_terms_are_shown() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        using var screen = new Screen(box, "Закрыть");
        await screen.OpenSettings("О программе");
        Assert.True(screen.Shows("Автор: Wdivin"));
        Assert.True(screen.Shows("на свой страх и риск"));
        await screen.Click("Лицензия MIT");
        var license = About.ReadLicense();
        Assert.Contains("Copyright (c) 2026 Wdivin", license);
        Assert.EndsWith("SOFTWARE.", license);
        Assert.Contains(".NET Foundation", screen.Dialogs[0].Message);
        await ShotDialog(screen.Dialogs[0], "dialog-license");
    });

    [Fact]
    public Task Settings_reopen_on_the_last_tab() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        using var screen = new Screen(box);
        await screen.OpenSettings("Окно");
        screen.Host.Go("home");
        screen.Host.Go("settings");
        await screen.Until(() => screen.Shows("Во время игры"), "вкладка «Окно»");
    });

    [Fact]
    public Task Settings_opened_before_the_wizard_keep_its_result() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        File.Delete(box.Paths.SettingsFile);
        using var screen = new Screen(box);
        await screen.OpenSettings("Игра");
        Assert.Equal("", screen.Field("Файл игры").Text);
        screen.Host.Go("home");
        box.SaveSettings();
        await screen.OpenSettings("Игра");
        await screen.Until(() => screen.Field("Файл игры").Text == box.GameExe, "свежие настройки");
        screen.Field("Параметры запуска").Text = "-test";
        Assert.True(await screen.Settings.Save());
        Assert.Equal(box.GameExe, Settings.Load(box.Paths.SettingsFile).Folders.GameExe);
    });

    [Fact]
    public Task Wizard_creates_the_first_repository() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        var server = Path.Combine(box.Root, "empty.git");
        Sandbox.Git(box.Root, "init", "--quiet", "--bare", server);
        Directory.Move(box.Repo, Path.Combine(box.Root, "unused"));
        File.Delete(box.Paths.SettingsFile);
        File.WriteAllText(Path.Combine(box.Shared, "save.cfg"), "5");
        using var screen = new Screen(box);

        await screen.Until(() => screen.Shows("Где хранить сейвы?"), "место");
        Assert.True(screen.Shows("на свой страх и риск"));
        await UiThread.Shot(screen.Window, "wizard-place");
        await screen.Click("Далее");
        await UiThread.Shot(screen.Window, "wizard-git");
        screen.Field("Имя").Text = "";
        await screen.Click("Далее");
        Assert.True(screen.Shows("Укажи имя и почту"));
        screen.Field("Имя").Text = "Игрок";
        screen.Field("Почта").Text = "player@example.invalid";
        screen.Field("Название этого компьютера").Text = "Дом";
        await screen.Click("Далее");
        screen.Field("Файл игры").Text = Path.Combine(box.Root, "нет.exe");
        await screen.Click("Далее");
        Assert.True(screen.Shows("Такого файла нет."));
        await UiThread.Shot(screen.Window, "wizard-game");
        screen.Field("Файл игры").Text = box.GameExe;
        Assert.False(screen.Shows("на свой страх и риск"));
        var foreign = Path.Combine(box.Root, "чужая");
        Directory.CreateDirectory(foreign);
        File.WriteAllText(Path.Combine(foreign, "отчёт.txt"), "1");
        foreach (var (wrong, message) in new[] { (Path.Combine(box.Root, "нет", "remote"), "Папка сейвов не найдена"), (foreign, "нет сохранений SnowRunner") })
        {
            screen.Field("Папка сейвов").Text = wrong;
            await screen.Click("Далее");
            Assert.True(screen.Shows(message), message);
        }
        screen.Field("Папка сейвов").Text = box.Shared + "\\";
        await screen.Click("Далее");
        await UiThread.Shot(screen.Window, "wizard-saves");

        // Ошибка оставляет на том же шаге и ничего не записывает.
        screen.Field("Адрес репозитория").Text = Path.Combine(box.Root, "нет.git");
        await screen.Click("Далее");
        await screen.Until(() => screen.Shows("Сервер не принял запрос"), "ошибка адреса");
        Assert.False(File.Exists(box.Paths.SettingsFile));
        screen.Field("Адрес репозитория").Text = server;
        screen.All<RadioButton>().Last().IsChecked = true;
        await screen.Click("Далее");
        await screen.Until(() => screen.Shows("Всё готово"), "готово");
        await UiThread.Shot(screen.Window, "wizard-done");

        var branch = Sandbox.Git(server, "for-each-ref", "--format=%(refname:strip=2)", "refs/heads/profile/");
        Assert.Equal("5", Sandbox.Git(server, "show", branch + ":remote/save.cfg"));
        Assert.Null(Settings.Load(box.Paths.SettingsFile).Folders.SharedSaves);
        Assert.Contains("[Дом]", Sandbox.Git(server, "log", "-1", "--format=%s", branch));
        await screen.Click("На главную");
        await screen.Click("Играть");
        await screen.Until(() => screen.Tray.Messages.Any(x => x.Contains("отправлены")), "игра");
        Assert.Equal("6", Sandbox.Git(server, "show", branch + ":remote/save.cfg"));
    });

    [Fact]
    public Task Wizard_installs_first() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        File.Delete(box.Paths.SettingsFile);
        using var screen = new Screen(box, Released(box), []);
        try
        {
            await screen.Until(() => screen.Shows("Добро пожаловать"), "приветствие");
            await UiThread.Shot(screen.Window, "wizard-install");
            await screen.Click("Установить");
            var exe = Path.Combine(box.Root, "Programs", "SnowDepot.exe");
            Assert.Equal([exe], screen.Opened);
            Assert.True(File.Exists(exe));
            Assert.True(File.Exists(Path.Combine(box.Root, "Desktop", "SnowDepot.lnk")));
            Assert.False(screen.Window.IsVisible);
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(@"Software\SnowDepot-tests-" + Path.GetFileName(box.Root), false); }
    });

    [Fact]
    public Task Installation_offer_can_be_declined() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        using var screen = new Screen(box, Released(box), []);
        await screen.Until(() => screen.Shows("SnowDepot не установлен"), "предложение");
        await UiThread.Shot(screen.Window, "offer");
        await screen.Click("Оставить так");
        await screen.Until(() => !screen.Shows("SnowDepot не установлен"), "отказ");
        Assert.False(Settings.Load(box.Paths.SettingsFile).App.OfferInstall);
    });

    [Theory]
    [InlineData(AfterGame.Show, true)]
    [InlineData(AfterGame.Tray, false)]
    public Task Window_after_the_game_follows_settings(AfterGame after, bool visible) => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        box.Settings.App.AfterGame = after;
        box.SaveSettings();
        using var screen = new Screen(box);
        await screen.Click("Играть");
        await screen.Until(() => screen.Tray.Messages.Count == 1, "уведомление");
        Assert.Contains("отправлены на сервер", screen.Tray.Messages[0]);
        Assert.Equal(visible, screen.Window.IsVisible);
    });

    /// <summary>Сохранение и отправка видны сразу после выхода из игры, а не когда всё уже закончилось.</summary>
    [Theory]
    [InlineData(GameWindow.Tray, false)]
    [InlineData(GameWindow.Minimize, false)]
    [InlineData(GameWindow.Tray, true)]
    public Task Window_returns_before_the_saves_are_sent(GameWindow during, bool hideAgain) => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        box.Settings.App.DuringGame = during;
        box.SaveSettings();
        using var screen = new Screen(box);
        bool Away() => !screen.Window.IsVisible || screen.Window.WindowState == WindowState.Minimized;
        File.WriteAllText(box.HoldFile, "");
        await screen.Click("Играть");
        await screen.Until(Away, "окно убрано");
        await screen.Until(() => screen.Shows("Игра запущена"), "игра");

        var returned = 0;
        bool? working = null;
        void Watch()
        {
            if (Away()) return;
            returned++;
            working ??= screen.Host.Busy;
            if (hideAgain) screen.Window.Dispatcher.BeginInvoke(screen.Window.Hide);
        }
        screen.Window.IsVisibleChanged += (_, _) => Watch();
        screen.Window.StateChanged += (_, _) => Watch();
        File.Delete(box.HoldFile);
        await screen.Until(() => screen.Tray.Messages.Count == 1, "уведомление");
        Assert.True(working);
        Assert.Equal(1, returned);
        Assert.Equal(hideAgain, Away());
        Assert.Equal("1", box.ServerSave);
    });

    [Fact]
    public Task Program_can_close_itself_after_the_game() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        box.Settings.App.AfterGame = AfterGame.Exit;
        box.SaveSettings();
        using var screen = new Screen(box);
        var closed = false;
        screen.Window.Closed += (_, _) => closed = true;
        await screen.Click("Играть");
        await screen.Until(() => closed, "выход");
        Assert.Equal("1", box.ServerSave);
    });

    [Fact]
    public Task Close_button_can_hide_the_window() => UiThread.Run(() =>
    {
        using var box = new Sandbox();
        box.Settings.App.CloseToTray = true;
        box.SaveSettings();
        using var screen = new Screen(box);
        screen.Window.Close();
        Assert.False(screen.Window.IsVisible);
        screen.Host.ShowWindow();
        Assert.True(screen.Window.IsVisible);
        return Task.CompletedTask;
    });

    [Fact]
    public Task Window_returns_maximized_and_above_others() => UiThread.Run(() =>
    {
        using var box = new Sandbox();
        using var screen = new Screen(box);
        screen.Window.WindowState = WindowState.Maximized;
        screen.Window.WindowState = WindowState.Minimized;
        var other = new Window { Width = 200, Height = 100 };
        UiThread.ShowHidden(other);
        Assert.False(IsAbove(screen.Window, other));
        screen.Host.ShowWindow();
        Assert.Equal(WindowState.Maximized, screen.Window.WindowState);
        Assert.True(IsAbove(screen.Window, other));
        Assert.False(screen.Window.Topmost);
        other.Close();
        return Task.CompletedTask;
    });

    static bool IsAbove(Window upper, Window lower)
    {
        const uint next = 2;
        var target = new WindowInteropHelper(lower).Handle;
        for (var x = GetWindow(new WindowInteropHelper(upper).Handle, next); x != IntPtr.Zero; x = GetWindow(x, next))
            if (x == target) return true;
        return false;
    }

    [DllImport("user32.dll")]
    static extern IntPtr GetWindow(IntPtr window, uint command);

    [DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool ShutdownBlockReasonQuery(IntPtr window, char[]? reason, ref uint size);

    [Fact]
    public Task Shutdown_waits_for_the_saves() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        using var screen = new Screen(box);
        var handle = new WindowInteropHelper(screen.Window).Handle;
        bool Allowed() => SendMessage(handle, 0x11, IntPtr.Zero, IntPtr.Zero) != IntPtr.Zero;
        bool HasReason()
        {
            uint size = 0;
            return ShutdownBlockReasonQuery(handle, null, ref size);
        }

        await screen.Until(() => screen.Shows("На сервере те же сейвы"), "состояние");
        Assert.True(Allowed());
        File.WriteAllText(box.HoldFile, "");
        await screen.Click("Играть");
        await screen.Until(() => !screen.Window.IsVisible, "игра");
        Assert.False(Allowed());
        Assert.True(HasReason());
        File.Delete(box.HoldFile);
        await screen.Until(() => screen.Tray.Messages.Count == 1, "конец игры");
        Assert.True(Allowed());
        Assert.False(HasReason());
    });

    [Fact]
    public Task Failure_report_is_shown_before_copying() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        using var screen = new Screen(box, "Отчёт об ошибке", "Скопировать и открыть GitHub");
        await screen.Until(() => screen.Shows("На сервере те же сейвы"), "состояние");
        File.Delete(box.GameExe);
        await screen.Click("Играть");
        await screen.Until(() => screen.Copied is not null && !screen.Host.Busy, "отчёт");
        Assert.Equal([ErrorReport.IssuesPage], screen.Opened);
        Assert.Contains("Файл игры не найден: <файл игры>", screen.Copied);
        Assert.DoesNotContain(box.Root, screen.Copied, StringComparison.OrdinalIgnoreCase);
        await ShotDialog(screen.Dialogs[1], "dialog-report");
    });
}
