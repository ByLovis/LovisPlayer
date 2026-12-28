using System.Runtime.InteropServices;

namespace LovisPlayer.Playback;

// Mirrored from libmpv client.h (client API 2.x). All calls except Wakeup occur on the event thread.
internal static partial class MpvNative
{
    private const string Library = "libmpv-2.dll";
    // libmpv imports the Vulkan loader even on the D3D11 playback path.
    private const DllImportSearchPath Search = DllImportSearchPath.AssemblyDirectory |
        DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32;
    private const CallingConvention Abi = CallingConvention.Cdecl;

    internal enum Format { None = 0, Text = 1, Flag = 3, Int64 = 4, Double = 5, Node = 6, Array = 7, Map = 8, Bytes = 9 }
    internal enum EventId
    {
        None = 0, Shutdown = 1, CommandReply = 5, StartFile = 6, EndFile = 7, FileLoaded = 8,
        VideoReconfig = 17, AudioReconfig = 18, PlaybackRestart = 21, PropertyChange = 22, Overflow = 24
    }
    internal enum EndReason { Eof = 0, Stop = 2, Quit = 3, Error = 4, Redirect = 5 }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct Event
    {
        internal readonly EventId Id;
        internal readonly int Error;
        internal readonly ulong Tag;
        internal readonly nint Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct EndFile
    {
        internal readonly EndReason Reason;
        internal readonly int Error;
        internal readonly long EntryId;
        internal readonly long InsertId;
        internal readonly int InsertCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct Property
    {
        internal readonly nint Name;
        internal readonly Format Kind;
        internal readonly nint Data;
        public long Integer => Kind == Format.Int64 ? Marshal.ReadInt64(Data) : 0;
        public bool Flag => Kind == Format.Flag && Marshal.ReadInt32(Data) != 0;
        public double Number => Kind == Format.Double ? Finite(BitConverter.Int64BitsToDouble(Marshal.ReadInt64(Data))) : 0;
        // mpv owns property-change data until the next mpv_wait_event call.
        public Node NodeValue => Kind == Format.Node && Data != 0 ? Marshal.PtrToStructure<Node>(Data) : default;
    }

    // mpv_node's value union is 8 bytes and the format is padded to the next x64 boundary.
    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct Node
    {
        private readonly long _value;
        internal readonly Format Kind;
        public string Text => Kind == Format.Text ? Marshal.PtrToStringUTF8((nint)_value) ?? "" : "";
        public long Int64 => Kind == Format.Int64 ? _value : 0;
        public double Number => Kind == Format.Double ? Finite(BitConverter.Int64BitsToDouble(_value)) : Int64;
        public bool Flag => Kind == Format.Flag && (int)_value != 0;

        // mpv_byte_array holds a pointer and a size_t. Both are borrowed until FreeNode.
        public byte[] CopyPixels(int width, int height, int stride)
        {
            if (Kind != Format.Bytes || _value == 0 || width is <= 0 or > 4096 || height is <= 0 or > 4096 ||
                stride < width * 4 || stride > 65536) throw new MpvException(-17);
            var address = Marshal.ReadIntPtr((nint)_value);
            var size = Marshal.ReadIntPtr((nint)_value, nint.Size);
            int row = width * 4;
            if (address == 0 || size < (height - 1) * stride + row) throw new MpvException(-17);
            var pixels = new byte[row * height];
            for (int y = 0; y < height; y++) Marshal.Copy(address + y * stride, pixels, y * row, row);
            return pixels;
        }

        public Node this[string key]
        {
            get
            {
                if (Kind != Format.Map || _value == 0) return default;
                var list = Marshal.PtrToStructure<NodeList>((nint)_value);
                for (int i = 0; i < list.Count; i++)
                {
                    if (key == Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(list.Keys, i * nint.Size)))
                        return list[i];
                }
                return default;
            }
        }

        public Dictionary<string, Node> Fields()
        {
            if (Kind != Format.Map || _value == 0) return [];
            var list = Marshal.PtrToStructure<NodeList>((nint)_value);
            var fields = new Dictionary<string, Node>(Math.Clamp(list.Count, 0, 128), StringComparer.Ordinal);
            for (int i = 0; i < list.Count; i++)
            {
                string? key = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(list.Keys, i * nint.Size));
                if (key != null) fields[key] = list[i];
            }
            return fields;
        }

        public T[] ConvertArray<T>(Func<Node, int, T> convert)
        {
            if (Kind != Format.Array || _value == 0) return [];
            var list = Marshal.PtrToStructure<NodeList>((nint)_value);
            var array = new T[Math.Clamp(list.Count, 0, 65536)];
            for (int i = 0; i < array.Length; i++) array[i] = convert(list[i], i);
            return array;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NodeList
    {
        public readonly int Count;
        public readonly nint Values;
        public readonly nint Keys;
        public Node this[int index] => Marshal.PtrToStructure<Node>(Values + index * Marshal.SizeOf<Node>());
    }

    private static double Finite(double value) => double.IsFinite(value) ? value : 0;

    public static void Check(int status)
    {
        if (status < 0) throw new MpvException(status);
    }

    public static Event Wait(nint handle, double timeout) => Marshal.PtrToStructure<Event>(WaitEvent(handle, timeout));

    public static string? Get(nint handle, string property)
    {
        var pointer = GetPropertyString(handle, property);
        if (pointer == 0) return null;
        try { return Marshal.PtrToStringUTF8(pointer); }
        finally { Free(pointer); }
    }

    public static double Number(nint handle, string property) =>
        GetNumber(handle, property, Format.Double, out double value) >= 0 ? Finite(value) : 0;

    internal static int? CurrentEdition(nint handle) => Read<int?>(handle, "current-edition", n =>
        n.Kind == Format.Int64 && n.Int64 is >= 0 and <= int.MaxValue ? (int)n.Int64 : null);

    internal static bool LinearMatroska(nint handle) =>
        Get(handle, "file-format") == "mkv" && Get(handle, "current-demuxer") == "mkv";

    // Every auxiliary reader opens the same selected chapter edition. Fail
    // closed if a demuxer ignored it or constructed a different timeline.
    internal static bool MatchesTimeline(nint handle, int? edition, double duration) =>
        edition == null || duration > 0 && CurrentEdition(handle) == edition && LinearMatroska(handle) &&
        Math.Abs(Number(handle, "duration") - duration) <= .1;

    public static bool Flag(nint handle, string property) =>
        GetFlag(handle, property, Format.Flag, out int value) >= 0 && value != 0;

    /// <summary>All node pointers are borrowed and valid only during the supplied conversion.</summary>
    public static T Read<T>(nint handle, string property, Func<Node, T> convert)
    {
        if (GetNode(handle, property, Format.Node, out var node) < 0) return convert(default);
        try { return convert(node); }
        finally { FreeNode(ref node); }
    }

    public static long Load(nint handle, string path, string options)
    {
        // loadfile returns immediately. Its ID distinguishes late END_FILE events when the user switches titles.
        using var args = new Arguments(["loadfile", path, "replace", "-1", options]);
        Check(CommandResult(handle, args.Values, out var result));
        try
        {
            long id = result["playlist_entry_id"].Int64;
            if (id <= 0) throw new MpvException(-18, "播放内核版本过低，请使用随程序提供的 libmpv。");
            return id;
        }
        finally { FreeNode(ref result); }
    }

    public static void Send(nint handle, ulong tag, params string[] commands)
    {
        using var args = new Arguments(commands);
        Check(CommandAsync(handle, tag, args.Values));
    }

    public static void Execute(nint handle, params string[] commands)
    {
        using var args = new Arguments(commands);
        Check(Command(handle, args.Values));
    }

    public static PreviewFrame Capture(nint handle, bool window = false)
    {
        using var args = new Arguments(["screenshot-raw", window ? "window" : "video", "bgr0"]);
        Check(CommandResult(handle, args.Values, out var node));
        try
        {
            int width = checked((int)node["w"].Int64);
            int height = checked((int)node["h"].Int64);
            int stride = checked((int)node["stride"].Int64);
            if (node["format"].Text != "bgr0") throw new MpvException(-17);
            return new(width, height, node["data"].CopyPixels(width, height, stride));
        }
        finally { FreeNode(ref node); }
    }

    public static void SetShaderEnabled(nint handle, string file, bool enabled)
    {
        using var args = new Arguments(["change-list", "glsl-shaders", enabled ? "append" : "remove", file]);
        Check(Command(handle, args.Values));
    }

    public static void Stop(nint handle)
    {
        using var args = new Arguments(["stop"]);
        Check(Command(handle, args.Values));
    }

    // Pass split UTF-8 argv, never input.conf command strings. Paths may contain commas, quotes, $ or spaces.
    private sealed class Arguments : IDisposable
    {
        public nint[] Values { get; }
        public Arguments(string[] args)
        {
            Values = new nint[args.Length + 1];
            try
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (args[i] == null || args[i].Contains('\0')) throw new MpvException(-4);
                    Values[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            foreach (var value in Values)
                if (value != 0) Marshal.FreeCoTaskMem(value);
        }
    }

    [DefaultDllImportSearchPaths(Search), DllImport(Library, EntryPoint = "mpv_client_api_version", CallingConvention = Abi)]
    internal static extern uint ApiVersion();

    [DefaultDllImportSearchPaths(Search), DllImport(Library, EntryPoint = "mpv_create", CallingConvention = Abi)]
    internal static extern nint Create();

    [DefaultDllImportSearchPaths(Search), DllImport(Library, EntryPoint = "mpv_initialize", CallingConvention = Abi)]
    internal static extern int Initialize(nint handle);

    [DefaultDllImportSearchPaths(Search), DllImport(Library, EntryPoint = "mpv_terminate_destroy", CallingConvention = Abi)]
    internal static extern void Destroy(nint handle);

    [DefaultDllImportSearchPaths(Search), DllImport(Library, EntryPoint = "mpv_set_option_string", CallingConvention = Abi)]
    internal static extern int Option(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    [DefaultDllImportSearchPaths(Search), DllImport(Library, EntryPoint = "mpv_set_property_string", CallingConvention = Abi)]
    internal static extern int Set(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    [DefaultDllImportSearchPaths(Search), DllImport(Library, EntryPoint = "mpv_get_property_string", CallingConvention = Abi)]
    private static extern nint GetPropertyString(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DefaultDllImportSearchPaths(Search), DllImport(Library, EntryPoint = "mpv_get_property", CallingConvention = Abi)]
    private static extern int GetNode(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, Format format, out Node node);

    [DefaultDllImportSearchPaths(Search), DllImport(Library, EntryPoint = "mpv_get_property", CallingConvention = Abi)]
    private static extern int GetNumber(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, Format format, out double value);

    [DefaultDllImportSearchPaths(Search), DllImport(Library, EntryPoint = "mpv_get_property", CallingConvention = Abi)]
    private static extern int GetFlag(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, Format format, out int value);

    [DefaultDllImportSearchPaths(Search), DllImport(Library, EntryPoint = "mpv_observe_property", CallingConvention = Abi)]
    internal static extern int Observe(nint handle, ulong tag, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, Format format);

    [DefaultDllImportSearchPaths(Search), DllImport(Library, EntryPoint = "mpv_free", CallingConvention = Abi)]
    private static extern void Free(nint pointer);

    [DefaultDllImportSearchPaths(Search), DllImport(Library, EntryPoint = "mpv_free_node_contents", CallingConvention = Abi)]
    private static extern void FreeNode(ref Node node);

    [DefaultDllImportSearchPaths(Search), DllImport(Library, EntryPoint = "mpv_command_ret", CallingConvention = Abi)]
    private static extern int CommandResult(nint handle, [In] nint[] args, out Node result);

    [DefaultDllImportSearchPaths(Search), DllImport(Library, EntryPoint = "mpv_command", CallingConvention = Abi)]
    private static extern int Command(nint handle, [In] nint[] args);

    [DefaultDllImportSearchPaths(Search), DllImport(Library, EntryPoint = "mpv_command_async", CallingConvention = Abi)]
    private static extern int CommandAsync(nint handle, ulong tag, [In] nint[] args);

    [DefaultDllImportSearchPaths(Search), DllImport(Library, EntryPoint = "mpv_abort_async_command", CallingConvention = Abi)]
    internal static extern void Abort(nint handle, ulong tag);

    [DefaultDllImportSearchPaths(Search), DllImport(Library, EntryPoint = "mpv_wait_event", CallingConvention = Abi)]
    private static extern nint WaitEvent(nint handle, double timeout);

    [DefaultDllImportSearchPaths(Search), DllImport(Library, EntryPoint = "mpv_wakeup", CallingConvention = Abi)]
    internal static extern void Wakeup(nint handle);
}
