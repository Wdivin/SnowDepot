using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SnowDepot;

static class NativeMethods
{
    const int ReplaceExisting = 0x1;
    const int WriteThrough = 0x8;
    const uint ShareAll = 0x7;
    const uint OpenExisting = 3;
    const uint BackupSemantics = 0x02000000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "MoveFileExW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool MoveFileEx(string source, string destination, int flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetFinalPathNameByHandleW")]
    static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint length, uint flags);

    /// <summary>Замена со сбросом на диск. File.Move этого не гарантирует.</summary>
    public static void ReplaceFile(string source, string destination)
    {
        if (!MoveFileEx(source, destination, ReplaceExisting | WriteThrough))
            throw new IOException($"Не удалось записать '{destination}'.",
                new Win32Exception(Marshal.GetLastWin32Error()));
    }

    /// <summary>Настоящий путь: без коротких имён 8.3, ссылок и подставных дисков.</summary>
    public static string FinalPath(string existing)
    {
        using var handle = CreateFile(existing, 0, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
            throw new IOException($"Нет доступа к '{existing}'.", new Win32Exception(Marshal.GetLastWin32Error()));
        var buffer = new StringBuilder(1024);
        var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
        if (length > buffer.Capacity)
        {
            buffer.EnsureCapacity((int)length);
            length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
        }
        if (length == 0)
            throw new IOException($"Не удалось определить путь '{existing}'.", new Win32Exception(Marshal.GetLastWin32Error()));
        var path = buffer.ToString();
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + path[8..];
        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }
}
