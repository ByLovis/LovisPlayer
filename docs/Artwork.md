# 首页插图与离线界面素材

`src/LovisPlayer.Desktop/Assets/Horizon.png` 由内置 imagegen 工具生成，用于未连接媒体库的首页。模拟媒体库的首部影片沿用这张横幅。离线测试不使用真实账号、用户海报或播放截图。生成提示词如下。

> Use case: stylized-concept. One cinematic ultrawide landscape artwork as the background of a refined Windows cinema player. Wide 2.9:1 panorama, edge to edge, no typography, no interface, no bars. An original moody science-fiction film still: a single tiny backlit traveler in a vivid burnt orange expedition coat stands on a jagged obsidian headland at the 72 percent horizontal position, looking away across a cold nearly black blue sea towards a vast softly glowing pale apricot planet rising behind layered teal mountains and low sea mist. Its curved edge disappears through the cloud bank. A thin amber path of light shimmers on the sea. The scale is immense. Inky deep slate navy blacks, vivid petrol turquoise and sea green haze, soft tangerine golden hour rim light. Rich photoreal atmospheric perspective, textures and quiet poetry, subtle 35mm grain. The traveler, light, and planetary silhouette are in the right half within the central 55 percent of the image height for safe panoramic cropping. Left 40 percent is naturally very dark open negative space of a silhouetted cliff and sky for future controls. No words, no marks, no logos, no UI.

## 模拟剧照

`tests/LovisPlayer.UiTests/Fixtures/Observatory.png` 是内置 imagegen 工具生成的原创九格概念剧照，仅用在测试工程。离线服务在内存中按剧集和电影编号返回不同的缩略图。测试检查每集的实际图片、窄窗切换、透明片名图继承和文字对比。测试片名、剧照和登录信息均为虚构。播放窗口的控件预览只渲染独立的界面层。

《星环观测站》和《潮汐以外》的字样由 `FixtureLogos.cs` 在本机使用字体、矢量路径及透明背景渲染。正式程序使用当前 Emby 库的片名图。测试项目的剧照和模拟片名图不会进入 Windows 便携包。

剧照生成提示词如下。

> Use case: stylized-concept. Create ONE professional cinematic contact sheet for a fictional episodic science fiction series, as a single 16:9 landscape sprite atlas. Perfect exact 3 by 3 matrix, nine equal full 16:9 landscape frames, all touching edge to edge. The sheet is fully packed. There must be no gutters, gridlines, margins, lettering, brands, labels, or black bars. Each frame an evocative photoreal narrative film still, crafted and different in scale, camera angle and color. Gorgeous restrained large-format cinematography, fine analog grain, warm highlights and deep velvety shadows. All characters are original fully clothed adult research crew. Place focus near horizontal center of each panel for portrait crops. The story is a remote observatory on a coastal exoplanet. Read in order.
> Top left: distant 50-meter radio dish rising over rocks in dramatic cobalt blue twilight, peach horizon and ribbons of stars.
> Top middle: close three-quarter profile of a pensive adult Chinese woman radiophysicist with a short black bob and burgundy work jacket looking out at a golden storm from a glass control room.
> Top right: cold, wide shot of a compact white tracked expedition vehicle traveling over a snowy mountain pass in dense white fog, almost monochrome.
> Middle left: man in an orange explorer's coat backlit against a rushing white surf spray on a jagged black coast. 
> Middle middle: from behind, a lone small figure in a huge circular dark corridor with glowing red-orange rings, like a radio telescope maintenance tunnel.
> Middle right: emotive close-up of a middle aged male technician with dark beard in copper and midnight blue sidelighting, wearing chunky headphones, shallow focus.
> Bottom left: view through a massive ship porthole onto a sunlit lavender crescent gas giant above a stark violet alien landscape.
> Bottom middle: adult woman standing alone waist-up in a salt wind under roiling sepia clouds, dramatic side light, fluttering jacket.
> Bottom right: lone lighthouse on a promontory beneath an unnaturally bright ring in a dark blue sky. Rich narrative detail. Make all nine panels independent, impeccably sharp. Do not blend or interconnect panels. No numbers or words anywhere.
