using System.Text.Json;

namespace CodexDreamSkin.Manager;

// One manager owns the committed snapshot. Library scans may normalize and
// prune their private copies. Never expose a pending edit before Save succeeds.
internal sealed class ManagerSettingsSession(SettingsStore store, Action<bool>? setStartup)
{
  internal AppSettings Current { get; private set; } = store.Load();
  internal string SettingsPath => store.SettingsPath;
  internal void VerifyCacheBaseline() => store.VerifyCacheBaseline();
  internal void Reload() => Current = store.Load();

  internal AppSettings Snapshot() => Copy(Current);
  internal static AppSettings Copy(AppSettings source) =>
    JsonSerializer.Deserialize<AppSettings>(JsonSerializer.SerializeToUtf8Bytes(source))
      ?? throw new InvalidDataException("无法读取壁纸库设置。");

  internal void Save(Action<AppSettings> edit)
  {
    var next = Snapshot();
    edit(next);
    store.Save(next);
    Current = next;
  }

  internal bool RefreshStartup(bool enabled)
  {
    if (enabled == Current.StartWithWindows) return false;
    var next = Snapshot();
    next.StartWithWindows = enabled;
    Current = next;
    return true;
  }

  internal void SetStartup(bool enabled)
  {
    var previous = Current.StartWithWindows;
    if (enabled == previous) return;
    try
    {
      setStartup?.Invoke(enabled);
      Save(settings => settings.StartWithWindows = enabled);
    }
    catch
    {
      try { setStartup?.Invoke(previous); } catch { }
      throw;
    }
  }
}
