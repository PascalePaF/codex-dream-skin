using System.Windows;
using Application = System.Windows.Application;

namespace CodexDreamSkin.Setup;

internal static class Program
{
  [STAThread]
  public static int Main(string[] args)
  {
    if (args.Length > 0 && args[0] == "--update-from")
      return UpdateCommand.Run(args, SetupPayload.Embedded,
        () => new InstallEngine(new WindowsRegistration(), new ManagerExit()),
        () => SetupOperationLease.TryAcquire(), new UpdateProcesses(), Console.Out, Console.Error);
    if (args.Length > 0 && args[0] == "--install-to")
      return InstallCommand.Run(args, SetupPayload.Embedded,
        () => new InstallEngine(new WindowsRegistration(), new ManagerExit()),
        () => SetupOperationLease.TryAcquire(), Console.Out, Console.Error);
    try
    {
      if (args.Length == 2 && args[0] == "--self-test") return SetupSelfTest.Run(args[1]);
      if (args.Length == 1 && args[0] == "--uninstall") { UninstallRunner.Launch(); return 0; }
      string? uninstallRoot = null, ticket = null;
      if (args.Length == 2 && args[0] == "--uninstall-worker") { ticket = args[1]; uninstallRoot = UninstallRunner.Validate(ticket); }
      else if (args.Length != 0) return 2;
      using var lease = SetupOperationLease.TryAcquire();
      try
      {
        var application = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        var payload = SetupPayload.Embedded();
        var root = uninstallRoot ?? WindowsRegistration.ExistingRoot() ?? InstallFiles.DefaultRoot;
        var window = new SetupWindow(payload, root, uninstallRoot is not null,
          new InstallEngine(new WindowsRegistration(), new ManagerExit()));
        if (lease is null) window.SetBlocked("另一个安装或卸载窗口正在运行，请完成后重试。");
        application.Run(window);
        return window.Completed ? 0 : 1;
      }
      finally
      {
        if (ticket is not null) { try { UninstallRunner.ScheduleCleanup(ticket); } catch (Exception) { /* A safe leftover is preferable to unverified cleanup. */ } }
      }
    }
    catch (Exception exception)
    {
      if (args.Length > 0 && args[0] == "--self-test")
      {
        Console.Error.WriteLine(exception);
        return 1;
      }
      // Error framing is also ours; no stock message box or admin prompt.
      var application = Application.Current ?? new Application();
      var window = SetupWindow.Error(exception.Message); application.Run(window); return 1;
    }
  }
}
