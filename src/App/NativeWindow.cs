using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace SnowDepot.App;

/// <summary>Показ окна поверх других. Приём взят из 1C-Starter.</summary>
static class NativeWindow
{
    const int RestoreCommand = 9;

    /// <summary>Возвращает свёрнутое окно к прежнему виду, в том числе развёрнутому.</summary>
    public static void Restore(Window window) => ShowWindow(new WindowInteropHelper(window).Handle, RestoreCommand);

    /// <summary>
    /// Windows не всегда отдаёт фокус, когда закрывается чужая программа, и окно остаётся позади.
    /// Поднимается один раз и поверх всех не закрепляется.
    /// </summary>
    public static void Lift(Window window)
    {
        if (window.Topmost) return;
        window.Topmost = true;
        window.Topmost = false;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool ShowWindow(IntPtr window, int command);
}
