using CodexStatusbar;

namespace CodexDreamSkin.Manager;

internal sealed record CodexStatusbarPreferences
{
  private StatusbarAppearance _appearance = StatusbarAppearance.Default;
  public StatusbarAppearance Appearance { get => _appearance; set => _appearance = value ?? StatusbarAppearance.Default; }
  public bool Enabled { get; set; }
  public bool TransparentBackground { get; set; }
  public bool FirstToken { get; set; } = true;
  public bool FirstText { get; set; }
  public bool Total { get; set; } = true;
  public bool Cache { get; set; } = true;
  // Round-trip A16 preferences when an existing profile is saved. A17 pins both primary metrics to the composer.
  public bool Speed { get; set; } = true;
  public bool Context { get; set; }
  public bool AtTop { get; set; }
}

internal sealed record CodexStatusbarReading(long? FirstToken = null, long? FirstText = null,
  double? Speed = null, long? Total = null, double? Cache = null, double? Context = null)
{
  internal StatusbarSessionSnapshot? History { get; init; }
  internal StatusbarChildUsage? Children { get; init; }
  internal StatusbarApiCost? ApiCost { get; init; }
  internal long? SessionInput { get; init; }
  internal long? CachedInput { get; init; }
  internal long? Used { get; init; }
  internal long? Capacity { get; init; }
  internal long? TurnElapsedMs { get; init; }
  internal long? ModelElapsedMs { get; init; }

  public static CodexStatusbarReading From(RolloutStreamState state, long? databaseTotal) =>
    new(state.Tps.TtftMs, state.VisibleText.Milliseconds, state.Tps.DisplayTps,
      state.HasRolloutUsage && state.TotalTokens > 0 ? state.TotalTokens : databaseTotal,
      state.ThreadCache?.Percent ?? (state.HasRolloutUsage && state.HasCacheBreakdown
        ? MetricFormat.CacheHitPercent(state.InputTokens, state.CachedInputTokens) : null),
      state.ContextWindowTokens > 0 && state.ContextUsedTokens > 0
        ? Math.Clamp(100d * state.ContextUsedTokens / state.ContextWindowTokens, 0, 100) : null)
    {
      History = state.History.Snapshot(),
      SessionInput = state.ThreadCache?.Input ?? (state.HasRolloutUsage && state.HasCacheBreakdown ? state.InputTokens : null),
      CachedInput = state.ThreadCache?.Cached ?? (state.HasRolloutUsage && state.HasCacheBreakdown ? state.CachedInputTokens : null),
      Used = state.ContextUsedTokens > 0 ? state.ContextUsedTokens : null,
      Capacity = state.ContextWindowTokens > 0 ? state.ContextWindowTokens : null,
      TurnElapsedMs = state.Tps.LastTurnDurationMs,
      ModelElapsedMs = state.Tps.TurnItemsComplete && state.Tps.TurnGenerationMs > 0
        ? state.Tps.TurnGenerationMs : null
    };
}
