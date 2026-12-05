using System.Globalization;

namespace CodexDreamSkin.Manager;

internal readonly record struct StatusbarCostRange(decimal Low, decimal High);

internal static class StatusbarApiPricing
{
  // USD per million text tokens, verified 2026-12-04 at developers.openai.com/api/docs/pricing
  // and the matching /models pages. Cache reads, writes and fresh input are disjoint.
  private readonly record struct Rates(decimal Input, decimal Cached, decimal Output, bool Flex, bool UltraPromo, bool Ultra);

  internal static StatusbarCostRange? Quote(string? model, string? tier, string? retention, DateTimeOffset? when,
    long? input, long? cached, long? written, long? output)
  {
    if (input is not >= 0 || cached is not >= 0 || output is not >= 0 || cached > input ||
        written < 0 || written > input - cached) return null;
    if (written == null && input != cached) return null;
    long writes = written ?? 0;
    var rates = model switch
    {
      "gpt-6.2-astra" => new Rates(8m, .40m, 40m, false, true, true),
      "gpt-6.2-sol" => new Rates(2m, .10m, 10m, false, true, true),
      "gpt-6-astra" => new Rates(10m, 1m, 50m, true, false, true),
      "gpt-6.1-sol" => new Rates(2m, .10m, 10m, true, false, true),
      "gpt-6.1-terra" => new Rates(1m, .05m, 5m, true, false, false),
      _ => default
    };
    if (rates.Input == 0) return null;
    var speed = tier switch
    {
      null or "auto" or "default" or "standard" => new StatusbarCostRange(1, 1),
      "priority" or "fast" => new(2, 2),
      "batch" => new(.5m, .5m),
      "flex" when rates.Flex => new(.5m, .5m),
      "ultrafast" when rates.Ultra && !rates.UltraPromo => new(6, 6),
      "ultrafast" when rates.UltraPromo && when.HasValue => when.Value < new DateTimeOffset(2027, 3, 1, 8, 0, 0, TimeSpan.Zero)
        ? new(3, 3) : new(6, 6),
      "ultrafast" when rates.UltraPromo => new(3, 6),
      _ => default
    };
    if (speed.Low == 0) return null;
    // All tokens on one long-context request take that rate, including cache hits and writes.
    decimal inputFactor = input > 272000 ? 2 : 1;
    decimal outputFactor = input > 272000 ? 1.5m : 1;
    var writeMultiplier = retention switch
    {
      "30m" => new StatusbarCostRange(1.25m, 1.25m),
      "12h" => new(2.5m, 2.5m),
      _ => new(1.25m, 2.5m)
    };
    decimal basePrice = ((input.Value - cached.Value - writes) * rates.Input + cached.Value * rates.Cached) * inputFactor
      + output.Value * rates.Output * outputFactor;
    decimal writeBase = writes * rates.Input * inputFactor;
    return new((basePrice + writeBase * writeMultiplier.Low) * speed.Low / 1000000m,
      (basePrice + writeBase * writeMultiplier.High) * speed.High / 1000000m);
  }
}

internal sealed record StatusbarApiCost(int Requests, int Priced, decimal Low, decimal High, string Models,
  bool AssumedStandard, bool RecordedTier, bool CaughtUp, bool Incomplete, bool MissingModel, bool MissingUsage)
{
  internal static readonly StatusbarApiCost Empty = new(0, 0, 0, 0, "", false, false, true, false, false, false);
  internal bool RequestLimitReached { get; init; }

  internal void AddRows(List<StatusbarDetailRow> rows, long? sessionTokens = null)
  {
    string amount = Priced == 0 ? (CaughtUp ? "暂无可计价请求" : "正在读取用量")
      : Low == High ? Dollar(Low) : Dollar(Low) + "–" + Dollar(High);
    rows.Add(new("API 参考费用", amount));
    if (Requests > 0 || !CaughtUp)
    {
      string coverage = $"{Priced:N0} / {(RequestLimitReached ? ">" : "")}{Requests:N0} 个请求";
      if (!CaughtUp) coverage += " · 读取中";
      else if (Incomplete || Priced < Requests) coverage += " · 部分";
      rows.Add(new("已核算 / 已读", coverage));
    }
    if (Priced > 0)
    {
      foreach (var model in Models.Split(" / ", StringSplitOptions.RemoveEmptyEntries)) rows.Add(new("计价模型", model));
      rows.Add(new("公开文本价", AssumedStandard ? (RecordedTier ? "含标准档折算" : "按标准档折算") : "按记录档位"));
      if (High != Low) rows.Add(new("金额区间", "按可用费率上下限"));
    }
    if (MissingModel) rows.Add(new("部分请求缺少单价", "模型或档位无匹配"));
    if (MissingUsage) rows.Add(new("部分用量不完整", "缺少可核实的请求明细"));
    if (Requests == 0 && CaughtUp && !MissingUsage)
      rows.Add(new("计价依据", sessionTokens > 0 ? "记录缺少逐请求明细" : "等待逐请求用量"));
  }

  private static string Dollar(decimal value) => value is > 0 and < .000001m ? "< US$0.000001"
    : "US$" + value.ToString(value < .01m ? "0.00####" : "0.00##", CultureInfo.InvariantCulture);
}
