namespace CodexDreamSkin.Manager;

// Hovering a slider while scrolling the settings pane must not change its
// value. Native mouse clicks and keyboard focus still give normal trackbar
// arrow-key and wheel behavior.
internal sealed class FocusedTrackBar : TrackBar
{
  protected override void OnMouseWheel(MouseEventArgs e)
  {
    if (!Focused)
    {
      if (e is HandledMouseEventArgs handled) handled.Handled = true;
      return;
    }
    base.OnMouseWheel(e);
  }

  protected override void WndProc(ref Message message)
  {
    const int MouseWheel = 0x020A;
    if (message.Msg == MouseWheel && !Focused)
    {
      message.Result = IntPtr.Zero;
      return;
    }
    base.WndProc(ref message);
  }
}
