using System.Runtime.InteropServices;
using System.Security.Principal;

namespace CodexDreamSkin.Setup;

// All writes stay in the normal current-user Registry API. An independent,
// read-only Windows provider can see a different view from a packaged caller.
internal static class SystemRegistration
{
  internal static void Verify(InstallManifest manifest, bool retiredLegacy)
  {
    var sid = WindowsIdentity.GetCurrent().User?.Value ?? throw new IOException("无法核验当前用户。");
    var objects = new Stack<object>();
    dynamic Hold(object value) { objects.Push(value); return value; }
    try
    {
      var type = Type.GetTypeFromProgID("WbemScripting.SWbemLocator") ?? throw new IOException("无法访问 Windows 注册信息服务。");
      dynamic locator = Hold(Activator.CreateInstance(type)!);
      dynamic service = Hold(locator.ConnectServer(".", @"root\default"));
      dynamic provider = Hold(service.Get("StdRegProv"));
      dynamic input = Hold(provider.Methods_.Item("GetStringValue").InParameters.SpawnInstance_());
      input.Properties_.Item("hDefKey").Value = 0x80000003u; // HKEY_USERS
      string? Read(string path, string name)
      {
        input.Properties_.Item("sSubKeyName").Value = sid + "\\" + path;
        input.Properties_.Item("sValueName").Value = name;
        dynamic result = Hold(service.ExecMethod("StdRegProv", "GetStringValue", input));
        int status = Convert.ToInt32(result.Properties_.Item("ReturnValue").Value);
        if (status == 2) return null;
        if (status != 0) throw new IOException("Windows 无法核对卸载入口。");
        return (string?)result.Properties_.Item("sValue").Value;
      }
      Check(manifest, retiredLegacy, Read);
    }
    catch (Exception error) when (error is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
    { throw new IOException("Windows 注册信息服务无法核验安装结果。", error); }
    finally { foreach (var item in objects) Marshal.ReleaseComObject(item); }
  }

  internal static void Check(InstallManifest manifest, bool retiredLegacy, Func<string, string, string?> read)
  {
    string? Value(string name) => read(WindowsRegistration.KeyPath, name);
    var oldRoot = read(WindowsRegistration.LegacyPath, "InstallLocation");
    var duplicate = string.Equals(oldRoot?.TrimEnd('\\'), manifest.Root, StringComparison.OrdinalIgnoreCase) &&
      read(WindowsRegistration.LegacyPath, "DisplayName") == LegacyShortcuts.Name &&
      string.Equals(read(WindowsRegistration.LegacyPath, "UninstallString"), "\"" + Path.Combine(manifest.Root, "unins000.exe") + "\"",
        StringComparison.OrdinalIgnoreCase);
    if (Value("DisplayName") != "codex dream skin" || Value("DisplayVersion") != manifest.Version || Value("ProductId") != manifest.Product ||
        Value("InstallationId") != manifest.InstallationId ||
        !string.Equals(Value("InstallLocation"), manifest.Root, StringComparison.OrdinalIgnoreCase) ||
        !string.Equals(Value("UninstallString"), "\"" + InstallFiles.At(manifest.Root, InstallFiles.Setup) + "\" --uninstall",
          StringComparison.OrdinalIgnoreCase) ||
        duplicate || (retiredLegacy && oldRoot is not null))
      throw new IOException("Windows 中的卸载入口与本次安装不一致。请从资源管理器打开安装包后重试。");
  }
}
