using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using IShellItem = CodexDreamSkin.Manager.IWallpaperRecycleShellItem;
using IFileOperationProgressSink = CodexDreamSkin.Manager.IWallpaperRecycleProgressSink;

namespace CodexDreamSkin.Manager;

// A plan captures the exact, confirmed source and its directory contents. It
// is never reconstructed from the current UI selection after confirmation.
internal sealed record WallpaperDeletionPlan(
  string ProjectDirectory, string Title, string WorkshopRoot, string WorkshopId,
  string MediaPath, string RelativePath, string ReferenceName, string TreeFingerprint);

internal sealed record WallpaperRecycleReceipt(
  string OperationId, WallpaperDeletionPlan Plan, string RecycleLocation, string? JournalWarning = null);

internal sealed class WallpaperFileRemoval
{
  internal const int MaximumTreeEntries = 50000;
  private const int MaximumTreeDepth = 64;
  private const int MaximumJournalBytes = 65536;
  private const int MaximumPendingOperations = 128;
  private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;
  private static readonly JsonSerializerOptions JournalOptions = new()
  {
    MaxDepth = 8,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
  };
  private readonly string _journalDirectory;
  private readonly Func<WallpaperDeletionPlan, CancellationToken, string>? _recycleProject;
  private readonly SemaphoreSlim _gate = new(1, 1);

  public WallpaperFileRemoval(string journalDirectory,
    Func<WallpaperDeletionPlan, CancellationToken, string>? recycleProject = null)
  {
    _journalDirectory = CanonicalLocalPath(journalDirectory);
    _recycleProject = recycleProject;
  }

  public static WallpaperDeletionPlan GetDeletionInfo(
    AppSettings settings, WallpaperItem item, CancellationToken token = default)
  {
    ArgumentNullException.ThrowIfNull(settings);
    ArgumentNullException.ThrowIfNull(item);
    if (item.Source != WallpaperSource.WallpaperEngine || item.WallpaperEngineReference is null)
      throw new ArgumentException("只有已导入的 Wallpaper Engine 源项目支持同步删除。");
    var reference = item.WallpaperEngineReference;
    var paths = ReferencePaths(reference);
    if (!PathComparer.Equals(CanonicalLocalPath(item.Path), paths.Media))
      throw new ArgumentException("壁纸文件与 Wallpaper Engine 导入引用不匹配。");
    var title = string.IsNullOrWhiteSpace(item.Name) ? reference.Name : item.Name;
    if (string.IsNullOrWhiteSpace(title) || title.Length > 4096 || title.Any(char.IsControl))
      throw new ArgumentException("壁纸项目名称格式无效。");
    var candidate = new WallpaperDeletionPlan(paths.Project, title, paths.Root,
      reference.WorkshopId, paths.Media, paths.Relative, reference.Name, string.Empty);
    RequireStoredReference(settings, candidate);
    RequireRegularFile(paths.Media);
    return candidate with { TreeFingerprint = InspectProject(paths.Project, token) };
  }

  public async Task<WallpaperRecycleReceipt> RecycleAsync(
    WallpaperDeletionPlan plan, AppSettings currentSettings, CancellationToken token = default)
  {
    ArgumentNullException.ThrowIfNull(plan);
    ArgumentNullException.ThrowIfNull(currentSettings);
    // The caller may continue editing metadata while the worker runs. Use an
    // independent snapshot for source verification; commit cleanup against the
    // caller's latest settings only after this operation has returned a receipt.
    var snapshot = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(currentSettings))
      ?? throw new InvalidDataException("壁纸库设置无效。");
    await _gate.WaitAsync(token).ConfigureAwait(false);
    try
    {
      return await Task.Run(() => RecycleCore(plan, snapshot, token), token).ConfigureAwait(false);
    }
    finally { _gate.Release(); }
  }

  // This method edits metadata only. It can run on a clone before recycling to
  // validate limits, then on the latest clone after recycling or during recovery.
  public static bool RemoveReferences(AppSettings settings, WallpaperDeletionPlan plan)
  {
    ValidatePlanShape(plan);
    WallpaperLibraryState.Normalize(settings);
    var keys = settings.LibraryGroups.SelectMany(group => group.WallpaperKeys)
      .Concat(settings.LocalWallpaperPaths)
      .Concat(settings.WallpaperEngineImports.Select(TryReferenceMedia).OfType<string>())
      .Append(plan.MediaPath)
      .Where(path => IsInside(plan.ProjectDirectory, path))
      .Distinct(PathComparer).ToArray();
    return WallpaperLibraryState.RemoveFromLibrary(settings, keys.Select(path =>
      new WallpaperItem(path, Path.GetFileNameWithoutExtension(path), Path.GetExtension(path),
        WallpaperKind.Image, 0, DateTime.MinValue)));
  }

  // Only positively confirmed receipts are eligible for automatic metadata
  // cleanup. A prepared-only journal NEVER authorizes another filesystem action.
  public IReadOnlyList<WallpaperRecycleReceipt> ReadPendingCompletions()
  {
    SettingsStore.EnsureNoReparsePoints(_journalDirectory);
    if (!Directory.Exists(_journalDirectory)) return Array.Empty<WallpaperRecycleReceipt>();
    var result = new List<WallpaperRecycleReceipt>();
    foreach (var file in JournalFiles())
    {
      var journal = ReadJournal(file);
      if (journal.Receipt is null) continue;
      ValidatePlanShape(journal.Receipt.Plan);
      SettingsStore.EnsureNoReparsePoints(journal.Receipt.Plan.ProjectDirectory);
      // Steam or the user may have restored/downloaded this project since the
      // operation. Never hide that new copy based on an older completion.
      if (EntryExists(journal.Receipt.Plan.ProjectDirectory)) continue;
      result.Add(journal.Receipt);
    }
    return result;
  }

  // The caller invokes this only AFTER SettingsStore.Save succeeded. If this
  // cleanup fails, replaying the receipt next launch is harmless and idempotent.
  public void Complete(WallpaperRecycleReceipt receipt)
  {
    ArgumentNullException.ThrowIfNull(receipt);
    var path = JournalPath(receipt.OperationId);
    SettingsStore.EnsureNoReparsePoints(path);
    if (!File.Exists(path)) return;
    var saved = ReadJournal(path);
    if (saved.Prepared.OperationId != receipt.OperationId || saved.Prepared.Plan != receipt.Plan)
      throw new InvalidDataException("回收记录与本次操作不匹配，已保留记录。");
    File.Delete(path); // Only this module's validated GUID journal, never media.
  }

  private WallpaperRecycleReceipt RecycleCore(
    WallpaperDeletionPlan plan, AppSettings settings, CancellationToken token)
  {
    Revalidate(plan, settings, token);
    if (PathComparer.Equals(_journalDirectory, plan.ProjectDirectory) || IsInside(plan.ProjectDirectory, _journalDirectory))
      throw new InvalidDataException("回收恢复记录必须放在壁纸源项目目录之外。");
    // Discover metadata limit/validation failures before touching source files.
    var dryRun = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!;
    RemoveReferences(dryRun, plan);
    SettingsStore.EnsureNoReparsePoints(_journalDirectory);
    Directory.CreateDirectory(_journalDirectory);
    SettingsStore.EnsureNoReparsePoints(_journalDirectory);
    if (JournalFiles().Length >= MaximumPendingOperations)
      throw new IOException("待完成的回收记录过多，请先完成库记录恢复。");
    var operationId = Guid.NewGuid().ToString("N");
    var journalPath = JournalPath(operationId);
    var prepared = new PreparedJournal(1, operationId, plan);
    var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(prepared, JournalOptions) + "\n");
    if (bytes.Length > MaximumJournalBytes / 2) throw new InvalidDataException("回收记录过大。");
    var recycled = false;
    try
    {
      using var journal = new FileStream(journalPath, FileMode.CreateNew, FileAccess.ReadWrite,
        FileShare.Read, 4096, FileOptions.WriteThrough);
      journal.Write(bytes);
      journal.Flush(flushToDisk: true);
      token.ThrowIfCancellationRequested();
      // Pin ancestor names against rename/reparse replacement until Shell has
      // completed. The project itself must remain movable to the Recycle Bin.
      using var ancestors = AncestorLocks.Acquire(plan.WorkshopRoot);
      Revalidate(plan, settings, token);
      var location = _recycleProject is null
        ? ShellRecycle(plan, () => Revalidate(plan, settings, token), token)
        : _recycleProject(plan, token);
      if (string.IsNullOrWhiteSpace(location) || location.Length > 8192 || location.Any(char.IsControl) ||
          EntryExists(plan.ProjectDirectory))
        throw new IOException("未能确认项目已完整进入回收站；壁纸库记录未修改。");
      recycled = true;
      var receipt = new WallpaperRecycleReceipt(operationId, plan, location);
      // Do not honor cancellation after the operation succeeded: its receipt
      // must reach disk and the caller even if the UI closes at this point.
      try
      {
        var completion = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(receipt, JournalOptions) + "\n");
        if (bytes.Length + completion.Length > MaximumJournalBytes)
          throw new InvalidDataException("回收完成记录过大。");
        journal.Write(completion);
        journal.Flush(flushToDisk: true);
      }
      catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
      {
        // Keep the durable prepared record parseable if a completion write
        // failed halfway through. It still must not be replayed as a deletion.
        try { journal.SetLength(bytes.Length); journal.Flush(flushToDisk: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        receipt = receipt with { JournalWarning = "文件已进入回收站，但恢复记录写入失败，请完成壁纸库保存。" };
      }
      return receipt;
    }
    finally
    {
      if (!recycled && EntryExists(plan.ProjectDirectory))
      {
        try
        {
          SettingsStore.EnsureNoReparsePoints(journalPath);
          if (File.Exists(journalPath)) File.Delete(journalPath);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
      }
    }
  }

  private static void Revalidate(WallpaperDeletionPlan plan, AppSettings settings, CancellationToken token)
  {
    ValidatePlanShape(plan);
    RequireStoredReference(settings, plan);
    RequireRegularFile(plan.MediaPath);
    if (!string.Equals(InspectProject(plan.ProjectDirectory, token), plan.TreeFingerprint, StringComparison.Ordinal))
      throw new IOException("确认后 Wallpaper Engine 项目内容发生变化，请重新选择并确认。");
  }

  private static void ValidatePlanShape(WallpaperDeletionPlan plan)
  {
    ArgumentNullException.ThrowIfNull(plan);
    var paths = ReferencePaths(new WallpaperEngineReference
    {
      WorkshopId = plan.WorkshopId, WorkshopRoot = plan.WorkshopRoot,
      RelativePath = plan.RelativePath, Name = plan.ReferenceName,
    });
    if (!PathComparer.Equals(paths.Root, plan.WorkshopRoot) || !PathComparer.Equals(paths.Project, plan.ProjectDirectory) ||
        !PathComparer.Equals(paths.Media, plan.MediaPath) || string.IsNullOrWhiteSpace(plan.Title) ||
        plan.Title.Length > 4096 || plan.Title.Any(char.IsControl) ||
        plan.TreeFingerprint is null || plan.TreeFingerprint.Length != 64 ||
        !plan.TreeFingerprint.All(char.IsAsciiHexDigit))
      throw new InvalidDataException("Wallpaper Engine 删除计划格式无效。");
  }

  private static void RequireStoredReference(AppSettings settings, WallpaperDeletionPlan plan)
  {
    if (settings.WallpaperEngineImports is null || settings.WallpaperEngineImports.Count > WallpaperLibraryState.MaximumItems ||
        !settings.WallpaperEngineImports.Any(reference =>
        {
          try
          {
            var paths = ReferencePaths(reference);
            return reference.WorkshopId == plan.WorkshopId && reference.Name == plan.ReferenceName &&
              PathComparer.Equals(paths.Root, plan.WorkshopRoot) &&
              PathComparer.Equals(paths.Relative, plan.RelativePath) && PathComparer.Equals(paths.Media, plan.MediaPath);
          }
          catch (ArgumentException) { return false; }
          catch (InvalidDataException) { return false; }
        }))
      throw new InvalidDataException("所选项目与已保存的 Wallpaper Engine 导入记录不完全匹配。");
  }

  private static (string Root, string Project, string Media, string Relative) ReferencePaths(WallpaperEngineReference reference)
  {
    if (reference is null || string.IsNullOrEmpty(reference.WorkshopId) || reference.WorkshopId.Length > 20 ||
        !reference.WorkshopId.All(char.IsAsciiDigit) || reference.Name is null || reference.Name.Length > 4096 ||
        reference.Name.Any(char.IsControl)) throw new ArgumentException("Wallpaper Engine 引用格式无效。");
    var root = CanonicalLocalPath(reference.WorkshopRoot);
    if (new DriveInfo(Path.GetPathRoot(root)!).DriveType != DriveType.Fixed)
      throw new ArgumentException("仅支持本地固定磁盘上的 Wallpaper Engine 项目回收。");
    var suffix = Path.DirectorySeparatorChar + Path.Combine("steamapps", "workshop", "content", "431960");
    if (!root.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
      throw new ArgumentException("仅允许回收 Steam 的 Wallpaper Engine 创意工坊项目目录。");
    if (string.IsNullOrWhiteSpace(reference.RelativePath) || reference.RelativePath.Length > 4096 ||
        Path.IsPathRooted(reference.RelativePath) || reference.RelativePath.Contains(':'))
      throw new ArgumentException("Wallpaper Engine 媒体相对路径格式无效。");
    var relative = reference.RelativePath.Replace('/', '\\');
    ValidateSegments(relative.Split('\\'));
    var project = CanonicalLocalPath(Path.Combine(root, reference.WorkshopId));
    var media = CanonicalLocalPath(Path.Combine(project, relative));
    if (!IsInside(project, media)) throw new ArgumentException("Wallpaper Engine 文件越出项目目录。");
    return (root, project, media, Path.GetRelativePath(project, media));
  }

  private static string? TryReferenceMedia(WallpaperEngineReference reference)
  {
    try { return ReferencePaths(reference).Media; }
    catch (ArgumentException) { return null; }
    catch (InvalidDataException) { return null; }
  }

  private static string CanonicalLocalPath(string? value)
  {
    if (string.IsNullOrWhiteSpace(value) || value.Length > 4096 || value.Any(char.IsControl))
      throw new ArgumentException("文件路径格式无效。");
    var path = value.Replace('/', '\\').TrimEnd('\\');
    if (path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' || path[3..].Contains(':'))
      throw new ArgumentException("仅支持本地磁盘的完整文件路径。");
    ValidateSegments(path[3..].Split('\\'));
    var full = Path.GetFullPath(path);
    if (!PathComparer.Equals(full, path)) throw new ArgumentException("路径不能含有跳转或别名片段。");
    return full;
  }

  private static void ValidateSegments(IEnumerable<string> segments)
  {
    foreach (var segment in segments)
      if (string.IsNullOrWhiteSpace(segment) || segment is "." or ".." || segment.EndsWith('.') || segment.EndsWith(' ') ||
          segment.Any(char.IsControl) || segment.IndexOfAny(new[] { '<', '>', '"', '|', '?', '*', ':' }) >= 0)
        throw new ArgumentException("路径不能包含跳转、设备路径或无效字符。");
  }

  private static bool IsInside(string project, string path) =>
    path.StartsWith(project + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

  private static bool EntryExists(string path)
  {
    try { _ = File.GetAttributes(path); return true; }
    catch (FileNotFoundException) { return false; }
    catch (DirectoryNotFoundException) { return false; }
  }

  private static void RequireRegularFile(string path)
  {
    SettingsStore.EnsureNoReparsePoints(path);
    var attributes = File.GetAttributes(path);
    if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
      throw new IOException("Wallpaper Engine 源媒体必须是普通文件。");
  }

  private static string InspectProject(string project, CancellationToken token)
  {
    SettingsStore.EnsureNoReparsePoints(project);
    var rootInfo = new DirectoryInfo(project);
    rootInfo.Refresh();
    if (!rootInfo.Exists || (rootInfo.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
      throw new IOException("Wallpaper Engine 项目不存在或不是普通目录。");
    using var rootHandle = OpenDirectory(project, shareDelete: true);
    if (!GetFileInformationByHandle(rootHandle, out var identity))
      throw new IOException("无法确认 Wallpaper Engine 项目目录身份。", Marshal.GetExceptionForHR(Marshal.GetHRForLastWin32Error()));
    using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    void Add(string value) => digest.AppendData(Encoding.UTF8.GetBytes(value + "\n"));
    Add($"{identity.VolumeSerialNumber:X8}:{identity.FileIndexHigh:X8}:{identity.FileIndexLow:X8}");
    var stack = new Stack<(string Path, int Depth)>();
    stack.Push((project, 0));
    var entries = 0;
    while (stack.Count > 0)
    {
      token.ThrowIfCancellationRequested();
      var next = stack.Pop();
      if (next.Depth > MaximumTreeDepth) throw new IOException("Wallpaper Engine 项目目录层级过深，未执行回收。");
      SettingsStore.EnsureNoReparsePoints(next.Path);
      var children = new DirectoryInfo(next.Path).EnumerateFileSystemInfos()
        .Take(MaximumTreeEntries + 1).OrderBy(info => info.Name, StringComparer.OrdinalIgnoreCase).ToArray();
      entries += children.Length;
      if (entries > MaximumTreeEntries) throw new IOException("Wallpaper Engine 项目文件过多，未执行回收。");
      foreach (var child in children)
      {
        token.ThrowIfCancellationRequested();
        child.Refresh();
        var full = CanonicalLocalPath(child.FullName);
        var attributes = child.Attributes;
        if (!IsInside(project, full) || (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
          throw new IOException("Wallpaper Engine 项目包含链接或重定向内容，未执行回收。");
        var isDirectory = (attributes & FileAttributes.Directory) != 0;
        var size = isDirectory ? 0 : ((FileInfo)child).Length;
        Add($"{Path.GetRelativePath(project, full)}|{(int)attributes}|{size}|{child.CreationTimeUtc.Ticks}|{child.LastWriteTimeUtc.Ticks}");
        if (isDirectory) stack.Push((full, next.Depth + 1));
      }
    }
    return Convert.ToHexString(digest.GetHashAndReset());
  }

  private string[] JournalFiles()
  {
    SettingsStore.EnsureNoReparsePoints(_journalDirectory);
    var files = Directory.EnumerateFiles(_journalDirectory, "*.json", SearchOption.TopDirectoryOnly)
      .Take(MaximumPendingOperations + 1).ToArray();
    if (files.Length > MaximumPendingOperations) throw new IOException("回收恢复记录超过数量限制。");
    return files;
  }

  private string JournalPath(string operationId)
  {
    if (!Guid.TryParseExact(operationId, "N", out _)) throw new InvalidDataException("回收操作标识无效。");
    return Path.Combine(_journalDirectory, operationId + ".json");
  }

  private (PreparedJournal Prepared, WallpaperRecycleReceipt? Receipt) ReadJournal(string path)
  {
    var operationId = Path.GetFileNameWithoutExtension(path);
    if (!PathComparer.Equals(path, JournalPath(operationId))) throw new InvalidDataException("回收记录路径无效。");
    SettingsStore.EnsureNoReparsePoints(path);
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    if (stream.Length is <= 0 or > MaximumJournalBytes) throw new InvalidDataException("回收恢复记录损坏。");
    var bytes = new byte[(int)stream.Length];
    stream.ReadExactly(bytes);
    if (stream.ReadByte() != -1) throw new IOException("读取期间回收记录发生变化。");
    var lines = new UTF8Encoding(false, true).GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries);
    if (lines.Length is < 1 or > 2) throw new InvalidDataException("回收恢复记录格式无效。");
    foreach (var line in lines)
    {
      using var document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 8 });
      ValidateJsonProperties(document.RootElement);
    }
    var prepared = JsonSerializer.Deserialize<PreparedJournal>(lines[0], JournalOptions)
      ?? throw new InvalidDataException("回收恢复记录格式无效。");
    if (prepared.Version != 1 || prepared.OperationId != operationId) throw new InvalidDataException("回收恢复记录版本或标识无效。");
    ValidatePlanShape(prepared.Plan);
    WallpaperRecycleReceipt? receipt = null;
    if (lines.Length == 2)
    {
      receipt = JsonSerializer.Deserialize<WallpaperRecycleReceipt>(lines[1], JournalOptions);
      if (receipt is null || receipt.OperationId != operationId || receipt.Plan != prepared.Plan ||
          string.IsNullOrWhiteSpace(receipt.RecycleLocation) || receipt.RecycleLocation.Length > 8192 ||
          receipt.RecycleLocation.Any(char.IsControl) || receipt.JournalWarning is not null)
        throw new InvalidDataException("回收完成记录与原计划不匹配。");
    }
    return (prepared, receipt);
  }

  private static void ValidateJsonProperties(JsonElement element)
  {
    if (element.ValueKind == JsonValueKind.Object)
    {
      var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach (var property in element.EnumerateObject())
      {
        if (!names.Add(property.Name)) throw new InvalidDataException("回收记录含有重复字段。");
        ValidateJsonProperties(property.Value);
      }
    }
    else if (element.ValueKind == JsonValueKind.Array)
      throw new InvalidDataException("回收记录包含不支持的集合。");
  }

  private sealed record PreparedJournal(int Version, string OperationId, WallpaperDeletionPlan Plan);

  private static SafeFileHandle OpenDirectory(string path, bool shareDelete)
  {
    var handle = CreateFile(path, 0x80, 1u | 2u | (shareDelete ? 4u : 0u), IntPtr.Zero,
      3, 0x02000000 | 0x00200000, IntPtr.Zero);
    if (handle.IsInvalid)
    {
      handle.Dispose();
      throw new IOException("无法安全锁定 Wallpaper Engine 项目路径。", Marshal.GetExceptionForHR(Marshal.GetHRForLastWin32Error()));
    }
    if (!GetFileInformationByHandle(handle, out var info) || (info.FileAttributes & 0x400) != 0)
    {
      handle.Dispose();
      throw new IOException("Wallpaper Engine 路径含有重定向目录。");
    }
    return handle;
  }

  private sealed class AncestorLocks : IDisposable
  {
    private readonly List<SafeFileHandle> _handles = new();
    public static AncestorLocks Acquire(string root)
    {
      var locks = new AncestorLocks();
      try
      {
        for (var path = root; !string.IsNullOrEmpty(path); path = Path.GetDirectoryName(path))
          locks._handles.Add(OpenDirectory(path, shareDelete: false));
        return locks;
      }
      catch { locks.Dispose(); throw; }
    }
    public void Dispose() { foreach (var handle in _handles) handle.Dispose(); _handles.Clear(); }
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct FileIdentity
  {
    public uint FileAttributes;
    public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
    public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
    public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
    public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
  }

  [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
  private static extern SafeFileHandle CreateFile(string fileName, uint access, uint share,
    IntPtr security, uint creation, uint flags, IntPtr template);
  [DllImport("kernel32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileIdentity info);

  // IFileOperation is STA-only. Use an isolated worker apartment so a large
  // project or Shell extension cannot block the manager's WPF dispatcher.
  private static string ShellRecycle(WallpaperDeletionPlan plan, Action revalidate, CancellationToken token)
  {
    var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var thread = new Thread(() =>
    {
      try { completion.TrySetResult(ShellRecycleOnSta(plan, revalidate, token)); }
      catch (Exception exception) { completion.TrySetException(exception); }
    }) { IsBackground = true, Name = "Wallpaper project recycle" };
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    return completion.Task.GetAwaiter().GetResult();
  }

  private static string ShellRecycleOnSta(WallpaperDeletionPlan plan, Action revalidate, CancellationToken token)
  {
    IFileOperation? operation = null;
    IShellItem? source = null;
    try
    {
      token.ThrowIfCancellationRequested();
      var type = Type.GetTypeFromCLSID(new Guid("3ad05575-8857-4850-9277-11b85bdb8e09"), throwOnError: true)!;
      operation = (IFileOperation)Activator.CreateInstance(type)!;
      var iid = typeof(IShellItem).GUID;
      Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(plan.ProjectDirectory, IntPtr.Zero, ref iid, out source));
      var sink = new RecycleSink(plan, revalidate, token);
      // No Yes-to-All and no permanent-delete fallback. PreDeleteItem also
      // refuses any non-recycle operation, recursion, or a changed source.
      operation.SetOperationFlags(0x00080000 | 0x00100000 | 0x20000000 | 0x0004 | 0x0400 | 0x4000);
      operation.DeleteItem(source, sink);
      operation.PerformOperations();
      operation.GetAnyOperationsAborted(out var aborted);
      if (sink.Failure is not null) throw new IOException("项目未能完整进入回收站；壁纸库记录未修改。", sink.Failure);
      if (aborted || string.IsNullOrEmpty(sink.RecycleLocation))
        throw new IOException("回收已取消或未取得回收站凭据；壁纸库记录未修改。");
      return sink.RecycleLocation;
    }
    finally
    {
      if (source is not null) Marshal.FinalReleaseComObject(source);
      if (operation is not null) Marshal.FinalReleaseComObject(operation);
    }
  }

  // This probe exposes only a managed callback interface; it does not create a
  // Shell operation or touch files. Keep it in the private-fixture self-test so
  // COM visibility/QI regressions are caught before the optional real smoke.
  internal static void ValidateRecycleSinkInterop()
  {
    var sink = new RecycleSink(null!, () => { }, CancellationToken.None);
    var pointer = Marshal.GetComInterfaceForObject(sink, typeof(IFileOperationProgressSink));
    try
    {
      if (pointer == IntPtr.Zero) throw new InvalidOperationException("Recycle callback interface was not exposed to COM.");
    }
    finally { if (pointer != IntPtr.Zero) Marshal.Release(pointer); }
  }

  [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
  private sealed class RecycleSink : IFileOperationProgressSink
  {
    private readonly WallpaperDeletionPlan _plan;
    private readonly Action _revalidate;
    private readonly CancellationToken _token;
    public string? RecycleLocation { get; private set; }
    public Exception? Failure { get; private set; }
    public RecycleSink(WallpaperDeletionPlan plan, Action revalidate, CancellationToken token)
    { _plan = plan; _revalidate = revalidate; _token = token; }
    public int PreDeleteItem(uint flags, IShellItem item)
    {
      try
      {
        _token.ThrowIfCancellationRequested();
        if ((flags & 0x80) == 0 || !PathComparer.Equals(ShellPath(item), _plan.ProjectDirectory))
          throw new IOException("系统未安排整项目回收，已拒绝永久删除或递归删除。");
        _revalidate();
        return 0;
      }
      catch (Exception exception) { Failure = exception; return unchecked((int)0x80004004); }
    }
    public int PostDeleteItem(uint flags, IShellItem item, int result, IShellItem? newlyCreated)
    {
      try
      {
        Marshal.ThrowExceptionForHR(result);
        if (newlyCreated is null || !PathComparer.Equals(ShellPath(item), _plan.ProjectDirectory))
          throw new IOException("系统未返回回收站项目，不能确认回收成功。");
        RecycleLocation = ShellPath(newlyCreated);
        return 0;
      }
      catch (Exception exception) { Failure = exception; return unchecked((int)0x80004004); }
    }
    public int StartOperations() => 0;
    public int FinishOperations(int result) => 0;
    public int PreRenameItem(uint flags, IShellItem item, string name) => unchecked((int)0x80004004);
    public int PostRenameItem(uint flags, IShellItem item, string name, int result, IShellItem? created) => 0;
    public int PreMoveItem(uint flags, IShellItem item, IShellItem destination, string name) => unchecked((int)0x80004004);
    public int PostMoveItem(uint flags, IShellItem item, IShellItem destination, string name, int result, IShellItem? created) => 0;
    public int PreCopyItem(uint flags, IShellItem item, IShellItem destination, string name) => unchecked((int)0x80004004);
    public int PostCopyItem(uint flags, IShellItem item, IShellItem destination, string name, int result, IShellItem? created) => 0;
    public int PreNewItem(uint flags, IShellItem destination, string name) => unchecked((int)0x80004004);
    public int PostNewItem(uint flags, IShellItem destination, string name, string template, uint attributes, int result, IShellItem? created) => 0;
    public int UpdateProgress(uint total, uint complete) => _token.IsCancellationRequested ? unchecked((int)0x80004004) : 0;
    public int ResetTimer() => 0;
    public int PauseTimer() => 0;
    public int ResumeTimer() => 0;
  }

  private static string ShellPath(IShellItem item)
  {
    item.GetDisplayName(0x80058000, out var pointer); // SIGDN_FILESYSPATH
    try { return Marshal.PtrToStringUni(pointer) ?? throw new IOException("Shell 未返回文件位置。"); }
    finally { Marshal.FreeCoTaskMem(pointer); }
  }

  [ComImport, Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  private interface IFileOperation
  {
    void Advise(IFileOperationProgressSink sink, out uint cookie);
    void Unadvise(uint cookie);
    void SetOperationFlags(uint flags);
    void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
    void SetProgressDialog(IntPtr dialog);
    void SetProperties(IntPtr properties);
    void SetOwnerWindow(IntPtr owner);
    void ApplyPropertiesToItem(IShellItem item);
    void ApplyPropertiesToItems(IntPtr items);
    void RenameItem(IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name, IFileOperationProgressSink sink);
    void RenameItems(IntPtr items, [MarshalAs(UnmanagedType.LPWStr)] string name);
    void MoveItem(IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, IFileOperationProgressSink sink);
    void MoveItems(IntPtr items, IShellItem destination);
    void CopyItem(IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, IFileOperationProgressSink sink);
    void CopyItems(IntPtr items, IShellItem destination);
    void DeleteItem(IShellItem item, IFileOperationProgressSink sink);
    void DeleteItems(IntPtr items);
    void NewItem(IShellItem destination, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string template, IFileOperationProgressSink sink);
    void PerformOperations();
    void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
  }

  [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
  private static extern int SHCreateItemFromParsingName(string path, IntPtr context, ref Guid iid,
    [MarshalAs(UnmanagedType.Interface)] out IShellItem item);
}

// Callback interfaces must be publicly visible for a COM callable wrapper.
// ComVisible(true) alone does not expose a private nested interface. The managed
// implementation and the operation/validation APIs remain internal/private.
[ComImport, ComVisible(true), Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IWallpaperRecycleShellItem
{
  void BindToHandler(IntPtr context, ref Guid handler, ref Guid iid, out IntPtr result);
  void GetParent(out IShellItem parent);
  void GetDisplayName(uint kind, out IntPtr name);
  void GetAttributes(uint mask, out uint attributes);
  void Compare(IShellItem other, uint hint, out int order);
}

[ComVisible(true), Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IWallpaperRecycleProgressSink
{
  [PreserveSig] int StartOperations();
  [PreserveSig] int FinishOperations(int result);
  [PreserveSig] int PreRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name);
  [PreserveSig] int PostRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name, int result, IShellItem? created);
  [PreserveSig] int PreMoveItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name);
  [PreserveSig] int PostMoveItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, int result, IShellItem? created);
  [PreserveSig] int PreCopyItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name);
  [PreserveSig] int PostCopyItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, int result, IShellItem? created);
  [PreserveSig] int PreDeleteItem(uint flags, IShellItem item);
  [PreserveSig] int PostDeleteItem(uint flags, IShellItem item, int result, IShellItem? newlyCreated);
  [PreserveSig] int PreNewItem(uint flags, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name);
  [PreserveSig] int PostNewItem(uint flags, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string template, uint attributes, int result, IShellItem? created);
  [PreserveSig] int UpdateProgress(uint total, uint complete);
  [PreserveSig] int ResetTimer();
  [PreserveSig] int PauseTimer();
  [PreserveSig] int ResumeTimer();
}
