using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.Principal;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

internal static class DesktopInstanceTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(6);

    internal static async Task RunAsync()
    {
        string id = Guid.NewGuid().ToString("N");
        var messages = new ConcurrentQueue<string[]>();
        await using (var first = await DesktopInstance.OpenAsync(["initial"], messages.Enqueue, instanceId: id)
            ?? throw new InvalidOperationException("Uncontested launch lost ownership."))
        {
            Check(messages.IsEmpty, "initial arguments echoed");
            await ForwardAsync(id, []);
            string[] files = [@"C:\示例 01\A, [测试] $1 # 🎬.mkv", @"D:\字幕 & 文本\字幕.ass"];
            await ForwardAsync(id, files);
            Check(messages.TryDequeue(out var empty) && empty.Length == 0, "empty activation");
            Check(messages.TryDequeue(out var paths) && paths.SequenceEqual(files), "argument boundaries");
            for (int i = 0; i < 12; i++) await ForwardAsync(id, [$"{i}.mp4"]);
            for (int i = 0; i < 12; i++)
                Check(messages.TryDequeue(out var page) && page.SequenceEqual([$"{i}.mp4"]), "rapid opens");

            await ExpectAsync<ArgumentException>(() => ForwardAsync(id, [new string('a', 32_768)]));
            await ExpectAsync<ArgumentException>(() => ForwardAsync(id, Enumerable.Repeat("a", 33).ToArray()));
            await ExpectAsync<ArgumentException>(() => ForwardAsync(id, ["bad\0name"]));
            await ExpectAsync<ArgumentException>(() => ForwardAsync(id, ["\ud800"]));
            string maximum = new('中', 32_767);
            await ForwardAsync(id, [maximum]);
            Check(messages.TryDequeue(out var largest) && largest.SequenceEqual([maximum]), "large message boundaries");

            // Invalid lengths, invalid counts and a client that never completes its frame must
            // not dispatch requests or disable subsequent launches.
            for (int i = 0; i < 8; i++) (await ConnectAsync(id)).Dispose();
            using (var client = await ConnectAsync(id))
                await client.WriteAsync(new byte[] { 255, 255, 255, 127 });
            using (var client = await ConnectAsync(id))
                await client.WriteAsync(new byte[] { 1, 0, 0, 0, 255 });
            using (var client = await ConnectAsync(id))
                await client.WriteAsync(new byte[] { 5, 0, 0, 0, 1, 1, 0, 0, 216 });
            using (var stalled = await ConnectAsync(id))
            {
                await stalled.WriteAsync(new byte[] { 7, 0 });
                await ForwardAsync(id, ["recovered"]);
            }
            Check(messages.TryDequeue(out var valid) && valid.SequenceEqual(["recovered"]) && messages.IsEmpty,
                "recovery after invalid frames");
            using (var stalled = await ConnectAsync(id))
                await first.DisposeAsync().AsTask().WaitAsync(Limit);
            first.Dispose();
        }

        await using (var restart = await DesktopInstance.OpenAsync([], messages.Enqueue, instanceId: id))
        {
            Check(restart != null, "reacquire after disposal");
            await ForwardAsync(id, ["again"]);
            Check(messages.TryDequeue(out var args) && args.SequenceEqual(["again"]), "restart activation");
        }

        await VerifyElectionAsync();
        await VerifyCancellationAsync();
        await VerifyCallbackFailureAsync();
        Console.WriteLine("PASS  desktop instance · activation, concurrent launches, protocol bounds and restart");
    }

    private static async Task VerifyElectionAsync()
    {
        string id = Guid.NewGuid().ToString("N");
        var messages = new ConcurrentQueue<string[]>();
        const int launches = 12;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, launches).Select(async i =>
        {
            await gate.Task.ConfigureAwait(false);
            return await DesktopInstance.OpenAsync([i.ToString()], messages.Enqueue, instanceId: id);
        }).ToArray();
        gate.SetResult();
        try
        {
            var results = await Task.WhenAll(tasks).WaitAsync(Limit);
            Check(results.Count(x => x != null) == 1, "multiple primary instances");
            var forwarded = messages.Select(x => int.Parse(x.Single())).Order().ToArray();
            var expected = Enumerable.Range(0, launches).Where(i => results[i] == null);
            Check(forwarded.SequenceEqual(expected), "missing or duplicated concurrent launch");
        }
        finally
        {
            foreach (var task in tasks)
                if (task.IsCompletedSuccessfully) task.Result?.Dispose();
        }
    }

    private static async Task VerifyCancellationAsync()
    {
        string id = Guid.NewGuid().ToString("N");
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await ExpectAsync<OperationCanceledException>(() => DesktopInstance.OpenAsync([], _ => { }, canceled.Token, id));

        // An isolated protocol peer accepts the request without acknowledging it.
        using var peer = new NamedPipeServerStream(DesktopInstance.PipeName(id), PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
        using var stop = new CancellationTokenSource();
        var pending = DesktopInstance.OpenAsync([], _ => { }, stop.Token, id);
        await peer.WaitForConnectionAsync().WaitAsync(Limit);
        await peer.ReadExactlyAsync(new byte[4]).AsTask().WaitAsync(Limit);
        await stop.CancelAsync();
        await ExpectAsync<OperationCanceledException>(() => pending);
    }

    private static async Task VerifyCallbackFailureAsync()
    {
        string id = Guid.NewGuid().ToString("N");
        int received = 0;
        await using var primary = await DesktopInstance.OpenAsync([], _ =>
        {
            if (Interlocked.Increment(ref received) == 1) throw new InvalidOperationException();
        }, instanceId: id);
        await ExpectAsync<IOException>(() => ForwardAsync(id, ["test.mkv"]));
        await ForwardAsync(id, []);
        Check(received == 2, "callback failure interrupted listener");
    }

    private static async Task ForwardAsync(string id, string[] args)
    {
        using var owner = await DesktopInstance.OpenAsync(args, _ => { }, instanceId: id).WaitAsync(Limit);
        Check(owner == null, "secondary launch became primary");
    }

    private static async Task<NamedPipeClientStream> ConnectAsync(string id)
    {
        var client = new NamedPipeClientStream(".", DesktopInstance.PipeName(id), PipeDirection.InOut,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
        try
        {
            await client.ConnectAsync(2000);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action().WaitAsync(Limit); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Check(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException($"Desktop instance regression: {reason}");
    }
}
