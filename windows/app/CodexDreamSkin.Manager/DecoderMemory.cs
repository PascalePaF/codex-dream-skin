using System.Runtime.CompilerServices;
using System.Windows.Media;

namespace CodexDreamSkin.Manager;

// WPF closes the file on Close(), but its native media graph can remain
// allocated until the managed player is collected. A quick sequence of
// switches allocates very little managed memory. Estimate a double buffer
// from actual decoded pixels, never from the 4K source of a smaller proxy.
// The runtime chooses collection timing. Shared views add no extra pressure.
internal sealed class DecoderMemory
{
  private static readonly ConditionalWeakTable<MediaPlayer, DecoderMemory> Decoders = new();
  private const long Minimum = 1024 * 1024;
  private long _pressure = Minimum;
  private DecoderMemory() => GC.AddMemoryPressure(Minimum);
  ~DecoderMemory() => GC.RemoveMemoryPressure(_pressure);
  internal static long Estimate(Size pixels) =>
    Math.Clamp(8L * pixels.Width * pixels.Height, Minimum, 64L * Minimum);

  // Account only once per player on its dispatcher thread, after MediaOpened.
  internal static void Account(MediaPlayer player, Size pixels)
  {
    if (!Decoders.TryGetValue(player, out var memory)) return;
    var bytes = Estimate(pixels);
    if (bytes <= memory._pressure) return;
    GC.AddMemoryPressure(bytes - memory._pressure);
    memory._pressure = bytes;
  }

  internal static MediaPlayer CreatePlayer()
  {
    var player = new MediaPlayer();
    Decoders.Add(player, new DecoderMemory());
    return player;
  }
}
