using System.Runtime.InteropServices;
using LovisPlayer.Core;

namespace LovisPlayer.Playback;

internal static partial class MpvNative
{
    // libmpv stream_cb.h. Each auxiliary core has exactly one read-only source. The decoder
    // never receives a URL that lets it bypass the caller's budget or open local sidecars.
    internal sealed class ReadOnlyStream
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Info
        {
            public nint Cookie, Read, Seek, Size, Close, Cancel;
        }

        [UnmanagedFunctionPointer(Abi)] private delegate int OpenFn(nint user, nint name, out Info info);
        [UnmanagedFunctionPointer(Abi)] private delegate long ReadFn(nint cookie, nint buffer, ulong size);
        [UnmanagedFunctionPointer(Abi)] private delegate long SeekFn(nint cookie, long offset);
        [UnmanagedFunctionPointer(Abi)] private delegate long SizeFn(nint cookie);
        [UnmanagedFunctionPointer(Abi)] private delegate void CloseFn(nint cookie);

        [DefaultDllImportSearchPaths(Search), DllImport(Library, EntryPoint = "mpv_stream_cb_add_ro", CallingConvention = Abi)]
        private static extern int Register(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string protocol, nint user, OpenFn open);

        private readonly OpenFn _open;
        private readonly ReadFn _read;
        private readonly SeekFn _seek;
        private readonly SizeFn _size;
        private readonly CloseFn _close;
        private long _position;
        private int _opened;

        private long _missingOffset = -1;
        public long MissingOffset => Interlocked.Read(ref _missingOffset);

        public ReadOnlyStream(PreviewInput input, CancellationToken ct)
            : this(input.Length, (offset, _) => input.ReadAsync(offset, ct).AsTask().GetAwaiter().GetResult(), ct) { }

        public ReadOnlyStream(PlaybackBytes bytes, CancellationToken ct, Func<long, bool>? waitForPage = null)
            : this(bytes.Length, FromPlayback(bytes, waitForPage), ct) { }

        private static Func<long, int, ArraySegment<byte>> FromPlayback(PlaybackBytes bytes, Func<long, bool>? waitForPage)
        {
            var scratch = new byte[64 * 1024];
            return (offset, size) =>
            {
                var target = scratch.AsSpan(0, Math.Min(size, scratch.Length));
                int count = bytes.Copy(offset, target);
                // Only the disk frontier probe can wait for a growing page.
                // Speech and subtitle extraction still fail fast at a hole.
                if (count == 0 && waitForPage?.Invoke(offset) == true) count = bytes.Copy(offset, target);
                return new ArraySegment<byte>(scratch, 0, count);
            };
        }

        private ReadOnlyStream(long length, Func<long, int, ArraySegment<byte>> read, CancellationToken ct)
        {
            _read = (_, buffer, size) =>
            {
                try
                {
                    if (ct.IsCancellationRequested) return -1;
                    if (_position >= length || size == 0) return 0;
                    var data = read(_position, (int)Math.Min(size, int.MaxValue));
                    int count = (int)Math.Min(size, (ulong)data.Count);
                    if (count == 0)
                    {
                        // A hole in a sparse window isn't EOF. Never ask the upstream server to fill it.
                        Interlocked.Exchange(ref _missingOffset, _position);
                        return -1;
                    }
                    Marshal.Copy(data.Array!, data.Offset, buffer, count);
                    _position += count;
                    return count;
                }
                catch (Exception) { return -1; } // Exceptions must never escape a native callback.
            };
            _seek = (_, offset) => offset < 0 || offset > length ? -1 : _position = offset;
            _size = _ => length;
            _close = _ => { };
            var callbacks = new Info
            {
                Read = Marshal.GetFunctionPointerForDelegate(_read),
                Seek = Marshal.GetFunctionPointerForDelegate(_seek),
                Size = Marshal.GetFunctionPointerForDelegate(_size),
                Close = Marshal.GetFunctionPointerForDelegate(_close)
            };
            _open = (nint _, nint _, out Info info) =>
            {
                info = callbacks;
                return Interlocked.Exchange(ref _opened, 1) == 0 ? 0 : -13;
            };
        }

        public void Open(nint handle)
        {
            Check(Register(handle, "lovispreview", 0, _open));
            Load(handle, "lovispreview://frame", "");
        }
    }
}
