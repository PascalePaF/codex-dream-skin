using System.Text.RegularExpressions;

namespace CodexDreamSkin.Manager;

// The unit and the input threshold are part of the calculation, not presentation copy.
internal static class StatusbarPricingRule
{
  internal const int ShortLimit = 272_000;
  private const string Limit = @"(?:272K|272,?000)";
  private const string OldRule = @"Short context: (?:≤|<=)" + Limit +
    @" input tokens\. Long context: >" + Limit + @" input tokens\.";
  private const string NewRule = @"(?:For models and service tiers with Long rates, )?" +
    @"use Short for requests with (?:up to|at most) " + Limit +
    @" input tokens, including cached input\. Above " + Limit +
    @" input tokens, Long rates apply to all input and output tokens(?: in that request)?\.";
  private static readonly Regex Rule = new(@"\A(?:" + OldRule + "|" + NewRule + @")\z",
    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

  internal static bool IsSupported(ReadOnlySpan<string> section)
  {
    int matches = 0, units = 0;
    foreach (var line in section)
    {
      if (line.Length == 0 || line.StartsWith('|')) continue;
      if (line.StartsWith("Prices per ", StringComparison.OrdinalIgnoreCase))
      {
        if (line != "Prices per 1M tokens." || ++units != 1) return false;
      }
      if (!line.Contains("input tokens", StringComparison.OrdinalIgnoreCase)) continue;
      if (++matches != 1 || !Rule.IsMatch(Regex.Replace(line.Replace("**", ""), @"\s+", " "))) return false;
    }
    return matches == 1 && units == 1;
  }
}
