namespace CodexDreamSkin.Manager;

internal sealed class ManagerSelfTestSession : IDisposable
{
  private readonly StreamWriter _journal;
  internal RuntimeProvisioner Runtime { get; }

  internal ManagerSelfTestSession()
  {
    var session = Directory.CreateTempSubdirectory("codex-manager-self-test-");
    SettingsStore.EnsureNoReparsePoints(session.FullName);
    Runtime = new RuntimeProvisioner(Path.Combine(session.FullName, "state"));
    _journal = new StreamWriter(new FileStream(Path.Combine(session.FullName, "steps.log"),
      FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
  }

  internal bool Check(string name, Func<bool> probe)
  {
    Write("START", name);
    try
    {
      var result = probe();
      Write(result ? "PASS" : "FAIL", name);
      return result;
    }
    catch (Exception error)
    {
      Write("FAIL", name + "\t" + error.GetType().Name);
      throw;
    }
  }

  internal void Run(Action test) => Run(test.Method.DeclaringType!.Name, test);
  internal void Run(Action<RuntimeProvisioner> test) =>
    Run(test.Method.DeclaringType!.Name, () => test(Runtime));
  internal void Run(string name, Action test) => Check(name, () => { test(); return true; });

  private void Write(string status, string name) =>
    _journal.WriteLine($"{DateTimeOffset.UtcNow:O}\t{status}\t{name}");

  public void Dispose()
  {
    try
    {
      // This instance owns only its fresh state directory. Keep the journal, including after an interrupted test.
      if (Directory.Exists(Runtime.StateRoot))
      {
        Run("Remove test runtime", () =>
        {
          SettingsStore.EnsureNoReparsePoints(Runtime.StateRoot);
          Directory.Delete(Runtime.StateRoot, recursive: true);
        });
      }
    }
    finally { _journal.Dispose(); }
  }
}
