using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace SnowDepot.App;

/// <summary>Сообщения с момента открытия окна. Полная запись хранится в файлах логов.</summary>
public sealed partial class LogPage : UserControl
{
    const int Limit = 2000;
    readonly AppHost host;
    readonly List<(LogLevel Level, string Text)> entries = [];

    internal LogPage(AppHost host)
    {
        this.host = host;
        InitializeComponent();
        host.Ui.Reported += Add;
    }

    void Add(LogLevel level, string message)
    {
        var entry = (level, $"{DateTime.Now:HH:mm:ss}  {Prefix(level)}{message}\n");
        entries.Add(entry);
        if (entries.Count > Limit)
        {
            entries.RemoveRange(0, Limit / 4);
            Rebuild();
        }
        else if (IsShown(level)) Lines.AppendText(entry.Item2);
        Lines.ScrollToEnd();
    }

    bool IsShown(LogLevel level) => Details.IsChecked == true || level is not (LogLevel.Command or LogLevel.Detail);

    static string Prefix(LogLevel level) => level switch
    {
        LogLevel.Error or LogLevel.Critical => "Ошибка: ",
        LogLevel.Warn => "Внимание: ",
        _ => "",
    };

    void Rebuild() => Lines.Text = string.Concat(entries.Where(x => IsShown(x.Level)).Select(x => x.Text));

    void OnDetails(object sender, RoutedEventArgs e)
    {
        Rebuild();
        Lines.ScrollToEnd();
    }

    /// <summary>Последний лог, даже если он остался от прошлого запуска программы.</summary>
    void OnReport(object sender, RoutedEventArgs e)
    {
        var folder = LogFolder();
        var last = Directory.Exists(folder)
            ? new DirectoryInfo(folder).GetFiles("SnowDepot_*.log").MaxBy(x => x.LastWriteTimeUtc)?.FullName
            : null;
        host.Report(null, last);
    }

    void OnOpenFolder(object sender, RoutedEventArgs e) => host.OpenFolder(LogFolder());

    string LogFolder()
    {
        try { return LauncherConfig.Resolve(host.LoadSettings(), host.Paths).Logs; }
        catch (LauncherException) { return host.Paths.DefaultLogs; }
    }
}
