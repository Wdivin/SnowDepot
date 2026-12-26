using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace SnowDepot.App;

/// <summary>
/// Правила сжатия выбранного профиля. Они лежат на сервере рядом с именами и действуют на всех компьютерах,
/// поэтому записываются отдельно от остальных настроек.
/// </summary>
sealed class SnapshotCard
{
    readonly AppHost host;
    readonly Action changed;
    readonly TextBlock note = AppDialog.Styled("Secondary", "");
    readonly StackPanel body = new();
    readonly ComboBox profile = new() { MinWidth = 200, VerticalAlignment = VerticalAlignment.Center };
    readonly CheckBox compact = new() { Content = "Сжимать историю, когда снимков становится много", Margin = new Thickness(0, 4, 0, 4) };
    readonly TextBox max;
    readonly TextBox min;
    readonly Button share;

    IReadOnlyList<ProfileLimits> known = [];

    /// <summary>Изменённое, но ещё не сохранённое. Текст проверяется при сохранении.</summary>
    readonly Dictionary<string, Draft> drafts = [];

    /// <summary>Числа этого компьютера для профилей без общих.</summary>
    Draft own = new(true, "", "");
    bool onlyHere;
    bool offline;
    bool showing;
    int request;

    sealed record Draft(bool Compact, string Max, string Min)
    {
        public static Draft From(SnapshotLimits x) => new(x.Compact, x.Max.ToString(), x.Min.ToString());

        public SnapshotLimits Read()
        {
            var limits = new SnapshotLimits(Compact, Number(MaxTitle, Max), Number(MinTitle, Min));
            limits.Check();
            return limits;
        }

        static int Number(string title, string text) => int.TryParse(text, out var value) ? value : throw new FormatException($"«{title}»: нужно целое число.");
    }

    const string MaxTitle = "Сжимать, когда снимков станет";
    const string MinTitle = "Сколько последних оставлять";

    public SnapshotCard(AppHost host, Panel tab, Action changed)
    {
        (this.host, this.changed) = (host, changed);
        var card = FormParts.Card(tab, "Снимки профиля");
        card.Children.Add(note);
        card.Children.Add(body);
        AutomationProperties.SetName(profile, "Профиль");
        share = FormParts.Command("Применить ко всем профилям", Share);
        body.Children.Add(FormParts.Row(profile, share));
        body.Children.Add(compact);
        (max, min) = FormParts.Pair(body, MaxTitle, "оставлять последних", MinTitle);

        profile.SelectionChanged += (_, _) => { if (!showing) Show(); };
        compact.Click += (_, _) => Edit();
        max.TextChanged += (_, _) => Edit();
        min.TextChanged += (_, _) => Edit();
    }

    public void Discard()
    {
        drafts.Clear();
        Show();
    }

    public bool Dirty => drafts.Count > 0;

    ProfileLimits? Selected => profile.SelectedIndex >= 0 && profile.SelectedIndex < known.Count ? known[profile.SelectedIndex] : null;

    /// <summary>Показывает известное и сверяет его с сервером. Несохранённое при этом не теряется.</summary>
    public async Task Load(Settings settings)
    {
        var id = ++request;
        var history = settings.History;
        own = Draft.From(new(history.Compact, history.MaxSnapshots, history.MinSnapshots));
        LauncherConfig config;
        try { config = LauncherConfig.Resolve(settings, host.Paths); }
        catch (LauncherException) { Fill([]); return; }
        if (!AppHost.HasRepository(config.Repository)) { Fill([]); return; }
        try
        {
            onlyHere = await Task.Run(() => Overview.ReadServer(config).OnlyHere);
            var here = await Task.Run(() => ProfileList.ReadLimits(config, host.Paths, refresh: false));
            if (id != request) return;
            offline = false;
            Fill(here);
            if (onlyHere) return;
            var there = await Task.Run(() => ProfileList.ReadLimits(config, host.Paths, refresh: true));
            if (id == request) Fill(there);
        }
        catch (Exception ex) when (AppHost.IsExpected(ex) || ex is IOException)
        {
            if (id != request) return;
            offline = true;
            Show();
        }
    }

    void Fill(IReadOnlyList<ProfileLimits> items)
    {
        var selected = Selected?.Id;
        known = items;
        foreach (var id in drafts.Keys.Except(items.Select(x => x.Id)).ToArray()) drafts.Remove(id);
        showing = true;
        profile.Items.Clear();
        foreach (var item in items) profile.Items.Add(item.Name);
        var index = items.ToList().FindIndex(x => x.Id == selected);
        profile.SelectedIndex = index >= 0 ? index : Math.Max(0, items.ToList().FindIndex(x => x.Selected));
        showing = false;
        Show();
        changed();
    }

    Draft Of(ProfileLimits item) => drafts.GetValueOrDefault(item.Id) ?? Saved(item);

    Draft Saved(ProfileLimits item) => item.Limits is { } limits ? Draft.From(limits) : own;

    void Show()
    {
        body.Visibility = Selected is null ? Visibility.Collapsed : Visibility.Visible;
        if (Selected is not { } item)
        {
            note.Text = "Появятся здесь, когда личный репозиторий будет загружен.";
            return;
        }
        showing = true;
        var draft = Of(item);
        (compact.IsChecked, max.Text, min.Text) = (draft.Compact, draft.Max, draft.Min);
        max.IsEnabled = min.IsEnabled = draft.Compact;
        showing = false;
        Describe(item);
    }

    void Describe(ProfileLimits item)
    {
        note.Text = onlyHere ? "У каждого профиля свои."
            : offline ? "Общие для всех компьютеров. Сейчас нет связи с сервером, показаны последние известные."
            : item.Limits is null && !drafts.ContainsKey(item.Id) ? "Пока не общие: каждый компьютер сжимает этот профиль по своим числам. Задай их здесь, и они станут общими."
            : "Общие для всех компьютеров, у каждого профиля свои.";
        share.Content = known.Count > 1 ? "Применить ко всем профилям" : "Сделать общими";
        share.Visibility = known.Count > 1 || item.Limits is null && !onlyHere ? Visibility.Visible : Visibility.Collapsed;
        share.IsEnabled = known.Any(x => Differs(x, Of(item)));
    }

    /// <summary>Нужно ли записывать: у профиля без общих чисел даже такие же ещё не записаны.</summary>
    bool Differs(ProfileLimits item, Draft wanted) => Of(item) != wanted || item.Limits is null && !onlyHere && !drafts.ContainsKey(item.Id);

    void Edit()
    {
        if (showing || Selected is not { } item) return;
        Set(item, new(compact.IsChecked == true, max.Text.Trim(), min.Text.Trim()));
        max.IsEnabled = min.IsEnabled = compact.IsChecked == true;
        Describe(item);
        changed();
    }

    void Set(ProfileLimits item, Draft draft)
    {
        if (draft == Saved(item)) drafts.Remove(item.Id);
        else drafts[item.Id] = draft;
    }

    void Share()
    {
        if (Selected is not { } item) return;
        var draft = Of(item);
        foreach (var x in known.Where(x => Differs(x, draft)).ToArray())
        {
            // У профиля без общих чисел такие же, как здесь, всё равно нужно записать.
            if (x.Limits is null && !onlyHere) drafts[x.Id] = draft;
            else Set(x, draft);
        }
        Describe(item);
        changed();
    }

    /// <summary>Проверяет введённое и открывает профиль с ошибкой.</summary>
    public IReadOnlyDictionary<string, SnapshotLimits> Collect()
    {
        var result = new Dictionary<string, SnapshotLimits>();
        foreach (var (id, draft) in drafts)
        {
            try { result[id] = draft.Read(); }
            catch (Exception ex) when (ex is FormatException or LauncherException)
            {
                profile.SelectedIndex = known.ToList().FindIndex(x => x.Id == id);
                throw;
            }
        }
        return result;
    }

    /// <returns>Причина неудачи или null.</returns>
    public async Task<string?> Save(IReadOnlyDictionary<string, SnapshotLimits> limits)
    {
        var launcher = new Launcher(host.Paths, host.Ui);
        if (await host.Run(() => launcher.SetLimits(limits)) != LauncherResult.Success) return launcher.LastError ?? "Подробности в журнале.";
        drafts.Clear();
        return null;
    }
}
