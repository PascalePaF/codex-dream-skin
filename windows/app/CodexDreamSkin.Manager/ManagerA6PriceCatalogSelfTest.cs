namespace CodexDreamSkin.Manager;

internal static class ManagerA6PriceCatalogSelfTest
{
  internal static void Run()
  {
    const string astra = "gpt-6.3-astra", sol = "gpt-6.2-sol";
    var catalog = StatusbarPriceCatalog.Bundled;
    var source = StatusbarPriceCatalog.Snapshot.ReplaceLineEndings("\n");
    var cutoff = new DateTimeOffset(2027, 3, 1, 8, 0, 0, TimeSpan.Zero);
    var oldRule = source.Split('\n').Single(line => line.StartsWith("Short context:", StringComparison.Ordinal));
    const string movedRule = "Use **Short** for requests with up to 272,000 input tokens, including cached input. " +
      "Above 272,000 input tokens, Long rates apply to all input and output tokens.";
    var without = source.Replace(oldRule, "");
    var moved = without.Replace("Prices per", movedRule + "\n\nSpeed\n\nPrices per");
    Check(catalog.SameRates(StatusbarPriceCatalog.Parse(moved)) &&
      catalog.SameRates(StatusbarPriceCatalog.Parse(moved.Replace("up to", "at most").Replace("272,000", "272000"))) &&
      catalog.SameRates(StatusbarPriceCatalog.Parse(moved.Replace(movedRule, oldRule))) &&
      catalog.SameRates(StatusbarPriceCatalog.Parse(source.Replace(oldRule, movedRule))), "Independent context rule and layout");
    foreach (var invalid in new[] { without, moved.Replace("Above 272,000", "Above 270,000"),
      moved.Replace("including cached", "excluding cached"), moved.Replace("input and output", "output"),
      moved.Replace("Speed", oldRule), moved.Replace("Speed", "Prices per 1K tokens.") }) Reject(invalid);
    StatusbarCostRange? Cost(string model, string? tier = null, string? retention = "30m", DateTimeOffset? when = null) =>
      catalog.Quote(model, tier, retention, when, 1000, 200, 100, 50);

    Check(catalog.ModelCount == 8 && catalog.SameRates(StatusbarPriceCatalog.Parse(source)) &&
      catalog.SameRates(StatusbarPriceCatalog.Parse("\uFEFF" + source.Replace("$8.00", "$8.000").ReplaceLineEndings("\r\n"))),
      "Offline snapshot, decimal precision and line endings");
    Check(Cost(astra) == new StatusbarCostRange(.00868m, .00868m) &&
      Cost(astra, "auto", null) == new StatusbarCostRange(.00868m, .00968m) &&
      Cost(astra, "fast")?.Low == .01736m && Cost(astra, "priority") == Cost(astra, "fast") &&
      Cost(astra, "batch")?.Low == .00434m && Cost(astra, "flex") == null && Cost(astra, "ultrafast") == null,
      "Astra 6.3 exposes only its own three published tiers");
    Check(Cost("gpt-6-sol")?.Low == .00219m && Cost("gpt-6-luna", "flex")?.Low == .00005475m &&
      Cost("gpt-6-astra", "ultrafast")?.Low == .06570m && Cost("gpt-6.1-terra", "ultrafast") == null,
      "Distinct older prices, fractional cache writes and tier eligibility");
    Check(catalog.Quote(astra, "default", null, null, 272000, 272000, null, 1000)?.Low == .1488m &&
      catalog.Quote(astra, "standard", null, null, 272001, 272001, null, 1000)?.Low == .2776008m &&
      catalog.Quote(astra, null, null, null, 1000000, 200000, 100000, 100000) == new StatusbarCostRange(19.36m, 21.36m),
      "The complete request switches to the long-context columns after 272000 input tokens");
    Check(Cost(sol, "ultrafast", when: cutoff.AddTicks(-1))?.High == .00651m &&
      Cost(sol, "ultrafast", when: cutoff.ToOffset(TimeSpan.FromHours(-8)))?.Low == .01302m &&
      Cost(sol, "ultrafast", null) == new StatusbarCostRange(.00651m, .01452m) &&
      Cost("gpt-6.2-astra", "ultrafast", when: cutoff)?.Low == .05208m, "Pacific promotion boundary and missing timestamp");
    Check(Cost("gpt-6.3-astra-latest") == null && Cost("GPT-6.3-ASTRA") == null && Cost(astra, "unknown") == null &&
      catalog.Quote(astra, null, null, null, 100, 30, null, 2) == null &&
      catalog.Quote(astra, null, null, null, 100, 30, 71, 2) == null &&
      catalog.Quote(astra, null, null, null, 100, -1, 0, 2) == null, "Do not infer aliases or invalid usage");

    var noPromo = StatusbarPriceCatalog.Parse(string.Join("\n", source.Split('\n').Where(line => !line.StartsWith("Promotional"))));
    Check(!noPromo.SameRates(catalog) && noPromo.Quote(sol, "ultrafast", "30m", cutoff, 1000, 200, 100, 50)?.Low == .00651m,
      "The explicit table controls the price after the promotion notice is removed");
    var row = source.Split('\n').First(line => line.StartsWith("| " + astra, StringComparison.Ordinal));
    var updated = StatusbarPriceCatalog.Parse(source.Replace(row, row.Replace("$8.00", "$9.00")));
    Check(!catalog.SameRates(updated) && updated.Quote(astra, null, "30m", null, 1000, 200, 100, 50)?.Low == .00938m &&
      updated.Quote(astra, "priority", "30m", null, 1000, 200, 100, 50) == Cost(astra, "fast") &&
      updated.Quote(astra, null, "12h", null, 1000000, 0, 1000000, 0)?.Low == 40m, "Change one price independently");
    var added = row.Replace(astra, "gpt-7-astra");
    var expanded = StatusbarPriceCatalog.Parse(source.Replace(row, row + "\n" + added + "\n" + row.Replace(astra, "gpt-6.4-nova")));
    Check(expanded.ModelCount == 10 && !expanded.SameRates(catalog) &&
      expanded.Quote("gpt-7-astra", null, "30m", null, 1000, 200, 100, 50) == Cost(astra) &&
      expanded.Quote("gpt-7-astra", "fast", "30m", null, 1000, 200, 100, 50) == null &&
      expanded.Quote("gpt-6.4-nova", null, "30m", null, 1000, 200, 100, 50) == Cost(astra),
      "A new model needs an exact Standard row and each other tier needs its own row");

    foreach (var value in new[] { "€8.00", "8.00", "$1e2", "$1,50", "$0", "$-1", "$10001", "$0.000000001", "-" })
      Reject(source.Replace(row, row.Replace("$8.00", value)));
    foreach (var invalid in new[] { "", "<html>", source + '\0', source + source, source[..^20], source[..(source.Length / 2)],
      source.Replace("1M tokens", "1K tokens"), source.Replace("272K", "128K"), source.Replace("6×", "8×"),
      source.Replace("Long context output", "Long context input"), source.Replace("#### Flex", "#### Batch"),
      source.Replace(row + "\n", ""), source.Replace(row, row + "\n" + row), source.Replace(row, row[..^1]),
      source.Replace(row, row + "\n" + row.Replace(astra, astra + "-latest")),
      source.Replace("#### Flex", added + "\n\n#### Flex"), source + new string(' ', 256 * 1024) })
      Reject(invalid);
    var fast = source.Split('\n').First(line => line.StartsWith("| " + astra + " | $16.00", StringComparison.Ordinal));
    Reject(source.Replace(fast, fast + "\n" + added));
  }

  private static void Reject(string markdown)
  {
    try { StatusbarPriceCatalog.Parse(markdown); }
    catch (InvalidDataException) { return; }
    throw new InvalidOperationException("Malformed or incomplete text pricing table was accepted.");
  }

  private static void Check(bool valid, string message)
  {
    if (!valid) throw new InvalidOperationException("Statusbar price catalog: " + message);
  }
}
