using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace Kiitou.Services;

/// <summary>
/// Makes Kiitou's shortcuts (Start menu, desktop and the pinned taskbar button) show the icon of
/// the chosen color. Windows draws those from the shortcut, not from Kiitou's window, so each
/// shortcut that starts this Kiitou.exe is pointed at the matching icon file. Only the icon is
/// changed, and only on shortcuts whose target is this Kiitou.exe.
/// </summary>
public sealed class ShortcutIcons
{
    private readonly string _exePath;
    private readonly string _iconFolder;
    private readonly IReadOnlyList<string> _shortcutFolders;

    /// <param name="exePath">The Kiitou.exe the shortcuts must point to.</param>
    /// <param name="iconFolder">Where the colored icon files are kept (in Kiitou's settings folder).</param>
    /// <param name="shortcutFolders">Folders searched for shortcuts; by default the user's Start menu, desktop and pinned taskbar.</param>
    public ShortcutIcons(string exePath, string iconFolder, IReadOnlyList<string>? shortcutFolders = null)
    {
        _exePath = Path.GetFullPath(exePath);
        _iconFolder = iconFolder;
        _shortcutFolders = shortcutFolders ?? DefaultFolders();
    }

    public static IReadOnlyList<string> DefaultFolders()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return
        [
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Path.Combine(appData, "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar"),
            Path.Combine(appData, "Microsoft", "Internet Explorer", "Quick Launch")
        ];
    }

    public string IconPath(string color) => Path.Combine(_iconFolder, ThemeCatalog.IconFileName(color));

    /// <summary>Writes any icon file that is missing or different, so shortcuts always have one to point at.</summary>
    public void EnsureIconFiles(Func<string, Stream?> openIcon)
    {
        Directory.CreateDirectory(_iconFolder);
        foreach (string color in ThemeCatalog.Colors)
        {
            using Stream? source = openIcon(color);
            if (source is null) continue;
            using var buffer = new MemoryStream();
            source.CopyTo(buffer);
            byte[] bytes = buffer.ToArray();
            string target = IconPath(color);
            if (File.Exists(target) && File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes)) continue;
            string temp = target + ".tmp";
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, target, overwrite: true);
        }
    }

    /// <summary>
    /// Points every shortcut to this Kiitou.exe at the icon for <paramref name="color"/>, then asks
    /// Windows to redraw icons. Returns the shortcuts that were changed. Shortcuts that cannot be
    /// read or saved are skipped.
    /// </summary>
    public IReadOnlyList<string> Apply(string color)
    {
        string icon = IconPath(color);
        if (!File.Exists(icon)) return [];
        var changed = new List<string>();
        foreach (string folder in _shortcutFolders.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(folder)) continue;
            IEnumerable<string> links;
            try
            {
                links = Directory.EnumerateFiles(folder, "*.lnk", SearchOption.TopDirectoryOnly).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (string link in links)
            {
                if (TryRepoint(link, icon)) changed.Add(link);
            }
        }
        if (changed.Count > 0)
        {
            foreach (string link in changed) SHChangeNotify(UpdateItem, PathW, link, IntPtr.Zero);
            SHChangeNotify(AssociationsChanged, IdList, IntPtr.Zero, IntPtr.Zero);
        }
        return changed;
    }

    /// <summary>Reads a shortcut's target and icon. Null when it cannot be read.</summary>
    public static (string Target, string IconFile, int IconIndex)? Read(string link)
    {
        try
        {
            var shell = (IShellLinkW)new ShellLink();
            try
            {
                ((IPersistFile)shell).Load(link, 0);
                var target = new StringBuilder(1024);
                shell.GetPath(target, target.Capacity, IntPtr.Zero, 0);
                var iconFile = new StringBuilder(1024);
                shell.GetIconLocation(iconFile, iconFile.Capacity, out int index);
                return (target.ToString(), iconFile.ToString(), index);
            }
            finally
            {
                Marshal.FinalReleaseComObject(shell);
            }
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or IOException or InvalidCastException)
        {
            return null;
        }
    }

    /// <summary>Creates a shortcut. Used by tests and nothing else in Kiitou.</summary>
    public static void Create(string link, string target)
    {
        var shell = (IShellLinkW)new ShellLink();
        try
        {
            shell.SetPath(target);
            ((IPersistFile)shell).Save(link, true);
        }
        finally
        {
            Marshal.FinalReleaseComObject(shell);
        }
    }

    private bool TryRepoint(string link, string icon)
    {
        try
        {
            var shell = (IShellLinkW)new ShellLink();
            try
            {
                ((IPersistFile)shell).Load(link, 2 /* STGM_READWRITE */);
                var target = new StringBuilder(1024);
                shell.GetPath(target, target.Capacity, IntPtr.Zero, 0);
                if (target.Length == 0 || !SamePath(target.ToString(), _exePath)) return false;

                var current = new StringBuilder(1024);
                shell.GetIconLocation(current, current.Capacity, out int index);
                if (SamePath(current.ToString(), icon) && index == 0) return false;

                shell.SetIconLocation(icon, 0);
                ((IPersistFile)shell).Save(link, true);
                return true;
            }
            finally
            {
                Marshal.FinalReleaseComObject(shell);
            }
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or IOException or InvalidCastException)
        {
            return false;
        }
    }

    private static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(Environment.ExpandEnvironmentVariables(a)),
                Path.GetFullPath(Environment.ExpandEnvironmentVariables(b)), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    // ---- Windows shell -------------------------------------------------------------------

    private const int AssociationsChanged = 0x08000000; // SHCNE_ASSOCCHANGED
    private const int UpdateItem = 0x00002000;          // SHCNE_UPDATEITEM
    private const uint IdList = 0x0000;                 // SHCNF_IDLIST
    private const uint PathW = 0x0005;                  // SHCNF_PATHW

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(int eventId, uint flags, string item1, IntPtr item2);

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink;

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int maxPath, IntPtr findData, uint flags);
        void GetIDList(out IntPtr idList);
        void SetIDList(IntPtr idList);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int maxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder dir, int maxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int maxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short hotkey);
        void SetHotkey(short hotkey);
        void GetShowCmd(out int showCmd);
        void SetShowCmd(int showCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder iconPath, int maxPath, out int iconIndex);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string iconPath, int iconIndex);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string relativePath, uint reserved);
        void Resolve(IntPtr window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }
}
