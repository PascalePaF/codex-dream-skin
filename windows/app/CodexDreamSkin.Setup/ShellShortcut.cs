using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace CodexDreamSkin.Setup;

// WScript.Shell can replace characters outside the system code page with '?'.
// Keep both the .lnk filename and its fields Unicode. Never resolve or launch
// a link while checking whether it belongs to this installation.
internal sealed record ShellShortcut(string Target, string Arguments, string Directory, string Icon,
    int IconIndex = 0, string Description = "", ushort Hotkey = 0, int ShowCommand = 1)
{
  private static IShellLinkW Create() =>
    (IShellLinkW)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"), true)!)!;

  internal static ShellShortcut Read(string path)
  {
    var link = Create();
    try
    {
      ((IPersistFile)link).Load(path, 0); // STGM_READ
      const int capacity = 32768;
      const uint rawPath = 4; // SLGP_RAWPATH
      var text = new StringBuilder(capacity);
      link.GetPath(text, capacity, IntPtr.Zero, rawPath);
      var target = text.ToString();
      link.GetArguments(text.Clear(), capacity);
      var arguments = text.ToString();
      link.GetWorkingDirectory(text.Clear(), capacity);
      var folder = text.ToString();
      link.GetIconLocation(text.Clear(), capacity, out var index);
      var icon = text.ToString();
      link.GetDescription(text.Clear(), capacity);
      link.GetHotkey(out var hotkey);
      link.GetShowCmd(out var show);
      return new(target, arguments, folder, icon, index, text.ToString(), hotkey, show);
    }
    finally { Marshal.FinalReleaseComObject(link); }
  }

  internal void Save(string path)
  {
    var link = Create();
    try
    {
      link.SetPath(Target);
      link.SetArguments(Arguments);
      link.SetWorkingDirectory(Directory);
      link.SetIconLocation(Icon, IconIndex);
      link.SetDescription(Description);
      link.SetHotkey(Hotkey);
      link.SetShowCmd(ShowCommand);
      ((IPersistFile)link).Save(path, true);
    }
    finally { Marshal.FinalReleaseComObject(link); }
  }

  // shobjidl_core.h vtable order, including the unused PIDL and resolution slots.
  [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  private interface IShellLinkW
  {
    void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder value, int length, IntPtr findData, uint flags);
    void GetIDList(out IntPtr id);
    void SetIDList(IntPtr id);
    void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder value, int length);
    void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string value);
    void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder value, int length);
    void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string value);
    void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder value, int length);
    void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string value);
    void GetHotkey(out ushort value);
    void SetHotkey(ushort value);
    void GetShowCmd(out int value);
    void SetShowCmd(int value);
    void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder value, int length, out int index);
    void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string value, int index);
    void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string value, uint reserved);
    void Resolve(IntPtr window, uint flags);
    void SetPath([MarshalAs(UnmanagedType.LPWStr)] string value);
  }
}
