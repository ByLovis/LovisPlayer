using System.IO.Compression;
using System.Net;
using System.Text.Json;
using LovisPlayer.Core;

namespace LovisPlayer.UiTests;

internal static partial class Program
{
    internal static class DiagnosticLogChecks
    {
        private const int MaxBytes = 1024 * 1024;

        internal static async Task<List<JsonElement>> ReadLiveAsync(DiagnosticLog log)
        {
            await log.FlushAsync();
            var rows = new List<JsonElement>();
            // Omit a trailing partial record. Rotation can change file order.
            foreach (string path in Directory.EnumerateFiles(log.DirectoryPath, "events-*.jsonl"))
            {
                using var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(input);
                string text = await reader.ReadToEndAsync();
                foreach (var line in text[..(text.LastIndexOf('\n') + 1)].Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    rows.Add(Validate(line));
            }
            rows.Sort((a, b) => a.GetProperty("sequence").GetInt64().CompareTo(b.GetProperty("sequence").GetInt64()));
            return rows;
        }

        internal static async Task PrintStagesAsync(DiagnosticLog log)
        {
            try { await PrintValidatedAsync(log); }
            catch (Exception) { Console.WriteLine("Diagnostic stages unavailable."); }
        }

        private static async Task PrintValidatedAsync(DiagnosticLog log)
        {
            await log.FlushAsync();
            if (!Directory.Exists(log.DirectoryPath)) return;
            foreach (string path in Directory.EnumerateFiles(log.DirectoryPath, "events-*.jsonl"))
            {
                foreach (string line in File.ReadLines(path))
                {
                    var entry = Validate(line);
                    if (!Enum.TryParse<DiagnosticEvent>(entry.GetProperty("event").GetString(), out var kind)) continue;
                    string Number(string key) => entry.TryGetProperty(key, out var n) ? n.GetInt64().ToString() : "-";
                    string error = entry.TryGetProperty("error", out var err) ? err.GetString() ?? "-" : "-";
                    Console.WriteLine($"  {kind}, {error}, HTTP {Number("status")}, native {Number("code")}, elapsed {Number("elapsedMs")}ms.");
                }
            }
        }

        // Check the live run before introducing any test events. Never clear or
        // change the state of the player's log, even if an assertion fails.
        internal static async Task RunAsync(DiagnosticLog log, string root,
            (int Start, double End, int Sid)? firstRange = null, bool requireAudioSeek = false)
        {
            var scratch = Directory.CreateDirectory(Path.Combine(root, "log-check-" + Guid.NewGuid().ToString("N")));
            string archive = Path.Combine(scratch.FullName, "stream.zip");
            await log.FlushAsync();
            await log.ExportAsync(archive);
            var records = ReadArchive(archive);
            var events = records.Select(row => row.GetProperty("event").GetString()).ToHashSet();
            bool translated = events.Contains(nameof(DiagnosticEvent.TranslationStarted)) &&
                events.Contains(nameof(DiagnosticEvent.TranslationApplied));
            if (!events.Contains(nameof(DiagnosticEvent.PlaybackStarted)) ||
                (!translated && !events.Contains(nameof(DiagnosticEvent.SpeechStarted))))
                throw new TestFailure("Missing live playback or translation events in the diagnostic log.");

            if (firstRange.HasValue && (!events.Contains(nameof(DiagnosticEvent.SubtitleExtractDecoded)) ||
                events.Overlaps([nameof(DiagnosticEvent.SubtitleExtractEmby), nameof(DiagnosticEvent.SubtitleExtractWindow),
                    nameof(DiagnosticEvent.SubtitleExtractFile), nameof(DiagnosticEvent.SubtitleFallback)])))
                throw new TestFailure("Expected only the playing subtitle decoder to supply network dialogue.");
            if (firstRange is { } range)
            {
                // Separation can start before the first seek, then scan overlapping
                // windows as the network queue grows. Require continuous coverage
                // on the selected track, including the last short tail window.
                var scans = records.Where(row => row.GetProperty("event").GetString() == nameof(DiagnosticEvent.SubtitleBufferRead) &&
                    row.GetProperty("trackId").GetInt32() == range.Sid)
                    .Select(row => (Start: row.GetProperty("position").GetDouble(), Length: row.GetProperty("duration").GetDouble(),
                        Count: row.GetProperty("count").GetInt32()))
                    .Where(r => r.Start < range.End && r.Start + r.Length > range.Start && r.Start + r.Length <= range.End + .2)
                    .OrderBy(r => r.Start).ToArray();
                if (!scans.Any(s => s.Count >= 2))
                    throw new TestFailure("Could not extract future subtitle lines from the playback buffer.");
                double end = range.Start;
                foreach (var scan in scans)
                {
                    if (scan.Start > end + .2) throw new TestFailure("Gap in subtitle prefetch coverage.");
                    end = Math.Max(end, scan.Start + scan.Length);
                }
                if (Math.Abs(end - range.End) > .2) throw new TestFailure("Incorrect subtitle prefetch horizon.");
                Console.WriteLine($"PASS  {scans.Length} buffered subtitle reads through {end:F2}s, video buffered to {range.End:F2}s.");
            }
            if (events.Contains(nameof(DiagnosticEvent.SpeechStarted)))
            {
                int reads = records.Count(row => row.GetProperty("event").GetString() == nameof(DiagnosticEvent.SpeechBufferRead));
                if (reads < (requireAudioSeek ? 2 : 1) || !events.Contains(nameof(DiagnosticEvent.SpeechRecognized)) ||
                    events.Overlaps([nameof(DiagnosticEvent.SpeechReadFailed), nameof(DiagnosticEvent.SpeechError)]))
                    throw new TestFailure("Did not recognize speech from playback bytes.");
            }

            if ((await ReadLiveAsync(log)).Count < records.Length) throw new TestFailure("Live diagnostic records missing from disk.");
            await CheckStorageAsync(scratch.FullName);
            Console.WriteLine($"PASS  {records.Length} live diagnostic records, privacy, export, disable, clear, concurrency and rotation.");
        }

        private static async Task CheckStorageAsync(string root)
        {
            using var log = new DiagnosticLog(root, enabled: false);
            string slot = Path.Combine(log.DirectoryPath, "events-0.jsonl");
            string archive = Path.Combine(root, "checks.zip");
            log.Write(DiagnosticEvent.AppStarted);
            await log.FlushAsync();
            if (File.Exists(slot)) throw new TestFailure("Disabled logging wrote a record.");

            const string marker = "private-caption-and-credential";
            log.Enabled = true;
            log.Write(DiagnosticEvent.SubtitleExtractError, trackId: 4, streamIndex: 9, position: double.NaN,
                error: new HttpRequestException(marker, new IOException(marker), HttpStatusCode.Forbidden));
            log.Enabled = false;
            log.Write(DiagnosticEvent.AppExit);
            await log.FlushAsync();
            string line = File.ReadLines(slot).Single();
            var row = Validate(line);
            if (line.Contains(marker) || row.GetProperty("status").GetInt32() != 403 ||
                row.GetProperty("error").GetString() != "Network" || row.TryGetProperty("position", out _) ||
                row.GetProperty("trackId").GetInt32() != 4 || row.GetProperty("streamIndex").GetInt32() != 9)
                throw new TestFailure("Diagnostic redaction or subtitle failure context.");

            // A sibling file, a modified record and a torn write must never be
            // copied into an export, even if the rest of the file is valid.
            string other = Path.Combine(log.DirectoryPath, "events-9.jsonl");
            File.WriteAllText(other, line);
            File.AppendAllText(slot, line[..^1] + ",\"caption\":\"" + marker + "\"}\n" +
                line[..^1] + ",\"duration\":1e999}\n" + marker);
            await log.ExportAsync(archive);
            if (ReadArchive(archive).Single().GetRawText() != line) throw new TestFailure("Unsafe diagnostic export.");
            try { await log.ExportAsync(archive); throw new TestFailure("An existing archive was overwritten."); }
            catch (IOException) { }
            await log.ClearAsync();
            if (File.Exists(slot) || !File.Exists(other) || !File.Exists(archive))
                throw new TestFailure("Log cleanup touched files outside the managed slots.");
            string empty = Path.Combine(root, "empty.zip");
            try { await log.ExportAsync(empty); throw new TestFailure("Empty diagnostic export succeeded."); }
            catch (InvalidOperationException) { }
            if (File.Exists(empty)) throw new TestFailure("Empty archive left on disk.");

            log.Enabled = true;
            await Task.Run(() => Parallel.For(0, 32, i => log.Write(DiagnosticEvent.PlaybackSeek, loadId: i)));
            await log.FlushAsync();
            var concurrent = File.ReadLines(slot).Select(Validate).ToArray();
            if (!concurrent.Select(r => r.GetProperty("loadId").GetInt32()).Order().SequenceEqual(Enumerable.Range(0, 32)) ||
                !concurrent.Select(r => r.GetProperty("sequence").GetInt32()).SequenceEqual(Enumerable.Range(2, 32)))
                throw new TestFailure("Concurrent writes were lost or reordered.");
            await log.ClearAsync();

            for (int i = 0; i < 256; i++) log.Write(DiagnosticEvent.TranslationProgress);
            log.Write(DiagnosticEvent.TranslationError);
            await log.FlushAsync();
            var burst = File.ReadLines(slot).Select(Validate).ToArray();
            long dropped = burst.Sum(r => r.TryGetProperty("dropped", out var n) ? n.GetInt64() : 0);
            if (dropped < 1 || dropped + burst.Length != 257 ||
                burst[^1].GetProperty("event").GetString() != nameof(DiagnosticEvent.TranslationError))
                throw new TestFailure("Log rate limiting dropped errors or miscounted suppressed events.");
            await log.ClearAsync();

            // Pad a real record to the file limit instead of waiting for the
            // rate limiter to admit thousands of writes.
            for (int i = 0; i < 6; i++)
            {
                if (i > 0)
                {
                    using var file = File.OpenWrite(slot);
                    file.SetLength(MaxBytes);
                }
                log.Write(DiagnosticEvent.PlaybackOpening, loadId: i);
                await log.FlushAsync();
            }
            string rotated = Path.Combine(root, "rotated.zip");
            await log.ExportAsync(rotated);
            if (!ReadArchive(rotated).Select(r => r.GetProperty("loadId").GetInt32()).SequenceEqual([2, 3, 4, 5]) ||
                Directory.EnumerateFiles(log.DirectoryPath).Any(path => path != other && new FileInfo(path).Length > MaxBytes))
                throw new TestFailure("Rotation retained the wrong records or exceeded the file size limit.");
            await log.ClearAsync();
            if (!Directory.EnumerateFiles(log.DirectoryPath).SequenceEqual([other]))
                throw new TestFailure("Rotated logs survived cleanup.");
        }

        private static JsonElement[] ReadArchive(string path)
        {
            using var zip = ZipFile.OpenRead(path);
            if (zip.Entries.Count is < 1 or > 4) throw new TestFailure("Unexpected diagnostic archive size.");
            var rows = new List<JsonElement>();
            foreach (var file in zip.Entries)
            {
                if (file.FullName is not ("events-0.jsonl" or "events-1.jsonl" or "events-2.jsonl" or "events-3.jsonl") ||
                    file.Length is <= 0 or > MaxBytes)
                    throw new TestFailure("Unexpected diagnostic archive member.");
                using var reader = new StreamReader(file.Open());
                while (reader.ReadLine() is { } line) rows.Add(Validate(line));
            }
            return rows.ToArray();
        }

        private static JsonElement Validate(string line)
        {
            var row = JsonSerializer.Deserialize<JsonElement>(line);
            foreach (var field in row.EnumerateObject())
            {
                bool safe = field.Name switch
                {
                    "utc" => field.Value.TryGetDateTimeOffset(out var time) && time.Offset == TimeSpan.Zero,
                    "version" => field.Value.GetString() == Endpoints.ClientVersion,
                    "event" => Enum.GetNames<DiagnosticEvent>().Contains(field.Value.GetString()),
                    "error" => field.Value.GetString() is "Service" or "Network" or "Dns" or "Connection" or "Tls" or
                        "Timeout" or "Canceled" or "InvalidData" or "InvalidArgument" or "Unsupported" or "AccessDenied" or
                        "MissingFile" or "Storage" or "Json" or "Native" or "Unexpected",
                    "position" or "duration" => double.IsFinite(field.Value.GetDouble()),
                    "run" or "sequence" or "loadId" or "trackId" or "streamIndex" or "count" or "status" or
                        "elapsedMs" or "code" or "sessionId" or "dropped" => field.Value.TryGetInt64(out _),
                    _ => false
                };
                if (!safe) throw new TestFailure("Unexpected data in a diagnostic record.");
            }
            return row;
        }
    }
}
