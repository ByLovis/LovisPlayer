using System.Runtime.InteropServices;
using LovisPlayer.Core;

namespace LovisPlayer.Playback;

internal static partial class MpvNative
{
    // libmpv stream_cb.h. A preview core has exactly one read-only source. The decoder never
    // receives a URL that lets it bypass the caller's byte budget or open local sidecars.
    internal sealed class PreviewStream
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

        public PreviewStream(PreviewInput input, CancellationToken ct)
        {
            _read = (_, buffer, size) =>
            {
                try
                {
                    var data = input.ReadAsync(_position, ct).AsTask().GetAwaiter().GetResult();
                    int count = (int)Math.Min(size, (ulong)data.Count);
                    if (count > 0) Marshal.Copy(data.Array!, data.Offset, buffer, count);
                    _position += count;
                    return count;
                }
                catch (Exception) { return -1; } // Exceptions must never escape a native callback.
            };
            _seek = (_, offset) => offset < 0 || offset > input.Length ? -1 : _position = offset;
            _size = _ => input.Length;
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
