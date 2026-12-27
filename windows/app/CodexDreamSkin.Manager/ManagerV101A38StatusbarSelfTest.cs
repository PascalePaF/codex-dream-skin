using System.Text.Json;
using CodexStatusbar;

namespace CodexDreamSkin.Manager;

internal static class ManagerV101A38StatusbarSelfTest
{
  internal static void Run()
  {
    var state = new RolloutStreamState();
    void Put(string type, object payload) => state.ObserveRecord(JsonSerializer.SerializeToUtf8Bytes(new { type, payload }));
    void Start() => Put("event_msg", new { type = "task_started", turn_id = "one", model_context_window = 1000 });
    void Reason(int step) => Put("event_msg", new { type = "item_completed", turn_id = "one",
      started_at_ms = step * 1000, completed_at_ms = (step + 1) * 1000, item = new { type = "Reasoning", id = $"r{step}" } });
    void Legacy(int n, int hits, int aggregate) => Put("event_msg", new { type = "token_count", info = new {
      total_token_usage = new { input_tokens = n * 100, cached_input_tokens = aggregate, output_tokens = n * 20, total_tokens = n * 120 },
      last_token_usage = new { input_tokens = 100, cached_input_tokens = hits, output_tokens = 20, total_tokens = 120 } } });
    void Explicit(int n, int hits, int? aggregate) => Put("token_usage_record", new { turn_id = "one", response_id = $"response{n}",
      thread_token_usage = new { input_tokens = n * 100, cached_input_tokens = aggregate, output_tokens = n * 20, total_tokens = n * 120 },
      usage = new { input_tokens = 100, cached_input_tokens = hits, output_tokens = 20 } });
    StatusbarSample Sample() => new(CodexStatusbarReading.From(state, null), "当前会话") { ConfirmedThreadId = "fixture" };
    StatusbarDashboard Read() => StatusbarDashboard.From(Sample(), new());

    Start();
    Reason(1);
    Legacy(1, 90, 90);
    Explicit(1, 90, 90);
    Require(state.Tps.TurnOutputTokens == 20 && Sample().Reading.Used == 120 && Read().SpeedValue == "20 tok/s",
      "One response reported twice with different optional fields counts once");
    Reason(2);
    Legacy(2, 90, 180);
    Reason(3);
    Explicit(3, 90, 270);
    Require(state.Tps.TurnOutputTokens == 60 && Read().SpeedValue == "20 tok/s" &&
      Read().ReadoutSummary.Contains("含推理"), "Identical counts with increasing totals are distinct requests");
    Reason(4);
    Legacy(5, 0, 300);
    Legacy(4, 95, 365);
    Explicit(4, 95, 365);
    Require(Sample().Reading is { Total: 600, Cache: 60, SessionInput: 500, CachedInput: 300 } &&
      Read().CachedInputValue == "0%" && Read().ReadoutSummary.Contains("0%"),
      "Neither delayed carrier may regress a newer zero or the independent cumulative fraction");
    Explicit(6, 45, null);
    Require(Sample().Reading is { Total: 720, Cache: null, CachedInput: null } && Read().CachedInputValue == "45%",
      "A new thread snapshot without a cache split cannot reuse an older numerator");
    Put("token_usage_record", new { usage = new { total_tokens = 140 } });
    Explicit(5, 0, 300);
    Require(Sample().Reading.Used == 140 && Read().ReadoutSummary.Contains("上次可测请求") &&
      Read().ContextRows.Any(row => row is { Label: "上次可测请求", Percent: 45 }),
      "A request with only total usage updates context and keeps the earlier pair labelled");

    state = new();
    Start();
    Reason(1);
    Legacy(2, 60, 120);
    Reason(2);
    Legacy(2, 60, 120);
    Legacy(1, 20, 20);
    Require(Read() is { SpeedValue: "20 tok/s", CachedInputValue: "60%" } && Sample().Reading.Total == 240,
      "Replayed legacy counts cannot supply a new measurement after another interval");

    state = new();
    Start();
    Reason(1);
    Put("event_msg", new { type = "item_completed", turn_id = "one", completed_at_ms = 3000,
      item = new { type = "Reasoning", id = "missing-start" } });
    Put("token_usage_record", new { turn_id = "one", usage = new { input_tokens = 100, output_tokens = 50 },
      thread_token_usage = new { input_tokens = 100, output_tokens = 50 } });
    Put("event_msg", new { type = "task_complete", turn_id = "one" });
    Require(Read() is { SpeedValue: "— tok/s", CachedInputValue: "—%" } &&
      Read().ReadoutSummary.Contains("生成用时") && Read().ReadoutSummary.Contains("复用量") &&
      Sample().Reading.Total == null && CodexStatusbarReading.From(state, 150).Total == 150,
      "Missing clocks, totals and cache counts remain unknown unless independently measured");
    Put("event_msg", new { type = "item_completed", turn_id = "two", started_at_ms = 1000, completed_at_ms = 61000,
      content_token_count = 1, item = new { type = "AgentMessage", id = "tiny" } });
    Require(Read().SpeedValue == "<0.1 tok/s" && Read().ReadoutSummary.Contains("正文") &&
      StatusbarDashboard.FormatPercent(.01) == "<0.1%" && StatusbarDashboard.FormatPercent(99.99) == ">99.9%" &&
      StatusbarDashboard.FormatPercent(0) == "0%" && StatusbarDashboard.FormatPercent(100) == "100%",
      "A small positive rate and a partial cache hit cannot round to an endpoint");

    var locked = new StatusbarSample(new(), "会话记录暂不可用") { ConfirmedThreadId = "fixture", TemporarilyUnavailable = true };
    var held = CodexStatusbarRuntime.MergeReading(Sample(), locked);
    var preview = StatusbarPreviewReading.From(StatusbarDashboard.From(held, new()), null, enabled: true);
    Require(preview is { Held: true, Waiting: false, Speed: "<0.1 tok/s", Cache: "—%" } &&
      !CodexStatusbarRuntime.ReadingExpired(held, TimeSpan.FromMilliseconds(4999)) &&
      CodexStatusbarRuntime.ReadingExpired(held, TimeSpan.FromSeconds(5)),
      "Only a brief same-thread lock can retain the labelled previous reading");
    var other = CodexStatusbarRuntime.MergeReading(held, locked with { ConfirmedThreadId = "another" });
    Require(StatusbarPreviewReading.From(StatusbarDashboard.From(other, new()), null, enabled: true) is
      { Waiting: true, HasMeasurement: false, Held: false, Speed: "— tok/s", Cache: "—%" },
      "An unidentified reading or another thread must not get the retained or example numbers");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition) throw new InvalidOperationException("A38 status bar: " + message);
  }
}
