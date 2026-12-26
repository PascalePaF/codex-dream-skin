using CodexDreamSkin.Manager;
using System.Text;

namespace CodexDreamSkin.Setup;

internal static class UpdateCommandSelfTest
{
  internal static void Run(string directory)
  {
    var root = InstallFiles.Root(directory); Directory.CreateDirectory(root);
    var log = Path.Combine(root, "update-command-self-test.log");
    var mutex = @"Local\CodexDreamSkin.Setup.UpdateFixture." + Guid.NewGuid().ToString("N");
    void Pass(string message) => File.AppendAllText(log, "PASS " + message + Environment.NewLine);
    try
    {
      var fixture = Create(Path.Combine(root, "success"), "V1.0.1", "V1.0.1.A1");
      var executable = InstallFiles.At(fixture.Ticket.Root, InstallFiles.Manager);
      var digest = new string('a', 64);
      var resume = UpdateProcesses.ManagerStartInfo(executable, fixture.Ticket with { PlaybackSha256 = digest });
      Require(!resume.UseShellExecute && resume.ArgumentList.Single() == "--resume-update=" + fixture.Ticket.Id + "." + digest &&
        UpdateProcesses.ManagerStartInfo(executable, fixture.Ticket).ArgumentList.Count == 0,
        "Restart argument should contain only the verified update ID and digest, and be absent on legacy updates.");
      try
      {
        UpdateProcesses.ManagerStartInfo(executable, fixture.Ticket with { PlaybackSha256 = "invalid" });
        throw new InvalidOperationException("Invalid playback digest was accepted.");
      }
      catch (InvalidDataException) { }
      Pass("restart carries only the update ID and digest / legacy and invalid handoff arguments");
      var processes = new FakeProcesses(); var exit = new FakeExit(processes);
      var shell = new RegistrationFixture(Path.Combine(root, "upgrade-shell"));
      shell.Seed(fixture.Ticket.Root);
      var code = Run(fixture, () => new InstallEngine(shell.RegistrationForTest, exit), () => SetupOperationLease.TryAcquire(mutex), processes);
      Require(code == 0 && processes.ValidateCalls == 1 && processes.Launches == 1 && exit.Calls == 1 &&
        InstallFiles.ReadManifest(fixture.Ticket.Root)?.Version == "V1.0.1.A1" && File.ReadAllText(fixture.UserFile) == "retain-media-and-settings", "Safe update did not use normal install flow.");
      Require(shell.Version == fixture.Ticket.Version && !File.Exists(shell.OldDesktop) && !File.Exists(shell.OldMenu) &&
        File.Exists(shell.EnglishDesktop) && File.Exists(shell.EnglishMenu) && shell.Read(WindowsRegistration.LegacyPath) is null,
        "Updater left a stale Windows version or legacy launch entries.");
      Pass("automatic update uses the same shell migration and new registered version");
      Require(ManagerUpdateProtocol.Read<ManagerUpdateReceipt>(ManagerUpdateProtocol.ReceiptPath(fixture.Ticket)).Ok, "Success receipt missing.");
      Require(Run(fixture, () => throw new InvalidOperationException("replay reached engine"), () => SetupOperationLease.TryAcquire(mutex), processes) != 0 && processes.Launches == 1, "Completed update replayed.");
      Pass("validated update / existing graceful exit / atomic install / only exact manager restart / immutable success receipt and replay rejection");

      var rollback = Create(Path.Combine(root, "rollback")); var before = Snapshot(rollback.Ticket.Root); var rollbackProcesses = new FakeProcesses();
      var rollbackEngine = new InstallEngine(new FakeRegistration(), new FakeExit(rollbackProcesses))
      { Fault = point => { if (point == "replaced:" + InstallFiles.Icon) throw new IOException("private update replacement failure"); } };
      Require(Run(rollback, () => rollbackEngine, () => SetupOperationLease.TryAcquire(mutex), rollbackProcesses) == 1 &&
        Equal(before, Snapshot(rollback.Ticket.Root)) && rollbackProcesses.Launches == 1 && rollbackProcesses.LaunchedVersion == "V1.0.0.A12" &&
        !ManagerUpdateProtocol.Read<ManagerUpdateReceipt>(ManagerUpdateProtocol.ReceiptPath(rollback.Ticket)).Ok, "Failed update did not preserve and reopen original manager.");
      Pass("replacement failure rolls back all owned files / verified old manager restarts / user media preserved");

      var refusal = Create(Path.Combine(root, "refusal")); var refusedProcesses = new FakeProcesses(); var refusedExit = new FakeExit(refusedProcesses) { Refuse = true };
      var refusalBefore = Snapshot(refusal.Ticket.Root);
      Require(Run(refusal, () => new InstallEngine(new FakeRegistration(), refusedExit), () => SetupOperationLease.TryAcquire(mutex), refusedProcesses) == 1 &&
        refusedProcesses.Launches == 0 && Equal(refusalBefore, Snapshot(refusal.Ticket.Root)), "Refused graceful exit killed or restarted a process.");
      Pass("graceful exit timeout never force-stops or duplicates manager / original bytes remain");

      var busy = Create(Path.Combine(root, "busy")); var busyProcesses = new FakeProcesses();
      Require(Run(busy, () => throw new InvalidOperationException("busy update reached engine"), () => null, busyProcesses) == 3 &&
        busyProcesses.Launches == 0 && !ManagerUpdateProtocol.Read<ManagerUpdateReceipt>(ManagerUpdateProtocol.ReceiptPath(busy.Ticket)).Ok,
        "Busy Setup did not return a noninteractive failure receipt.");
      Pass("shared installer mutex contention returns failure receipt without GUI");

      var wrong = Create(Path.Combine(root, "wrong-origin")); var wrongProcesses = new FakeProcesses { RefuseOrigin = true };
      Require(Run(wrong, () => throw new InvalidOperationException("wrong origin reached engine"), () => SetupOperationLease.TryAcquire(mutex), wrongProcesses) == 1 && wrongProcesses.Launches == 0,
        "Wrong source process was allowed to install.");
      var altered = Create(Path.Combine(root, "altered")); File.AppendAllText(altered.Payload.SelfPath, "changed");
      Require(Run(altered, () => throw new InvalidOperationException("changed setup reached engine"), () => SetupOperationLease.TryAcquire(mutex), new FakeProcesses()) == 1,
        "Changed setup was executed by updater.");
      Pass("unverified source process / changed Setup digest refused before installation");

      using var output = new StringWriter(); using var error = new StringWriter();
      Require(UpdateCommand.Run(new[] { "--update-from" }, () => throw new InvalidOperationException("invalid args loaded payload"),
        () => throw new InvalidOperationException("invalid args installed"), () => null, new FakeProcesses(), output, error) == 2 &&
        System.Windows.Application.Current is null, "Bad update arguments constructed UI.");
      Pass("strict command parsing / no Application, user input, network or real executable launch in fixtures");
    }
    catch (Exception error) { File.AppendAllText(log, "FAIL " + error + Environment.NewLine); throw; }
  }
  private sealed record Fixture(ManagerUpdateTicket Ticket, SetupPayload Payload, string UserFile);
  private static Fixture Create(string root, string previousVersion = "V1.0.0.A12", string nextVersion = "V1.0.0.A13")
  {
    Directory.CreateDirectory(root);
    var original = Payload(root, previousVersion);
    new InstallEngine(new FakeRegistration(), new FakeExit(new FakeProcesses())).InstallAsync(root, original).GetAwaiter().GetResult();
    var installed = ManagerUpdateProtocol.Inspect(InstallFiles.At(root, InstallFiles.Manager));
    var next = Payload(root, nextVersion); var digest = InstallFiles.Hash(next.SelfPath); var size = new FileInfo(next.SelfPath).Length;
    var path = ManagerUpdateProtocol.DownloadPath(installed, nextVersion, digest); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.Copy(next.SelfPath, path);
    next = new SetupPayload { Metadata = next.Metadata, Open = next.Open, SelfPath = path };
    var ticket = new ManagerUpdateTicket(1, Guid.NewGuid().ToString("N"), root, installed.Manifest.InstallationId, previousVersion, installed.ManifestSha256,
      nextVersion, path, size, digest, 123, 456, DateTime.UtcNow.Ticks);
    ManagerUpdateProtocol.WriteNew(ManagerUpdateProtocol.TicketPath(ticket), ticket);
    var user = Path.Combine(root, "payload", "user-wallpaper.png"); File.WriteAllText(user, "retain-media-and-settings");
    return new(ticket, next, user);
  }
  private static SetupPayload Payload(string root, string version)
  {
    // Payload source is a sibling, because unknown files in a fresh install
    // directory are intentionally refused by the production engine.
    var directory = root + "-source-" + version; Directory.CreateDirectory(directory);
    var setup = Path.Combine(directory, "setup.bin"); File.WriteAllText(setup, "fixture-setup-" + version);
    var bytes = new Dictionary<string, byte[]> { [InstallFiles.Manager] = Encoding.UTF8.GetBytes("fixture-manager-" + version),
      [InstallFiles.Icon] = Encoding.UTF8.GetBytes("fixture-icon-" + version), [InstallFiles.License] = Encoding.UTF8.GetBytes("fixture-license-" + version) };
    string Hash(string name) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes[name])).ToLowerInvariant();
    return new() { SelfPath = setup, Metadata = new(version, Hash(InstallFiles.Manager), Hash(InstallFiles.Icon), Hash(InstallFiles.License), Array.Empty<string>()),
      Open = name => new MemoryStream(bytes[name], writable: false) };
  }
  private static int Run(Fixture fixture, Func<InstallEngine> engine, Func<SetupOperationLease?> lease, FakeProcesses processes)
  {
    using var output = new StringWriter(); using var error = new StringWriter();
    return UpdateCommand.Run(new[] { "--update-from", ManagerUpdateProtocol.TicketPath(fixture.Ticket) }, () => fixture.Payload, engine, lease, processes, output, error);
  }
  private sealed class FakeProcesses : IUpdateProcesses
  {
    public int ValidateCalls, Launches; public bool RefuseOrigin, Exited; public string? LaunchedVersion;
    public void ValidateOrigin(ManagerUpdateTicket ticket, string executable)
    { ValidateCalls++; if (RefuseOrigin || executable != InstallFiles.At(ticket.Root, InstallFiles.Manager)) throw new IOException("fixture invalid origin"); }
    public bool OriginExited(ManagerUpdateTicket ticket) => Exited;
    public Task WaitForOriginExitAsync(ManagerUpdateTicket ticket, CancellationToken cancellation) => Task.CompletedTask;
    public void StartManager(string executable, OwnedFile expected, ManagerUpdateTicket ticket)
    {
      InstallFiles.Verify(executable, expected); Launches++;
      LaunchedVersion = ManagerUpdateProtocol.Inspect(executable).Manifest.Version;
    }
  }
  private sealed class FakeExit(FakeProcesses processes) : IManagerExit
  {
    public int Calls; public bool Refuse;
    public Task CloseAsync(string executable, OwnedFile expected, bool supportsExitProtocol, CancellationToken cancellation)
    {
      Calls++; InstallFiles.Verify(executable, expected); Require(supportsExitProtocol, "Updater bypassed verified manager IPC.");
      if (Refuse) throw new IOException("fixture graceful exit timeout"); processes.Exited = true; return Task.CompletedTask;
    }
  }
  private sealed class FakeRegistration : ISetupRegistration
  {
    public IRegistrationChange Prepare(string root, InstallManifest manifest, bool legacyMigration)
    { Require(!legacyMigration, "Updater attempted unverified legacy installation."); return new Change(); }
    private sealed class Change : IRegistrationChange { public void Install() { } public void Uninstall() { } public void Rollback() { } }
  }
  private static Dictionary<string, string> Snapshot(string root) => InstallFiles.Owned.Append(InstallFiles.Manifest)
    .ToDictionary(name => name, name => InstallFiles.Hash(InstallFiles.At(root, name)), StringComparer.Ordinal);
  private static bool Equal(Dictionary<string, string> first, Dictionary<string, string> second) => first.Count == second.Count && first.All(pair => second[pair.Key] == pair.Value);
  private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
