using System.Diagnostics;
using System.Text;
using MacDock.Media;

Console.OutputEncoding = Encoding.UTF8;
using var service = new SmtcMediaService();
var clock = Stopwatch.StartNew();
int changed = 0;
service.Changed += _ => Interlocked.Increment(ref changed);
service.CommandFailed += reason => Console.WriteLine($"CommandFailed: {reason}");
service.Start();
Console.WriteLine($"Created in {clock.ElapsedMilliseconds} ms; listening...");
await Task.Delay(TimeSpan.FromSeconds(6));
var current = service.Current;
service.Stop();
Console.WriteLine($"IsAvailable={service.IsAvailable}; ChangedEvents={Volatile.Read(ref changed)}");
Console.WriteLine($"HasSession={current.HasSession}; Title={current.Title}; Artist={current.Artist}; Album={current.Album}; AppId={current.AppId}");
Console.WriteLine($"IsPlaying={current.IsPlaying}; Status={current.Status}; PositionMs={current.PositionMs}; DurationMs={current.DurationMs}");
Console.WriteLine($"ArtworkDataUrlLength={current.ArtworkDataUrl?.Length ?? 0}; ArtworkPrefix={current.ArtworkDataUrl?[..Math.Min(32, current.ArtworkDataUrl.Length)] ?? "(none)"}");
Console.WriteLine($"UpdatedAt={current.UpdatedAt:O}; ExitElapsedMs={clock.ElapsedMilliseconds}");
Console.WriteLine($"PropertyTypes: HasSession={current.HasSession.GetType().Name}; Title={current.Title.GetType().Name}; Artist={current.Artist.GetType().Name}; " +
    $"Album={current.Album.GetType().Name}; AppId={current.AppId.GetType().Name}; IsPlaying={current.IsPlaying.GetType().Name}; " +
    $"Status={current.Status.GetType().Name}; PositionMs={current.PositionMs.GetType().Name}; DurationMs={current.DurationMs.GetType().Name}; " +
    $"ArtworkDataUrl={current.ArtworkDataUrl?.GetType().Name ?? "string?"}; UpdatedAt={current.UpdatedAt.GetType().Name}");
Console.WriteLine($"PublicMembers: {string.Join(", ", typeof(SmtcMediaService).GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly).Select(m => m.MemberType + ":" + m.Name).OrderBy(s => s, StringComparer.Ordinal))}");
