using System.Globalization;
using CodexStatusbar;

namespace CodexDreamSkin.Manager;

internal sealed record CodexStatusbarPreferences
{
  public bool Enabled { get; set; }
  public bool FirstToken { get; set; } = true;
  public bool FirstText { get; set; }
  public bool Speed { get; set; } = true;
  public bool Total { get; set; } = true;
  public bool Cache { get; set; } = true;
  public bool Context { get; set; }
  public bool AtTop { get; set; }
  [System.Text.Json.Serialization.JsonIgnore]
  public bool AnyMetric => FirstToken || FirstText || Speed || Total || Cache || Context;
}

internal sealed record CodexStatusbarReading(long? FirstToken = null, long? FirstText = null,
  double? Speed = null, long? Total = null, double? Cache = null, double? Context = null, bool Held = false)
{
  public static CodexStatusbarReading From(RolloutStreamState state, long? databaseTotal) =>
    new(state.Tps.TtftMs, state.VisibleText.Milliseconds, state.Tps.DisplayTps,
      state.HasRolloutUsage ? state.TotalTokens : databaseTotal,
      state.HasRolloutUsage ? MetricFormat.CacheHitPercent(state.InputTokens, state.CachedInputTokens) : null,
      state.ContextWindowTokens > 0 && state.ContextUsedTokens > 0
        ? Math.Clamp(100d * state.ContextUsedTokens / state.ContextWindowTokens, 0, 100) : null,
      state.Tps.IsHeld);

  public string Format(CodexStatusbarPreferences options)
  {
    var values = new List<string>(6);
    if (options.FirstToken) values.Add("首 token " + Seconds(FirstToken));
    if (options.FirstText) values.Add("首段正文 " + Seconds(FirstText));
    if (options.Speed) values.Add(Speed is { } speed
      ? speed.ToString("0.#", CultureInfo.InvariantCulture) + " tok/s" + (Held ? " · 保持" : "") : "— tok/s");
    if (options.Total) values.Add("累计 " + (Total is { } total ? MetricFormat.CompactTokens(total) : "—"));
    if (options.Cache) values.Add("缓存 " + Percent(Cache));
    if (options.Context) values.Add("上下文 " + Percent(Context));
    return string.Join("   |   ", values);
  }

  private static string Seconds(long? value) => value is >= 0
    ? (value.Value / 1000d).ToString("0.##", CultureInfo.InvariantCulture) + " s" : "—";
  private static string Percent(double? value) => value.HasValue
    ? value.Value.ToString("0.#", CultureInfo.InvariantCulture) + "%" : "—";
}
