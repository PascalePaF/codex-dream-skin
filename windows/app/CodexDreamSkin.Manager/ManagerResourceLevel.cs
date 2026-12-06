namespace CodexDreamSkin.Manager;

internal enum ResourceLoadLevel { Unknown, Normal, Elevated, High, Critical }

internal static class ManagerResourceLevel
{
  internal static ResourceLoadLevel ForPercent(double? percent) => percent switch
  {
    >= 0 and < 20 => ResourceLoadLevel.Normal,
    >= 20 and < 50 => ResourceLoadLevel.Elevated,
    >= 50 and < 80 => ResourceLoadLevel.High,
    >= 80 and <= 100 => ResourceLoadLevel.Critical,
    _ => ResourceLoadLevel.Unknown
  };

  internal static ResourceLoadLevel ForMemory(long? bytes) => bytes switch
  {
    null or < 0 => ResourceLoadLevel.Unknown,
    < 512L * 1024 * 1024 => ResourceLoadLevel.Normal,
    < 1024L * 1024 * 1024 => ResourceLoadLevel.Elevated,
    < 2L * 1024 * 1024 * 1024 => ResourceLoadLevel.High,
    _ => ResourceLoadLevel.Critical
  };
}
