using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;

namespace LovisPlayer.Core;

public enum DanmakuMode { Scroll, Top, Bottom, Reverse }

public readonly record struct DanmakuComment(
    double Seconds, string Text, uint Color = 0xFFFFFF, DanmakuMode Mode = DanmakuMode.Scroll);

/// <summary>Reads timed text only. Code, positioning scripts and HTML are never interpreted.</summary>
public static class DanmakuParser
{
    public const int MaxBytes = 16 * 1024 * 1024;
    public const int MaxComments = 150_000;
    public const int MaxTextLength = 256;

    public static IReadOnlyList<DanmakuComment> Parse(byte[] bytes, CancellationToken ct = default)
        => Parse(bytes, bytes.Length, ct);

    internal static IReadOnlyList<DanmakuComment> Parse(byte[] bytes, int length, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CheckLength(length);
        var content = bytes.AsSpan(0, length);
        if (content.StartsWith(Encoding.UTF8.Preamble)) content = content[Encoding.UTF8.Preamble.Length..];
        while (!content.IsEmpty && content[0] is 9 or 10 or 13 or 32) content = content[1..];
        if (content.IsEmpty) return [];

        var comments = new List<DanmakuComment>();
        if (content[0] is (byte)'<' or 0xFF or 0xFE)
        {
            ReadXml(bytes, length, comments, ct);
        }
        else if (content[0] is (byte)'[' or (byte)'{')
        {
            var reader = new Utf8JsonReader(content, new JsonReaderOptions { MaxDepth = 24, AllowTrailingCommas = true });
            while (reader.Read()) ReadJsonValue(ref reader, comments, ct);
        }
        else
        {
            throw new InvalidDataException("暂不支持这种弹幕格式，请使用 XML 或 UTF-8 JSON。");
        }

        ct.ThrowIfCancellationRequested();
        // Most exports arrive in time order. Only pay for a stable sort (and
        // its temporary buffers) if necessary. Ties always preserve source order.
        for (int i = 1; i < comments.Count; i++)
        {
            if (comments[i].Seconds < comments[i - 1].Seconds)
                return comments.OrderBy(c => c.Seconds).ToArray();
        }
        return comments.ToArray();
    }

    internal static void CheckLength(long length)
    {
        if (length > MaxBytes) throw new InvalidDataException("弹幕响应超过 16 MB。");
    }

    private static void ReadXml(byte[] bytes, int length, List<DanmakuComment> comments, CancellationToken ct)
    {
        using var input = new MemoryStream(bytes, 0, length, writable: false);
        using var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            XmlResolver = null,
            DtdProcessing = DtdProcessing.Prohibit,
            MaxCharactersInDocument = MaxBytes,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true
        });
        while (!reader.EOF)
        {
            ct.ThrowIfCancellationRequested();
            if (reader.Depth > 24) throw new InvalidDataException("弹幕 XML 嵌套层级过深。");
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "d" && reader.GetAttribute("p") is { } p)
            {
                // ReadElementContentAsString already advances over the closing tag.
                var text = reader.ReadElementContentAsString();
                ReadPacked(p, text, xml: true, comments);
            }
            else reader.Read();
        }
    }

    private static void ReadJsonValue(ref Utf8JsonReader reader, List<DanmakuComment> comments, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (reader.TokenType == JsonTokenType.StartArray)
        {
            ReadArray(ref reader, comments, ct);
            return;
        }
        if (reader.TokenType != JsonTokenType.StartObject) return;

        string? p = null, text = null;
        double seconds = double.NaN;
        int mode = 1;
        uint color = 0xFFFFFF;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            ct.ThrowIfCancellationRequested();
            // Avoid allocating the same three keys for every dandanplay entry.
            var key = reader.ValueTextEquals("p"u8) ? "p" :
                reader.ValueTextEquals("m"u8) ? "m" :
                reader.ValueTextEquals("cid"u8) || reader.ValueTextEquals("t"u8) || reader.ValueTextEquals("like"u8) ||
                reader.ValueSpan.Length > 64 ? null : Decode(ref reader);
            if (!reader.Read()) throw new JsonException();
            switch (key)
            {
                case "success" when reader.CurrentDepth == 1 && reader.TokenType == JsonTokenType.False:
                    throw new InvalidDataException("弹幕服务返回失败，请检查地址与令牌。");
                case "comments" or "Comments" or "data" or "list" or "danmaku" or "danmakus" or "elems":
                    ReadJsonValue(ref reader, comments, ct);
                    break;
                case "p" or "P":
                    p = ReadString(ref reader);
                    break;
                case "m" or "M" or "text" or "content":
                    text = ReadString(ref reader);
                    break;
                case "time" or "seconds":
                    seconds = Number(ref reader);
                    break;
                case "progress":
                    seconds = Number(ref reader) / 1000;
                    break;
                case "mode":
                    double value = Number(ref reader);
                    mode = value == Math.Truncate(value) ? (int)value : 0;
                    break;
                case "type":
                    mode = DPlayerMode(ref reader);
                    break;
                case "color":
                    color = ReadColor(ref reader);
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }
        if (text is null) return;
        if (p != null) ReadPacked(p, text, xml: false, comments);
        else Add(comments, seconds, mode, color, text);
    }

    private static void ReadArray(ref Utf8JsonReader reader, List<DanmakuComment> comments, CancellationToken ct)
    {
        // A container array can hold objects or DPlayer rows [time, type, color, author, text].
        bool row = true;
        int field = 0, mode = 0;
        double seconds = double.NaN;
        uint color = 0xFFFFFF;
        string? text = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            ct.ThrowIfCancellationRequested();
            if (reader.TokenType is JsonTokenType.StartArray or JsonTokenType.StartObject)
            {
                row = false;
                ReadJsonValue(ref reader, comments, ct);
            }
            else if (row)
            {
                switch (field++)
                {
                    case 0: seconds = Number(ref reader); break;
                    case 1: mode = DPlayerMode(ref reader); break;
                    case 2: color = ReadColor(ref reader); break;
                    case 4: text = ReadString(ref reader); break;
                }
            }
        }
        if (row && text != null) Add(comments, seconds, mode, color, text);
    }

    private static int DPlayerMode(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.String)
            return ReadString(ref reader) switch { "right" or "0" => 1, "top" or "1" => 5, "bottom" or "2" => 4, _ => 0 };
        return Number(ref reader) switch { 0 => 1, 1 => 5, 2 => 4, _ => 0 };
    }

    private static string? Decode(ref Utf8JsonReader reader)
    {
        try { return reader.GetString(); }
        catch (InvalidOperationException ex) { throw new JsonException("弹幕中包含无效的 Unicode 字符。", ex); }
    }

    private static string? ReadString(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.String && reader.ValueSpan.Length <= MaxTextLength * 6)
            return Decode(ref reader);
        reader.Skip();
        return null;
    }

    private static double Number(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetDouble(out var number)) return number;
        return double.TryParse(ReadString(ref reader), NumberStyles.Float, CultureInfo.InvariantCulture, out number)
            ? number : double.NaN;
    }

    private static void ReadPacked(ReadOnlySpan<char> p, string text, bool xml, List<DanmakuComment> comments)
    {
        if (p.Length > 1024) return;
        Span<Range> fields = stackalloc Range[5];
        int count = p.Split(fields, ',');
        // Bilibili XML includes font size before the color; dandanplay JSON omits it.
        int colorIndex = xml ? 3 : 2;
        if (count <= colorIndex ||
            !double.TryParse(p[fields[0]], NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) ||
            !int.TryParse(p[fields[1]], NumberStyles.Integer, CultureInfo.InvariantCulture, out int mode)) return;
        Add(comments, seconds, mode, ReadColor(p[fields[colorIndex]]), text);
    }

    private static uint ReadColor(ref Utf8JsonReader reader)
        => reader.TokenType == JsonTokenType.Number && reader.TryGetUInt32(out var rgb)
            ? rgb : ReadColor(ReadString(ref reader));

    private static uint ReadColor(ReadOnlySpan<char> value)
    {
        var style = NumberStyles.Integer;
        value = value.Trim();
        if (value.StartsWith('#'))
        {
            value = value[1..];
            style = NumberStyles.HexNumber;
            if (value.Length == 3 && uint.TryParse(value, style, CultureInfo.InvariantCulture, out uint shortRgb))
                return ((shortRgb >> 8) << 16 | (shortRgb & 0xF0) << 4 | (shortRgb & 0xF)) * 0x11;
        }
        return uint.TryParse(value, style, CultureInfo.InvariantCulture, out uint rgb) ? rgb : 0xFFFFFF;
    }

    private static void Add(List<DanmakuComment> comments, double seconds, int mode, uint color, string text)
    {
        if (!double.IsFinite(seconds) || seconds < 0 || mode is < 1 or > 6 || text.Length > MaxTextLength) return;
        text = text.Trim();
        if (text.Length == 0) return;
        // Keep one visible line per lane and remove control characters and bidi overrides.
        if (text.AsSpan().IndexOfAnyInRange('\0', '\u001f') >= 0 ||
            text.AsSpan().IndexOfAnyInRange('\u2028', '\u202e') >= 0 ||
            text.AsSpan().IndexOfAnyInRange('\u2066', '\u2069') >= 0 ||
            text.AsSpan().IndexOfAnyInRange('\u007f', '\u009f') >= 0)
        {
            Span<char> clean = stackalloc char[MaxTextLength];
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                clean[i] = char.IsControl(c) || c is >= '\u2028' and <= '\u202e' or >= '\u2066' and <= '\u2069' ? ' ' : c;
            }
            text = new string(clean[..text.Length].Trim());
            if (text.Length == 0) return;
        }
        if (comments.Count == MaxComments) throw new InvalidDataException("弹幕响应超过 15 万条。");
        comments.Add(new DanmakuComment(seconds, text, color & 0xFFFFFF, mode switch
        {
            4 => DanmakuMode.Bottom,
            5 => DanmakuMode.Top,
            6 => DanmakuMode.Reverse,
            _ => DanmakuMode.Scroll
        }));
    }
}
