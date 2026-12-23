using System.Windows;
using Forms = System.Windows.Forms;

namespace SnowDepot.App;

interface ITray
{
    void Notify(string title, string text);
}

/// <summary>Значок в области уведомлений: виден всё время работы программы.</summary>
sealed class Tray : ITray, IDisposable
{
    readonly Forms.NotifyIcon icon;
    readonly System.Drawing.Icon image;

    public Tray(AppHost host)
    {
        using (var stream = Application.GetResourceStream(new Uri("/SnowDepot;component/SnowDepot.ico", UriKind.Relative)).Stream)
            image = new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
        var menu = new Forms.ContextMenuStrip();
        var open = menu.Items.Add("Открыть SnowDepot", null, (_, _) => host.ShowWindow());
        open.Font = new System.Drawing.Font(open.Font, System.Drawing.FontStyle.Bold);
        var play = menu.Items.Add("Играть", null, (_, _) => host.Play());
        menu.Items.Add(new Forms.ToolStripSeparator());
        var exit = menu.Items.Add("Выход", null, (_, _) => host.Exit());
        menu.Opening += (_, _) => play.Enabled = exit.Enabled = !host.Busy;

        icon = new Forms.NotifyIcon { Icon = image, Text = "SnowDepot", ContextMenuStrip = menu, Visible = true };
        icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) host.ShowWindow(); };
        icon.BalloonTipClicked += (_, _) => host.ShowWindow();
        host.Ui.Progressed += step => icon.Text = "SnowDepot: " + HomePage.Describe(step).Title.ToLowerInvariant();
        host.BusyChanged += () => { if (!host.Busy) icon.Text = "SnowDepot"; };
    }

    public void Notify(string title, string text) => icon.ShowBalloonTip(5000, title, text, Forms.ToolTipIcon.None);

    public void Dispose()
    {
        icon.Visible = false;
        icon.Dispose();
        image.Dispose();
    }
}
