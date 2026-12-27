using System.Globalization;
using CodexStatusbar;

namespace CodexDreamSkin.Manager;

internal sealed record StatusbarDetailRow(string Label, string Value, double? Percent = null, string? Section = null)
{
  internal string? RequestCountText { get; init; }
  internal bool IsModelTotal { get; init; }
}

internal sealed record StatusbarDashboard(string ContextValue, string SpeedValue, double? ContextPercent,
  IReadOnlyList<StatusbarDetailRow> ContextRows, IReadOnlyList<StatusbarDetailRow> SessionRows,
  IReadOnlyList<double> SpeedHistory, string SourceLabel)
{
  internal string? AverageSpeedValue { get; init; }
  internal double? CachedInputPercent { get; init; }
  internal bool HasMeasuredSpeed { get; init; }
  internal bool Held { get; init; }
  internal string CachedInputValue => FormatPercent(CachedInputPercent);
  internal string ReadoutSummary { get; init; } = "";

  internal static StatusbarDashboard From(StatusbarSample sample, CodexStatusbarPreferences options, string? priceSource = null)
  {
    var current = sample.Source == "当前会话";
    var reading = current ? sample.Reading : new CodexStatusbarReading();
    var history = reading.History;
    var knownContext = reading.Context is >= 0 and <= 100 ? reading.Context : null;
    var latestText = history?.Samples is { Count: > 0 } text ? text[^1] : (TextSpeedSample?)null;
    var textBasis = latestText.HasValue;
    var speeds = (textBasis ? history?.Samples : history?.ModelTurns) ?? [];
    // History advances only at a measured text segment or a completed usage boundary.
    // Keep the trend on one basis even when a newer turn measurement is displayed above it.
    var speed = history?.LatestModelRate?.PerSecond ?? latestText?.PerSecond ??
      (speeds.Count > 0 ? speeds[^1].PerSecond : history == null ? reading.Speed : null);
    string? averageValue = null;
    var rows = new List<StatusbarDetailRow>();
    if (!current && options.Total && sample.IndexedTokens is > 0)
      rows.Add(new("索引累计 token", Count(sample.IndexedTokens.Value)));
    var range = history?.Partial == true ? "已读记录" : "会话";
    if (history is { } observed && (observed.Turns > 0 || observed.Steps > 0))
      rows.Add(new(range + "轮次 / 完成步骤", $"{observed.Turns:N0} / {observed.Steps:N0}"));
    if (options.Total && reading.Total is long total && total >= 0)
      rows.Add(new("会话累计 token", Count(total)));
    AddCacheComparison(rows, reading, options.Cache);
    var speedLabel = history?.LatestModelRate != null
      ? (history.ModelRateFromCurrentTurn ? "本轮模型输出速度（含推理）" : "最近模型输出速度（含推理）")
      : textBasis ? "最近正文输出速度" : "模型输出速度（含推理）";
    rows.Add(new(speedLabel, speed.HasValue ? Rate(speed) : "等待可测的输出"));
    if (speeds.Count > 0)
    {
      var rangeLabel = $"近 {speeds.Count}" + (textBasis ? " 段正文" : " 个已完成轮次");
      var average = speeds.Sum(s => (double)s.Tokens) * 1000 / speeds.Sum(s => (double)s.DurationMs);
      averageValue = Rate(average);
      rows.Add(new(rangeLabel + "平均", averageValue));
      rows.Add(new(rangeLabel + "峰值", Rate(speeds.Max(s => s.PerSecond))));
      rows.Add(new(rangeLabel + "最低", Rate(speeds.Min(s => s.PerSecond))));
    }
    if (latestText is { } latest)
      rows.Add(new("最近正文输出", $"{Count(latest.Tokens)} token · {Seconds(latest.DurationMs)}"));
    if (options.FirstToken && reading.FirstToken is >= 0) rows.Add(new("首 token 延迟", Seconds(reading.FirstToken.Value)));
    if (options.FirstText && reading.FirstText is >= 0) rows.Add(new("首段正文延迟", Seconds(reading.FirstText.Value)));
    if (reading.ModelElapsedMs.HasValue) rows.Add(new("本轮模型用时", Seconds(reading.ModelElapsedMs.Value)));
    if (history?.ToolMs is { } toolMs) rows.Add(new("本轮工具用时", Seconds(toolMs)));
    if (reading.TurnElapsedMs.HasValue) rows.Add(new("本轮总用时", Seconds(reading.TurnElapsedMs.Value)));
    if (history is { Tools: > 0 }) rows.Add(new(range + "工具步骤", Count(history.Tools)));
    if (current) (reading.ApiCost ?? StatusbarApiCost.Empty).AddRows(rows, reading.Total, priceSource);
    if (reading.Children is { } children)
    {
      rows.Add(new("直属子智能体", (children.More ? "≥ " : "") + Count(children.Count)));
      if (children.Tokens is { } childTokens)
      {
        string coverage = children.Measured < children.Count ? $"（已登记 {children.Measured}/{children.Count}）" : "";
        rows.Add(new("子智能体累计 token" + coverage, Count(childTokens)));
      }
    }

    string source = sample.Source switch
    {
      "当前会话" when sample.TemporarilyUnavailable => "当前会话 · 上次读数",
      "最近的桌面会话" => "最近的桌面会话 · 尚未确认当前选择",
      "" => "等待会话记录",
      _ => sample.Source
    };
    return new(current ? Percent(knownContext) : "—", current ? Rate(speed) : "— tok/s",
      current ? knownContext : null, ContextDetails(reading, options.Cache), rows, speeds.Select(s => s.PerSecond).ToArray(), source)
    {
      AverageSpeedValue = averageValue,
      HasMeasuredSpeed = current && MetricFormat.IsUsableTps(speed),
      Held = current && sample.TemporarilyUnavailable,
      ReadoutSummary = current ? Summary(history, speed, speedLabel, sample.TemporarilyUnavailable) : source,
      CachedInputPercent = history?.LastMeasuredCache?.Percent
    };
  }

  private static string Summary(StatusbarSessionSnapshot? history, double? speed, string speedLabel, bool held)
  {
    var rate = MetricFormat.IsUsableTps(speed) ? $"{speedLabel} {Rate(speed)}" :
      "速度待测（需输出计数和生成用时）";
    var cache = history?.LastMeasuredCache is { } pair
      ? (history.LatestRequestHasCache ? "最近请求" : "上次可测请求") + "缓存命中率 " + FormatPercent(pair.Percent)
      : history?.RequestInput is > 0 ? "缓存待测（缺少有效的复用量）" : "缓存待测（需单次请求的输入量）";
    return (held ? "上次读数 · " : "") + rate + " · " + cache;
  }

  private static void AddCacheComparison(List<StatusbarDetailRow> rows, CodexStatusbarReading reading, bool showSession)
  {
    // Each fraction is a single measured pair. Never divide a previous hit count by a newer prompt's input.
    const string section = "输入缓存命中率 · 复用输入 / 总输入（token）";
    if (reading.History?.LastMeasuredCache is { } request)
    {
      rows.Add(new(reading.History.LatestRequestHasCache ? "最近一次请求" : "上次可测请求",
        Count(request.Cached) + " / " + Count(request.Input), request.Percent, section));
    }
    else rows.Add(new("最近一次请求", "未提供", Section: section));
    if (showSession)
      rows.Add(reading is { CachedInput: { } cached, SessionInput: > 0, Cache: >= 0 and <= 100 }
        ? new("整段会话累计", Count(cached) + " / " + Count(reading.SessionInput.Value), reading.Cache, section)
        : new("整段会话累计", "未提供", Section: section));
  }

  private static IReadOnlyList<StatusbarDetailRow> ContextDetails(CodexStatusbarReading reading, bool showSession)
  {
    var rows = new List<StatusbarDetailRow>(5)
    {
      new("最近请求 / 窗口容量", $"{MaybeCount(reading.Used)} / {MaybeCount(reading.Capacity)}", reading.Context)
    };
    AddCacheComparison(rows, reading, showSession);
    if (reading.Capacity is { } capacity && reading.Used is { } used)
    {
      var remaining = Math.Max(0, capacity - used);
      rows.Add(new("剩余空间", Count(remaining), 100d * remaining / capacity));
    }
    if (reading.History?.RequestInput is long input && input > 0)
      rows.Add(new("最近请求输入", Count(input)));
    if (reading.History?.LastMeasuredCache is { } cache)
    {
      // A partial newer event can report a different input without giving a cache count.
      // Keep the previous pair together and name its denominator in that case.
      var section = reading.History.LatestRequestHasCache
        ? "占最近请求输入" : $"最近有缓存记录的请求 · {Count(cache.Input)} 输入";
      rows.Add(new("复用输入", Count(cache.Cached), cache.Percent, section));
      rows.Add(new("新输入", Count(cache.Input - cache.Cached), 100d * (cache.Input - cache.Cached) / cache.Input, section));
    }
    if (reading.History?.RequestOutput is { } output)
    {
      rows.Add(new("最近请求输出", Count(output)));
      if (reading.History.RequestReasoning is { } reasoning)
        rows.Add(new("其中推理输出", Count(reasoning), output > 0 ? 100d * reasoning / output : null));
    }
    if (reading.Capacity.HasValue) rows.Add(new("消息、系统提示等分类", "未提供"));
    if (reading.Children is { } children)
    {
      var childSection = children.Contexts.Count < children.Count
        ? $"直属子智能体 · {children.Contexts.Count} / {Count(children.Count)}" : "直属子智能体";
      foreach (var child in children.Contexts)
      {
        var value = child.Used.HasValue && child.Capacity.HasValue
          ? $"{Count(child.Used.Value)} / {Count(child.Capacity.Value)}" : "未提供";
        rows.Add(new(child.Label, value, child.Percent, childSection));
      }
    }
    return rows;
  }

  private static string Count(long n) => n.ToString("N0", CultureInfo.InvariantCulture);
  private static string MaybeCount(long? n) => n.HasValue ? Count(n.Value) : "—";
  private static string Percent(double? value) => value.HasValue
    ? value.Value.ToString("0.#", CultureInfo.InvariantCulture) + "%" : "—";
  internal static string FormatPercent(double? value) => value switch
  {
    > 0 and < 0.1 => "<0.1%",
    > 99.9 and < 100 => ">99.9%",
    >= 0 and <= 100 => Percent(value),
    _ => "—%"
  };
  private static string Rate(double? speed) => MetricFormat.IsUsableTps(speed)
    ? (speed < 0.1 ? "<0.1" : speed!.Value.ToString("0.#", CultureInfo.InvariantCulture)) + " tok/s" : "— tok/s";
  private static string Seconds(long ms) => (ms / 1000d).ToString("0.##", CultureInfo.InvariantCulture) + " s";
}
