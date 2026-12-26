using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace SnowDepot.App;

/// <summary>Строка «что с сейвами на сервере» с кнопками. Одинаковая на главной и в истории.</summary>
sealed class ServerBar : DockPanel
{
    readonly AppHost host;
    readonly Action<string?> run;
    readonly Action follow;
    readonly Action check;
    /// <summary>Переключение уже начиналось. После неудачи его повторяет игрок, а не программа.</summary>
    bool followed;
    readonly TextBlock mark = AppDialog.Styled("Text", "");
    readonly TextBlock title = AppDialog.Styled("Text", "");
    readonly TextBlock details = AppDialog.Styled("Secondary", "");
    readonly Button sync;
    readonly Button refresh;
    LauncherConfig? config;
    bool onlyHere;
    int request;

    /// <param name="host">Приложение.</param>
    /// <param name="run">Загружает или отправляет сейвы. Получает снимок сервера, на который согласился игрок.</param>
    /// <param name="refresh">Проверяет сервер снова.</param>
    /// <param name="follow">Переключает компьютер на новую ветку первого профиля.</param>
    public ServerBar(AppHost host, Action<string?> run, Action refresh, Action follow)
    {
        (this.follow, check) = (follow, refresh);
        this.host = host;
        this.run = run;
        sync = FormParts.Command("", () => AppHost.Start(Sync()));
        this.refresh = FormParts.Command("Проверить сервер", refresh);
        mark.FontSize = 20;
        mark.FontWeight = title.FontWeight = FontWeights.SemiBold;
        mark.VerticalAlignment = VerticalAlignment.Center;
        mark.Margin = new Thickness(0, 0, 12, 0);
        AutomationProperties.SetLiveSetting(title, AutomationLiveSetting.Polite);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        sync.Margin = new Thickness(0, 0, 8, 0);
        buttons.Children.Add(sync);
        buttons.Children.Add(this.refresh);
        SetDock(buttons, Dock.Right);
        SetDock(mark, Dock.Left);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(title);
        text.Children.Add(details);
        Children.Add(buttons);
        Children.Add(mark);
        Children.Add(text);
        Show("", "Проверяю сервер…", "", null);
    }

    /// <summary>Ответ последней проверки. null — она ещё идёт или не удалась.</summary>
    public ServerView? View { get; private set; }

    /// <summary>Сообщает о начале проверки и об ответе.</summary>
    public event Action? Changed;

    /// <summary>Спрашивает сервер и показывает ответ. null — ответ неизвестен.</summary>
    public async Task<ServerState?> Check(LauncherConfig config)
    {
        var id = ++request;
        this.config = config;
        refresh.IsEnabled = false;
        View = null;
        // Без сервера проверять нечего, прежняя строка верна.
        if (!onlyHere) Show("", "Проверяю сервер…", "", null);
        Changed?.Invoke();
        ServerView? view = null;
        string? error = null;
        string? copy = null;
        try
        {
            view = await Task.Run(() => ServerView.Read(host.Paths, config));
            if (view.State == ServerState.Local) copy = await Task.Run(() => new SaveHistory(host.Paths, config).LastCopy);
        }
        catch (Exception ex) when (AppHost.IsExpected(ex)) { error = ex.Message; }
        if (id != request) return view?.State;
        refresh.IsEnabled = true;
        View = view;
        onlyHere = view?.State == ServerState.Local;
        refresh.Visibility = onlyHere ? Visibility.Collapsed : Visibility.Visible;
        const string good = "SystemFillColorSuccessBrush";
        const string caution = "SystemFillColorCautionBrush";
        switch (view?.State)
        {
            case ServerState.Synchronized:
                Show("✓", "На сервере те же сейвы", $"Всё отправлено, проверено в {DateTime.Now:HH:mm}.", null, good);
                break;
            case ServerState.Local:
                Show("✓", "Сейвы хранятся на этом компьютере", copy is null ? $"Копий пока нет, они появятся в папке {config.Backups}."
                    : $"Последняя копия от {copy}, папка {config.Backups}.", "Подключить GitHub…", good);
                break;
            case ServerState.Unsent:
                Show("↑", $"Ещё не {Count(view.Unsent.Count, "отправлен", "отправлены", "отправлены")}", "Другой компьютер их пока не видит. Они отправятся при следующей игре, можно и сейчас.", "Отправить", caution);
                break;
            case ServerState.NewerOnServer:
                Show("↓", view.New.Count > 0 ? $"На сервере {New(view)}" : "На сервере есть более новые сейвы",
                    view.Problem is { } problem ? "Список прочитать не удалось: " + problem
                        : "«Играть» загрузит последние сама. Можно загрузить сейчас или выбрать другой снимок в «Истории».", "Загрузить…", caution);
                break;
            case ServerState.Diverged:
                Show("⇅", "Здесь и на сервере разные сейвы",
                    $"На сервере {New(view)}, а здесь ещё не {Count(view.Unsent.Count, "отправлен", "отправлены", "отправлены")}. Второй вариант уйдёт в «Отложенные».", "Выбрать…", caution);
                break;
            case ServerState.Removed:
                Show("!", "Профиля на сервере больше нет", "Его удалили на другом компьютере. Здесь сейвы целы.", "Вернуть на сервер", caution);
                break;
            case ServerState.Moved:
                Show("!", "Сейвы перенесли в отдельную ветку", "Это сделали на другом компьютере, сами сейвы прежние. Осталось переключить этот.", "Переключить", caution);
                break;
            case ServerState.Unavailable:
                Show("!", "Нет связи с сервером", view.HasNewer
                    ? $"При прошлой проверке на сервере было {New(view)}."
                    : "Неизвестно, есть ли там более новые сейвы.", null, caution);
                break;
            default:
                Show("!", "Не удалось проверить сервер", error ?? "", null, caution);
                break;
        }
        Changed?.Invoke();
        if (view?.State == ServerState.Moved && !followed && !host.Busy)
        {
            followed = true;
            follow();
        }
        return view?.State;
    }

    /// <summary>Ответ на прежнюю проверку больше не нужен.</summary>
    public void Cancel()
    {
        request++;
        View = null;
    }

    async Task Sync()
    {
        if (View is not { } view || config is null || host.Busy) return;
        if (view.State == ServerState.Local)
        {
            await ServerDialogs.Connect(host);
            // Во время работы страница скрывает прежнее состояние.
            if (!host.Busy) check();
            return;
        }
        if (view.State == ServerState.Moved)
        {
            follow();
            return;
        }
        if (view.State != ServerState.NewerOnServer)
        {
            run(null);
            return;
        }
        // Загрузка заменит сейвы, поэтому сначала видно, что на что.
        var id = request;
        var known = config;
        sync.IsEnabled = false;
        try
        {
            var server = view.New.FirstOrDefault();
            var (local, summary) = await Task.Run(() => (Overview.Read(host.Paths).Local,
                server is null ? null : new SaveHistory(host.Paths, known).ReadServerSummary(server)));
            if (id != request || host.Busy) return;
            var cards = new List<(string, SnapshotInfo)>();
            if (local is not null) cards.Add(("Сейчас", local));
            if (server is not null) cards.Add(("Станет", new(server.Id, server.Date, server.Origin, summary)));
            if (AppDialog.Ask(host.Window, "Загрузить сейвы с сервера?",
                    "Они заменят сейвы на этом компьютере, и следующая игра начнётся с них." +
                    (known.Copies ? " Нынешние останутся в копии на этом компьютере." : ""),
                    WindowUi.Pair([.. cards])(), "Загрузить", "Отмена") == 0) run(view.Head);
        }
        catch (Exception ex) when (AppHost.IsExpected(ex)) { AppDialog.Tell(host.Window, "Не удалось прочитать сейвы", ex.Message); }
        finally { sync.IsEnabled = true; }
    }

    static string New(ServerView view) => view.New.Count == 0 ? "другие сейвы"
        : $"{view.New.Count} {Plural(view.New.Count, "новый снимок", "новых снимка", "новых снимков")}";

    /// <summary>Например «отправлены 2 снимка».</summary>
    static string Count(int count, string one, string few, string many) =>
        $"{Plural(count, one, few, many)} {count} {Plural(count, "снимок", "снимка", "снимков")}";

    static string Plural(int count, string one, string few, string many) => (count % 100, count % 10) switch
    {
        ( >= 11 and <= 14, _) => many,
        (_, 1) => one,
        (_, >= 2 and <= 4) => few,
        _ => many,
    };

    void Show(string sign, string text, string more, string? action, string? brush = null)
    {
        mark.Text = sign;
        mark.Visibility = sign.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (brush is not null) mark.SetResourceReference(TextBlock.ForegroundProperty, brush);
        title.Text = text;
        details.Text = more;
        details.Visibility = more.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        sync.Content = action;
        sync.Visibility = action is null ? Visibility.Collapsed : Visibility.Visible;
    }
}
