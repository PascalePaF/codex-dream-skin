namespace CodexDreamSkin.Setup;

internal interface IRegistrationChange
{
  void Install();
  void Uninstall();
  void Rollback();
}
internal interface ISetupRegistration
{
  IRegistrationChange Prepare(string root, InstallManifest manifest, bool legacyMigration);
}
internal interface IManagerExit
{
  Task CloseAsync(string executable, OwnedFile expected, bool supportsExitProtocol, CancellationToken cancellation);
}

internal sealed class InstallEngine(ISetupRegistration registration, IManagerExit managerExit)
{
  internal Action<string>? Fault { get; set; }

  public async Task<InstallManifest> InstallAsync(string requestedRoot, SetupPayload payload,
    IProgress<SetupProgress>? progress = null, CancellationToken cancellation = default)
  {
    var root = InstallFiles.Root(requestedRoot);
    var previous = Inspect(root, payload.Metadata.LegacyManagerSha256);
    var parent = Path.GetDirectoryName(root)!;
    InstallFiles.Safe(parent); Directory.CreateDirectory(parent);
    var stage = NewWorkspace(parent, "stage"); var backup = NewWorkspace(parent, "backup");
    var staged = new Dictionary<string, OwnedFile>(StringComparer.Ordinal);
    var replaced = new List<string>();
    var receiptMoved = false;
    IRegistrationChange? change = null;
    var committed = false;
    try
    {
      progress?.Report(new(5, "正在校验安装包…"));
      for (var index = 0; index < InstallFiles.Owned.Length; index++)
      {
        cancellation.ThrowIfCancellationRequested();
        var name = InstallFiles.Owned[index]; var path = InstallFiles.At(stage, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!); InstallFiles.Safe(path);
        await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
        await using (var source = name == InstallFiles.Setup
          ? new FileStream(payload.SelfPath, FileMode.Open, FileAccess.Read, FileShare.Read)
          : payload.Open(name))
        { await source.CopyToAsync(output, cancellation); await output.FlushAsync(cancellation); output.Flush(flushToDisk: true); }
        var entry = InstallFiles.Describe(path);
        staged.Add(name, entry);
        var expected = name switch { InstallFiles.Manager => payload.Metadata.ManagerSha256, InstallFiles.Icon => payload.Metadata.IconSha256,
          InstallFiles.License => payload.Metadata.LicenseSha256, _ => InstallFiles.Hash(payload.SelfPath) };
        if (entry.Length == 0 || entry.Sha256 != expected) throw new IOException("安装包内容校验失败。");
        progress?.Report(new(10 + index * 10, "正在准备程序文件…"));
      }
      var manifest = new InstallManifest(1, InstallFiles.ProductId, previous.Manifest?.InstallationId ?? Guid.NewGuid().ToString("N"),
        root, payload.Metadata.Version, new(staged, StringComparer.Ordinal));
      var manifestStage = InstallFiles.At(stage, InstallFiles.Manifest);
      File.WriteAllText(manifestStage, System.Text.Json.JsonSerializer.Serialize(manifest, InstallFiles.Json));
      staged.Add(InstallFiles.Manifest, InstallFiles.Describe(manifestStage));
      change = registration.Prepare(root, manifest, previous.Legacy);
      progress?.Report(new(55, "正在准备更新管理器…"));
      if (previous.Files.TryGetValue(InstallFiles.Manager, out var oldManager))
        await managerExit.CloseAsync(InstallFiles.At(root, InstallFiles.Manager), oldManager, previous.Manifest is not null, cancellation);
      cancellation.ThrowIfCancellationRequested();
      // Recheck after package extraction and the potentially long normal-exit wait.
      VerifyPrevious(root, previous);
      InstallFiles.Safe(root); Directory.CreateDirectory(root);
      foreach (var name in staged.Keys)
      {
        cancellation.ThrowIfCancellationRequested();
        var destination = InstallFiles.At(root, name); var source = InstallFiles.At(stage, name);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!); InstallFiles.Safe(destination);
        InstallFiles.Verify(source, staged[name]);
        if (previous.Files.TryGetValue(name, out var old))
        {
          InstallFiles.Verify(destination, old);
          var saved = InstallFiles.At(backup, name); Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
          File.Replace(source, destination, saved, ignoreMetadataErrors: true);
        }
        else
        {
          if (File.Exists(destination) || Directory.Exists(destination)) throw new IOException("目标文件已出现，安装已停止。");
          File.Move(source, destination);
        }
        replaced.Add(name); Fault?.Invoke("replaced:" + name);
      }
      progress?.Report(new(85, "正在创建开始菜单和卸载入口…"));
      change.Install();
      if (previous.Files.TryGetValue(InstallFiles.ReinstallReceipt, out var receipt))
      {
        var path = InstallFiles.At(root, InstallFiles.ReinstallReceipt);
        InstallFiles.Verify(path, receipt);
        File.Move(path, InstallFiles.At(backup, InstallFiles.ReinstallReceipt));
        receiptMoved = true;
      }
      Fault?.Invoke("registered");
      progress?.Report(new(100, "安装完成"));
      committed = true;
      return manifest;
    }
    catch (Exception error)
    {
      var failures = new List<Exception>();
      try { change?.Rollback(); } catch (Exception rollback) { failures.Add(rollback); }
      if (receiptMoved)
      {
        try
        {
          var saved = InstallFiles.At(backup, InstallFiles.ReinstallReceipt);
          InstallFiles.Verify(saved, previous.Files[InstallFiles.ReinstallReceipt]);
          File.Move(saved, InstallFiles.At(root, InstallFiles.ReinstallReceipt));
        }
        catch (Exception rollback) { failures.Add(rollback); }
      }
      foreach (var name in replaced.AsEnumerable().Reverse())
      {
        try
        {
          var destination = InstallFiles.At(root, name);
          InstallFiles.DeleteVerified(destination, staged[name]);
          if (previous.Files.ContainsKey(name))
          {
            var saved = InstallFiles.At(backup, name); InstallFiles.Verify(saved, previous.Files[name]);
            File.Move(saved, destination);
          }
        }
        catch (Exception rollback) { failures.Add(rollback); }
      }
      if (failures.Count != 0) throw new IOException("安装未完成；原程序备份已保留在：" + backup,
        new AggregateException(new[] { error }.Concat(failures)));
      throw;
    }
    finally
    {
      CleanupWorkspace(stage, staged);
      if (committed) CleanupWorkspace(backup, previous.Files);
      else CleanupEmptyWorkspace(backup);
    }
  }

  public async Task UninstallAsync(string requestedRoot, IProgress<SetupProgress>? progress = null,
    CancellationToken cancellation = default)
  {
    var root = InstallFiles.Root(requestedRoot);
    var manifest = InstallFiles.ReadManifest(root) ?? throw new IOException("此目录没有可验证的安装记录。");
    var previous = Inspect(root, Array.Empty<string>());
    var receiptPath = InstallFiles.At(root, InstallFiles.ReinstallReceipt);
    if (File.Exists(receiptPath) || Directory.Exists(receiptPath))
      throw new IOException($"重装凭据名称 {InstallFiles.ReinstallReceipt} 已被占用，请保留并移走同名文件或文件夹后重试。");
    OwnedFile? receipt = null;
    var backup = NewWorkspace(Path.GetDirectoryName(root)!, "uninstall-backup");
    var moved = new List<string>(); var change = registration.Prepare(root, manifest, legacyMigration: false);
    var committed = false;
    try
    {
      progress?.Report(new(10, "正在确认程序文件…"));
      await managerExit.CloseAsync(InstallFiles.At(root, InstallFiles.Manager), manifest.Files[InstallFiles.Manager], true, cancellation);
      cancellation.ThrowIfCancellationRequested(); VerifyPrevious(root, previous);
      foreach (var (name, entry) in previous.Files)
      {
        var path = InstallFiles.At(root, name); var saved = InstallFiles.At(backup, name);
        Directory.CreateDirectory(Path.GetDirectoryName(saved)!); InstallFiles.Verify(path, entry);
        File.Move(path, saved); moved.Add(name); Fault?.Invoke("removed:" + name);
      }
      progress?.Report(new(75, "正在移除程序入口…"));
      if (await HasRetainedFilesAsync(root, cancellation))
        receipt = InstallFiles.WriteReinstallReceipt(root, backup);
      change.Uninstall(); Fault?.Invoke("unregistered");
      progress?.Report(new(100, "卸载完成，壁纸和已有设置已保留"));
      committed = true;
    }
    catch (Exception error)
    {
      var failures = new List<Exception>();
      try { change.Rollback(); } catch (Exception rollback) { failures.Add(rollback); }
      if (receipt is not null)
      {
        try { InstallFiles.DeleteVerified(receiptPath, receipt); }
        catch (Exception rollback) { failures.Add(rollback); }
      }
      foreach (var name in moved.AsEnumerable().Reverse())
      {
        try
        {
          var saved = InstallFiles.At(backup, name); var destination = InstallFiles.At(root, name);
          InstallFiles.Verify(saved, previous.Files[name]);
          if (File.Exists(destination) || Directory.Exists(destination)) throw new IOException("卸载回滚目标已变化。");
          File.Move(saved, destination);
        }
        catch (Exception rollback) { failures.Add(rollback); }
      }
      if (failures.Count > 0) throw new IOException("卸载未完成，程序备份已保留在：" + backup,
        new AggregateException(new[] { error }.Concat(failures)));
      throw;
    }
    finally
    {
      if (committed)
      {
        CleanupWorkspace(backup, previous.Files);
        if (receipt is null) InstallFiles.TryDeleteEmpty(Path.Combine(root, "payload"));
      }
      else CleanupEmptyWorkspace(backup);
    }
  }

  // A file system filter can briefly create a sibling while a file is moved.
  // Re-enumerate after a short delay before leaving a permanent receipt. Never
  // discard an entry based on its extension, even when it looks temporary.
  private async Task<bool> HasRetainedFilesAsync(string root, CancellationToken cancellation)
  {
    for (int delay = 20; delay <= 160; delay *= 2)
    {
      cancellation.ThrowIfCancellationRequested();
      if (IsEmptyTarget(root)) return false;
      Fault?.Invoke("checking-retained");
      await Task.Delay(delay, cancellation);
    }
    return !IsEmptyTarget(root);
  }

  // A2 removed its owned files but left the single empty payload directory.
  // A same-named file, link, sibling or nested entry is not an empty target.
  private static bool IsEmptyTarget(string root)
  {
    InstallFiles.Safe(root);
    if (!Directory.Exists(root)) return true;
    var entries = Directory.EnumerateFileSystemEntries(root).Take(2).ToArray();
    if (entries.Length == 0) return true;
    if (entries.Length != 1 || Path.GetFileName(entries[0]) != "payload") return false;
    InstallFiles.Safe(entries[0]);
    return Directory.Exists(entries[0]) && !Directory.EnumerateFileSystemEntries(entries[0]).Any();
  }
  private sealed record Existing(InstallManifest? Manifest, Dictionary<string, OwnedFile> Files, bool Legacy);
  private static Existing Inspect(string root, IReadOnlyCollection<string> legacyHashes)
  {
    InstallFiles.Safe(root);
    var manifest = InstallFiles.ReadManifest(root);
    var files = new Dictionary<string, OwnedFile>(StringComparer.Ordinal);
    if (manifest is not null)
    {
      foreach (var (name, file) in manifest.Files) { InstallFiles.Verify(InstallFiles.At(root, name), file); files.Add(name, file); }
      files.Add(InstallFiles.Manifest, InstallFiles.Describe(InstallFiles.At(root, InstallFiles.Manifest)));
      return new(manifest, files, false);
    }
    if (IsEmptyTarget(root)) return new(null, files, false);
    if (InstallFiles.ReadReinstallReceipt(root) is { } receipt)
    {
      files.Add(InstallFiles.ReinstallReceipt, receipt);
      var retained = new Existing(null, files, false);
      VerifyPrevious(root, retained);
      return retained;
    }
    var manager = InstallFiles.At(root, InstallFiles.Manager);
    if (!File.Exists(manager) || !legacyHashes.Contains(InstallFiles.Hash(manager), StringComparer.OrdinalIgnoreCase))
      throw new IOException("该目录已有文件，无法核验原安装记录。请保留原文件，选择其他空文件夹安装。");
    foreach (var name in InstallFiles.Owned.Where(name => name != InstallFiles.Manager))
      if (File.Exists(InstallFiles.At(root, name)) || Directory.Exists(InstallFiles.At(root, name)))
        throw new IOException("旧安装目录中的新程序文件名已被占用。");
    files.Add(InstallFiles.Manager, InstallFiles.Describe(manager)); return new(null, files, true);
  }
  private static void VerifyPrevious(string root, Existing previous)
  {
    if (previous.Files.Count == 0 && !IsEmptyTarget(root))
      throw new IOException("空安装目录在操作期间发生变化，已停止。");
    if (previous.Files.ContainsKey(InstallFiles.ReinstallReceipt))
    {
      InstallFiles.Safe(Path.Combine(root, "Updates"));
      InstallFiles.Safe(Path.Combine(root, "payload", "native-wallpaper-cache"));
      InstallFiles.Safe(Path.Combine(root, "payload", "preview-media-cache"));
    }
    foreach (var (name, entry) in previous.Files) InstallFiles.Verify(InstallFiles.At(root, name), entry);
    foreach (var name in InstallFiles.Owned.Append(InstallFiles.Manifest).Where(name => !previous.Files.ContainsKey(name)))
      if (File.Exists(InstallFiles.At(root, name)) || Directory.Exists(InstallFiles.At(root, name)))
        throw new IOException("安装目录在操作期间发生变化，已停止。");
  }
  private static string NewWorkspace(string parent, string kind)
  {
    var path = Path.Combine(parent, ".codex-dream-skin-" + kind + "-" + Guid.NewGuid().ToString("N"));
    InstallFiles.Safe(path); Directory.CreateDirectory(path); return path;
  }
  private static void CleanupWorkspace(string root, IReadOnlyDictionary<string, OwnedFile> known)
  {
    // Only known files, never a recursive directory deletion. Unexpected or
    // changed files keep the workspace intact for review instead of being erased.
    foreach (var (name, entry) in known)
    {
      try { var path = InstallFiles.At(root, name); if (File.Exists(path)) InstallFiles.DeleteVerified(path, entry); }
      catch (IOException) { }
      catch (UnauthorizedAccessException) { }
    }
    CleanupEmptyWorkspace(root);
  }
  private static void CleanupEmptyWorkspace(string root)
  {
    InstallFiles.TryDeleteEmpty(Path.Combine(root, "payload"));
    InstallFiles.TryDeleteEmpty(root);
  }
}
