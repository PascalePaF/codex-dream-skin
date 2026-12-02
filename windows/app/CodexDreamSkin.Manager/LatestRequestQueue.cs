namespace CodexDreamSkin.Manager;

/// <summary>
/// Serializes UI-thread requests while retaining only the latest waiting item.
/// The active operation is allowed to finish so an atomic theme import is never
/// interrupted halfway through. Other manager operations can pause the pump.
/// </summary>
internal sealed class LatestRequestQueue<T>(Func<bool> canRun, Func<T, Task> apply)
  where T : class
{
  private T? _pending;
  private bool _running;

  public Task EnqueueAsync(T item)
  {
    _pending = item;
    return ResumeAsync();
  }

  public void Clear() => _pending = null;

  public async Task ResumeAsync()
  {
    if (_running || !canRun())
    {
      return;
    }

    _running = true;
    try
    {
      while (_pending is not null && canRun())
      {
        var item = _pending;
        _pending = null;
        await apply(item);
      }
    }
    finally
    {
      _running = false;
    }
  }
}
