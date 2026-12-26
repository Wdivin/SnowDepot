using System.Windows;
using System.Windows.Controls;

namespace SnowDepot.App;

/// <summary>Адрес репозитория и подпись, если Git её ещё не знает.</summary>
sealed class ConnectEditor : StackPanel, IDialogInput
{
    readonly TextBox address;
    readonly TextBox? name;
    readonly TextBox? email;

    public ConnectEditor(string addressText, (string Name, string Email)? signature)
    {
        Margin = new Thickness(0, 12, 0, 0);
        address = FormParts.Field(this, "Адрес репозитория", "Например, https://github.com/имя/saves.git", new TextBox { Text = addressText });
        address.TextChanged += (_, _) => ReadyChanged?.Invoke();
        if (signature is not { } known) return;
        name = FormParts.Field(this, "Имя", "Для подписи сейвов", new TextBox { Text = known.Name });
        email = FormParts.Field(this, "Почта", "Видна тем, у кого есть доступ к репозиторию", new TextBox { Text = known.Email });
        name.TextChanged += (_, _) => ReadyChanged?.Invoke();
        email.TextChanged += (_, _) => ReadyChanged?.Invoke();
    }

    public string Address => address.Text.Trim();
    public (string Name, string Email)? Signature => name is null ? null : (name.Text.Trim(), email!.Text.Trim());
    public bool Ready => Address.Length > 0 && Signature is not ({ Length: 0 }, _) and not (_, { Length: 0 });
    public event Action? ReadyChanged;
}

/// <summary>Подключение GitHub к сейвам, которые хранились только здесь, и отключение.</summary>
static class ServerDialogs
{
    const string NewRepository = "https://github.com/new";

    public static async Task Connect(AppHost host)
    {
        if (host.Busy) return;
        var settings = host.LoadSettings();
        LauncherConfig config;
        try { config = LauncherConfig.Resolve(settings, host.Paths); }
        catch (LauncherException ex)
        {
            AppDialog.Tell(host.Window, "GitHub не подключён", ex.Message);
            return;
        }
        var (git, address) = await Task.Run(() => (GitEnvironment.Read(), Overview.ReadServer(config).Address ?? ""));
        var (name, email) = (settings.Git.UserName ?? git.UserName, settings.Git.UserEmail ?? git.UserEmail);
        (string, string)? signature = name is null || email is null ? (name ?? "", email ?? "") : null;
        while (!host.Busy)
        {
            var editor = new ConnectEditor(address, signature);
            var choice = AppDialog.Ask(host.Window, "Подключить GitHub",
                "Вставь адрес нового пустого закрытого (private) репозитория: туда отправятся все профили с историей. " +
                "Если в репозитории уже есть сейвы SnowDepot, например с другого компьютера, они останутся, а здешние профили добавятся к ним.\n\n" +
                "Если нужен вход в аккаунт, Git откроет своё окно.", editor, "Подключить", "Отмена", "Создать репозиторий на GitHub");
            (address, signature) = (editor.Address, editor.Signature);
            if (choice == 2)
            {
                host.OpenUrl(NewRepository);
                continue;
            }
            if (choice != 0 || !editor.Ready) return;
            if (signature is { } known)
            {
                (settings.Git.UserName, settings.Git.UserEmail) = known;
                host.SaveSettings(settings);
            }
            var launcher = new Launcher(host.Paths, host.Ui);
            if (await host.Run(() => launcher.Connect(address)) == LauncherResult.Success)
            {
                AppDialog.Tell(host.Window, "GitHub подключён", Describe(launcher.Connected!));
                return;
            }
            AppDialog.Tell(host.Window, "GitHub не подключён", (launcher.LastError ?? "Подробности в журнале.") + "\n\nСейвы не изменены и остаются на этом компьютере.");
        }
    }

    static string Describe(ConnectResult result)
    {
        var lines = new List<string>
        {
            result.Sent.Count > 0 ? $"Отправлены профили: {List(result.Sent)}. Дальше сейвы будут отправляться после каждой игры."
                : "Здешние профили на сервере уже есть. Дальше сейвы будут отправляться после каждой игры.",
        };
        if (result.Found.Count > 0) lines.Add($"На сервере есть и другие профили: {List(result.Found)}. Выбрать их можно в «Профилях».");
        foreach (var (old, name) in result.Renamed) lines.Add($"Профиль «{old}» теперь называется «{name}»: прежнее имя на сервере занято.");
        return string.Join("\n\n", lines);
    }

    static string List(IEnumerable<string> names) => string.Join(", ", names.Select(x => $"«{x}»"));

    public static async Task Disconnect(AppHost host)
    {
        if (host.Busy) return;
        IReadOnlyList<string> missing;
        try { missing = await Task.Run(() => ProfileList.OnlyOnServer(LauncherConfig.Resolve(host.LoadSettings(), host.Paths), host.Paths)); }
        catch (Exception ex) when (AppHost.IsExpected(ex))
        {
            AppDialog.Tell(host.Window, "GitHub не отключён", ex.Message);
            return;
        }
        if (host.Busy || AppDialog.Ask(host.Window, "Отключить GitHub?",
                "Сейвы, история и профили останутся на этом компьютере, и всё будет работать без интернета. Но новые сейвы больше не попадут на сервер и на другие компьютеры.\n\n" +
                (missing.Count > 0 ? $"Профили, которых здесь нет, останутся только на сервере: {List(missing)}.\n\n" : "") +
                "Репозиторий на GitHub не изменится, подключить его можно снова.", null, "Отключить", "Отмена") != 0) return;
        var launcher = new Launcher(host.Paths, host.Ui);
        if (await host.Run(launcher.Disconnect) != LauncherResult.Success)
            AppDialog.Tell(host.Window, "GitHub не отключён", launcher.LastError ?? "Подробности в журнале.");
    }
}
