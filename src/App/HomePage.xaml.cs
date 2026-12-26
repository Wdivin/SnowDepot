using System.Windows;
using System.Windows.Controls;

namespace SnowDepot.App;

/// <summary>Состояние сейвов и запуск игры.</summary>
public sealed partial class HomePage : UserControl
{
    readonly AppHost host;
    readonly ServerBar server;
    int request;

    internal HomePage(AppHost host)
    {
        this.host = host;
        InitializeComponent();
        server = new ServerBar(host, expected => AppHost.Start(Execute(x => x.Sync(expected))), () => AppHost.Start(Refresh()), () => AppHost.Start(Execute(x => x.FollowSeparation())));
        ServerPlace.Child = server;
        host.Ui.Progressed += ShowStep;
        host.BusyChanged += ShowBusy;
        host.SettingsChanged += () => AppHost.Start(Refresh());
    }

    /// <summary>Локальное состояние показывается сразу, ответ сервера приходит следом.</summary>
    internal async Task<ServerState?> Refresh()
    {
        if (host.Busy) return null;
        var id = ++request;
        var overview = await Task.Run(() => Overview.Read(host.Paths));
        if (id != request || host.Busy) return null;
        Show(overview);
        if (overview.State != OverviewState.Ready) return null;
        var state = await server.Check(overview.Config!);
        // Вместе с ответом сервера могли измениться имена.
        if (id == request && !host.Busy)
        {
            var names = ProfileNames.Known(host.Paths);
            ShowProfile(names.Of(overview.Config!.ProfileId), names.Count);
        }
        return state;
    }

    void ShowProfile(string name, int count)
    {
        ProfileName.Text = name;
        ProfileAvatar.Child = FormParts.Avatar(name, accent: true);
        ProfileButton.Content = count > 1 ? "Сменить…" : "Профили…";
        PlayButton.Content = count > 1 ? "Играть: " + name : "Играть";
    }

    void OnProfiles(object sender, RoutedEventArgs e) => host.Go("profiles");

    void Show(Overview overview)
    {
        var ready = overview.State == OverviewState.Ready;
        SaveCard.Visibility = Visible(ready);
        if (overview.Local is { } local)
        {
            SavePlace.Text = local.Summary?.Place ?? (local.Fresh ? "Новая игра" : "Сохранение игры");
            SaveProgress.Text = local.Summary is null ? "" : WindowUi.Progress(local.Summary);
            SaveProgress.Visibility = Visible(local.Summary is not null);
            SaveOrigin.Text = $"Сохранено {local.Date}, {local.Origin}";
        }
        PlayButton.Visibility = Visible(ready || overview.State == OverviewState.Interrupted);
        if (ready) ShowProfile(overview.Profile, overview.Profiles);
        else PlayButton.Content = "Восстановить и играть";

        switch (overview.State)
        {
            case OverviewState.NotConfigured:
                Notice("Нужна настройка", "Несколько шагов, и можно играть.", ("Начать настройку", () => host.Go("setup")));
                break;
            case OverviewState.Problem when overview.GitMissing:
                Notice("Нужен Git", $"{overview.Message} SnowDepot может скачать его сам ({host.Git.Package.SizeText}) и держать в своей папке.",
                    ("Скачать Git", () => AppHost.Start(DownloadGit())), ("Проверить снова", () => AppHost.Start(Refresh())));
                break;
            case OverviewState.Problem:
                Notice("Пока нельзя играть", overview.Message!,
                    ("Открыть настройки", () => host.Go("settings")), ("Проверить снова", () => AppHost.Start(Refresh())));
                break;
            case OverviewState.Busy:
                Notice("Игра уже идёт", overview.Message!, ("Проверить снова", () => AppHost.Start(Refresh())));
                break;
            case OverviewState.Interrupted:
                Notice("Прошлая игра не завершена", "Компьютер или SnowDepot выключились раньше времени. Сыгранное можно сохранить" +
                    (overview.Profiles > 1 ? $" в профиль «{overview.Profile}»" : "") + ", а общую папку вернуть на место.",
                    ("Только восстановить", () => AppHost.Start(Execute(x => x.Recover()))));
                break;
            case OverviewState.Ready when host.CanInstall && host.LoadSettings().App.OfferInstall:
                Notice("SnowDepot не установлен", "Установка создаст ярлык в меню «Пуск» и на рабочем столе. Настройки и сейвы останутся на месте, а этот файл можно будет удалить.",
                    ("Установить", () => host.Install(desktopShortcut: true)), ("Оставить так", DeclineInstall));
                break;
            case OverviewState.Ready when overview.InMain && host.LoadSettings().App.OfferSeparate:
                Notice("Сейвы лежат в общей ветке main", "Первому профилю можно дать свою ветку, как у остальных. Сейвы не изменятся, а на странице репозитория появится описание.",
                    ("Перенести…", () => AppHost.Start(Separate())), ("Оставить так", DeclineSeparate));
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

    async Task DownloadGit()
    {
        if (host.Busy) return;
        (ProgressTitle.Text, ProgressText.Text) = ("Скачиваю Git", "");
        try { await host.DownloadGit(text => ProgressText.Text = text); }
        catch (Exception ex) when (AppHost.IsExpected(ex)) { AppDialog.Tell(host.Window, "Git не скачан", ex.Message); }
        await Refresh();
    }

    async Task Separate()
    {
        if (await SeparateDialog.Run(host) is not null) await Refresh();
    }

    void DeclineSeparate()
    {
        var settings = host.LoadSettings();
        settings.App.OfferSeparate = false;
        host.SaveSettings(settings);
    }

    void DeclineInstall()
    {
        var settings = host.LoadSettings();
        settings.App.OfferInstall = false;
        host.SaveSettings(settings);
    }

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
            if (played && success) host.AnnounceGame(state);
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
        if (host.Busy)
        {
            SaveCard.Visibility = NoticeCard.Visibility = Visibility.Collapsed;
            server.Cancel();
        }
        PlayButton.IsEnabled = !host.Busy;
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
        LauncherStep.Separate => ("Переношу профиль в отдельную ветку", "Сейвы при этом не меняются."),
        LauncherStep.Connect => ("Подключаю GitHub", "Отправляются все профили с историей. Первый раз это может занять несколько минут."),
        LauncherStep.Create => ("Создаю профиль", ""),
        LauncherStep.Download => ("Загружаю профиль с сервера", "Первый раз это может занять пару минут."),
        LauncherStep.Switch => ("Меняю профиль", ""),
        _ => ("Сжимаю историю", "Осталось немного."),
    };

    static Visibility Visible(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
}
