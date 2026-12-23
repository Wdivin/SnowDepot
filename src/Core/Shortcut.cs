using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace SnowDepot;

/// <summary>Ярлык Windows. Системный интерфейс, в отличие от WScript.Shell, понимает любые символы в пути.</summary>
static class Shortcut
{
    public static void Create(string file, string target, string description)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var link = (IShellLink)new ShellLink();
        try
        {
            link.SetPath(target);
            link.SetWorkingDirectory(Path.GetDirectoryName(target)!);
            link.SetDescription(description);
            link.SetIconLocation(target, 0);
            ((IPersistFile)link).Save(file, true);
        }
        catch (COMException ex) { throw new IOException($"Не удалось создать ярлык '{file}'.", ex); }
        finally { Marshal.FinalReleaseComObject(link); }
    }

    /// <summary>Куда ведёт ярлык. null — это не ярлык или он повреждён.</summary>
    public static string? Target(string file)
    {
        if (!File.Exists(file)) return null;
        var link = (IShellLink)new ShellLink();
        try
        {
            ((IPersistFile)link).Load(file, 0);
            var buffer = new char[1024];
            link.GetPath(buffer, buffer.Length, IntPtr.Zero, 0);
            return new string(buffer, 0, Math.Max(0, Array.IndexOf(buffer, '\0')));
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException) { return null; }
        finally { Marshal.FinalReleaseComObject(link); }
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    class ShellLink;

    // Порядок методов задан Windows, неиспользуемые нужны только для него.
    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    interface IShellLink
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] file, int size, IntPtr data, uint flags);
        void GetIDList(out IntPtr list);
        void SetIDList(IntPtr list);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] text, int size);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] folder, int size);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string folder);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] arguments, int size);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(out short key);
        void SetHotkey(short key);
        void GetShowCmd(out int command);
        void SetShowCmd(int command);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] file, int size, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string file, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string file, uint reserved);
        void Resolve(IntPtr window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }
}
