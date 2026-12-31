# 播放器 · 在线流加速与浏览器接力

将 B 站 / YouTube 等在线视频页无缝解析为高码率直连媒体流，并通过本地并发预读 HTTP 代理喂给 D3D11VA 硬件解码器流畅播放。

## 子功能
- `online-stream-resolver`：解析在线视频网页链接，自动复用内置浏览器导出的登录态 Cookie 获取高分辨率/高帧率流。
- `local-prefetch-proxy`：`VrLocalStreamProxy` 在本地回环地址（`127.0.0.1`）启动 16×1MB 滑动窗口并发预读 HTTP 代理，把网络抖动隔离在解码器之外。
- `dash-nvenc-transcode-cache`：针对分离音视频流或不兼容编码的 DASH 分片，支持并发拉流封装与显卡纯显存硬编缓存路径。
- `clipboard-and-browser-handoff`：支持从内置浏览器「3D 影院」按钮、电脑屏 `F8`、或任意界面按 `V` 读取剪贴板 URL 一键开播。

## 用户怎么用
- **方式 1（推荐 · 内置浏览器直送）**：在 `vr-home` 内置影院浏览器点开 B 站或 YouTube 视频 → 点击顶栏右侧「3D 影院」（或语音说「用 3D 影院打开」）。
- **方式 2（剪贴板链接一键播）**：在 Windows 桌面复制任意视频链接 → 在 `vr-home` 或 `vr-player` 按 `V`（电脑曲面屏内也可按 `F8` 或点顶栏「剪贴板进 3D」，或语音说「播放剪贴板链接」）。

## 怎么验证
### AI 可验（不需要戴头显）
- 将有效测试视频 URL（或本地 HTTP 视频地址）写入系统剪贴板，在 `vr-player` 按 `V` → 日志可见在线流解析与 `VrLocalStreamProxy` 本地回环代理启动（`http://127.0.0.1:<port>/...`），随后解码后端进入 `IsPlaying: true`。
- 从 `vr-home` 浏览器打开视频页触发「3D 影院」→ 写出接力文件并拉起 `vr-player` 自动加载该在线地址。
### 需要戴头显验证
- 4K/8K 在线 VR180 或高码率弹幕站视频在拖动进度条与连续播放时是否顺滑不缓冲、音画严格同步。
### 前置条件
- 需要外网连接（YouTube 需本机网络环境可正常访问）；高码率会员画质需先在 `vr-home` 内置浏览器登录对应站点账号。

## 坑点
- 若剪贴板里不是合法 URL 或当前网页停留在首页列表而非具体视频页，系统会弹 Toast 提示先复制链接或先点开视频，不会强行拉起空播放器。

相关代码：`apps/vr-player/Assets/_App/Scripts/Media/VrOnlineStreamResolver.cs`、`VrLocalStreamProxy.cs`、`apps/vr-home/Assets/_App/Scripts/Browser/VrEmbeddedBrowserScreen.cs`
