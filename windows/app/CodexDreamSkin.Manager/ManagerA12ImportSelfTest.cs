using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Windows.Threading;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;

namespace CodexDreamSkin.Manager;

internal static class ManagerA12ImportSelfTest
{
  public static void Run(RuntimeProvisioner runtime)
  {
    var previous = SynchronizationContext.Current;
    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
    var directory = Path.Combine(Path.GetTempPath(), "codex-a12-import-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory); var report = new List<string>();
    try
    {
      Pump(QueueOrderingAsync(Path.Combine(directory, "ordering"), report));
      Pump(DestinationIsolationAsync(Path.Combine(directory, "targets"), report));
      Pump(SharedFailureAsync(Path.Combine(directory, "render-failure"), report));
      FailureRecovery(Path.Combine(directory, "recover"), report);
      Pump(RestartAndCancellationAsync(Path.Combine(directory, "restart"), report));
      Pump(StrictStateAsync(Path.Combine(directory, "strict"), report));
      foreach (var count in new[] { 4095, 4096, 4097, 10000 })
        Pump(ImportAllBoundaryAsync(Path.Combine(directory, "bulk" + count), count, report));
      Pump(BatchedCommitAsync(Path.Combine(directory, "batched"), report));
      WindowLifetime(Path.Combine(directory, "window"), report);
      ConcurrentLibrary(runtime, Path.Combine(directory, "library"), report);
      report.Add("PASS private files, fake processors/host, no shown window/HWND/client work/source deletion");
    }
    catch (Exception error) { report.Add("FAIL " + error); throw; }
    finally
    {
      File.WriteAllLines(Path.Combine(Path.GetTempPath(), "codex-a12-import-self-test.log"), report);
      SynchronizationContext.SetSynchronizationContext(previous);
      var prefix = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
      Require(Path.GetFullPath(directory).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        Path.GetFileName(directory).StartsWith("codex-a12-import-", StringComparison.Ordinal), "Unexpected import fixture cleanup path.");
      SettingsStore.EnsureNoReparsePoints(directory); Directory.Delete(directory, true);
    }
  }

  private static async Task QueueOrderingAsync(string root, List<string> report)
  {
    var items = Sources(root, 3); var release = NewSignal(); var entered = NewSignal();
    var calls = new ConcurrentQueue<string>(); var active = 0; var maximum = 0; var failSecond = true;
    IProgress<string>? lateReporter = null;
    await using var queue = new ManagerImportQueue(Path.Combine(root, "queue", "state.json"), async (request, progress, token) =>
    {
      var count = Interlocked.Increment(ref active); maximum = Math.Max(maximum, count); calls.Enqueue(request.Item.WorkshopId);
      try
      {
        if (request.Item == items[0]) { lateReporter = progress; entered.TrySetResult(); await release.Task.WaitAsync(token); }
        if (request.Item == items[1] && failSecond) throw new InvalidDataException("私有夹具的预期失败");
        progress.Report("已完成私有提交");
      }
      finally { Interlocked.Decrement(ref active); }
    });
    var first = await queue.EnqueueAsync(new[] { items[0], items[1] }, "first-group");
    await entered.Task;
    var second = await queue.EnqueueAsync(new[] { items[0], items[2] }, "first-group");
    Require(first.Enqueued == new WallpaperImportEnqueueResult(2, 0) && second.Enqueued == new WallpaperImportEnqueueResult(1, 1) &&
      queue.Snapshot.IsProcessing && queue.Snapshot.PendingCount == 2, "Appending a busy import queue lost or duplicated a source.");
    release.TrySetResult();
    var result = await first.Completion; var appended = await second.Completion;
    await UntilAsync(() => !queue.Snapshot.IsBusy);
    Require(maximum == 1 && calls.SequenceEqual(items.Select(item => item.WorkshopId)) && result.ImportedCount == 1 &&
      result.Failures.Count == 1 && appended.ImportedCount == 2 && queue.Snapshot.CompletedCount == 2 && queue.Snapshot.FailedCount == 1,
      "Queue processing was parallel, reordered, fail-fast, or lost a successful import.");
    failSecond = false;
    var retry = await queue.EnqueueAsync(new[] { items[1] }, "first-group");
    Require(retry.Enqueued.AddedCount == 1 && (await retry.Completion).ImportedCount == 1, "A failed source could not be explicitly retried.");
    await UntilAsync(() => !queue.Snapshot.IsBusy);
    lateReporter!.Report("过期的阶段通知"); await Task.Delay(15);
    Require(queue.Snapshot.Stage != "过期的阶段通知" && queue.Snapshot.CompletedCount == 3 && queue.Snapshot.FailedCount == 0,
      "A late old progress callback overwrote the terminal queue or retry result.");
    report.Add("PASS append during processing, source deduplication, serial order, independent failure/retry and stale progress isolation");
  }

  private static async Task DestinationIsolationAsync(string root, List<string> report)
  {
    var items = Sources(root, 1); var state = Path.Combine(root, "queue", "state.json");
    var rendering = NewSignal(); var rendered = NewSignal(); var committing = NewSignal(); var release = NewSignal();
    var calls = new ConcurrentQueue<string>(); var renders = 0; var failBlue = true;
    await using var queue = new ManagerImportQueue(async (_, _, token) =>
    {
      Interlocked.Increment(ref renders); rendering.TrySetResult(); await rendered.Task.WaitAsync(token);
      return async (request, _, commitToken) =>
      {
        var group = request.TargetGroupId!; calls.Enqueue(group);
        if (group == "blue" && failBlue)
        {
          committing.TrySetResult(); await release.Task.WaitAsync(commitToken);
          throw new InvalidOperationException("Blue group was unavailable.");
        }
        return group;
      };
    }, state);
    var red = await queue.EnqueueAsync(items, "red"); await rendering.Task;
    var blue = await queue.EnqueueAsync(items, "blue");
    var same = await queue.EnqueueAsync(items, "blue");
    Require(blue.Enqueued == new WallpaperImportEnqueueResult(1, 0) && same.Enqueued == new WallpaperImportEnqueueResult(0, 1),
      "Different groups were merged or the same source and group ran twice.");
    using (var stored = JsonDocument.Parse(File.ReadAllBytes(state)))
      Require(stored.RootElement.GetProperty("Jobs").GetArrayLength() == 2, "A late target was not durable during preparation.");
    rendered.TrySetResult(); await committing.Task;
    var green = await queue.EnqueueAsync(items, "green");
    var other = await queue.EnqueueAsync(items, "orange");
    await queue.CancelAsync(request => request.TargetGroupId == "orange");
    Require((await other.Completion).Cancelled && (await red.Completion).ImportedCount == 1 &&
      !blue.Completion.IsCompleted && !same.Completion.IsCompleted && !green.Completion.IsCompleted,
      "Waiting for, or cancelling, a different target returned the wrong result.");
    release.TrySetResult();
    Require((await blue.Completion).Failures.Single().TargetGroupId == "blue" &&
      (await same.Completion).Failures.Single().TargetGroupId == "blue" && (await green.Completion).ImportedCount == 1,
      "A failed target either reported success or rolled back another target.");
    await UntilAsync(() => !queue.Snapshot.IsBusy);
    Require(renders == 1 && calls.SequenceEqual(new[] { "red", "blue", "green" }) &&
      queue.Snapshot.CompletedTargets.SequenceEqual(new[] { "red", "green" }) && queue.Snapshot.FailedCount == 1,
      "The queue rerendered one source, skipped a commit, or advertised a failed target.");
    failBlue = false;
    var retry = await queue.RetryFailedAsync();
    Require((await retry.Completion).ImportedCount == 1 && calls.SequenceEqual(new[] { "red", "blue", "green", "blue" }),
      "Failure retry did not target exactly the previously failed destination.");
    report.Add("PASS one preparation across late destinations, durable targets, exact independent completion/cancel and failed-only retry");
  }

  private static async Task SharedFailureAsync(string root, List<string> report)
  {
    var source = Sources(root, 1); var entered = NewSignal(); var release = NewSignal();
    var called = 0; var committed = new ConcurrentQueue<string>();
    await using var queue = new ManagerImportQueue(async (_, _, token) =>
    {
      if (Interlocked.Increment(ref called) == 1)
      {
        entered.TrySetResult(); await release.Task.WaitAsync(token);
        throw new InvalidDataException("Synthetic render failed.");
      }
      return (request, _, _) =>
      { committed.Enqueue(request.TargetGroupId!); return Task.FromResult(request.TargetGroupId!); };
    }, Path.Combine(root, "state.json"));
    var one = await queue.EnqueueAsync(source, "one"); await entered.Task;
    var two = await queue.EnqueueAsync(source, "two"); release.TrySetResult();
    Require((await one.Completion).Failures.Single().TargetGroupId == "one" &&
      (await two.Completion).Failures.Single().TargetGroupId == "two" && called == 1 && queue.Snapshot.FailedCount == 2,
      "A common render failure was retried or skipped one of the waiting groups.");
    var retry = await queue.RetryFailedAsync();
    Require((await retry.Completion).ImportedCount == 2 && called == 2 && committed.SequenceEqual(new[] { "one", "two" }) &&
      queue.Snapshot.FailedCount == 0, "Retry did not reprepare once and save both original targets.");
    report.Add("PASS a shared render failure reaches every current target and an immediate retry uses one fresh render");
  }

  private static void FailureRecovery(string root, List<string> report)
  {
    var items = Sources(root, 66); var state = Path.Combine(root, "queue", "state.json");
    var first = new ManagerImportQueue(state, (request, _, _) =>
      request.Item == items[^1] ? Task.CompletedTask : throw new InvalidDataException("预期的导入失败"));
    try
    {
      var result = Pump(Pump(first.EnqueueAsync(items, "original")).Completion);
      Pump(first.CancelAsync());
      Require(result.ImportedCount == 1 && result.Failures.Count == 65 && first.Snapshot.Failures.Count == 65,
        "Stopping the queue lost failure history or the first page was mistaken for the total.");
    }
    finally { Pump(first.DisposeAsync().AsTask()); }
    var attempts = new ConcurrentQueue<WallpaperImportRequest>();
    var queue = new ManagerImportQueue(state, (request, _, _) =>
    {
      attempts.Enqueue(request);
      if (request.Item == items[64]) throw new InvalidDataException("预期的重试失败");
      return Task.CompletedTask;
    });
    Pump(queue.InitializeAsync());
    var bridge = new QueueBridge(queue); var bitmap = Image();
    var window = new WallpaperImportWindow(null, new(false), _ => Task.FromResult<IReadOnlyList<WallpaperEngineItem>>(items), bridge,
      loadPreview: (_, _) => Task.FromResult<Imaging.BitmapSource?>(bitmap));
    void Click(string name) => Named<Controls.Button>(window, name)
      .RaiseEvent(new Wpf.RoutedEventArgs(Controls.Primitives.ButtonBase.ClickEvent));
    try
    {
      Pump(window.InitializeAsync()); Pump(window.PreviewsReady);
      Require(queue.Snapshot.FailedCount == 65 && queue.Snapshot.Failures.Count == 65 &&
        Named<Controls.Button>(window, "ImportFailuresButton").Content.ToString()!.Contains("65"),
        "The restarted failure list or button count was truncated.");
      Click("ImportFailuresButton");
      var view = window.RootView; window.Content = null; Layout(view, new(620, 456));
      var rows = Named<Controls.ItemsControl>(window, "ImportFailures");
      Require(rows.Items.Count == WallpaperImportWindow.FailurePageSize && !Named<Controls.Button>(window, "PreviousFailurePage").IsEnabled,
        "The first failure page was not bounded.");
      Click("NextFailurePage"); Click("PreviousFailurePage");
      for (var page = 1; page < 4; page++) Click("NextFailurePage");
      Layout(view, new(620, 456));
      Require(rows.Items.Count == 5 && !Named<Controls.Button>(window, "NextFailurePage").IsEnabled &&
        Descendants<Controls.TextBlock>(rows).Any(text => text.Text.Contains(items[64].Name) && text.Text.Contains("original")),
        "The last page omitted failed requests or their original targets.");
      Click("RetryImportFailures");
      PumpUntil(() => !queue.Snapshot.IsBusy && queue.Snapshot.FailedCount == 1); Drain();
      Require(attempts.Count == 65 && attempts.All(request => request.TargetGroupId == "original") &&
        attempts.Select(request => request.Item).SequenceEqual(items.Take(65)) &&
        Named<Controls.TextBlock>(window, "ImportQueueStatus").Text.Contains("original"),
        "Retry reprocessed successes, changed groups, or omitted committed targets from the UI.");
      Click("ImportFailuresButton"); Click("ClearImportFailures");
      PumpUntil(() => queue.Snapshot.FailedCount == 0); Drain();
      Require(queue.Snapshot.CompletedCount == 64 && attempts.Count == 65 && items.All(item => File.Exists(item.MediaPath)),
        "Clearing failures affected successful entries or source files.");
    }
    finally { Pump(window.StopAsync()); Pump(queue.DisposeAsync().AsTask()); }
    using var saved = JsonDocument.Parse(File.ReadAllBytes(state));
    Require(saved.RootElement.GetProperty("Jobs").GetArrayLength() == 0, "Cleared failures remained on disk.");
    report.Add("PASS 65 failures across restart and four pages, retry to original group, completion message and durable clear");
  }

  private static async Task RestartAndCancellationAsync(string root, List<string> report)
  {
    var items = Sources(root, 3); var state = Path.Combine(root, "queue", "state.json"); var entered = NewSignal(); var cleaned = false;
    await using (var first = new ManagerImportQueue(state, async (_, _, token) =>
    {
      entered.TrySetResult(); try { await Task.Delay(Timeout.Infinite, token); } finally { cleaned = true; }
    }))
    {
      var submission = await first.EnqueueAsync(items.Take(2), null); await entered.Task; await first.StopAsync();
      Require(cleaned && !first.Snapshot.IsBusy && first.Snapshot.PendingCount == 2 && (await submission.Completion).Cancelled,
        "Shutdown did not drain active preparation and retain unfinished requests.");
    }
    var restored = new ConcurrentQueue<string>();
    await using (var next = new ManagerImportQueue(state, (request, _, _) => { restored.Enqueue(request.Item.WorkshopId); return Task.CompletedTask; }))
    {
      await next.InitializeAsync(); await UntilAsync(() => next.Snapshot.CompletedCount == 2 && !next.Snapshot.IsBusy);
      Require(restored.SequenceEqual(items.Take(2).Select(item => item.WorkshopId)), "Restart did not resume exactly the outstanding requests.");
    }
    using (var stored = JsonDocument.Parse(File.ReadAllBytes(state)))
      Require(stored.RootElement.GetProperty("Jobs").GetArrayLength() == 0, "Committed jobs remained queued after successful persistence.");
    entered = NewSignal(); cleaned = false;
    await using (var cancel = new ManagerImportQueue(state, async (_, _, token) =>
    {
      entered.TrySetResult(); try { await Task.Delay(Timeout.Infinite, token); } finally { cleaned = true; }
    }))
    {
      var pending = await cancel.EnqueueAsync(items, null); await entered.Task; await cancel.CancelAsync();
      Require(cleaned && (await pending.Completion).Cancelled && cancel.Snapshot.PendingCount == 0 && !cancel.Snapshot.IsBusy,
        "Explicit cancellation kept a queued/active task or returned before cleanup.");
    }
    await using (var empty = new ManagerImportQueue(state, (_, _, _) => throw new InvalidOperationException("Cancelled work restarted.")))
    { await empty.InitializeAsync(); Require(!empty.Snapshot.IsBusy, "Explicitly cancelled work survived restart."); }
    Require(items.All(item => File.ReadAllBytes(item.MediaPath).SequenceEqual(new byte[] { 1, 2, 3, 4 })), "Queue lifecycle changed source media.");
    report.Add("PASS persistent restart, active-render cleanup before shutdown, explicit cancel removes pending work and preserves source files");
  }

  private static async Task StrictStateAsync(string root, List<string> report)
  {
    var items = Sources(root, 1);
    var entry = new { Request = new WallpaperImportRequest(items[0], "first"), Error = (string?)"old failure" };
    var part = new { Version = 2, Jobs = new[] { entry } };
    foreach (var (name, text) in new[] { ("duplicate", "{\"Version\":1,\"Version\":1,\"Jobs\":[]}"),
      ("target", JsonSerializer.Serialize(new { Version = 2, Jobs = new[] { entry, entry } })),
      ("cross-batch", JsonSerializer.Serialize(new { Version = 3, Batches = new[] { part, part } })),
      ("missing-batch", JsonSerializer.Serialize(new { Version = 3, Batches = new[] { part } })),
      ("extra-batch", JsonSerializer.Serialize(new { Version = 3, Batches = new[] { part, part, part, part } })),
      ("bad-last-batch", JsonSerializer.Serialize(new { Version = 3, Batches = new object[] { part, new { Version = 2, Jobs = new object?[] { null } } } })),
      ("null-job", "{\"Version\":2,\"Jobs\":[null]}"),
      ("count", "{\"Version\":2,\"Jobs\":[" + string.Join(',', Enumerable.Repeat("null", ManagerImportQueue.MaximumJobs + 1)) + "]}"),
      ("unknown", "{\"Version\":1,\"Jobs\":[],\"Other\":true}"), ("version", "{\"Version\":99,\"Jobs\":[]}") })
    {
      var path = Path.Combine(root, name, "state.json"); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text);
      await using var queue = new ManagerImportQueue(path, (_, _, _) => throw new InvalidOperationException("Malformed state executed."));
      var rejected = false;
      try { await queue.InitializeAsync(); } catch (Exception error) when (error is InvalidDataException or JsonException) { rejected = true; }
      Require(rejected && File.ReadAllText(path) == text, "Malformed persistent state was accepted or overwritten: " + name);
    }
    await using (var queue = new ManagerImportQueue(Path.Combine(root, "safe", "state.json"), (_, _, _) => Task.CompletedTask))
    {
      var rejected = false;
      try { await queue.EnqueueAsync(new[] { items[0] with { RelativePath = "../escape.mp4" } }, null); }
      catch (InvalidDataException) { rejected = true; }
      Require(rejected && !File.Exists(Path.Combine(root, "safe", "state.json")), "A path-escape request was persisted.");
      var escapedName = new string('雪', 512);
      var tooLarge = Enumerable.Range(1, 3000).Select(index =>
      {
        var item = items[0]; var id = index.ToString(); var folder = Path.Combine(item.WorkshopRoot, id);
        return item with { WorkshopId = id, ProjectDirectory = folder, MediaPath = Path.Combine(folder, item.RelativePath), Name = escapedName };
      });
      rejected = false;
      try { await queue.EnqueueAsync(tooLarge, "many"); } catch (InvalidDataException) { rejected = true; }
      Require(rejected && !queue.Snapshot.IsBusy && !File.Exists(Path.Combine(root, "safe", "state.json")),
        "An oversized request containing escaped text leaked into the active or saved queue.");
      var longRoot = Path.Combine(items[0].WorkshopRoot, string.Join("\\", Enumerable.Repeat(new string('p', 190), 5)));
      var longPaths = Enumerable.Range(1, 10000).Select(index =>
      {
        var item = items[0]; var id = index.ToString(); var folder = Path.Combine(longRoot, id);
        return item with { WorkshopRoot = longRoot, WorkshopId = id, ProjectDirectory = folder, MediaPath = Path.Combine(folder, item.RelativePath) };
      });
      rejected = false;
      try { await queue.EnqueueAsync(longPaths, "many"); }
      catch (InvalidDataException error) { rejected = error.Message.Contains("8 MiB") && error.Message.Contains("重试"); }
      Require(rejected && !queue.Snapshot.IsBusy && !File.Exists(Path.Combine(root, "safe", "state.json")),
        "Over-budget long paths were truncated, persisted in part, or lacked a recovery hint.");
    }
    var legacy = Path.Combine(root, "legacy", "state.json"); Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
    File.WriteAllText(legacy, JsonSerializer.Serialize(new { Version = 1, Jobs = new[]
      { entry, new { Request = new WallpaperImportRequest(Sources(root, 2)[1], "second"), Error = (string?)null } } }));
    var groups = new ConcurrentQueue<string?>();
    await using (var restored = new ManagerImportQueue(legacy, (request, _, _) =>
      { groups.Enqueue(request.TargetGroupId); return Task.CompletedTask; }))
    {
      await restored.InitializeAsync(); await UntilAsync(() => !restored.Snapshot.IsBusy);
      Require(groups.SequenceEqual(new[] { "second" }) && restored.Snapshot.FailedCount == 1,
        "A version-one queue did not distinguish pending work from historical failures.");
      await (await restored.RetryFailedAsync()).Completion;
      Require(groups.SequenceEqual(new[] { "second", "first" }), "A legacy retry changed the target group.");
    }
    report.Add("PASS v1 pending/failed migration, strict version/unknown/duplicate/size rejection, original bytes retained and path-escape refused");
  }

  private static async Task ImportAllBoundaryAsync(string root, int count, List<string> report)
  {
    // Materialize just the sentinel files. A blocked first callback lets the
    // test inspect all 10,000 persisted descriptors without 10,000 I/O jobs.
    var first = Sources(root, 1)[0];
    var items = Enumerable.Range(1, count).Select(index =>
    {
      var id = (10000 + index).ToString(); var folder = Path.Combine(first.WorkshopRoot, id);
      return first with { WorkshopId = id, ProjectDirectory = folder, MediaPath = Path.Combine(folder, first.RelativePath) };
    }).ToArray();
    var state = Path.Combine(root, "queue", "state.json"); var entered = NewSignal();
    var snapshot = Path.Combine(root, "crash", "state.json");
    await using (var queue = new ManagerImportQueue(state, async (_, _, token) =>
    {
      entered.TrySetResult(); await Task.Delay(Timeout.Infinite, token);
    }))
    {
      var all = await queue.EnqueueAsync(items, "bulk"); await entered.Task;
      Require(all.Enqueued == new WallpaperImportEnqueueResult(count, 0) && queue.Snapshot.IsProcessing &&
        queue.Snapshot.PendingCount == count - 1 && queue.Snapshot.BatchTotalCount == count && queue.Snapshot.BatchCompletedCount == 0,
        "Import-all did not publish the entire selection together.");
      var bytes = File.ReadAllBytes(state);
      using (var document = JsonDocument.Parse(bytes))
      {
        var saved = document.RootElement;
        var large = count > ManagerImportQueue.MaximumJobs;
        var parts = large ? saved.GetProperty("Batches").EnumerateArray().ToArray() : new[] { saved };
        Require(saved.GetProperty("Version").GetInt32() == (large ? 3 : 2) &&
          parts.Length == (count + ManagerImportQueue.MaximumJobs - 1) / ManagerImportQueue.MaximumJobs &&
          parts.All(part => part.GetProperty("Version").GetInt32() == 2 &&
            part.GetProperty("Jobs").GetArrayLength() is > 0 and <= ManagerImportQueue.MaximumJobs &&
            System.Text.Encoding.UTF8.GetByteCount(part.GetRawText()) <= ManagerImportQueue.MaximumManifestBytes) &&
          parts.Sum(part => part.GetProperty("Jobs").GetArrayLength()) == count,
          "Import-all lost a partition or exceeded a checked v2 batch boundary.");
      }
      var duplicate = await queue.EnqueueAsync(new[] { items[0], items[^1], items[^1] }, "bulk");
      Require(duplicate.Enqueued == new WallpaperImportEnqueueResult(0, 3), "Cross-batch duplicate was re-enqueued.");
      if (count == 4097)
      {
        // A foreign write must not result in a partial cancel or append.
        const string external = "{\"Version\":2,\"Jobs\":[]}";
        File.WriteAllText(state, external);
        try
        {
          var rejected = 0;
          try { await queue.EnqueueAsync(new[] { first }, "another-group"); } catch (IOException) { rejected++; }
          try { await queue.CancelAsync(); } catch (IOException) { rejected++; }
          Require(rejected == 2 && File.ReadAllText(state) == external && !all.Completion.IsCompleted &&
            queue.Snapshot.PendingCount == count - 1, "Conflicting state was overwritten or changed the live queue.");
        }
        finally { File.WriteAllBytes(state, bytes); }
      }
      if (count == 10000)
      {
        async Task RefuseAsync(IEnumerable<WallpaperEngineItem> selection, string group)
        {
          var rejected = false;
          try { await queue.EnqueueAsync(selection, group); } catch (InvalidDataException) { rejected = true; }
          Require(rejected && File.ReadAllBytes(state).AsSpan().SequenceEqual(bytes) && queue.Snapshot.PendingCount == count - 1,
            "Rejected overflow or invalid tail modified an existing durable submission.");
        }
        await RefuseAsync(items.Append(items[0]), "bulk");
        await RefuseAsync(new[] { items[^1] }, "another-group");
        await RefuseAsync(items.Take(count - 1).Append(items[^1] with { RelativePath = "../escape.mp4" }), "bulk");
        Directory.CreateDirectory(Path.GetDirectoryName(snapshot)!);
        File.WriteAllBytes(snapshot, bytes); // pre-shutdown, while processing
      }
      await queue.CancelAsync();
      Require((await all.Completion).Cancelled && (await duplicate.Completion).Cancelled && !queue.Snapshot.IsBusy &&
        queue.Snapshot.CancelledCount == count && queue.Snapshot.BatchCompletedCount == count,
        "Cancelling import-all missed a partition or stranded a duplicate waiter.");
    }
    report.Add($"PASS {count} import-all, bounded atomic state, aggregate progress, duplicate suppression and complete cancellation");
    if (count != 10000) return;

    var sentinels = new[] { items[0], items[4095], items[4096], items[^1] };
    foreach (var item in sentinels.Skip(1))
    {
      Directory.CreateDirectory(item.ProjectDirectory); File.WriteAllBytes(item.MediaPath, new byte[] { 1, 2, 3, 4 });
    }
    var calls = new ConcurrentQueue<WallpaperImportRequest>();
    var resumed = NewSignal(); var release = NewSignal();
    await using (var restored = new ManagerImportQueue(snapshot, async (request, _, token) =>
    {
      calls.Enqueue(request); resumed.TrySetResult(); await release.Task.WaitAsync(token);
      if (request.Item == items[4096]) throw new InvalidDataException("Expected error in the second batch.");
    }))
    {
      await restored.InitializeAsync(); await resumed.Task;
      var waiter = await restored.EnqueueAsync(sentinels, "bulk");
      Require(waiter.Enqueued == new WallpaperImportEnqueueResult(0, 4) && restored.Snapshot.PendingCount == 9999,
        "Restart lost a later batch or accepted duplicate requests.");
      await restored.CancelAsync(request => !sentinels.Contains(request.Item));
      Require(restored.Snapshot.BatchCompletedCount == 9996 && restored.Snapshot.PendingCount == 3,
        "Filtered cancellation crossed a batch boundary incorrectly.");
      release.TrySetResult();
      var result = await waiter.Completion;
      Require(result.ImportedCount == 3 && result.Failures.Single().TargetGroupId == "bulk" && !result.Cancelled &&
        calls.Select(request => request.Item).SequenceEqual(sentinels) && calls.All(request => request.TargetGroupId == "bulk"),
        "Recovery changed order, destination, or completion results across partitions.");
    }
    await using (var retry = new ManagerImportQueue(snapshot, (request, _, _) => { calls.Enqueue(request); return Task.CompletedTask; }))
    {
      await retry.InitializeAsync();
      Require(!retry.Snapshot.IsBusy && retry.Snapshot.FailedCount == 1 && (await (await retry.RetryFailedAsync()).Completion).ImportedCount == 1 &&
        calls.Count == 5 && calls.Last().Item == items[4096], "A restart replayed successes or lost the failed destination.");
    }
    report.Add("PASS 10,001 and pending overflow, bad final path, live checkpoint recovery, cross-batch order, cancellation and failed-only resume");
  }

  private static async Task BatchedCommitAsync(string root, List<string> report)
  {
    var items = Sources(root, 6); var committed = new ConcurrentQueue<WallpaperEngineItem>();
    var fail = true; var largest = 0;
    await using (var queue = new ManagerImportQueue((item, _, _) =>
      fail && item == items[2] ? throw new InvalidDataException("Expected preparation failure.") : Task.FromResult(WorkshopMediaFiles.AsLibraryItem(item)),
      (batch, _, _) =>
      {
        largest = Math.Max(largest, batch.Count);
        if (fail && batch.Any(entry => entry.Request.Item == items[4])) throw new InvalidDataException("Expected library limit.");
        foreach (var entry in batch) committed.Enqueue(entry.Request.Item);
        return Task.FromResult(batch[0].Request.TargetGroupId!);
      }, Path.Combine(root, "batch", "state.json")))
    {
      var result = await (await queue.EnqueueAsync(items, "original")).Completion;
      Require(largest is > 1 and <= ManagerImportQueue.MaximumCommitSize && result.ImportedCount == 4 && result.Failures.Count == 2 &&
        result.Failures.All(failure => failure.TargetGroupId == "original") && queue.Snapshot.BatchCompletedCount == 6 &&
        committed.SequenceEqual(new[] { items[0], items[1], items[3], items[5] }),
        "A failed preparation or isolated bad item discarded another batch member.");
      fail = false;
      Require((await (await queue.RetryFailedAsync()).Completion).ImportedCount == 2 &&
        committed.Skip(4).SequenceEqual(new[] { items[2], items[4] }) && queue.Snapshot.BatchTotalCount == 2,
        "Batch retries replayed saved work or counted prior imports as new progress.");
    }
    var started = NewSignal(); var attempt = 0; committed.Clear();
    await using (var queue = new ManagerImportQueue((item, _, _) => Task.FromResult(WorkshopMediaFiles.AsLibraryItem(item)),
      async (batch, _, token) =>
      {
        if (++attempt == 1) { started.TrySetResult(); await Task.Delay(Timeout.Infinite, token); }
        foreach (var entry in batch) committed.Enqueue(entry.Request.Item);
        return "original";
      }, Path.Combine(root, "cancel", "state.json")))
    {
      var submitted = await queue.EnqueueAsync(items, "original"); await started.Task;
      await queue.CancelAsync(request => request.Item == items[0]);
      var outcome = await submitted.Completion;
      Require(outcome.Cancelled && outcome.ImportedCount == 5 && committed.SequenceEqual(items.Skip(1)) &&
        queue.Snapshot.BatchCompletedCount == 6 && queue.Snapshot.CancelledCount == 1,
        "Cancelling one member of a pending UI commit dropped unrelated requests.");
    }
    report.Add("PASS batched library commits, per-item preparation/save errors, failed-only retry, progress reset and single-item cancellation");
  }

  private static void WindowLifetime(string root, List<string> report)
  {
    var sources = Sources(root, 3); var release = NewSignal(); var entered = NewSignal(); var cancelled = false; var committed = 0;
    var queue = new ManagerImportQueue(Path.Combine(root, "queue", "state.json"), async (_, _, token) =>
    {
      entered.TrySetResult();
      try { await release.Task.WaitAsync(token); Interlocked.Increment(ref committed); }
      catch (OperationCanceledException) { cancelled = true; throw; }
    });
    var bridge = new QueueBridge(queue); var bitmap = Image();
    var window = new WallpaperImportWindow(null, new(false), _ => Task.FromResult<IReadOnlyList<WallpaperEngineItem>>(sources), bridge,
      loadPreview: (_, _) => Task.FromResult<Imaging.BitmapSource?>(bitmap));
    try
    {
      Pump(window.InitializeAsync()); Pump(window.PreviewsReady); window.Cards[0].IsSelected = true;
      Pump(window.BeginImportAsync(false)); Pump(entered.Task);
      window.Cards[1].IsSelected = true; Pump(window.BeginImportAsync(false)); Drain();
      Require(window.Owner is null && window.ShowInTaskbar && window.Title == "导入 Wallpaper Engine" &&
        !Descendants<Controls.Image>(window.RootView).Any(image => image.Name == "BrandLogo") &&
        Descendants<Controls.Button>(window.RootView).Single(button => button.Name == "MinimizeButton").Visibility == Wpf.Visibility.Visible,
        "The import picker retained owner-modal framing, branding, or lacked minimize.");
      Require(Named<Controls.TextBox>(window, "ImportSearch").IsEnabled && Named<Controls.Button>(window, "ImportSelectedButton").IsEnabled &&
        Named<Controls.Button>(window, "ImportAllButton").IsEnabled && queue.Snapshot.PendingCount == 1,
        "Busy imports locked selection/search or duplicated an appended source.");
      window.ConstrainToWorkArea(800, 480); window.Width = 620;
      var view = window.RootView; window.Content = null; Layout(view, new(620, 456));
      var select = Bounds(Named<Controls.Button>(window, "SelectImportPage"), view);
      var clear = Bounds(Named<Controls.Button>(window, "ClearImportSelection"), view);
      var all = Bounds(Named<Controls.Button>(window, "ImportAllButton"), view);
      Require(select.Left < clear.Left && clear.Left < all.Left && Math.Abs(select.Top - all.Top) < 1 && all.Bottom <= 456,
        "Page selection controls are not together at the footer to the left of import-all.");
      var viewport = Descendants<Controls.ScrollContentPresenter>(Named<Controls.ScrollViewer>(window, "ImportListScroll")).First();
      var firstCard = (Wpf.DependencyObject)Named<Controls.ItemsControl>(window, "ImportCards").Items[0];
      var image = Descendants<Controls.Image>(firstCard).Single(candidate => candidate.Source is not null);
      var imageBounds = Bounds(image, viewport);
      Require(imageBounds.Top >= 0 && imageBounds.Bottom <= viewport.ActualHeight + 1 && imageBounds.Height >= 50,
        $"Busy queue status clipped or over-shrank the first compact preview: {imageBounds}, viewport {viewport.ActualHeight}.");
      SaveBitmap(view, new(620, 456), "codex-a12-import-busy-620x456.png");
      Pump(window.StopAsync());
      Require(!cancelled && queue.Snapshot.IsBusy && committed == 0, "Closing the import picker cancelled or prematurely completed application work.");
      release.TrySetResult(); PumpUntil(() => queue.Snapshot.CompletedCount == 2 && !queue.Snapshot.IsBusy);
      Require(committed == 2 && !cancelled && new System.Windows.Interop.WindowInteropHelper(window).Handle == IntPtr.Zero,
        "Closing the picker lost queued work or the offscreen fixture created a HWND.");
      report.Add("PASS modeless/no owner/minimize/plain title, append with active controls, footer order, close drains previews but retains queue");
    }
    finally { release.TrySetResult(); Pump(window.StopAsync()); Pump(queue.DisposeAsync().AsTask()); }
  }

  private static void ConcurrentLibrary(RuntimeProvisioner runtime, string root, List<string> report)
  {
    var sources = Sources(root, 1); var library = Path.Combine(root, "local"); Directory.CreateDirectory(library);
    var local = Path.Combine(library, "keep current.png"); SaveImage(local);
    var settings = new AppSettings { LibraryPath = library }; var group = WallpaperLibraryState.CreateGroup(settings, "Keep");
    var second = WallpaperLibraryState.CreateGroup(settings, "Second");
    var disappearing = WallpaperLibraryState.CreateGroup(settings, "Deleted while pending");
    var localItem = new WallpaperItem(local, "keep current", ".png", WallpaperKind.Image, new FileInfo(local).Length, File.GetLastWriteTimeUtc(local));
    WallpaperLibraryState.AddToGroup(settings, group.Id, localItem);
    var store = new SettingsStore(Path.Combine(root, "settings.json")); store.Save(settings);
    var host = new FakeHost();
    var service = new DreamSkinService(runtime, (_, _, _) => throw new InvalidOperationException("Fixture requested a client command."),
      host, Path.Combine(root, "cache"), clientRunningProbe: () => true);
    var callbacks = new DeferredContext(); var previous = SynchronizationContext.Current;
    SynchronizationContext.SetSynchronizationContext(callbacks);
    var model = new ManagerViewModel(service, store, enableStartupIntegration: false);
    SynchronizationContext.SetSynchronizationContext(previous);
    try
    {
      Pump(model.InitializeAsync()); Pump(model.ThumbnailsReady);
      model.SelectedWallpaper = model.Wallpapers.Single(); var selected = model.SelectedWallpaper;
      model.SelectedGroup = model.Groups.Single(value => value.Id == group.Id); Pump(model.ReloadLibraryAsync());
      Pump(model.EnqueueWallpaperEngineAsync(sources)); Require(model.IsImportQueueBusy, "A pending UI commit was not considered busy.");
      model.RevealPercent = 47; model.FitMode = WallpaperFitMode.Tile; model.CloseToTray = false;
      Pump(model.RenameGroupAsync(model.SelectedGroup!, "Still selected")); model.SearchText = "keep";
      var selectedGroup = model.SelectedGroup;
      PumpUntil(() => { callbacks.Drain(); return model.ImportQueueStatus.CompletedCount == 1 && !model.IsImportQueueBusy; });
      Pump(model.ReloadLibraryAsync());
      Require(model.SearchText == "keep" && ReferenceEquals(model.SelectedWallpaper, selected) &&
        ReferenceEquals(model.SelectedGroup, selectedGroup) && model.RevealPercent == 47 && model.FitMode == WallpaperFitMode.Tile &&
        !model.CloseToTray && store.Load().WallpaperEngineImports.Count == 1,
        "A background commit replaced a newer library setting, group, selection, search, or draft.");
      Pump(model.EnqueueWallpaperEngineAsync(sources));
      var source = sources[0]; var reference = new WallpaperEngineReference { WorkshopRoot = source.WorkshopRoot,
        WorkshopId = source.WorkshopId, RelativePath = source.RelativePath, Name = source.Name };
      var imported = new WallpaperCard(new WallpaperItem(source.MediaPath, source.Name, ".MP4", WallpaperKind.Video,
        source.Length, File.GetLastWriteTime(source.MediaPath), WallpaperSource.WallpaperEngine, reference)) { Thumbnail = Image() };
      Pump(model.RemoveLibraryItemAsync(imported)); callbacks.Drain();
      Require(store.Load().WallpaperEngineImports.Count == 0 && !model.IsImportQueueBusy &&
        ReferenceEquals(model.SelectedWallpaper, selected) && host.Applies == 0,
        "Removing a pending source was undone by a late import callback or touched an unrelated preview.");
      report.Add("PASS real VM deferred commit merges newest library settings, preserves search/group/draft and removal cancels late resurrection");
      foreach (var destination in new[] { group, disappearing, second })
      {
        model.SelectedGroup = model.Groups.Single(value => value.Id == destination.Id);
        Require(Pump(model.EnqueueWallpaperEngineAsync(sources)).AddedCount == 1, "VM collapsed a new destination.");
      }
      Pump(model.DeleteGroupAsync(model.Groups.Single(value => value.Id == disappearing.Id)));
      PumpUntil(() => { callbacks.Drain(); return !model.IsImportQueueBusy; }); callbacks.Drain();
      var stored = store.Load(); var key = WallpaperLibraryState.KeyFor(imported.Item);
      Require(stored.WallpaperEngineImports.Count == 1 &&
        new[] { group.Id, second.Id }.All(id => stored.LibraryGroups.Single(value => value.Id == id).WallpaperKeys.Contains(key)) &&
        model.ImportQueueStatus.CompletedTargets.SequenceEqual(new[] { "Still selected", "Second" }) &&
        model.ImportQueueStatus.Failures.Single().TargetGroupId == disappearing.Id,
        "Committed memberships or current names were lost, or the VM reported success for a deleted target.");
      report.Add("PASS real VM persisted both groups, one media reference and a separate error for the deleted group");
    }
    finally { Pump(model.StopImportQueueAsync()); callbacks.Drain(); model.Dispose(); }
  }

  private static WallpaperEngineItem[] Sources(string root, int count)
  {
    var workshop = Path.Combine(root, "workshop"); Directory.CreateDirectory(workshop);
    return Enumerable.Range(1, count).Select(index =>
    {
      var id = (10000 + index).ToString(); var project = Path.Combine(workshop, id); Directory.CreateDirectory(project);
      var media = Path.Combine(project, "clip.mp4"); File.WriteAllBytes(media, new byte[] { 1, 2, 3, 4 });
      File.WriteAllText(Path.Combine(project, "project.json"), "{\"type\":\"video\",\"file\":\"clip.mp4\"}");
      return new WallpaperEngineItem(id, "Private video " + index, workshop, project, "clip.mp4", media, WallpaperKind.Video, 4);
    }).ToArray();
  }
  private static Imaging.BitmapSource Image()
  { var bitmap = Imaging.BitmapSource.Create(2, 2, 96, 96, Media.PixelFormats.Bgra32, null, Enumerable.Repeat(new byte[] { 50, 170, 210, 255 }, 4).SelectMany(value => value).ToArray(), 8); bitmap.Freeze(); return bitmap; }
  private static void SaveImage(string path)
  { var encoder = new Imaging.PngBitmapEncoder(); encoder.Frames.Add(Imaging.BitmapFrame.Create(Image())); using var file = File.Create(path); encoder.Save(file); }
  private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
  private static async Task UntilAsync(Func<bool> condition)
  { var clock = Stopwatch.StartNew(); while (!condition()) { if (clock.Elapsed > TimeSpan.FromSeconds(15)) throw new TimeoutException("Import queue fixture timed out."); await Task.Delay(5); } }
  private static void Pump(Task task) { PumpUntil(() => task.IsCompleted); task.GetAwaiter().GetResult(); }
  private static T Pump<T>(Task<T> task) { Pump((Task)task); return task.GetAwaiter().GetResult(); }
  private static void PumpUntil(Func<bool> condition)
  { var clock = Stopwatch.StartNew(); while (!condition()) { if (clock.Elapsed > TimeSpan.FromSeconds(20)) throw new TimeoutException("A12 import fixture timed out."); Drain(); Thread.Sleep(2); } }
  private static void Drain()
  { var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false)); Dispatcher.PushFrame(frame); }
  private static void Layout(Wpf.FrameworkElement view, Wpf.Size size) { view.Measure(size); view.Arrange(new Wpf.Rect(size)); view.UpdateLayout(); Drain(); view.UpdateLayout(); }
  private static Wpf.Rect Bounds(Wpf.FrameworkElement child, Wpf.FrameworkElement root) => child.TransformToAncestor(root).TransformBounds(new Wpf.Rect(child.RenderSize));
  private static T Named<T>(WallpaperImportWindow window, string name) where T : Wpf.FrameworkElement => (T)window.FindName(name);
  private static IEnumerable<T> Descendants<T>(Wpf.DependencyObject root) where T : Wpf.DependencyObject
  { if (root is T match) yield return match; for (var i = 0; i < Media.VisualTreeHelper.GetChildrenCount(root); i++) foreach (var child in Descendants<T>(Media.VisualTreeHelper.GetChild(root, i))) yield return child; }
  private static void SaveBitmap(Wpf.FrameworkElement root, Wpf.Size size, string filename)
  { var bitmap = new Imaging.RenderTargetBitmap((int)(size.Width * 1.5), (int)(size.Height * 1.5), 144, 144, Media.PixelFormats.Pbgra32); bitmap.Render(root); var encoder = new Imaging.PngBitmapEncoder(); encoder.Frames.Add(Imaging.BitmapFrame.Create(bitmap)); using var file = File.Create(Path.Combine(Path.GetTempPath(), filename)); encoder.Save(file); }
  private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
  private sealed class DeferredContext : SynchronizationContext
  {
    private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _pending = new();
    public override void Post(SendOrPostCallback callback, object? state) => _pending.Enqueue((callback, state));
    public void Drain() { while (_pending.TryDequeue(out var item)) item.Callback(item.State); }
  }
  private sealed class QueueBridge : IWallpaperImportQueue
  {
    private readonly ManagerImportQueue _queue;
    public QueueBridge(ManagerImportQueue queue) { _queue = queue; queue.StatusChanged += (_, snapshot) => ImportQueueChanged?.Invoke(this, snapshot); }
    public WallpaperImportQueueSnapshot ImportQueueStatus => _queue.Snapshot;
    public event EventHandler<WallpaperImportQueueSnapshot>? ImportQueueChanged;
    public async Task<WallpaperImportEnqueueResult> EnqueueWallpaperEngineAsync(IReadOnlyList<WallpaperEngineItem> items, CancellationToken cancellationToken = default) =>
      (await _queue.EnqueueAsync(items, null, cancellationToken)).Enqueued;
    public Task CancelWallpaperImportsAsync() => _queue.CancelAsync();
    public Task RetryFailedImportsAsync() => _queue.RetryFailedAsync();
    public Task ClearFailedImportsAsync() => _queue.ClearFailedAsync();
  }
  private sealed class FakeHost : IWallpaperHost
  {
    public bool IsActive => false; public bool IsPaused => false; public int RevealPercent => 25; public int Applies { get; private set; }
    public Task ApplyAsync(string path, WallpaperKind kind, IReadOnlyCollection<string> executables, CancellationToken token, WallpaperPresentation? presentation = null)
    { Applies++; throw new InvalidOperationException("Import fixture attempted native apply."); }
    public void SetReveal(int value) { } public void Pause() { } public void Resume() { } public void Remove() { } public void Dispose() { }
  }
}

// Shared only by offscreen UI regressions; queue correctness uses the real
// durable ManagerImportQueue above, not this display-state fixture.
internal sealed class ImportQueueUiFixture : IWallpaperImportQueue, INotifyPropertyChanged
{
  private readonly HashSet<string> _pending = new(StringComparer.OrdinalIgnoreCase);
  public WallpaperImportQueueSnapshot ImportQueueStatus { get; private set; } = WallpaperImportQueueSnapshot.Empty;
  public bool CanEnqueueImports { get; private set; } = true;
  public List<IReadOnlyList<WallpaperEngineItem>> Submissions { get; } = new();
  public int CancelCalls { get; private set; }
  public event EventHandler<WallpaperImportQueueSnapshot>? ImportQueueChanged;
  public event PropertyChangedEventHandler? PropertyChanged;
  public Task<WallpaperImportEnqueueResult> EnqueueWallpaperEngineAsync(IReadOnlyList<WallpaperEngineItem> items, CancellationToken cancellationToken = default)
  {
    cancellationToken.ThrowIfCancellationRequested(); var snapshot = items.ToArray(); Submissions.Add(snapshot);
    var added = snapshot.Count(item => _pending.Add(ManagerImportQueue.KeyFor(item)));
    if (_pending.Count > 0) Publish(ImportQueueStatus with { IsProcessing = true, PendingCount = _pending.Count - 1,
      CurrentName = snapshot.FirstOrDefault()?.Name ?? "", Stage = "正在处理私有队列" });
    return Task.FromResult(new WallpaperImportEnqueueResult(added, snapshot.Length - added));
  }
  public Task CancelWallpaperImportsAsync()
  {
    CancelCalls++; var count = _pending.Count; _pending.Clear();
    Publish(ImportQueueStatus with { PendingCount = 0, IsProcessing = false, CancelledCount = ImportQueueStatus.CancelledCount + count, CurrentName = "", Stage = "" });
    return Task.CompletedTask;
  }
  public void Publish(WallpaperImportQueueSnapshot snapshot)
  { ImportQueueStatus = snapshot; if (!snapshot.IsBusy) _pending.Clear(); ImportQueueChanged?.Invoke(this, snapshot); }
  public Task RetryFailedImportsAsync() => throw new NotSupportedException();
  public Task ClearFailedImportsAsync() => throw new NotSupportedException();
  public void SetReserved(bool reserved)
  { CanEnqueueImports = !reserved; PropertyChanged?.Invoke(this, new(nameof(CanEnqueueImports))); }
}
