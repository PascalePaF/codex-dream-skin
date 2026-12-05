using PermissionHit = CodexDreamSkin.Manager.StatusbarComposerLocator.PermissionHit;
using ToolbarAction = CodexDreamSkin.Manager.StatusbarComposerLocator.ToolbarAction;
using ToolbarButton = CodexDreamSkin.Manager.StatusbarComposerLocator.ToolbarButton;

namespace CodexDreamSkin.Manager;

internal static class ManagerA17ComposerLocatorSelfTest
{
  public static void Run()
  {
    // Representative control rectangles from a 1477 × 951 desktop window, relative to its origin.
    var client = new Rectangle(0, 0, 1477, 951);
    var editor = new Rectangle(553, 851, 712, 40);
    var body = new Rectangle(541, 837, 736, 98);
    var permission = new Rectangle(577, 899, 66, 28);
    var attachment = new Rectangle(549, 899, 28, 28);
    var statusIcon = new Rectangle(1060, 905, 17, 16);
    var model = new Rectangle(1080, 899, 125, 28);
    var controls = new[] { attachment, permission, statusIcon, model };
    Rectangle? Slot(Rectangle area, Rectangle typing, Rectangle frame, Rectangle access, Rectangle[] blockers, uint dpi = 96) =>
      StatusbarComposerLocator.AvailableSpace(area, typing, frame, access, blockers, dpi);
    var expected = new Rectangle(649, 899, 405, 28);
    Require(Slot(client, editor, body, permission, controls) == expected, "Use the permission control and reserve the model's leading icon.");
    var multiline = Rectangle.FromLTRB(editor.Left, editor.Top - 100, editor.Right, editor.Bottom);
    Require(Slot(client, multiline, Rectangle.Union(body, multiline), permission, controls) == expected,
      "Multiline editing leaves the toolbar free.");
    Require(Slot(client, editor, body, permission, [attachment, permission, new(643, 899, 95, 28), model]) == null,
      "Hide if adjacent native actions take the available space.");
    Require(Slot(client, editor, body, permission, [attachment, permission]) == null &&
            Slot(client, Rectangle.FromLTRB(553, 851, 1265, 918), body, permission, controls) == null,
      "Require a right toolbar boundary and stay outside the editable area.");
    var clipped = Rectangle.FromLTRB(0, 0, client.Right, permission.Bottom - 10);
    Require(Slot(clipped, editor, body, permission, controls) == null, "Hide if the permission control is clipped.");
    Rectangle Scale(Rectangle source) => new(source.X * 2 - 4000, source.Y * 2 + 80, source.Width * 2, source.Height * 2);
    Require(Slot(Scale(client), Scale(editor), Scale(body), Scale(permission), controls.Select(Scale).ToArray(), 192) ==
        Scale(expected), "Keep physical-pixel placement across scaled and negative-coordinate monitors.");
    Require(StatusbarComposerLocator.IsPermissionLabel("更改权限") && StatusbarComposerLocator.IsPermissionLabel("Full access") &&
            StatusbarComposerLocator.IsPermissionLabel("Change permissions") && !StatusbarComposerLocator.IsPermissionLabel("Open model picker"),
      "Recognize the official permission action across access modes.");
    CheckForegroundHit();
    CheckRememberedOwner();
    CheckPassThroughSurface();
    CheckAlternativeToolbar();
    CheckTypingContinuity();
  }

  private static void CheckTypingContinuity()
  {
    var left = new Rectangle(200, 500, 65, 28);
    var right = new Rectangle(725, 500, 96, 28);
    var row = new StatusbarComposerLocator.Layout(new Rectangle(271, 500, 440, 28), left, PermissionRight: right);
    var editor = new Rectangle(180, 455, 720, 38);
    Require(StatusbarComposerLocator.CanRecheckEditingRow(row, row, 700) &&
        StatusbarComposerLocator.MatchesFocusedRow(row, true, editor, left, right) &&
        StatusbarComposerLocator.MatchesFocusedRow(row, true, Rectangle.FromLTRB(180, 360, 875, 493), left, right),
      "A taller focused editor can preserve its unchanged measured toolbar.");
    Require(!StatusbarComposerLocator.MatchesFocusedRow(row, false, editor, left, right) &&
        !StatusbarComposerLocator.MatchesFocusedRow(row, true, editor with { Height = 90 }, left, right) &&
        !StatusbarComposerLocator.MatchesFocusedRow(row, true, editor, left, right with { X = right.X - 24 }),
      "Losing edit focus, an editor into the toolbar, or a relocated model stops reuse.");
    Require(!StatusbarComposerLocator.CanRecheckEditingRow(row, row with { Slot = row.Slot with { Width = 220 } }, 150) &&
        !StatusbarComposerLocator.CanRecheckEditingRow(row, row with { Model = right }, 150) &&
        !StatusbarComposerLocator.CanRecheckEditingRow(row, row with { Anchor = left with { X = 215 } }, 150) &&
        !StatusbarComposerLocator.CanRecheckEditingRow(row, row, 3100),
      "Changed bounds, another toolbar kind, or expired evidence require a new measurement.");
    Require(StatusbarComposerLocator.CanRecheckEditingRow(row, null, 700) &&
        !StatusbarComposerLocator.CanRecheckEditingRow(row, null, 1400),
      "A provider outage has a bounded lease even while the editor retains focus.");
    Require(StatusbarComposerLocator.CanRecheckEditingRow(row, row, 6000, reappearing: true) &&
        !StatusbarComposerLocator.CanRecheckEditingRow(row, null, 6000, reappearing: true) &&
        !StatusbarComposerLocator.CanRecheckEditingRow(row, row with { Model = right }, 6000, reappearing: true) &&
        !StatusbarComposerLocator.CanRecheckEditingRow(row, row, 13000, reappearing: true),
      "After a real candidate popup leaves, only a newly measured, identical toolbar is eligible for prompt reconfirmation.");
    Require(StatusbarComposerLocator.CanConfirmMeasuredRow(true, PermissionHit.Container) &&
        StatusbarComposerLocator.CanConfirmMeasuredRow(false, PermissionHit.Composer) &&
        !StatusbarComposerLocator.CanConfirmMeasuredRow(false, PermissionHit.Container) &&
        !StatusbarComposerLocator.CanConfirmMeasuredRow(true, PermissionHit.Other),
      "Only a previously verified focused row with a matching composer or exact button can survive coarse points; a different control always blocks.");
    Require(!StatusbarComposerLocator.ConfirmPermissionHit(() => true, () => PermissionHit.Composer,
        CancellationToken.None, _ => { }),
      "The composer alone may never bootstrap a new toolbar or a new conversation.");
  }

  private static void CheckAlternativeToolbar()
  {
    // Physical bounds and public button labels from the desktop's alternative composer.
    var client = new Rectangle(1820, 112, 1477, 951);
    var body = new Rectangle(2361, 949, 736, 98);
    var editor = new Rectangle(2373, 961, 712, 40);
    ToolbarButton Button(Rectangle bounds, string name) => new(bounds, StatusbarComposerLocator.ActionOf(name));
    var add = Button(new(2369, 1011, 28, 28), "添加文件等内容");
    var model = Button(new(2912, 1011, 113, 28), "选择 ChatGPT 模型");
    var voice = Button(new(3025, 1011, 28, 28), "听写");
    var send = Button(new(3061, 1011, 28, 28), "发送");
    var permission = Button(new(2397, 1011, 66, 28), "更改权限");
    StatusbarComposerLocator.Layout? Plan(params ToolbarButton[] actions) =>
      StatusbarComposerLocator.IdentifyLayout(client, editor, body, actions, actions.Select(a => a.Bounds), 96);
    var layout = Plan(add, model, voice, send);
    Require(layout is { RequiresConversation: true } && layout.Anchor == add.Bounds && layout.Model == model.Bounds &&
      layout.Slot == new Rectangle(2403, 1011, 503, 28), "Use the measured gap from Add to Model for a named conversation.");
    Require(Plan(add, model, send)?.Trailing == send.Bounds && Plan(add, model, voice)?.Trailing == voice.Bounds,
      "Either a separate send/stop action or the real dictation action after the model certifies the row.");
    Require(Plan(add, model, voice, permission) is { RequiresConversation: false } p && p.Anchor == permission.Bounds,
      "An actual permission button always takes precedence over the alternative row.");
    Require(Plan(add, model, voice, permission, permission) == null && Plan(add, model, send, add) == null &&
        Plan(add, model, model, voice) == null, "Ambiguous anchors cannot place controls.");
    Require(Plan(add, model) == null && Plan(add, send) == null && Plan(model, voice) == null &&
        Plan(add, model, send with { Bounds = send.Bounds with { Y = 977 } }) == null,
      "Require left, model and independent trailing controls in the very same toolbar.");
    var blocker = Button(new(2480, 1011, 34, 28), "More actions");
    Require(Plan(add, model, voice, blocker)?.Slot.Right == blocker.Bounds.Left - 6 &&
        Plan(add, model, voice, blocker with { Bounds = new(2402, 1011, 70, 28) }) == null,
      "Any intervening control limits the gap, even with an unrecognized name.");
    Require(!StatusbarComposerLocator.IsNamedConversation(null) && !StatusbarComposerLocator.IsNamedConversation("新聊天") &&
        !StatusbarComposerLocator.IsNamedConversation(" Settings ") && StatusbarComposerLocator.IsNamedConversation("测试会话"),
      "An unknown, new chat or settings title cannot authorize the alternative toolbar.");
    Require(StatusbarComposerLocator.ActionOf("Add files and more") == ToolbarAction.Add &&
        StatusbarComposerLocator.ActionOf("Select ChatGPT model") == ToolbarAction.Model &&
        StatusbarComposerLocator.ActionOf("Stop generating") == ToolbarAction.VoiceOrSubmit &&
        StatusbarComposerLocator.ActionOf("Send feedback") == ToolbarAction.Other,
      "Use specific commands and do not confuse unrelated buttons with conversation controls.");
  }

  private static void CheckPassThroughSurface()
  {
    const int layered = 0x80000, transparent = 0x20;
    var area = new Rectangle(-52, 12, 18, 11);
    var points = new HashSet<Point>();
    Require(StatusbarForeground.IsVerifiedPassThrough(layered | transparent, false, area, p => points.Add(p)) &&
        points.Count == 5 && points.All(area.Contains), "A passive surface must pass the centre and all four corners to the owner.");
    foreach (var covered in points)
      Require(!StatusbarForeground.IsVerifiedPassThrough(layered | transparent, false, area, p => p != covered),
        "A foreign point in a supposedly passive surface still blocks placement.");
    Require(!StatusbarForeground.IsVerifiedPassThrough(layered, false, area, _ => true) &&
        !StatusbarForeground.IsVerifiedPassThrough(transparent, false, area, _ => true) &&
        !StatusbarForeground.IsVerifiedPassThrough(layered | transparent, true, area, _ => true),
      "A foreground surface or a window without both native passive styles cannot be ignored.");
    int queries = 0;
    Require(StatusbarForeground.IsVerifiedPassThrough(layered | transparent, false,
        new Rectangle(2, 3, 1, 1), p => { queries++; return p == new Point(2, 3); }) && queries == 1,
      "Background owner discovery needs one actual hit at a one-pixel probe.");
  }

  private static void CheckRememberedOwner()
  {
    var first = new StatusbarWindowTarget(new IntPtr(101), new Rectangle(10, 10, 760, 520), 96, 801);
    var second = new StatusbarWindowTarget(new IntPtr(202), new Rectangle(820, 10, 640, 680), 144, 802);
    var other = new IntPtr(303);
    var visible = new Dictionary<IntPtr, StatusbarWindowTarget> { [first.Handle] = first, [second.Handle] = second };
    int identities = 0;
    var tracker = new StatusbarForeground((h, pid) =>
    {
      identities++;
      return visible.TryGetValue(h, out var target) && target.ProcessId == pid;
    }, (h, pid) => visible.TryGetValue(h, out var target) && target.ProcessId == pid ? target : null);
    Require(tracker.Observe(other, 803) == null, "An unrelated foreground cannot bootstrap an unknown conversation.");
    Require(tracker.Observe(first.Handle, 801) == first &&
            tracker.Observe(other, 803) == first, "A visible known owner survives ordinary loss of focus.");
    int prior = identities;
    Require(tracker.Observe(other, 803) == first && prior == identities, "A stable external foreground needs no repeated identity scan.");
    Require(tracker.Observe(second.Handle, 802) == second, "A different official window selects its own conversation.");
    var shifted = second with { Bounds = new Rectangle(-920, 18, 600, 420) };
    visible[second.Handle] = shifted;
    Require(tracker.Observe(other, 803) == shifted, "A surviving owner uses its current screen and bounds.");
    visible.Remove(second.Handle);
    Require(tracker.Observe(other, 803) == null, "A minimized or closed owner cannot jump back to another conversation.");
    visible[second.Handle] = shifted with { ProcessId = 900 };
    Require(tracker.Observe(other, 803) == null, "A recycled window handle cannot inherit the previous owner.");

    StatusbarWindowTarget? discovered = first;
    int searches = 0;
    var tray = new StatusbarForeground((h, pid) => h == first.Handle && pid == first.ProcessId,
      (h, pid) => visible.TryGetValue(h, out var t) && t.ProcessId == pid ? t : null,
      () => { searches++; return discovered; }, (h, pid) => visible.TryGetValue(h, out var t) && t.ProcessId == pid);
    Require(tray.Observe(other, 803, 100) == first && searches == 1, "Tray startup can use a unique exposed official window.");
    discovered = null;
    Require(tray.Observe(other, 803, 4500) == first && searches == 1, "Background discovery must back off.");
    Require(tray.Observe(other, 803, 5200) == null && searches == 2, "An ambiguous background route cannot select a conversation.");
    Require(tray.Observe(first.Handle, 801, 5500) == first && tray.Observe(other, 803, 14000) == first && searches == 2,
      "A user's actual window choice takes precedence over later background discovery.");
  }

  private static void CheckForegroundHit()
  {
    int queries = 0, retries = 0;
    var accepted = StatusbarComposerLocator.ConfirmPermissionHit(() => true,
      () => ++queries == 1 ? PermissionHit.Container : PermissionHit.Confirmed,
      CancellationToken.None, _ => retries++);
    Require(accepted && queries == 2 && retries == 1,
      "A coarse Chromium document hit must resolve to the exact permission control at the same point.");

    queries = 0;
    accepted = StatusbarComposerLocator.ConfirmPermissionHit(() => true,
      () => { queries++; return PermissionHit.Other; }, CancellationToken.None, _ => throw new Exception("Retried a covering control."));
    Require(!accepted && queries == 1, "A different control or an open menu must stay in front.");

    queries = retries = 0;
    accepted = StatusbarComposerLocator.ConfirmPermissionHit(() => true,
      () => { queries++; return PermissionHit.Container; }, CancellationToken.None, _ => retries++);
    Require(!accepted && queries == 4 && retries == 3, "A persistent root must time out without authorizing placement.");

    bool sameWindow = true;
    queries = 0;
    accepted = StatusbarComposerLocator.ConfirmPermissionHit(() => sameWindow,
      () => { queries++; return PermissionHit.Container; }, CancellationToken.None, _ => sameWindow = false);
    Require(!accepted && queries == 1, "A foreground change during a retry must stop before reading another window.");
    sameWindow = true;
    accepted = StatusbarComposerLocator.ConfirmPermissionHit(() => sameWindow,
      () => { sameWindow = false; return PermissionHit.Confirmed; }, CancellationToken.None, _ => { });
    Require(!accepted, "A switch during the successful point query must also invalidate the result.");

    using var stop = new CancellationTokenSource();
    queries = 0;
    try
    {
      StatusbarComposerLocator.ConfirmPermissionHit(() => true,
        () => { queries++; return PermissionHit.Container; }, stop.Token, _ => stop.Cancel());
      throw new InvalidOperationException("A cancelled observation continued.");
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested && queries == 1) { }
  }

  private static void Require(bool valid, string error)
  {
    if (!valid) throw new InvalidOperationException(error);
  }
}
