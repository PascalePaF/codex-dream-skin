using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CodexDreamSkin.Setup;

internal static class SetupSelfTest
{
  internal static int Run(string directory)
  {
    var root = InstallFiles.Root(directory);
    if (!string.Equals(Path.GetPathRoot(root), @"D:\", StringComparison.OrdinalIgnoreCase) && !string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase))
      throw new IOException("Local installer fixtures must stay on D:.");
    if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any()) throw new IOException("Self-test needs a new empty private fixture directory.");
    Directory.CreateDirectory(root);
    var log = Path.Combine(root, "setup-self-test.log");
    try
    {
    void Pass(string name) => File.AppendAllText(log, "PASS " + name + Environment.NewLine);
    var one = Payload(root, "one"); var two = Payload(root, "two");
    UpdateCommandSelfTest.Run(Path.Combine(root, "update-command")); Pass("automatic update command uses private atomic-install and restart fixtures");
    RegistrationFixture.Run(Path.Combine(root, "registration"), one, two, new FakeExit(), Pass);
    CheckHeadless(root, one); Pass("headless install parsing / shared mutex contention / JSON receipts / errors create no GUI");
    var registration = new FakeRegistration(); var exit = new FakeExit(); var engine = new InstallEngine(registration, exit);
    var install = Path.Combine(root, "normal", "App");
    var first = engine.InstallAsync(install, one).GetAwaiter().GetResult();
    Require(registration.Installed && exit.Calls == 0 && first.Version == "fixture-one", "Fresh install failed.");
    Require(InstallFiles.ReadManifest(install)?.InstallationId == first.InstallationId, "Manifest did not commit."); Pass("fresh install / manifest / no process access");
    var userFile = Path.Combine(install, "payload", "wallpapers", "user-original.png"); Directory.CreateDirectory(Path.GetDirectoryName(userFile)!); File.WriteAllText(userFile, "source-media-never-delete");
    var settings = Path.Combine(install, "payload", "settings.json"); File.WriteAllText(settings, "user-settings");
    var unrelated = Path.Combine(install, "unrelated.txt"); File.WriteAllText(unrelated, "not-owned");
    var second = engine.InstallAsync(install, two).GetAwaiter().GetResult();
    Require(second.InstallationId == first.InstallationId && exit.Calls == 1 && exit.LastProtocol, "Upgrade did not preserve installation identity.");
    Require(File.ReadAllText(userFile) == "source-media-never-delete" && File.ReadAllText(settings) == "user-settings", "Upgrade changed user data."); Pass("upgrade preserves data and requests only owned manager exit");
    var original = Snapshot(install);
    engine.Fault = point => { if (point == "replaced:" + InstallFiles.Icon) throw new IOException("injected replacement failure"); };
    Reject(() => engine.InstallAsync(install, one).GetAwaiter().GetResult());
    Require(Equal(original, Snapshot(install)) && registration.Installed, "Replacement rollback changed the old install."); Pass("mid-replacement failure restores every original file");
    engine.Fault = point => { if (point == "registered") throw new IOException("injected registration failure"); };
    Reject(() => engine.InstallAsync(install, one).GetAwaiter().GetResult()); Require(Equal(original, Snapshot(install)), "Registration rollback failed."); Pass("registration failure rolls back files and registration"); engine.Fault = null;
    exit.Fail = true; Reject(() => engine.InstallAsync(install, one).GetAwaiter().GetResult()); Require(Equal(original, Snapshot(install)), "Close timeout changed existing install."); exit.Fail = false; Pass("normal-exit refusal preserves install without force termination");
    using (var cancellation = new CancellationTokenSource())
    { cancellation.Cancel(); Reject(() => engine.InstallAsync(install, one, cancellation: cancellation.Token).GetAwaiter().GetResult()); }
    Require(Equal(original, Snapshot(install)), "Cancellation changed installation."); Pass("cancel before commit preserves install");
    var damaged = new SetupPayload { Metadata = one.Metadata with { ManagerSha256 = new string('0', 64) }, Open = one.Open, SelfPath = one.SelfPath };
    Reject(() => engine.InstallAsync(install, damaged).GetAwaiter().GetResult()); Require(Equal(original, Snapshot(install)), "Bad package modified installation."); Pass("payload digest mismatch rejected");
    var unknown = Path.Combine(root, "unknown", "App"); Directory.CreateDirectory(unknown); File.WriteAllText(Path.Combine(unknown, "document.txt"), "keep");
    Reject(() => engine.InstallAsync(unknown, one).GetAwaiter().GetResult()); Require(File.ReadAllText(Path.Combine(unknown, "document.txt")) == "keep", "Unknown directory overwritten."); Pass("unknown nonempty directory refused");
    var manager = InstallFiles.At(install, InstallFiles.Manager); var bytes = File.ReadAllBytes(manager); File.AppendAllText(manager, "tamper");
    var tampered = Snapshot(install); Reject(() => engine.InstallAsync(install, one).GetAwaiter().GetResult()); Require(Equal(tampered, Snapshot(install)), "Modified owned file overwritten."); File.WriteAllBytes(manager, bytes); Pass("changed installed file refused");
    Require(WindowsRegistration.OwnsStartupCommand("\"" + manager + "\" --minimized", manager) &&
      !WindowsRegistration.OwnsStartupCommand("\"" + manager + "\" --another-action", manager) &&
      !WindowsRegistration.OwnsStartupCommand("\"D:\\other\\CodexDreamSkinManager.exe\" --minimized", manager) &&
      !WindowsRegistration.OwnsStartupCommand(manager + " --minimized", manager), "Startup ownership matching was not exact.");
    Pass("uninstall startup matching is limited to the exact manager command");
    var shortcutRestored = false; var laterRestored = false;
    try
    {
      WindowsRegistration.RollbackAll(() => throw new UnauthorizedAccessException("fixture-registry-denied"),
        () => shortcutRestored = true, () => throw new IOException("fixture-other-domain"), () => laterRestored = true);
      throw new InvalidOperationException("Rollback errors were lost.");
    }
    catch (AggregateException exception) { Require(exception.InnerExceptions.Count == 2 && shortcutRestored && laterRestored, "One rollback failure blocked other domains."); }
    Pass("registration rollback domains remain independent and aggregate failures");
    var legacy = Path.Combine(root, "legacy", "App"); Directory.CreateDirectory(Path.Combine(legacy, "payload"));
    File.WriteAllText(InstallFiles.At(legacy, InstallFiles.Manager), "legacy-verified"); File.WriteAllText(Path.Combine(legacy, "unins000.exe"), "never-execute-old-uninstaller");
    var allowLegacy = new SetupPayload { Metadata = two.Metadata with { LegacyManagerSha256 = new[] { InstallFiles.Hash(InstallFiles.At(legacy, InstallFiles.Manager)) } }, Open = two.Open, SelfPath = two.SelfPath };
    Reject(() => new InstallEngine(new FakeRegistration(), new FakeExit()).InstallAsync(legacy, two).GetAwaiter().GetResult());
    var legacyExit = new FakeExit(); var legacyRegistration = new FakeRegistration();
    new InstallEngine(legacyRegistration, legacyExit).InstallAsync(legacy, allowLegacy).GetAwaiter().GetResult();
    Require(legacyRegistration.LastLegacy && !legacyExit.LastProtocol && File.ReadAllText(Path.Combine(legacy, "unins000.exe")) == "never-execute-old-uninstaller", "Legacy adoption unsafe."); Pass("explicit legacy digest migration preserves old uninstaller without executing it");
    Reject(() => InstallFiles.At(install, @"..\outside.txt"));
    var manifestPath = InstallFiles.At(install, InstallFiles.Manifest); var manifestBytes = File.ReadAllBytes(manifestPath);
    File.WriteAllText(manifestPath, "{\"Schema\":1,\"Product\":\"wrong\",\"InstallationId\":null,\"Root\":null,\"Version\":\"bad\",\"Files\":null}");
    Reject(() => engine.UninstallAsync(install).GetAwaiter().GetResult()); File.WriteAllBytes(manifestPath, manifestBytes); Pass("manifest traversal and malformed ownership refused");
    var outside = Path.Combine(root, "junction-target"); Directory.CreateDirectory(outside); File.WriteAllText(Path.Combine(outside, "keep.txt"), "keep");
    var junction = Path.Combine(root, "junction"); CreateJunction(junction, outside);
    try { Reject(() => engine.InstallAsync(Path.Combine(junction, "App"), one).GetAwaiter().GetResult()); Require(File.ReadAllText(Path.Combine(outside, "keep.txt")) == "keep", "Reparse target changed."); }
    finally { Directory.Delete(junction, recursive: false); }
    Pass("real directory junction rejected before writes");
    engine.Fault = point => { if (point == "removed:" + InstallFiles.Icon) throw new IOException("injected uninstall failure"); };
    Reject(() => engine.UninstallAsync(install).GetAwaiter().GetResult()); Require(Equal(original, Snapshot(install)) && registration.Installed, "Uninstall file rollback failed.");
    engine.Fault = point => { if (point == "unregistered") throw new IOException("injected uninstall registration failure"); };
    Reject(() => engine.UninstallAsync(install).GetAwaiter().GetResult()); Require(Equal(original, Snapshot(install)) && registration.Installed, "Uninstall registration rollback failed."); Pass("uninstall file and registration rollback");
    engine.Fault = null; engine.UninstallAsync(install).GetAwaiter().GetResult();
    Require(!registration.Installed && InstallFiles.Owned.Append(InstallFiles.Manifest).All(name => !File.Exists(InstallFiles.At(install, name))), "Owned program files remain after uninstall.");
    Require(File.ReadAllText(userFile) == "source-media-never-delete" && File.ReadAllText(settings) == "user-settings" && File.ReadAllText(unrelated) == "not-owned", "Uninstall touched user data."); Pass("uninstall removes only manifest-owned files and preserves all user data");
    CheckReinstall(root, one, two, Pass);
    Render(root, one, uninstall: false); Render(root, one, uninstall: true); Render(root, one, uninstall: false, compact: true);
    Pass("modern install/uninstall offscreen render / nonempty pixels / no HWND / compact high-DPI footer bounds");
    Pass("all isolated installer checks complete; no registry writes, real process control or user windows"); return 0;
    }
    catch (Exception exception)
    {
      File.AppendAllText(log, "FAIL " + exception + Environment.NewLine);
      throw;
    }
  }
  private static void CheckReinstall(string root, SetupPayload one, SetupPayload two, Action<string> pass)
  {
    var registration = new FakeRegistration(); var exit = new FakeExit();
    var engine = new InstallEngine(registration, exit);
    InstallManifest Install(string path) => engine.InstallAsync(path, two).GetAwaiter().GetResult();
    void RejectChangeWhileStaging(string path, Action change)
    {
      var changed = false;
      var package = new SetupPayload { SelfPath = two.SelfPath, Metadata = two.Metadata, Open = name =>
      {
        if (!changed) { change(); changed = true; }
        return two.Open(name);
      } };
      Reject(() => engine.InstallAsync(path, package).GetAwaiter().GetResult());
      Require(changed && !registration.Installed && !File.Exists(InstallFiles.At(path, InstallFiles.Manifest)),
        "Staging did not recheck the original target.");
    }
    void Uninstall(string path) => engine.UninstallAsync(path).GetAwaiter().GetResult();
    var clean = Path.Combine(root, "reinstall-clean", "App");
    var first = engine.InstallAsync(clean, one).GetAwaiter().GetResult();
    Uninstall(clean);
    var fresh = Install(clean);
    Require(fresh.InstallationId != first.InstallationId && registration.Installed && exit.Calls == 1,
      "Reinstall must create a new identity without trying to close an absent manager.");
    Uninstall(clean);
    Require(!Directory.Exists(clean) || !Directory.EnumerateFileSystemEntries(clean).Any(), "Empty uninstall left files or directories.");
    pass("clean install / uninstall / reinstall / uninstall in the same directory");

    var changing = Path.Combine(root, "reinstall-changing", "App");
    Install(changing);
    var temporary = Path.Combine(changing, "payload", "editor.tmp");
    File.WriteAllText(temporary, "in progress");
    var observed = false;
    engine.Fault = point =>
    {
      if (point != "checking-retained" || observed) return;
      observed = true;
      File.Delete(temporary);
    };
    Uninstall(changing);
    engine.Fault = null;
    Require(observed && (!Directory.Exists(changing) || !Directory.EnumerateFileSystemEntries(changing).Any()),
      "A transient file caused an empty installation to keep a receipt.");
    Install(changing);
    File.WriteAllText(temporary, "keep");
    Uninstall(changing);
    Require(File.Exists(InstallFiles.At(changing, InstallFiles.ReinstallReceipt)), "Persistent data lost its reinstall proof.");
    Install(changing);
    Require(File.ReadAllText(temporary) == "keep", "A persistent .tmp file was changed on reinstall.");
    Uninstall(changing);
    using (var held = new FileStream(temporary, FileMode.Open, FileAccess.Read, FileShare.None))
      Reject(() => Snapshot(changing));
    Require(Snapshot(changing).ContainsKey(Path.GetRelativePath(changing, temporary)), "Snapshot dropped a locked file.");
    pass("persistent sharing violations fail the snapshot and released files are included");
    pass("transient files settle before uninstall commits / persistent .tmp data survives reinstall");

    var old = Path.Combine(root, "reinstall-a2", "App");
    var payload = Path.Combine(old, "payload");
    Directory.CreateDirectory(payload);
    var cache = Path.Combine(payload, "native-wallpaper-cache", "import-queue-state.json");
    Directory.CreateDirectory(Path.GetDirectoryName(cache)!); File.WriteAllText(cache, "preserve");
    var unknown = Snapshot(old);
    try { Install(old); throw new InvalidOperationException("An unverified cache was adopted."); }
    catch (IOException error) { Require(error.Message.Contains("保留") && error.Message.Contains("空文件夹"), "No safe guidance for old unverified data."); }
    Require(Equal(unknown, Snapshot(old)), "Unverified cached data changed.");
    File.Delete(cache); Directory.Delete(Path.GetDirectoryName(cache)!);
    var extra = Path.Combine(old, "extra"); Directory.CreateDirectory(extra);
    Reject(() => Install(old)); Directory.Delete(extra);
    Directory.Delete(payload);
    var target = Path.Combine(root, "payload-target"); Directory.CreateDirectory(target);
    CreateJunction(payload, target);
    try { Reject(() => Install(old)); Require(!Directory.EnumerateFileSystemEntries(target).Any(), "Wrote through a payload junction."); }
    finally { Directory.Delete(payload, recursive: false); }
    Directory.CreateDirectory(payload);
    var during = Path.Combine(payload, "arrived-during-staging.txt");
    RejectChangeWhileStaging(old, () => File.WriteAllText(during, "preserve"));
    Require(File.ReadAllText(during) == "preserve", "Staging removed a new user file."); File.Delete(during);
    Install(old);
    pass("A2 empty payload accepted only as a single ordinary empty directory / old data and junctions refused");

    Directory.CreateDirectory(Path.GetDirectoryName(cache)!); File.WriteAllText(cache, "queue");
    var update = Path.Combine(old, "Updates", "preserve.bin");
    Directory.CreateDirectory(Path.GetDirectoryName(update)!); File.WriteAllText(update, "retained update");
    var personal = Path.Combine(old, "notes.txt"); File.WriteAllText(personal, "untouched");
    var receipt = InstallFiles.At(old, InstallFiles.ReinstallReceipt);
    File.WriteAllText(receipt, "unrelated");
    var before = Snapshot(old);
    Reject(() => Uninstall(old));
    Require(registration.Installed && Equal(before, Snapshot(old)), "Uninstall overwrote an unrelated receipt or failed to roll back.");
    File.Delete(receipt);
    Uninstall(old);
    var proof = File.ReadAllBytes(receipt); var retained = Snapshot(old);
    Require(InstallFiles.ReadManifest(old) is null && !registration.Installed, "Retained data still looks installed.");
    var exits = exit.Calls;
    var other = Path.Combine(root, "reinstall-other", "App"); Directory.CreateDirectory(other);
    File.Copy(receipt, Path.Combine(other, Path.GetFileName(receipt)));
    Reject(() => Install(other));
    var damaged = proof.ToArray(); damaged[damaged.Length / 2] ^= 1;
    File.WriteAllBytes(receipt, damaged); Reject(() => Install(old));
    File.WriteAllBytes(receipt, new byte[65536]); Reject(() => Install(old));
    File.WriteAllBytes(receipt, proof);
    RejectChangeWhileStaging(old, () => File.WriteAllBytes(receipt, damaged));
    Require(File.ReadAllBytes(receipt).SequenceEqual(damaged), "Receipt changed during staging was overwritten.");
    File.WriteAllBytes(receipt, proof);
    var linkedCache = Path.Combine(payload, "preview-media-cache");
    CreateJunction(linkedCache, target);
    try { Reject(() => Install(old)); Require(!Directory.EnumerateFileSystemEntries(target).Any(), "Reused a redirected cache."); }
    finally { Directory.Delete(linkedCache, recursive: false); }
    var conflict = InstallFiles.At(old, InstallFiles.Manager); File.WriteAllText(conflict, "user-owned");
    Reject(() => Install(old)); Require(File.ReadAllText(conflict) == "user-owned", "Occupied manager file overwritten."); File.Delete(conflict);
    Require(Equal(retained, Snapshot(old)) && !registration.Installed && exits == exit.Calls, "Invalid proof or conflict touched installation.");
    pass("receipt collision blocks uninstall / moved, altered, oversized proof and occupied target rejected");
    pass("empty target and proof rechecked after staging / retained cache junction rejected");

    using (var locked = new FileStream(receipt, FileMode.Open, FileAccess.Read, FileShare.Read))
      Reject(() => Install(old));
    Require(!registration.Installed && Equal(retained, Snapshot(old)), "Locked receipt did not roll back registration and files.");
    foreach (var fault in new[] { "replaced:" + InstallFiles.Manager, "registered" })
    {
      var injected = false;
      engine.Fault = point => { if (point == fault) { injected = true; throw new IOException("injected reinstall failure"); } };
      Reject(() => Install(old));
      Require(injected && Equal(retained, Snapshot(old)) && !registration.Installed, "Failed reinstall lost the retry proof or user data.");
    }
    engine.Fault = null;
    Install(old);
    Require(registration.Installed && exits == exit.Calls && !File.Exists(receipt) &&
      File.ReadAllText(cache) == "queue" && File.ReadAllText(update) == "retained update" && File.ReadAllText(personal) == "untouched",
      "Reinstall changed retained content, left a stale receipt or contacted a missing manager.");
    Uninstall(old); Install(old);
    Require(!File.Exists(receipt) && File.ReadAllText(cache) == "queue", "Repeated reinstall failed.");
    pass("cache, Updates and unrelated files retained / failed reinstall rolls back / retry succeeds twice");
  }
  private static SetupPayload Payload(string directory, string id)
  {
    var source = Path.Combine(directory, "payload-source-" + id); Directory.CreateDirectory(source);
    var self = Path.Combine(source, "setup.bin"); File.WriteAllText(self, "fixture-setup-" + id);
    var data = new Dictionary<string, byte[]> { [InstallFiles.Manager] = Encoding.UTF8.GetBytes("fixture-manager-" + id),
      [InstallFiles.Icon] = Encoding.UTF8.GetBytes("fixture-icon-" + id), [InstallFiles.License] = Encoding.UTF8.GetBytes("MIT fixture license - " + id) };
    string Hash(string name) => Convert.ToHexString(SHA256.HashData(data[name])).ToLowerInvariant();
    return new() { SelfPath = self, Metadata = new("fixture-" + id, Hash(InstallFiles.Manager), Hash(InstallFiles.Icon), Hash(InstallFiles.License), Array.Empty<string>()),
      Open = name => new MemoryStream(data[name], writable: false) };
  }
  private static void CheckHeadless(string root, SetupPayload payload)
  {
    var token = @"Local\CodexDreamSkin.Setup.PrivateFixture." + Guid.NewGuid().ToString("N");
    var fixture = Path.Combine(root, "headless", "App");
    using (var first = SetupOperationLease.TryAcquire(token) ?? throw new InvalidOperationException("Private mutex unavailable."))
      Require(Task.Run(() => { using var second = SetupOperationLease.TryAcquire(token); return second is null; }).GetAwaiter().GetResult(), "A second thread acquired an owned setup mutex.");
    using (var released = SetupOperationLease.TryAcquire(token)) Require(released is not null, "Setup mutex was not released.");
    Require(InstallCommand.Parse(new[] { "--install-to", fixture }) == fixture, "Absolute install target was not preserved.");
    foreach (var arguments in new[] { new[] { "--install-to" }, new[] { "--install-to", "relative" }, new[] { "--install-to", fixture, "--launch" } })
    {
      using var output = new StringWriter(); using var error = new StringWriter();
      var code = InstallCommand.Run(arguments, () => throw new InvalidOperationException("invalid arguments reached payload"),
        () => throw new InvalidOperationException("invalid arguments reached installation"), () => SetupOperationLease.TryAcquire(token), output, error);
      Require(code == 2 && output.ToString() == "" && error.ToString().Contains("\"invalid-arguments\""), "Invalid headless arguments did not fail without UI.");
    }
    using (var output = new StringWriter())
    using (var error = new StringWriter())
    {
      var code = InstallCommand.Run(new[] { "--install-to", fixture }, () => payload,
        () => new InstallEngine(new FakeRegistration(), new FakeExit()), () => null, output, error);
      Require(code == 3 && !Directory.Exists(fixture) && error.ToString().Contains("\"busy\""), "Mutex contention modified an install.");
    }
    using (var output = new StringWriter())
    using (var error = new StringWriter())
    {
      var code = InstallCommand.Run(new[] { "--install-to", fixture }, () => throw new IOException("fixture package rejected"),
        () => new InstallEngine(new FakeRegistration(), new FakeExit()), () => SetupOperationLease.TryAcquire(token), output, error);
      Require(code == 1 && !Directory.Exists(fixture) && error.ToString().Contains("\"install-failed\""), "Headless package failure did not stay noninteractive.");
    }
    using (var output = new StringWriter())
    using (var error = new StringWriter())
    {
      var code = InstallCommand.Run(new[] { "--install-to", fixture }, () => payload,
        () => new InstallEngine(new FakeRegistration(), new FakeExit()), () => SetupOperationLease.TryAcquire(token), output, error);
      using var result = System.Text.Json.JsonDocument.Parse(output.ToString());
      Require(code == 0 && error.ToString() == "" && result.RootElement.GetProperty("ok").GetBoolean() &&
        !result.RootElement.GetProperty("launched").GetBoolean() && result.RootElement.GetProperty("root").GetString() == fixture &&
        InstallFiles.ReadManifest(fixture) is not null, "Headless success did not commit the normal install transaction.");
    }
    Require(System.Windows.Application.Current is null, "Headless tests constructed an Application.");
  }
  private static Dictionary<string, string> Snapshot(string root)
  {
    // Compare complete, stable directory snapshots. A disappearing file between
    // enumeration and hashing invalidates the whole read, not just that file.
    Dictionary<string, string>? previous = null;
    for (var attempt = 0; attempt < 12; attempt++)
    {
      if (attempt > 0) Thread.Sleep(30);
      try
      {
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
          .ToDictionary(path => Path.GetRelativePath(root, path), InstallFiles.Hash, StringComparer.OrdinalIgnoreCase);
        if (previous is not null && Equal(previous, files)) return files;
        previous = files;
      }
      catch (FileNotFoundException) { previous = null; }
      // A temporary sharing/lock violation also invalidates the entire sample.
      // Never skip a locked file, extend the retry budget or accept a partial tree.
      catch (IOException error) when (error.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021))
      { previous = null; }
    }
    throw new IOException("Installation files did not stabilize for snapshot verification.");
  }
  private static bool Equal(Dictionary<string, string> left, Dictionary<string, string> right) => left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out var hash) && hash == pair.Value);
  private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
  private static void Reject(Action action)
  { try { action(); } catch (IOException) { return; } catch (OperationCanceledException) { return; } catch (System.Text.Json.JsonException) { return; } throw new InvalidOperationException("Unsafe operation was not rejected."); }
  private sealed class FakeExit : IManagerExit
  {
    public int Calls; public bool LastProtocol, Fail;
    public Task CloseAsync(string executable, OwnedFile expected, bool supportsExitProtocol, CancellationToken cancellation)
    { Calls++; LastProtocol = supportsExitProtocol; InstallFiles.Verify(executable, expected); if (Fail) throw new IOException("private fixture exit refused"); return Task.CompletedTask; }
  }
  private sealed class FakeRegistration : ISetupRegistration
  {
    public bool Installed, LastLegacy;
    public IRegistrationChange Prepare(string root, InstallManifest manifest, bool legacyMigration) { LastLegacy = legacyMigration; return new Change(this, Installed); }
    private sealed class Change(FakeRegistration owner, bool previous) : IRegistrationChange
    { public void Install() => owner.Installed = true; public void Uninstall() => owner.Installed = false; public void Rollback() => owner.Installed = previous; }
  }
  private static void Render(string directory, SetupPayload payload, bool uninstall, bool compact = false)
  {
    var window = new SetupWindow(payload, InstallFiles.DefaultRoot, uninstall, null);
    if (compact) window.ConstrainToWorkArea(1366d / 1.5, (768d - 48) / 1.5);
    Require(new System.Windows.Interop.WindowInteropHelper(window).Handle == IntPtr.Zero && window.WindowStyle == WindowStyle.None && !window.AllowsTransparency, "Offscreen fixture created HWND or old chrome.");
    var content = (FrameworkElement)window.Content; window.Content = null;
    content.Resources.MergedDictionaries.Add(window.Resources);
    var width = window.Width; var height = window.Height;
    content.Measure(new Size(width, height)); content.Arrange(new Rect(0, 0, width, height)); content.UpdateLayout();
    FrameworkElement? Find(DependencyObject element)
    {
      if (element is FrameworkElement { Name: "SetupAction" } action) return action;
      for (var index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++) { var found = Find(VisualTreeHelper.GetChild(element, index)); if (found is not null) return found; }
      return null;
    }
    var action = Find(content) ?? throw new InvalidOperationException("Installer action button is missing.");
    var bounds = action.TransformToAncestor(content).TransformBounds(new Rect(action.RenderSize));
    Require(bounds.Width >= 100 && bounds.Height >= 40 && bounds.Top >= 0 && bounds.Bottom <= height && bounds.Right <= width, "Installer footer escaped the work area.");
    var dpi = compact ? 144d : 96d; var pixelsWidth = (int)Math.Ceiling(width * dpi / 96); var pixelsHeight = (int)Math.Ceiling(height * dpi / 96);
    var bitmap = new RenderTargetBitmap(pixelsWidth, pixelsHeight, dpi, dpi, PixelFormats.Pbgra32); bitmap.Render(content);
    var bytes = new byte[pixelsWidth * pixelsHeight * 4]; bitmap.CopyPixels(bytes, pixelsWidth * 4, 0);
    var colors = new HashSet<int>(); var visible = 0;
    for (var i = 0; i < bytes.Length; i += 4) if (bytes[i + 3] > 0) { visible++; colors.Add(bytes[i] | bytes[i + 1] << 8 | bytes[i + 2] << 16); }
    Require(visible > 100000 && colors.Count > 200, "Offscreen installer rendering was empty.");
    var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
    using var stream = File.Create(Path.Combine(directory, compact ? "setup-install-150dpi-compact.png" : uninstall ? "setup-uninstall.png" : "setup-install.png")); encoder.Save(stream);
  }
  internal static void CreateJunction(string path, string target)
  {
    Directory.CreateDirectory(path);
    using var handle = CreateFile(path, 0x40000000, 0, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
    if (handle.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    var substitute = Encoding.Unicode.GetBytes(@"\??\" + Path.GetFullPath(target)); var print = Encoding.Unicode.GetBytes(Path.GetFullPath(target));
    var bytes = new byte[16 + substitute.Length + 2 + print.Length + 2];
    using (var writer = new BinaryWriter(new MemoryStream(bytes)))
    { writer.Write(0xA0000003u); writer.Write((ushort)(bytes.Length - 8)); writer.Write((ushort)0); writer.Write((ushort)0); writer.Write((ushort)substitute.Length);
      writer.Write((ushort)(substitute.Length + 2)); writer.Write((ushort)print.Length); writer.Write(substitute); writer.Write((ushort)0); writer.Write(print); writer.Write((ushort)0); }
    if (!DeviceIoControl(handle, 0x000900A4, bytes, bytes.Length, IntPtr.Zero, 0, out _, IntPtr.Zero)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
  }
  [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
  [DllImport("kernel32.dll", SetLastError = true)] private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] input, int length, IntPtr output, int outputLength, out int returned, IntPtr overlapped);
}
