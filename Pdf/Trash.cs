using System.Runtime.InteropServices;

namespace Atril.Pdf;

/// <summary>Deletes a file the way the system does: on Windows it goes to the Recycle Bin, so it can be recovered.</summary>
public static class Trash
{
    /// <returns>True when the file went to the Recycle Bin, false when it was deleted for good.</returns>
    public static bool Delete(string path)
    {
        if (!OperatingSystem.IsWindows()) { File.Delete(path); return false; }
        // Network folders and some USB drives have no Recycle Bin: there Windows deletes the file for good
        var bin = SHQueryRecycleBinW(Path.GetPathRoot(path)!, new BinInfo { Size = Marshal.SizeOf<BinInfo>() }) == 0;
        var op = new FileOperation
        {
            Function = 3, // FO_DELETE
            From = path + "\0\0",
            Flags = 0x0040 | 0x0010 | 0x0004 | 0x0400 // ALLOWUNDO | NOCONFIRMATION | SILENT | NOERRORUI
        };
        var error = SHFileOperationW(ref op);
        if (error != 0 || op.Aborted || File.Exists(path))
            throw new IOException("the file is open in another program or Windows didn't allow deleting it");
        return bin;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct FileOperation
    {
        public IntPtr Window;
        public uint Function;
        [MarshalAs(UnmanagedType.LPWStr)] public string From;
        [MarshalAs(UnmanagedType.LPWStr)] public string? To;
        public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)] public bool Aborted;
        public IntPtr Names;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Title;
    }

    [StructLayout(LayoutKind.Sequential)]
    sealed class BinInfo { public int Size; public long Bytes; public long Items; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHFileOperationW(ref FileOperation op);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHQueryRecycleBinW(string root, [In, Out] BinInfo info);
}
