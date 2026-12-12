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

internal readonly record struct StatusbarModelCost(string Model, int Requests, decimal Low, decimal High,
  int NoRate = 0, int MissingUsage = 0)
{
  internal int Priced => Requests - NoRate - MissingUsage;
  internal StatusbarCostRange Amount => new(Low, High);
}

internal sealed record StatusbarApiCost(int Requests, IReadOnlyList<StatusbarModelCost> ByModel,
  bool AssumedStandard, bool RecordedTier, bool CaughtUp, bool Incomplete, bool MissingModel, bool MissingUsage)
{
  internal static readonly StatusbarApiCost Empty = new(0, [], false, false, true, false, false, false);
  internal int Priced => ByModel.Sum(model => model.Priced);
  internal decimal Low => ByModel.Sum(model => model.Low);
  internal decimal High => ByModel.Sum(model => model.High);
  internal bool RequestLimitReached { get; init; }

  internal void AddRows(List<StatusbarDetailRow> rows, long? sessionTokens = null)
  {
    const string overview = "费用估算";
    var total = new StatusbarCostRange(Low, High);
    int totalPlaces = DisplayPlaces(total);
    var displayedTotal = RoundAmount(total, totalPlaces);
    var priced = Priced;
    string amount = priced > 0 ? Dollars(displayedTotal) : CaughtUp ? "暂无可计价请求" : "正在读取用量";
    rows.Add(new("API 参考费用", amount, Section: overview));
    if (Requests > 0 || !CaughtUp)
    {
      string coverage = FormattableString.Invariant($"{priced:N0} / {(RequestLimitReached ? ">" : "")}{Requests:N0} 个请求");
      if (!CaughtUp) coverage += " · 读取中";
      else if (Incomplete || priced < Requests) coverage += " · 部分";
      rows.Add(new("已核算 / 已读", coverage, Section: overview));
    }
    if (priced > 0)
    {
      rows.Add(new("公开文本价", AssumedStandard ? (RecordedTier ? "含标准档折算" : "按标准档折算") : "按记录档位", Section: overview));
      if (total.High != total.Low) rows.Add(new("金额区间", "按可用费率上下限", Section: overview));
    }
    var noRate = ByModel.Sum(model => model.NoRate);
    var missingUsage = ByModel.Sum(model => model.MissingUsage);
    if (noRate > 0) rows.Add(new("未计入小计", FormattableString.Invariant($"{noRate:N0} 次 · 未定价"), Section: overview));
    if (MissingUsage) rows.Add(new("用量不完整", missingUsage > 0
      ? FormattableString.Invariant($"{missingUsage:N0} 次 · 未计入小计") : "缺少可核实的请求明细", Section: overview));
    if (Requests == 0 && CaughtUp && !MissingUsage)
      rows.Add(new("计价依据", sessionTokens > 0 ? "记录缺少逐请求明细" : "等待逐请求用量", Section: overview));

    int modelPlaces = ModelDisplayPlaces(displayedTotal, totalPlaces);
    foreach (var model in ByModel)
    {
      var subtotal = model.Priced == 0
        ? (model.MissingUsage == 0 ? "未定价" : model.NoRate == 0 ? "缺少用量" : "未核算")
        : Dollars(RoundAmount(model.Amount, DisplayPlaces(model.Amount, modelPlaces)));
      if (model.Priced > 0 && model.Priced < model.Requests) subtotal += "（部分）";
      rows.Add(new(model.Model, subtotal, Section: "按模型明细")
        { RequestCountText = FormattableString.Invariant($"{model.Requests:N0} 次") });
    }
    if (Requests > 0)
    {
      string subtotal = priced > 0 ? amount : noRate == Requests ? "未定价" : "未核算";
      rows.Add(new(CaughtUp && !RequestLimitReached ? "合计" : "已读合计", subtotal, Section: "按模型明细")
        { RequestCountText = FormattableString.Invariant($"{Requests:N0} 次"), IsModelTotal = true });
    }
  }

  // Keep the total at its natural precision. Add digits to the subtotals when independently
  // displaying each one in cents would make their sum round to a different total.
  private int ModelDisplayPlaces(StatusbarCostRange displayedTotal, int totalPlaces)
  {
    if (ByModel.Count <= 1) return 2;
    for (int places = 2; places <= 8; places += 2)
    {
      decimal low = 0, high = 0;
      foreach (var model in ByModel)
      {
        var displayed = RoundAmount(model.Amount, DisplayPlaces(model.Amount, places));
        low += displayed.Low;
        high += displayed.High;
      }
      if (RoundAmount(new(low, high), totalPlaces) == displayedTotal) return places;
    }
    return 28; // Decimal's full precision always reconciles.
  }

  private static int DisplayPlaces(StatusbarCostRange amount, int minimum = 2)
  {
    decimal smallest = amount.Low > 0 ? amount.Low : amount.High;
    int places = smallest is > 0 and < .01m || amount.High - amount.Low is > 0 and < .01m
      ? Math.Max(minimum, 6) : minimum;
    while (smallest > 0 && places < 28 && decimal.Round(smallest, places, MidpointRounding.ToZero) == 0) places++;
    return places;
  }

  private static StatusbarCostRange RoundAmount(StatusbarCostRange value, int places)
  {
    if (value.Low == value.High)
    {
      decimal amount = decimal.Round(value.Low, places, MidpointRounding.AwayFromZero);
      return new(amount, amount);
    }
    return new(decimal.Round(value.Low, places, MidpointRounding.ToNegativeInfinity),
      decimal.Round(value.High, places, MidpointRounding.ToPositiveInfinity));
  }

  private static string Dollars(StatusbarCostRange value)
  {
    const string format = "#,##0.00##########################";
    string low = value.Low.ToString(format, CultureInfo.InvariantCulture);
    if (value.Low == value.High) return low + " 美元";
    return low + "–" + value.High.ToString(format, CultureInfo.InvariantCulture) + " 美元";
  }
}
