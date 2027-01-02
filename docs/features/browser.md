# 90Hz 零拷贝内置影院浏览器

`vr-home` 内置的 WebView2 + D3D11 共享纹理零拷贝曲面巨幕浏览器，支持持久化登录 B 站 / YouTube、一键送入 3D 影院与网页深度语音操控。

## 子功能
- `zero-copy-webview2`：`hvr_vr_browser.dll` 通过 3 帧共享纹理池直传 Unity D3D11 渲染线程（异构多显卡环境自动无感回退 CPU 上传路径）。
- `minimal-top-capsule`：极简顶部胶囊栏（后退 / 前进 / 刷新 | B站 / YT / VR180 快捷入口 | 网页标题 | 「3D 影院」按钮）+ 底部 visionOS 拖移/缩放窗口抓手 + 采色影院环境光。
- `persistent-login-cookies`：账号登录态持久化保存在 `%LOCALAPPDATA%\HvrGlass\WebView2Profile`，并自动导出媒体站点 Cookie 供 3D 影院在线流高码率播放复用。
- `send-to-3d-cinema`：在视频详情/播放页点击顶部「3D 影院」或语音指令，同进程原地热切入内置 3D 影院流播；切入期间 WebView2 后台静音并暂停网页视频、保持页面与滚动位置存活，退出 3D 影院后秒回原网页并恢复静音前状态。
- `deep-voice-browser-control`：免打字语音搜片（B站/YouTube/当前页）及页面深度 JS 控制（点开第 N 个视频、开关弹幕/字幕、切最高画质、跳过片头、滚动与回到顶部），网页标题实时推送给 ASR 提升片名识别率。

## 用户怎么用
- **打开浏览器**：在 `vr-home` 点击主界面「在线影院」大卡、底部 Dock「影院」图标、按键盘 `2`，或语音说「打开浏览器 / 打开 B 站 / 在 B 站搜流浪地球」。
- **网页交互**：鼠标左键点击、6DoF/3DoF 手柄扳机点击（内置 VR 点击防抖锁点，吸收扣扳机手抖避免误拖拽 B 站视频封面，超过 52px 或长按 0.36s 后平滑切入拖拽）、滚轮/摇杆滚动、原生右键菜单正常可用；点击网页输入框可弹出 VR 磨砂软键盘（或语音直接输入）；拖动窗口底部抓手调节巨幕位置。
- **送入 3D 影院**：点开具体视频后，点击顶部右侧强调胶囊「3D 影院」，或语音说「用 3D 影院打开 / 进 3D 影院」。
- **网页深度语音指令**：在列表或播放页说「点开第 3 个视频」「关掉弹幕 / 开启弹幕」「切最高画质」「跳过片头」「往下翻 / 回到顶部」。
- **退出回主页**：按 `Home`、`Esc` 或点击底部 Dock「主页」。

## 怎么验证
### AI 可验（不需要戴头显）
- 编译验证：恢复 WebView2 SDK 后运行 `.\tools\build-hvr-vr-browser.ps1 -RunTests` 通过；`vr-home` 冒烟测试校验 `hvr_vr_browser.dll` 导出零拷贝回调。
- 启动 `vr-home` 按 `2` → 应用状态切至浏览器（`IsBrowserContext: true`），桌面镜像窗口截图可见顶部浏览胶囊与网页画面，且日志无 `[VrEmbeddedBrowser] D3D11 共享纹理零拷贝降级` 警告。
- 在非具体视频列表页触发「3D 影院」→ 弹出提示「请先点开一部具体视频，再点 3D影院」。
### 需要戴头显验证
- 网页滚动与弹幕/60fps 视频播放是否达到真 90Hz 顺滑度、文字在默认网页缩放比例（85%–220%）下是否清晰易读。
- 采色影院环境光随网页画面主色调变化是否柔和不刺眼。
### 前置条件
- 系统需装有 Microsoft Edge WebView2 Runtime（Windows 11 默认自带）及网络连接；重新编译 `hvr_vr_browser.dll` 需先用 NuGet 恢复 WebView2 SDK 至 `native/hvr-vr-browser/third_party/webview2/`。

## 坑点
- `%LOCALAPPDATA%\HvrGlass\vr_browser_cookies.txt` 含个人登录态，严禁复制进仓库（`.gitignore` 已屏蔽 `*cookies*.txt`）。
- 网页文本框聚焦时会启用 `SuppressKeyboardSelect`，屏蔽单字母快捷键以免打字误触发系统动作；按 `Esc` 或点击网页空白处可失焦恢复。

相关代码：`native/hvr-vr-browser/src/hvr_vr_browser.cpp`、`apps/vr-home/Assets/_App/Scripts/Browser/VrEmbeddedBrowserScreen.cs`、`packages/com.hvrglass.input/Runtime/Interaction/HvrSurfaceClickStabilizer.cs`
