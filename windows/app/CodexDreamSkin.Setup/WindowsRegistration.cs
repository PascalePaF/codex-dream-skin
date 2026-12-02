using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace CodexDreamSkin.Setup;

// Only the current user's branded entry and one verified shortcut are managed.
internal sealed class WindowsRegistration : ISetupRegistration
{
  internal const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\PascalePaF.codex-dream-skin";
  private const string LegacyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{DCCDAF1A-9ACD-4AAB-B55B-DF17EB2CDA2E}_is1";
  private const string BackupPath = @"Software\PascalePaF\codex dream skin\InstallerBackup";
  private const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
  private const string RunValue = "CodexDreamSkinManager";
  internal static string ShortcutPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "codex dream skin.lnk");

  internal static string? ExistingRoot()
  {
    using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
    if (key?.GetValue("ProductId") as string != InstallFiles.ProductId) return null;
    var root = key.GetValue("InstallLocation") as string;
    if (root is null) return null;
    var manifest = InstallFiles.ReadManifest(InstallFiles.Root(root));
    if (manifest is null || key.GetValue("InstallationId") as string != manifest.InstallationId)
      throw new IOException("现有安装记录与程序目录不一致，请先检查原目录。");
    return manifest.Root;
  }

  public IRegistrationChange Prepare(string root, InstallManifest manifest, bool legacyMigration) => new Change(root, manifest, legacyMigration);
  internal static bool OwnsStartupCommand(string? command, string manager) =>
    string.Equals(command, "\"" + manager + "\" --minimized", StringComparison.OrdinalIgnoreCase);

  private sealed record Value(string Name, RegistryValueKind Kind, object Data);
  private sealed record Snapshot(Value[] Values);
  private static Snapshot? Read(string path)
  {
    using var key = Registry.CurrentUser.OpenSubKey(path);
    if (key is null) return null;
    if (key.SubKeyCount != 0 || key.ValueCount > 64) throw new IOException("程序注册信息不符合预期。");
    var values = key.GetValueNames().OrderBy(name => name, StringComparer.Ordinal).Select(name => new Value(name, key.GetValueKind(name),
      key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) ?? "")).ToArray();
    if (JsonSerializer.Serialize(values).Length > 65536) throw new IOException("程序注册信息过大。");
    return new(values);
  }
  private static bool Same(Snapshot? left, Snapshot? right) => JsonSerializer.Serialize(left) == JsonSerializer.Serialize(right);
  private static string? String(Snapshot? snapshot, string name) => snapshot?.Values.FirstOrDefault(value => value.Name == name)?.Data as string;
  private static void Restore(string path, Snapshot? value)
  {
    Registry.CurrentUser.DeleteSubKey(path, throwOnMissingSubKey: false);
    if (value is null) return;
    using var key = Registry.CurrentUser.CreateSubKey(path);
    foreach (var item in value.Values) key.SetValue(item.Name, item.Data, item.Kind);
  }
  internal static void RollbackAll(params Action[] domains)
  {
    var failures = new List<Exception>();
    foreach (var domain in domains) { try { domain(); } catch (Exception exception) { failures.Add(exception); } }
    if (failures.Count != 0) throw new AggregateException("部分程序入口无法自动还原；其他入口已分别尝试恢复。", failures);
  }
  private static void VerifyShortcut(string path, string target)
  {
    InstallFiles.Safe(path);
    if (!File.Exists(path)) return;
    if (new FileInfo(path).Length > 65536) throw new IOException("开始菜单已有无法识别的同名快捷方式。");
    object? shell = null, link = null;
    try
    {
      shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell") ?? throw new IOException("无法访问 Windows 快捷方式服务。"));
      dynamic com = shell!; link = com.CreateShortcut(path); dynamic shortcut = link;
      if (!string.Equals(Path.GetFullPath((string)shortcut.TargetPath), target, StringComparison.OrdinalIgnoreCase) ||
          !string.IsNullOrEmpty((string)shortcut.Arguments)) throw new IOException("开始菜单的同名快捷方式不属于此安装。");
    }
    finally { if (link is not null) Marshal.FinalReleaseComObject(link); if (shell is not null) Marshal.FinalReleaseComObject(shell); }
  }
  private static void WriteShortcut(string path, string manager, string icon)
  {
    object? shell = null, link = null;
    try
    {
      shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!);
      dynamic com = shell!; link = com.CreateShortcut(path); dynamic shortcut = link;
      shortcut.TargetPath = manager; shortcut.Arguments = ""; shortcut.WorkingDirectory = Path.GetDirectoryName(manager)!;
      shortcut.IconLocation = icon + ",0"; shortcut.Description = "codex dream skin"; shortcut.Save();
    }
    finally { if (link is not null) Marshal.FinalReleaseComObject(link); if (shell is not null) Marshal.FinalReleaseComObject(shell); }
  }

  private sealed class Change : IRegistrationChange
  {
    private readonly string root; private readonly InstallManifest manifest;
    private readonly Snapshot? original, legacy, originalBackup; private Snapshot? written, writtenLegacy, writtenBackup;
    private readonly byte[]? shortcut; private OwnedFile? writtenShortcut;
    private readonly string? startupCommand;
    private bool registryTouched, legacyTouched, backupTouched, shortcutTouched, startupTouched;
    public Change(string root, InstallManifest manifest, bool migrate)
    {
      this.root = root; this.manifest = manifest; original = Read(KeyPath);
      written = original;
      if (original is not null && (String(original, "ProductId") != InstallFiles.ProductId ||
          String(original, "InstallationId") != manifest.InstallationId ||
          !string.Equals(String(original, "InstallLocation"), root, StringComparison.OrdinalIgnoreCase)))
        throw new IOException("发现另一处安装，请在原安装位置更新。");
      VerifyShortcut(ShortcutPath, InstallFiles.At(root, InstallFiles.Manager));
      shortcut = File.Exists(ShortcutPath) ? File.ReadAllBytes(ShortcutPath) : null;
      using (var run = Registry.CurrentUser.OpenSubKey(RunPath))
      {
        if (run?.GetValue(RunValue, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string command &&
            run.GetValueKind(RunValue) == RegistryValueKind.String && OwnsStartupCommand(command, InstallFiles.At(root, InstallFiles.Manager)))
          startupCommand = command;
      }
      // migrate is set only after an allowlisted legacy executable hash passed.
      if (migrate)
      {
        var candidate = Read(LegacyPath);
        if (candidate is not null)
        {
          var location = String(candidate, "InstallLocation");
          if (location is null || !string.Equals(InstallFiles.Root(location), root, StringComparison.OrdinalIgnoreCase))
            throw new IOException("旧卸载入口指向其他目录，不能自动替换。");
          legacy = candidate; originalBackup = Read(BackupPath);
          writtenBackup = originalBackup;
        }
      }
    }
    public void Install()
    {
      CheckOriginal();
      var folder = Path.GetDirectoryName(ShortcutPath)!; InstallFiles.Safe(folder); Directory.CreateDirectory(folder);
      var temporary = Path.Combine(folder, ".codex-dream-skin-" + Guid.NewGuid().ToString("N") + ".lnk");
      try
      {
        InstallFiles.Safe(temporary); WriteShortcut(temporary, InstallFiles.At(root, InstallFiles.Manager), InstallFiles.At(root, InstallFiles.Icon));
        if (shortcut is null) File.Move(temporary, ShortcutPath); else File.Replace(temporary, ShortcutPath, null);
        shortcutTouched = true; writtenShortcut = InstallFiles.Describe(ShortcutPath);
      }
      finally { if (File.Exists(temporary)) { InstallFiles.Safe(temporary); File.Delete(temporary); } }
      using (var key = Registry.CurrentUser.CreateSubKey(KeyPath))
      {
        registryTouched = true; written = Read(KeyPath);
        void Set(string name, object value, RegistryValueKind kind = RegistryValueKind.String)
        {
          if (!Same(Read(KeyPath), written)) throw new IOException("程序注册入口在更新期间变化。");
          key.SetValue(name, value, kind); written = Read(KeyPath);
        }
        Set("DisplayName", "codex dream skin"); Set("DisplayVersion", manifest.Version);
        Set("Publisher", "PascalePaF / Codex Dream Skin contributors");
        Set("InstallLocation", root); Set("ProductId", InstallFiles.ProductId); Set("InstallationId", manifest.InstallationId);
        Set("DisplayIcon", InstallFiles.At(root, InstallFiles.Icon));
        Set("UninstallString", "\"" + InstallFiles.At(root, InstallFiles.Setup) + "\" --uninstall");
        Set("NoModify", 1, RegistryValueKind.DWord); Set("NoRepair", 1, RegistryValueKind.DWord);
        Set("URLInfoAbout", "https://github.com/PascalePaF/codex-dream-skin");
      }
      written = Read(KeyPath);
      if (legacy is not null)
      {
        if (!Same(Read(LegacyPath), legacy) || !Same(Read(BackupPath), originalBackup)) throw new IOException("旧安装注册信息已变化。");
        using (var key = Registry.CurrentUser.CreateSubKey(BackupPath))
        {
          backupTouched = true; writtenBackup = Read(BackupPath);
          key.SetValue("InstallLocation", root); writtenBackup = Read(BackupPath);
          key.SetValue("LegacyUninstallValues", JsonSerializer.Serialize(legacy)); writtenBackup = Read(BackupPath);
        }
        legacyTouched = true; Registry.CurrentUser.DeleteSubKey(LegacyPath); writtenLegacy = null;
      }
    }
    public void Uninstall()
    {
      CheckOriginal();
      if (shortcut is not null) { InstallFiles.Safe(ShortcutPath); File.Delete(ShortcutPath); shortcutTouched = true; }
      registryTouched = true; Registry.CurrentUser.DeleteSubKey(KeyPath, false); written = null;
      if (startupCommand is not null)
      {
        using var run = Registry.CurrentUser.OpenSubKey(RunPath, writable: true);
        if (run?.GetValue(RunValue) as string != startupCommand) throw new IOException("登录启动入口已变化，卸载已停止。");
        run.DeleteValue(RunValue); startupTouched = true;
      }
    }
    private void CheckOriginal()
    {
      if (!Same(Read(KeyPath), original)) throw new IOException("安装入口在操作期间已变化。");
      InstallFiles.Safe(ShortcutPath);
      if (shortcut is null ? File.Exists(ShortcutPath) : !File.Exists(ShortcutPath) || !File.ReadAllBytes(ShortcutPath).SequenceEqual(shortcut))
        throw new IOException("开始菜单快捷方式在操作期间已变化。");
    }
    public void Rollback()
    {
      void Registration(string path, Snapshot? before, Snapshot? after, bool touched)
      {
        if (!touched) return;
        var current = Read(path);
        if (Same(current, before)) return;
        if (!Same(current, after)) throw new IOException("程序注册入口已变化，无法安全回滚。");
        Restore(path, before);
      }
      // A denied registry write must not prevent restoration of the shortcut
      // or other independent registration domains.
      RollbackAll(
        () => Registration(LegacyPath, legacy, writtenLegacy, legacyTouched),
        () => Registration(BackupPath, originalBackup, writtenBackup, backupTouched),
        () => Registration(KeyPath, original, written, registryTouched),
        () =>
        {
          if (!startupTouched) return;
          using var run = Registry.CurrentUser.CreateSubKey(RunPath);
          if (run.GetValue(RunValue) as string == startupCommand) return;
          if (run.GetValue(RunValue) is not null) throw new IOException("登录启动入口已变化，无法安全回滚。");
          run.SetValue(RunValue, startupCommand!, RegistryValueKind.String);
        },
        () =>
        {
          if (!shortcutTouched) return;
          InstallFiles.Safe(ShortcutPath);
          if (writtenShortcut is not null && File.Exists(ShortcutPath)) InstallFiles.DeleteVerified(ShortcutPath, writtenShortcut);
          else if (File.Exists(ShortcutPath)) throw new IOException("快捷方式已变化，无法安全回滚。");
          if (shortcut is not null) using (var file = new FileStream(ShortcutPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)) file.Write(shortcut);
        });
    }
  }
}
