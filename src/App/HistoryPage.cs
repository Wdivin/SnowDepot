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

    // ---- действия ----

    async Task Restore()
    {
        if (Selected is not { } item || config is null || host.Busy) return;
        var current = Current;
        if (AppDialog.Ask(host.Window, "Вернуть эти сейвы?",
                "Следующая игра начнётся с них, и на другом компьютере тоже. Текущие сейвы не пропадут: они останутся в снимках и в копии на этом компьютере.",
                WindowUi.Pair([("Вернуть", Info(item)), .. current is null ? Array.Empty<(string, SnapshotInfo)>() : [("Сейчас", Info(current))]])(),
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
        if (host.Busy || Current is not { } current || summaries.GetValueOrDefault(current.Id) is not { } summary) return;
        var editor = new ProgressEditor(summary.Progress);
        if (AppDialog.Ask(host.Window, "Изменить деньги и опыт",
                $"Изменятся текущие сейвы: {summary.Place ?? "сохранение игры"}, {current.Date}. Прежние останутся в снимках и в копии на этом компьютере. " +
                "Следующая игра начнётся с новыми значениями, и на другом компьютере тоже.",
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
        tabs.IsEnabled = !host.Busy;
        restore.IsEnabled = !host.Busy && item is { Current: false };
        delete.IsEnabled = show.IsEnabled = !host.Busy && item is not null;
        edit.IsEnabled = !host.Busy && Current is { } current && summaries.GetValueOrDefault(current.Id) is not null;
        edit.Visibility = CurrentSection.Kind == HistoryKind.Snapshot ? Visibility.Visible : Visibility.Collapsed;
        delete.Visibility = CurrentSection.Kind == HistoryKind.Snapshot ? Visibility.Collapsed : Visibility.Visible;
        show.Visibility = CurrentSection.Kind == HistoryKind.Copy ? Visibility.Visible : Visibility.Collapsed;
    }
}
