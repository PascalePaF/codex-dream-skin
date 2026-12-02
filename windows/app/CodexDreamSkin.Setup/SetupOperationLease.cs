using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace CodexDreamSkin.Setup;

internal sealed class SetupOperationLease : IDisposable
{
  private Mutex? mutex;
  private SetupOperationLease(Mutex mutex) { this.mutex = mutex; }
  internal static SetupOperationLease? TryAcquire(string? privateTestName = null)
  {
    var user = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
    var suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(user)));
    var candidate = new Mutex(false, privateTestName ?? @"Local\PascalePaF.CodexDreamSkin.Setup." + suffix);
    try
    {
      var acquired = false;
      try { acquired = candidate.WaitOne(0); } catch (AbandonedMutexException) { acquired = true; }
      if (acquired) return new(candidate);
      candidate.Dispose(); return null;
    }
    catch { candidate.Dispose(); throw; }
  }
  public void Dispose()
  {
    var current = Interlocked.Exchange(ref mutex, null);
    if (current is null) return;
    try { current.ReleaseMutex(); } finally { current.Dispose(); }
  }
}
