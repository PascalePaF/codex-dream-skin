using System.Diagnostics;

namespace CodexDreamSkin.Setup;

internal sealed class ManagerExit : IManagerExit
{
  public async Task CloseAsync(string executable, OwnedFile expected, bool supportsExitProtocol, CancellationToken cancellation)
  {
    InstallFiles.Verify(executable, expected);
    if (!string.Equals(Path.GetFileName(executable), "CodexDreamSkinManager.exe", StringComparison.OrdinalIgnoreCase))
      throw new IOException("程序身份不符合预期。");
    var matches = Find(executable);
    try
    {
      if (matches.Count == 0) return;
      if (supportsExitProtocol)
      {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
          WorkingDirectory = Path.GetDirectoryName(executable)! };
        info.ArgumentList.Add("--request-exit"); info.ArgumentList.Add(executable);
        using var helper = Process.Start(info) ?? throw new IOException("无法请求管理器保存并退出。");
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellation); wait.CancelAfter(TimeSpan.FromSeconds(15));
        try { await helper.WaitForExitAsync(wait.Token); }
        catch (OperationCanceledException) { throw new IOException("管理器仍在运行，请先从托盘退出后重试。原程序已保留。"); }
        if (helper.ExitCode != 0) throw new IOException("管理器没有确认正常退出，请先从托盘退出后重试。");
      }
      else
      {
        // A7 predates the scoped exit protocol. A normal close is the only
        // supported fallback; close-to-tray or a busy manager fails safely.
        foreach (var (process, started) in matches)
        {
          if (process.HasExited) continue;
          if (process.StartTime.ToUniversalTime().Ticks != started || !SamePath(process, executable)) throw new IOException("运行中的管理器身份已变化。");
          process.CloseMainWindow();
        }
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellation); wait.CancelAfter(TimeSpan.FromSeconds(12));
        try { await Task.WhenAll(matches.Select(pair => pair.Process.WaitForExitAsync(wait.Token))); }
        catch (OperationCanceledException) { throw new IOException("旧管理器仍在托盘中，请先退出它再重试。原程序和壁纸数据已保留。"); }
      }
      var remaining = Find(executable);
      try { if (remaining.Count != 0) throw new IOException("管理器仍在运行，已停止更新。"); }
      finally { foreach (var pair in remaining) pair.Process.Dispose(); }
    }
    finally { foreach (var pair in matches) pair.Process.Dispose(); }
  }
  private static List<(Process Process, long Started)> Find(string path)
  {
    var found = new List<(Process, long)>();
    foreach (var process in Process.GetProcessesByName("CodexDreamSkinManager"))
    {
      var retain = false;
      try
      {
        if (!process.HasExited && process.SessionId == Process.GetCurrentProcess().SessionId && SamePath(process, path))
        { found.Add((process, process.StartTime.ToUniversalTime().Ticks)); retain = true; }
      }
      catch (InvalidOperationException) { }
      catch (System.ComponentModel.Win32Exception) { }
      finally { if (!retain) process.Dispose(); }
    }
    return found;
  }
  private static bool SamePath(Process process, string expected) =>
    string.Equals(process.MainModule?.FileName, expected, StringComparison.OrdinalIgnoreCase);
}
