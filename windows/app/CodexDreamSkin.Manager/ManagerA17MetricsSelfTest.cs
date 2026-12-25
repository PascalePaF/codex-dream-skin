using System.Text.Json;
using System.IO.Compression;
using CodexStatusbar;

namespace CodexDreamSkin.Manager;

internal static class ManagerA17MetricsSelfTest
{
  internal static void Run()
  {
    const string headerGroup = "flex top-[var(--app-shell-page-header-offset,0px)] me-[anchor-size(--titlebar-end-controls_inline)]";
    var group = System.Windows.Automation.ControlType.Group;
    Require(StatusbarVisibleConversation.IsTitleToolbar(System.Windows.Automation.ControlType.ToolBar, "") &&
      StatusbarVisibleConversation.IsTitleToolbar(group, headerGroup) &&
      !StatusbarVisibleConversation.IsTitleToolbar(group, "top-[var(--app-shell-page-header-offset,0px)]") &&
      !StatusbarVisibleConversation.IsTitleToolbar(group, "conversation-header-control") &&
      !StatusbarVisibleConversation.IsTitleToolbar(System.Windows.Automation.ControlType.Button, headerGroup),
      "Recognize both verified title bar layouts and exclude the separate controls.");
    var state = new RolloutStreamState();
    StatusbarDashboard Dashboard(string source = "当前会话") =>
      StatusbarDashboard.From(new(CodexStatusbarReading.From(state, null), source), new());
    void Start(string turn) => Event(state, new { type = "task_started", turn_id = turn, model_context_window = 1000 });
    void Item(string turn, string id, string type, long start, long end, long? tokens = null) =>
      Event(state, new { type = "item_completed", turn_id = turn, started_at_ms = start, completed_at_ms = end,
        content_token_count = tokens, item = new { id, type } });
    Require(Dashboard().ContextValue == "—" && Dashboard().SpeedValue == "— tok/s" && Dashboard().CachedInputValue == "—%" &&
      Dashboard().AverageSpeedValue == null && Dashboard().SpeedHistory.Count == 0, "Empty session");
    Start("one");
    var last = new { input_tokens = 300, cached_input_tokens = 120, output_tokens = 100, reasoning_output_tokens = 20, total_tokens = 400 };
    var cumulative = new { input_tokens = 7000, cached_input_tokens = 6300, output_tokens = 3000, total_tokens = 10000 };
    Event(state, new { type = "token_count", info = new { total_token_usage = cumulative, last_token_usage = last, model_context_window = 1000 } });
    Item("one", "a", "AgentMessage", 1000, 3000, 240);
    Item("one", "b", "AgentMessage", 3000, 7000, 160);
    Item("one", "b", "AgentMessage", 3000, 7000, 160);
    Item("one", "c", "CommandExecution", 7000, 9000);
    Item("one", "d", "McpToolCall", 8000, 12000);
    Event(state, new { type = "task_complete", turn_id = "one", time_to_first_token_ms = 150, duration_ms = 12000 });
    var first = Dashboard();
    var preview = StatusbarPreviewReading.From(first, StatusbarPalette.Dark);
    Require(preview is { HasMeasurement: true, Speed: "40 tok/s", Cache: "40%" } &&
      StatusbarPreviewReading.From(Dashboard("最近的桌面会话"), null) == StatusbarPreviewReading.Example,
      "Only a verified current conversation supplies the live preview.");
    var zeroCache = StatusbarPreviewReading.From(first with { HasMeasuredSpeed = false, SpeedValue = "— tok/s", CachedInputPercent = 0 }, null);
    Require(zeroCache is { HasMeasurement: true, Speed: "— tok/s", Cache: "0%", CachePercent: 0 },
      "A measured zero cache hit is live even while speed is unknown.");
    Require(first.ContextValue == "40%" && first.ContextRows.Any(row => row is { Label: "剩余空间", Value: "600" }) &&
      first.ContextRows.Any(row => row is { Label: "复用输入", Percent: 40 }) &&
      first.ContextRows.Any(row => row is { Label: "新输入", Percent: 60, Section: "占最近请求输入" }) &&
      first.CachedInputPercent == 40 && first.CachedInputValue == "40%" && first.ContextRows.Any(row => row is { Label: "最近请求输出", Value: "100" }) &&
      first.ContextRows.Any(row => row is { Label: "其中推理输出", Value: "20", Percent: 20 }),
      "Latest request, cache and reasoning have distinct denominators");
    Require(first.SpeedValue == "40 tok/s" && first.AverageSpeedValue == "66.7 tok/s" && first.SpeedHistory.SequenceEqual([120d, 40d]) &&
      first.SessionRows.Any(row => row is { Label: "近 2 段正文平均", Value: "66.7 tok/s" }) &&
      first.SessionRows.Any(row => row is { Label: "近 2 段正文最低", Value: "40 tok/s" }) &&
      first.SessionRows.Any(row => row is { Label: "近 2 段正文峰值", Value: "120 tok/s" }) &&
      first.SessionRows.Any(row => row is { Label: "本轮工具用时", Value: "5 s" }) &&
      first.SessionRows.Any(row => row is { Label: "整段会话累计", Value: "6,300 / 7,000", Percent: 90 }) &&
      first.SessionRows.Any(row => row is { Label: "会话轮次 / 完成步骤", Value: "1 / 4" }), "Weighted recent text sampling, deduplication and overlapping tool clocks");
    var recent = Dashboard("最近的桌面会话");
    Require(recent.SpeedValue == "— tok/s" && recent.CachedInputValue == "—%" && recent.ContextValue == "—" && recent.ContextPercent == null &&
      recent.SourceLabel.Contains("最近") && recent.AverageSpeedValue == null && !recent.SpeedHistory.Any() &&
      !recent.SessionRows.Any(row => row.Value == "40 tok/s"), "Unconfirmed selection cannot populate pills, charts or details");
    Start("two");
    var waiting = Dashboard();
    Require(waiting.SpeedValue == "40 tok/s" && waiting.CachedInputValue == "40%" && waiting.AverageSpeedValue == "66.7 tok/s" && waiting.SpeedHistory.Count == 2 &&
      !waiting.SessionRows.Any(row => row.Label is "本轮总用时" or "本轮工具用时"), "Same session retains a measured text rate between turns without carrying its clocks forward");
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
    Start("next-older");
    Require(Dashboard().SpeedValue == "50 tok/s" && Dashboard().AverageSpeedValue == "50 tok/s", "Older clients retain their own measured turn sample");
    Event(state, new { type = "token_count", info = new { last_token_usage = new { input_tokens = 500, total_tokens = 550 } } });
    Require(!Dashboard().ContextRows.Any(row => row.Section == "占最近请求输入") &&
      Dashboard().ContextRows.Any(row => row is { Label: "复用输入", Value: "120", Section: "最近有缓存记录的请求 · 300 输入" }),
      "An incomplete newer request does not acquire an invented cache split; the last measured sample stays labelled");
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
    CheckMalformedRecords();
    CheckReopenedRollout();
    CheckChildContextAndHistory();
    CheckRequestCache();
    CheckLatestMeasurements();
    CheckApiPricingAndRollout();
    CheckLongSessionAndResume();
    CheckModelCostDisplay();
  }

  private static void CheckMalformedRecords()
  {
    var state = new RolloutStreamState();
    state.ObserveRecord("""{"type":"event_msg","timestamp":"2026-12-24T10:00:00Z","payload":{"type":"task_started","turn_id":"one"}}"""u8.ToArray());
    state.ObserveRecord("""{"type":"event_msg","timestamp":"2026-12-24T10:00:01Z","payload":{"type":"agent_message_delta","turn_id":"one","delta":"\uD83D"}}"""u8.ToArray());
    state.ObserveRecord("""{"type":"event_msg","payload":{"type":"\uDC00"}}"""u8.ToArray());
    state.ObserveRecord("""{"type":"event_msg","payload":"""u8.ToArray());
    Require(state.VisibleText.Milliseconds == null, "Malformed text cannot start the first text clock");
    state.ObserveRecord("""{"type":"event_msg","timestamp":"2026-12-24T10:00:02Z","payload":{"type":"agent_message_delta","turn_id":"one","delta":"ok"}}"""u8.ToArray());
    Require(state.VisibleText.Milliseconds == 2000 && state.LineCount == 5 && state.MalformedCount == 3,
      "Malformed events are counted and discarded without interrupting the next measurement");

    int attempts = 0;
    var delays = new List<double>();
    CodexStatusbarRuntime.WatchAsync(
      () => ++attempts == 8 ? Task.CompletedTask : Task.FromException(new InvalidOperationException()),
      delay => { delays.Add(delay.TotalSeconds); return Task.CompletedTask; }, CancellationToken.None).GetAwaiter().GetResult();
    Require(attempts == 8 && delays.SequenceEqual([1d, 2, 4, 8, 16, 30, 30]), "A failed reader restarts with bounded backoff");
    using var stop = new CancellationTokenSource();
    CodexStatusbarRuntime.WatchAsync(() => { attempts++; return Task.FromException(new IOException()); },
      _ => { stop.Cancel(); return Task.CompletedTask; }, stop.Token).GetAwaiter().GetResult();
    Require(attempts == 9, "Disabling the status bar while waiting cancels any further restart");
  }

  private static void CheckReopenedRollout()
  {
    const int block = 4 * 1024 * 1024;
    const string id = "00000000-0000-7000-8000-000000000091";
    var file = Path.GetTempFileName();
    static string Row(string type, object payload) => JsonSerializer.Serialize(new { type, payload }) + "\n";
    static string Text(int count) => Row("event_msg", new { type = "item_completed", turn_id = "one",
      started_at_ms = 1000, completed_at_ms = 2000, content_token_count = count, item = new { type = "AgentMessage", id = $"text-{count}" } });
    static string Hit(int cached, string thread = id) => Row("token_usage_record", new { thread_id = thread,
      turn_id = "one", usage = new { input_tokens = 100, cached_input_tokens = cached, output_tokens = 10 } });
    void Gap(int bytes)
    {
      using var output = new FileStream(file, FileMode.Append, FileAccess.Write);
      output.Seek(bytes - 1, SeekOrigin.Current);
      output.WriteByte((byte)'\n');
    }
    static StatusbarDashboard Read(StatusbarRollout reader)
    {
      Require(reader.Poll(), "Expected a verified desktop rollout");
      return StatusbarDashboard.From(new(CodexStatusbarReading.From(reader.State, null), "当前会话"), new());
    }
    var header = Row("session_meta", new { id, originator = "Codex Desktop" });
    try
    {
      File.WriteAllText(file, header + Text(30) + Hit(90) + Hit(0) + Hit(80, "other"));
      Gap(block + 1024);
      var reopened = new StatusbarRollout(file, id);
      Require(Read(reopened) is { SpeedValue: "30 tok/s", CachedInputValue: "0%", SpeedHistory.Count: 1 },
        "Reopening a long desktop conversation recovers its own last text and a genuine zero cache hit");
      File.AppendAllText(file, Text(44));
      Require(Read(new(file, id)) is { SpeedValue: "44 tok/s", CachedInputValue: "0%" },
        "Backfill cannot override a newer text sample while restoring cache");
      File.WriteAllText(file, header + Text(55) + Hit(80));
      Gap(2 * block + 512);
      File.AppendAllText(file, Hit(0));
      var deep = new StatusbarRollout(file, id);
      Require(Read(deep) is { SpeedValue: "— tok/s", CachedInputValue: "0%" }, "Defer deep recovery beyond one chunk");
      var cancelled = false;
      try { deep.Poll(new CancellationToken(canceled: true)); }
      catch (OperationCanceledException) { cancelled = true; }
      Require(cancelled && deep.State.History.Snapshot().Samples.Count == 0, "Cancellation publishes no pending sample");
      Require(Read(deep) is { SpeedValue: "55 tok/s", CachedInputValue: "0%", SpeedHistory.Count: 1 },
        "A second bounded poll on an unchanged file fills speed without replacing a newer zero hit");
      File.WriteAllText(file, header + Text(60) + Hit(25));
      Gap(block - 24);
      Require(Read(new(file, id)) is { SpeedValue: "60 tok/s", CachedInputValue: "25%" },
        "A complete measurement crossing the tail boundary is recovered exactly once");
      File.WriteAllText(file, header + Text(70) + Hit(40));
      Gap(2 * block + 512);
      var interrupted = new StatusbarRollout(file, id);
      Require(Read(interrupted).SpeedValue == "— tok/s", "Defer deep recovery beyond one chunk");
      File.WriteAllText(file, header.Replace(id, "other", StringComparison.Ordinal));
      Require(!interrupted.Poll() && interrupted.State.History.Snapshot() is { Samples.Count: 0, LastMeasuredCache: null },
        "Replacement during recovery discards pending work before publishing any sample");
      File.WriteAllText(file, header + Text(32) + Hit(80));
      var warm = new StatusbarRollout(file, id);
      Require(Read(warm) is { SpeedValue: "32 tok/s", CachedInputValue: "80%" }, "Read before the large append");
      File.AppendAllText(file, Text(40) + Hit(0));
      Gap(2 * block + 512);
      Require(Read(warm) is { SpeedValue: "32 tok/s", CachedInputValue: "80%" } &&
        Read(warm) is { SpeedValue: "40 tok/s", CachedInputValue: "0%" },
        "Retain valid measurements while the gap is scanned, then promote newer records hidden within it");
    }
    finally { File.Delete(file); }
  }

  private static void CheckRequestCache()
  {
    var state = new RolloutStreamState();
    const string current = "当前会话";
    StatusbarDashboard Current() => StatusbarDashboard.From(new(CodexStatusbarReading.From(state, null), current), new());
    void Request(object usage) => Event(state, new { type = "token_count", info = new { last_token_usage = usage } });
    var all = new { total_tokens = 10000, input_tokens = 10000, cached_input_tokens = 9890, output_tokens = 0 };
    Event(state, new { type = "token_count", info = new { total_token_usage = all } });
    Require(Current().CachedInputValue == "—%", "Aggregate cache rate alone cannot populate current-request cache");
    Request(new { input_tokens = 200, cached_input_tokens = 199 });
    Require(Current() is { CachedInputValue: "99.5%", CachedInputPercent: 99.5 } &&
      new[] { Current().SessionRows, Current().ContextRows }.All(page =>
        page.Any(r => r is { Label: "整段会话累计", Value: "9,890 / 10,000", Percent: 98.9,
          Section: "输入缓存命中率 · 复用输入 / 总输入（token）" }) &&
        page.Any(r => r is { Label: "最近一次请求", Value: "199 / 200", Percent: 99.5,
          Section: "输入缓存命中率 · 复用输入 / 总输入（token）" })) &&
      Current().ContextRows.Any(r => r.Label == "复用输入" && StatusbarDashboard.FormatPercent(r.Percent) == Current().CachedInputValue),
      "Request rate and detail agree; session-wide hit rate uses a different denominator");
    Event(state, new { type = "task_started", turn_id = "next" });
    Event(state, new { type = "token_count" });
    Request(new { input_tokens = 0, cached_input_tokens = 0, output_tokens = 0 });
    Request(new { input_tokens = 10, output_tokens = 25 });
    Require(Current().CachedInputValue == "99.5%" &&
      Current().ContextRows.Any(r => r is { Label: "上次可测请求", Value: "199 / 200", Percent: 99.5 }) &&
      Current().ContextRows.Any(r => r is
      { Label: "复用输入", Value: "199", Percent: 99.5, Section: "最近有缓存记录的请求 · 200 输入" }),
      "Pending, empty and partially metered requests retain an intact previous cache sample with its own denominator");
    Request(new { input_tokens = 25, cached_input_tokens = 30 });
    Require(Current().CachedInputValue == "99.5%", "An invalid numerator cannot replace the last measurement");
    Request(new { input_tokens = 25, cached_input_tokens = 0 });
    Require(Current().CachedInputValue == "0%", "A positive input with zero cached tokens is a real zero-hit sample");
    Request(new { input_tokens = 25, cached_input_tokens = 25 });
    Require(Current().CachedInputValue == "100%", "A fully reused prompt shows 100% without padding");
    state.ObserveRecord(JsonSerializer.SerializeToUtf8Bytes(new { type = "token_usage_record", payload = new {
      thread_token_usage = new { input_tokens = 250, cached_input_tokens = 200, output_tokens = 20, total_tokens = 270 } } }));
    Event(state, new { type = "token_count", info = new { total_token_usage = all } });
    var withoutSession = StatusbarDashboard.From(new(CodexStatusbarReading.From(state, null), current), new() { Cache = false });
    Require(Current().ContextRows.Any(r => r is { Label: "整段会话累计", Value: "200 / 250", Percent: 80 }) &&
      !withoutSession.SessionRows.Any(r => r.Label == "整段会话累计") && withoutSession.CachedInputValue == "100%",
      "A delayed legacy event cannot regress the thread cache; hiding its optional row leaves request hits independent");
  }

  private static void CheckLatestMeasurements()
  {
    const string thread = "desktop-1";
    var state = new RolloutStreamState(thread);
    StatusbarDashboard Read() => StatusbarDashboard.From(new(CodexStatusbarReading.From(state, null), "当前会话"), new());
    void Start(string turn) => Event(state, new { type = "task_started", turn_id = turn });
    void Item(string id, string type, long start, long end, long? count = null) => Event(state,
      new { type = "item_completed", turn_id = "two", started_at_ms = start, completed_at_ms = end,
        content_token_count = count, item = new { id, type } });
    void Request(string id, int output, int cached, int requests, int cumulativeOutput, string owner = thread) =>
      state.ObserveRecord(JsonSerializer.SerializeToUtf8Bytes(new { type = "token_usage_record", payload = new {
        turn_id = "two", thread_id = owner, response_id = id,
        usage = new { input_tokens = 100, cached_input_tokens = cached, output_tokens = output, total_tokens = 100 + output },
        thread_token_usage = new { total_tokens = requests * 100 + cumulativeOutput, input_tokens = requests * 100,
          output_tokens = cumulativeOutput } } }));
    Start("one");
    Event(state, new { type = "item_completed", turn_id = "one", started_at_ms = 1000, completed_at_ms = 2000,
        content_token_count = 50, item = new { id = "one-text", type = "AgentMessage" } });
    Start("two");
    Require(Read().SpeedValue == "50 tok/s", "A new turn can hold this thread's latest completed text");
    Item("two-text", "AgentMessage", 3000, 4000, 60);
    Request("first", 60, 90, 1, 60);
    Require(Read() is { SpeedValue: "60 tok/s", CachedInputValue: "90%" }, "Exact text is available before any later model estimate");
    Item("two-reasoning", "Reasoning", 4000, 7000);
    Require(Read().SpeedValue == "60 tok/s", "A new interval without output counts cannot advance speed");
    Request("second", 100, 95, 2, 160);
    Require(Read() is { SpeedValue: "40 tok/s", CachedInputValue: "95%" } &&
      Read().SessionRows.Any(r => r is { Label: "本轮模型输出速度（含推理）", Value: "40 tok/s" }) &&
      Read().SpeedHistory.SequenceEqual([50d, 60d]), "A newer measured same-turn model rate supersedes the old text; the text trend stays comparable");
    Request("first", 60, 90, 1, 60);
    Event(state, new { type = "token_count", info = new { total_token_usage = new { total_tokens = 160 },
      last_token_usage = new { input_tokens = 100, cached_input_tokens = 90, output_tokens = 60 } } });
    Event(state, new { type = "token_count", info = new {
      last_token_usage = new { input_tokens = 100, cached_input_tokens = 88, output_tokens = 60 } } });
    Request("someone-else", 200, 1, 3, 360, "desktop-2");
    Require(Read() is { SpeedValue: "40 tok/s", CachedInputValue: "95%" }, "Older, duplicate, ambiguous legacy and foreign records cannot replace newer measurements");
    Item("tool", "CommandExecution", 7000, 9000);
    Request("third", 17, 0, 3, 177);
    Require(Read() is { SpeedValue: "40 tok/s", CachedInputValue: "0%" }, "Cache can update independently while tools provide no model timing");
    Item("two-text-new", "AgentMessage", 9000, 11000, 180);
    Require(Read().SpeedValue == "90 tok/s" && Read().SessionRows.Any(r => r.Label == "最近正文输出速度"),
      "A newer exact text segment takes priority again immediately");
    Start("three");
    Require(Read().SpeedValue == "90 tok/s", "Held speed is scoped to its own conversation");
    state = new("new-conversation");
    Require(Read() is { SpeedValue: "— tok/s", CachedInputValue: "—%" } &&
      Read().SessionRows.Any(r => r.Value == "等待可测的输出"), "An empty conversation cannot inherit speed or cache");
    state = new(thread);
    Item("tail", "Reasoning", 1000, 2000);
    Request("tail-usage", 50, 85, 1, 50);
    Require(Read() is { SpeedValue: "— tok/s", CachedInputValue: "85%" },
      "A tail that missed the start cannot claim a measured whole-turn speed");
    state = new(thread);
    Start("two");
    Item("reason-1", "Reasoning", 1000, 2000);
    Event(state, new { type = "token_count", info = new { total_token_usage = new { input_tokens = 100, output_tokens = 20, total_tokens = 120 },
      last_token_usage = new { input_tokens = 100, cached_input_tokens = 40, output_tokens = 20, total_tokens = 120 } } });
    Request("twin-a", 20, 40, 1, 20);
    Item("reason-2", "Reasoning", 2000, 3000);
    Request("twin-b", 20, 40, 2, 40);
    Require(state.Tps.TurnOutputTokens == 40 && Read().SpeedValue == "20 tok/s",
      "Matching carriers count once; distinct request IDs with identical token counts each count once");
  }

  private static void CheckApiPricingAndRollout()
  {
    const string sol = "gpt-6.2-sol", astra = "gpt-6.2-astra";
    var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    StatusbarCostRange? Quote(string? tier = null, string? retention = "30m", string? model = sol) =>
      StatusbarPriceCatalog.Bundled.Quote(model, tier, retention, now, 1000, 200, 100, 50);
    Require(Quote() == new StatusbarCostRange(.00217m, .00217m) && Quote("fast")?.Low == .00434m &&
      Quote("priority") == Quote("fast") && Quote("batch")?.Low == .001085m &&
      Quote(null, null) == new StatusbarCostRange(.00217m, .00242m) && Quote(model: astra)?.Low == .00868m,
      "Per-model public prices partition fresh, read and write tokens; billing retention bounds and service tiers");
    Require(Quote(model:"gpt-6-astra")?.Low == .01095m && Quote("flex",model:"gpt-6-astra")?.Low == .005475m &&
      Quote("ultrafast",model:"gpt-6.1-sol")?.Low == .01302m && Quote("ultrafast",model:"gpt-6.1-terra") == null,
      "Earlier Astra uses its own 10% cache-read price; eligible older models retain their own service tiers");
    Require(StatusbarPriceCatalog.Bundled.Quote(sol, null, null, now, 272000, 272000, 0, 1000)?.Low == .0372m &&
      StatusbarPriceCatalog.Bundled.Quote(sol, null, null, now, 272001, 272001, 0, 1000)?.Low == .0694002m &&
      Quote("ultrafast")?.Low == .00651m &&
      StatusbarPriceCatalog.Bundled.Quote(sol, "ultrafast", "30m", new(2027,3,1,8,0,0,TimeSpan.Zero),
        1000, 200, 100, 50)?.Low == .01302m &&
      Quote("flex") == null && Quote(model:"gpt-reserve") == null &&
      StatusbarPriceCatalog.Bundled.Quote(sol, null, null, now, 1000, 950, 60, 2) == null &&
      StatusbarPriceCatalog.Bundled.Quote(sol, null, null, now, 1000, 0, null, 2) == null,
      "Long context is per request, Ultrafast switches on Pacific midnight, unsupported or invalid usage has no price");
    var root = Directory.CreateTempSubdirectory("codex-a21-pricing-");
    var file = Path.Combine(root.FullName, "rollout.jsonl");
    static string Row(string type, object payload) => JsonSerializer.Serialize(new { type, payload }) + "\n";
    string Header(string provider = "openai", string id = "main") => Row("session_meta",
      new { id, originator = "Codex Desktop", source = "desktop", model_provider = provider });
    string Turn(string turn, string model) => Row("turn_context", new { turn_id = turn, model });
    string Request(string id, string turn, long total, string thread = "main", string? responseModel = null) => Row("token_usage_record", new
    {
      response_id = id, thread_id = thread, turn_id = turn, model = responseModel,
      usage = new { input_tokens = 1000, cached_input_tokens = 200, cache_write_input_tokens = 100,
        output_tokens = 50, reasoning_output_tokens = 35, total_tokens = 1050 },
      thread_token_usage = new { total_tokens = total }
    });
    try
    {
      var reader = new StatusbarCostReader(file, "main");
      var first = Request("r1", "t1", 1050);
      var missingRow = Row("token_usage_record", new { response_id = "r1", turn_id = "t1" });
      File.WriteAllText(file, Header() + Turn("t1", sol) + missingRow + missingRow);
      var pending = reader.Poll();
      File.AppendAllText(file, first + first);
      var recovered = reader.Poll();
      Require(pending is { Requests:1, Priced:0, MissingUsage:true } &&
        recovered is { Requests:1, Priced:1, MissingUsage:false, Incomplete:false, Low:.00217m } &&
        recovered.ByModel is [{ Requests:1, MissingUsage:0 }] && pending.ByModel[0].MissingUsage == 1,
        "One late measurement completes a provisional response exactly once and leaves old snapshots immutable");
      File.WriteAllText(file, Header() + Turn("t1", sol) + missingRow +
        Request("r2", "t1", 2100) + Request("r1", "t1", 1050, responseModel: astra) + first);
      Require(reader.Poll() is { Requests:2, Priced:2, MissingUsage:false, Incomplete:false, Low:.01085m, ByModel.Count:2 },
        "Late usage must reattribute its provisional model without rewinding cumulative usage");
      File.WriteAllText(file, Header() + Turn("t1", sol) + missingRow +
        Request("r1", "t1", 1050, responseModel: "unpriced") + first);
      Require(reader.Poll() is { Requests:1, Priced:0, MissingUsage:false, MissingModel:true, ByModel:[{Model:"unpriced",NoRate:1}] },
        "Unpriced usage is complete and cannot be billed by a subsequent duplicate");
      File.WriteAllText(file, Header() + Turn("t1", sol) +
        """{"type":"token_usage_record","payload":{"response_id":"r1","model":"\uD83D"}}""" + "\n" + first);
      Require(reader.Poll() is { Requests:1, Priced:1, Low:.00217m },
        "Undecodable strings cannot reserve a response ID or prevent counting its valid row");
      File.WriteAllText(file, Header() + Turn("t1", sol) + first + Row("event_msg", new { type = "token_count", info = new
        { total_token_usage = new { total_tokens = 1050 }, last_token_usage = new { total_tokens = 1050 } } }) + first +
        Turn("t2", sol) + Request("r2", "t2", 2100, responseModel: astra) + Request("foreign", "t1", 8500, "other"));
      var mixed = reader.Poll();
      Require(mixed is { Requests: 2, Priced: 2, Low: .01085m, High: .0121m, AssumedStandard:true,
        CaughtUp: true, Incomplete:false } && mixed.ByModel.SequenceEqual([
          new(astra, 1, .00868m, .00968m), new(sol, 1, .00217m, .00242m)]) && reader.Poll() == mixed,
        "Each deduplicated request contributes to the response model, falling back to its own turn model");
      var tail = Request("r3", "missing-turn", 3150);
      File.AppendAllText(file, tail[..^2]);
      Require(reader.Poll().Requests == 2, "Incomplete appended JSON cannot create a charged request");
      File.AppendAllText(file, tail[^2..]);
      var partial = reader.Poll();
      var dashboard = StatusbarDashboard.From(new(new(Total:3150) { ApiCost = partial }, "当前会话"), new());
      Require(partial is { Requests: 3, Priced:2, MissingModel: true } && partial.Low == mixed.Low &&
        dashboard.SessionRows.Any(r => r is { Label: "API 参考费用", Value:"0.01085–0.0121 美元", Section:"费用估算" }) &&
        dashboard.SessionRows.Any(r => r.Label == "已核算 / 已读" && r.Value.Contains("2 / 3")) &&
        dashboard.SessionRows.Count(r => r.Section == "按模型明细" && !r.IsModelTotal) == 3 &&
        dashboard.SessionRows.Any(r => r is { Label: "未知模型", RequestCountText: "1 次", Value: "未定价" }) &&
        dashboard.SessionRows.Single(r => r.IsModelTotal) is { RequestCountText: "3 次", Value: "0.01085–0.0121 美元" } &&
        !StatusbarDashboard.From(new(new(){ ApiCost = partial }, "等待当前会话记录"), new()).SessionRows.Any(r => r.Value.Contains("美元")),
        "Unknown models stay unpriced, partial coverage remains visible and costs cannot cross an unconfirmed chat");
      File.AppendAllText(file, Request("r4", "t1", 4200) + Request("r4", "t1", 4200, responseModel: astra));
      var later = reader.Poll();
      Require(later is { Requests:4, Priced:3, Low:.01302m, High:.01452m } &&
        later.ByModel.SequenceEqual([new(astra, 1, .00868m, .00968m), new(sol, 2, .00434m, .00484m),
          new("未知模型", 1, 0, 0, NoRate:1)]) &&
        mixed.Priced == 2, "Duplicate IDs cannot enter two model subtotals; earlier published snapshots are immutable");
      File.WriteAllText(file, Header() + Turn("t1", "unlisted-model") + first);
      var replacement = reader.Poll();
      var missing = new List<StatusbarDetailRow>(); replacement.AddRows(missing);
      Require(replacement is { Requests:1, Priced:0, MissingModel:true, ByModel.Count:1 } &&
        missing.All(r => !r.Value.Contains("美元")) &&
        missing.Any(r => r is { Label:"unlisted-model", RequestCountText:"1 次", Value:"未定价" }) &&
        missing.Single(r => r.IsModelTotal) is { RequestCountText:"1 次", Value:"未定价" },
        "A replaced file clears old charges but keeps the new model count without implying a zero price");
      var unlisted = Request("r-new", "t1", 2100, responseModel: "gpt-unknown-unlisted");
      // An updated rate must reprice already-read rows even with no new log bytes.
      File.WriteAllText(file, Header() + Turn("t1", "gpt-6.3-astra") + first);
      var originalPrice = reader.ReadForDisplay();
      var revised = StatusbarPriceCatalog.Parse(StatusbarPriceCatalog.Snapshot.Replace(
        "| gpt-6.3-astra | $8.00 |", "| gpt-6.3-astra | $9.00 |", StringComparison.Ordinal));
      Require(originalPrice is { Priced:1, Low:.00868m, High:.00968m } &&
        reader.ReadForDisplay(revised) is { Requests:1, Priced:1, Low:.00938m, High:.01038m } &&
        reader.ReadForDisplay(StatusbarPriceCatalog.Bundled) is { Priced:1, Low:.00868m, High:.00968m },
        "A confirmed new price replaces the previous subtotal for unchanged history without double-counting");
      File.WriteAllText(file, Header() + Turn("t1", sol) + first + unlisted + unlisted +
        Turn("t2", "gpt-unknown-unlisted") + Request("r-new-2", "t2", 3150) +
        Row("token_usage_record", new { response_id = "no-usage", turn_id = "t1" }) +
        Request("outside", "t2", 4200, "another"));
      var coverage = reader.Poll();
      var details = new List<StatusbarDetailRow>();
      coverage.AddRows(details);
      Require(coverage is { Requests:4, Priced:1, MissingModel:true, MissingUsage:true } &&
        coverage.ByModel.Sum(m => m.Requests) == coverage.Requests &&
        details.Single(r => r.Label == "gpt-unknown-unlisted") is { RequestCountText:"2 次", Value:"未定价" } &&
        details.Single(r => r.Label == sol) is { RequestCountText:"2 次", Value:"0.00217–0.00242 美元（部分）" } &&
        details.Single(r => r.IsModelTotal) is { RequestCountText:"4 次", Value:"0.00217–0.00242 美元" },
        "Unpriced responses, partially measured models, duplicates and unrelated requests reconcile with the total");
      File.WriteAllText(file, Header("different-provider") + Turn("t1", sol) + first);
      Require(new StatusbarCostReader(file, "main").Poll() is { Priced:0, MissingModel:true, ByModel: [{ Requests: 1, NoRate: 1 }] },
        "A matching model alias at a different provider does not acquire an OpenAI charge");
      File.WriteAllText(file, Header() + Turn("t1", sol) + first +
        Row("turn_context", new { turn_id = "unsupported", model = sol, service_tier = "unknown-tier" }) +
        Request("r-other-tier", "unsupported", 2100));
      var tiers = reader.Poll();
      var tierRows = new List<StatusbarDetailRow>();
      tiers.AddRows(tierRows);
      Require(tiers is { Requests:2, Priced:1, ByModel:[{ Requests:2, NoRate:1 }] } &&
        tierRows.Single(r => r.Label == sol) is { RequestCountText:"2 次", Value:"0.00217–0.00242 美元（部分）" } &&
        tierRows.Single(r => r.IsModelTotal).Value == "0.00217–0.00242 美元",
        "Different price coverage for the same model produces a single row with a partial subtotal");
      File.WriteAllText(file, Header() + Request("odd", "unknown", 1050, responseModel:"unsafe\nlabel") +
        string.Concat(Enumerable.Range(1, 70).Select(i => Request($"unique-{i}", "unknown", 1050 * (i + 1), responseModel:$"model-{i}"))));
      var bounded = reader.Poll();
      Require(bounded is { Requests:71, Priced:0, ByModel.Count:65 } &&
        bounded.ByModel.Any(m => m.Model == "未知模型") && bounded.ByModel.Any(m => m.Model == "其他模型") &&
        bounded.ByModel.Sum(m => m.Requests) == 71, "Untrusted model names and excess rows stay bounded without losing requests");
      File.WriteAllText(file, Header(id:"other") + Turn("t1", astra) + first);
      Require(reader.Poll().Requests == 0, "A replaced file is reverified on its own handle before any charging");
      var original = Header() + Turn("t1", sol) + first;
      var originalStamp = DateTime.UtcNow.AddMinutes(-2);
      File.WriteAllText(file, original);
      File.SetLastWriteTimeUtc(file, originalStamp);
      Require(reader.Poll().Priced == 1, "An eligible replacement can be priced again");
      originalStamp = File.GetLastWriteTimeUtc(file);
      var foreign = Header(id:"else") + Turn("t1", sol) + first;
      Require(foreign.Length == original.Length, "Same-length replacement fixture");
      File.WriteAllText(file, foreign);
      File.SetLastWriteTimeUtc(file, originalStamp);
      Require(reader.Poll().Requests == 0 && reader.Poll().Requests == 0,
        "A same-size foreign rewrite with unchanged timestamps cannot retain a previous subtotal");
      File.WriteAllText(file, original);
      File.SetLastWriteTimeUtc(file, originalStamp);
      Require(reader.Poll().Priced == 1, "A same-size restoration is also recognized");
      File.WriteAllText(file, foreign + Request("extra", "t1", 2100));
      File.SetLastWriteTimeUtc(file, originalStamp);
      Require(reader.Poll().Requests == 0, "A longer foreign rewrite cannot masquerade as an append");
      File.WriteAllText(file, Header() + Turn("t1", sol) + first + new string(' ', 4 * 1024 * 1024 + 128) + "\n" +
        Request("r4", "t1", 2100));
      var paced = new StatusbarCostReader(file, "main");
      try
      {
        Require(paced.ReadForDisplay() is { CaughtUp:false, Priced:1 }, "Large histories return the first subtotal immediately");
        paced.Pause();
        Require(SpinWait.SpinUntil(() => paced.ReadForDisplay() is { CaughtUp:true, Priced:2 }, 3000),
          "An interrupted paced read resumes on the same ledger without duplication");
      }
      finally { paced.Pause(); }
    }
    finally { root.Delete(true); }
  }

  private static void CheckLongSessionAndResume()
  {
    var root = Directory.CreateTempSubdirectory("dreamskin-long-cost-");
    var file = Path.Combine(root.FullName, "rollout.jsonl");
    const string header = """{"type":"session_meta","payload":{"id":"main","originator":"Codex Desktop"}}""";
    const string usage = """{"type":"token_usage_record","payload":{"response_id":"#","model":"gpt-6.3-astra","usage":{"input_tokens":1,"cached_input_tokens":0,"cache_write_input_tokens":0,"output_tokens":1}}}""";
    var reader = new StatusbarCostReader(file, "main");
    StatusbarApiCost All()
    {
      for (int i = 0; i < 20; i++)
        if (reader.Poll() is { CaughtUp: true } result) return result;
      throw new InvalidOperationException("Long ledger did not advance across bounded reads.");
    }
    try
    {
      using (var writer = new StreamWriter(file))
      {
        writer.WriteLine(header);
        for (int i = 1; i <= 32768; i++) writer.WriteLine(usage.Replace("#", i.ToString()));
      }
      var first = All();
      Require(first is { Priced: 32768, RequestLimitReached: false }, "Old ledger boundary still exact.");
      long now = 0;
      var cache = new StatusbarReaderCache { Now = () => now };
      cache.Hide(reader);
      now += StatusbarReaderCache.KeepMilliseconds - 1;
      var reopened = cache.Open("main", file);
      Require(reopened.Item1?.Accepted == false && ReferenceEquals(reader, reopened.Item2) &&
        ReferenceEquals(first, reopened.Item2!.ReadForDisplay()),
        "Restore holds just the cost cursor, rechecks the file and does not scan unchanged history again.");

      cache.Hide(reader);
      var changed = usage.Replace("gpt-6.3-astra", "gpt-6.2-sol");
      File.AppendAllText(file, changed.Replace("#", "1") + "\n" + changed.Replace("#", "32769") + "\n");
      var next = cache.Open("main", file).Item2!;
      Require(ReferenceEquals(reader, next) && next.ReadForDisplay() is { Priced: 32769, Requests: 32769,
        CaughtUp: true, RequestLimitReached: false } cost && cost.Low == 32768 * .000048m + .000012m &&
        cost.ByModel.Single(m => m.Model == "gpt-6.2-sol").Requests == 1,
        "A late duplicate stays deduplicated and the first later model contributes to the total immediately.");

      // Fill the remaining capacity using compact unmetered records. The
      // very last key counts, and a repeat at capacity is not an overflow.
      using (var writer = new StreamWriter(file, append: true))
      {
        for (int i = 32770; i <= StatusbarCostReader.MaxRequests; i++)
          writer.WriteLine("{\"type\":\"token_usage_record\",\"payload\":{\"response_id\":\"" + i + "\"}}");
        // Replay old IDs, including entries on both sides of a page
        // boundary, in reverse order after reaching capacity.
        foreach (var index in new[] { StatusbarCostReader.MaxRequests, 196608, 32769, 32768, 8193, 1025, 1024, 1 })
          writer.WriteLine(usage.Replace("#", index.ToString()));
      }
      Require(All() is { Requests: StatusbarCostReader.MaxRequests, Priced:32771, RequestLimitReached: false },
        "At capacity the two incomplete records can be completed once, while old full duplicates stay ignored.");
      File.AppendAllText(file, usage.Replace("#", "overflow") + "\n");
      var limited = All();
      var rows = new List<StatusbarDetailRow>();
      limited.AddRows(rows);
      Require(limited is { Requests: StatusbarCostReader.MaxRequests, Priced: 32771, RequestLimitReached: true } &&
        rows.Any(r => r.Label == "计费统计上限" && r.Value == FormattableString.Invariant($"仅计前 {limited.Requests:N0} 个去重请求")) &&
        rows.Single(r => r.IsModelTotal).Label == "已读合计", "A hard limit visibly states the exact coverage.");

      cache.Hide(reader);
      now += StatusbarReaderCache.KeepMilliseconds;
      Require(!ReferenceEquals(reader, cache.Open("main", file).Item2), "A hidden ledger expires.");
      cache.Hide(reader);
      Require(!ReferenceEquals(reader, cache.Open("other", file).Item2), "A different conversation cannot inherit a ledger.");
      cache.Hide(reader);
      Require(!ReferenceEquals(reader, cache.Open("main", file + ".replaced").Item2), "A different path cannot inherit a ledger.");
      cache.Hide(reader);
      cache.Clear();
      Require(!ReferenceEquals(reader, cache.Open("main", file).Item2), "Disabling removes the retained cursor.");
      cache.Hide(reader);
      // A new recording can reuse a response ID from the previous recording.
      File.WriteAllText(file, header + "\n" + usage.Replace("#", "1024") + "\n");
      Require(cache.Open("main", file).Item2!.ReadForDisplay() is { Priced: 1, Requests: 1, RequestLimitReached: false },
        "A replacement resets all covered requests, prices and any previous overflow warning.");
    }
    finally { reader.Pause(); File.Delete(file); root.Delete(false); }
  }

  private static void CheckModelCostDisplay()
  {
    static List<StatusbarDetailRow> Rows(params StatusbarModelCost[] models)
    {
      var result = new List<StatusbarDetailRow>();
      new StatusbarApiCost(models.Sum(m => m.Requests), models, true, false, true, false, false, false).AddRows(result);
      return result;
    }
    var amounts = Rows(new("model-a", 1203, 212.376676m, 212.376676m), new("model-b", 12, 104.7456816m, 104.7456816m));
    Require(amounts.Single(r => r.Label == "API 参考费用") is { Value:"317.12 美元", Section:"费用估算" } &&
      amounts.Single(r => r.Label == "model-a") is { Value:"212.3767 美元", RequestCountText:"1,203 次", Section:"按模型明细" } &&
      amounts.Single(r => r.Label == "model-b") is { Value:"104.7457 美元", RequestCountText:"12 次" },
      "A one-cent sum-of-rounded-subtotals discrepancy increases row precision without altering any charge");
    var ordinary = Rows(new("model-a", 2, 1000.1234m, 1000.1234m), new("model-b", 3, 72.3401m, 72.3401m));
    Require(ordinary.Single(r => r.Label == "API 参考费用").Value == "1,072.46 美元" &&
      ordinary.Single(r => r.Label == "model-a").Value == "1,000.12 美元" &&
      ordinary.Single(r => r.Label == "model-b").Value == "72.34 美元", "Ordinary totals and model rows use cents and digit grouping");
    var partial = Rows(new("gpt-6-astra", 2000, 401.81m, 401.81m), new("gpt-6.2-astra", 3400, 312.10m, 312.10m),
      new("gpt-unknown-unlisted", 700, 0, 0, NoRate:700));
    Require(partial.Single(r => r.IsModelTotal) is { Label:"合计", RequestCountText:"6,100 次", Value:"713.91 美元" } &&
      partial.Single(r => r.Label == "gpt-unknown-unlisted") is { RequestCountText:"700 次", Value:"未定价" } &&
      partial.Any(r => r.Label == "已核算 / 已读" && r.Value.Contains("5,400 / 6,100")) &&
      partial.Any(r => r.Label == "未计入小计" && r.Value.Contains("700 次")),
      "The summary counts every request and sums only verified charges");
    Require(Rows(new StatusbarModelCost("model-a", 1, 0, 0)).First().Value == "0.00 美元" &&
      Rows(new StatusbarModelCost("model-a", 1, .000000025m, .000000025m)).First().Value == "0.00000003 美元" &&
      Rows(new StatusbarModelCost("model-a", 1, .000000025m, .00000003m)).First().Value == "0.00000002–0.00000003 美元" &&
      Rows(new StatusbarModelCost("model-a", 1, 1.000001m, 1.000002m)).First().Value == "1.000001–1.000002 美元",
      "Free requests, sub-cent charges and uncertain bounds remain distinguishable in dollars");
  }

  private static void CheckChildContextAndHistory()
  {
    const string parent = "00000000-0000-7000-8000-000000000091";
    const string child = "00000000-0000-7000-8000-000000000092";
    const string other = "00000000-0000-7000-8000-000000000093";
    var root = Directory.CreateTempSubdirectory("codex-a19-child-context-");
    var childFile = Path.Combine(root.FullName, $"rollout-test-{child}.jsonl");
    var parentFile = Path.Combine(root.FullName, $"rollout-test-{parent}.jsonl");
    static string Row(string type, object payload) => JsonSerializer.Serialize(new { type, payload }) + "\n";
    var header = Row("session_meta", new { id = child, originator = "Codex Desktop",
      source = new { subagent = new { thread_spawn = new { parent_thread_id = parent } } },
      base_instructions = new string('x', 16 * 1024) });
    var usage = Row("event_msg", new { type = "token_count", info = new { model_context_window = 1000,
      total_token_usage = new { total_tokens = 45000 }, last_token_usage = new { total_tokens = 200 } } });
    var unknown = Row("event_msg", new { type = "token_count", info = new { model_context_window = 1000,
      total_token_usage = new { total_tokens = 45000 } } });
    var record = new StateThreadRecord(child, childFile, 45000);
    try
    {
      File.WriteAllText(childFile, header + usage);
      var inspector = new StatusbarChildContextReader([root.FullName]);
      var exact = inspector.Read(parent, record, 2);
      Require(exact is { Label: "子智能体 2", Used: 200, Capacity: 1000, Percent: 20 } &&
        inspector.Read(other, record, 1).Used == null, "Nested parent identity, missing nickname and child window denominator");
      File.WriteAllText(childFile, Row("session_meta", new { id = child, parent_thread_id = other, thread_source = "subagent",
        originator = "Codex Desktop", source = new { subagent = new { thread_spawn = new { parent_thread_id = parent } } } }) + usage);
      Require(inspector.Read(parent, record, 2).Used == null, "Inconsistent child provenance is rejected");
      File.WriteAllText(childFile, header + unknown);
      Require(inspector.Read(parent, record, 2).Used == null, "Cumulative child usage alone cannot supply context");
      File.WriteAllText(childFile, header + usage + new string(' ', 150 * 1024) + "\n");
      Require(inspector.Read(parent, record, 2).Used == null, "Child lookup limits historical I/O");
      File.AppendAllText(childFile, usage);
      Require(inspector.Read(parent, record, 2).Used == 200, "Changed child tail can acquire a fresh window");
      var current = StatusbarDashboard.From(new(new(Total: 1000) { Children = new(1, 1, 45000, false) { Contexts = [exact] } }, "当前会话"), new());
      Require(current.ContextRows.Any(row => row is { Section: "直属子智能体", Value: "200 / 1,000", Percent: 20 }),
        "Child row has its own occupied window rather than its parent's context or historical total");
      var subset = StatusbarDashboard.From(new(new() { Children = new(18, 18, 45000, false)
        { Contexts = Enumerable.Repeat(exact, 5).ToArray() } }, "当前会话"), new());
      Require(subset.ContextRows.Count(row => row.Section == "直属子智能体 · 5 / 18") == 5,
        "Visible child section labels distinguish the five shown from the full family");

      var parentHeader = Row("session_meta", new { id = parent, originator = "Codex Desktop" });
      var message = Row("event_msg", new { type = "item_completed", turn_id = "one", started_at_ms = 1000,
        completed_at_ms = 3000, content_token_count = 60, item = new { type = "AgentMessage", id = "message" } });
      File.WriteAllText(parentFile, parentHeader + message);
      var stream = new StatusbarRollout(parentFile, parent);
      Require(stream.Poll(), "Accept parent for speed recovery");
      var accepted = stream.State;
      var records = accepted.LineCount;
      Require(stream.Poll() && accepted == stream.State && accepted.LineCount == records,
        "An idle poll retains its cursor without decoding the tail again");
      var request = Row("event_msg", new { type = "token_count",
        info = new { last_token_usage = new { input_tokens = 200, cached_input_tokens = 198 } } });
      File.AppendAllText(parentFile, request[..12]);
      Require(stream.Poll() && accepted.LineCount == records, "An incomplete append leaves metrics intact");
      File.AppendAllText(parentFile, request[12..]);
      Require(stream.Poll() && accepted == stream.State && accepted.LineCount == records + 1 &&
        accepted.History.Snapshot().LastMeasuredCache?.Percent == 99, "Only the finished appended line updates the cache");
      File.AppendAllText(parentFile, new string(' ', 4 * 1024 * 1024 + 1) + "\n" +
        Row("event_msg", new { type = "task_started", turn_id = "two" }));
      Require(stream.Poll() && stream.State.History.Snapshot().Samples is [{ Tokens: 60, DurationMs: 2000 }],
        "Retain the last recorded speed when a large append advances past the read budget");
      File.WriteAllText(parentFile, parentHeader);
      Require(stream.Poll() && stream.State.History.Snapshot().Samples.Count == 0,
        "Truncating the rollout cannot resurrect obsolete speed observations");
      File.WriteAllText(parentFile, parentHeader + message + request);
      Require(stream.Poll() && stream.State.History.Snapshot().LastMeasuredCache?.Percent == 99,
        "Ordinary append remains usable after truncation");
      var written = File.GetLastWriteTimeUtc(parentFile);
      var replacement = (parentHeader + message + request).Replace(parent, child, StringComparison.Ordinal);
      File.WriteAllText(parentFile, replacement);
      File.SetLastWriteTimeUtc(parentFile, written);
      Require(!stream.Poll() && stream.State.History.Snapshot() is { Samples.Count: 0, LastMeasuredCache: null },
        "Same size and timestamps with another desktop header must invalidate the reader");
      File.WriteAllText(parentFile, parentHeader + message + request);
      Require(stream.Poll(), "A verified original session can be reopened after replacement");
      File.WriteAllText(parentFile, replacement + new string(' ', 4 * 1024 * 1024 + 1) + "\n");
      Require(!stream.Poll() && stream.State.History.Snapshot() is { Samples.Count: 0, LastMeasuredCache: null },
        "Larger replacement is not an append and must not retain an earlier conversation's data");
      File.Delete(parentFile);
      Require(!stream.Poll() && !stream.Accepted, "A missing file clears verified metrics");
    }
    finally { File.Delete(childFile); File.Delete(parentFile); root.Delete(false); }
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
      File.AppendAllText(files[0], JsonSerializer.Serialize(new { type = "event_msg", payload = new {
        type = "item_completed", turn_id = "one", started_at_ms = 1000, completed_at_ms = 3000,
        content_token_count = 60, item = new { type = "AgentMessage", id = "text" } } }) + "\n");
      File.AppendAllText(files[0], JsonSerializer.Serialize(new { type = "event_msg", payload = new {
        type = "token_count", info = new { last_token_usage = new { input_tokens = 200, cached_input_tokens = 199 } } } }) + "\n");
      var ipc = new CodexIpcActiveThreadMonitor();
      using var source = new CodexStatusbarSource(root.FullName, ipc);
      void Follow(string id, string window) => ipc.ProcessFrame(JsonSerializer.SerializeToUtf8Bytes(new {
          type = "broadcast", method = "thread-stream-following-changed", sourceClientId = window,
          @params = new { conversationId = id, hostId = "local", following = true } }));
      Follow(ids[2], "one");
      Require(source.ReadForHeader(null) is { Source: "等待当前会话记录", Reading.Total: null },
        "Untitled composer cannot reuse an old single-window route");
      Require(source.ReadForHeader("Known") is { Source: "当前会话", Reading.Total: 100 }, "Visible unique title overrides stale IPC");
      Require(StatusbarDashboard.From(source.ReadForHeader("Known"), new()) is { SpeedValue: "30 tok/s", CachedInputValue: "99.5%",
        AverageSpeedValue: "30 tok/s", SpeedHistory.Count: 1 }, "Chosen conversation has its own verified speed");
      Require(StatusbarDashboard.From(source.ReadForHeader(null), new()) is { SpeedValue: "— tok/s", CachedInputValue: "—%" },
        "A temporarily unidentified page hides both readings");
      File.AppendAllText(files[0], new string(' ', 4 * 1024 * 1024 + 1) + "\n");
      Require(StatusbarDashboard.From(source.ReadForHeader("Known"), new()) is { SpeedValue: "30 tok/s", CachedInputValue: "99.5%" },
        "Recovering the same conversation keeps its last real measurements even after a large intervening append");
      var measured = source.ReadForHeader("Known");
      Require(measured.ConfirmedThreadId == ids[0] && !measured.TemporarilyUnavailable, "A verified reading carries its actual UUID");
      using (var writer = new FileStream(files[0], FileMode.Open, FileAccess.ReadWrite, FileShare.None))
      {
        writer.Position = writer.Length;
        writer.WriteByte((byte)'\n');
        writer.Flush(true);
        var locked = source.ReadForHeader("Known");
        Require(locked.TemporarilyUnavailable && locked.ConfirmedThreadId == measured.ConfirmedThreadId &&
          locked.Reading.History == null, "Only an actual lock on the same confirmed rollout may hold the previous presentation");
        Require(source.ReadForHeader("Known") == locked, "A continuing lock preserves the same verified identity on retry");
        StatusbarDashboard Merge(StatusbarSample next) =>
          StatusbarDashboard.From(CodexStatusbarRuntime.MergeReading(measured, next), new());
        Require(Merge(locked) is { SpeedValue: "30 tok/s", CachedInputValue: "99.5%" },
          "The final dashboard displays both measured numbers while the same confirmed rollout is locked");
        Require(Merge(locked with { ConfirmedThreadId = ids[2] }) is { SpeedValue: "— tok/s", CachedInputValue: "—%" } &&
          Merge(locked with { ConfirmedThreadId = null }) is { SpeedValue: "— tok/s", CachedInputValue: "—%" } &&
          Merge(new(new(), "当前会话") { ConfirmedThreadId = ids[0] }) is { SpeedValue: "— tok/s", CachedInputValue: "—%" },
          "Another UUID, an unidentified failure and a genuinely empty same-UUID result cannot borrow either number");
        var different = source.ReadForHeader("Same");
        Require(!different.TemporarilyUnavailable && different.ConfirmedThreadId == ids[2] &&
          StatusbarDashboard.From(different, new()).CachedInputValue == "—%", "Switching to an empty thread never borrows the locked reading");
        var firstReadLocked = source.ReadForHeader("Known");
        Require(!firstReadLocked.TemporarilyUnavailable && firstReadLocked.ConfirmedThreadId == null,
          "A locked first read after changing threads cannot claim presentation continuity");
      }
      Require(source.ReadForHeader("Known").ConfirmedThreadId == ids[0], "Releasing the lock restores normal sampling");
      Require(source.ReadForHeader("Same") is { Source: "当前会话", Reading.Total: 300 }, "IPC disambiguates only a matching title");
      Require(StatusbarDashboard.From(source.ReadForHeader("Same"), new()) is { SpeedValue: "— tok/s", CachedInputValue: "—%",
        AverageSpeedValue: null, SpeedHistory.Count: 0 }, "Switching to a verified empty thread clears the previous speed, average and trend");
      Require(StatusbarDashboard.From(source.ReadForHeader("Known"), new()) is { SpeedValue: "30 tok/s", CachedInputValue: "99.5%" },
        "Returning from another thread reopens and recovers both measurements outside the tail");
      Require(source.ReadForHeader("Other") is { Source: "等待当前会话记录", Reading.Total: null }, "Unknown visible title clears stale data");
      Follow(ids[0], "one");
      Require(source.ReadForHeader("Same") is { Source: "等待当前会话记录", Reading.Total: null }, "IPC with different title cannot select a duplicate");
      Follow(ids[1], "two");
      Require(source.ReadForHeader("Same") is { Source: "等待当前会话记录", Reading.Total: null } &&
        source.ReadForHeader(null).Source == "多个窗口正在显示会话", "Multiple routes cannot disambiguate");
      // Verify that the file tests below actually reach the reader, rather than
      // passing because the unresolved window pair had already cleared the UI.
      ipc.ProcessFrame(JsonSerializer.SerializeToUtf8Bytes(new {
        type = "broadcast", method = "thread-stream-following-changed", sourceClientId = "two",
        @params = new { conversationId = ids[1], hostId = "local", following = false } }));
      Require(source.ReadForHeader("Known").ConfirmedThreadId == ids[0], "Closing the second route must restore the verified reader.");
      File.WriteAllText(files[0], JsonSerializer.Serialize(new { type = "session_meta",
        payload = new { id = ids[1], originator = "Codex Desktop" } }) + "\n");
      var mismatched = source.ReadForHeader("Known");
      Require(!mismatched.TemporarilyUnavailable && mismatched.ConfirmedThreadId == null && mismatched.Reading.History == null,
        "A replaced file with a different thread header clears the readings");
      File.Delete(files[0]);
      var missing = source.ReadForHeader("Known");
      Require(!missing.TemporarilyUnavailable && missing.ConfirmedThreadId == null && missing.Reading.History == null,
        "A genuinely missing file is not treated as a retryable sharing violation");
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
