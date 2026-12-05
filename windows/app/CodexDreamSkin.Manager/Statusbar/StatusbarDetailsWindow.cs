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
  private const int RowHeight = 26;
  private readonly Action _close;
  private StatusbarDashboard? _data;
  private StatusbarType? _type;
  private StatusbarPalette _colors = StatusbarPalette.Dark;
  private StatusbarChip _chip;
  private int _first, _visibleRows, _wheel;
  private Rectangle _closeBounds, _previousPage, _nextPage;

  internal StatusbarDetailsWindow(Action close)
  {
    _close = close;
    AccessibleRole = AccessibleRole.Pane;
  }

  private IReadOnlyList<StatusbarDetailRow> Rows => _chip == StatusbarChip.Context ? _data!.ContextRows : _data!.SessionRows;
  private bool HasTrend => _chip == StatusbarChip.Session && _data!.SpeedHistory.Count >= 2;
  private int HeadHeight => _chip == StatusbarChip.Context || !HasTrend ? 88 : 134;

  internal bool Display(IWin32Window owner, Rectangle entry, Rectangle area, StatusbarChip chip,
    StatusbarDashboard data, StatusbarType type, StatusbarPalette colors)
  {
    bool reset = _data == null || _chip != chip || _data.SourceLabel != data.SourceLabel || !Visible;
    bool changed = reset || _colors != colors || _type != type || !ReferenceEquals(_data, data);
    _data = data; _chip = chip; _colors = colors; _type = type;
    if (reset) { _first = 0; _wheel = 0; }
    int preferredHeight = type.Px(HeadHeight + RowHeight * Math.Max(1, Rows.Count) + 12);
    var next = Place(entry, area, type, preferredHeight);
    if (next.Width < type.Px(188) || next.Height < type.Px(HeadHeight + RowHeight + 8)) { Hide(); return false; }
    int naturalRows = (next.Height - type.Px(HeadHeight + 8)) / type.Px(RowHeight);
    bool pages = naturalRows < Rows.Count;
    if (pages && next.Height < type.Px(HeadHeight + RowHeight + 32)) { Hide(); return false; }
    _visibleRows = Math.Max(1, (next.Height - type.Px(HeadHeight + (pages ? 32 : 8))) / type.Px(RowHeight));
    _first = Math.Clamp(_first, 0, Math.Max(0, Rows.Count - _visibleRows));
    if (Bounds != next || Region == null)
    {
      Bounds = next;
      using var shape = StatusbarDraw.Capsule(ClientRectangle, type.Px(12));
      Region = new Region(shape);
      changed = true;
    }
    _closeBounds = new Rectangle(Width - type.Px(36), type.Px(8), type.Px(27), type.Px(27));
    _previousPage = pages ? new Rectangle(Width - type.Px(83), Height - type.Px(30), type.Px(32), type.Px(25)) : default;
    _nextPage = pages ? new Rectangle(Width - type.Px(45), Height - type.Px(30), type.Px(32), type.Px(25)) : default;
    AccessibleName = chip == StatusbarChip.Context ? "上下文窗口" : "会话统计";
    if (changed)
      AccessibleDescription = data.SourceLabel + "，" + string.Join("，", Rows.Select(row => row.Label + " " + row.Value));
    if (!Visible) Show(owner);
    if (changed) Invalidate();
    return true;
  }

  internal static Rectangle Place(Rectangle entry, Rectangle area, StatusbarType type, int height)
  {
    area.Inflate(-type.Px(5), -type.Px(5));
    int gap = type.Px(5);
    int above = Math.Max(0, entry.Top - gap - area.Top);
    int below = Math.Max(0, area.Bottom - entry.Bottom - gap);
    bool useAbove = height <= above || above >= below;
    int h = Math.Min(height, useAbove ? above : below);
    int w = Math.Min(Math.Max(0, area.Width), type.Px(308));
    int x = Math.Clamp(entry.Left, area.Left, Math.Max(area.Left, area.Right - w));
    return new Rectangle(x, useAbove ? entry.Top - gap - h : entry.Bottom + gap, w, h);
  }

  protected override void OnPaint(PaintEventArgs e)
  {
    if (_type is not { } t || _data is not { } d) return;
    var g = e.Graphics;
    g.SmoothingMode = SmoothingMode.AntiAlias;
    g.Clear(_colors.Surface);
    using var edge = new Pen(_colors.Border, Math.Max(1, t.Scale));
    using var panel = StatusbarDraw.Capsule(ClientRectangle, t.Px(12));
    g.DrawPath(edge, panel);
    int margin = t.Px(15);
    void Text(string s, Font font, Rectangle b, Color ink, bool right = false) =>
      TextRenderer.DrawText(g, s, font, b, ink, StatusbarDraw.TextFlags | (right ? TextFormatFlags.Right : 0));
    var title = _chip == StatusbarChip.Context ? "上下文窗口" : "会话统计";
    int titleWidth = StatusbarDraw.TextWidth(title, t.Strong) + t.Px(5);
    Text(title, t.Strong, new(margin, t.Px(10), titleWidth, t.Px(20)), _colors.Key);
    Text(d.SourceLabel, t.Small, Rectangle.FromLTRB(margin + titleWidth + t.Px(5), t.Px(10),
      _closeBounds.Left - t.Px(3), t.Px(30)), _colors.Muted, true);
    using (var mark = new Pen(_colors.Muted, Math.Max(1.2f, t.Scale)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
    {
      var center = new Point(_closeBounds.X + _closeBounds.Width / 2, _closeBounds.Y + _closeBounds.Height / 2);
      int p = t.Px(4);
      g.DrawLine(mark, center.X - p, center.Y - p, center.X + p, center.Y + p);
      g.DrawLine(mark, center.X + p, center.Y - p, center.X - p, center.Y + p);
    }
    bool context = _chip == StatusbarChip.Context;
    string value = context ? d.ContextValue : d.SpeedValue;
    Text(context ? "已使用" : "最近速度", t.Normal, new(margin, t.Px(38), t.Px(69), t.Px(28)), _colors.Muted);
    Text(value, t.Heading, Rectangle.FromLTRB(margin + t.Px(65), t.Px(35), Width - margin, t.Px(67)),
      context ? _colors.Blue : _colors.Green, true);
    var band = new Rectangle(margin, t.Px(73), Width - 2 * margin, t.Px(4));
    if (context && d.ContextPercent is { } used) StatusbarDraw.Band(g, band, used, _colors.Border, _colors.Blue);
    else if (HasTrend)
    {
      Text("最近 " + d.SpeedHistory.Count + " 次", t.Small,
        new Rectangle(margin, t.Px(70), Width - 2 * margin, t.Px(16)), _colors.Muted);
      DrawTrend(g, new Rectangle(margin, t.Px(92), Width - 2 * margin, t.Px(29)), d.SpeedHistory, t);
    }

    int y = t.Px(HeadHeight);
    int h = t.Px(RowHeight);
    g.DrawLine(edge, margin, y - t.Px(3), Width - margin, y - t.Px(3));
    if (Rows.Count == 0)
      Text("等待会话数据", t.Normal, new(margin, y, Width - 2 * margin, h), _colors.Muted);
    for (int index = _first; index < Math.Min(Rows.Count, _first + _visibleRows); index++, y += h)
    {
      var row = Rows[index];
      int right = Width - margin;
      if (row.Percent is { } pct && double.IsFinite(pct) && !row.Value.Contains('%'))
      {
        var percent = Math.Clamp(pct, 0, 100).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "%";
        int col = t.Px(45);
        Text(percent, t.Strong, Rectangle.FromLTRB(right - col, y, right, y + h), _colors.Key, true);
        right -= col + t.Px(7);
      }
      int valueWidth = Math.Min(StatusbarDraw.TextWidth(row.Value, t.Normal) + t.Px(3), (right - margin) * 57 / 100);
      var label = Rectangle.FromLTRB(margin, y, right - valueWidth - t.Px(8), y + h);
      Text(row.Label, t.Normal, label, _colors.Muted);
      Text(row.Value, t.Normal, Rectangle.FromLTRB(right - valueWidth, y, right, y + h), _colors.Key, true);
    }
    if (!_nextPage.IsEmpty)
    {
      Text($"{_first + 1}–{Math.Min(Rows.Count, _first + _visibleRows)} / {Rows.Count}", t.Small,
        new Rectangle(margin, _nextPage.Y, _previousPage.Left - margin, _nextPage.Height), _colors.Muted);
      DrawPageArrow(g, _previousPage, false, _first > 0, t);
      DrawPageArrow(g, _nextPage, true, _first + _visibleRows < Rows.Count, t);
    }
  }

  private void DrawPageArrow(Graphics g, Rectangle b, bool next, bool enabled, StatusbarType t)
  {
    int x = b.X + b.Width / 2, y = b.Y + b.Height / 2, d = t.Px(3);
    using var p = new Pen(enabled ? _colors.Key : _colors.Border, Math.Max(1.4f, t.Scale));
    int s = next ? 1 : -1;
    g.DrawLines(p, new Point[] { new(x - d, y - s*d/2), new(x, y + s*d/2), new(x + d, y - s*d/2) });
  }

  private void DrawTrend(Graphics g, Rectangle area, IReadOnlyList<double> samples, StatusbarType t)
  {
    var values = samples.Where(s => s >= 0 && double.IsFinite(s)).ToArray();
    if (values.Length < 2) return;
    double min = values.Min(), max = values.Max();
    var pts = values.Select((s,i) => new PointF(area.Left + i * (area.Width - 1f) / (values.Length - 1),
      area.Bottom - 1 - (float)((max > min ? (s - min) / (max - min) : .5) * (area.Height - 1)))).ToArray();
    using var line = new Pen(_colors.Blue, Math.Max(1.7f, 1.6f * t.Scale)) { LineJoin = LineJoin.Round };
    using var path = new GraphicsPath();
    path.AddLines(pts);
    path.AddLine(pts[^1], new PointF(pts[^1].X, area.Bottom));
    path.AddLine(new PointF(pts[^1].X, area.Bottom), new PointF(pts[0].X, area.Bottom));
    path.CloseFigure();
    using var shaded = new LinearGradientBrush(area, Color.FromArgb(57, _colors.Blue),
      Color.FromArgb(4, _colors.Blue), LinearGradientMode.Vertical);
    g.FillPath(shaded, path);
    g.DrawLines(line, pts);
    using var point = new SolidBrush(_colors.Blue);
    float dot = t.Px(4);
    g.FillEllipse(point, pts[^1].X - dot / 2, pts[^1].Y - dot / 2, dot, dot);
  }

  protected override void OnMouseUp(MouseEventArgs e)
  {
    base.OnMouseUp(e);
    if (e.Button != MouseButtons.Left) return;
    if (_closeBounds.Contains(e.Location)) _close();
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
    int index = Math.Clamp(_first + count, 0, Math.Max(0, Rows.Count - _visibleRows));
    if (_first == index) return;
    _first = index;
    Invalidate();
  }
}
