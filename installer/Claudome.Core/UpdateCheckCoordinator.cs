using System.Net;
using System.Net.Http;
namespace ClaudeSetup;

public enum UpdateCheckPhase { NotChecked, Checking, Available, Current, Failed }
public sealed record UpdateCheckSnapshot(UpdateCheckPhase Phase, UpdateCheckResult? Result, string Error, bool Transient, DateTime CheckedUtc);

/// <summary>One in-flight request; a manual check invalidates the queued startup retry.</summary>
public sealed class UpdateCheckCoordinator : IDisposable
{
    private readonly object gate = new();
    private readonly Func<CancellationToken, Task<UpdateCheckResult>> fetch;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly CancellationTokenSource lifetime = new();
    private Task<UpdateCheckSnapshot>? running;
    private int manualRevision;
    private bool started;
    public event Action<UpdateCheckSnapshot>? Changed;
    public UpdateCheckSnapshot Snapshot { get; private set; } = new(UpdateCheckPhase.NotChecked, null, "", false, default);
    public UpdateCheckCoordinator(Func<CancellationToken, Task<UpdateCheckResult>> fetch,
        Func<TimeSpan, CancellationToken, Task>? delay = null) { this.fetch=fetch; this.delay=delay ?? Task.Delay; }
    public Task<UpdateCheckSnapshot> CheckAsync(bool manual)
    {
        lock(gate) {
            if(manual) manualRevision++;
            if(lifetime.IsCancellationRequested) return Task.FromCanceled<UpdateCheckSnapshot>(lifetime.Token);
            return running is { IsCompleted:false } ? running : running=ExecuteAsync();
        }
    }
    public async Task StartAsync()
    {
        int revision;
        lock(gate) { if(started) return; started=true; revision=manualRevision; }
        try {
            var first=await CheckAsync(false);
            if(first.Phase!=UpdateCheckPhase.Failed || !first.Transient) return;
            await delay(TimeSpan.FromSeconds(15),lifetime.Token);
            Task<UpdateCheckSnapshot> retry;
            lock(gate) {
                if(revision!=manualRevision || lifetime.IsCancellationRequested) return;
                retry=CheckAsync(false);
            }
            await retry;
        } catch(OperationCanceledException) when(lifetime.IsCancellationRequested) { }
    }
    private void Publish(UpdateCheckSnapshot value) { Snapshot=value; Changed?.Invoke(value); }
    private async Task<UpdateCheckSnapshot> ExecuteAsync()
    {
        Publish(Snapshot with { Phase=UpdateCheckPhase.Checking,Error="",Transient=false });
        try {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            var result=await fetch(timeout.Token);
            Publish(new(result.HasUpdate?UpdateCheckPhase.Available:UpdateCheckPhase.Current,result,"",false,DateTime.UtcNow));
        } catch(OperationCanceledException) when(lifetime.IsCancellationRequested) { throw; }
        catch(Exception ex) {
            bool transient=ex is OperationCanceledException || ex is HttpRequestException h &&
                (h.StatusCode is null || h.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)h.StatusCode>=500);
            Publish(new(UpdateCheckPhase.Failed,Snapshot.Result,Redaction.SafeError(ex),transient,DateTime.UtcNow));
        }
        return Snapshot;
    }
    public void Dispose() { lifetime.Cancel(); }
}
