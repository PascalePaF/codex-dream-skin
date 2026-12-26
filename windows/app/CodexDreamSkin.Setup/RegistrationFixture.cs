using Microsoft.Win32;
using System.Text.Json;
using Registration = CodexDreamSkin.Setup.WindowsRegistration;

namespace CodexDreamSkin.Setup;

// Real .lnk files under the test directory. No access to the actual shell folders,
// App Paths, startup registration, user registry, or manager processes.
internal sealed class RegistrationFixture : Registration.IStore
{
  private readonly Dictionary<string, Registration.Snapshot> keys = new();
  private readonly string desktop, programs;
  internal string OldDesktop => Path.Combine(desktop, LegacyShortcuts.Name + ".lnk");
  internal string OldMenu => Path.Combine(programs, LegacyShortcuts.Name, LegacyShortcuts.Name + ".lnk");
  internal string EnglishDesktop => Path.Combine(desktop, "codex dream skin.lnk");
  internal string EnglishMenu => Path.Combine(programs, "codex dream skin.lnk");
  internal string? Startup;
  internal string? SystemVersion;
  internal int Writes;
  internal string? Version => Field(Registration.KeyPath, "DisplayVersion");
  internal WindowsRegistration RegistrationForTest => new(this, desktop, programs);
  internal RegistrationFixture(string path)
  {
    desktop = Path.Combine(path, "Desktop"); programs = Path.Combine(path, "Programs");
    Directory.CreateDirectory(desktop); Directory.CreateDirectory(programs);
  }

  public Registration.Snapshot? Read(string path) => keys.GetValueOrDefault(path);
  public void Set(string path, Registration.Value value)
  {
    Writes++;
    var values = Read(path)?.Values ?? Array.Empty<Registration.Value>();
    keys[path] = new(values.Where(v => v.Name != value.Name).Append(value).OrderBy(v => v.Name, StringComparer.Ordinal).ToArray());
  }
  public void Delete(string path) { Writes++; keys.Remove(path); }
  public void Restore(string path, Registration.Snapshot? value)
  { if (value is null) keys.Remove(path); else keys[path] = value; }
  public string? ReadStartup() => Startup;
  public void ReplaceStartup(string? expected, string? replacement)
  { Require(Startup == expected, "Unexpected startup change."); Startup = replacement; }
  public void VerifySystem(InstallManifest manifest, bool retiredLegacy) => SystemRegistration.Check(manifest, retiredLegacy,
    (path, field) => field == "DisplayVersion" && SystemVersion is not null ? SystemVersion : Field(path, field));
  private string? Field(string path, string name) => Read(path)?.Values.FirstOrDefault(v => v.Name == name)?.Data as string;
  private string Snapshot() => JsonSerializer.Serialize(keys.OrderBy(k => k.Key));
  internal void Seed(string root)
  {
    WriteLink(OldDesktop, root); WriteLink(OldMenu, root);
    File.WriteAllText(EnglishDesktop, "user's own shortcut");
    Startup = "\"" + InstallFiles.At(root, InstallFiles.Manager) + "\" --minimized";
    void Inno(string name, string data) => Set(Registration.LegacyPath, new(name, RegistryValueKind.String, data));
    Inno("InstallLocation", root + @"\"); Inno("Inno Setup: App Path", root);
    Inno("UninstallString", "\"" + Path.Combine(root, "unins000.exe") + "\"");
    Inno("DisplayName", "Codex 动态壁纸"); Inno("Publisher", "Codex 动态壁纸 contributors"); Inno("DisplayVersion", "1.8.8");
  }
  private static void WriteLink(string path, string root, string? target = null, string suffix = "", string description = "")
  {
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    var item = new ShellShortcut(target ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
      @"System32\WindowsPowerShell\v1.0\powershell.exe"),
      "-NoProfile -STA -WindowStyle Hidden -ExecutionPolicy RemoteSigned -File \"" +
        Path.Combine(root, "setup-bootstrap.ps1") + "\" -LaunchTray -ShowWindow" + suffix,
      root, Path.Combine(root, @"payload\assets\codex-dream-skin.ico"), Description: description);
    item.Save(path);
    Require(File.Exists(path) && ShellShortcut.Read(path) == item, "Unicode shortcut did not round-trip.");
  }
  private static void Require(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); }
  private static void Reject(Action action)
  { try { action(); } catch (IOException) { return; } throw new InvalidOperationException("Registration fault was accepted."); }

  internal static void Run(string directory, SetupPayload one, SetupPayload two, IManagerExit exit, Action<string> pass)
  {
    var unicode = Path.Combine(directory, "桌面 – Δοκιμή");
    var samplePath = Path.Combine(unicode, "旧快捷方式.lnk");
    var location = Path.Combine(unicode, "安装 目录");
    Directory.CreateDirectory(location);
    WriteLink(samplePath, location, description: "用户定制 – Καλημέρα");
    var saved = ShellShortcut.Read(samplePath);
    Require(saved.Directory == location && saved.Arguments == LegacyShortcuts.Arguments(location) &&
      saved.Description == "用户定制 – Καλημέρα", "Shell link fields changed with the system code page.");
    pass("Unicode shell link path, arguments and description survive the system code page");

    var data = new RegistrationFixture(Path.Combine(directory, "shell"));
    var engine = new InstallEngine(data.RegistrationForTest, exit);
    var root = Path.Combine(directory, "App");
    var first = engine.InstallAsync(root, one).GetAwaiter().GetResult();
    Require(data.Version == first.Version && !File.Exists(data.EnglishDesktop) && File.Exists(data.EnglishMenu) &&
      !File.Exists(data.OldMenu) && !File.Exists(data.OldDesktop), "Unexpected shortcut on fresh install.");
    var menu = InstallFiles.Hash(data.EnglishMenu);
    data.Seed(root);
    var desktop = InstallFiles.Hash(data.EnglishDesktop); var startup = data.Startup;
    var old = new[] { data.OldDesktop, data.OldMenu }.Select(InstallFiles.Hash).ToArray();
    var initial = data.Snapshot();
    Reject(() => SystemRegistration.Check(first, false, data.Field));
    pass("system view with hidden duplicate Inno registration rejected");
    void Preserved()
    {
      Require(data.Startup == startup && InstallFiles.Hash(data.EnglishDesktop) == desktop &&
        InstallFiles.Hash(data.EnglishMenu) == menu, "Installation changed user entries.");
    }
    void RolledBack()
    {
      Preserved();
      Require(data.Snapshot() == initial && InstallFiles.ReadManifest(root)?.Version == first.Version &&
        InstallFiles.Hash(data.OldDesktop) == old[0] && InstallFiles.Hash(data.OldMenu) == old[1],
        "Failed update did not restore all registration domains.");
    }
    data.SystemVersion = first.Version;
    Reject(() => engine.InstallAsync(root, two).GetAwaiter().GetResult());
    RolledBack(); data.SystemVersion = null;
    pass("divergent Windows system view rejects stale version and restores files and registrations");
    engine.Fault = point =>
    {
      if (point != "registered") return;
      Require(!File.Exists(data.OldDesktop) && !File.Exists(data.OldMenu), "Legacy shortcuts were not retired.");
      throw new IOException("injected late failure");
    };
    Reject(() => engine.InstallAsync(root, two).GetAwaiter().GetResult());
    RolledBack(); engine.Fault = null;
    pass("late failure restores original shortcut bytes, old uninstall record and prior version");
    var current = engine.InstallAsync(root, two).GetAwaiter().GetResult(); Preserved();
    Require(data.Version == current.Version && current.InstallationId == first.InstallationId &&
      !File.Exists(data.OldMenu) && !File.Exists(data.OldDesktop) && data.Read(Registration.LegacyPath) is null &&
      data.Read(Registration.BackupPath) is not null, "Managed upgrade left a duplicate.");
    var writes = data.Writes;
    engine.InstallAsync(root, two).GetAwaiter().GetResult(); Preserved();
    Require(data.Writes == writes && !File.Exists(data.OldMenu) && !File.Exists(data.OldDesktop), "Repeat changed registration.");
    data.Set(Registration.KeyPath, new("DisplayVersion", RegistryValueKind.String, "stale"));
    engine.InstallAsync(root, two).GetAwaiter().GetResult(); Preserved();
    Require(data.Version == current.Version && data.Writes == writes + 2, "Repair did not target the single stale field.");
    pass("managed repair removes residual Inno entries, preserves both English shortcuts and startup, repeat is idempotent");

    var other = Path.Combine(directory, "other"); Directory.CreateDirectory(other);
    WriteLink(data.OldDesktop, root, InstallFiles.At(root, InstallFiles.Manager));
    WriteLink(data.OldMenu, root, suffix: " -Install");
    var custom = InstallFiles.Hash(data.OldDesktop); var extra = InstallFiles.Hash(data.OldMenu);
    engine.InstallAsync(root, two).GetAwaiter().GetResult();
    Require(InstallFiles.Hash(data.OldDesktop) == custom && InstallFiles.Hash(data.OldMenu) == extra, "Foreign shortcut changed.");
    WriteLink(data.OldDesktop, other); WriteLink(data.OldMenu, root, description: "custom");
    engine.InstallAsync(root, two).GetAwaiter().GetResult();
    Require(File.Exists(data.OldDesktop) && File.Exists(data.OldMenu), "Other root or user customization lost.");
    WriteLink(data.OldDesktop, root);
    var prepared = new LegacyShortcuts(root, data.desktop, data.programs);
    File.WriteAllText(data.OldDesktop, "new user file"); prepared.Retire();
    Require(File.ReadAllText(data.OldDesktop) == "new user file", "Changed shortcut lost.");
    Require(LegacyShortcuts.CloudDirectory(0x9000601a) && LegacyShortcuts.CloudDirectory(0x9000701a) &&
      !LegacyShortcuts.CloudDirectory(0xa0000003) && !LegacyShortcuts.CloudDirectory(0xa000000c), "Cloud tag allowlist mismatch.");
    pass("other program, arguments, folder, customized and replaced shortcuts preserved / cloud tag scope");
    data.Set(Registration.LegacyPath, new("InstallLocation", RegistryValueKind.String, other));
    data.Set(Registration.LegacyPath, new("DisplayName", RegistryValueKind.String, LegacyShortcuts.Name));
    var foreign = data.Snapshot();
    engine.InstallAsync(root, two).GetAwaiter().GetResult();
    Require(data.Snapshot() == foreign, "Foreign installation's key changed.");
    pass("unrelated legacy registration retained");
    var redirected = Path.Combine(directory, "redirected");
    WriteLink(Path.Combine(other, LegacyShortcuts.Name + ".lnk"), root);
    SetupSelfTest.CreateJunction(redirected, other);
    try
    {
      new LegacyShortcuts(root, redirected, "").Retire();
      Require(File.Exists(Path.Combine(other, LegacyShortcuts.Name + ".lnk")), "Reparse target touched.");
    }
    finally { Directory.Delete(redirected, recursive: false); }
    pass("real junction with matching shortcut rejected");

    var legacyRoot = Path.Combine(directory, "prior", "App");
    Directory.CreateDirectory(Path.Combine(legacyRoot, "payload"));
    var manager = InstallFiles.At(legacyRoot, InstallFiles.Manager);
    File.WriteAllText(manager, "verified old version");
    var legacy = new RegistrationFixture(Path.Combine(directory, "prior-shell"));
    legacy.Seed(legacyRoot);
    var allowed = new SetupPayload { SelfPath = two.SelfPath, Open = two.Open,
      Metadata = two.Metadata with { LegacyManagerSha256 = new[] { InstallFiles.Hash(manager) } } };
    new InstallEngine(legacy.RegistrationForTest, exit).InstallAsync(legacyRoot, allowed).GetAwaiter().GetResult();
    Require(legacy.Version == current.Version && legacy.Read(Registration.LegacyPath) is null &&
      !File.Exists(legacy.OldMenu) && !File.Exists(legacy.OldDesktop) && File.Exists(legacy.EnglishMenu),
      "Initial allowlisted legacy migration failed.");
    pass("verified legacy upgrade migrates only the two Inno shell entries and the matching uninstall key");
  }
}
