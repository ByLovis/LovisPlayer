using System.Threading.Channels;

namespace LovisPlayer.Core;

/// <summary>Preserve Start → Progress → Stop order even on a slow network, coalescing transient updates.</summary>
public sealed class ProgressReporter
{
    private readonly EmbyClient _client;
    private readonly PlaybackTicket _ticket;
    private readonly Channel<(string Action, ProgressState State)> _queue = Channel.CreateBounded<(string, ProgressState)>(
        new BoundedChannelOptions(8) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Task _pump;
    private readonly CancellationTokenSource _lifetime = new();
    private ProgressState? _final;
    public event Action? Failed;

    public ProgressReporter(EmbyClient client, PlaybackTicket ticket, ProgressState initial, Task? priorStop = null)
    {
        _client = client;
        _ticket = ticket;
        _pump = RunAsync(initial, priorStop);
    }

    public void Update(string action, ProgressState state)
    {
        if (action is not ("Start" or "Stop") && Volatile.Read(ref _final) == null)
            _queue.Writer.TryWrite((action, state));
    }

    public async Task StopAsync(ProgressState state)
    {
        // The final sample must never be dropped by the bounded progress queue. Only the first
        // caller closes it, all callers await the same in-flight reports.
        bool first = Interlocked.CompareExchange(ref _final, state, null) == null;
        if (first)
        {
            _lifetime.CancelAfter(TimeSpan.FromSeconds(5));
            _queue.Writer.TryComplete();
        }
        try { await _pump.ConfigureAwait(false); }
        finally { if (first) _lifetime.Dispose(); }
    }

    private async Task RunAsync(ProgressState initial, Task? priorStop)
    {
        // An earlier player can still be retiring on the same Emby device. Serialize
        // reports only, leaving file preparation, decode and the UI independent.
        if (priorStop != null)
        {
            try { await priorStop.WaitAsync(_lifetime.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { Failed?.Invoke(); return; }
        }
        await SendAsync("Start", initial).ConfigureAwait(false);
        await foreach (var (action, state) in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (Volatile.Read(ref _final) == null)
                await SendAsync(action, state).ConfigureAwait(false);
        }
        if (Volatile.Read(ref _final) is { } final)
            await SendAsync("Stop", final).ConfigureAwait(false);
    }

    private async Task SendAsync(string action, ProgressState state)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try { await _client.ReportAsync(_ticket, state, action, timeout.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is ServiceException or HttpRequestException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            Failed?.Invoke();
        }
    }
}
