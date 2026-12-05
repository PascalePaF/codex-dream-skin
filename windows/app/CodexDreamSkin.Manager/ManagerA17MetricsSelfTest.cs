using System.Text.Json;
using System.IO.Compression;
using CodexStatusbar;

namespace CodexDreamSkin.Manager;

internal static class ManagerA17MetricsSelfTest
{
  internal static void Run()
  {
    var state = new RolloutStreamState();
    StatusbarDashboard Dashboard(string source = "当前会话") =>
      StatusbarDashboard.From(new(CodexStatusbarReading.From(state, null), source), new());
    void Start(string turn) => Event(state, new { type = "task_started", turn_id = turn, model_context_window = 1000 });
    void Item(string turn, string id, string type, long start, long end, long? tokens = null) =>
      Event(state, new { type = "item_completed", turn_id = turn, started_at_ms = start, completed_at_ms = end,
        content_token_count = tokens, item = new { id, type } });
    Require(Dashboard().ContextValue == "—" && Dashboard().SpeedValue == "— tok/s", "Empty session");
    Start("one");
    var last = new { input_tokens = 300, cached_input_tokens = 120, output_tokens = 100, total_tokens = 400 };
    var cumulative = new { input_tokens = 7000, cached_input_tokens = 6300, output_tokens = 3000, total_tokens = 10000 };
    Event(state, new { type = "token_count", info = new { total_token_usage = cumulative, last_token_usage = last, model_context_window = 1000 } });
    Item("one", "a", "AgentMessage", 1000, 3000, 240);
    Item("one", "b", "AgentMessage", 3000, 7000, 160);
    Item("one", "b", "AgentMessage", 3000, 7000, 160);
    Item("one", "c", "CommandExecution", 7000, 9000);
    Item("one", "d", "McpToolCall", 8000, 12000);
    Event(state, new { type = "task_complete", turn_id = "one", time_to_first_token_ms = 150, duration_ms = 12000 });
    var first = Dashboard();
    Require(first.ContextValue == "40%" && first.ContextRows.Any(row => row is { Label: "剩余空间", Value: "600" }) &&
      first.ContextRows.Any(row => row is { Label: "复用输入", Percent: 40 }) &&
      first.ContextRows.Any(row => row is { Label: "新输入", Percent: 60 }), "Latest request is separate from session totals");
    Require(first.SpeedValue == "40 tok/s" && first.SpeedHistory.SequenceEqual([120d, 40d]) &&
      first.SessionRows.Any(row => row is { Label: "近 2 段正文平均", Value: "66.7 tok/s" }) &&
      first.SessionRows.Any(row => row is { Label: "本轮工具用时", Value: "5 s" }) &&
      first.SessionRows.Any(row => row is { Label: "会话输入缓存命中", Percent: 90 }) &&
      first.SessionRows.Any(row => row is { Label: "会话轮次 / 完成步骤", Value: "1 / 4" }), "Weighted recent text sampling, deduplication and overlapping tool clocks");
    var recent = Dashboard("最近的桌面会话");
    Require(recent.SpeedValue == "— tok/s" && recent.ContextValue == "—" && recent.ContextPercent == null &&
      recent.SourceLabel.Contains("最近") && recent.SessionRows.Any(row => row.Value == "40 tok/s"), "Unconfirmed selection cannot populate composer values");
    Start("two");
    var waiting = Dashboard();
    Require(waiting.SpeedValue == "— tok/s" && waiting.SpeedHistory.Count == 2 &&
      !waiting.SessionRows.Any(row => row.Label is "本轮总用时" or "本轮工具用时"), "New turn resets speed and timing, retaining labelled history");
    for (int i = 1; i <= 20; i++) Item("two", i.ToString(), "AgentMessage", i * 1000, (i + 1) * 1000, i);
    Item("two", "bad", "AgentMessage", 50000, 50100, 99999999);
    var bounded = Dashboard();
    Require(bounded.SpeedHistory.Count == 14 && bounded.SpeedHistory[0] == 7 && bounded.SpeedValue == "20 tok/s", "Bounded trend and malformed speed");
    state = new();
    state.History.MarkPartial();
    Item("mid", "segment", "AgentMessage", 1200, 2200, 45);
    Require(Dashboard().SpeedValue == "45 tok/s" && Dashboard().SessionRows.Any(row => row.Label.StartsWith("已读记录")),
      "A complete measured segment is valid on a partial history");
    state = new();
    Start("older");
    Item("older", "think", "Reasoning", 1000, 3000);
    Event(state, new { type = "token_count", info = new { last_token_usage = last } });
    Event(state, new { type = "task_complete", turn_id = "older" });
    Event(state, new { type = "task_complete", turn_id = "older" });
    Require(Dashboard().SpeedValue == "50 tok/s" && Dashboard().SpeedHistory.SequenceEqual([50d]) &&
      Dashboard().SessionRows.Any(row => row.Label.Contains("含推理")), "Older client explicitly labels model output fallback and repeated completion");
    Event(state, new { type = "token_count", info = new { last_token_usage = new { input_tokens = 500, total_tokens = 550 } } });
    Require(!Dashboard().ContextRows.Any(row => row.Label is "新输入" or "复用输入"), "Missing cache split must remain unknown");
    var children = StateDatabase.SummarizeChildren([new("a", null, 100), new("b", null, -1), new("c", null, 200)]);
    var family = StatusbarDashboard.From(new(new(Total: 2000) { Children = children }, "当前会话"), new());
    Require(family.SessionRows.Any(row => row is { Label: "直属子智能体", Value: "3" }) &&
      family.SessionRows.Any(row => row.Label.Contains("已登记 2/3") && row.Value == "300") &&
      family.SessionRows.Any(row => row is { Label: "会话累计 token", Value: "2,000" }), "Direct child totals and partial coverage are independent of parent usage");
    Require(StateDatabase.SummarizeChildren(Enumerable.Repeat(new StateThreadRecord("a", null, 3), 129).ToArray())
      is { Count: 129, More: true, Tokens: null } &&
      StateDatabase.SummarizeChildren([new("a", null, long.MaxValue), new("b", null, 12)]) is { Tokens: null },
      "Bounded child lookup and saturating count validation");
    CheckVisibleSession();
  }

  private static void CheckVisibleSession()
  {
    // Tiny SQLite fixture containing three synthetic desktop threads. Two share a display name.
    const string fixture = "H4sIAAAAAAACCu3Yu07DMBQGYDtBpUVCZkEdunijSK3ERQLGtihCiIugTQVMkWkMjcilJA63DQZehzdghjfgURhJQ0q5LGFALP8nxcfnyD7KetzZ33aU5CdB6AnFl8kMoZQ0OCfvdDJGk2/iW57LNHslGisQVmDPBAAAAAAAAODf3DboZLlSoXcHShy7UvVDKewoC9p622iaBjebrW2DZ8WqY3PTODT5Xntzp9k+4lvGUY37wpNpucaVo9zRXoS9vnMhbb65axobRrvGw8B1g1hZA6H6owvBmfQjK44+n4sHtlDStpLZfHxX9qTfu05qlheNyvN1rVBuVihxfFteReduMtVbIlZBmlvZX1uL2WY41xfT2Xw45LMVwh7ZTRIAAAAAAAAA4ENLL3Vn54pEo3QhU0+X1eGyNkozyx3hyRMnjBT3ZBSJU0lrut7SftNj6UcP8qRpDVrqlpMetFTK0WNxyw8u/S9N7Kl0/r8n7IU9JAEAAAAAAAAA/kxV7+Z6SNBzHlzS5vRurieBN6h20JEAMAAA";
    var root = Directory.CreateTempSubdirectory("codex-a17-routing-");
    var db = Path.Combine(root.FullName, "state_5.sqlite");
    var sessions = root.CreateSubdirectory("sessions");
    var year = sessions.CreateSubdirectory("1970");
    var month = year.CreateSubdirectory("01");
    var day = month.CreateSubdirectory("01");
    var ids = Enumerable.Range(1, 3).Select(i => $"00000000-0000-7000-8000-{i:D12}").ToArray();
    var files = ids.Select(id => Path.Combine(day.FullName, $"rollout-test-{id}.jsonl")).ToArray();
    try
    {
      using (var compressed = new MemoryStream(Convert.FromBase64String(fixture)))
      using (var input = new GZipStream(compressed, CompressionMode.Decompress))
      using (var output = File.Create(db)) input.CopyTo(output);
      for (var i = 0; i < ids.Length; i++)
        File.WriteAllText(files[i], JsonSerializer.Serialize(new { type = "session_meta", payload = new { id = ids[i], originator = "Codex Desktop" } }) + "\n");
      var ipc = new CodexIpcActiveThreadMonitor();
      using var source = new CodexStatusbarSource(root.FullName, ipc);
      void Follow(string id, string window) => ipc.ProcessFrame(JsonSerializer.SerializeToUtf8Bytes(new {
          type = "broadcast", method = "thread-stream-following-changed", sourceClientId = window,
          @params = new { conversationId = id, hostId = "local", following = true } }));
      Follow(ids[2], "one");
      Require(source.ReadForHeader("Known") is { Source: "当前会话", Reading.Total: 100 }, "Visible unique title overrides stale IPC");
      Require(source.ReadForHeader("Same") is { Source: "当前会话", Reading.Total: 300 }, "IPC disambiguates only a matching title");
      Require(source.ReadForHeader("Other") is { Source: "等待当前会话记录", Reading.Total: null }, "Unknown visible title clears stale data");
      Follow(ids[0], "one");
      Require(source.ReadForHeader("Same") is { Source: "等待当前会话记录", Reading.Total: null }, "IPC with different title cannot select a duplicate");
      Follow(ids[1], "two");
      Require(source.ReadForHeader("Same") is { Source: "等待当前会话记录", Reading.Total: null } &&
        source.ReadForHeader(null).Source == "多个窗口正在显示会话", "Multiple routes cannot disambiguate");
    }
    finally
    {
      foreach (var file in files) File.Delete(file);
      File.Delete(db);
      foreach (var folder in new[] { day, month, year, sessions, root }) folder.Delete(false);
    }
  }

  private static void Event(RolloutStreamState state, object data) =>
    state.ObserveRecord(JsonSerializer.SerializeToUtf8Bytes(new { type = "event_msg", payload = data }));

  private static void Require(bool condition, string name)
  { if (!condition) throw new InvalidOperationException("A17 statusbar metrics: " + name); }
}
