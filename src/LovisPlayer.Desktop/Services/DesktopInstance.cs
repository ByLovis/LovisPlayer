using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LovisPlayer.Desktop.Services;

/// <summary>
/// A single, persistent pipe handle owns the desktop session. Forwarded launches arrive
/// on a worker thread. The callback should enqueue UI work and return immediately.
/// </summary>
internal sealed class DesktopInstance : IDisposable, IAsyncDisposable
{
    private const PipeOptions LocalOptions = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
    private const int MaxArguments = 32;
    private const int MaxCharacters = 32_767;
    private const int MaxPayload = 1 + 2 * (MaxArguments + MaxCharacters);
    private static readonly UnicodeEncoding Text = new(false, false, true);
    private static readonly uint Session = CurrentSession();
    private readonly NamedPipeServerStream _pipe;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _listener;
    private int _closed;

    private DesktopInstance(NamedPipeServerStream pipe, Action<string[]> onLaunch)
    {
        _pipe = pipe;
        var token = _shutdown.Token;
        _listener = Task.Run(() => ListenAsync(pipe, onLaunch, token));
    }

    /// <summary>
    /// Returns the primary instance, or null after an existing instance accepts the arguments.
    /// The primary caller processes its own initial arguments. The optional ID isolates tests.
    /// </summary>
    internal static async Task<DesktopInstance?> OpenAsync(string[] args, Action<string[]> onLaunch,
        CancellationToken cancellationToken = default, string? instanceId = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(onLaunch);
        var packet = Encode(args);
        string name = PipeName(instanceId);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                // FirstPipeInstance makes election and opening the endpoint one atomic operation.
                NamedPipeServerStream? primary = null;
                try
                {
                    primary = new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                        LocalOptions | PipeOptions.FirstPipeInstance);
                }
                catch (UnauthorizedAccessException) { } // Windows reports ERROR_ACCESS_DENIED for a second owner.
                catch (IOException ex) when ((ex.HResult & 0xffff) is 183 or 231) { }
                if (primary != null) return new DesktopInstance(primary, onLaunch);

                using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, LocalOptions,
                    TokenImpersonationLevel.Anonymous);
                try
                {
                    await client.ConnectAsync(250, deadline.Token).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // The previous owner may be shutting down. Only retry before any bytes were sent.
                    continue;
                }

                if (!GetNamedPipeServerSessionId(client.SafePipeHandle, out uint session) || session != Session)
                    throw new IOException("无法验证播放器会话。");
                await client.WriteAsync(packet, deadline.Token).ConfigureAwait(false);
                var ack = new byte[1];
                await client.ReadExactlyAsync(ack, deadline.Token).ConfigureAwait(false);
                if (ack[0] != 1) throw new IOException("播放器未能接收打开请求。");
                return null;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("已运行的播放器没有及时响应。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException("无法将打开请求交给当前登录会话中的播放器。");
        }
    }

    private static async Task ListenAsync(NamedPipeServerStream pipe, Action<string[]> onLaunch, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
                try
                {
                    if (!IsLocalPeer(pipe.SafePipeHandle))
                        continue;
                    using var request = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    request.CancelAfter(TimeSpan.FromSeconds(1));
                    var header = new byte[4];
                    await pipe.ReadExactlyAsync(header, request.Token).ConfigureAwait(false);
                    int size = BinaryPrimitives.ReadInt32LittleEndian(header);
                    if (size is < 1 or > MaxPayload) continue;
                    var body = new byte[size];
                    await pipe.ReadExactlyAsync(body, request.Token).ConfigureAwait(false);
                    if (Decode(body) is not { } args || request.IsCancellationRequested) continue;
                    byte[] ack = [1];
                    try { onLaunch(args); }
                    catch (Exception) { ack[0] = 0; }
                    await pipe.WriteAsync(ack, request.Token).ConfigureAwait(false);
                    // DisconnectNamedPipe discards unread bytes. Let the client read the ACK
                    // and close, subject to the same deadline, without a blocking drain.
                    await pipe.ReadAsync(ack, request.Token).ConfigureAwait(false);
                }
                finally
                {
                    if (!stop.IsCancellationRequested) pipe.Disconnect();
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { } // A client can go away at any point, including before reading the ACK.
            catch (ObjectDisposedException) when (stop.IsCancellationRequested) { return; }
        }
    }

    // The protocol is just a bounded UTF-16 string array. Never parse a shell command or log paths.
    private static byte[] Encode(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length > MaxArguments) throw new ArgumentException("一次打开的文件过多。");
        int length = 0;
        foreach (var arg in args)
        {
            if (arg == null || arg.Length > MaxCharacters - length || arg.AsSpan().IndexOfAny('\0', '\r', '\n') >= 0)
                throw new ArgumentException("启动参数无效或过长。");
            length += arg.Length;
        }

        var packet = new byte[5 + 2 * (args.Length + length)];
        BinaryPrimitives.WriteInt32LittleEndian(packet, packet.Length - 4);
        packet[4] = (byte)args.Length;
        int offset = 5;
        foreach (var arg in args)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(offset), (ushort)arg.Length);
            offset += 2;
            try { offset += Text.GetBytes(arg, packet.AsSpan(offset)); }
            catch (EncoderFallbackException) { throw new ArgumentException("文件名包含无效字符。"); }
        }
        return packet;
    }

    private static string[]? Decode(ReadOnlySpan<byte> body)
    {
        int count = body[0];
        if (count > MaxArguments || body.Length > 1 + 2 * (count + MaxCharacters)) return null;
        body = body[1..];
        var args = new string[count];
        for (int i = 0; i < count; i++)
        {
            if (body.Length < 2) return null;
            int size = 2 * BinaryPrimitives.ReadUInt16LittleEndian(body);
            body = body[2..];
            if (body.Length < size) return null;
            try { args[i] = Text.GetString(body[..size]); }
            catch (DecoderFallbackException) { return null; }
            if (args[i].AsSpan().IndexOfAny('\0', '\r', '\n') >= 0) return null;
            body = body[size..];
        }
        return body.IsEmpty ? args : null;
    }

    internal static string PipeName(string? instanceId)
    {
        if (instanceId != null && (instanceId.Length is < 1 or > 64 ||
            instanceId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_')))
            throw new ArgumentException("实例标识无效。");
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        string user = identity.User?.Value ?? throw new IOException("无法识别当前用户。");
        return $"LovisPlayer.Desktop.v1.{Session}.{user}.{instanceId ?? "main"}";
    }

    private static uint CurrentSession()
    {
        using var process = Process.GetCurrentProcess();
        return (uint)process.SessionId;
    }

    private static bool IsLocalPeer(SafePipeHandle handle)
    {
        // A domain user can have the same SID on a remote machine. Windows reports
        // ERROR_PIPE_LOCAL instead of a computer name for a local pipe connection.
        const int ErrorPipeLocal = 229;
        return GetNamedPipeClientSessionId(handle, out uint session) && session == Session &&
               !GetNamedPipeClientComputerNameW(handle, new char[256], 256) &&
               Marshal.GetLastPInvokeError() == ErrorPipeLocal;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _shutdown.Cancel();
        _pipe.Dispose();
        _shutdown.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        try { await _listener.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
        catch (TimeoutException) { } // A blocked application callback cannot hold the pipe open.
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint session);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint session);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetNamedPipeClientComputerNameW(SafePipeHandle pipe, [Out] char[] name, uint length);
}
