namespace CodexDreamSkin.Manager;

internal static partial class WallpaperMigration
{
  // The backup is deliberately local. It can include this PC's paths and
  // extension settings, neither of which ever enters the transfer package.
  internal static string Commit(SettingsStore settings, WallpaperPresentationProfiles profiles, Plan plan, CancellationToken token)
  {
    token.ThrowIfCancellationRequested();
    var root = Path.GetDirectoryName(profiles.FilePath)!;
    var directory = LocalPath(Path.Combine(root, "migration-backups", $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"));
    Directory.CreateDirectory(directory);
    var original = Snapshot(profiles.FilePath, WallpaperPresentationProfiles.MaximumBytes);
    var originalCrops = Snapshot(profiles.CropPath, WallpaperPresentationProfiles.MaximumBytes);
    Backup("wallpaper-presentations.json", original);
    Backup("wallpaper-presentations.crop.json", originalCrops);
    Backup("manager-settings.json", Snapshot(settings.SettingsPath, SettingsStore.MaximumSettingsBytes));
    token.ThrowIfCancellationRequested();

    // Both existing stores check their own baselines and replace files atomically.
    // The settings write is last, so the only possible partial result is a new
    // parameter file. Restore exactly its old bytes if the settings write fails.
    bool staged = false;
    try
    {
      if (plan.Parameters > 0) { profiles.Save(plan.Profiles); staged = true; }
      token.ThrowIfCancellationRequested();
      settings.Save(plan.Settings);
      return directory;
    }
    catch
    {
      if (staged)
      {
        try { RollbackProfiles(original, originalCrops, profiles, plan.Profiles); }
        catch (Exception error)
        {
          throw new MigrationRollbackException(error);
        }
      }
      throw;
    }

    void Backup(string file, byte[]? bytes)
    {
      var target = LocalPath(Path.Combine(directory, bytes is null ? file + ".absent" : file));
      WriteNew(target, bytes ?? Array.Empty<byte>());
    }
  }

  internal sealed class MigrationRollbackException(Exception inner) :
    IOException("参数文件在迁移中发生变化。为避免覆盖，已停止自动恢复，请检查本机 migration-backups 备份。", inner);

  private static byte[]? Snapshot(string path, int limit)
  {
    try
    {
      using var file = new FileStream(LocalPath(path), FileMode.Open, FileAccess.Read, FileShare.Read);
      if (file.Length <= 0 || file.Length > limit) throw Invalid();
      var bytes = new byte[(int)file.Length];
      file.ReadExactly(bytes);
      return bytes;
    }
    catch (FileNotFoundException) { return null; }
    catch (DirectoryNotFoundException) { return null; }
  }

  private static void WriteNew(string target, byte[] bytes)
  {
    using var file = new FileStream(LocalPath(target), FileMode.CreateNew, FileAccess.Write, FileShare.None);
    file.Write(bytes); file.Flush(flushToDisk: true);
  }

  private static void RollbackProfiles(byte[]? original, byte[]? originalCrops, WallpaperPresentationProfiles store,
    Dictionary<string, WallpaperPresentation> staged)
  {
    var path = LocalPath(store.FilePath);
    var current = new WallpaperPresentationProfiles(path).Load();
    if (current.Count != staged.Count || staged.Any(pair => current.GetValueOrDefault(pair.Key) != pair.Value)) throw Invalid();
    // Recheck both written byte hashes under the original writer's mutex.
    store.RestoreMigrationBackup(original, originalCrops);
    _ = store.Load();
  }
}
