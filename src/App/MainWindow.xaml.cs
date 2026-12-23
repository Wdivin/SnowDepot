using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace SnowDepot.App;

/// <summary>Окно с разделами. Сами операции выполняются страницами через <see cref="AppHost"/>.</summary>
public sealed partial class MainWindow : Window
{
    readonly AppHost host;
    readonly HomePage home;
    readonly LogPage log;
    SettingsPage? settings;
    bool switching;
    bool restart;

    internal MainWindow(AppHost host)
    {
        this.host = host;
        host.Window = this;
        InitializeComponent();
        VersionText.Text = "Версия " + UpdateService.Display(App.CurrentVersion);
        home = new HomePage(host);
        log = new LogPage(host);
        host.Navigate += Show;
        host.PlayRequested += Play;
        host.Updates.Changed += ShowUpdate;
        host.BusyChanged += ShowUpdate;
        Closing += OnClosing;
        Loaded += (_, _) => AppHost.Start(CheckUpdates());
        host.Ui.Progressed += step => { if (step == LauncherStep.Game) host.HideForGame(); };
        Show(File.Exists(host.Paths.SettingsFile) ? "home" : "setup");
    }

    internal object CurrentPage => Page.Content;

    async Task CheckUpdates()
    {
        var app = host.LoadSettings().App;
        if (host.Updates.Supported && app.Updates != UpdateChannel.Off)
            await host.Updates.Check(app.Updates, app.DownloadUpdates);
    }

    void OnMenuChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!switching && Menu.SelectedItem is ListBoxItem { Tag: string page }) Show(page);
    }

    void Show(string page)
    {
        if (Page.Content is SettingsPage open && page != "settings" && !open.Leave())
            page = "settings";
        if (page != "settings") settings = null;
        Page.Content = page switch
        {
            "settings" => settings ??= new SettingsPage(host),
            "log" => log,
            "setup" => new SetupPage(host),
            _ => home,
        };
        switching = true;
        Menu.SelectedItem = Menu.Items.Cast<ListBoxItem>().FirstOrDefault(x => (string)x.Tag == page);
        switching = false;
        if (Page.Content == home) AppHost.Start(home.Refresh());
    }

    void Play()
    {
        if (!File.Exists(host.Paths.SettingsFile))
        {
            Show("setup");
            host.ShowWindow();
            return;
        }
        Show("home");
        if (Page.Content == home) AppHost.Start(home.Execute(x => x.Play()));
        else host.ShowWindow();
    }

    void ShowUpdate()
    {
        var updates = host.Updates;
        // Сообщения «обновлений нет» и ошибки проверки видны в настройках и не отвлекают на главной.
        UpdateBar.Visibility = !host.Busy && updates.State is UpdateState.Available or UpdateState.Downloading or UpdateState.Ready
            ? Visibility.Visible
            : Visibility.Collapsed;
        UpdateText.Text = updates.Text;
        UpdateButton.Content = updates.State == UpdateState.Ready ? "Перезапустить и обновить" : "Скачать";
        UpdateButton.Visibility = updates.State == UpdateState.Downloading ? Visibility.Collapsed : Visibility.Visible;
    }

    void OnUpdate(object sender, RoutedEventArgs e)
    {
        if (host.Updates.State != UpdateState.Ready)
        {
            AppHost.Start(host.Updates.Download());
            return;
        }
        restart = true;
        Close();
        restart = false;
    }

    void OnClosing(object? sender, CancelEventArgs e)
    {
        if (host.Busy)
        {
            e.Cancel = true;
            if (host.Tray is null)
                AppDialog.Tell(this, "Подожди немного", "SnowDepot следит за игрой и сейвами. Закрыть его можно, когда операция завершится.");
            else
            {
                Hide();
                host.Notify("SnowDepot продолжает работать", "Он сохранит сейвы, когда игра закончится.");
            }
            return;
        }
        if (Page.Content is SettingsPage open && !open.Leave())
        {
            e.Cancel = true;
            return;
        }
        if (!host.Exiting && !restart && host.Tray is not null && host.LoadSettings().App.CloseToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        host.Updates.Cancel();
        try
        {
            if (host.Updates.Install(restart) || !restart) return;
            e.Cancel = true;
            AppDialog.Tell(this, "Обновление отложено", "Сначала заверши или восстанови прошлую игру.");
        }
        catch (Exception ex) { AppDialog.Tell(this, "Обновление не установлено", ex.Message); }
    }

    public void BringForward() => host.ShowWindow();
}
