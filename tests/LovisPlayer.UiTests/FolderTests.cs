using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

/// <summary>Exercises the real folder UI and WebDAV parser without making any network connections.</summary>
internal static class FolderTests
{
    private const string Source = "测试网盘";
    private const string Child = "冬季 & #1";
    private const string Empty = "空目录";
    private const string Root = "/dav/";
    private const string ChildPath = Root + Child + "/";
    private const string EmptyPath = ChildPath + Empty + "/";

    internal static async Task RunAsync()
    {
        var profile = Directory.CreateTempSubdirectory("LovisPlayer-folder-");
        try
        {
            var server = new DavHandler();
            using var services = new PlayerServices(profile.FullName, new HttpClient(server));
            services.Settings.Sources.Add(new LibrarySource
            {
                Name = Source,
                Kind = SourceKind.WebDav,
                Address = "https://files.invalid" + Root
            });
            var window = new MainWindow(services)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -24000,
                Top = -24000,
                ShowInTaskbar = false,
                ShowActivated = false,
                Width = 1290,
                Height = 838
            };
            try
            {
                window.Show();
                await ReadyAsync(window);
                server.Expect();
                await ClickAsync(window, Find(window.Libraries, Source));
                await BrowseAsync(window, server);
            }
            finally { window.Close(); }
        }
        finally { profile.Delete(recursive: true); }
        Console.WriteLine("PASS  WebDAV folder paging, layouts, filtering, refresh and nested navigation.");
    }

    private static async Task BrowseAsync(MainWindow window, DavHandler server)
    {
        Button Item(string name) => Find(window.Page, name);
        bool Missing(string name) => !Descendants<Button>(window.Page).Any(b => AutomationProperties.GetName(b) == name);
        bool Shows(string text) => Descendants<TextBlock>(window.Page).Any(t => t.Text == text);
        Task Click(string name) => ClickAsync(window, Item(name));

        server.Expect(Root);
        Check(window.SearchHint.Text == "在当前目录搜索" && Item("Episode 001").IsEnabled &&
            Missing("Episode 094") && !Item("上一页").IsEnabled, "First folder page or local search hint missing.");
        await Click("下一页");
        Check(Missing("Episode 001") && Item("Episode 094").IsEnabled && !Item("下一页").IsEnabled,
            "Next page did not show the final video.");
        await Click("切换列表");
        Check(Item("Episode 094.mkv").IsEnabled && Missing("Episode 001.mkv"), "Layout switch lost the current page.");
        server.Expect(Root);

        // Submit from page two. The only match lives on page one, outside the current page slice.
        await SearchAsync(window, "episode 001");
        Check(Item("Episode 001.mkv").IsEnabled && Missing("Episode 002.mkv") && Missing("下一页"),
            "Search did not filter the entire folder or reset the page.");
        await SearchAsync(window, "no-such-title");
        Check(Shows("试试其他搜索词。") && Missing("播放全部") && window.ClearSearch.IsVisible,
            "Empty search results did not show the search-specific hint.");
        await ClearAsync(window);
        Check(Item("Episode 001.mkv").IsEnabled && Item("Episode 002.mkv").IsEnabled && Item("下一页").IsEnabled,
            "Clear did not restore the first page.");
        await Click("切换海报墙");
        await Click("2");
        Check(Item("Episode 094").IsEnabled, "Page number did not open the selected page.");
        await Click("上一页");
        Check(Item("Episode 001").IsEnabled, "Previous page did not restore the first page.");
        server.Expect(Root);

        await ClickAsync(window, window.RefreshButton);
        server.Expect(Root, Root);
        Check(Item("Episode 001 更新").IsEnabled && Missing("Episode 001"), "Refresh displayed stale results.");
        await Click(Child);
        server.Expect(Root, Root, ChildPath);
        Check(window.Breadcrumb.Text == Child && Item("Winter").IsEnabled && Missing("Episode 001 更新"),
            "The child folder retained the parent listing.");
        await Click(Empty);
        await Click("切换列表");
        server.Expect(Root, Root, ChildPath, EmptyPath);
        const string emptyHint = "此目录中未找到媒体文件或子目录。";
        Check(Shows(emptyHint) && Missing("播放全部"), "Empty folder state missing.");
        await SearchAsync(window, "no-such-title");
        Check(Shows("试试其他搜索词。"), "Searching an empty folder did not show the search hint.");
        await ClearAsync(window);
        Check(Shows(emptyHint) && !Shows("试试其他搜索词。"), "Clearing search left a stale hint in an empty folder.");
        server.Expect(Root, Root, ChildPath, EmptyPath);
        await Click("上一级");
        Check(Item("Winter").IsEnabled && Item(Empty).IsEnabled, "Parent navigation did not restore the child listing.");
    }

    private static async Task ClearAsync(MainWindow window)
    {
        var previousHeading = window.Page.Children[0];
        await ClickAsync(window, window.ClearSearch);
        Check(window.SearchField.Text.Length == 0, "Clear did not reset the search field.");
        await ReadyAsync(window, () => !window.Page.Children.Contains(previousHeading));
    }

    private static async Task SearchAsync(MainWindow window, string text)
    {
        var field = window.SearchField;
        field.Text = text;
        field.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(field),
            Environment.TickCount, Key.Enter)
        { RoutedEvent = Keyboard.KeyDownEvent });
        await ReadyAsync(window);
    }

    private static async Task ClickAsync(MainWindow window, Button button)
    {
        Check(button.IsEnabled && button.IsVisible, $"Unavailable control {AutomationProperties.GetName(button)}.");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await ReadyAsync(window);
    }

    private static async Task ReadyAsync(MainWindow window, Func<bool>? condition = null)
    {
        var timer = Stopwatch.StartNew();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        while (window.Busy.Visibility != Visibility.Collapsed || condition?.Invoke() == false)
        {
            Check(timer.Elapsed < TimeSpan.FromSeconds(10), $"Timed out waiting for folder {window.Breadcrumb.Text}.");
            await Task.Delay(20);
        }
        window.UpdateLayout();
    }

    private static Button Find(DependencyObject root, string name) =>
        Descendants<Button>(root).FirstOrDefault(b => AutomationProperties.GetName(b) == name)
        ?? throw new InvalidOperationException($"Missing folder control {name}.");

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T item) yield return item;
            foreach (var value in Descendants<T>(child)) yield return value;
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class DavHandler : HttpMessageHandler
    {
        private readonly ConcurrentQueue<string> _requests = new();

        internal void Expect(params string[] paths) => Check(_requests.SequenceEqual(paths),
            $"Expected WebDAV paths [{string.Join(", ", paths)}], got [{string.Join(", ", _requests)}].");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var uri = request.RequestUri!;
            string path = Uri.UnescapeDataString(uri.AbsolutePath);
            _requests.Enqueue(path);
            Check(request.Method.Method == "PROPFIND" && uri.Host == "files.invalid" &&
                request.Headers.GetValues("Depth").Single() == "1", "Unexpected WebDAV request.");
            var xml = new StringBuilder("""<d:multistatus xmlns:d="DAV:">""");
            void Add(string name, bool folder = false)
            {
                string href = uri.AbsolutePath + Uri.EscapeDataString(name) + (folder && name.Length > 0 ? "/" : "");
                xml.Append($"""
                    <d:response><d:href>{href}</d:href><d:propstat><d:prop>
                    <d:resourcetype>{(folder ? "<d:collection/>" : "")}</d:resourcetype>
                    </d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
                    """);
            }

            Add("", true);
            switch (path)
            {
                case Root:
                    Add(Child, true);
                    for (int i = 94; i > 1; i--) Add($"Episode {i:D3}.mkv");
                    Add(_requests.Count == 1 ? "Episode 001.mkv" : "Episode 001 更新.mkv");
                    break;
                case ChildPath:
                    Add(Empty, true);
                    Add("Winter.mp4");
                    break;
                case EmptyPath:
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected WebDAV path {path}.");
            }
            xml.Append("</d:multistatus>");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.MultiStatus)
            {
                Content = new StringContent(xml.ToString(), Encoding.UTF8, "application/xml")
            });
        }
    }
}
