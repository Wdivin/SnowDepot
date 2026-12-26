using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace SnowDepot.App;

/// <summary>
/// Профили этого компьютера и сервера. Здешние видны сразу, ответ сервера приходит следом.
/// Чужие сейвы не загружаются, пока профиль не выберут.
/// </summary>
sealed class ProfilesPage : UserControl
{
    readonly AppHost host;
    readonly ListBox list = new() { BorderThickness = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Stretch };
    readonly TextBlock status = AppDialog.Styled("Text", "");
    readonly TextBlock reason = AppDialog.Styled("Secondary", "");
    readonly ProgressBar progress = new() { IsIndeterminate = true, Margin = new Thickness(0, 0, 0, 8), Visibility = Visibility.Collapsed };
    readonly Button select;
    readonly Button create;
    readonly Button rename;
    readonly Button delete;
    LauncherConfig? config;
    /// <summary>null — сервер ещё не ответил.</summary>
    bool? connected;
    int request;
    /// <summary>Сервера нет, профили только здесь.</summary>
    bool onlyHere;
    /// <summary>Переключение на новую ветку уже пробовали.</summary>
    bool followed;

    public ProfilesPage(AppHost host)
    {
        this.host = host;
        select = FormParts.Command("Выбрать", () => AppHost.Start(Select()), accent: true);
        create = FormParts.Command("Новый профиль…", () => AppHost.Start(Create()));
        rename = FormParts.Command("Переименовать…", () => AppHost.Start(Rename()));
        delete = FormParts.Command("Удалить…", () => AppHost.Start(Delete()));
        AutomationProperties.SetName(list, "Профили");
        AutomationProperties.SetName(progress, "Ход работы");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(reason, AutomationLiveSetting.Polite);
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        list.SelectionChanged += (_, _) => ShowState();
        list.MouseDoubleClick += (_, _) => { if (select.IsEnabled) AppHost.Start(Select()); };

        var top = new StackPanel();
        top.Children.Add(AppDialog.Styled("PageTitle", "Профили"));
        var hint = AppDialog.Styled("Secondary", "У каждого профиля свои сейвы, история и копии. Так за одним компьютером могут играть несколько человек, а один игрок — начать заново, не потеряв прежнего.");
        hint.Margin = new Thickness(0, 0, 0, 12);
        top.Children.Add(hint);
        var bottom = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        bottom.Children.Add(progress);
        bottom.Children.Add(status);
        bottom.Children.Add(FormParts.Row(select, create, rename, delete));
        bottom.Children.Add(reason);
        var layout = new DockPanel { Margin = new Thickness(24, 20, 24, 12) };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        layout.Children.Add(top);
        layout.Children.Add(bottom);
        layout.Children.Add(list);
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

    ProfileInfo? Selected => (list.SelectedItem as ListBoxItem)?.Tag as ProfileInfo;

    // ---- список ----

    async Task Reload()
    {
        var id = ++request;
        connected = null;
        ShowState();
        LauncherConfig resolved;
        try
        {
            resolved = LauncherConfig.Resolve(host.LoadSettings(), host.Paths);
            if (!AppHost.HasRepository(resolved.Repository)) throw new LauncherException("Профили появятся, когда будет настроен личный репозиторий.");
            var (local, here) = await Task.Run(() => (ProfileList.Read(resolved, host.Paths), Overview.ReadServer(resolved).OnlyHere));
            if (id != request) return;
            (config, onlyHere) = (resolved, here);
            if (here) connected = true;
            Show(local);
            if (here) return;
        }
        catch (Exception ex) when (AppHost.IsExpected(ex))
        {
            if (id != request) return;
            config = null;
            list.Items.Clear();
            status.Text = ex.Message;
            ShowState();
            return;
        }
        try
        {
            var all = await Task.Run(() => ProfileList.ReadServer(resolved, host.Paths));
            if (id != request) return;
            connected = true;
            Show(all);
        }
        catch (MainMovedException) when (!followed)
        {
            // Первый профиль перенесли на другом компьютере. После переключения список прочитается снова.
            followed = true;
            if (id == request && !host.Busy) await host.Run(new Launcher(host.Paths, host.Ui).FollowSeparation);
        }
        catch (Exception ex) when (AppHost.IsExpected(ex))
        {
            if (id != request) return;
            connected = false;
            ShowState();
        }
    }

    void Show(IReadOnlyList<ProfileInfo> profiles)
    {
        var selected = Selected?.Id ?? profiles.FirstOrDefault(x => x.Selected)?.Id;
        list.Items.Clear();
        foreach (var profile in profiles)
        {
            var row = Row(profile);
            list.Items.Add(row);
            if (profile.Id == selected) list.SelectedItem = row;
        }
        ShowState();
    }

    static ListBoxItem Row(ProfileInfo profile)
    {
        var avatar = FormParts.Avatar(profile.Name, profile.Selected);
        avatar.Margin = new Thickness(0, 0, 14, 0);
        var name = AppDialog.Styled("Text", profile.Name);
        name.FontWeight = FontWeights.SemiBold;
        var head = new WrapPanel();
        head.Children.Add(name);
        if (profile.Selected)
        {
            var current = FormParts.Badge("Выбран", "TextFillColorPrimaryBrush", "SubtleFillColorTertiaryBrush");
            current.Margin = new Thickness(8, 0, 0, 0);
            head.Children.Add(current);
        }
        var details = profile.Snapshot switch
        {
            null => "",
            { Summary: { } summary } => $"{summary.Place ?? "Сохранение игры"}. {WindowUi.Progress(summary)}",
            { Fresh: true } => "Новая игра",
            _ => "Сохранение игры",
        };
        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(head);
        left.Children.Add(AppDialog.Styled("Secondary", details));
        var right = new StackPanel { Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var date = AppDialog.Styled("Text", profile.Snapshot?.Date ?? "");
        var origin = AppDialog.Styled("Secondary", profile.Snapshot?.Origin ?? "");
        date.TextAlignment = origin.TextAlignment = TextAlignment.Right;
        right.Children.Add(date);
        right.Children.Add(origin);
        var (text, color, background) = Describe(profile.State);
        Grid.SetColumn(left, 1);
        Grid.SetColumn(right, 2);
        var grid = new Grid
        {
            ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition { Width = new GridLength(160) } },
            Children = { avatar, left, right },
        };
        if (text.Length > 0)
        {
            var tag = FormParts.Badge(text, color, background);
            tag.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(tag, 3);
            grid.Children.Add(tag);
        }
        var row = new ListBoxItem { Tag = profile, Padding = new Thickness(12, 10, 12, 10), Content = grid };
        AutomationProperties.SetName(row, string.Join(", ", new[] { profile.Name, profile.Selected ? "выбран" : "", details, profile.Snapshot?.Date ?? "", text }.Where(x => x.Length > 0)));
        return row;
    }

    static (string Text, string Color, string Background) Describe(ProfileState state)
    {
        const string caution = "SystemFillColorCautionBrush";
        const string cautionBack = "SystemFillColorCautionBackgroundBrush";
        return state switch
        {
            ProfileState.Synchronized => ("Здесь и на сервере", "SystemFillColorSuccessBrush", "SystemFillColorSuccessBackgroundBrush"),
            ProfileState.Unsent => ("Не отправлен", caution, cautionBack),
            ProfileState.NewerOnServer => ("На сервере новее", caution, cautionBack),
            ProfileState.Diverged => ("Разные сейвы", caution, cautionBack),
            ProfileState.ServerOnly => ("Только на сервере", "TextFillColorSecondaryBrush", "SubtleFillColorTertiaryBrush"),
            ProfileState.Removed => ("Удалён с сервера", caution, cautionBack),
            _ => ("", "", ""),
        };
    }

    // ---- действия ----

    async Task<Launcher?> Do(Func<Launcher, LauncherResult> action, string failure)
    {
        var launcher = new Launcher(host.Paths, host.Ui);
        if (await host.Run(() => action(launcher)) == LauncherResult.Success) return launcher;
        AppDialog.Tell(host.Window, failure, launcher.LastError ?? "Подробности в журнале.");
        return null;
    }

    async Task Select()
    {
        if (Selected is not { Selected: false } profile || host.Busy) return;
        if (await Do(x => x.SelectProfile(profile.Id), "Профиль не выбран") is not null) host.Go("home");
    }

    async Task Create()
    {
        if (config is null || host.Busy) return;
        var names = ProfileNames.Known(host.Paths);
        var editor = new ProfileEditor(names, null, host.Window, names.Of(config.ProfileId));
        if (AppDialog.Ask(host.Window, "Новый профиль", (onlyHere ? "Он сразу станет выбранным. " : "Он сразу станет выбранным и появится на других компьютерах. ") + "Остальные профили не изменятся.",
                editor, "Создать", "Отмена") != 0 || !editor.Ready) return;
        var (name, source) = (editor.Value, editor.Source);
        if (await Do(x => x.CreateProfile(name, source), "Профиль не создан") is not null) host.Go("home");
    }

    async Task Rename()
    {
        if (Selected is not { } profile || host.Busy) return;
        var editor = new ProfileEditor(ProfileNames.Known(host.Paths), profile.Id);
        if (AppDialog.Ask(host.Window, "Переименовать профиль", onlyHere ? "Сейвы и история не изменятся." : "Новое имя появится и на других компьютерах.", editor, "Переименовать", "Отмена") != 0 || !editor.Ready) return;
        var name = editor.Value;
        if (await Do(x => x.RenameProfile(profile.Id, name), "Профиль не переименован") is not null) status.Text = "Профиль переименован.";
    }

    async Task Delete()
    {
        if (Selected is not { } profile || host.Busy) return;
        var text = onlyHere ? "Профиль пропадёт вместе со всей историей, вернуть её будет нельзя." : profile.State == ProfileState.Removed
            ? "На сервере его уже нет. Профиль пропадёт и с этого компьютера вместе с историей, вернуть её будет нельзя."
            : "Профиль пропадёт с сервера вместе со всей историей, вернуть её будет нельзя.";
        if (AppDialog.Ask(host.Window, $"Удалить профиль «{profile.Name}»?", text + " Последние сейвы останутся на этом компьютере в папке копий.",
                profile.Snapshot is { } snapshot ? WindowUi.Pair(("Удалить", snapshot))() : null, "Удалить", "Отмена") != 0) return;
        if (await Do(x => x.DeleteProfile(profile.Id), "Профиль не удалён") is not { } launcher) return;
        status.Text = $"Профиль «{profile.Name}» удалён.";
        if (launcher.DeletedCopies is { } folder && AppDialog.Ask(host.Window, "Профиль удалён",
                $"Копии его сейвов лежат в папке {folder}. Из любой можно создать новый профиль.", null, "Понятно", "Открыть папку") == 1) host.OpenFolder(folder);
    }

    // ---- состояние ----

    void OnBusy()
    {
        progress.Visibility = host.Busy ? Visibility.Visible : Visibility.Collapsed;
        if (host.Busy)
        {
            request++;
            status.Text = "";
            ShowState();
        }
        else AppHost.Start(Reload());
    }

    void OnStep(LauncherStep step)
    {
        if (host.Busy) status.Text = HomePage.Describe(step).Title;
    }

    void ShowState()
    {
        var item = Selected;
        var free = !host.Busy && config is not null;
        list.IsEnabled = !host.Busy;
        select.IsEnabled = free && item is { Selected: false } && (item.State != ProfileState.ServerOnly || connected == true);
        create.IsEnabled = free && connected == true;
        rename.IsEnabled = free && connected == true && item is not null and not { State: ProfileState.Removed };
        delete.IsEnabled = free && connected == true && item is { Selected: false } && item.Id != LauncherConfig.MainProfile;
        reason.Text = !free ? ""
            : connected is null ? "Проверяю сервер…"
            : connected == false ? "Нет связи с сервером: сейчас можно только выбрать профиль с этого компьютера."
            : item is null ? ""
            : item.Id == LauncherConfig.MainProfile ? "Этот профиль лежит в ветке main. Чтобы удалить его, сначала перенеси его в свою ветку: кнопка в настройках, на вкладке «Сервер»."
            : item.Selected ? "Чтобы удалить этот профиль, сначала выбери другой."
            : item.State == ProfileState.ServerOnly ? "Сейвы этого профиля загрузятся, когда ты его выберешь."
            : "";
        reason.Visibility = reason.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
