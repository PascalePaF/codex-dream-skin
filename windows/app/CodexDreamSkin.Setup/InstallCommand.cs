using System.Text.Json;

namespace CodexDreamSkin.Setup;

// This branch never constructs Application or Window, including every error
// path. Console streams work with redirected handles of the WinExe package.
internal static class InstallCommand
{
  internal static int Run(string[] arguments, Func<SetupPayload> payloadFactory,
    Func<InstallEngine> engineFactory, Func<SetupOperationLease?> leaseFactory,
    TextWriter output, TextWriter error)
  {
    var category = "invalid-arguments";
    try
    {
      var root = Parse(arguments);
      category = "busy";
      using var lease = leaseFactory() ?? throw new IOException("另一个安装或卸载操作正在进行。");
      category = "install-failed";
      var payload = payloadFactory();
      var installed = engineFactory().InstallAsync(root, payload).GetAwaiter().GetResult();
      output.WriteLine(JsonSerializer.Serialize(new { ok = true, product = InstallFiles.ProductId,
        version = installed.Version, root = installed.Root, installationId = installed.InstallationId,
        files = installed.Files.Count, launched = false }));
      output.Flush(); return 0;
    }
    catch (Exception exception)
    {
      var message = exception.Message;
      if (message.Length > 600) message = message[..600];
      try { error.WriteLine(JsonSerializer.Serialize(new { ok = false, category, message })); error.Flush(); } catch (IOException) { }
      return category == "invalid-arguments" ? 2 : category == "busy" ? 3 : 1;
    }
  }
  internal static string Parse(string[] arguments)
  {
    if (arguments.Length != 2 || arguments[0] != "--install-to")
      throw new IOException("用法：--install-to <absolute-root>");
    return InstallFiles.Root(arguments[1]);
  }
}
