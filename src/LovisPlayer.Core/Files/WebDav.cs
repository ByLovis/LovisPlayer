using System.Globalization;
using System.Net;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace LovisPlayer.Core;

internal static class WebDav
{
    private static readonly XNamespace Dav = "DAV:";
    private const string Properties = """
        <?xml version="1.0" encoding="utf-8"?>
        <d:propfind xmlns:d="DAV:">
          <d:prop>
            <d:resourcetype/><d:getcontentlength/><d:getlastmodified/><d:getcontenttype/>
          </d:prop>
        </d:propfind>
        """;

    public static FileResource Resolve(LibrarySource source, string path)
    {
        var root = LibraryPath.WebRoot(source);
        string relative = LibraryPath.Encode(LibraryPath.WithRoot(source, path));
        var address = Endpoints.Relative(root, relative);
        if (!root.IsBaseOf(address)) throw new InvalidDataException("WebDAV 目录路径无效。");
        if (source.UserName == "") return new FileResource(address.AbsoluteUri);
        if (source.UserName.Contains(':') || source.UserName.Any(char.IsControl))
            throw new ArgumentException("WebDAV 用户名不能含冒号或换行符。");
        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{source.UserName}:{source.Secret}"));
        return new FileResource(address.AbsoluteUri, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Authorization"] = "Basic " + token
        });
    }

    public static async Task<List<FileNode>> ListAsync(HttpClient http, LibrarySource source, string path, CancellationToken ct)
    {
        var resource = Resolve(source, path);
        var uri = new Uri(resource.Address.TrimEnd('/') + "/");
        using var request = new HttpRequestMessage(new HttpMethod("PROPFIND"), uri);
        request.Headers.Add("Depth", "1");
        foreach (var (key, value) in resource.Headers) request.Headers.Add(key, value);
        request.Content = new StringContent(Properties, Encoding.UTF8, "application/xml");
        byte[] data = await FileTransport.SendAsync(http, request, 32 * 1024 * 1024, ct).ConfigureAwait(false);
        return await Task.Run(() => Parse(uri, data, ct), ct).ConfigureAwait(false);
    }

    // DAV responses can contain the requested folder itself, failed properties and other resources.
    // Materialize one response at a time instead of holding a complete DOM for a large NAS directory.
    private static List<FileNode> Parse(Uri folder, byte[] data, CancellationToken ct)
    {
        var files = new List<FileNode>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        using var xml = FileTransport.Xml(data);
        if (xml.MoveToContent() != XmlNodeType.Element || xml.LocalName != "multistatus" || xml.NamespaceURI != Dav.NamespaceName)
            throw new InvalidDataException("未收到 WebDAV 目录，请检查完整的 WebDAV 地址。");
        string prefix = Uri.UnescapeDataString(folder.AbsolutePath);
        string collection = prefix.TrimEnd('/');
        while (xml.Read())
        {
            if (xml.Depth != 1 || xml.NodeType != XmlNodeType.Element || xml.LocalName != "response" ||
                xml.NamespaceURI != Dav.NamespaceName) continue;
            ct.ThrowIfCancellationRequested();
            using var subtree = xml.ReadSubtree();
            var row = XElement.Load(subtree);
            string? href = row.Element(Dav + "href")?.Value.Trim();
            if (!ValidHref(href) || !LibraryPath.TryWeb(folder, href, out var link) || !Endpoints.SameOrigin(folder, link)
                || link.Query != "" || link.Fragment != "") continue;
            string child = Uri.UnescapeDataString(link.AbsolutePath).TrimEnd('/');
            int statusCode = Status(row.Element(Dav + "status"));
            if (child == collection)
            {
                // Some WebDAV servers wrap errors in an HTTP 207 multistatus, even for the requested folder.
                var codes = row.Elements(Dav + "propstat").Select(p => Status(p.Element(Dav + "status"))).ToArray();
                if (statusCode is 401 or 403 || (!codes.Any(Success) && codes.Any(code => code is 401 or 403)))
                    throw new ServiceException("无权读取 WebDAV 目录，请检查账号及访问权限。", HttpStatusCode.Forbidden);
                if (statusCode == 404) throw new ServiceException("WebDAV 目录不存在。", HttpStatusCode.NotFound);
                continue;
            }
            if (!Success(statusCode) || !child.StartsWith(prefix, StringComparison.Ordinal)) continue;
            string name = child[prefix.Length..];
            if (!LibraryPath.ValidName(name)) continue;

            bool found = false, isDir = link.AbsolutePath.EndsWith('/');
            long? size = null;
            DateTimeOffset? modified = null;
            foreach (var status in row.Elements(Dav + "propstat"))
            {
                if (!Success(Status(status.Element(Dav + "status"))) || status.Element(Dav + "prop") is not { } prop) continue;
                found = true;
                isDir |= prop.Element(Dav + "resourcetype")?.Element(Dav + "collection") != null
                    || prop.Element(Dav + "getcontenttype")?.Value == "httpd/unix-directory";
                if (long.TryParse(prop.Element(Dav + "getcontentlength")?.Value,
                    NumberStyles.None, CultureInfo.InvariantCulture, out long length)) size = length;
                if (DateTimeOffset.TryParse(prop.Element(Dav + "getlastmodified")?.Value,
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)) modified = date;
            }
            if (found && names.Add(name))
                files.Add(new FileNode(name, isDir, isDir ? null : size, modified));
        }
        return files;
    }

    private static bool ValidHref(string? href)
    {
        if (string.IsNullOrWhiteSpace(href) || href.Contains("%2f", StringComparison.OrdinalIgnoreCase) ||
            href.Contains("%5c", StringComparison.OrdinalIgnoreCase)) return false;
        // Uri normalizes dot segments, so check them before constructing the URL.
        var span = href.AsSpan();
        foreach (var range in span.Split('/'))
        {
            var part = span[range];
            if (part is "." or ".." || (part.Length <= 6 && part.Contains('%') &&
                Uri.UnescapeDataString(part.ToString()) is "." or "..")) return false;
        }
        return true;
    }

    private static bool Success(int code) => code is >= 200 and < 300;

    private static int Status(XElement? status)
    {
        if (status == null) return 200;
        var words = status.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length > 1 && int.TryParse(words[1], NumberStyles.None, CultureInfo.InvariantCulture, out var code) ? code : 0;
    }
}
