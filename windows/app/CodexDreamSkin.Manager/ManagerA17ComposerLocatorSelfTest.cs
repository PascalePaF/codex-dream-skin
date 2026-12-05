using PermissionHit = CodexDreamSkin.Manager.StatusbarComposerLocator.PermissionHit;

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
