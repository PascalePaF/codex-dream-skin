using System.Windows;
using System.Windows.Threading;

namespace CodexDreamSkin.Manager;

internal sealed partial class ManagerViewModel
{
  private bool _updateReserved;
  public bool IsUpdateReserved => _updateReserved;
  internal bool CanReserveUpdate => !_disposed && !_stoppingGeneration && !_updateReserved && !IsApplying &&
    !IsImportQueueBusy && !IsCacheBusy && !IsBatchEditing && !IsColorSavePending && _recyclingProjects.Count == 0 && _libraryOperations == 0 &&
    _sceneReferenceSync.IsCompleted && CurrentSettingsHistory?.IsEditing != true && !HasAnyPlaylistChanges &&
    _requestedPlayback is null && _playback?.Retry is null && !_playlistSwitching && !_resumingUpdate;
  internal bool ReserveUpdate()
  {
    if (!CanReserveUpdate) return false;
    _updateReserved = true;
    Changed(nameof(IsUpdateReserved)); Changed(nameof(CanEnqueueImports)); Changed(nameof(CanEditLibrary)); ApplyAvailabilityChanged(); NotifyMaintenanceAvailability();
    FinishSettingsEdit();
    if ((FlushPresentationProfiles() ?? FlushEditorMemory()) is not { } failure) return true;
    ReleaseUpdateReservation(); ReportError(failure); return false;
  }
  internal void ReleaseUpdateReservation()
  {
    _updateReserved = false;
    Changed(nameof(IsUpdateReserved)); Changed(nameof(CanEnqueueImports)); Changed(nameof(CanEditLibrary)); ApplyAvailabilityChanged(); NotifyMaintenanceAvailability();
  }
}

public partial class ManagerWindow
{
  private DateTime _lastInteractionUtc = DateTime.UtcNow;
  private bool _allowImmediateUpdate;
  private int _nativePickerDepth;
  private bool? ShowNativePicker(Microsoft.Win32.CommonDialog picker)
  {
    _nativePickerDepth++;
    try { return picker.ShowDialog(this); }
    finally { _nativePickerDepth--; _lastInteractionUtc = DateTime.UtcNow; }
  }
  internal void StartAutomaticUpdates()
  {
    foreach (var surface in new[] { RootGrid, EditorPanels })
    {
      surface.PreviewMouseDown += (_, _) => _lastInteractionUtc = DateTime.UtcNow;
      surface.PreviewMouseWheel += (_, _) => _lastInteractionUtc = DateTime.UtcNow;
      surface.PreviewKeyDown += (_, _) => _lastInteractionUtc = DateTime.UtcNow;
    }
    _viewModel.InitializeUpdates(CanInstallUpdate, ReserveUpdateAsync, ReleaseUpdateReservation);
  }
  internal string? PendingEditorPrompt => PreviewPresets.HasPendingTextEdit || AdvancedPanel.AdvancedPresets.HasPendingTextEdit
    ? "请先保存或取消正在编辑的参数预设。"
    : SchedulePanel.HasPendingTextEdit
    ? "请先在「定时壁纸」保存或重置正在编辑的计划。"
    : MigrationPanel.HasPendingPreview ? "请先在「配置迁移」完成或取消当前操作。" : null;
  private bool CanInstallUpdate()
  {
    if (!Dispatcher.CheckAccess()) return Dispatcher.Invoke(CanInstallUpdate);
    if (_disposed || _exitRequested) return false;
    var prompt = PendingEditorPrompt;
    _viewModel.SetUpdateEditorPrompt(prompt);
    return prompt is null && _viewModel.CanReserveUpdate && !AdvancedPanel.HasPendingTextEdit && !PlaylistPanel.HasPendingTextEdit &&
      _nativePickerDepth == 0 && !System.Windows.Interop.ComponentDispatcher.IsThreadModal &&
      System.Windows.Application.Current?.Windows.Cast<Window>().Any(window => window != this && window != _editorWindow && window.IsVisible) != true &&
      System.Windows.Input.Mouse.Captured is null &&
      !EditingFields().Any() &&
      (_allowImmediateUpdate || DateTime.UtcNow - _lastInteractionUtc >= TimeSpan.FromSeconds(30));
  }
  private async Task<bool> ReserveUpdateAsync(CancellationToken token)
  {
    if (!Dispatcher.CheckAccess()) return await Dispatcher.InvokeAsync(() => ReserveUpdateAsync(token)).Task.Unwrap();
    if (token.IsCancellationRequested || !CanInstallUpdate()) return false;
    if (!RevealEditor.CommitEdit() || !ExpandedRevealEditor.CommitEdit() || !AdvancedPanel.CommitEdits()) return false;
    AdvancedPanel.EndEditingGestures();
    if (!_viewModel.ReserveUpdate()) return false;
    RootGrid.IsEnabled = EditorPanels.IsEnabled = false;
    return true;
  }
  private void ReleaseUpdateReservation()
  {
    if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(ReleaseUpdateReservation); return; }
    _viewModel.ReleaseUpdateReservation();
    if (!_disposed) RootGrid.IsEnabled = EditorPanels.IsEnabled = true;
  }
  private async void OnCheckUpdates(object sender, RoutedEventArgs args) => await _viewModel.CheckForUpdatesAsync();
  private async void OnInstallUpdate(object sender, RoutedEventArgs args)
  {
    _allowImmediateUpdate = true;
    try { await _viewModel.InstallUpdateAsync(); }
    finally { _allowImmediateUpdate = false; }
  }
  private async void OnDeferUpdate(object sender, RoutedEventArgs args) => await _viewModel.DeferUpdateAsync();
}
