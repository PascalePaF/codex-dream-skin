using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexDreamSkin.Manager;

// Private PKGV fixtures only; no installed Workshop project, renderer window,
// texture decoder or third-party executable is accessed.
internal static class ManagerA9SceneSourceSelfTest
{
  private static int _projectId = 1000;
  public static void Run()
  {
    var root = Path.Combine(Path.GetTempPath(), "a9-scene-source-fixture-" + Guid.NewGuid().ToString("N"));
    SettingsStore.EnsureNoReparsePoints(root); Directory.CreateDirectory(root);
    var report = new List<string>();
    try
    {
      Canvas(root); report.Add("PASS exact original canvas, BOM, unordered table, opaque texture independence and source preservation");
      ArchiveValidation(root); report.Add("PASS package headers, entry counts, truncation, duplicate names/offsets, overlaps and payload bounds");
      JsonValidation(root); report.Add("PASS missing canvas, malformed/duplicate/invalid UTF-8 JSON, dimension limits, depth and node budgets");
      Budgets(root); report.Add("PASS package byte cap, metadata cap, name-table budget and maximum entry count");
      PathsAndCancellation(root); report.Add("PASS canonical Workshop paths, unsafe resource names, file/directory reparse rejection and cancellation");
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a9-scene-canvas-self-test.log"), report);
      var prefix = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      if (!Path.GetFullPath(root).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
          !Path.GetFileName(root).StartsWith("a9-scene-source-fixture-", StringComparison.Ordinal))
        throw new IOException("Unexpected A9 scene canvas fixture path.");
      SettingsStore.EnsureNoReparsePoints(root);
      foreach (var child in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
        SettingsStore.EnsureNoReparsePoints(child);
      Directory.Delete(root, recursive: true);
    }
  }

  private static void Canvas(string root)
  {
    foreach (var size in new[] { (7, 3), (1920, 1080), (7680, 4320), (16384, 1), (10000, 5000) })
    {
      var path = Project(root, Entries(CanvasJson(size.Item1, size.Item2)), reverseTable: true);
      var before = SHA256.HashData(File.ReadAllBytes(path));
      Require(WallpaperSceneArchive.ReadCanvas(path) == new WallpaperSceneCanvas(size.Item1, size.Item2),
        "Canvas dimensions were reduced, guessed from a texture or read from the wrong table offset.");
      Require(SHA256.HashData(File.ReadAllBytes(path)).SequenceEqual(before), "Canvas reading modified its source package.");
    }
    var bom = new byte[] { 239, 187, 191 }.Concat(CanvasJson(17, 9)).ToArray();
    Require(WallpaperSceneArchive.ReadCanvas(Project(root, new[] { new Entry("SCENE.JSON", bom) })) ==
      new WallpaperSceneCanvas(17, 9), "BOM or case-insensitive unique scene.json lookup regressed.");
    Reject(() => WallpaperSceneArchive.ReadCanvas(Project(root, new[] { new Entry("other.json", CanvasJson(7, 3)) })));
  }

  private static void ArchiveValidation(string root)
  {
    var entries = Entries(CanvasJson(7, 3));
    var mutations = new Action<byte[], Field[]>[]
    {
      (bytes, _) => Put(bytes, 0, 7),
      (bytes, _) => bytes[4] = (byte)'X',
      (bytes, _) => bytes[8] = (byte)'x',
      (bytes, _) => Put(bytes, 12, 0),
      (bytes, _) => Put(bytes, 12, -1),
      (bytes, _) => Put(bytes, 12, WallpaperSceneArchive.MaximumEntries + 1),
      (bytes, fields) => Put(bytes, fields[0].NameLength, 0),
      (bytes, fields) => Put(bytes, fields[0].NameLength, 4097),
      (bytes, fields) => bytes[fields[0].Name] = 0xff,
      (bytes, fields) => Put(bytes, fields[0].Offset, -1),
      (bytes, fields) => Put(bytes, fields[0].Length, -1),
      (bytes, fields) => Put(bytes, fields[0].Offset, int.MaxValue),
      (bytes, fields) => Put(bytes, fields[0].Length, int.MaxValue),
      // Two different table names cannot alias the same nonempty payload.
      (bytes, fields) => Put(bytes, fields[1].Offset, 0),
      (bytes, fields) => Put(bytes, fields[1].Offset, entries[0].Bytes.Length - 1),
      (bytes, fields) => Put(bytes, fields[1].Offset, entries.Sum(entry => entry.Bytes.Length)),
    };
    foreach (var mutate in mutations)
    {
      var path = Project(root, entries); var bytes = File.ReadAllBytes(path);
      mutate(bytes, TableFields(bytes)); File.WriteAllBytes(path, bytes);
      Reject(() => WallpaperSceneArchive.ReadCanvas(path));
    }
    var truncated = Project(root, entries);
    var payload = File.ReadAllBytes(truncated); File.WriteAllBytes(truncated, payload[..^1]);
    Reject(() => WallpaperSceneArchive.ReadCanvas(truncated));
    var shortTable = Project(root, entries); File.WriteAllBytes(shortTable, payload[..18]);
    Reject(() => WallpaperSceneArchive.ReadCanvas(shortTable));
    var shortHeader = Project(root, entries); File.WriteAllBytes(shortHeader, new byte[15]);
    Reject(() => WallpaperSceneArchive.ReadCanvas(shortHeader));
    Reject(() => WallpaperSceneArchive.ReadCanvas(Project(root, entries.Append(new Entry("SCENE.JSON", [1])).ToArray())));
    Reject(() => WallpaperSceneArchive.ReadCanvas(Project(root, entries.Append(new Entry("MATERIALS/IGNORED.TEX", [1])).ToArray())));
  }

  private static void JsonValidation(string root)
  {
    foreach (var (width, height) in new (object?, object?)[]
      { (0, 3), (-1, 3), (1, 0), (16385, 1), (10000, 5001), ("7", 3), (7.5, 3), (null, 3), (7, true) })
      RejectJson(root, CanvasJson(width, height));
    foreach (var text in new[]
    {
      "{}", "[]", "{\"general\":[]}", "{\"general\":{\"orthogonalprojection\":[]}}",
      "{\"general\":{\"orthogonalprojection\":{\"width\":7}}}",
      "{\"general\":{},\"general\":{\"orthogonalprojection\":{\"width\":7,\"height\":3}}}",
      "{\"general\":{\"orthogonalprojection\":{\"width\":7,\"width\":9,\"height\":3}}}",
      "{\"general\":{\"orthogonalprojection\":{\"width\":7,\"height\":3,}}}",
      "{\"general\":/*comment*/{}}", "{\"general\":",
    }) RejectJson(root, Encoding.UTF8.GetBytes(text));
    var prefix = Encoding.UTF8.GetString(CanvasJson(7, 3))[..^1];
    RejectJson(root, Encoding.UTF8.GetBytes(prefix + ",\"extra\":" + new string('[', 34) + "0" + new string(']', 34) + "}"));
    RejectJson(root, Encoding.UTF8.GetBytes(prefix + ",\"extra\":[" + string.Join(",", Enumerable.Repeat("0", 200000)) + "]}"));
    RejectJson(root, Encoding.UTF8.GetBytes(prefix + ",\"extra\":\"").Concat(new byte[] { 0xff })
      .Concat(Encoding.UTF8.GetBytes("\"}")).ToArray());
  }

  private static void Budgets(string root)
  {
    const int jsonLimit = 8 * 1024 * 1024;
    var content = CanvasJson(7, 3);
    var json = Enumerable.Repeat((byte)' ', jsonLimit).ToArray(); content.CopyTo(json, 0);
    Require(WallpaperSceneArchive.ReadCanvas(Project(root, new[] { new Entry("scene.json", json) })) == new WallpaperSceneCanvas(7, 3),
      "A JSON document exactly at the byte limit was rejected.");
    RejectJson(root, json.Append((byte)' ').ToArray());
    var entries = new List<Entry> { new("scene.json", content) };
    for (var index = 1; index < WallpaperSceneArchive.MaximumEntries; index++)
      entries.Add(new Entry($"empty/{index:00000}", Array.Empty<byte>()));
    Require(WallpaperSceneArchive.ReadCanvas(Project(root, entries)) == new WallpaperSceneCanvas(7, 3),
      "The maximum valid entry table was rejected.");
    var names = new List<Entry> { new("scene.json", content) };
    for (var index = 0; index < 2048; index++)
      names.Add(new Entry(index.ToString("0000") + new string('a', 2044), Array.Empty<byte>()));
    Reject(() => WallpaperSceneArchive.ReadCanvas(Project(root, names)));
    var oversized = Project(root, Entries(content));
    try
    {
      // Only extend a private file; validation reads its size before its table.
      using (var stream = new FileStream(oversized, FileMode.Open, FileAccess.Write, FileShare.None))
        stream.SetLength(WallpaperSceneArchive.MaximumPackageBytes + 1);
      Reject(() => WallpaperSceneArchive.ReadCanvas(oversized));
    }
    finally { File.Delete(oversized); }
  }

  private static void PathsAndCancellation(string root)
  {
    var entries = Entries(CanvasJson(7, 3));
    foreach (var name in new[]
      { "../escape", "/absolute", "a\\b", "a:b", "NUL.txt", "dir/../file", "a//b", "trailing. ", "C:/file", "a\0b", "LPT9/file", "dir/." })
      Reject(() => WallpaperSceneArchive.ReadCanvas(Project(root, entries.Append(new Entry(name, [1])).ToArray())));
    var path = Project(root, entries);
    Reject(() => WallpaperSceneArchive.ReadCanvas("scene.pkg"));
    Reject(() => WallpaperSceneArchive.ReadCanvas(Path.Combine(Path.GetPathRoot(root)!, "scene.pkg")));
    var wrongFile = Path.Combine(Path.GetDirectoryName(path)!, "other.pkg"); File.Copy(path, wrongFile);
    Reject(() => WallpaperSceneArchive.ReadCanvas(wrongFile));
    var wrongProject = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(path)!)!, "not-a-workshop-id");
    Directory.CreateDirectory(wrongProject); File.Copy(path, Path.Combine(wrongProject, "scene.pkg"));
    Reject(() => WallpaperSceneArchive.ReadCanvas(Path.Combine(wrongProject, "scene.pkg")));
    using var cancel = new CancellationTokenSource(); cancel.Cancel();
    try { WallpaperSceneArchive.ReadCanvas(path, cancel.Token); throw new InvalidOperationException("Cancellation was ignored."); }
    catch (OperationCanceledException) { }
    // Both links and their targets stay beneath this private fixture root.
    var linkedProject = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(path)!)!, "90000000000000000001");
    try
    {
      Directory.CreateSymbolicLink(linkedProject, Path.GetDirectoryName(path)!);
      Reject(() => WallpaperSceneArchive.ReadCanvas(Path.Combine(linkedProject, "scene.pkg")));
    }
    finally { if (Directory.Exists(linkedProject)) Directory.Delete(linkedProject); }
    var linkedFileDirectory = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(path)!)!, "90000000000000000002");
    Directory.CreateDirectory(linkedFileDirectory);
    var linkedFile = Path.Combine(linkedFileDirectory, "scene.pkg");
    try
    {
      File.CreateSymbolicLink(linkedFile, path);
      Reject(() => WallpaperSceneArchive.ReadCanvas(linkedFile));
    }
    finally { if (File.Exists(linkedFile)) File.Delete(linkedFile); }
    Require(WallpaperSceneArchive.ReadCanvas(path) == new WallpaperSceneCanvas(7, 3), "Link rejection altered the real private source.");
  }

  private sealed record Entry(string Name, byte[] Bytes);
  private readonly record struct Field(int NameLength, int Name, int Offset, int Length);
  private static Entry[] Entries(byte[] scene) => [new("scene.json", scene), new("materials/ignored.tex", [0xff, 0, 1, 2])];
  private static byte[] CanvasJson(object? width, object? height) =>
    JsonSerializer.SerializeToUtf8Bytes(new { general = new { orthogonalprojection = new { width, height } } });
  private static void RejectJson(string root, byte[] json) =>
    Reject(() => WallpaperSceneArchive.ReadCanvas(Project(root, new[] { new Entry("scene.json", json) })));
  private static void Put(byte[] bytes, int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset, 4), value);
  private static Field[] TableFields(byte[] bytes)
  {
    using var stream = new MemoryStream(bytes); using var reader = new BinaryReader(stream, Encoding.UTF8);
    stream.Position = 12; var fields = new List<Field>(); var count = reader.ReadInt32();
    for (var index = 0; index < count; index++)
    {
      var sizePosition = (int)stream.Position; var size = reader.ReadInt32(); var namePosition = (int)stream.Position;
      stream.Position += size; var offsetPosition = (int)stream.Position; stream.Position += 8;
      fields.Add(new Field(sizePosition, namePosition, offsetPosition, offsetPosition + 4));
    }
    return fields.ToArray();
  }
  private static string Project(string root, IReadOnlyList<Entry> entries, bool reverseTable = false)
  {
    var directory = Path.Combine(root, "steamapps", "workshop", "content", "431960", Interlocked.Increment(ref _projectId).ToString());
    Directory.CreateDirectory(directory); var path = Path.Combine(directory, "scene.pkg");
    using var stream = File.Create(path); using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
    writer.Write(8); writer.Write("PKGV0023"u8); writer.Write(entries.Count);
    var offsets = new int[entries.Count]; var offset = 0;
    for (var index = 0; index < entries.Count; index++) { offsets[index] = offset; offset += entries[index].Bytes.Length; }
    IEnumerable<int> order = Enumerable.Range(0, entries.Count); if (reverseTable) order = order.Reverse();
    foreach (var index in order)
    {
      var name = Encoding.UTF8.GetBytes(entries[index].Name);
      writer.Write(name.Length); writer.Write(name); writer.Write(offsets[index]); writer.Write(entries[index].Bytes.Length);
    }
    foreach (var entry in entries) writer.Write(entry.Bytes);
    return path;
  }
  private static void Require(bool condition, string message)
  { if (!condition) throw new InvalidOperationException("A9 scene canvas: " + message); }
  private static void Reject(Action action)
  {
    try { action(); }
    catch (Exception error) when (error is InvalidDataException or IOException or ArgumentException or UnauthorizedAccessException) { return; }
    throw new InvalidOperationException("Invalid scene canvas fixture was accepted.");
  }
}
