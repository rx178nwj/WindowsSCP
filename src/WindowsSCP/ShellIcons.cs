using System.Runtime.InteropServices;

namespace WindowsSCP;

/// <summary>Windows シェルのアイコンを取得して ImageList にキャッシュする。</summary>
internal sealed class IconCache
{
    public ImageList List { get; }

    public IconCache()
    {
        List = new ImageList
        {
            ColorDepth = ColorDepth.Depth32Bit,
            ImageSize = SystemInformation.SmallIconSize,
        };
        List.Images.Add("blank", new Bitmap(List.ImageSize.Width, List.ImageSize.Height));
        AddStock("file", 0);        // SIID_DOCNOASSOC
        AddStock("folder", 3);      // SIID_FOLDER
        AddStock("folderopen", 4);  // SIID_FOLDEROPEN
        AddStock("drive", 8);       // SIID_DRIVEFIXED
        AddStock("server", 15, 9);  // SIID_SERVER / SIID_DRIVENET
    }

    private void AddStock(string key, params uint[] ids)
    {
        foreach (var id in ids)
        {
            var icon = ShellIcons.Stock(id);
            if (icon is null) continue;
            List.Images.Add(key, icon);
            return;
        }
        List.Images.Add(key, SystemIcons.Application);
    }

    public string ForFile(string name)
    {
        var ext = Path.GetExtension(name).ToLowerInvariant();
        // 実行ファイル等は個別アイコンになるので拡張子単位ではキャッシュしない
        if (ext.Length == 0 || ext is ".exe" or ".lnk" or ".ico" or ".url") return "file";
        var key = "ext" + ext;
        if (List.Images.ContainsKey(key)) return key;
        var icon = ShellIcons.ForExtension(ext);
        if (icon is null) return "file";
        List.Images.Add(key, icon);
        return key;
    }
}

internal static class ShellIcons
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHSTOCKICONINFO
    {
        public uint cbSize;
        public IntPtr hIcon;
        public int iSysImageIndex;
        public int iIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szPath;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetStockIconInfo(uint siid, uint uFlags, ref SHSTOCKICONINFO psii);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private const uint SHGSI_ICON = 0x100, SHGSI_SMALLICON = 0x1;
    private const uint SHGFI_ICON = 0x100, SHGFI_SMALLICON = 0x1, SHGFI_USEFILEATTRIBUTES = 0x10;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x80;

    public static Icon? Stock(uint siid)
    {
        var info = new SHSTOCKICONINFO { cbSize = (uint)Marshal.SizeOf<SHSTOCKICONINFO>() };
        if (SHGetStockIconInfo(siid, SHGSI_ICON | SHGSI_SMALLICON, ref info) != 0) return null;
        return Take(info.hIcon);
    }

    public static Icon? ForExtension(string ext)
    {
        var info = new SHFILEINFO();
        SHGetFileInfo("x" + ext, FILE_ATTRIBUTE_NORMAL, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(),
            SHGFI_ICON | SHGFI_SMALLICON | SHGFI_USEFILEATTRIBUTES);
        return Take(info.hIcon);
    }

    private static Icon? Take(IntPtr hIcon)
    {
        if (hIcon == IntPtr.Zero) return null;
        try { return (Icon)Icon.FromHandle(hIcon).Clone(); }
        finally { DestroyIcon(hIcon); }
    }
}
