using System.Runtime.CompilerServices;
using System.Windows.Media;

namespace CodexDreamSkin.Manager;

// WPF closes the file on Close(), but its native media graph can remain
// allocated until the managed player is collected. A quick sequence of
// switches allocates very little managed memory. Account for a conservative
// 1 MiB per decoder so the runtime can schedule collections on its own.
// Shared drawings and additional views of a player add no extra pressure.
internal sealed class DecoderMemory
{
  private static readonly ConditionalWeakTable<MediaPlayer, DecoderMemory> Decoders = new();
  private const long Estimate = 1L * 1024 * 1024;
  private DecoderMemory() => GC.AddMemoryPressure(Estimate);
  ~DecoderMemory() => GC.RemoveMemoryPressure(Estimate);

  internal static MediaPlayer CreatePlayer()
  {
    var player = new MediaPlayer();
    Decoders.Add(player, new DecoderMemory());
    return player;
  }
}
