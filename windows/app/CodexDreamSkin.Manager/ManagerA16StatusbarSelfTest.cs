using System.IO.Compression;
using System.Resources;
using System.Text;
using System.Text.Json;
using CodexStatusbar;

namespace CodexDreamSkin.Manager;

internal static class ManagerA16StatusbarSelfTest
{
  private const string ThreadId = "01990000-0000-7000-8000-000000000001";
  private const string AgentId = "01990000-0000-7000-8000-000000000002";
  private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

  internal static void Run()
  {
    var root = Directory.CreateTempSubdirectory("dream-skin-a16-status-");
    var sessions = Directory.CreateDirectory(Path.Combine(root.FullName, "sessions"));
    var day = DateTimeOffset.FromUnixTimeMilliseconds(0x019900000000).UtcDateTime;
    var year = sessions.CreateSubdirectory(day.ToString("yyyy"));
    var month = year.CreateSubdirectory(day.ToString("MM"));
    var folder = month.CreateSubdirectory(day.ToString("dd"));
    var path = Path.Combine(folder.FullName, $"rollout-fixture-{ThreadId}.jsonl");
    var agentPath = Path.Combine(folder.FullName, $"rollout-fixture-{AgentId}.jsonl");
    var db = Path.Combine(root.FullName, "state_5.sqlite");
    var settings = Path.Combine(root.FullName, "settings.json");

    try
    {
      File.WriteAllText(path, Meta(ThreadId, "Codex Desktop") + "\n", new UTF8Encoding(false));
      File.WriteAllText(agentPath, Meta(AgentId, "codex_exec") + "\n", new UTF8Encoding(false));
      var stream = new StatusbarRollout(path, ThreadId);
      Require(stream.Poll() && !new StatusbarRollout(agentPath, AgentId).Poll(), "Validate desktop originator and thread.");
      var start = new { type = "task_started", turn_id = "turn-1" };
      Append(path, Event(start, 0));
      Append(path, Step("Reasoning", 1000, 3000));
      Append(path, Step("CommandExecution", 3000, 6000));
      Append(path, Event(new { type = "agent_reasoning_delta", delta = "r" }, 1));
      Append(path, Event(new { type = "agent_message_content_delta", turn_id = "other", delta = "w" }, 1));
      Append(path, Event(new { type = "agent_message_content_delta", turn_id = "turn-1", delta = " " }, 1));
      Append(path, Step("AgentMessage", 6000, 8000));
      stream.Poll();
      Require(CodexStatusbarReading.From(stream.State, null).FirstText == null, "Reasoning, tools, wrong turns and a completed message must not supply first visible text.");
      Append(path, Event(new { type = "agent_message_content_delta", turn_id = "turn-1", delta = "x" }, 3));
      var usage = new { input_tokens = 400, cached_input_tokens = 300, output_tokens = 40, total_tokens = 440 };
      Append(path, Record("token_usage_record", new { turn_id = "turn-1", usage, thread_token_usage = usage }));
      Append(path, Event(new { type = "token_count", info = new { total_token_usage = usage, last_token_usage = usage, model_context_window = 880 } }, 5));
      Append(path, Event(new { type = "task_complete", turn_id = "turn-1", time_to_first_token_ms = 125, duration_ms = 8000 }, 9));
      stream.Poll();
      var reading = CodexStatusbarReading.From(stream.State, 700);
      Require(reading.FirstToken == 125 && reading.FirstText == 3000 && reading.Speed == 10 && reading.Total == 440 &&
        reading.Cache == 75 && reading.Context == 50, "First-token and text clocks, deduplicated TPS, thread usage, cache and context.");
      Require(stream.State.Tps.MergedModelElapsedMs == 4000 && stream.State.Tps.TurnOutputTokens == 40, "Tool time must be excluded.");
      var next = Event(new { type = "task_started", turn_id = "turn-2" }, 10);
      File.AppendAllText(path, next[..15]);
      stream.Poll();
      Require(stream.State.Tps.TtftMs == 125, "An incomplete line must not change a measurement.");
      Append(path, next[15..]);
      stream.Poll();
      Require(stream.State.Tps.TtftMs == null && stream.State.VisibleText.Milliseconds == null && stream.State.Tps.DisplayTps == null,
        "Starting another turn clears old timing values.");
      var legacy = new RolloutStreamState();
      legacy.ObserveRecord(Encoding.UTF8.GetBytes(Event(new { type = "token_count", info = new { total_token_usage = usage } }, 0)));
      Require(CodexStatusbarReading.From(legacy, null) is { Total: 440, Cache: 75, Speed: null, FirstToken: null },
        "Legacy usage must not invent generation data.");
      File.WriteAllText(path, Meta(ThreadId, "Codex Desktop") + "\n");
      stream.Poll();
      Require(!stream.State.HasRolloutUsage && CodexStatusbarReading.From(stream.State, 850).Total == 850,
        "Reseed a truncated file and use only the official database total when usage is absent.");
      File.WriteAllText(path, Record("session_meta", new { id = ThreadId, originator = "Codex Desktop",
        source = "vscode", padding = new string('x', 1100000) }) + "\n");
      Require(new StatusbarRollout(path, ThreadId).Poll(), "Recognize a desktop header with an oversized instruction block.");
      RecoverFromIndex(root.FullName, db);
      CheckSettings(settings);
      ManagerA24StatusbarPreviewSelfTest.Run();
      CheckOverlayLifecycle();
      Require(CodexStatusbarSource.ApprovedPath(sessions.FullName, path, ThreadId) == path &&
        CodexStatusbarSource.ApprovedPath(sessions.FullName, agentPath, ThreadId) == null &&
        CodexStatusbarSource.ApprovedPath(sessions.FullName, Path.Combine(root.FullName, Path.GetFileName(path)), ThreadId) == null &&
        CodexStatusbarSource.ApprovedPath(sessions.FullName, @"\\other\share\rollout-fixture-" + ThreadId + ".jsonl", ThreadId) == null,
        "Only files under the expected sessions root and matching the active ID are accepted.");
      var license = new ResourceManager("CodexDreamSkin.Manager.Statusbar.CodexStatusbarLicenses", typeof(ManagerA16StatusbarSelfTest).Assembly);
      Require(license.GetString("CodexStatusbar")?.Contains("MIT License") == true &&
        license.GetString("CodexTokenOverlay")?.Contains("MIT License") == true, "Embed both third-party licenses.");
    }
    finally
    {
      foreach (var file in new[] { path, agentPath, db, settings }) File.Delete(file);
      foreach (var dir in new[] { folder, month, year, sessions, root }) dir.Delete(false);
    }
  }

  private static void RecoverFromIndex(string home, string path)
  {
    // Synthetic SQLite threads table. The newer row belongs to a CLI process. No chat content.
    const string fixture = "H4sIAAAAAAACCu3YsUrDQBgH8LuL2FaQuHUohdtsocVWB3UzSpBiFY0p2CnE5qTBtKnJRXTU9/AZfA4nHX0DfQRHrzFVccokHf4/uC/3feHg1v+dnnR9KfhFGI1cyTfICqGU7HBOvmjkB1Vr4U+fy7L+QZheJXpVfyIAAAAAAAAA8+auTgvlSoXe16V7Hgg5jITrxdmH7VmmYZvcNna7Js+GNd/jtnlm82Orc2hYfX5g9hs8CoMgTKQzceUw/d3gMrwU49hJYuHxzpFt7ptWg7vRYOhf/54kE8+VwnNUNv+eRWIgxoNbNXNG8Wxcb7LFslGhxB974ia+ClSqd9xEhmnvZNdz2tlmmuuLaTZXi+kPRH9WBQAAAAAAAAD+X4sVeoQVKWu1t7dbSjMtm9OyNWsz69obK7ys0fREKc+JtmZp70tp/n8k+qsqAAAAAAAAADAPalqP5nkMYKtar5TnDeATgSGsywAwAAA=";
    using (var packed = new MemoryStream(Convert.FromBase64String(fixture)))
    using (var gzip = new GZipStream(packed, CompressionMode.Decompress))
    using (var target = File.Create(path)) gzip.CopyTo(target);
    var ipc = new CodexIpcActiveThreadMonitor();
    using var source = new CodexStatusbarSource(home, ipc);
    var recent = source.Read();
    Require(recent is { Source: "最近的桌面会话", Reading.Total: 850 }, "Recover the latest verified desktop session, skipping the newer CLI row.");
    Route(ipc, ThreadId, true);
    var current = source.Read();
    Require(current is { Source: "当前会话", Reading.Total: 850 }, "The IPC route must take precedence.");
    Route(ipc, AgentId, true, "window-2");
    Require(source.Read().Source == "多个窗口正在显示会话", "Ambiguous multi-window routes must not attribute another thread's usage.");
    Route(ipc, AgentId, false, "window-2");
    Require(source.Read().Source == "当前会话", "Resume the remaining route after a window leaves.");
  }

  private static void CheckSettings(string path)
  {
    File.WriteAllText(path, "{}");
    var store = new SettingsStore(path);
    var saved = store.Load();
    Require(!saved.CodexStatusbar.Enabled && saved.CodexStatusbar.FirstToken && !saved.CodexStatusbar.TransparentBackground,
      "Old profiles start with an idle statusbar and opaque capsules.");
    saved.CodexStatusbar = new() { Enabled = true, TransparentBackground = true, FirstToken = false, FirstText = true, AtTop = true, Cache = false };
    store.Save(saved);
    var loaded = new SettingsStore(path).Load().CodexStatusbar;
    var sample = new StatusbarSample(new(FirstToken: 200, FirstText: 500, Total: 100, Cache: 70), "当前会话");
    var rows = StatusbarDashboard.From(sample, loaded).SessionRows;
    Require(loaded == saved.CodexStatusbar && rows.Any(row => row.Label == "首段正文延迟" && row.Value == "0.5 s") &&
      !rows.Any(row => row.Label.Contains("首 token") || row.Label.Contains("缓存")),
      "Round-trip A16 preferences and apply optional metrics to the new session dashboard.");
  }

  private static void CheckOverlayLifecycle()
  {
    using (var strip = new CodexStatusbarWindow())
    {
      var styles = NativeWallpaperWindows.GetWindowLongPtr(strip.Handle, -20).ToInt64();
      const long nonActivatingTool = 0x08000000L | 0x80;
      Require((styles & nonActivatingTool) == nonActivatingTool && !strip.Visible && !strip.ShowInTaskbar,
        "The hidden toolbar must be non-activating and absent from the taskbar.");
    }
    string other = @"Local\DreamSkin.Statusbar.SelfTest." + Guid.NewGuid().ToString("N");
    Require(!CodexStatusbarRuntime.StandaloneRunning(other), "No phantom standalone instance.");
    using (var owner = new Mutex(false, other))
      Require(CodexStatusbarRuntime.StandaloneRunning(other), "An existing standalone overlay must win.");
    Require(!CodexStatusbarRuntime.StandaloneRunning(other), "Allow integration to resume when the standalone instance exits.");
    string? status = null, summary = null;
    StatusbarPreviewReading? currentPreview = null;
    using var runtime = new CodexStatusbarRuntime(System.Windows.Threading.Dispatcher.CurrentDispatcher,
      (updated, text, preview) => { status = updated; summary = text; currentPreview = preview; });
    runtime.Update(new());
    Require(status == "已关闭" && summary == "" && currentPreview == StatusbarPreviewReading.Example,
      "Disabled integration must stay idle and provide a labelled preview sample.");
    runtime.Update(new() { Enabled = true, FirstToken = false, Speed = false, Total = false, Cache = false });
    Require(status == "等待 Codex 窗口" && summary == "", "The two composer indicators remain available with every optional detail off.");
    runtime.Update(new());
    Require(status == "已关闭" && summary == "", "Turning the feature off must release both indicators.");
  }

  private static string Record(string type, object payload, int seconds = 0) =>
    JsonSerializer.Serialize(new { type, payload, timestamp = DateTimeOffset.UnixEpoch.AddSeconds(seconds) }, Json);
  private static string Event(object payload, int seconds) => Record("event_msg", payload, seconds);
  private static string Meta(string id, string originator) => Record("session_meta", new { id, originator });
  private static string Step(string name, long from, long to) => Event(new { type = "item_completed", turn_id = "turn-1",
    item = new { type = name }, started_at_ms = from, completed_at_ms = to }, 1);
  private static void Append(string path, string line) => File.AppendAllText(path, line + "\n");
  private static void Route(CodexIpcActiveThreadMonitor ipc, string id, bool following, string window = "window") =>
    ipc.ProcessFrame(JsonSerializer.SerializeToUtf8Bytes(new { type = "broadcast", method = "thread-stream-following-changed",
      sourceClientId = window, @params = new { conversationId = id, hostId = "local", following } }));
  private static void Require(bool ok, string message) { if (!ok) throw new InvalidOperationException("A16 statusbar: " + message); }
}
