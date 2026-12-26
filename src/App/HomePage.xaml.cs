using System.Windows;
using System.Windows.Controls;

namespace SnowDepot.App;

/// <summary>Состояние сейвов и запуск игры.</summary>
public sealed partial class HomePage : UserControl
{
    readonly AppHost host;
    int request;

    internal HomePage(AppHost host)
    {
        this.host = host;
        InitializeComponent();
        host.Ui.Progressed += ShowStep;
        host.BusyChanged += ShowBusy;
        host.SettingsChanged += () => AppHost.Start(Refresh());
    }

    /// <summary>Локальное состояние показывается сразу, ответ сервера приходит следом.</summary>
    internal async Task<ServerState?> Refresh()
    {
        if (host.Busy) return null;
        var id = ++request;
        RefreshButton.IsEnabled = false;
        ServerState? state = null;
        var overview = await Task.Run(() => Overview.Read(host.Paths));
        if (id != request || host.Busy) return null;
        Show(overview);
        if (overview.State == OverviewState.Ready)
        {
            ServerText.Text = "Проверяю сервер…";
            string text;
            try
            {
                state = await Task.Run(overview.ReadServer);
                text = state switch
                {
                    ServerState.Synchronized => "Совпадают с сервером.",
                    ServerState.Unsent => "Есть неотправленные сейвы. Они отправятся при следующем запуске игры.",
                    ServerState.NewerOnServer => "На сервере есть более новые сейвы.",
                    _ => "Нет связи с сервером.",
                };
            }
            catch (Exception ex) when (AppHost.IsExpected(ex)) { text = ex.Message; }
            if (id != request) return state;
            ServerText.Text = text;
        }
        RefreshButton.IsEnabled = true;
        return state;
    }

    void Show(Overview overview)
    {
        var ready = overview.State == OverviewState.Ready;
        SaveCard.Visibility = Visible(ready);
        if (overview.Local is { } local)
        {
            SavePlace.Text = local.Summary?.Place ?? "Сохранение игры";
            SaveProgress.Text = local.Summary is null ? "" : WindowUi.Progress(local.Summary);
            SaveProgress.Visibility = Visible(local.Summary is not null);
            SaveOrigin.Text = $"Сохранено {local.Date}, {local.Origin}";
        }
        PlayButton.Visibility = Visible(ready || overview.State == OverviewState.Interrupted);
        PlayButton.Content = ready ? "Играть" : "Восстановить и играть";

        switch (overview.State)
        {
            case OverviewState.NotConfigured:
                Notice("Нужна настройка", "Несколько шагов, и можно играть.", ("Начать настройку", () => host.Go("setup")));
                break;
            case OverviewState.Problem:
                Notice("Пока нельзя играть", overview.Message!,
                    ("Открыть настройки", () => host.Go("settings")), ("Проверить снова", () => AppHost.Start(Refresh())));
                break;
            case OverviewState.Busy:
                Notice("Игра уже идёт", overview.Message!, ("Проверить снова", () => AppHost.Start(Refresh())));
                break;
            case OverviewState.Interrupted:
                Notice("Прошлая игра не завершена", "Компьютер или SnowDepot выключились раньше времени. Сыгранное можно сохранить, а общую папку вернуть на место.",
                    ("Только восстановить", () => AppHost.Start(Execute(x => x.Recover()))));
                break;
            case OverviewState.Ready when host.CanInstall && host.LoadSettings().App.OfferInstall:
                Notice("SnowDepot не установлен", "Установка создаст ярлык в меню «Пуск» и на рабочем столе. Настройки и сейвы останутся на месте, а этот файл можно будет удалить.",
                    ("Установить", () => host.Install(desktopShortcut: true)), ("Оставить так", DeclineInstall));
                break;
            default:
                NoticeCard.Visibility = Visibility.Collapsed;
                break;
        }
    }

    void Notice(string title, string text, params (string Text, Action Action)[] buttons)
    {
        NoticeTitle.Text = title;
        NoticeText.Text = text;
        NoticeButtons.Children.Clear();
        foreach (var (caption, action) in buttons)
        {
            var button = new Button { Content = caption, Margin = new Thickness(0, 0, 8, 0) };
            button.Click += (_, _) => action();
            NoticeButtons.Children.Add(button);
        }
        NoticeCard.Visibility = Visibility.Visible;
    }

    void DeclineInstall()
    {
        var settings = host.LoadSettings();
        settings.App.OfferInstall = false;
        host.SaveSettings(settings);
    }

    void OnRefresh(object sender, RoutedEventArgs e) => AppHost.Start(Refresh());
    void OnPlay(object sender, RoutedEventArgs e) => AppHost.Start(Execute(x => x.Play()));

    internal async Task Execute(Func<Launcher, LauncherResult> action)
    {
        while (!host.Busy)
        {
            ProgressTitle.Text = "Проверяю настройки";
            ProgressText.Text = "";
            var launcher = new Launcher(host.Paths, host.Ui);
            var result = await host.Run(() => action(launcher));
            var success = result == LauncherResult.Success;
            var played = host.EndGame(success);
            var state = await Refresh();
            if (played && success) host.AnnounceGame(sent: state is ServerState.Synchronized or ServerState.NewerOnServer);
            if (success || launcher.Canceled) return;

            host.ShowWindow();
            string[] buttons = launcher.LogFile is null ? ["Повторить", "Закрыть"] : ["Повторить", "Закрыть", "Открыть лог", "Отчёт об ошибке"];
            var choice = AppDialog.Ask(host.Window, "Не получилось",
                launcher.LastError ?? "Подробности в журнале.", null, buttons);
            if (choice == 2) host.OpenFile(launcher.LogFile!);
            if (choice == 3) host.Report(launcher.LastError, launcher.LogFile);
            if (choice != 0) return;
        }
    }

    void ShowBusy()
    {
        ProgressCard.Visibility = Visible(host.Busy);
        // Во время работы прежнее состояние неверно, новое покажет Refresh.
        if (host.Busy) SaveCard.Visibility = NoticeCard.Visibility = Visibility.Collapsed;
        PlayButton.IsEnabled = !host.Busy;
        RefreshButton.IsEnabled = !host.Busy;
        foreach (Button button in NoticeButtons.Children) button.IsEnabled = !host.Busy;
    }

    void ShowStep(LauncherStep step)
    {
        (ProgressTitle.Text, ProgressText.Text) = Describe(step);
    }

    public static (string Title, string Text) Describe(LauncherStep step) => step switch
    {
        LauncherStep.Recover => ("Восстанавливаю прошлую игру", "Общая папка сейвов возвращается на место."),
        LauncherStep.Copy => ("Делаю копию сейвов", "Она останется на этом компьютере."),
        LauncherStep.Sync => ("Сверяю сейвы с сервером", ""),
        LauncherStep.Restore => ("Возвращаю выбранные сейвы", ""),
        LauncherStep.Edit => ("Меняю деньги и опыт", ""),
        LauncherStep.Prepare => ("Подготавливаю сейвы", ""),
        LauncherStep.Game => ("Игра запущена", "Когда выйдешь из игры, сейвы сохранятся сами. Не закрывай SnowDepot."),
        LauncherStep.Save => ("Сохраняю прогресс", "Не выключай компьютер."),
        LauncherStep.Upload => ("Отправляю сейвы на сервер", ""),
        _ => ("Сжимаю историю", "Осталось немного."),
    };

    static Visibility Visible(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
}
