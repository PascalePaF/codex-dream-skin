using System.Globalization;
using System.Text.RegularExpressions;

namespace CodexDreamSkin.Manager;

// Public USD prices per million text tokens, https://developers.openai.com/api/docs/pricing.md.
// Checked 2026-12-12. Keep each tier's ten published prices independent of the other tiers.
internal sealed class StatusbarPriceCatalog
{
  private const string Columns = "| Model | Short context input | Short context output | Short context cached input | Short context 30m write | Short context 12h write | Long context input | Long context output | Long context cached input | Long context 30m write | Long context 12h write |";
  private const string Divider = "| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |";
  private const string Table = Columns + "\n" + Divider + "\n";
  private const string ContextNote = "Short context: ≤272K input tokens. Long context: >272K input tokens.";
  private const string Promotion = "Promotional Ultrafast pricing for GPT-6.2 Astra and Sol ends February 28, 2027 (Pacific time). Starting March 1, Ultrafast costs 6× the Standard rate for these models.";

  internal const string Snapshot = "# Pricing\n\nFlagship models\n\nPrices per 1M tokens.\n\n" +
    "### Standard pricing data\n\n" + Table + """
    | gpt-6.3-astra | $8.00 | $40.00 | $0.40 | $10.00 | $20.00 | $16.00 | $60.00 | $0.80 | $20.00 | $40.00 |
    | gpt-6.2-sol | $2.00 | $10.00 | $0.10 | $2.50 | $5.00 | $4.00 | $15.00 | $0.20 | $5.00 | $10.00 |
    | gpt-6.1-terra | $1.00 | $5.00 | $0.05 | $1.25 | $2.50 | $2.00 | $7.50 | $0.10 | $2.50 | $5.00 |
    | gpt-6-luna | $0.10 | $0.50 | $0.01 | $0.125 | $0.25 | $0.20 | $0.75 | $0.02 | $0.25 | $0.50 |
    | gpt-6.2-astra | $8.00 | $40.00 | $0.40 | $10.00 | $20.00 | $16.00 | $60.00 | $0.80 | $20.00 | $40.00 |
    | gpt-6-astra | $10.00 | $50.00 | $1.00 | $12.50 | $25.00 | $20.00 | $75.00 | $2.00 | $25.00 | $50.00 |
    | gpt-6.1-sol | $2.00 | $10.00 | $0.10 | $2.50 | $5.00 | $4.00 | $15.00 | $0.20 | $5.00 | $10.00 |
    | gpt-6-sol | $2.00 | $10.00 | $0.20 | $2.50 | $5.00 | $4.00 | $15.00 | $0.40 | $5.00 | $10.00 |
    """ + "\n\n### Fast pricing data\n\n" + Table + """
    | gpt-6.3-astra | $16.00 | $80.00 | $0.80 | $20.00 | $40.00 | $32.00 | $120.00 | $1.60 | $40.00 | $80.00 |
    | gpt-6.2-sol | $4.00 | $20.00 | $0.20 | $5.00 | $10.00 | $8.00 | $30.00 | $0.40 | $10.00 | $20.00 |
    | gpt-6.1-terra | $2.00 | $10.00 | $0.10 | $2.50 | $5.00 | $4.00 | $15.00 | $0.20 | $5.00 | $10.00 |
    | gpt-6-luna | $0.20 | $1.00 | $0.02 | $0.25 | $0.50 | $0.40 | $1.50 | $0.04 | $0.50 | $1.00 |
    | gpt-6.2-astra | $16.00 | $80.00 | $0.80 | $20.00 | $40.00 | $32.00 | $120.00 | $1.60 | $40.00 | $80.00 |
    | gpt-6-astra | $20.00 | $100.00 | $2.00 | $25.00 | $50.00 | $40.00 | $150.00 | $4.00 | $50.00 | $100.00 |
    | gpt-6.1-sol | $4.00 | $20.00 | $0.20 | $5.00 | $10.00 | $8.00 | $30.00 | $0.40 | $10.00 | $20.00 |
    | gpt-6-sol | $4.00 | $20.00 | $0.40 | $5.00 | $10.00 | $8.00 | $30.00 | $0.80 | $10.00 | $20.00 |
    """ + "\n\n### Ultrafast pricing data\n\n" + Table + """
    | gpt-6.2-astra | $24.00 | $120.00 | $1.20 | $30.00 | $60.00 | $48.00 | $180.00 | $2.40 | $60.00 | $120.00 |
    | gpt-6.2-sol | $6.00 | $30.00 | $0.30 | $7.50 | $15.00 | $12.00 | $45.00 | $0.60 | $15.00 | $30.00 |
    | gpt-6-astra | $60.00 | $300.00 | $6.00 | $75.00 | $150.00 | $120.00 | $450.00 | $12.00 | $150.00 | $300.00 |
    | gpt-6.1-sol | $12.00 | $60.00 | $0.60 | $15.00 | $30.00 | $24.00 | $90.00 | $1.20 | $30.00 | $60.00 |
    """ + "\n\n" + ContextNote + "\n\n" + Promotion +
    "\n\n### Batch pricing data\n\n#### Batch\n\n" + Table + """
    | gpt-6.3-astra | $4.00 | $20.00 | $0.20 | $5.00 | $10.00 | $8.00 | $30.00 | $0.40 | $10.00 | $20.00 |
    | gpt-6.2-sol | $1.00 | $5.00 | $0.05 | $1.25 | $2.50 | $2.00 | $7.50 | $0.10 | $2.50 | $5.00 |
    | gpt-6.1-terra | $0.50 | $2.50 | $0.025 | $0.625 | $1.25 | $1.00 | $3.75 | $0.05 | $1.25 | $2.50 |
    | gpt-6-luna | $0.05 | $0.25 | $0.005 | $0.0625 | $0.125 | $0.10 | $0.375 | $0.01 | $0.125 | $0.25 |
    | gpt-6.2-astra | $4.00 | $20.00 | $0.20 | $5.00 | $10.00 | $8.00 | $30.00 | $0.40 | $10.00 | $20.00 |
    | gpt-6-astra | $5.00 | $25.00 | $0.50 | $6.25 | $12.50 | $10.00 | $37.50 | $1.00 | $12.50 | $25.00 |
    | gpt-6.1-sol | $1.00 | $5.00 | $0.05 | $1.25 | $2.50 | $2.00 | $7.50 | $0.10 | $2.50 | $5.00 |
    | gpt-6-sol | $1.00 | $5.00 | $0.10 | $1.25 | $2.50 | $2.00 | $7.50 | $0.20 | $2.50 | $5.00 |
    """ + "\n\n#### Flex\n\n" + Table + """
    | gpt-6-astra | $5.00 | $25.00 | $0.50 | $6.25 | $12.50 | $10.00 | $37.50 | $1.00 | $12.50 | $25.00 |
    | gpt-6.1-sol | $1.00 | $5.00 | $0.05 | $1.25 | $2.50 | $2.00 | $7.50 | $0.10 | $2.50 | $5.00 |
    | gpt-6.1-terra | $0.50 | $2.50 | $0.025 | $0.625 | $1.25 | $1.00 | $3.75 | $0.05 | $1.25 | $2.50 |
    | gpt-6-luna | $0.05 | $0.25 | $0.005 | $0.0625 | $0.125 | $0.10 | $0.375 | $0.01 | $0.125 | $0.25 |
    | gpt-6-sol | $1.00 | $5.00 | $0.10 | $1.25 | $2.50 | $2.00 | $7.50 | $0.20 | $2.50 | $5.00 |
    """ + "\n\nMultimodal models\n";

  private readonly record struct Prices(decimal Input, decimal Output, decimal Cached, decimal Write30m, decimal Write12h);
  private readonly Dictionary<(string Model, string Tier), (Prices Short, Prices Long)> _rates = new();
  private bool _hasPromotion;
  private static readonly Lazy<StatusbarPriceCatalog> Baseline = new(() => Read(Snapshot));
  internal static StatusbarPriceCatalog Bundled => Baseline.Value;
  internal int ModelCount => _rates.Keys.Count(k => k.Tier == "standard");
  private StatusbarPriceCatalog() { }

  internal bool SameRates(StatusbarPriceCatalog other) => _hasPromotion == other._hasPromotion && _rates.Count == other._rates.Count &&
    _rates.All(pair => other._rates.TryGetValue(pair.Key, out var prices) && prices == pair.Value);

  internal static StatusbarPriceCatalog Parse(string markdown)
  {
    var catalog = Read(markdown);
    // An incomplete download must not silently remove a known model or a single tier.
    if (Bundled._rates.Keys.Any(key => !catalog._rates.ContainsKey(key))) throw InvalidTable();
    return catalog;
  }

  private static InvalidDataException InvalidTable() => new("公开文本价格表不完整或格式已变更。");

  private static StatusbarPriceCatalog Read(string markdown)
  {
    if (string.IsNullOrEmpty(markdown) || markdown.Length > 256 * 1024 || markdown.Contains('\0')) throw InvalidTable();
    var lines = markdown.TrimStart('\uFEFF').Split('\n', StringSplitOptions.TrimEntries);
    if (lines.Length > 8192 || lines.Any(line => line.Length > 8192) || lines.Count(line => line == Columns) != 5)
      throw InvalidTable();
    var catalog = new StatusbarPriceCatalog();
    int cursor = 0;
    Expect("# Pricing");
    Find("Flagship models");
    // The threshold has appeared both in the introduction and after the speed tables.
    // Validate the rule, independently of its position, before accepting any price.
    var boundary = Array.IndexOf(lines, "### Batch pricing data", cursor);
    if (boundary < 0 || !StatusbarPricingRule.IsSupported(lines.AsSpan(cursor, boundary - cursor))) throw InvalidTable();
    Find("Prices per 1M tokens.");
    ReadTable("standard", "### Standard pricing data");
    ReadTable("fast", "### Fast pricing data");
    ReadTable("ultrafast", "### Ultrafast pricing data");
    // A missing promotion means the published rows stand on their own.
    for (int i = cursor; i < boundary; i++)
    {
      if (!lines[i].StartsWith("Promotional", StringComparison.OrdinalIgnoreCase)) continue;
      if (lines[i] != Promotion || catalog._hasPromotion) throw InvalidTable();
      catalog._hasPromotion = true;
    }
    Find("### Batch pricing data");
    ReadTable("batch", "#### Batch");
    ReadTable("flex", "#### Flex");
    Find("Multimodal models"); // End of the text section. Later tables include audio and specialist models.
    if (catalog._rates.Keys.Any(k => !catalog._rates.ContainsKey((k.Model, "standard")))) throw InvalidTable();
    return catalog;

    void Expect(string text)
    {
      while (cursor < lines.Length && lines[cursor].Length == 0) cursor++;
      if (cursor == lines.Length || lines[cursor++] != text) throw InvalidTable();
    }

    void Find(string heading)
    {
      // Skip commentary and separate four-column tables, never an unexpected heading or detached price row.
      while (cursor < lines.Length && lines[cursor] != heading)
      {
        var line = lines[cursor++];
        if (line.StartsWith('#') || line == "Multimodal models" || line.StartsWith('|') && line.Count(c => c == '|') > 5)
          throw InvalidTable();
      }
      Expect(heading);
    }

    void ReadTable(string tier, string heading)
    {
      Find(heading);
      Expect(Columns);
      Expect(Divider);
      int before = catalog._rates.Count;
      while (cursor < lines.Length && lines[cursor].Length != 0)
      {
        var cells = lines[cursor++].Split('|', StringSplitOptions.TrimEntries);
        if (cells.Length != 13 || cells[0] != "" || cells[^1] != "") throw InvalidTable();
        var model = cells[1];
        if (model.StartsWith("gpt-5.", StringComparison.Ordinal)) continue; // Legacy rows can omit write prices.
        if (!Regex.IsMatch(model, @"\Agpt-(?:[6-9]|[1-9][0-9]{1,2})(?:\.(?:0|[1-9][0-9]{0,2}))?-[a-z]{1,24}\z") ||
            catalog._rates.Count >= 512 || !catalog._rates.TryAdd((model, tier), (Block(2), Block(7))))
          throw InvalidTable();

        Prices Block(int start)
        {
          var prices = new Prices(Price(cells[start]), Price(cells[start + 1]), Price(cells[start + 2]),
            Price(cells[start + 3]), Price(cells[start + 4]));
          if (prices.Cached > prices.Input || prices.Write30m > prices.Write12h) throw InvalidTable();
          return prices;
        }
      }
      if (catalog._rates.Count == before) throw InvalidTable();
    }
  }

  private static decimal Price(string cell)
  {
    if (!Regex.IsMatch(cell, @"\A\$(?:0|[1-9][0-9]{0,4})(?:\.[0-9]{1,8})?\z") ||
        !decimal.TryParse(cell.AsSpan(1), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) ||
        value is <= 0 or > 10000) throw InvalidTable();
    return value;
  }

  internal StatusbarCostRange? Quote(string? model, string? tier, string? retention, DateTimeOffset? when,
    long? input, long? cached, long? written, long? output)
  {
    if (model == null || input is not >= 0 || cached is not >= 0 || output is not >= 0 || cached > input ||
        written < 0 || written > input - cached || (written == null && input != cached)) return null;
    tier = tier switch { null or "auto" or "default" => "standard", "priority" => "fast", _ => tier };
    if (!_rates.TryGetValue((model, tier), out var prices)) return null;

    bool longContext = input > StatusbarPricingRule.ShortLimit;
    var amount = Cost(longContext ? prices.Long : prices.Short);
    if (!_hasPromotion || tier != "ultrafast" || model is not ("gpt-6.2-astra" or "gpt-6.2-sol") ||
        when < new DateTimeOffset(2027, 3, 1, 8, 0, 0, TimeSpan.Zero)) return amount;
    // After Pacific midnight, these two models move to six times Standard. Bound undated requests by both schedules.
    var standard = _rates[(model, "standard")];
    var regular = Cost(longContext ? standard.Long : standard.Short, 6);
    return when.HasValue ? regular : new StatusbarCostRange(Math.Min(amount.Low, regular.Low), Math.Max(amount.High, regular.High));

    StatusbarCostRange Cost(Prices rate, decimal multiplier = 1)
    {
      long writes = written ?? 0;
      decimal cost = (input.Value - cached.Value - writes) * rate.Input + cached.Value * rate.Cached + output.Value * rate.Output;
      decimal WithWrites(decimal unit) => (cost + writes * unit) * multiplier / 1000000m;
      return new(WithWrites(retention == "12h" ? rate.Write12h : rate.Write30m),
        WithWrites(retention == "30m" ? rate.Write30m : rate.Write12h));
    }
  }
}
