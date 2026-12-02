using System.Diagnostics;
using System.Reflection;
using System.Text.Json;

namespace CodexDreamSkin.Setup;

internal static class UninstallRunner
{
  private const string Prefix = ".codex-dream-skin-uninstall-runner-";
  private const string RunnerName = "codex-dream-skin.cleanup.exe";
  private const string TicketName = "uninstall-ticket.json";
  private const string CleanupName = "cleanup-runner.ps1";
  private sealed record Ticket(string Root, string Nonce, string RunnerSha256);

  public static void Launch()
  {
    var self = Environment.ProcessPath ?? throw new IOException("无法识别卸载程序。");
    var root = InstallFiles.Root(Path.GetDirectoryName(self)!);
    if (!string.Equals(self, InstallFiles.At(root, InstallFiles.Setup), StringComparison.OrdinalIgnoreCase))
      throw new IOException("请从 Windows 的已安装应用列表卸载此程序。");
    var manifest = InstallFiles.ReadManifest(root) ?? throw new IOException("找不到有效安装记录。");
    InstallFiles.Verify(self, manifest.Files[InstallFiles.Setup]);
    var nonce = Guid.NewGuid().ToString("N");
    var folder = Path.Combine(Path.GetDirectoryName(root)!, Prefix + nonce);
    InstallFiles.Safe(folder); Directory.CreateDirectory(folder);
    var runner = Path.Combine(folder, RunnerName); var ticket = Path.Combine(folder, TicketName);
    File.Copy(self, runner, overwrite: false);
    InstallFiles.Verify(runner, manifest.Files[InstallFiles.Setup]);
    File.WriteAllText(ticket, JsonSerializer.Serialize(new Ticket(root, nonce, InstallFiles.Hash(runner)), InstallFiles.Json));
    var info = new ProcessStartInfo(runner) { UseShellExecute = false, WorkingDirectory = folder, CreateNoWindow = true };
    info.ArgumentList.Add("--uninstall-worker"); info.ArgumentList.Add(ticket);
    using var child = Process.Start(info) ?? throw new IOException("无法打开卸载窗口。");
  }
  public static string Validate(string ticketPath)
  {
    InstallFiles.Safe(ticketPath);
    if (!Path.IsPathFullyQualified(ticketPath) || Path.GetFileName(ticketPath) != TicketName || new FileInfo(ticketPath).Length is < 1 or > 4096)
      throw new IOException("卸载请求无效。");
    var ticket = JsonSerializer.Deserialize<Ticket>(File.ReadAllText(ticketPath), InstallFiles.Json) ?? throw new IOException("卸载请求无效。");
    var root = InstallFiles.Root(ticket.Root);
    if (!Guid.TryParseExact(ticket.Nonce, "N", out _) || !InstallFiles.IsHash(ticket.RunnerSha256)) throw new IOException("卸载请求标识无效。");
    var expectedFolder = Path.Combine(Path.GetDirectoryName(root)!, Prefix + ticket.Nonce);
    var expectedRunner = Path.Combine(expectedFolder, RunnerName);
    if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(ticketPath)), expectedFolder, StringComparison.OrdinalIgnoreCase) ||
        !string.Equals(Environment.ProcessPath, expectedRunner, StringComparison.OrdinalIgnoreCase) || InstallFiles.Hash(expectedRunner) != ticket.RunnerSha256)
      throw new IOException("卸载请求与当前程序不一致。");
    var manifest = InstallFiles.ReadManifest(root) ?? throw new IOException("原安装记录已变化。");
    InstallFiles.Verify(expectedRunner, manifest.Files[InstallFiles.Setup]);
    return root;
  }
  public static void ScheduleCleanup(string ticketPath)
  {
    // The script can delete exactly these three hashed runner files and then
    // the empty runner directory. It never recursively removes an install root.
    var folder = Path.GetDirectoryName(ticketPath)!; InstallFiles.Safe(folder);
    var runner = Path.Combine(folder, RunnerName); var script = Path.Combine(folder, CleanupName);
    using (var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("Setup.Cleanup") ?? throw new IOException("清理程序缺失。"))
    using (var output = new FileStream(script, FileMode.CreateNew, FileAccess.Write, FileShare.None)) resource.CopyTo(output);
    var executable = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
    var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = folder };
    foreach (var value in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "RemoteSigned", "-File", script,
      "-RunnerDirectory", folder, "-RunnerSha256", InstallFiles.Hash(runner), "-TicketSha256", InstallFiles.Hash(ticketPath),
      "-ScriptSha256", InstallFiles.Hash(script), "-WaitingPid", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
      "-WaitingStartTicks", Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) }) info.ArgumentList.Add(value);
    using var process = Process.Start(info);
  }
}
