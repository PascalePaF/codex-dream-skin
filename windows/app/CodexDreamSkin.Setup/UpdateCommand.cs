using CodexDreamSkin.Manager;
using System.Diagnostics;
using System.Text.Json;

namespace CodexDreamSkin.Setup;

internal interface IUpdateProcesses
{
  void ValidateOrigin(ManagerUpdateTicket ticket, string executable);
  bool OriginExited(ManagerUpdateTicket ticket);
  Task WaitForOriginExitAsync(ManagerUpdateTicket ticket, CancellationToken cancellation);
  void StartManager(string executable, OwnedFile expected, ManagerUpdateTicket ticket);
}

// This is the only updater restart path. It never enumerates, opens, activates
// or terminates official Codex/ChatGPT processes, and never executes a shell.
internal sealed class UpdateProcesses : IUpdateProcesses
{
  public void ValidateOrigin(ManagerUpdateTicket ticket, string executable)
  {
    using var origin = Process.GetProcessById(ticket.ManagerPid);
    using var self = Process.GetCurrentProcess();
    if (origin.HasExited || origin.SessionId != self.SessionId || origin.StartTime.ToUniversalTime().Ticks != ticket.ManagerStartedUtcTicks ||
      !string.Equals(origin.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase) ||
      Path.GetFileName(executable) != "CodexDreamSkinManager.exe")
      throw new IOException("更新发起程序身份不符。");
  }
  public bool OriginExited(ManagerUpdateTicket ticket)
  {
    try
    {
      using var origin = Process.GetProcessById(ticket.ManagerPid);
      return origin.HasExited || origin.StartTime.ToUniversalTime().Ticks != ticket.ManagerStartedUtcTicks;
    }
    catch (ArgumentException) { return true; }
    catch (InvalidOperationException) { return true; }
  }
  public async Task WaitForOriginExitAsync(ManagerUpdateTicket ticket, CancellationToken cancellation)
  {
    for (var attempt = 0; attempt < 120 && !OriginExited(ticket); attempt++) await Task.Delay(500, cancellation).ConfigureAwait(false);
  }
  public void StartManager(string executable, OwnedFile expected, ManagerUpdateTicket ticket)
  {
    InstallFiles.Verify(executable, expected);
    if (Path.GetFileName(executable) != "CodexDreamSkinManager.exe") throw new IOException("拒绝运行非管理器程序。");
    var start = ManagerStartInfo(executable, ticket);
    using var held = new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.Read);
    using var manager = Process.Start(start) ?? throw new IOException("安装已完成，但管理器未能重新打开。");
  }
  internal static ProcessStartInfo ManagerStartInfo(string executable, ManagerUpdateTicket ticket)
  {
    var start = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(executable)! };
    if (ticket.PlaybackSha256 is not null)
    {
      if (!Guid.TryParseExact(ticket.Id, "N", out _) || !ManagerUpdateProtocol.IsHash(ticket.PlaybackSha256))
        throw new InvalidDataException("壁纸交接标识无效。");
      start.ArgumentList.Add("--resume-update=" + ticket.Id + "." + ticket.PlaybackSha256);
    }
    return start;
  }
}

internal static class UpdateCommand
{
  internal static int Run(string[] args, Func<SetupPayload> payloadFactory, Func<InstallEngine> engineFactory,
    Func<SetupOperationLease?> leaseFactory, IUpdateProcesses processes, TextWriter output, TextWriter error)
  {
    ManagerUpdateTicket? ticket = null; InstallManifest? previous = null; var claimed = false; var installed = false; var restarted = false;
    SetupOperationLease? lease = null;
    var category = "invalid-arguments";
    try
    {
      if (args.Length != 2 || args[0] != "--update-from") throw new IOException("用法：--update-from <verified-update-ticket>");
      category = "update-refused";
      using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
      var payload = payloadFactory();
      ticket = ManagerUpdateProtocol.ReadTicket(args[1], payload.SelfPath, timeout.Token);
      if (payload.Metadata.Version != ticket.Version) throw new IOException("安装包产品版本与已验证发布不一致。");
      category = "busy";
      lease = leaseFactory() ?? throw new IOException("另一个安装或卸载操作正在进行。");
      category = "update-refused";
      previous = InstallFiles.ReadManifest(ticket.Root) ?? throw new IOException("安装清单丢失。");
      var executable = InstallFiles.At(ticket.Root, InstallFiles.Manager);
      processes.ValidateOrigin(ticket, executable);
      var marker = ManagerUpdateProtocol.Child(ManagerUpdateProtocol.Child(ticket.Root, "Updates"), "claimed-" + ticket.Id + ".json");
      if (File.Exists(ManagerUpdateProtocol.ReceiptPath(ticket))) throw new IOException("这个更新交接已完成，请重新检查更新。");
      ManagerUpdateProtocol.WriteNew(marker, new { ticket.Id, ticket.Version }); claimed = true;
      category = "install-failed";
      var result = engineFactory().InstallAsync(ticket.Root, payload, cancellation: timeout.Token).GetAwaiter().GetResult();
      if (result.Version != ticket.Version || result.InstallationId != ticket.InstallationId)
        throw new IOException("更新后的安装身份不一致。");
      var verified = ManagerUpdateProtocol.Inspect(executable, ticket.Version);
      if (verified.Manifest.InstallationId != ticket.InstallationId) throw new IOException("更新后的安装标识不一致。");
      installed = true;
      if (!processes.OriginExited(ticket)) throw new IOException("原管理器尚未正常退出，未重复启动。");
      processes.StartManager(executable, result.Files[InstallFiles.Manager], ticket); restarted = true;
      WriteReceipt(ticket, new(1, ticket.Id, true, ticket.Version, "更新已安装，皮肤管理器已重新打开。", true));
      output.WriteLine(JsonSerializer.Serialize(new { ok = true, version = ticket.Version, restarted = true, officialClientTouched = false }));
      return 0;
    }
    catch (Exception exception)
    {
      var message = Brief(exception.Message);
      if (claimed && ticket is not null && previous is not null && !restarted)
      {
        try
        {
          // A graceful IPC exit may finish just after its timeout. Wait only
          // for that verified origin; never kill it and never start duplicates.
          using var recoveryTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(65));
          processes.WaitForOriginExitAsync(ticket, recoveryTimeout.Token).GetAwaiter().GetResult();
          if (processes.OriginExited(ticket))
          {
            var expectedVersion = installed ? ticket.Version : previous.Version;
            var verified = ManagerUpdateProtocol.Inspect(InstallFiles.At(ticket.Root, InstallFiles.Manager), expectedVersion);
            if (verified.Manifest.InstallationId != ticket.InstallationId || (!installed && verified.ManifestSha256 != ticket.ManifestSha256))
              throw new IOException("回退后的程序身份不符，未自动启动。");
            var manifest = InstallFiles.ReadManifest(ticket.Root)!;
            processes.StartManager(verified.Executable, manifest.Files[InstallFiles.Manager], ticket); restarted = true;
          }
        }
        catch (Exception recovery) { message = Brief(message + "；" + recovery.Message); }
      }
      if (ticket is not null && (claimed ||
        !File.Exists(ManagerUpdateProtocol.Child(ManagerUpdateProtocol.Child(ticket.Root, "Updates"), "claimed-" + ticket.Id + ".json"))))
      {
        try { WriteReceipt(ticket, new(1, ticket.Id, installed, ticket.Version, message, restarted)); }
        catch (Exception receiptError) { message = Brief(message + "；无法写入结果：" + receiptError.Message); }
      }
      try { error.WriteLine(JsonSerializer.Serialize(new { ok = false, category, message, installed, restarted, officialClientTouched = false })); error.Flush(); } catch (IOException) { }
      return category == "invalid-arguments" ? 2 : category == "busy" ? 3 : 1;
    }
    finally { lease?.Dispose(); }
  }
  private static string Brief(string message) => message.Length > 600 ? message[..600] : message;
  private static void WriteReceipt(ManagerUpdateTicket ticket, ManagerUpdateReceipt result)
  {
    var target = ManagerUpdateProtocol.ReceiptPath(ticket);
    var temporary = ManagerUpdateProtocol.Child(ManagerUpdateProtocol.Child(ticket.Root, "Updates"), ".result-" + Guid.NewGuid().ToString("N") + ".json");
    ManagerUpdateProtocol.WriteNew(temporary, result);
    try { ManagerUpdateProtocol.Safe(target); File.Move(temporary, target, overwrite: false); }
    finally { if (File.Exists(temporary)) { ManagerUpdateProtocol.Safe(temporary); File.Delete(temporary); } }
  }
}
