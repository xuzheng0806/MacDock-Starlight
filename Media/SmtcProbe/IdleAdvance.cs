using MacDock.Media;

namespace AutoIdleProbe
{
static class Program
{
static async Task<int> Main()
{
Console.OutputEncoding = System.Text.Encoding.UTF8;
using var service = new SmtcMediaService();
var count = 0;
service.Changed += _ => Interlocked.Increment(ref count);
var clock = System.Diagnostics.Stopwatch.StartNew();
while (!service.IsAvailable && clock.ElapsedMilliseconds < 3000) Thread.Sleep(20);
if (!service.IsAvailable) throw new TimeoutException("SMTC unavailable");
for (int i = 0; i < 5; i++)
{
    await Task.Delay(260);
    service.Changed += _ => { };
    if (Volatile.Read(ref count) != 0 || service.Current.UpdatedAt != default)
        throw new InvalidOperationException("Changed without metadata difference");
}
service.Stop();
service.Start();
await Task.Delay(260);
if (Volatile.Read(ref count) != 0 || service.Current.Title != "")
    throw new InvalidOperationException("Stop did not halt listening");
var single = service.PlayPauseAsync();
var singleStatus = single.Status.ToString();
if (singleStatus == "RanToCompletion" && single.Result) throw new InvalidOperationException("Unexpected successful media toggle with no session");
if (singleStatus != "RanToCompletion")
    Console.WriteLine($"Control pending: {singleStatus}; id={single.Id}");
Console.WriteLine($"Created={service.IsAvailable}; idle Changed={count}; reset={service.Current.UpdatedAt == default}; PlayPause={singleStatus}");
return 0;
}
}
}
