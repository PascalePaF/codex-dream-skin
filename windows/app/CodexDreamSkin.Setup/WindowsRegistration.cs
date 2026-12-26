using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace CodexDreamSkin.Setup;

// Own one branded entry. Never enumerate desktop shortcuts or remove by display name.
internal sealed partial class WindowsRegistration : ISetupRegistration
{
  internal const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\PascalePaF.codex-dream-skin";
  internal const string LegacyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{DCCDAF1A-9ACD-4AAB-B55B-DF17EB2CDA2E}_is1";
  internal const string BackupPath = @"Software\PascalePaF\codex dream skin\InstallerBackup";
  private const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
  private const string RunValue = "CodexDreamSkinManager";
  private readonly IStore store;
  private readonly string desktop, programs;
  internal WindowsRegistration() : this(new CurrentUserStore(),
    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.Programs, Environment.SpecialFolderOption.DoNotVerify)) { }
  internal WindowsRegistration(IStore store, string desktop, string programs)
  {
    if (!Path.IsPathFullyQualified(programs)) throw new IOException("无法定位当前用户的开始菜单。");
    this.store = store; this.desktop = desktop; this.programs = programs;
  }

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

  public IRegistrationChange Prepare(string root, InstallManifest manifest, bool legacyMigration) => new Change(this, root, manifest, legacyMigration);
  internal static bool OwnsStartupCommand(string? command, string manager) =>
    string.Equals(command, "\"" + manager + "\" --minimized", StringComparison.OrdinalIgnoreCase);

  private static bool Same(Snapshot? left, Snapshot? right) => JsonSerializer.Serialize(left) == JsonSerializer.Serialize(right);
  private static string? String(Snapshot? snapshot, string name) => snapshot?.Values.FirstOrDefault(value => string.Equals(value.Name, name, StringComparison.OrdinalIgnoreCase))?.Data as string;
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

  private static bool KnownInnoEntry(Snapshot data, string root)
  {
    bool Matches(string field, string expected) =>
      string.Equals(String(data, field), expected, StringComparison.OrdinalIgnoreCase);
    return (Matches("InstallLocation", root) || Matches("InstallLocation", root + @"\")) &&
      Matches("Inno Setup: App Path", root) && Matches("DisplayName", LegacyShortcuts.Name) &&
      Matches("Publisher", LegacyShortcuts.Name + " contributors") &&
      Matches("UninstallString", "\"" + Path.Combine(root, "unins000.exe") + "\"");
  }

  private sealed class Change : IRegistrationChange
  {
    private readonly string root, shortcutPath;
    private readonly InstallManifest manifest;
    private readonly IStore store;
    private readonly Snapshot? original, legacy, originalBackup;
    private Snapshot? written, writtenBackup;
    private readonly LegacyShortcuts? oldLinks;
    private readonly byte[]? shortcut;
    private OwnedFile? writtenShortcut;
    private readonly string? startupCommand;
    private bool registryTouched, legacyTouched, backupTouched, shortcutTouched, startupTouched;
    public Change(WindowsRegistration owner, string root, InstallManifest manifest, bool migrate)
    {
      this.root = root; this.manifest = manifest; store = owner.store;
      shortcutPath = Path.Combine(owner.programs, "codex dream skin.lnk");
      original = written = store.Read(KeyPath);
      if (original is not null && (String(original, "ProductId") != InstallFiles.ProductId ||
          String(original, "InstallationId") != manifest.InstallationId ||
          !string.Equals(String(original, "InstallLocation"), root, StringComparison.OrdinalIgnoreCase)))
        throw new IOException("发现另一处安装，请在原安装位置更新。");
      VerifyShortcut(shortcutPath, InstallFiles.At(root, InstallFiles.Manager));
      shortcut = File.Exists(shortcutPath) ? File.ReadAllBytes(shortcutPath) : null;
      var command = store.ReadStartup();
      if (OwnsStartupCommand(command, InstallFiles.At(root, InstallFiles.Manager))) startupCommand = command;

      // A previous upgrade may already have replaced the old EXE while leaving
      // Inno entries behind. Inspect verified managed upgrades and repairs too.
      if (!migrate && InstallFiles.ReadManifest(root)?.InstallationId != manifest.InstallationId &&
          !File.Exists(InstallFiles.At(root, InstallFiles.ReinstallReceipt))) return;
      oldLinks = new LegacyShortcuts(root, owner.desktop, owner.programs);
      if (store.Read(LegacyPath) is not { } prior) return;
      if (!KnownInnoEntry(prior, root))
      {
        if (migrate) throw new IOException("旧卸载入口归属不明，不能自动替换。");
        return;
      }
      legacy = prior;
      originalBackup = writtenBackup = store.Read(BackupPath);
    }

    private void Set(string path, Value value, ref Snapshot? last, ref bool touched)
    {
      if (!Same(store.Read(path), last)) throw new IOException("程序注册入口在更新期间变化。");
      if (last?.Values.Any(v => v.Name == value.Name && v.Kind == value.Kind && Equals(v.Data, value.Data)) == true) return;
      touched = true;
      store.Set(path, value);
      last = store.Read(path);
      if (last?.Values.Any(v => string.Equals(v.Name, value.Name, StringComparison.OrdinalIgnoreCase) &&
          v.Kind == value.Kind && Equals(v.Data, value.Data)) != true)
        throw new IOException("无法确认程序注册信息已保存。");
    }

    public void Install()
    {
      CheckOriginal();
      var installed = InstallFiles.ReadManifest(root);
      if (installed?.Version != manifest.Version || installed?.InstallationId != manifest.InstallationId)
        throw new IOException("安装清单版本或安装身份已变化。");
      // Keep the existing verified Start entry byte for byte, including user customization.
      if (shortcut is null)
      {
        var folder = Path.GetDirectoryName(shortcutPath)!; InstallFiles.Safe(folder); Directory.CreateDirectory(folder);
        var temporary = Path.Combine(folder, ".codex-dream-skin-" + Guid.NewGuid().ToString("N") + ".lnk");
        try
        {
          InstallFiles.Safe(temporary); WriteShortcut(temporary, InstallFiles.At(root, InstallFiles.Manager), InstallFiles.At(root, InstallFiles.Icon));
          writtenShortcut = InstallFiles.Describe(temporary);
          File.Move(temporary, shortcutPath);
          shortcutTouched = true;
        }
        finally { if (File.Exists(temporary)) { InstallFiles.Safe(temporary); File.Delete(temporary); } }
      }

      void Register(string name, object value, RegistryValueKind kind = RegistryValueKind.String) =>
        Set(KeyPath, new(name, kind, value), ref written, ref registryTouched);
      Register("DisplayName", "codex dream skin"); Register("DisplayVersion", manifest.Version);
      Register("Publisher", "PascalePaF / Codex Dream Skin contributors");
      Register("InstallLocation", root); Register("ProductId", InstallFiles.ProductId); Register("InstallationId", manifest.InstallationId);
      Register("DisplayIcon", InstallFiles.At(root, InstallFiles.Icon));
      Register("UninstallString", "\"" + InstallFiles.At(root, InstallFiles.Setup) + "\" --uninstall");
      Register("NoModify", 1, RegistryValueKind.DWord); Register("NoRepair", 1, RegistryValueKind.DWord);
      Register("URLInfoAbout", "https://github.com/PascalePaF/codex-dream-skin");

      if (legacy is not null)
      {
        var serialized = JsonSerializer.Serialize(legacy);
        if (originalBackup is not null && (String(originalBackup, "LegacyUninstallValues") != serialized ||
            !string.Equals(String(originalBackup, "InstallLocation"), root, StringComparison.OrdinalIgnoreCase)))
          throw new IOException("现有卸载备份与旧项目不匹配，已保留原备份。");
        Set(BackupPath, new("InstallLocation", RegistryValueKind.String, root), ref writtenBackup, ref backupTouched);
        Set(BackupPath, new("LegacyUninstallValues", RegistryValueKind.String, serialized), ref writtenBackup, ref backupTouched);
        if (!Same(store.Read(LegacyPath), legacy) || !Same(store.Read(BackupPath), writtenBackup))
          throw new IOException("旧安装注册信息已变化。");
        store.Delete(LegacyPath); legacyTouched = true;
        if (store.Read(LegacyPath) is not null) throw new IOException("旧卸载入口仍在使用。");
      }
      SystemRegistration.Check(manifest, legacy is not null, (path, name) => String(store.Read(path), name));
      store.VerifySystem(manifest, legacy is not null);
      if (!Same(store.Read(KeyPath), written)) throw new IOException("安装信息在验证期间已变化。");
      oldLinks?.Retire();
    }
    public void Uninstall()
    {
      CheckOriginal();
      if (shortcut is not null) { InstallFiles.Safe(shortcutPath); File.Delete(shortcutPath); shortcutTouched = true; }
      registryTouched = true; store.Delete(KeyPath); written = null;
      if (startupCommand is not null) { store.ReplaceStartup(startupCommand, null); startupTouched = true; }
    }
    private void CheckOriginal()
    {
      if (!Same(store.Read(KeyPath), original)) throw new IOException("安装入口在操作期间已变化。");
      InstallFiles.Safe(shortcutPath);
      if (shortcut is null ? File.Exists(shortcutPath) : !File.Exists(shortcutPath) || !File.ReadAllBytes(shortcutPath).SequenceEqual(shortcut))
        throw new IOException("开始菜单快捷方式在操作期间已变化。");
    }
    public void Rollback()
    {
      void Registration(string path, Snapshot? before, Snapshot? after, bool touched)
      {
        if (!touched) return;
        var current = store.Read(path);
        if (Same(current, before)) return;
        if (!Same(current, after)) throw new IOException("程序注册入口已变化，无法安全回滚。");
        store.Restore(path, before);
      }
      // A denied registry write must not prevent restoration of the shortcut
      // or other independent registration domains.
      RollbackAll(
        () => oldLinks?.Rollback(),
        () => Registration(LegacyPath, legacy, null, legacyTouched),
        () => Registration(BackupPath, originalBackup, writtenBackup, backupTouched),
        () => Registration(KeyPath, original, written, registryTouched),
        () => { if (startupTouched) store.ReplaceStartup(null, startupCommand); },
        () =>
        {
          if (!shortcutTouched) return;
          InstallFiles.Safe(shortcutPath);
          if (writtenShortcut is not null && File.Exists(shortcutPath)) InstallFiles.DeleteVerified(shortcutPath, writtenShortcut);
          else if (File.Exists(shortcutPath)) throw new IOException("快捷方式已变化，无法安全回滚。");
          if (shortcut is not null) using (var file = new FileStream(shortcutPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)) file.Write(shortcut);
        });
    }
  }
}
