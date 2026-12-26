using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;

namespace SnowDepot.App;

/// <summary>Имя профиля и, для нового, с каких сейвов он начнётся.</summary>
sealed class ProfileEditor : StackPanel, IDialogInput
{
    readonly ProfileNames names;
    readonly string? id;
    readonly string before;
    readonly TextBox name;
    readonly TextBlock hint = AppDialog.Styled("ErrorText", "");
    readonly RadioButton? fresh;
    readonly RadioButton? same;
    readonly CheckBox? keepSettings;
    readonly TextBox? path;

    /// <param name="names">Занятые имена.</param>
    /// <param name="id">Переименовываемый профиль или null для нового.</param>
    /// <param name="window">Окно для выбора папки.</param>
    /// <param name="selected">Имя выбранного профиля, если для нового нужно выбрать начало.</param>
    public ProfileEditor(ProfileNames names, string? id = null, Window? window = null, string? selected = null)
    {
        (this.names, this.id) = (names, id);
        before = id is null ? "" : names.Of(id);
        Margin = new Thickness(0, 12, 0, 0);
        name = FormParts.Field(this, "Имя", null, new TextBox { Text = before, MaxLength = ProfileNames.MaxLength });
        name.TextChanged += (_, _) => Update();
        Loaded += (_, _) => { name.Focus(); name.SelectAll(); };

        if (selected is not null)
        {
            var title = AppDialog.Styled("Text", "С чего начать");
            title.FontWeight = FontWeights.SemiBold;
            title.Margin = new Thickness(0, 12, 0, 4);
            Children.Add(title);
            fresh = Option("Новая игра");
            fresh.IsChecked = true;
            keepSettings = new CheckBox { Content = "Перенести язык, графику и мышь", IsChecked = true, Margin = new Thickness(28, 0, 0, 4) };
            Children.Add(keepSettings);
            same = Option($"Копия сейвов профиля «{selected}»");
            var folder = Option("Сейвы из папки или архива");
            path = new TextBox();
            var source = FormParts.Field(this, "Где лежат", "Там должен быть CompleteSave.cfg", path,
                FormParts.Command("Папка…", () => { if (Pick(new OpenFolderDialog { Title = "Папка с сейвами" }, x => x.FolderName, window) is { } x) path.Text = x; }),
                FormParts.Command("Архив…", () => { if (Pick(new OpenFileDialog { Title = "Архив с сейвами", Filter = "Архивы zip (*.zip)|*.zip" }, x => x.FileName, window) is { } x) path.Text = x; }));
            var row = (FrameworkElement)Children[^1];
            path.TextChanged += (_, _) => Update();
            foreach (var option in new[] { fresh, same, folder })
                option.Checked += (_, _) =>
                {
                    keepSettings.IsEnabled = fresh.IsChecked == true;
                    row.IsEnabled = folder.IsChecked == true;
                    Update();
                };
            row.IsEnabled = false;
        }
        hint.Margin = new Thickness(0, 8, 0, 0);
        AutomationProperties.SetLiveSetting(hint, AutomationLiveSetting.Polite);
        Children.Add(hint);
        Update();
    }

    public string Value => name.Text;

    public ProfileSource Source => fresh?.IsChecked == true ? new ProfileSource.NewGame(keepSettings!.IsChecked == true)
        : same?.IsChecked == true ? new ProfileSource.Saves()
        : new ProfileSource.Folder(path!.Text.Trim().Trim('"'));

    public bool Ready { get; private set; }
    public event Action? ReadyChanged;

    RadioButton Option(string text)
    {
        var option = new RadioButton { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, GroupName = "source", Margin = new Thickness(0, 4, 0, 0) };
        AutomationProperties.SetName(option, text);
        Children.Add(option);
        return option;
    }

    static string? Pick<T>(T dialog, Func<T, string> value, Window? window) where T : CommonDialog =>
        dialog.ShowDialog(window) == true ? value(dialog) : null;

    void Update()
    {
        var problem = "";
        var ready = false;
        try
        {
            var value = ProfileNames.Check(name.Text);
            if (names.IsTaken(value, except: id)) problem = "Такой профиль уже есть.";
            else ready = value != before;
        }
        // Пустое поле видно и так.
        catch (LauncherException ex) { problem = name.Text.Trim().Length == 0 ? "" : ex.Message; }
        if (ready && path is not null && fresh!.IsChecked != true && same!.IsChecked != true)
        {
            var source = path.Text.Trim().Trim('"');
            ready = Directory.Exists(source) || File.Exists(source);
            if (!ready && source.Length > 0) problem = "Такой папки или архива нет.";
        }
        hint.Text = problem;
        Ready = ready;
        ReadyChanged?.Invoke();
    }
}
