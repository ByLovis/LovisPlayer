using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace LovisPlayer.Desktop.Services;

/// <summary>Optional, local-only Windows shell thumbnails. Neither Shell nor WPF objects leave the worker STA.</summary>
internal static class LocalThumbnails
{
    private sealed record Job(string Path, int Size, TaskCompletionSource<byte[]> Result);
    private static readonly Lazy<BlockingCollection<Job>> Pending = new(StartWorkers);
    private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars();
    // Explicitly omit scripts, playlists, audio, disc images and shortcuts.
    private static readonly FrozenSet<string> Videos =
        (".3g2 .3gp .3gpp .3dv .amv .asf .avi .av1 .bdav .divx .dv .f4v .flv .h264 .h265 .hevc .ivf .m1v " +
         ".m2p .m2t .m2ts .m2v .m4v .mk3d .mkv .mov .mp4 .mpe .mpeg .mpg .mpv .mts .mxf .ogm .ogv .qt " +
         ".rm .rmvb .ts .vob .webm .wmv .wtv").Split(' ').ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);

    internal static async Task<byte[]> TryLoadAsync(string absolutePath, int width, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (width <= 0 || !IsVideoPath(absolutePath)) return [];

        var result = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var job = new Job(absolutePath.Replace('/', '\\'), Math.Clamp(width, 64, 640), result);
        if (!Pending.Value.TryAdd(job)) return [];
        try { return await result.Task.WaitAsync(Timeout, ct).ConfigureAwait(false); }
        catch (TimeoutException) { return []; }
        finally { result.TrySetCanceled(); } // Workers skip jobs abandoned before extraction.
    }

    private static BlockingCollection<Job> StartWorkers()
    {
        // Thumbnail providers expose synchronous COM calls that cannot safely be aborted. A stuck
        // provider must never generate a new thread per poster or starve the .NET thread pool.
        var pending = new BlockingCollection<Job>(16);
        for (int i = 0; i < 2; i++)
        {
            var worker = new Thread(() => Process(pending))
            {
                IsBackground = true,
                Name = $"LovisPlayer thumbnail {i + 1}",
                Priority = ThreadPriority.BelowNormal
            };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
        }
        return pending;
    }

    private static void Process(BlockingCollection<Job> pending)
    {
        foreach (var job in pending.GetConsumingEnumerable())
        {
            if (job.Result.Task.IsCompleted) continue;
            byte[] data = [];
            try
            {
                if (!IsLocalFile(job.Path) || job.Result.Task.IsCompleted) continue;
                const uint apartmentThreaded = 0x2, disableDde = 0x4;
                if (CoInitializeEx(0, apartmentThreaded | disableDde) < 0) continue;
                try { data = Extract(job); }
                finally { CoUninitialize(); }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Missing codecs, unavailable shell extensions and files removed during a scan are normal.
            }
            finally { job.Result.TrySetResult(data); }
        }
    }

    // Reject non-files before invoking any path API that might access a network share.
    private static bool IsVideoPath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length is < 5 or > 32767 || !char.IsAsciiLetter(path[0]) ||
            path[1] != ':' || path[2] is not ('\\' or '/') || path.AsSpan(2).Contains(':') || path.Any(char.IsControl))
            return false;
        return Videos.Contains(Path.GetExtension(path));
    }

    internal static bool IsFixedVolume(string path)
    {
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] is not ('\\' or '/')) return false;
        // A mapped drive or SUBST may look like an ordinary drive-letter path. Inspect its DOS
        // mapping first, before walking path components or asking the shell to resolve anything.
        var target = new StringBuilder(512);
        if (QueryDosDeviceW(path[..2], target, target.Capacity) == 0) return false;
        const string prefix = @"\Device\HarddiskVolume";
        string device = target.ToString();
        if (device.Length <= prefix.Length || !device.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            device.AsSpan(prefix.Length).ContainsAnyExceptInRange('0', '9') ||
            new DriveInfo(path[..3]).DriveType != DriveType.Fixed) return false;
        return true;
    }

    private static bool IsLocalFile(string path)
    {
        if (!IsFixedVolume(path)) return false;
        // FILE_ATTRIBUTE_RECALL_ON_OPEN, UNPINNED and RECALL_ON_DATA_ACCESS.
        const FileAttributes cloudRecall = (FileAttributes)(0x00040000 | 0x00100000 | 0x00400000);
        const FileAttributes exclude = FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device | cloudRecall;
        string parent = path[..3];
        foreach (string name in path[3..].Split('\\'))
        {
            if (name.Length == 0 || name.EndsWith('.') || name.EndsWith(' ') ||
                name.IndexOfAny(InvalidNameChars) >= 0) return false;
            int dot = name.IndexOf('.');
            string stem = (dot < 0 ? name : name[..dot]).TrimEnd().ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                (stem.Length == 4 && stem[..3] is "COM" or "LPT" && "123456789¹²³".Contains(stem[3]))) return false;

            parent = Path.Combine(parent, name);
            var attrs = File.GetAttributes(parent);
            if ((attrs & exclude) != 0) return false;
            if (parent.Length == path.Length) return (attrs & (FileAttributes.Directory | FileAttributes.System)) == 0;
            if ((attrs & FileAttributes.Directory) == 0) return false;
        }
        return false;
    }

    private static byte[] Extract(Job job)
    {
        const uint thumbnailOnly = 0x08;
        var iid = typeof(IShellItemImageFactory).GUID;
        IShellItemImageFactory? factory = null;
        nint bitmap = 0;
        try
        {
            if (SHCreateItemFromParsingName(job.Path, 0, in iid, out factory) < 0 || factory == null) return [];
            if (job.Result.Task.IsCompleted || factory.GetImage(new ShellSize(job.Size), thumbnailOnly, out bitmap) < 0 ||
                bitmap == 0 || job.Result.Task.IsCompleted) return [];

            var image = Imaging.CreateBitmapSourceFromHBitmap(bitmap, 0, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            if (image.PixelWidth is <= 0 or > 1024 || image.PixelHeight is <= 0 or > 1024) return [];
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using var output = new MemoryStream();
            png.Save(output);
            return output.ToArray();
        }
        finally
        {
            if (bitmap != 0) DeleteObject(bitmap);
            if (factory != null) Marshal.ReleaseComObject(factory);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct ShellSize(int size)
    {
        public readonly int Width = size;
        public readonly int Height = size;
    }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(ShellSize size, uint flags, out nint bitmap);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(string path, nint context, in Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? factory);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int QueryDosDeviceW(string device, [Out] StringBuilder target, int capacity);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(nint reserved, uint options);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint handle);
}
