namespace CodexDreamSkin.Manager;

// Recovery ownership and snapshot policy only. No process, guard or native
// window operation is executed by these checks.
internal static class ManagerOpacitySelfTest
{
  public static void Run()
  {
    // A waiting candidate was cancelled while a different lease resumed the
    // same target using the same alpha. Neither cleanup path owns that alpha.
    Require(!NativeOpacityLease.ShouldRestoreOwnedState(false, false),
      "An unapplied candidate must not restore another lease's matching alpha.");
    Require(!NativeOpacityLease.ShouldRestoreGuardState(false, false),
      "A guard that never received mutation intent must not restore the window.");
    Require(!NativeOpacityLease.ShouldRestoreGuardState(true, true),
      "Discarding a candidate that failed before writing must disarm its guard.");
    Require(NativeOpacityLease.ShouldRestoreOwnedState(true, false) &&
      NativeOpacityLease.ShouldRestoreGuardState(true, false),
      "A successful opacity write must retain independent recovery.");
    Require(NativeOpacityLease.ShouldRestoreOwnedState(false, true) &&
      NativeOpacityLease.ShouldRestoreGuardState(true, false),
      "An interrupted first layered bit must retain independent recovery.");
    Require(NativeOpacityLease.ShouldRestoreOwnedState(true, true),
      "A successful write before its APPLIED acknowledgement must still recover.");

    Require(Baseline(false, false, false, 0, 0, 0),
      "An unchanged non-layered baseline should permit the first write.");
    Require(!Baseline(false, true, true, 0, 191, 2),
      "A new lease/tool acquired the target while the guard was starting.");
    Require(!Baseline(true, false, false, 0, 0, 0),
      "A removed layered bit must invalidate a layered baseline.");
    Require(!Baseline(true, true, false, 123, 210, 3),
      "Unreadable layered attributes must not authorize a stale write.");
    Require(Baseline(true, true, true, 123, 210, 3),
      "An unchanged layered baseline should permit the first write.");
    Require(!Baseline(true, true, true, 123, 191, 3),
      "A changed alpha must invalidate the saved baseline.");
    Require(!Baseline(true, true, true, 123, 210, 2),
      "Changed transparency flags must invalidate the saved baseline.");
    Require(!Baseline(true, true, true, 321, 210, 3),
      "An active color key change must invalidate the saved baseline.");
    Require(NativeOpacityLease.CanBeginOpacityMutation(true, 123, 210, 2, true, true, 321, 210, 2),
      "An unused color key must not invalidate an alpha-only baseline.");

    const long layered = 0x00080000;
    Require(NativeOpacityLease.ShouldRemoveUninitializedLayer(false, true, layered, false),
      "Pending first layer recovery was weakened.");
    Require(!NativeOpacityLease.ShouldRemoveUninitializedLayer(false, true, layered, true),
      "Pending recovery must preserve a readable external opacity state.");
    Require(!NativeOpacityLease.ShouldRemoveUninitializedLayer(true, true, layered, false),
      "Pending recovery must not remove an originally layered window's style.");
  }

  private static bool Baseline(bool original, bool current, bool readable, uint key, byte alpha, uint flags) =>
    NativeOpacityLease.CanBeginOpacityMutation(original, 123, 210, 3, current, readable, key, alpha, flags);

  private static void Require(bool condition, string message)
  {
    if (!condition) throw new InvalidOperationException(message);
  }
}
