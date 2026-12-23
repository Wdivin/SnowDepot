using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace SnowDepot.App;

/// <summary>
/// Пока сейвы не на месте, просит Windows не выключаться и не засыпать. Причину Windows
/// показывает на экране выключения; игрок всё равно может настоять, тогда поможет восстановление.
/// </summary>
sealed class PowerGuard : IDisposable
{
    const int QueryEndSession = 0x11;
    const uint Continuous = 0x80000000;
    const uint SystemRequired = 0x1;

    readonly AppHost host;
    readonly IntPtr handle;
    readonly HwndSource source;

    public PowerGuard(AppHost host, Window window)
    {
        this.host = host;
        handle = new WindowInteropHelper(window).EnsureHandle();
        source = HwndSource.FromHwnd(handle)!;
        source.AddHook(OnMessage);
        host.BusyChanged += Update;
        host.Ui.Progressed += OnStep;
    }

    void Update()
    {
        if (host.Busy) return;
        ShutdownBlockReasonDestroy(handle);
        SetThreadExecutionState(Continuous);
    }

    void OnStep(LauncherStep step)
    {
        if (!host.Busy) return;
        ShutdownBlockReasonCreate(handle, step == LauncherStep.Game
            ? "Игра ещё идёт. Закрой её, чтобы SnowDepot сохранил сейвы."
            : "SnowDepot сохраняет сейвы. Подожди немного.");
        // Во время игры сном управляет сама игра.
        SetThreadExecutionState(step == LauncherStep.Game ? Continuous : Continuous | SystemRequired);
    }

    IntPtr OnMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != QueryEndSession || !host.Busy) return IntPtr.Zero;
        handled = true;
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        host.BusyChanged -= Update;
        host.Ui.Progressed -= OnStep;
        source.RemoveHook(OnMessage);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool ShutdownBlockReasonCreate(IntPtr window, string reason);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool ShutdownBlockReasonDestroy(IntPtr window);

    [DllImport("kernel32.dll")]
    static extern uint SetThreadExecutionState(uint flags);
}
