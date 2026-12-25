using System.Buffers.Binary;

namespace CodexDreamSkin.Manager;

// MF_PD_DURATION describes the presentation, including a longer audio tail.
// For a muted copy only, prove the shorter constant-rate video length from
// independent MP4 tables. Unsupported layouts keep the ordinary checks.
internal static class Mp4PlaybackTiming
{
  private readonly record struct Box(string Type, long Start, long End);

  internal static int? VideoFrames(string path, TimeSpan duration, double fps)
  {
    try
    {
      SettingsStore.EnsureNoReparsePoints(path);
      using var file = File.OpenRead(path);
      return VideoFrames(file, duration, fps);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
  }

  internal static int? VideoFrames(Stream file, TimeSpan duration, double fps)
  {
    try
    {
      if (!file.CanSeek || file.Length is < 8 or > 512L * 1024 * 1024 ||
          !double.IsFinite(fps) || fps is < 1 or > 120) return null;
      int remaining = 2048;
      uint Field(Box box, int offset)
      {
        if (box.End - box.Start < offset + 4) throw new InvalidDataException();
        Span<byte> value = stackalloc byte[4];
        file.Position = box.Start + offset;
        file.ReadExactly(value);
        return BinaryPrimitives.ReadUInt32BigEndian(value);
      }
      // Fixed nesting, short headers only. Skip the entire mdat payload.
      List<Box> Children(Box box)
      {
        var children = new List<Box>();
        Span<byte> header = stackalloc byte[8];
        for (long p = box.Start; p < box.End;)
        {
          if (--remaining < 0 || box.End - p < 8) throw new InvalidDataException();
          file.Position = p;
          file.ReadExactly(header);
          long length = BinaryPrimitives.ReadUInt32BigEndian(header);
          if (length < 8 || length > box.End - p) throw new InvalidDataException();
          children.Add(new(System.Text.Encoding.ASCII.GetString(header[4..]), p + 8, p + length));
          p += length;
        }
        return children;
      }
      static Box One(List<Box> entries, string type) => entries.Single(b => b.Type == type);
      var top = Children(new("", 0, file.Length));
      if (top[0].Type != "ftyp" || top.Any(b => b.Type == "moof")) return null;
      var movie = Children(One(top, "moov"));
      if (movie.Any(b => b.Type == "mvex")) return null;
      var header = One(movie, "mvhd");
      var scale = Field(header, 12);
      var length = Field(header, 16);
      if (Field(header, 0) != 0 || scale == 0 || length == 0 ||
          Math.Abs(length / (double)scale - duration.TotalSeconds) > .001) return null;
      int? count = null;
      bool audioTail = false;
      foreach (var track in movie.Where(b => b.Type == "trak"))
      {
        var entries = Children(track);
        var media = Children(One(entries, "mdia"));
        var handler = Field(One(media, "hdlr"), 8);
        const uint Video = 0x76696465, Audio = 0x736f756e; // vide, soun
        if (handler != Video && handler != Audio) continue;
        var tkhd = One(entries, "tkhd");
        var mdhd = One(media, "mdhd");
        if ((Field(tkhd, 0) >> 24) != 0 || Field(mdhd, 0) != 0) return null;
        var trackLength = Field(tkhd, 20);
        var units = Field(mdhd, 12);
        var ticks = Field(mdhd, 16);
        if (units == 0 || ticks == 0 || Math.Abs(ticks / (double)units * scale - trackLength) > 1.001) return null;
        if (handler == Audio)
        {
          if (audioTail || trackLength != length) return null;
          audioTail = true;
          continue;
        }
        if (count.HasValue || trackLength >= length || (length - trackLength) / (double)scale > .1) return null;
        var tables = Children(One(Children(One(media, "minf")), "stbl"));
        var time = One(tables, "stts");
        var sizes = One(tables, "stsz");
        if (time.End - time.Start != 16 || Field(time, 0) != 0 || Field(time, 4) != 1 ||
            Field(sizes, 0) != 0) return null;
        var frames = Field(time, 8);
        var delta = Field(time, 12);
        if (frames is 0 or > 36002 || delta == 0 || (long)frames * delta != ticks ||
            Field(sizes, 8) != frames || sizes.End - sizes.Start != 12 + (Field(sizes, 4) == 0 ? 4L * frames : 0L) ||
            Math.Abs(frames / fps - ticks / (double)units) > .001 ||
            (duration.TotalSeconds - frames / fps) is <= 0 or > .1) return null;
        if (entries.Any(b => b.Type == "edts"))
        {
          var edit = One(Children(One(entries, "edts")), "elst");
          if (edit.End - edit.Start != 20 || Field(edit, 0) != 0 || Field(edit, 4) != 1 ||
              Field(edit, 8) != trackLength || Field(edit, 12) > 4L * delta || Field(edit, 16) != 65536) return null;
        }
        count = (int)frames;
      }
      return audioTail ? count : null;
    }
    catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException or NotSupportedException)
    { return null; }
  }
}
