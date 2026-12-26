using Microsoft.Win32;
using System.Text.Json;

namespace CodexDreamSkin.Setup;

// The same transaction is used for interactive Setup, --install-to and --update-from.
// Private tests replace registry I/O, never the ownership checks or shell operations.
internal sealed partial class WindowsRegistration
{
  internal sealed record Value(string Name, RegistryValueKind Kind, object Data);
  internal sealed record Snapshot(Value[] Values);
  internal interface IStore
  {
    Snapshot? Read(string path);
    void Set(string path, Value value);
    void Delete(string path);
    void Restore(string path, Snapshot? value);
    string? ReadStartup();
    void ReplaceStartup(string? expected, string? replacement);
    void VerifySystem(InstallManifest manifest, bool retiredLegacy);
  }

  private sealed class CurrentUserStore : IStore
  {
    public Snapshot? Read(string path)
    {
      using var key = Registry.CurrentUser.OpenSubKey(path);
      if (key is null) return null;
      if (key.SubKeyCount != 0 || key.ValueCount > 64) throw new IOException("程序注册信息不符合预期。");
      var values = key.GetValueNames().OrderBy(name => name, StringComparer.Ordinal).Select(name => new Value(name, key.GetValueKind(name),
        key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) ?? "")).ToArray();
      if (JsonSerializer.Serialize(values).Length > 65536) throw new IOException("程序注册信息过大。");
      return new(values);
    }
    public void Set(string path, Value value)
    {
      using var key = Registry.CurrentUser.CreateSubKey(path);
      key.SetValue(value.Name, value.Data, value.Kind);
    }
    public void Delete(string path) => Registry.CurrentUser.DeleteSubKey(path, throwOnMissingSubKey: false);
    public void Restore(string path, Snapshot? value)
    {
      Registry.CurrentUser.DeleteSubKey(path, throwOnMissingSubKey: false);
      if (value is null) return;
      using var key = Registry.CurrentUser.CreateSubKey(path);
      foreach (var item in value.Values) key.SetValue(item.Name, item.Data, item.Kind);
    }
    public string? ReadStartup()
    {
      using var run = Registry.CurrentUser.OpenSubKey(RunPath);
      return run?.GetValue(RunValue, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string command &&
        run.GetValueKind(RunValue) == RegistryValueKind.String ? command : null;
    }
    public void ReplaceStartup(string? expected, string? replacement)
    {
      using var run = Registry.CurrentUser.CreateSubKey(RunPath);
      var actual = run.GetValue(RunValue, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
      if (Equals(actual, replacement)) return;
      if (!Equals(actual, expected)) throw new IOException("登录启动入口已变化，已保留现有值。");
      if (replacement is null) run.DeleteValue(RunValue); else run.SetValue(RunValue, replacement, RegistryValueKind.String);
    }
    public void VerifySystem(InstallManifest manifest, bool retiredLegacy)
    {
      foreach (var name in new[] { InstallFiles.Setup, InstallFiles.Manager })
        if (System.Diagnostics.FileVersionInfo.GetVersionInfo(InstallFiles.At(manifest.Root, name)).ProductVersion != manifest.Version)
          throw new IOException("安装器、管理器和安装清单版本不一致。");
      SystemRegistration.Verify(manifest, retiredLegacy);
    }
  }
}
