using System.Windows.Media;

namespace CodexDreamSkin.Manager;

internal sealed class WallpaperCard : ObservableState
{
  private WallpaperItem _item;
  private ImageSource? _thumbnail;
  private bool _unavailable;
  private bool _isSelected;
  private bool _isMarked;
  private bool _isCurrent;
  public WallpaperCard(WallpaperItem item) : this(item, WallpaperThumbnailSource.Read(item)) { }
  internal WallpaperCard(WallpaperItem item, WallpaperThumbnailSource source, string? key = null)
  { _item = item; Key = key ?? WallpaperLibraryState.KeyFor(item); ThumbnailSource = source; }
  internal string Key { get; }
  public WallpaperItem Item => _item;
  public string Name => Item.Name;
  public string Detail => Item.ProjectType is { } type ? "Wallpaper Engine · " + WorkshopProjectedCover.Label(type) + " · " +
    (type == WorkshopProjectType.Web && Item.WallpaperEngineReference?.RenderedVideoPath is not null ? "已录制视频" :
      Item.ProjectCoverPath is null ? "暂无封面" : "工坊封面")
    : Item.WallpaperEngineReference?.RenderedVideoPath is not null && Item.Kind == WallpaperKind.Scene
    ? $"Wallpaper Engine · 静态图与动态视频 · {Item.WallpaperEngineReference.RenderedWidth} × {Item.WallpaperEngineReference.RenderedHeight}"
    : Item.WallpaperEngineReference is { RenderedWidth: > 0, RenderedHeight: > 0 } reference
    ? $"Wallpaper Engine · 场景静态图 · {reference.RenderedWidth} × {reference.RenderedHeight}"
    : Item.Kind == WallpaperKind.Scene ? "Wallpaper Engine · 封面 · 完整预览待生成"
    : $"{Item.SourceLabel} · {Item.SizeLabel}";
  public ImageSource? Thumbnail
  {
    get => _thumbnail;
    internal set { if (value != null) ThumbnailUnavailable = false; Set(ref _thumbnail, value); }
  }
  public bool ThumbnailUnavailable { get => _unavailable; internal set => Set(ref _unavailable, value); }
  public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
  public bool IsMarked { get => _isMarked; set => Set(ref _isMarked, value); }
  public bool IsCurrent { get => _isCurrent; internal set => Set(ref _isCurrent, value); }
  internal WallpaperThumbnailSource ThumbnailSource { get; private set; }
  internal long ThumbnailRevision { get; private set; }

  internal bool Refresh(WallpaperItem item, WallpaperThumbnailSource source)
  {
    var mediaChanged = !ThumbnailSource.SameAs(source) || Item.Kind != item.Kind;
    var before = Item;
    var oldReference = before.WallpaperEngineReference;
    var newReference = item.WallpaperEngineReference;
    if (!string.Equals(before.Path, item.Path, StringComparison.OrdinalIgnoreCase) || before.Name != item.Name ||
        before.Extension != item.Extension || before.Kind != item.Kind || before.Source != item.Source ||
        before.Length != item.Length || before.LastWriteTime != item.LastWriteTime ||
        before.ProjectType != item.ProjectType || before.ProjectCoverPath != item.ProjectCoverPath ||
        oldReference?.WorkshopId != newReference?.WorkshopId || oldReference?.WorkshopRoot != newReference?.WorkshopRoot ||
        oldReference?.RelativePath != newReference?.RelativePath || oldReference?.Name != newReference?.Name ||
        oldReference?.RenderedImagePath != newReference?.RenderedImagePath ||
        oldReference?.RenderedImageSha256 != newReference?.RenderedImageSha256 || oldReference?.RenderedVideoPath != newReference?.RenderedVideoPath ||
        oldReference?.RenderedVideoSha256 != newReference?.RenderedVideoSha256)
    {
      _item = item; Changed(nameof(Item));
      if (before.Name != item.Name) Changed(nameof(Name));
      if (before.SourceLabel != item.SourceLabel || before.SizeLabel != item.SizeLabel || before.ProjectCoverPath != item.ProjectCoverPath ||
          oldReference?.RenderedImageSha256 != newReference?.RenderedImageSha256 ||
          oldReference?.RenderedVideoSha256 != newReference?.RenderedVideoSha256 ||
          oldReference?.RenderedWidth != newReference?.RenderedWidth || oldReference?.RenderedHeight != newReference?.RenderedHeight)
        Changed(nameof(Detail));
    }
    if (mediaChanged)
    {
      ThumbnailSource = source; ThumbnailRevision++; Thumbnail = null; ThumbnailUnavailable = false;
    }
    return mediaChanged || before.WallpaperEngineReference?.RenderedVideoSha256 != item.WallpaperEngineReference?.RenderedVideoSha256;
  }
}

internal sealed record LibraryGroup(string Id, string Name)
{
  public bool IsCustom => !WallpaperLibraryState.IsBuiltInGroup(Id);
  public bool CanEditMembers => IsCustom || Id == WallpaperLibraryState.FavoritesGroupId;
}
