using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace SnowDepot.App;

/// <summary>Прежние сейвы и возврат к ним. Список читается с этого компьютера и не ждёт сервера.</summary>
sealed class HistoryPage : UserControl
{
    /// <summary>Вкладка одного вида вариантов.</summary>
    sealed record Section(HistoryKind Kind, string Title, string Hint, TabItem Tab, ListBox List);

    readonly AppHost host;
    readonly List<Section> sections = [];
    readonly TabControl tabs = new();
    readonly TextBlock status = AppDialog.Styled("Text", "");
    readonly ProgressBar progress = new() { IsIndeterminate = true, Margin = new Thickness(0, 0, 0, 8), Visibility = Visibility.Collapsed };
    readonly ServerBar server;
    readonly Button restore;
    readonly Button edit;
    readonly Button delete;
    readonly Button show;
    // Содержимое варианта не меняется, поэтому повторно не читается.
    readonly Dictionary<string, SaveSummary?> summaries = [];
    LauncherConfig? config;
    int request;

    public HistoryPage(AppHost host)
    {
        this.host = host;
        restore = FormParts.Command("Вернуть эти сейвы…", () => AppHost.Start(Restore()), accent: true);
        edit = FormParts.Command("Изменить деньги и опыт…", () => AppHost.Start(Edit()));
        edit.ToolTip = "Меняет текущие сейвы, а не выбранный снимок.";
        delete = FormParts.Command("Удалить…", () => AppHost.Start(Delete()));
        show = FormParts.Command("Открыть папку", () => host.OpenFolder(Path.GetDirectoryName(Selected!.Id)!));
        AddSection(HistoryKind.Snapshot, "Снимки", "Появляются после каждой игры и общие для всех твоих компьютеров.");
        AddSection(HistoryKind.Copy, "Копии", "Архивы на этом компьютере. Делаются перед каждой игрой, старые удаляются сами.");
        AddSection(HistoryKind.Variant, "Отложенные", "Варианты, которые ты не выбрал, когда на двух компьютерах оказались разные сейвы.");
        tabs.SelectionChanged += (_, _) => ShowState();

        var top = new StackPanel();
        top.Children.Add(AppDialog.Styled("PageTitle", "История"));
        server = new ServerBar(() => AppHost.Start(Sync()), () => AppHost.Start(CheckServer())) { Margin = new Thickness(0, 0, 0, 12), Visibility = Visibility.Collapsed };
        top.Children.Add(server);
        var bottom = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        AutomationProperties.SetName(progress, "Ход работы");
        bottom.Children.Add(progress);
        bottom.Children.Add(status);
        bottom.Children.Add(FormParts.Row(restore, edit, delete, show));
        var layout = new DockPanel { Margin = new Thickness(24, 20, 24, 12) };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        layout.Children.Add(top);
        layout.Children.Add(bottom);
        layout.Children.Add(tabs);
        Content = layout;

        Loaded += (_, _) =>
        {
            host.BusyChanged += OnBusy;
            host.Ui.Progressed += OnStep;
            OnBusy();
        };
        Unloaded += (_, _) =>
        {
            host.BusyChanged -= OnBusy;
            host.Ui.Progressed -= OnStep;
            request++;
            server.Cancel();
        };
    }

    Section CurrentSection => sections[Math.Max(0, tabs.SelectedIndex)];
    HistoryItem? Selected => (CurrentSection.List.SelectedItem as ListBoxItem)?.Tag as HistoryItem;

    void AddSection(HistoryKind kind, string title, string hint)
    {
        var list = new ListBox { BorderThickness = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(list, title);
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        list.SelectionChanged += (_, _) => ShowState();
        var text = AppDialog.Styled("Secondary", hint);
        text.Margin = new Thickness(12, 12, 12, 8);
        var panel = new DockPanel();
        DockPanel.SetDock(text, Dock.Top);
        panel.Children.Add(text);
        panel.Children.Add(list);
        var tab = new TabItem { Header = title, Content = panel };
        tabs.Items.Add(tab);
        sections.Add(new(kind, title, hint, tab, list));
    }

    // ---- список ----

    async Task Reload()
    {
        var id = ++request;
        IReadOnlyList<HistoryItem> items;
        try
        {
            var next = await Task.Run(() =>
            {
                var resolved = LauncherConfig.Resolve(host.LoadSettings(), host.Paths);
                if (!AppHost.HasRepository(resolved.Repository)) throw new LauncherException("История появится, когда будет настроен личный репозиторий.");
                return (Config: resolved, Items: new SaveHistory(host.Paths, resolved).Read());
            });
            if (id != request) return;
            (config, items) = next;
        }
        catch (Exception ex) when (AppHost.IsExpected(ex))
        {
            if (id != request) return;
            foreach (var section in sections) section.List.Items.Clear();
            server.Visibility = Visibility.Collapsed;
            status.Text = ex.Message;
            ShowState();
            return;
        }

        var rows = new List<(HistoryItem Item, TextBlock Place, TextBlock Progress)>();
        foreach (var section in sections)
        {
            section.List.Items.Clear();
            foreach (var item in items.Where(x => x.Kind == section.Kind))
            {
                var (row, place, details) = Row(item);
                section.List.Items.Add(row);
                rows.Add((item, place, details));
            }
            section.Tab.Header = section.List.Items.Count == 0 ? section.Title : $"{section.Title} ({section.List.Items.Count})";
        }
        ShowState();
        server.Visibility = Visibility.Visible;
        AppHost.Start(CheckServer());

        var history = new SaveHistory(host.Paths, config);
        foreach (var (item, place, details) in rows)
        {
            if (!summaries.TryGetValue(item.Id, out var summary))
            {
                try { summary = await Task.Run(() => history.ReadSummary(item)); }
                catch (Exception ex) when (AppHost.IsExpected(ex)) { /* Вариант виден и без подробностей. */ }
                if (id != request) return;
                summaries[item.Id] = summary;
            }
            place.Text = summary?.Place ?? "Сохранение игры";
            details.Text = summary is null ? "" : WindowUi.Progress(summary);
            if (item.Current) ShowState();
        }
    }

    static (ListBoxItem Row, TextBlock Place, TextBlock Details) Row(HistoryItem item)
    {
        var place = AppDialog.Styled("Text", "…");
        place.FontWeight = FontWeights.SemiBold;
        var details = AppDialog.Styled("Text", "");
        var left = new StackPanel();
        left.Children.Add(place);
        left.Children.Add(details);
        var right = new StackPanel { Margin = new Thickness(16, 0, 0, 0) };
        var date = AppDialog.Styled("Text", item.Date);
        var origin = AppDialog.Styled("Secondary", item.Current ? $"Текущие, {item.Origin}" : item.Origin);
        date.TextAlignment = origin.TextAlignment = TextAlignment.Right;
        right.Children.Add(date);
        right.Children.Add(origin);
        Grid.SetColumn(right, 1);
        var row = new ListBoxItem
        {
            Tag = item,
            Padding = new Thickness(12, 8, 12, 8),
            Content = new Grid { ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } }, Children = { left, right } },
        };
        AutomationProperties.SetName(row, $"{item.Date}, {origin.Text}");
        return (row, place, details);
    }

    async Task CheckServer()
    {
        if (config is not null) await server.Check(config);
    }

    // ---- действия ----

    async Task Sync()
    {
        if (host.Busy) return;
        var launcher = new Launcher(host.Paths, host.Ui);
        var result = await host.Run(launcher.Sync);
        if (result == LauncherResult.Success)
            status.Text = launcher.Outcome switch
            {
                SyncOutcome.Loaded => "Загружены более новые сейвы с сервера.",
                SyncOutcome.Sent => "Сейвы отправлены на сервер.",
                SyncOutcome.Offline => "Нет связи с сервером, ничего не изменено.",
                _ => "На сервере те же сейвы.",
            };
        else if (!launcher.Canceled)
            AppDialog.Tell(host.Window, "Сейвы не сверены", launcher.LastError ?? "Подробности в журнале.");
    }

    /// <summary>
    /// Перед вопросом игроку сверяет сейвы с сервером: выбирать и менять нужно то, что действительно последнее.
    /// null — сверка не удалась, причина уже показана.
    /// </summary>
    async Task<(HistoryItem Item, SaveSummary? Summary, string Note)?> Latest()
    {
        var launcher = new Launcher(host.Paths, host.Ui);
        // Чтение входит в ту же операцию, чтобы до вопроса нельзя было начать другую.
        var found = await host.Run<(HistoryItem Item, SaveSummary? Summary)?>(() =>
        {
            if (launcher.Sync() != LauncherResult.Success) return null;
            var history = new SaveHistory(host.Paths, config!);
            var current = history.Read().First(x => x.Current);
            return (current, history.ReadSummary(current));
        });
        if (found is not var (item, summary))
        {
            if (!launcher.Canceled) AppDialog.Tell(host.Window, "Сейвы не сверены", launcher.LastError ?? "Подробности в журнале.");
            return null;
        }
        summaries[item.Id] = summary;
        return (item, summary, launcher.Outcome switch
        {
            SyncOutcome.Loaded => "\n\nС сервера только что загружены более новые сейвы.",
            SyncOutcome.Offline => "\n\nНет связи с сервером. Если там есть более новые сейвы, позже придётся выбрать, какие оставить.",
            _ => "",
        });
    }

    async Task Restore()
    {
        if (Selected is not { } item || config is null || host.Busy || await Latest() is not { } latest) return;
        if (AppDialog.Ask(host.Window, "Вернуть эти сейвы?",
                "Следующая игра начнётся с них, и на другом компьютере тоже. Текущие сейвы не пропадут: они останутся в снимках и в копии на этом компьютере." + latest.Note,
                WindowUi.Pair(("Вернуть", Info(item)), ("Сейчас", Info(latest.Item)))(),
                "Вернуть", "Отмена") != 0) return;
        var launcher = new Launcher(host.Paths, host.Ui);
        var result = await host.Run(() => launcher.Restore(item));
        if (result == LauncherResult.Success)
        {
            tabs.SelectedIndex = 0;
            status.Text = $"Сейвы от {item.Date} возвращены" + (launcher.Unsent
                ? ". Они отправятся на сервер при следующем запуске игры с интернетом."
                : " и отправлены на сервер.");
        }
        else if (!launcher.Canceled)
        {
            AppDialog.Tell(host.Window, "Сейвы не возвращены", launcher.LastError ?? "Подробности в журнале.");
        }
    }

    HistoryItem? Current => sections[0].List.Items.Cast<ListBoxItem>().Select(x => (HistoryItem)x.Tag).FirstOrDefault(x => x.Current);

    async Task Edit()
    {
        if (config is null || host.Busy || await Latest() is not { } latest) return;
        if (latest.Summary is not { } summary)
        {
            AppDialog.Tell(host.Window, "Деньги и опыт не изменить", "Формат этого сейва незнаком, менять его небезопасно.");
            return;
        }
        var editor = new ProgressEditor(summary.Progress);
        if (AppDialog.Ask(host.Window, "Изменить деньги и опыт",
                $"Изменятся текущие сейвы: {summary.Place ?? "сохранение игры"}, {latest.Item.Date}. Прежние останутся в снимках и в копии на этом компьютере. " +
                "Следующая игра начнётся с новыми значениями, и на другом компьютере тоже." + latest.Note,
                editor, "Изменить", "Отмена") != 0 || !editor.Ready) return;
        var wanted = editor.Value!;
        var launcher = new Launcher(host.Paths, host.Ui);
        var result = await host.Run(() => launcher.Edit(summary.Progress, wanted));
        if (result == LauncherResult.Success)
        {
            status.Text = "Деньги и опыт изменены" + (launcher.Unsent
                ? ". Сейвы отправятся на сервер при следующем запуске игры с интернетом."
                : ", сейвы отправлены на сервер.");
        }
        else if (!launcher.Canceled)
        {
            AppDialog.Tell(host.Window, "Деньги и опыт не изменены", launcher.LastError ?? "Подробности в журнале.");
        }
    }

    async Task Delete()
    {
        if (Selected is not { } item || config is null || host.Busy) return;
        if (AppDialog.Ask(host.Window, "Удалить навсегда?",
                item.Kind == HistoryKind.Copy
                    ? $"Копия от {item.Date} будет удалена с этого компьютера. Вернуть её будет нельзя."
                    : $"Вариант от {item.Date} будет удалён с сервера и пропадёт на всех компьютерах. Вернуть его будет нельзя.",
                WindowUi.Pair(("Удалить", Info(item)))(), "Удалить", "Отмена") != 0) return;
        var history = new SaveHistory(host.Paths, config);
        try
        {
            await host.Run(() => { history.Delete(item); return true; });
            status.Text = $"Удалено: сейвы от {item.Date}.";
        }
        catch (Exception ex) when (AppHost.IsExpected(ex)) { AppDialog.Tell(host.Window, "Не удалось удалить", ex.Message); }
    }

    SnapshotInfo Info(HistoryItem item) => new(item.Id, item.Date, item.Origin, summaries.GetValueOrDefault(item.Id));

    // ---- состояние ----

    void OnBusy()
    {
        progress.Visibility = host.Busy ? Visibility.Visible : Visibility.Collapsed;
        if (host.Busy)
        {
            request++;
            server.Cancel();
            status.Text = "";
        }
        else AppHost.Start(Reload());
        ShowState();
    }

    void OnStep(LauncherStep step)
    {
        if (host.Busy) status.Text = HomePage.Describe(step).Title;
    }

    void ShowState()
    {
        var item = Selected;
        tabs.IsEnabled = server.IsEnabled = !host.Busy;
        restore.IsEnabled = !host.Busy && item is { Current: false };
        delete.IsEnabled = show.IsEnabled = !host.Busy && item is not null;
        edit.IsEnabled = !host.Busy && Current is { } current && summaries.GetValueOrDefault(current.Id) is not null;
        edit.Visibility = CurrentSection.Kind == HistoryKind.Snapshot ? Visibility.Visible : Visibility.Collapsed;
        delete.Visibility = CurrentSection.Kind == HistoryKind.Snapshot ? Visibility.Collapsed : Visibility.Visible;
        show.Visibility = CurrentSection.Kind == HistoryKind.Copy ? Visibility.Visible : Visibility.Collapsed;
    }
}
