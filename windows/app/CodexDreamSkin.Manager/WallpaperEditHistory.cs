namespace CodexDreamSkin.Manager;

// One immutable draft and bounded session history per library identity. A
// gesture may cross many values, but records its beginning and end only once.
internal sealed class WallpaperEditHistory
{
  private readonly List<WallpaperPresentation> _undo = new();
  private readonly List<WallpaperPresentation> _redo = new();
  private WallpaperPresentation? _editBefore;
  private int _editDepth;
  public WallpaperPresentation Current { get; private set; }
  public int Capacity { get; private set; }
  public bool IsEditing => _editDepth > 0;
  public bool CanUndo => _undo.Count > 0 || (_editBefore is not null && _editBefore != Current);
  public bool CanRedo => !(_editBefore is not null && _editBefore != Current) && _redo.Count > 0;

  public WallpaperEditHistory(WallpaperPresentation initial, int capacity = 20)
  { initial.Validate(); Current = initial; SetCapacity(capacity); }

  public void SetCapacity(int capacity)
  {
    if (capacity is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(capacity));
    Capacity = capacity; Trim(_undo); Trim(_redo);
  }
  public void BeginEdit()
  { if (_editDepth++ == 0) _editBefore = Current; }
  public void EndEdit(bool all = false)
  {
    if (_editDepth == 0) return;
    _editDepth = all ? 0 : _editDepth - 1;
    if (_editDepth != 0) return;
    if (_editBefore is { } before && before != Current) { Push(_undo, before); _redo.Clear(); }
    _editBefore = null;
  }
  public bool Set(WallpaperPresentation next)
  {
    next.Validate();
    if (next == Current) return false;
    if (!IsEditing) { Push(_undo, Current); _redo.Clear(); }
    Current = next; return true;
  }
  public bool Undo()
  {
    EndEdit(all: true);
    if (_undo.Count == 0) return false;
    Push(_redo, Current); Current = Pop(_undo); return true;
  }
  public bool Redo()
  {
    EndEdit(all: true);
    if (_redo.Count == 0) return false;
    Push(_undo, Current); Current = Pop(_redo); return true;
  }
  private void Push(List<WallpaperPresentation> values, WallpaperPresentation value)
  { values.Add(value); Trim(values); }
  private void Trim(List<WallpaperPresentation> values)
  { if (values.Count > Capacity) values.RemoveRange(0, values.Count - Capacity); }
  private static WallpaperPresentation Pop(List<WallpaperPresentation> values)
  { var value = values[^1]; values.RemoveAt(values.Count - 1); return value; }
}
