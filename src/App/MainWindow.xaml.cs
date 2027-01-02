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
        host.Ui.Progressed += step =>
        {
            if (step == LauncherStep.Game) host.HideForGame();
            if (step == LauncherStep.Save) host.ReturnFromGame();
        };
        Show(!File.Exists(host.Paths.SettingsFile) ? "setup"
            : host.LoadSettings().App.AskProfile && ProfileNames.Known(host.Paths).Count > 1 ? "profiles" : "home");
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
        var target = page;
        if (Page.Content is SettingsPage open && page != "settings" && !open.Leave(() => { if (Page.Content == open) Show(target); }))
            page = "settings";
        if (page != "settings") settings = null;
        Page.Content = page switch
        {
            "settings" => settings ??= new SettingsPage(host),
            "log" => log,
            "history" => new HistoryPage(host),
            "profiles" => new ProfilesPage(host),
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
        // «Обновлений нет» и ошибки проверки видны в настройках и не отвлекают на главной.
        var visible = !host.Busy && updates.Version is not null &&
            updates.State is UpdateState.Available or UpdateState.Downloading or UpdateState.Ready or UpdateState.Failed;
        UpdateBar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) return;

        var current = UpdateService.Display(App.CurrentVersion);
        string button;
        (UpdateIcon.Text, UpdateTitle.Text, UpdateText.Text, button) = updates.State switch
        {
            UpdateState.Downloading => ("\uE896", $"Скачиваю обновление {updates.Version}",
                updates.Progress.Received == 0 ? "Играть можно и сейчас." : $"{updates.Progress.Details}. Играть можно и сейчас.", ""),
            UpdateState.Ready => ("\uE73E", $"Обновление {updates.Version} скачано",
                "Установится само, когда закроешь SnowDepot. Можно и сейчас, это несколько секунд.", "Обновить сейчас"),
            UpdateState.Failed => ("\uE7BA", $"Обновление {updates.Version} не скачалось", updates.Problem ?? "", "Повторить"),
            _ => ("\uE896", $"Найдено обновление {updates.Version}", $"У тебя версия {current}. Настройки и сейвы останутся на месте.", "Скачать"),
        };
        UpdateButton.Content = button;
        UpdateButton.Visibility = button.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateProgress.Visibility = updates.State == UpdateState.Downloading ? Visibility.Visible : Visibility.Collapsed;
        UpdateProgress.IsIndeterminate = updates.Progress.Percent is null;
        UpdateProgress.Value = updates.Progress.Percent ?? 0;
    }

    void OnUpdateNews(object sender, RoutedEventArgs e) => host.OpenUrl(UpdateService.PageOf(host.Updates.Version!));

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
