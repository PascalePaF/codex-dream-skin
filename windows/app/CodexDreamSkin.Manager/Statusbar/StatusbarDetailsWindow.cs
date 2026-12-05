using System.Drawing.Drawing2D;

namespace CodexDreamSkin.Manager;

internal abstract class NonActivatingStatusbarForm : Form
{
  protected NonActivatingStatusbarForm()
  {
    AutoScaleMode = AutoScaleMode.None;
    StartPosition = FormStartPosition.Manual;
    FormBorderStyle = FormBorderStyle.None;
    ShowInTaskbar = false;
    DoubleBuffered = true;
    SetStyle(ControlStyles.Selectable, false);
  }

  protected override bool ShowWithoutActivation => true;
  protected override CreateParams CreateParams
  {
    get
    {
      var p = base.CreateParams;
      p.ExStyle |= 0x08000000 | 0x80; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
      return p;
    }
  }

  protected override void WndProc(ref Message message)
  {
    if (message.Msg == 0x21) { message.Result = new IntPtr(3); return; } // WM_MOUSEACTIVATE: MA_NOACTIVATE, deliver click
    base.WndProc(ref message);
  }
}

internal sealed class StatusbarDetailsWindow : NonActivatingStatusbarForm
{
  private const int RowHeight = 25;
  private const string WindowUsage = "最近请求 / 窗口容量";
  private readonly Action _close;
  private readonly Action<StatusbarChip> _selectPage;
  private StatusbarDashboard? _data;
  private StatusbarType? _type;
  private StatusbarPalette _colors = StatusbarPalette.Dark;
  private StatusbarChip _page;
  private readonly List<(string? Section, StatusbarDetailRow? Value)> _lines = [];
  private double[] _speeds = [];
  private string? _capacity;
  private int _first, _visibleRows, _wheel, _activePoint = -1;
  private bool _compact;
  private Rectangle _closeBounds, _contextTab, _sessionTab, _previousPage, _nextPage, _plot;

  internal StatusbarDetailsWindow(Action close, Action<StatusbarChip> selectPage)
  {
    _close = close;
    _selectPage = selectPage;
    AccessibleRole = AccessibleRole.Pane;
  }

  private bool ContextPage => _page == StatusbarChip.Context;
  private bool HasCachedShare => ContextPage && _data?.CachedInputPercent is >= 0 and <= 100;
  private int HeadHeight => _compact ? 60 : ContextPage ? (HasCachedShare ? 154 : 116) :
    _speeds.Length > 0 ? 184 : 102;

  internal bool Display(IWin32Window owner, StatusbarWindowTarget target, Rectangle entry, Rectangle area,
    StatusbarChip page, StatusbarDashboard data, StatusbarType type, StatusbarPalette colors)
  {
    bool reset = _data == null || _page != page || _data.SourceLabel != data.SourceLabel;
    bool changed = reset || _colors != colors || _type != type || !ReferenceEquals(_data, data);
    _data = data; _page = page; _colors = colors; _type = type;
    if (reset) { _first = 0; _wheel = 0; _activePoint = -1; }
    if (changed)
    {
      _speeds = data.SpeedHistory.Where(value => value >= 0 && double.IsFinite(value)).TakeLast(14).ToArray();
      if (_activePoint >= _speeds.Length) _activePoint = -1;
      LoadLines();
    }
    _compact = false;
    int preferredHeight = type.Px(HeadHeight + RowHeight * Math.Max(1, _lines.Count) + 12);
    var next = Place(entry, area, type, preferredHeight);
    _compact = next.Height < type.Px(HeadHeight + RowHeight + 32);
    if (next.Width < type.Px(188) || next.Height < type.Px(HeadHeight + RowHeight + 8) ||
        !StatusbarForeground.CanPresent(target, next)) { Hide(); return false; }
    int naturalRows = (next.Height - type.Px(HeadHeight + 8)) / type.Px(RowHeight);
    bool pages = naturalRows < _lines.Count;
    if (pages && next.Height < type.Px(HeadHeight + RowHeight + 32)) { Hide(); return false; }
    _visibleRows = Math.Max(1, (next.Height - type.Px(HeadHeight + (pages ? 32 : 8))) / type.Px(RowHeight));
    _first = Math.Clamp(_first, 0, Math.Max(0, _lines.Count - _visibleRows));
    if (Bounds != next || Region == null)
    {
      Bounds = next;
      using var shape = StatusbarDraw.Capsule(ClientRectangle, type.Px(12));
      Region = new Region(shape);
      changed = true;
    }
    _closeBounds = new Rectangle(Width - type.Px(36), type.Px(8), type.Px(27), type.Px(26));
    int tabWidth = Math.Min(type.Px(94), (_closeBounds.Left - type.Px(18)) / 2);
    _contextTab = new Rectangle(type.Px(9), type.Px(7), tabWidth, type.Px(28));
    _sessionTab = new Rectangle(_contextTab.Right + type.Px(3), _contextTab.Top, tabWidth, _contextTab.Height);
    _previousPage = pages ? new Rectangle(Width - type.Px(83), Height - type.Px(30), type.Px(32), type.Px(25)) : default;
    _nextPage = pages ? new Rectangle(Width - type.Px(45), Height - type.Px(30), type.Px(32), type.Px(25)) : default;
    _plot = !ContextPage && !_compact && _speeds.Length > 0 ?
      Rectangle.FromLTRB(type.Px(26), type.Px(133), Width - type.Px(25), type.Px(165)) : default;
    AccessibleName = ContextPage ? "上下文窗口" : "会话统计";
    if (changed)
      AccessibleDescription = data.SourceLabel + "，" + string.Join("，",
        (ContextPage ? data.ContextRows : data.SessionRows).Select(row => row.Label + " " + row.Value));
    if (!Visible) Show(owner);
    if (changed) Invalidate();
    return true;
  }

  private void LoadLines()
  {
    _lines.Clear();
    _capacity = null;
    string? section = null;
    foreach (var row in ContextPage ? _data!.ContextRows : _data!.SessionRows)
    {
      if (ContextPage && row.Label == WindowUsage) { _capacity = row.Value; continue; }
      if (row.Section is { Length: > 0 } group && group != section) _lines.Add((group, null));
      section = row.Section;
      _lines.Add((null, row));
    }
  }

  internal static Rectangle Place(Rectangle entry, Rectangle area, StatusbarType type, int height)
  {
    area.Inflate(-type.Px(5), -type.Px(5));
    int gap = type.Px(5);
    int above = Math.Max(0, entry.Top - gap - area.Top);
    int below = Math.Max(0, area.Bottom - entry.Bottom - gap);
    bool useAbove = height <= above || above >= below;
    int h = Math.Min(height, useAbove ? above : below);
    int w = Math.Min(Math.Max(0, area.Width), type.Px(350));
    int x = Math.Clamp(entry.Left, area.Left, Math.Max(area.Left, area.Right - w));
    return new Rectangle(x, useAbove ? entry.Top - gap - h : entry.Bottom + gap, w, h);
  }

  protected override void OnPaint(PaintEventArgs e)
  {
    if (_type is not { } t || _data is not { } data) return;
    var g = e.Graphics;
    g.SmoothingMode = SmoothingMode.AntiAlias;
    g.Clear(_colors.Surface);
    using var edge = new Pen(_colors.Border, Math.Max(1, t.Scale));
    using var panel = StatusbarDraw.Capsule(ClientRectangle, t.Px(12));
    g.DrawPath(edge, panel);
    DrawTab(g, _contextTab, "上下文窗口", ContextPage, t);
    DrawTab(g, _sessionTab, "会话统计", !ContextPage, t);
    using (var mark = new Pen(_colors.Muted, Math.Max(1.3f, t.Scale)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
    {
      var center = new Point(_closeBounds.X + _closeBounds.Width / 2, _closeBounds.Y + _closeBounds.Height / 2);
      int n = t.Px(4);
      g.DrawLine(mark, center.X - n, center.Y - n, center.X + n, center.Y + n);
      g.DrawLine(mark, center.X + n, center.Y - n, center.X - n, center.Y + n);
    }
    int margin = t.Px(15);
    int right = Width - margin;
    if (_compact)
    {
      DrawText(g, ContextPage ? (data.ContextValue + "   " + _capacity) : data.SpeedValue,
        t.Strong, Rectangle.FromLTRB(margin, t.Px(37), right, t.Px(55)), _colors.Green);
    }
    else
    {
      DrawText(g, ContextPage ? "已使用" : "最近输出速度", t.Normal,
        new Rectangle(margin, t.Px(44), t.Px(92), t.Px(18)), _colors.Muted);
      DrawText(g, data.SourceLabel, t.Small,
        Rectangle.FromLTRB(margin + t.Px(95), t.Px(44), right, t.Px(62)), _colors.Muted, true);
      var hero = ContextPage ? data.ContextValue : data.SpeedValue;
      int badgeWidth = Math.Min(right - margin, StatusbarDraw.TextWidth(hero, t.Heading) + t.Px(4));
      DrawText(g, hero, t.Heading, new Rectangle(margin, t.Px(62), badgeWidth, t.Px(29)), _colors.Green);
      if (ContextPage)
      {
        if (!string.IsNullOrWhiteSpace(_capacity))
          DrawText(g, _capacity, t.Normal, Rectangle.FromLTRB(margin + badgeWidth + t.Px(6), t.Px(63),
            right, t.Px(89)), _colors.Key, true);
        if (data.ContextPercent is { } used)
          StatusbarDraw.Band(g, new(margin, t.Px(95), right - margin, t.Px(6)), used, _colors.Border, _colors.Green);
        if (HasCachedShare)
        {
          double cached = data.CachedInputPercent!.Value;
          DrawText(g, "复用输入 / 新输入", t.Small, new(margin, t.Px(113), t.Px(110), t.Px(17)), _colors.Muted);
          DrawText(g, Percent(cached) + " / " + Percent(100 - cached), t.Strong,
            Rectangle.FromLTRB(margin + t.Px(115), t.Px(113), right, t.Px(130)), _colors.Key, true);
          StatusbarDraw.Band(g, new(margin, t.Px(135), right - margin, t.Px(5)), cached, _colors.Fresh, _colors.Green);
        }
      }
      else if (!_plot.IsEmpty) DrawTrend(g, t);
    }

    int y = t.Px(HeadHeight), h = t.Px(RowHeight);
    g.DrawLine(edge, margin, y - t.Px(3), right, y - t.Px(3));
    if (_lines.Count == 0)
      DrawText(g, "等待会话数据", t.Normal, new(margin, y, right - margin, h), _colors.Muted);
    for (int i = _first; i < Math.Min(_lines.Count, _first + _visibleRows); i++, y += h)
    {
      var line = _lines[i];
      if (line.Section is { } title)
      {
        DrawText(g, title, t.Strong, new(margin, y, right - margin, h), _colors.Green);
        continue;
      }
      var row = line.Value!;
      int rowEnd = right;
      if (row.Percent is { } pct && double.IsFinite(pct) && !row.Value.Contains('%'))
      {
        int col = t.Px(45);
        DrawText(g, Percent(pct), t.Strong, Rectangle.FromLTRB(rowEnd - col, y, rowEnd, y + h), _colors.Key, true);
        rowEnd -= col + t.Px(7);
      }
      int valueWidth = Math.Min(StatusbarDraw.TextWidth(row.Value, t.Normal) + t.Px(3), (rowEnd - margin) * 60 / 100);
      DrawText(g, row.Label, t.Normal, Rectangle.FromLTRB(margin, y, rowEnd - valueWidth - t.Px(6), y + h), _colors.Muted);
      DrawText(g, row.Value, t.Normal, Rectangle.FromLTRB(rowEnd - valueWidth, y, rowEnd, y + h), _colors.Key, true);
    }
    if (!_nextPage.IsEmpty)
    {
      DrawText(g, $"{_first + 1}–{Math.Min(_lines.Count, _first + _visibleRows)} / {_lines.Count}", t.Small,
        new(margin, _nextPage.Y, _previousPage.Left - margin, _nextPage.Height), _colors.Muted);
      DrawPageArrow(g, _previousPage, false, _first > 0, t);
      DrawPageArrow(g, _nextPage, true, _first + _visibleRows < _lines.Count, t);
    }
  }

  private static void DrawText(Graphics g, string text, Font font, Rectangle bounds, Color ink, bool right = false)
  {
    if (bounds.Width > 0 && bounds.Height > 0)
      TextRenderer.DrawText(g, text, font, bounds, ink, StatusbarDraw.TextFlags | (right ? TextFormatFlags.Right : 0));
  }

  private static string Percent(double value) => Math.Clamp(value, 0, 100).ToString("0.#",
    System.Globalization.CultureInfo.InvariantCulture) + "%";

  private void DrawTab(Graphics g, Rectangle bounds, string label, bool active, StatusbarType t)
  {
    if (active)
    {
      using var path = StatusbarDraw.Capsule(bounds, t.Px(8));
      using var fill = new SolidBrush(_colors.SpeedFill);
      g.FillPath(fill, path);
      using var underline = new Pen(_colors.Green, Math.Max(1.5f, 1.6f * t.Scale));
      g.DrawLine(underline, bounds.Left + t.Px(13), bounds.Bottom - 1, bounds.Right - t.Px(13), bounds.Bottom - 1);
    }
    TextRenderer.DrawText(g, label, active ? t.Strong : t.Normal, bounds, active ? _colors.Green : _colors.Muted,
      StatusbarDraw.TextFlags | TextFormatFlags.HorizontalCenter);
  }

  private void DrawPageArrow(Graphics g, Rectangle b, bool next, bool enabled, StatusbarType t)
  {
    int x = b.X + b.Width / 2, y = b.Y + b.Height / 2, d = t.Px(3);
    using var p = new Pen(enabled ? _colors.Key : _colors.Border, Math.Max(1.4f, t.Scale));
    int s = next ? 1 : -1;
    g.DrawLines(p, new Point[] { new(x - d, y - s * d / 2), new(x, y + s * d / 2), new(x + d, y - s * d / 2) });
  }

  internal static int TrendPoint(Rectangle plot, Point cursor, int count)
  {
    if (count == 0 || plot.Width < 2 || !plot.Contains(cursor)) return -1;
    return Math.Clamp((int)Math.Round((cursor.X - plot.Left) * (count - 1d) / (plot.Width - 1)), 0, count - 1);
  }

  private void DrawTrend(Graphics g, StatusbarType t)
  {
    var chart = Rectangle.FromLTRB(t.Px(15), t.Px(99), Width - t.Px(15), t.Px(175));
    using var card = StatusbarDraw.Capsule(chart, t.Px(7));
    using var fill = new SolidBrush(_colors.ChartFill);
    g.FillPath(fill, card);
    DrawText(g, "近 " + _speeds.Length + " 次", t.Small,
      new(_plot.Left, chart.Top + t.Px(5), t.Px(75), t.Px(19)), _colors.Muted);
    string reading = _activePoint >= 0 ? $"第 {_activePoint + 1} 次 · {_speeds[_activePoint].ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)} tok/s" :
      _data?.AverageSpeedValue is { } average ? "均速 " + average : "";
    DrawText(g, reading, t.Small, Rectangle.FromLTRB(_plot.Left + t.Px(76), chart.Top + t.Px(5),
      _plot.Right, chart.Top + t.Px(24)), _activePoint >= 0 ? _colors.Green : _colors.Muted, true);
    double min = _speeds.Min(), max = _speeds.Max();
    float dx = _plot.Width - 1, dy = _plot.Height - 1;
    var points = _speeds.Select((speed, i) => new PointF(
      _plot.Left + (_speeds.Length == 1 ? dx / 2 : i * dx / (_speeds.Length - 1)),
      _plot.Bottom - 1 - (float)((max > min ? (speed - min) / (max - min) : .5) * dy))).ToArray();
    if (points.Length >= 2)
    {
      using var path = new GraphicsPath();
      path.AddLines(points);
      path.AddLine(points[^1], new PointF(points[^1].X, _plot.Bottom));
      path.AddLine(new PointF(points[^1].X, _plot.Bottom), new PointF(points[0].X, _plot.Bottom));
      path.CloseFigure();
      using var shade = new LinearGradientBrush(_plot, Color.FromArgb(60, _colors.Green),
        Color.FromArgb(2, _colors.Green), LinearGradientMode.Vertical);
      if (!SystemInformation.HighContrast) g.FillPath(shade, path);
      using var line = new Pen(_colors.Green, Math.Max(1.7f, 1.6f * t.Scale)) { LineJoin = LineJoin.Round };
      g.DrawLines(line, points);
    }
    int focus = _activePoint >= 0 ? _activePoint : points.Length - 1;
    if (_activePoint >= 0)
    {
      using var guide = new Pen(_colors.Muted, Math.Max(1, t.Scale)) { DashStyle = DashStyle.Dot };
      g.DrawLine(guide, points[focus].X, _plot.Top, points[focus].X, _plot.Bottom);
    }
    using var mark = new SolidBrush(_colors.Green);
    float radius = t.Px(_activePoint >= 0 ? 3 : 2);
    g.FillEllipse(mark, points[focus].X - radius, points[focus].Y - radius, 2 * radius, 2 * radius);
  }

  protected override void OnMouseMove(MouseEventArgs e)
  {
    base.OnMouseMove(e);
    int next = TrendPoint(_plot, e.Location, _speeds.Length);
    if (next != _activePoint) { _activePoint = next; Invalidate(); }
    bool action = _contextTab.Contains(e.Location) || _sessionTab.Contains(e.Location) || _closeBounds.Contains(e.Location) ||
      _previousPage.Contains(e.Location) || _nextPage.Contains(e.Location);
    Cursor = action ? Cursors.Hand : next >= 0 ? Cursors.Cross : Cursors.Default;
  }

  protected override void OnMouseLeave(EventArgs e)
  {
    base.OnMouseLeave(e);
    if (_activePoint >= 0) { _activePoint = -1; Invalidate(); }
  }

  protected override void OnMouseUp(MouseEventArgs e)
  {
    base.OnMouseUp(e);
    if (e.Button != MouseButtons.Left) return;
    if (_contextTab.Contains(e.Location)) _selectPage(StatusbarChip.Context);
    else if (_sessionTab.Contains(e.Location)) _selectPage(StatusbarChip.Session);
    else if (_closeBounds.Contains(e.Location)) _close();
    else if (_previousPage.Contains(e.Location)) ScrollBy(-_visibleRows);
    else if (_nextPage.Contains(e.Location)) ScrollBy(_visibleRows);
  }

  protected override void OnMouseWheel(MouseEventArgs e)
  {
    base.OnMouseWheel(e);
    if (_nextPage.IsEmpty) return;
    _wheel += e.Delta;
    int steps = _wheel / 120;
    _wheel %= 120;
    if (steps != 0) ScrollBy(-steps * 2);
  }

  private void ScrollBy(int count)
  {
    int next = Math.Clamp(_first + count, 0, Math.Max(0, _lines.Count - _visibleRows));
    if (_first == next) return;
    _first = next;
    Invalidate();
  }

  protected override AccessibleObject CreateAccessibilityInstance() => new PanelAccessible(this);

  private sealed class PanelAccessible(StatusbarDetailsWindow view) : ControlAccessibleObject(view)
  {
    private readonly AccessibleObject[] _items = [new PanelAction(view, 0), new PanelAction(view, 1), new PanelAction(view, 2)];
    public override int GetChildCount() => view.Visible ? _items.Length : 0;
    public override AccessibleObject? GetChild(int index) => index >= 0 && index < GetChildCount() ? _items[index] : null;
  }

  private sealed class PanelAction(StatusbarDetailsWindow view, int index) : AccessibleObject
  {
    public override AccessibleRole Role => index == 2 ? AccessibleRole.PushButton : AccessibleRole.PageTab;
    public override AccessibleObject? Parent => view.AccessibilityObject;
    public override string? Name { get => index switch { 0 => "上下文窗口", 1 => "会话统计", _ => "关闭详情" }; set { } }
    public override string? DefaultAction => index == 2 ? "关闭" : "切换页签";
    public override Rectangle Bounds => view.RectangleToScreen(index switch { 0 => view._contextTab, 1 => view._sessionTab, _ => view._closeBounds });
    public override AccessibleStates State => index < 2 && (index == 0) == view.ContextPage ? AccessibleStates.Selected : AccessibleStates.None;
    public override void DoDefaultAction()
    {
      if (view.IsHandleCreated && !view.IsDisposed)
        view.BeginInvoke(new Action(() => { if (index == 2) view._close(); else view._selectPage(index == 0 ? StatusbarChip.Context : StatusbarChip.Session); }));
    }
  }
}
