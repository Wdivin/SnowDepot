using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace SnowDepot.App;

/// <summary>
/// Сейвы на этом компьютере и на сервере. Местный список показывается сразу, ответ сервера приходит следом.
/// Просмотр ничего не меняет: сейвы заменяются только после выбора игрока.
/// </summary>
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
    readonly Button profile;
    readonly TextBlock title = AppDialog.Styled("PageTitle", "История");
    readonly Button delete;
    readonly Button show;
    readonly TextBlock reason = AppDialog.Styled("Secondary", "");
    /// <summary>Показанные строки: подробности приходят позже самих строк.</summary>
    readonly Dictionary<string, Row> rows = [];
    IReadOnlyList<HistoryItem> snapshots = [];
    // Содержимое варианта не меняется, поэтому повторно не читается.
    readonly Dictionary<string, SaveSummary?> summaries = [];
    LauncherConfig? config;
    int request;

    public HistoryPage(AppHost host)
    {
        this.host = host;
        restore = FormParts.Command("Играть с этого снимка…", () => AppHost.Start(Restore()), accent: true);
        edit = FormParts.Command("Изменить деньги и опыт…", () => AppHost.Start(Edit()));
        edit.ToolTip = "Меняет текущие сейвы, а не выбранный снимок.";
        profile = FormParts.Command("Новый профиль отсюда…", () => AppHost.Start(CreateProfile()));
        delete = FormParts.Command("Удалить…", () => AppHost.Start(Delete()));
        show = FormParts.Command("Открыть папку", () => host.OpenFolder(Path.GetDirectoryName(Selected!.Id)!));
        AddSection(HistoryKind.Snapshot, "Снимки", "Появляются после каждой игры.");
        AddSection(HistoryKind.Copy, "Копии", "Архивы на этом компьютере. Появляются с каждой игрой, старые удаляются сами.");
        AddSection(HistoryKind.Variant, "Отложенные", "Варианты, которые ты не выбрал, когда на двух компьютерах оказались разные сейвы.");
        tabs.SelectionChanged += (_, _) => ShowState();

        var top = new StackPanel();
        top.Children.Add(title);
        server = new ServerBar(host, expected => AppHost.Start(Sync(expected)), () => { status.Text = ""; AppHost.Start(CheckServer()); }, () => AppHost.Start(Follow())) { Margin = new Thickness(0, 0, 0, 12), Visibility = Visibility.Collapsed };
        server.Changed += ShowServer;
        top.Children.Add(server);
        var bottom = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        AutomationProperties.SetName(progress, "Ход работы");
        bottom.Children.Add(progress);
        bottom.Children.Add(status);
        bottom.Children.Add(FormParts.Row(restore, edit, profile, delete, show));
        AutomationProperties.SetLiveSetting(reason, AutomationLiveSetting.Polite);
        bottom.Children.Add(reason);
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
    bool OnlyHere => server.View?.State == ServerState.Local;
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

        ShowProfile();
        rows.Clear();
        snapshots = [.. items.Where(x => x.Kind == HistoryKind.Snapshot)];
        ShowSnapshots();
        foreach (var section in sections.Skip(1))
        {
            section.List.Items.Clear();
            foreach (var item in items.Where(x => x.Kind == section.Kind)) AddRow(section.List, item, SnapshotPlace.Unknown);
            ShowCount(section, section.List.Items.Count);
        }
        ShowState();
        server.Visibility = Visibility.Visible;
        AppHost.Start(CheckServer());
        var history = new SaveHistory(host.Paths, config);
        await ReadDetails(items, history.ReadSummary, id);
    }

    /// <summary>Снимки сервера и этого компьютера. До ответа сервера показаны только местные.</summary>
    void ShowSnapshots()
    {
        var section = sections[0];
        var selected = (section.List.SelectedItem as ListBoxItem)?.Tag as HistoryItem;
        var view = server.View;
        section.List.Items.Clear();
        var added = view?.New ?? [];
        var unsent = snapshots.Where(x => view is not null && view.Unsent.Contains(x.Id)).ToArray();
        var rest = snapshots.Except(unsent).ToArray();
        AddGroup("Новые на сервере", added);
        AddGroup("Не отправлены", unsent);
        AddGroup(view is null || rest.Any(x => view.PlaceOf(x.Id) != SnapshotPlace.Everywhere) ? "На этом компьютере" : "На этом компьютере и на сервере", rest);
        ShowCount(section, added.Count + snapshots.Count);

        void AddGroup(string title, IReadOnlyList<HistoryItem> group)
        {
            if (group.Count == 0) return;
            var text = AppDialog.Styled("Secondary", $"{title} ({group.Count})");
            text.FontWeight = FontWeights.SemiBold;
            // Заголовок стоит в списке, но выбрать его нельзя.
            section.List.Items.Add(new ListBoxItem { Content = text, Focusable = false, IsHitTestVisible = false, Padding = new Thickness(12, 8, 12, 2) });
            foreach (var item in group)
            {
                var row = AddRow(section.List, item, view?.PlaceOf(item.Id) ?? SnapshotPlace.Unknown);
                if (item.Id == selected?.Id) section.List.SelectedItem = row;
            }
        }
    }

    static void ShowCount(Section section, int count) => section.Tab.Header = count == 0 ? section.Title : $"{section.Title} ({count})";

    /// <summary>Подробности читаются по одному: каждое чтение занимает заметное время.</summary>
    async Task ReadDetails(IEnumerable<HistoryItem> items, Func<HistoryItem, SaveSummary?> read, int id)
    {
        foreach (var item in items)
        {
            if (summaries.ContainsKey(item.Id)) continue;
            SaveSummary? summary = null;
            try { summary = await Task.Run(() => read(item)); }
            catch (Exception ex) when (AppHost.IsExpected(ex)) { /* Вариант виден и без подробностей. */ }
            if (id != request) return;
            summaries[item.Id] = summary;
            if (rows.TryGetValue(item.Id, out var row)) row.Show(summary);
            if (item.Current) ShowState();
        }
    }

    /// <summary>Поля строки, которые заполняются позже.</summary>
    sealed record Row(TextBlock Place, TextBlock Details)
    {
        public void Show(SaveSummary? summary)
        {
            Place.Text = summary?.Place ?? "Сохранение игры";
            Details.Text = summary is null ? "" : WindowUi.Progress(summary);
        }
    }

    ListBoxItem AddRow(ListBox list, HistoryItem item, SnapshotPlace place)
    {
        var title = AppDialog.Styled("Text", "…");
        title.FontWeight = FontWeights.SemiBold;
        var details = AppDialog.Styled("Text", "");
        var head = new WrapPanel();
        head.Children.Add(title);
        if (item.Current)
        {
            var current = FormParts.Badge("Играется сейчас", "TextFillColorPrimaryBrush", "SubtleFillColorTertiaryBrush");
            current.Margin = new Thickness(8, 0, 0, 0);
            head.Children.Add(current);
        }
        var left = new StackPanel();
        left.Children.Add(head);
        left.Children.Add(details);
        var right = new StackPanel { Margin = new Thickness(16, 0, 0, 0) };
        var date = AppDialog.Styled("Text", item.Date);
        var origin = AppDialog.Styled("Secondary", item.Origin);
        date.TextAlignment = origin.TextAlignment = TextAlignment.Right;
        right.Children.Add(date);
        right.Children.Add(origin);
        Grid.SetColumn(right, 1);
        var grid = new Grid { ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } }, Children = { left, right } };
        var (text, color, background) = place switch
        {
            SnapshotPlace.Server => ("Только на сервере", "SystemFillColorCautionBrush", "SystemFillColorCautionBackgroundBrush"),
            SnapshotPlace.Here => ("Только здесь", "SystemFillColorCautionBrush", "SystemFillColorCautionBackgroundBrush"),
            SnapshotPlace.Everywhere => ("Здесь и на сервере", "SystemFillColorSuccessBrush", "SystemFillColorSuccessBackgroundBrush"),
            _ => ("", "", ""),
        };
        if (text.Length > 0)
        {
            var tag = FormParts.Badge(text, color, background);
            tag.HorizontalAlignment = HorizontalAlignment.Right;
            // Одинаковая ширина: даты стоят друг под другом.
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
            Grid.SetColumn(tag, 2);
            grid.Children.Add(tag);
        }
        var row = new ListBoxItem { Tag = item, Padding = new Thickness(12, 8, 12, 8), Content = grid };
        AutomationProperties.SetName(row, string.Join(", ", new[] { item.Date, item.Origin, item.Current ? "играется сейчас" : "", text }.Where(x => x.Length > 0)));
        list.Items.Add(row);
        rows[item.Id] = new(title, details);
        if (summaries.TryGetValue(item.Id, out var summary)) rows[item.Id].Show(summary);
        return row;
    }

    void ShowProfile()
    {
        var names = ProfileNames.Known(host.Paths);
        title.Text = names.Count > 1 ? "История: " + names.Of(config!.ProfileId) : "История";
    }

    void ShowServer()
    {
        // Вместе с ответом сервера могли измениться имена.
        if (config is not null) ShowProfile();
        // Пока идёт повторная проверка, остаётся прежний список: иначе пропал бы выбранный снимок.
        if (server.View is not null) ShowSnapshots();
        ShowState();
        if (server.View is { New.Count: > 0 } view && config is { } known) AppHost.Start(ReadServerDetails(view.New, new SaveHistory(host.Paths, known)));
    }

    async Task ReadServerDetails(IReadOnlyList<HistoryItem> items, SaveHistory history)
    {
        var id = request;
        if (items.All(x => summaries.ContainsKey(x.Id))) return;
        try { await Task.Run(() => history.PrepareServerSummaries(items.Where(x => !summaries.ContainsKey(x.Id)))); }
        catch (Exception ex) when (AppHost.IsExpected(ex)) { /* Подробности прочитаются по одному. */ }
        if (id == request) await ReadDetails(items, history.ReadServerSummary, id);
    }

    async Task CheckServer()
    {
        if (config is not null) await server.Check(config);
    }

    // ---- действия ----

    async Task Follow()
    {
        var launcher = new Launcher(host.Paths, host.Ui);
        if (await host.Run(launcher.FollowSeparation) != LauncherResult.Success)
            AppDialog.Tell(host.Window, "Не удалось переключиться", launcher.LastError ?? "Подробности в журнале.");
    }

    async Task Sync(string? expected)
    {
        if (host.Busy) return;
        var launcher = new Launcher(host.Paths, host.Ui);
        var result = await host.Run(() => launcher.Sync(expected));
        if (result == LauncherResult.Success)
            status.Text = launcher.Outcome switch
            {
                SyncOutcome.Loaded => "Сейвы с сервера загружены, следующая игра начнётся с них.",
                SyncOutcome.Sent => "Сейвы отправлены на сервер.",
                SyncOutcome.Offline => "Нет связи с сервером, ничего не изменено.",
                _ => "На сервере те же сейвы.",
            };
        else if (!launcher.Canceled)
            AppDialog.Tell(host.Window, "Сейвы не сверены", launcher.LastError ?? "Подробности в журнале.");
    }

    /// <summary>Без связи неизвестно, что на сервере. Решение остаётся за игроком.</summary>
    const string OfflineWarning = "\n\nНет связи с сервером. Если там есть более новые сейвы, позже придётся выбрать, какие оставить. Второй вариант останется в «Отложенных».";

    async Task Restore()
    {
        if (Selected is not { } item || Current is not { } current || server.View is not { } view || host.Busy) return;
        var note = view.State switch
        {
            ServerState.NewerOnServer => " Более новые сейвы с сервера останутся в истории.",
            ServerState.Diverged => " Сейвы с сервера останутся в истории, а неотправленные отсюда уйдут в «Отложенные».",
            ServerState.Unavailable => " Нынешние останутся в снимках." + OfflineWarning,
            _ => " Нынешние не пропадут: они останутся в снимках.",
        };
        var cards = item.Current ? WindowUi.Pair(("Останется", Info(item))) : WindowUi.Pair(("Сейчас", Info(current)), ("Станет", Info(item)));
        if (AppDialog.Ask(host.Window, "Играть с этих сейвов?", (OnlyHere ? "Следующая игра начнётся с них." : "Следующая игра начнётся с них, и на другом компьютере тоже.") + note, cards(), "Выбрать", "Отмена") != 0) return;
        // Во время работы ответа сервера уже нет.
        var here = OnlyHere;
        var launcher = new Launcher(host.Paths, host.Ui);
        var result = await host.Run(() => launcher.Restore(item));
        if (result == LauncherResult.Success)
        {
            tabs.SelectedIndex = 0;
            status.Text = $"Следующая игра начнётся с сейвов от {item.Date}. " + (here ? "" : launcher.Unsent
                ? "Они отправятся на сервер, когда появится связь и ты нажмёшь «Отправить» или «Играть»."
                : "На сервере они тоже последние.");
        }
        else if (!launcher.Canceled)
        {
            AppDialog.Tell(host.Window, "Сейвы не выбраны", launcher.LastError ?? "Подробности в журнале.");
        }
    }

    /// <summary>Выбранные сейвы становятся началом нового профиля, нынешний не меняется.</summary>
    async Task CreateProfile()
    {
        if (Selected is not { } item || host.Busy) return;
        var editor = new ProfileEditor(ProfileNames.Known(host.Paths));
        if (AppDialog.Ask(host.Window, "Новый профиль с этих сейвов", $"Он начнётся с сейвов от {item.Date} и сразу станет выбранным. Нынешний профиль не изменится.",
                editor, "Создать", "Отмена") != 0 || !editor.Ready) return;
        var name = editor.Value;
        var launcher = new Launcher(host.Paths, host.Ui);
        if (await host.Run(() => launcher.CreateProfile(name, new ProfileSource.Saves(item))) == LauncherResult.Success) host.Go("home");
        else AppDialog.Tell(host.Window, "Профиль не создан", launcher.LastError ?? "Подробности в журнале.");
    }

    HistoryItem? Current => snapshots.FirstOrDefault(x => x.Current);

    async Task Edit()
    {
        if (Current is not { } current || server.View is not { } view || host.Busy || summaries.GetValueOrDefault(current.Id) is not { } summary) return;
        var editor = new ProgressEditor(summary.Progress);
        if (AppDialog.Ask(host.Window, "Изменить деньги и опыт",
                $"Изменятся текущие сейвы: {summary.Place ?? "сохранение игры"}, {current.Date}. Прежние останутся в снимках и в копии на этом компьютере. " +
                (OnlyHere ? "Следующая игра начнётся с новыми значениями." : "Следующая игра начнётся с новыми значениями, и на другом компьютере тоже.") + (view.State == ServerState.Unavailable ? OfflineWarning : ""),
                editor, "Изменить", "Отмена") != 0 || !editor.Ready) return;
        var here = OnlyHere;
        var wanted = editor.Value!;
        var launcher = new Launcher(host.Paths, host.Ui);
        var result = await host.Run(() => launcher.Edit(summary.Progress, wanted));
        if (result == LauncherResult.Success)
        {
            status.Text = "Деньги и опыт изменены" + (here ? "." : launcher.Unsent
                ? ". Сейвы отправятся на сервер, когда появится связь и ты нажмёшь «Отправить» или «Играть»."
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
                    : OnlyHere ? $"Вариант от {item.Date} будет удалён с этого компьютера. Вернуть его будет нельзя."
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
        restore.Content = CurrentSection.Kind switch
        {
            HistoryKind.Copy => "Играть с этой копии…",
            HistoryKind.Variant => "Играть с этого варианта…",
            _ => "Играть с этого снимка…",
        };
        delete.IsEnabled = show.IsEnabled = !host.Busy && item is not null;
        var (canRestore, canEdit, why) = Allowed(item);
        restore.IsEnabled = !host.Busy && canRestore;
        edit.IsEnabled = !host.Busy && canEdit;
        profile.IsEnabled = !host.Busy && item is not null && server.View is { State: not (ServerState.Unavailable or ServerState.Moved) };
        reason.Text = host.Busy ? "" : why;
        reason.Visibility = reason.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        edit.Visibility = CurrentSection.Kind == HistoryKind.Snapshot ? Visibility.Visible : Visibility.Collapsed;
        delete.Visibility = CurrentSection.Kind == HistoryKind.Snapshot ? Visibility.Collapsed : Visibility.Visible;
        show.Visibility = CurrentSection.Kind == HistoryKind.Copy ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Что можно сделать сейчас и почему нельзя остального. Пока неизвестно, что на сервере, выбирать не из чего.</summary>
    (bool Restore, bool Edit, string Reason) Allowed(HistoryItem? item)
    {
        if (Current is not { } current) return (false, false, "");
        if (server.View is not { } view) return (false, false, "Выбор и правка откроются после проверки сервера.");
        if (view.State == ServerState.Removed)
            return (false, false, "Профиля на сервере больше нет. Верни его кнопкой «Вернуть на сервер» или создай новый профиль из этих сейвов.");
        if (view.State == ServerState.Moved) return (false, false, "Сначала этот компьютер должен переключиться на новую ветку.");
        var remote = view.New.Any(x => x.Id == item?.Id);
        // Текущий снимок тоже можно выбрать, если на сервере уже другой: тогда последним станет он.
        var restore = item is not null && (!item.Current || view.State is ServerState.NewerOnServer or ServerState.Diverged) &&
            !(remote && view.State == ServerState.Unavailable);
        var edit = !view.HasNewer && view.State != ServerState.Unsent && summaries.GetValueOrDefault(current.Id) is not null;
        var why = CurrentSection.Kind != HistoryKind.Snapshot ? ""
            : view.HasNewer ? "Правка закрыта: сначала реши, с чего играть. Загрузи сейвы с сервера или выбери снимок."
            : view.State == ServerState.Unsent ? "Правка закрыта: сначала отправь сейвы на сервер."
            : view.State == ServerState.Unavailable ? "Правка и выбор снимка доступны, но более новые сейвы могут быть на сервере."
            : "";
        if (remote && view.State == ServerState.Unavailable) why = "Этот снимок есть только на сервере, для него нужна связь.";
        return (restore, edit, why);
    }
}
