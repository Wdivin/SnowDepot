using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace SnowDepot.App;

/// <summary>
/// Мастер первого запуска. Настройки записываются только на последнем шаге, когда репозиторий уже на месте,
/// поэтому прерванный мастер ничего не портит.
/// </summary>
sealed class SetupPage : UserControl
{
    readonly AppHost host;
    readonly Settings settings;
    readonly StackPanel content = new() { Margin = new Thickness(24, 20, 24, 24), MaxWidth = 760 };
    readonly TextBlock error = AppDialog.Styled("ErrorText", "");
    readonly ProgressBar progress = new() { IsIndeterminate = true, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 8) };
    readonly Stack<Action> back = [];
    /// <summary>Ход долгого действия, если он известен.</summary>
    readonly TextBlock note = AppDialog.Styled("Secondary", "");
    Action step = null!;
    /// <summary>Сейвы будут храниться только на этом компьютере.</summary>
    bool onlyHere;

    public SetupPage(AppHost host)
    {
        this.host = host;
        settings = host.LoadSettings();
        Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Assertive);
        Open(host.CanInstall ? Install : Git);
    }

    // ---- переходы ----

    void Open(Action next)
    {
        step = next;
        content.Children.Clear();
        error.Text = note.Text = "";
        next();
    }

    void Next(Action next)
    {
        back.Push(step);
        Open(next);
    }

    StackPanel Page(string title, string text)
    {
        content.Children.Add(AppDialog.Styled("PageTitle", title));
        var card = FormParts.Card(content);
        var intro = AppDialog.Styled("Text", text);
        intro.Margin = new Thickness(0, 0, 0, 8);
        card.Children.Add(intro);
        return card;
    }

    void Buttons(params Button[] buttons)
    {
        error.Margin = new Thickness(0, 0, 0, 8);
        content.Children.Add(error);
        content.Children.Add(progress);
        content.Children.Add(note);
        var row = buttons.ToList();
        if (back.Count > 0) row.Add(FormParts.Command("Назад", () => Open(back.Pop())));
        content.Children.Add(FormParts.Row([.. row]));

        // Условия видны до любых действий: на первом шаге, каким бы он ни был.
        if (back.Count > 0 || step == Done) return;
        var terms = AppDialog.Styled("Secondary", $"Автор: {About.Author}. {About.Terms}");
        terms.Margin = new Thickness(0, 12, 0, 0);
        content.Children.Add(terms);
    }

    /// <summary>Долгое действие шага. Ошибка остаётся на шаге, введённое не теряется.</summary>
    async Task Attempt(Func<Task> action)
    {
        error.Text = note.Text = "";
        IsEnabled = false;
        progress.Visibility = Visibility.Visible;
        try { await action(); }
        catch (Exception ex) when (AppHost.IsExpected(ex)) { error.Text = ex.Message; }
        finally
        {
            IsEnabled = true;
            progress.Visibility = Visibility.Collapsed;
            note.Text = "";
        }
    }

    // ---- шаги ----

    void Install()
    {
        var card = Page("Добро пожаловать в SnowDepot",
            "Программа хранит твои сейвы SnowRunner отдельно от чужих и переносит их между компьютерами. " +
            "Сначала её лучше установить: появятся ярлыки, а скачанный файл можно будет удалить.");
        var shortcut = new CheckBox { Content = "Ярлык на рабочем столе", IsChecked = true, Margin = new Thickness(0, 4, 0, 0) };
        card.Children.Add(shortcut);
        Buttons(FormParts.Command("Установить", () => host.Install(shortcut.IsChecked == true), accent: true),
            FormParts.Command("Не устанавливать", () => { settings.App.OfferInstall = false; Next(Git); }));
    }

    void Source()
    {
        if (!host.Script.HasConfig)
        {
            Place();
            return;
        }
        Page("Найден Snowrunner-Starter", "Можно перенести из скрипта настройки и личный репозиторий. Его папка останется как есть.");
        Buttons(FormParts.Command("Перенести", () => AppHost.Start(Attempt(Import)), accent: true), FormParts.Command("Настроить заново", () => Next(Place)));
    }

    async Task Import()
    {
        var before = File.Exists(host.Paths.SettingsFile);
        await host.ImportFromScript(settings.App);
        if (!before && File.Exists(host.Paths.SettingsFile)) Next(Done);
    }

    void Git()
    {
        if (GitEnvironment.Find() is not null)
        {
            Source();
            return;
        }
        Page("Нужен Git", "Это бесплатная программа, в которой SnowDepot хранит сейвы и их историю. " +
            $"SnowDepot может скачать её сам с официальной страницы ({host.Git.Package.SizeText}) и держать в своей папке: в Windows ничего не изменится. " +
            "Или установи Git сам с настройками по умолчанию и вернись сюда.");
        Buttons(FormParts.Command("Скачать Git", () => AppHost.Start(Attempt(async () =>
            {
                await host.DownloadGit(text => note.Text = text);
                Open(Git);
            })), accent: true),
            FormParts.Command("Открыть сайт Git", () => host.OpenUrl(GitEnvironment.DownloadPage)),
            FormParts.Command("Проверить снова", () => Open(Git)));
    }

    void Place()
    {
        var folder = LauncherConfig.Resolve(settings, host.Paths);
        if (AppHost.HasRepository(folder.Repository))
        {
            onlyHere = Overview.ReadServer(folder).OnlyHere;
            if (onlyHere) Game();
            else Identity();
            return;
        }
        var card = Page("Где хранить сейвы?", "История, профили и возврат к прежним сейвам работают одинаково.");
        Option("На этом компьютере и на GitHub", "Можно играть на нескольких компьютерах, а сейвы не пропадут при поломке диска. Нужны интернет и бесплатный аккаунт.", false);
        Option("Только на этом компьютере", "Без аккаунта и интернета. GitHub можно подключить позже, со всеми профилями и историей.", true);
        Buttons(FormParts.Command("Далее", () => Next(onlyHere ? Game : Identity), accent: true));

        void Option(string title, string hint, bool value)
        {
            var text = new StackPanel();
            text.Children.Add(AppDialog.Styled("Text", title));
            text.Children.Add(AppDialog.Styled("Secondary", hint));
            var option = new RadioButton { Content = text, GroupName = "place", IsChecked = onlyHere == value, Margin = new Thickness(0, 4, 0, 8), VerticalContentAlignment = VerticalAlignment.Top };
            AutomationProperties.SetName(option, title);
            option.Checked += (_, _) => onlyHere = value;
            card.Children.Add(option);
        }
    }

    void Identity()
    {
        var git = GitEnvironment.Read();
        var card = Page("Подпись сейвов", "По этой подписи видно, с какого компьютера сейв.");
        var computer = FormParts.Field(card, "Название этого компьютера", null, new TextBox { Text = settings.Git.ComputerName ?? Environment.MachineName });
        var name = FormParts.Field(card, "Имя", null, new TextBox { Text = settings.Git.UserName ?? git.UserName ?? "" });
        var email = FormParts.Field(card, "Почта", "Видна тем, у кого есть доступ к репозиторию", new TextBox { Text = settings.Git.UserEmail ?? git.UserEmail ?? "" });
        Buttons(FormParts.Command("Далее", () =>
        {
            if (string.IsNullOrWhiteSpace(name.Text) || string.IsNullOrWhiteSpace(email.Text))
            {
                error.Text = "Укажи имя и почту: без них Git не сохраняет снимки.";
                return;
            }
            settings.Git.ComputerName = Own(computer.Text, Environment.MachineName);
            settings.Git.UserName = Own(name.Text, git.UserName);
            settings.Git.UserEmail = Own(email.Text, git.UserEmail);
            Next(Game);
        }, accent: true));

        // Совпадающее с Windows или Git не записывается: изменится там — изменится и здесь.
        static string? Own(string value, string? common) => value.Trim() == common || value.Trim().Length == 0 ? null : value.Trim();
    }

    void Game()
    {
        var card = Page("Где игра?", "Выбери сам файл игры, а не ярлык или программу запуска. Обычно это SnowRunner.exe в папке Sources\\Bin.");
        TextBox exe = null!;
        exe = FormParts.Field(card, "Файл игры", null, new TextBox { Text = settings.Folders.GameExe ?? GameLocator.FromRunningGame() ?? "" },
            FormParts.Command("Выбрать…", () => SettingsPage.ChooseGame(host, exe)));
        TextBox saves = null!;
        saves = FormParts.Field(card, "Папка сейвов", "Зависит от издания игры. В ней лежит CompleteSave.cfg",
            new TextBox { Text = settings.Folders.SharedSaves ?? host.Paths.DefaultSharedSaves },
            FormParts.Command("Выбрать…", () => ChooseFolder(saves, "Папка сейвов игры")));
        Buttons(FormParts.Command("Далее", () =>
        {
            if (!File.Exists(exe.Text.Trim()))
            {
                error.Text = "Такого файла нет.";
                return;
            }
            try
            {
                settings.Folders.GameExe = exe.Text.Trim();
                settings.Folders.SharedSaves = saves.Text.Trim().TrimEnd('\\') is { Length: > 0 } folder &&
                    !folder.Equals(host.Paths.DefaultSharedSaves, StringComparison.OrdinalIgnoreCase) ? folder : null;
                var config = LauncherConfig.Resolve(settings, host.Paths);
                PathGuard.Check(config, host.Paths).ThrowIfInvalid();
                // Самой папки может не быть, пока игру не запускали, но место для неё должно существовать.
                if (!Directory.Exists(Path.GetDirectoryName(config.SharedSaves)))
                    throw new LauncherException("Папка сейвов не найдена. Запусти игру один раз или укажи, где лежат сейвы.");
            }
            catch (LauncherException ex)
            {
                error.Text = ex.Message;
                return;
            }
            Next(Saves);
        }, accent: true));
    }

    void ChooseFolder(TextBox box, string title)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = title };
        if (Directory.Exists(box.Text)) dialog.InitialDirectory = box.Text;
        if (dialog.ShowDialog(host.Window) == true) box.Text = dialog.FolderName;
    }

    void Saves()
    {
        var config = LauncherConfig.Resolve(settings, host.Paths);
        if (AppHost.HasRepository(config.Repository))
        {
            Page("Сейвы уже здесь", $"Личный репозиторий найден в папке {config.Repository}.");
            Buttons(FormParts.Command("Использовать его", Finish, accent: true));
            return;
        }
        if (onlyHere)
        {
            Copies(config);
            return;
        }
        var card = Page("Где твои сейвы?",
            "Сейвы хранятся в личном репозитории. Подойдёт бесплатный закрытый (private) репозиторий на GitHub. " +
            "Если нужен вход в аккаунт, Git откроет своё окно.");
        var load = new RadioButton { Content = "Они уже в репозитории: загрузить на этот компьютер", IsChecked = true, GroupName = "saves" };
        var create = new RadioButton
        {
            Content = "Репозиторий новый и пустой: отправить в него сейвы игры с этого компьютера",
            GroupName = "saves", Margin = new Thickness(0, 8, 0, 8),
        };
        card.Children.Add(load);
        card.Children.Add(create);
        var address = FormParts.Field(card, "Адрес репозитория", "Например, https://github.com/имя/saves.git", new TextBox());
        Buttons(FormParts.Command("Далее", () => AppHost.Start(Attempt(async () =>
        {
            var target = LauncherConfig.Resolve(settings, host.Paths);
            var (url, fresh) = (address.Text, create.IsChecked == true);
            settings.Git.Branch = await host.Run(() =>
            {
                var setup = new RepositorySetup(host.Paths, host.Ui);
                if (!fresh) return setup.Clone(url, target);
                setup.Create(url, target);
                return target.MainBranch;
            });
            Finish();
        })), accent: true), FormParts.Command("Создать репозиторий на GitHub", () => host.OpenUrl("https://github.com/new")));
    }

    void Copies(LauncherConfig config)
    {
        var card = Page("Копии на случай поломки", (RepositorySetup.HasGameSaves(config)
            ? "Сейвы игры станут первым профилем, сама папка игры не изменится. "
            : "Сейвов в папке игры пока нет, первый профиль начнётся с новой игры. ") +
            "После каждой игры SnowDepot делает ещё и архив. Лучше хранить архивы на другом диске: тогда сейвы не пропадут, если сломается этот.");
        TextBox box = null!;
        box = FormParts.Field(card, "Папка копий", null,
            new TextBox { Text = settings.Folders.Backups ?? host.OtherDisk(config.Repository) ?? config.Backups },
            FormParts.Command("Выбрать…", () => ChooseFolder(box, "Папка копий")));
        Buttons(FormParts.Command("Готово", () => AppHost.Start(Attempt(async () =>
        {
            settings.Folders.Backups = box.Text.Trim().TrimEnd('\\') is { Length: > 0 } folder &&
                !folder.Equals(host.Paths.DefaultBackups, StringComparison.OrdinalIgnoreCase) ? folder : null;
            var target = LauncherConfig.Resolve(settings, host.Paths);
            await host.Run(() =>
            {
                new RepositorySetup(host.Paths, host.Ui).CreateLocal(target);
                return true;
            });
            Finish();
        })), accent: true));
    }

    void Finish()
    {
        host.SaveSettings(settings);
        // Возвращаться некуда: настройки уже записаны.
        back.Clear();
        Open(Done);
    }

    void Done()
    {
        back.Clear();
        var card = Page("Проверяю настройки…", "");
        AppHost.Start(Check((TextBlock)content.Children[0], (TextBlock)card.Children[0]));
    }

    async Task Check(TextBlock title, TextBlock text)
    {
        var launcher = new Launcher(host.Paths, host.Ui);
        var result = await host.Run(launcher.Check);
        var success = result == LauncherResult.Success;
        title.Text = success ? "Всё готово" : "Осталось исправить";
        text.Text = success
            ? "Запускай игру кнопкой «Играть» в SnowDepot. После выхода из игры сейвы сохранятся" + (onlyHere ? " сами." : " и отправятся сами.")
            : result == LauncherResult.RecoveryRequired
                ? "Прошлая игра не завершена. Восстановить её можно на главной."
                : launcher.LastError ?? "Подробности в журнале.";
        Buttons(FormParts.Command("На главную", () => host.Go("home"), accent: true),
            FormParts.Command("Открыть настройки", () => host.Go("settings")));
    }
}
