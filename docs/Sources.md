# 文件来源与网盘

## 连接方式

| 来源 | 地址示例 | 认证和播放方式 |
| --- | --- | --- |
| 本地目录 | `D:\Movies` | 选择媒体目录。以当前 Windows 用户身份读取文件。 |
| SMB / NAS | `\\nas\video` 或 `Z:\剧集` | 先在 Windows 文件资源管理器确认能打开共享。可以使用 Windows 凭据管理器或已映射的盘符。 |
| WebDAV | `https://nas.example/dav/Movies/` | 填完整 WebDAV 目录地址，可使用匿名或 Basic 认证。账号和密码分开填写。 |
| OpenList / AList | `https://cloud.example/openlist/` | 填网关站点根地址，保留部署子路径。使用匿名访问或原样填入访问令牌。 |
| 网络直链 | `https://media.example/movie.mkv` | 接受 HTTP(S)、RTSP(S)、RTMP(S) 和 FTP(S) 流地址。具体协议和编解码能力取决于播放内核。 |
| M3U / M3U8 | `https://tv.example/channels.m3u` | 支持本机列表和 HTTP(S) 订阅。按原顺序读取条目，保留频道名、分组及 HTTP(S) 台标。 |

对于百度网盘、阿里云盘、115、123 云盘、夸克、OneDrive 等，可添加已同步或挂载到 Windows 的媒体目录，也可通过已有的 WebDAV 或 OpenList / AList 网关访问。各网盘的原生 OAuth 登录和厂商开发者接口未接入，实际能用哪些网盘由挂载工具或网关决定。

OpenList / AList 目录使用网关的常规缓存。需要查看刚添加的文件时，点工具栏「刷新」或按 F5。客户端会在目录第一页请求网关刷新。若网关拒绝刷新但允许浏览，会再尝试一次普通读取，列表可能仍显示网关缓存。

优先使用 HTTPS 和只读、最小权限的账号。HTTP 上的 Basic 凭据与网关令牌会以可读取的形式传输。不要把凭据嵌入 URL。只打开可信的媒体目录和播放列表。

## 目录与配套文件

程序按层浏览，将文件夹排在前面，对文件名进行自然排序，例如第 2 集排在第 10 集之前。未加密的蓝光或 DVD 目录应保留 `BDMV/index.bdmv` 或 `VIDEO_TS/VIDEO_TS.IFO`。大目录和网络共享不会逐一检查每个子目录，在进入影片目录后即可识别光盘结构。直接浏览有完整标记的 `VIDEO_TS` 或 `BDMV` 时，光盘标题和标准分段不会重复连播。仍可通过「打开文件」单独播放某段 VOB 或 M2TS。ISO 文件也会列在文件区。光盘目录播放需要本地或 Windows 共享路径。

以 `远航.S01E02.mkv` 为例，以下文件与视频放在同一目录即可被文件库识别。

| 文件 | 用途 |
| --- | --- |
| `远航.S01E02-poster.jpg`、`远航.S01E02.jpg`、`远航.S01E02-thumb.png` | 优先使用专用海报，其次是同名图片和缩略图。只有一个媒体文件的目录也支持 `poster.jpg`、`cover.jpg` 和 `folder.jpg` 等公共封面。 |
| `远航.S01E02.zh-Hans.ass`、`远航.S01E02.en.srt` | 本地或远程的外挂字幕。识别语言后缀，VobSub 的 IDX 与 SUB 配对时只把索引列为一条字幕。 |
| `远航.S01E02.nfo` | 文件库可按需读取 Kodi XML 中的标题、简介、年份、评分、演职员、类型和季集号。忽略外部链接，不会自动访问外部刮削站点。 |

`.strm` 文件可作为单个网络视频。保存为 UTF-8 文本，首条非空且不以 `#` 开头的行应为可播放直链。不会运行插件、脚本或来自文件的自定义请求头。

弹幕由独立的 [danmu_api 服务](Timeline.md)提供。文件库不再读取同名 XML / JSON 弹幕。外挂字幕和 NFO 仍然可用。

## 播放列表

普通 `.m3u` 和 `.m3u8` 都可以把多条视频组成播放队列。推荐 UTF-8，兼容常用 GBK 编码。示意如下。

```text
#EXTM3U
#EXTINF:-1 group-title="旅行",第 1 集
https://media.example/travel/episode01.mkv
#EXTINF:-1 group-title="旅行",第 2 集
https://media.example/travel/episode02.mkv
```

- 本机列表支持相对文件名。目录内的列表限制在媒体根目录内，不能自动跨到其他 Windows 共享。
- 网络订阅的相对地址基于最终 HTTP URL 解析。网关目录中的列表按媒体库相对路径解析同目录文件，播放时重新获取链接。
- 浏览目录时，客户端根据文件名标出 `.m3u` 和 `.m3u8`，打开某份清单时才读取其内容。含 `#EXT-X-STREAM-INF`、`#EXT-X-TARGETDURATION` 等 HLS 标记的清单只列出一个可播放项，播放时由内核选择码率和加载分片。普通清单按原顺序列出频道。
- 在「播放链接」中输入网络 `.m3u8` 地址会直接播放，适合直播和点播。多频道网址请从「添加媒体源」选择「播放列表」导入。
- 网络列表不会直接加载本机路径、UNC、`file:`、`data:` 或播放器内部协议。订阅中的自定义请求头等播放器扩展指令会被忽略。

## 故障排查

| 现象 | 检查项 |
| --- | --- |
| DAV 返回 401、403 或网页 | 核对账号权限、应用专用密码和完整 DAV 地址。服务需要接受 `PROPFIND` 和深度 1 查询。 |
| 网关能列目录，播放时无地址 | 确认账号具有读取权限，网关的 `/api/fs/get` 能返回可访问的直链或代理链接。对有来源限制的驱动，请在网关中配置受支持的代理方式。 |
| 链接过期、不能跳转进度 | 从文件列表重新打开以获取新签名。检查远程服务是否支持 HTTP Range 及可用的分段读取。 |
| 文件名中有空格、井号或问号 | 服务器地址中的特殊字符要按 URL 编码，目录浏览时由应用逐段编码。网关的起始目录字段直接填写原文件名。 |
| 无法打开跳转地址 | 目录接口使用最终地址。附属资源最多跟随 5 次 HTTP 重定向，跨站后移除原站授权，拒绝由 HTTPS 降级到 HTTP。 |

## 开发与验证

`FileLibrary.BrowseAsync` 返回目录条目。只有用户主动刷新目录时才传 `refresh: true`，例如 `BrowseAsync(source, path, ct, refresh: true)`。建议用 `LibrarySource.Key` 和 `LibraryEntry.Path` 记录播放位置，播放前调用 `ResolveAsync`。网关返回的临时签名和请求头仅用于当前读取，勿将其写入日志。注入的 `HttpClient` 应与 `Endpoints.Client()` 一样禁用自动重定向和全局凭据。

`ReadFileAsync` 读取带大小上限的附属文件。播放列表限制为 8 MiB、50,000 个条目，STRM 为 64 KiB，NFO 为 2 MiB，WebDAV 目录响应为 32 MiB，OpenList 每页响应为 8 MiB。XML 禁用 DTD 和外部实体。离线回归测试见 [LibraryTests.cs](../tests/LovisPlayer.Tests/LibraryTests.cs)。

协议与字段可查阅 [WebDAV RFC 4918](https://www.rfc-editor.org/rfc/rfc4918.html#section-9.1)、[AList 文件 API](https://alistgo.com/guide/api/fs.html)、[OpenList 文件接口实现](https://github.com/OpenListTeam/OpenList/blob/main/server/handles/fsread.go)、[HLS RFC 8216](https://www.rfc-editor.org/rfc/rfc8216.html#section-4)、[Kodi STRM](https://kodi.wiki/view/Strm) 和 [Kodi NFO](https://kodi.wiki/view/NFO_files/Movies)。
