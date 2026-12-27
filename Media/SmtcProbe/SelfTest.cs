using MacDock.Media;

Console.OutputEncoding = System.Text.Encoding.UTF8;
static void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException(name);
}

var preCtor = System.Diagnostics.Stopwatch.StartNew();
using (var pre = new SmtcMediaService())
{
    Console.WriteLine($"First constructor returned after {preCtor.ElapsedMilliseconds} ms");
    var wait = System.Diagnostics.Stopwatch.StartNew();
    while (!pre.IsAvailable && wait.ElapsedMilliseconds < 3000) Thread.Sleep(20);
    if (!pre.IsAvailable)
    {
        var init = (Task)typeof(SmtcMediaService).GetField("initTask", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(pre)!;
        Console.WriteLine($"Pre init task {init.Status}: {init.Exception}");
    }
    Check(pre.IsAvailable, "background initialization before Start");
    pre.Stop();
    Check(pre.IsAvailable, "Stop keeps API available");
    pre.Start();
    pre.Start();
    wait.Restart();
    while (!pre.Current.HasSession && wait.ElapsedMilliseconds < 3000) Thread.Sleep(20);
    Check(!pre.Current.HasSession, "no media session");
    Check(!pre.Current.Title.Any() && pre.Current.ArtworkDataUrl == null, "no stale metadata");
}

using var service = new SmtcMediaService();
var count = 0;
service.Changed += snapshot =>
{
    Interlocked.Increment(ref count);
    Check(snapshot.GetType() == typeof(MediaSnapshot), "exact snapshot type");
};
var refresh = typeof(SmtcMediaService).GetMethod("ReadAsync",
    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("diagnostic refresh missing");
service.Start();
await Task.Delay(1600);
var afterListen = Volatile.Read(ref count);
var sessionRefresh = typeof(SmtcMediaService).GetMethod("SourceChanged",
    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("event diagnostic missing");
sessionRefresh.Invoke(service, [null, null]);
await Task.Delay(350);
var afterEvent = Volatile.Read(ref count);
Check(afterListen == afterEvent, "no event burst without media changes");
service.Stop();
await Task.Delay(300);
await ((Task)refresh.Invoke(service, null)!).WaitAsync(TimeSpan.FromSeconds(2));
var after = Volatile.Read(ref count);
Check(afterEvent == after, "no publication after Stop");
Console.WriteLine($"Idle on host: listened for 1600 ms, Changed={afterListen}; after event flood Changed={afterEvent}; after Stop+refresh Changed={after}");
service.Start();
service.Start();
await Task.Delay(1600);
Check(Volatile.Read(ref count) == 0 && service.Current.UpdatedAt == default, "no reset snapshot on restart");
try
{
    await service.PlayPauseAsync().WaitAsync(TimeSpan.FromSeconds(2));
}
catch (TimeoutException)
{
    Console.WriteLine("Single PlayPause timed out after restart");
    throw;
}
service.Dispose();

var failureMessages = 0;
var rejected = true;
service.Changed += _ => rejected = false;
service.CommandFailed += reason =>
{
    Console.WriteLine($"CommandFailed: {reason}");
    if (reason == "SMTC is not available." || reason == "No media session." ||
        reason.StartsWith("Media control failed:", StringComparison.Ordinal))
        failureMessages++;
    else rejected = false;
};
var tasks = new[] { service.PlayPauseAsync(), service.NextAsync(), service.PreviousAsync() };
var controls = Task.WhenAll(tasks);
Console.WriteLine($"Before controls: {string.Join(",", tasks.Select(t => $"{t.Status}:{t.Id}"))}");
try
{
    await controls.WaitAsync(TimeSpan.FromSeconds(5));
}
catch (Exception ex)
{
    Console.WriteLine($"{ex.GetType().Name}: {ex.Message}; Task progress: {string.Join(",", tasks.Select(t => $"{t.Status}:{t.Id}"))}; callbacks={failureMessages}"); 
    throw;
}
await Task.Yield();
using (var timeout = new CancellationTokenSource(5000))
{
    await controls.WaitAsync(timeout.Token);
    Check(failureMessages == 3, "each control failure is reported");
    Check(tasks.All(t => t.IsCompletedSuccessfully && !t.Result), "no session: all rejected without media effects");
}
Check(rejected, "no command side effects or metadata received");
service.Dispose();
Check(!await service.NextAsync().WaitAsync(TimeSpan.FromSeconds(2)), "controls after dispose");
Check(failureMessages >= 4, "post-dispose control failure is reported");
Check(!service.IsAvailable, "disposed availability");
service.Start();
service.Stop();
service.Dispose();
Console.WriteLine("PASS: background init/stop/restart/duplicate Start/no-session controls/failed controls without media activity/dispose/idle event coalescing");
GC.KeepAlive(service);
