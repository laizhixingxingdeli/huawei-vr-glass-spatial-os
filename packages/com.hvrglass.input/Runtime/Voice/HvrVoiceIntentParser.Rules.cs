using System;
using System.Text.RegularExpressions;


namespace HvrGlass.Input
{
    public static partial class HvrVoiceIntentParser
    {
        public static HvrVoiceIntent Parse(string rawTranscript, bool defaultToSearchWhenUnmatched = false)
        {
            var res = new HvrVoiceIntent
            {
                Kind = HvrVoiceIntentKind.None,
                RawText = rawTranscript ?? string.Empty,
                CleanText = string.Empty,
                QueryArgument = string.Empty,
                FloatArgument = 0f,
                SecondaryFloatArgument = 0f
            };

            if (string.IsNullOrWhiteSpace(rawTranscript))
            {
                return res;
            }

            string clean = NormalizeAsrHomophones(TrailingPunctRegex.Replace(rawTranscript.Trim(), string.Empty));
            if (string.IsNullOrWhiteSpace(clean))
            {
                return res;
            }

            res.CleanText = clean;
            string lower = clean.ToLowerInvariant();

            // 0. 语音撤销安全网（最高优先级，绝不进入搜索或云端大模型）
            if (EqualsAny(lower, "撤销", "撤回", "还原", "恢复刚才", "还原刚才", "撤销操作", "撤销刚才", "取消刚才", "undo") ||
                ContainsAny(lower, "撤销刚才", "还原刚才", "撤回刚才", "恢复刚才的", "撤销一下", "撤回一下", "还原一下", "回退一下"))
            {
                res.Kind = HvrVoiceIntentKind.UndoLastAction;
                return res;
            }

            // 0b. 交互情商：本地毫秒级退下/静默休眠（立刻闭嘴 + 收起 HUD + 清空追问窗，绝不发云端浪费延迟）
            if (EqualsAny(lower, "不用了", "下去吧", "退下", "退下吧", "没事了", "闭嘴", "结束对话", "算了", "算了没事", "没事", "没啥事", "休息吧", "不需要了", "先不用了", "好了没事了", "没别的事了") ||
                ContainsAny(lower, "不用了下去", "下去吧", "退下吧", "先退下", "结束对话", "关闭对话", "你下去吧", "没事了你下去", "闭嘴吧", "别说了", "停下别说了"))
            {
                res.Kind = HvrVoiceIntentKind.DismissAssistant;
                return res;
            }

            // 0c. 实时 AI 双语同声翻译字幕开关与常驻模式（优先于普通本地外挂字幕开关与云端“翻译”关键词）
            if (ContainsAny(lower, "取消字幕常驻", "取消常驻", "关闭字幕常驻", "自动隐藏字幕"))
            {
                res.Kind = HvrVoiceIntentKind.LiveSubtitlesPinOff;
                return res;
            }
            if (ContainsAny(lower, "双语字幕常驻", "字幕常驻", "常驻显示", "一直显示字幕", "字幕一直显示"))
            {
                res.Kind = HvrVoiceIntentKind.LiveSubtitlesPinOn;
                return res;
            }
            if (ContainsAny(lower, "关闭实时翻译", "关掉实时翻译", "关闭实时字幕", "关掉实时字幕", "关闭同声字幕", "关掉同声字幕", "关闭同声翻译", "关掉同声翻译", "关闭ai字幕", "关掉ai字幕", "停止实时翻译", "停止同声翻译", "关闭双语字幕", "关掉双语字幕", "取消双语字幕", "关闭双语"))
            {
                res.Kind = HvrVoiceIntentKind.LiveSubtitlesOff;
                return res;
            }
            if (ContainsAny(lower, "开启实时翻译", "打开实时翻译", "开启实时字幕", "打开实时字幕", "开启同声字幕", "打开同声字幕", "开启同声翻译", "打开同声翻译", "开启ai字幕", "打开ai字幕", "实时翻译字幕", "同声翻译字幕", "实时双语字幕", "开启双语字幕", "打开双语字幕", "双语字幕", "开启双语", "双语翻译", "实时双语"))
            {
                res.Kind = HvrVoiceIntentKind.LiveSubtitlesOn;
                return res;
            }

            // 0d. 深度内置浏览器语音控网页（点开第N个视频 / 弹幕开关 / 最高画质 / 跳过片头）
            if (TryParseClickVideoCardIndex(lower, out int videoCardIdx))
            {
                res.Kind = HvrVoiceIntentKind.BrowserClickVideoIndex;
                res.FloatArgument = videoCardIdx;
                return res;
            }
            if (ContainsAny(lower, "关闭弹幕", "关掉弹幕", "关弹幕", "隐藏弹幕", "别开弹幕"))
            {
                res.Kind = HvrVoiceIntentKind.BrowserDanmakuOff;
                return res;
            }
            if (ContainsAny(lower, "打开弹幕", "开启弹幕", "开弹幕", "显示弹幕"))
            {
                res.Kind = HvrVoiceIntentKind.BrowserDanmakuOn;
                return res;
            }
            if (ContainsAny(lower, "最高画质", "切最高画质", "切换最高画质", "切最高清", "调最高画质", "调最高清晰度", "切4k画质", "切换4k画质"))
            {
                res.Kind = HvrVoiceIntentKind.BrowserHighestQuality;
                return res;
            }
            if (ContainsAny(lower, "跳过片头", "跳片头", "跳过op", "跳过开头"))
            {
                res.Kind = HvrVoiceIntentKind.SkipIntro;
                res.FloatArgument = 90f;
                return res;
            }

            // 1. 显式 B站 / YouTube 语音搜片（最高优先级，避免片名里带“开灯/暂停”等词误触发控制）
            Match mBili = BiliSearchPrefixRegex.Match(clean);
            if (mBili.Success)
            {
                string q = TrailingPunctRegex.Replace(mBili.Groups[1].Value, string.Empty);
                if (!string.IsNullOrWhiteSpace(q))
                {
                    res.Kind = HvrVoiceIntentKind.SearchBilibili;
                    res.QueryArgument = q;
                    return res;
                }
            }

            Match mYt = YtSearchPrefixRegex.Match(clean);
            if (mYt.Success)
            {
                string q = TrailingPunctRegex.Replace(mYt.Groups[1].Value, string.Empty);
                if (!string.IsNullOrWhiteSpace(q))
                {
                    res.Kind = HvrVoiceIntentKind.SearchYouTube;
                    res.QueryArgument = q;
                    return res;
                }
            }

            // 2. 3D 实景透视 & 低头桌面键鼠小窗（兼容 Whisper 同音字：实景/石井/时景）
            if (ContainsAny(lower, "关闭透视", "退出透视", "关掉透视", "取消透视", "回到巨幕", "passthrough off"))
            {
                res.Kind = HvrVoiceIntentKind.PassthroughOff;
                return res;
            }
            if (ContainsAny(lower, "桌面小窗", "桌面透视", "键鼠窗", "看键盘", "看鼠标", "找键盘", "找鼠标", "局部透视", "低头透视", "desk portal"))
            {
                res.Kind = HvrVoiceIntentKind.PassthroughDeskPortal;
                return res;
            }
            if (ContainsAny(lower, "开启透视", "打开透视", "实景透视", "石井透视", "时景透视", "全景透视", "找水杯", "喝水", "看外面", "外界透视", "passthrough"))
            {
                res.Kind = HvrVoiceIntentKind.PassthroughFull;
                return res;
            }
            if (ContainsAny(lower, "切换透视", "透视模式"))
            {
                res.Kind = HvrVoiceIntentKind.PassthroughCycle;
                return res;
            }

            // 3. 3D 影院投送、最近播放续播、剪贴板/选片、内置浏览器 & 站点/桌面导航
            if (ContainsAny(lower, "退出vr桌面", "关闭vr桌面", "退出vr系统", "关闭vr系统"))
            {
                res.Kind = HvrVoiceIntentKind.ExitVrSystem;
                return res;
            }
            if (ContainsAny(lower, "剪贴板", "复制的链接", "刚复制的视频"))
            {
                res.Kind = HvrVoiceIntentKind.PlayClipboardUrl;
                return res;
            }
            if (ContainsAny(lower, "继续看上次", "继续播放上次", "播放最近", "最近播放", "上次看的视频", "最近看的视频", "接着上次看"))
            {
                res.Kind = HvrVoiceIntentKind.PlayRecentVideo;
                return res;
            }
            if (ContainsAny(lower, "选择本地视频", "打开本地文件", "选片窗口", "浏览本地文件", "打开视频文件", "选个视频"))
            {
                res.Kind = HvrVoiceIntentKind.OpenFilePicker;
                return res;
            }
            if (ContainsAny(lower, "关闭媒体库", "收起媒体库", "关闭播放列表", "关闭选片列表"))
            {
                res.Kind = HvrVoiceIntentKind.CloseMediaLibrary;
                return res;
            }
            if (ContainsAny(lower, "打开媒体库", "媒体库", "选片列表", "影片列表", "播放列表"))
            {
                res.Kind = HvrVoiceIntentKind.OpenMediaLibrary;
                return res;
            }
            if (ContainsAny(lower, "3d影院", "真3d", "用播放器打开", "影院模式播放", "送到播放器", "转到播放器"))
            {
                res.Kind = HvrVoiceIntentKind.OpenIn3DCinema;
                return res;
            }
            if (ContainsAny(lower, "返回桌面", "回到桌面", "返回主桌面", "应用桌面", "退出播放器", "退出视频", "主菜单",
                            "回主页", "返回主页", "回到主页", "打开主页", "去主页", "主界面", "回主界面", "返回首页", "回到首页") ||
                EqualsAny(lower, "主页", "主桌面", "桌面"))
            {
                res.Kind = HvrVoiceIntentKind.ReturnHome;
                return res;
            }
            if (ContainsAny(lower, "本地影院", "本地视频", "打开播放器", "视频播放器", "本地播放器", "vr播放器", "3d播放器", "打开影院", "进入影院"))
            {
                res.Kind = HvrVoiceIntentKind.OpenLocalPlayer;
                return res;
            }
            if (ContainsAny(lower, "关闭射线控鼠", "关闭激光控鼠", "关闭控鼠", "停止控鼠"))
            {
                res.Kind = HvrVoiceIntentKind.LaserMouseOff;
                return res;
            }
            if (ContainsAny(lower, "开启射线控鼠", "打开射线控鼠", "开启激光控鼠", "打开激光控鼠", "开启控鼠", "激光控鼠", "射线控鼠"))
            {
                res.Kind = HvrVoiceIntentKind.LaserMouseOn;
                return res;
            }
            if (ContainsAny(lower, "电脑桌面", "电脑屏幕", "电脑投屏", "桌面投屏", "看电脑"))
            {
                res.Kind = HvrVoiceIntentKind.OpenDesktopMirror;
                return res;
            }
            if (ContainsAny(lower, "打开浏览器", "打开内置浏览器", "进入浏览器", "巨幕浏览器"))
            {
                res.Kind = HvrVoiceIntentKind.OpenEmbeddedBrowser;
                return res;
            }
            if (ContainsAny(lower, "刷新网页", "刷新页面", "重新加载网页"))
            {
                res.Kind = HvrVoiceIntentKind.BrowserReload;
                return res;
            }
            if (ContainsAny(lower, "网页后退", "返回上一页", "后退一页", "上一页"))
            {
                res.Kind = HvrVoiceIntentKind.BrowserBack;
                return res;
            }
            if (ContainsAny(lower, "网页前进", "前进一页", "下一页"))
            {
                res.Kind = HvrVoiceIntentKind.BrowserForward;
                return res;
            }
            if (ContainsAny(lower, "回到顶部", "网页顶部", "滚到顶部"))
            {
                res.Kind = HvrVoiceIntentKind.ScrollTop;
                return res;
            }
            if (ContainsAny(lower, "往下翻", "向下翻", "往下滑", "向下滚动", "往下滚", "下翻页"))
            {
                res.Kind = HvrVoiceIntentKind.ScrollDown;
                return res;
            }
            if (ContainsAny(lower, "往上翻", "向上翻", "往上滑", "向上滚动", "往上滚", "上翻页"))
            {
                res.Kind = HvrVoiceIntentKind.ScrollUp;
                return res;
            }
            if (ContainsAny(lower, "关闭帧率", "隐藏帧率", "关闭诊断", "隐藏诊断", "关闭性能监控"))
            {
                res.Kind = HvrVoiceIntentKind.DiagnosticsOff;
                return res;
            }
            if (ContainsAny(lower, "显示帧率", "打开帧率", "查看帧率", "打开诊断", "显示诊断", "性能监控", "帧率面板"))
            {
                res.Kind = HvrVoiceIntentKind.DiagnosticsOn;
                return res;
            }
            if (ContainsAny(lower, "6dof标定", "驱动标定", "光学标定", "倾角标定", "打开标定", "标定面板", "驱动遥测"))
            {
                res.Kind = HvrVoiceIntentKind.OpenDriverCalibration;
                return res;
            }
            if (ContainsAny(lower, "关闭6dof", "切换3dof", "纯3dof", "开启3dof", "关掉6dof", "关闭空间追踪"))
            {
                res.Kind = HvrVoiceIntentKind.Vio6DofOff;
                return res;
            }
            if (ContainsAny(lower, "开启6dof", "打开6dof", "恢复6dof", "切换6dof", "开启空间追踪", "打开空间追踪"))
            {
                res.Kind = HvrVoiceIntentKind.Vio6DofOn;
                return res;
            }
            if (ContainsAny(lower, "关闭设置", "收起设置", "关掉设置", "关闭画质", "关闭调优"))
            {
                res.Kind = HvrVoiceIntentKind.CloseSettings;
                return res;
            }
            if (ContainsAny(lower, "打开设置", "画质设置", "度数设置", "光学设置", "打开调优", "调设置", "调整设置"))
            {
                res.Kind = HvrVoiceIntentKind.OpenSettings;
                return res;
            }
            if (ContainsAny(lower, "重置画质", "恢复默认画质", "重置光学", "恢复默认设置", "重置设置"))
            {
                res.Kind = HvrVoiceIntentKind.ResetOptics;
                return res;
            }
            if (EqualsAny(lower, "打开b站", "去b站", "打开哔哩哔哩", "哔哩哔哩", "b站首页"))
            {
                res.Kind = HvrVoiceIntentKind.OpenBilibiliHome;
                return res;
            }
            if (ContainsAny(lower, "打开vr180", "看vr180", "vr180频道"))
            {
                res.Kind = HvrVoiceIntentKind.OpenYouTubeVr180;
                return res;
            }
            if (EqualsAny(lower, "打开youtube", "去youtube", "打开油管", "油管首页"))
            {
                res.Kind = HvrVoiceIntentKind.OpenYouTubeHome;
                return res;
            }

            // 3b. 166g 裸镜躺看 / 天花板模式 & 双目近视旋钮度数 (0~700°) 电子光学配平
            if (ContainsAny(lower, "退出躺看", "关闭躺看", "取消躺看", "坐姿模式", "正常坐姿", "恢复坐姿", "坐着看"))
            {
                res.Kind = HvrVoiceIntentKind.ReclinedModeOff;
                return res;
            }
            if (ContainsAny(lower, "躺看模式", "开启躺看", "打开躺看", "平躺模式", "躺平看", "躺平模式", "躺着看", "天花板模式", "裸镜躺看", "裸镜模式"))
            {
                res.Kind = HvrVoiceIntentKind.ReclinedModeOn;
                return res;
            }
            if (TryParseDiopterPrescription(lower, out float leftDiopterDeg, out float rightDiopterDeg))
            {
                res.Kind = HvrVoiceIntentKind.SetDiopter;
                res.FloatArgument = leftDiopterDeg;
                res.SecondaryFloatArgument = rightDiopterDeg;
                return res;
            }

            // 3c. 免按键常驻语音唤醒开关
            if (ContainsAny(lower, "关闭语音唤醒", "关掉语音唤醒", "关闭免按键", "停止语音唤醒"))
            {
                res.Kind = HvrVoiceIntentKind.WakeWordOff;
                return res;
            }
            if (ContainsAny(lower, "开启语音唤醒", "打开语音唤醒", "开启免按键", "恢复语音唤醒"))
            {
                res.Kind = HvrVoiceIntentKind.WakeWordOn;
                return res;
            }

            // 3d. 光学与画面核心设置：超采样率(RenderScale) / 亮度 / 瞳距 IPD / CAS 锐化 / 网页字号 / 光学畸变 / 曲面与平面
            if (ContainsAny(lower, "采样率", "超采样", "渲染倍率", "分辨率倍率", "渲染分辨率"))
            {
                if (ContainsAny(lower, "拉满", "最高", "极限", "最大"))
                {
                    res.Kind = HvrVoiceIntentKind.SetRenderScale;
                    res.FloatArgument = 2.20f;
                    return res;
                }
                if (ContainsAny(lower, "默认", "标准", "恢复"))
                {
                    res.Kind = HvrVoiceIntentKind.SetRenderScale;
                    res.FloatArgument = 1.80f;
                    return res;
                }
                if (TryExtractFirstFloat(lower, out float rsVal) && rsVal > 0f)
                {
                    float normScale = rsVal >= 50f ? (rsVal / 100f) : rsVal;
                    if (normScale >= 0.60f && normScale <= 2.50f)
                    {
                        res.Kind = HvrVoiceIntentKind.SetRenderScale;
                        res.FloatArgument = Math.Min(2.25f, Math.Max(0.80f, normScale));
                        return res;
                    }
                }
                if (ContainsAny(lower, "两倍", "二倍"))
                {
                    res.Kind = HvrVoiceIntentKind.SetRenderScale;
                    res.FloatArgument = 2.00f;
                    return res;
                }
                if (ContainsAny(lower, "一倍半"))
                {
                    res.Kind = HvrVoiceIntentKind.SetRenderScale;
                    res.FloatArgument = 1.50f;
                    return res;
                }
                if (ContainsAny(lower, "一倍", "原分辨率"))
                {
                    res.Kind = HvrVoiceIntentKind.SetRenderScale;
                    res.FloatArgument = 1.00f;
                    return res;
                }
                if (ContainsAny(lower, "高", "大", "加", "提", "升"))
                {
                    res.Kind = HvrVoiceIntentKind.RenderScaleUp;
                    return res;
                }
                if (ContainsAny(lower, "低", "小", "减", "降"))
                {
                    res.Kind = HvrVoiceIntentKind.RenderScaleDown;
                    return res;
                }
            }

            if (ContainsAny(lower, "瞳距", "ipd"))
            {
                if (TryExtractFirstFloat(lower, out float ipdVal) && ipdVal >= 50f && ipdVal <= 78f)
                {
                    res.Kind = HvrVoiceIntentKind.SetIpd;
                    res.FloatArgument = Math.Min(74f, Math.Max(54f, ipdVal));
                    return res;
                }
                if (ContainsAny(lower, "大", "宽", "加", "高", "远"))
                {
                    res.Kind = HvrVoiceIntentKind.IpdUp;
                    return res;
                }
                if (ContainsAny(lower, "小", "窄", "减", "低", "近"))
                {
                    res.Kind = HvrVoiceIntentKind.IpdDown;
                    return res;
                }
            }

            if (ContainsAny(lower, "字号", "字体", "字太小", "字太大", "文字大小", "网页缩放"))
            {
                if (TryExtractFirstFloat(lower, out float zoomPct) && zoomPct >= 80f && zoomPct <= 250f)
                {
                    res.Kind = HvrVoiceIntentKind.SetWebZoom;
                    res.FloatArgument = zoomPct;
                    return res;
                }
                if (ContainsAny(lower, "放大", "大一点", "调大", "太小", "看不清", "加大"))
                {
                    res.Kind = HvrVoiceIntentKind.WebZoomIn;
                    return res;
                }
                if (ContainsAny(lower, "缩小", "小一点", "调小", "太大", "减小"))
                {
                    res.Kind = HvrVoiceIntentKind.WebZoomOut;
                    return res;
                }
            }

            if (ContainsAny(lower, "锐化", "清晰度"))
            {
                if (TryExtractFirstFloat(lower, out float sharpVal))
                {
                    res.Kind = HvrVoiceIntentKind.SetSharpness;
                    res.FloatArgument = sharpVal > 1.5f ? Math.Min(1f, sharpVal / 100f) : Math.Min(1f, Math.Max(0f, sharpVal));
                    return res;
                }
                if (ContainsAny(lower, "高", "大", "加", "强", "清晰"))
                {
                    res.Kind = HvrVoiceIntentKind.SharpnessUp;
                    return res;
                }
                if (ContainsAny(lower, "低", "小", "减", "弱", "柔"))
                {
                    res.Kind = HvrVoiceIntentKind.SharpnessDown;
                    return res;
                }
            }

            if (ContainsAny(lower, "关闭畸变", "关掉畸变", "关闭光学畸变", "直通锐利", "开启直通"))
            {
                res.Kind = HvrVoiceIntentKind.DistortionOff;
                return res;
            }
            if (ContainsAny(lower, "开启畸变", "打开畸变", "开启光学畸变", "打开光学畸变", "反畸变"))
            {
                res.Kind = HvrVoiceIntentKind.DistortionOn;
                return res;
            }

            if (ContainsAny(lower, "亮度", "太亮", "刺眼", "太暗", "调暗", "调亮", "暗一点", "亮一点", "提亮", "护眼模式", "护眼亮度"))
            {
                if (ContainsAny(lower, "护眼"))
                {
                    res.Kind = HvrVoiceIntentKind.SetBrightness;
                    res.FloatArgument = 0.86f;
                    return res;
                }
                if (TryExtractFirstFloat(lower, out float brVal))
                {
                    res.Kind = HvrVoiceIntentKind.SetBrightness;
                    res.FloatArgument = brVal > 2.5f ? Math.Min(1.50f, Math.Max(0.70f, brVal / 100f)) : Math.Min(1.50f, Math.Max(0.70f, brVal));
                    return res;
                }
                if (ContainsAny(lower, "调暗", "暗一点", "调低", "低一点", "太亮", "刺眼", "减", "柔和"))
                {
                    res.Kind = HvrVoiceIntentKind.BrightnessDown;
                    return res;
                }
                if (ContainsAny(lower, "调亮", "亮一点", "提亮", "调高", "高一点", "太暗", "加"))
                {
                    res.Kind = HvrVoiceIntentKind.BrightnessUp;
                    return res;
                }
            }

            if (ContainsAny(lower, "平面屏", "纯平屏", "变平", "切换平面"))
            {
                res.Kind = HvrVoiceIntentKind.ScreenFlat;
                return res;
            }
            if (ContainsAny(lower, "曲面屏", "环绕屏", "切换曲面"))
            {
                res.Kind = HvrVoiceIntentKind.ScreenCurved;
                return res;
            }

            // 4. 画面重居中 / 影院熄灯 / 巨幕尺寸与远近
            if (ContainsAny(lower, "重居中", "重新居中", "画面回正", "视角回正", "屏幕居中", "回正",
                            "中心位置", "居中", "正前方", "对齐视线", "屏幕回正", "调整屏幕位置", "屏幕歪了", "画面歪了"))
            {
                res.Kind = HvrVoiceIntentKind.Recenter;
                return res;
            }
            if (ContainsAny(lower, "影院熄灯", "关灯", "暗场模式", "熄灯"))
            {
                res.Kind = HvrVoiceIntentKind.LightsOut;
                return res;
            }
            if (ContainsAny(lower, "影院开灯", "开灯", "亮灯"))
            {
                res.Kind = HvrVoiceIntentKind.LightsOn;
                return res;
            }
            if (ContainsAny(lower, "网页全屏", "剧场模式", "宽屏播放"))
            {
                res.Kind = HvrVoiceIntentKind.WebFullscreen;
                return res;
            }
            if (ContainsAny(lower, "拉近", "近一点", "靠前一点"))
            {
                res.Kind = HvrVoiceIntentKind.ScreenCloser;
                return res;
            }
            if (ContainsAny(lower, "推远", "远一点", "退后一点"))
            {
                res.Kind = HvrVoiceIntentKind.ScreenFarther;
                return res;
            }
            if (ContainsAny(lower, "放大屏幕", "切换尺寸", "imax巨幕", "屏幕大一点"))
            {
                res.Kind = HvrVoiceIntentKind.ScreenCycleSize;
                return res;
            }
            if (ContainsAny(lower, "隐藏控制栏", "隐藏栏", "收起控制栏", "隐藏菜单"))
            {
                res.Kind = HvrVoiceIntentKind.HideHud;
                return res;
            }
            if (ContainsAny(lower, "显示控制栏", "唤出控制栏", "打开控制栏", "显示菜单"))
            {
                res.Kind = HvrVoiceIntentKind.ShowHud;
                return res;
            }

            // 5. 视频快进 / 快退 / 倍速 / 播控 / 音量 / 字幕 / 3D投影格式
            if (ContainsAny(lower, "快进", "往前跳", "前进"))
            {
                res.Kind = HvrVoiceIntentKind.SeekForward;
                res.FloatArgument = ParseDurationSecondsOrDefault(lower, 15f);
                return res;
            }
            if (ContainsAny(lower, "快退", "后退", "倒退", "往回跳"))
            {
                res.Kind = HvrVoiceIntentKind.SeekBackward;
                res.FloatArgument = ParseDurationSecondsOrDefault(lower, 10f);
                return res;
            }
            if (TryParsePlaybackSpeed(lower, out float spd))
            {
                res.Kind = HvrVoiceIntentKind.SetSpeed;
                res.FloatArgument = spd;
                return res;
            }
            if (ContainsAny(lower, "暂停", "停一下", "pause"))
            {
                res.Kind = HvrVoiceIntentKind.Pause;
                return res;
            }
            if (EqualsAny(lower, "播放", "继续", "继续播放", "开始播放", "play", "resume"))
            {
                res.Kind = HvrVoiceIntentKind.Play;
                return res;
            }
            if (ContainsAny(lower, "下一集", "下一部", "下一个", "切下一个", "切歌"))
            {
                res.Kind = HvrVoiceIntentKind.NextVideo;
                return res;
            }
            if (ContainsAny(lower, "上一集", "上一部", "上一个"))
            {
                res.Kind = HvrVoiceIntentKind.PreviousVideo;
                return res;
            }
            if (ContainsAny(lower, "取消静音", "打开声音", "恢复声音"))
            {
                res.Kind = HvrVoiceIntentKind.Unmute;
                return res;
            }
            if (ContainsAny(lower, "静音", "关掉声音"))
            {
                res.Kind = HvrVoiceIntentKind.Mute;
                return res;
            }
            if (ContainsAny(lower, "音量", "声音") && TryExtractFirstFloat(lower, out float volNum) && volNum >= 0f && volNum <= 100f &&
                ContainsAny(lower, "调到", "设为", "设置", "百分之", "%"))
            {
                res.Kind = HvrVoiceIntentKind.SetVolume;
                res.FloatArgument = volNum;
                return res;
            }
            if (ContainsAny(lower, "声音大", "音量大", "调大音量", "大声点", "加音量", "音量高", "调高音量"))
            {
                res.Kind = HvrVoiceIntentKind.VolumeUp;
                return res;
            }
            if (ContainsAny(lower, "声音小", "音量小", "调小音量", "小声点", "减音量", "音量低", "调低音量"))
            {
                res.Kind = HvrVoiceIntentKind.VolumeDown;
                return res;
            }
            if (ContainsAny(lower, "打开字幕", "开启字幕", "显示字幕"))
            {
                res.Kind = HvrVoiceIntentKind.SubtitlesOn;
                return res;
            }
            if (ContainsAny(lower, "关闭字幕", "隐藏字幕", "关掉字幕"))
            {
                res.Kind = HvrVoiceIntentKind.SubtitlesOff;
                return res;
            }
            if (ContainsAny(lower, "取消ab循环", "关闭ab循环", "取消片段循环", "停止循环"))
            {
                res.Kind = HvrVoiceIntentKind.AbLoopOff;
                return res;
            }
            if (ContainsAny(lower, "ab循环", "a-b循环", "片段循环", "设置循环点", "标记循环"))
            {
                res.Kind = HvrVoiceIntentKind.AbLoopCycle;
                return res;
            }
            if (ContainsAny(lower, "关闭自动对焦", "关掉自动对焦", "取消自动对焦", "关闭防斗鸡眼"))
            {
                res.Kind = HvrVoiceIntentKind.AutofocusOff;
                return res;
            }
            if (ContainsAny(lower, "自动对焦", "防斗鸡眼", "自动汇聚"))
            {
                res.Kind = HvrVoiceIntentKind.AutofocusOn;
                return res;
            }
            if (ContainsAny(lower, "关闭单眼", "退出单眼", "恢复双目", "双目立体模式", "开启双目", "切回3d", "切回双目", "恢复3d"))
            {
                res.Kind = HvrVoiceIntentKind.SingleEyeOff;
                return res;
            }
            if (ContainsAny(lower, "防晕单眼", "单眼模式", "单眼2d", "单眼防晕", "开启单眼"))
            {
                res.Kind = HvrVoiceIntentKind.SingleEyeOn;
                return res;
            }
            if (ContainsAny(lower, "光学测试图", "打开测试图", "清晰度测试图", "畸变测试图", "测试图卡"))
            {
                res.Kind = HvrVoiceIntentKind.OpenTestPattern;
                return res;
            }

            // 3D 投影与立体格式（支持一句话复合，优先检查立体+视角；若同时说了“180度左右3D”，先切180度并在QueryArgument附带"sbs"！）
            bool mentionsSbs = ContainsAny(lower, "左右3d", "左右立体", "半宽3d", "sbs");
            bool mentionsTb = ContainsAny(lower, "上下3d", "上下立体", "tb");
            bool mentionsMono = ContainsAny(lower, "单目", "普通2d", "关闭3d");

            if (ContainsAny(lower, "eac", "等角立方体"))
            {
                res.Kind = HvrVoiceIntentKind.ProjectionEac;
                res.QueryArgument = mentionsTb ? "tb" : (mentionsSbs ? "sbs" : (mentionsMono ? "mono" : string.Empty));
                return res;
            }

            if (ContainsAny(lower, "180度", "vr180", "半球"))
            {
                res.Kind = HvrVoiceIntentKind.Projection180;
                res.QueryArgument = mentionsSbs ? "sbs" : (mentionsTb ? "tb" : (mentionsMono ? "mono" : string.Empty));
                return res;
            }
            if (ContainsAny(lower, "360度", "全景视频", "球幕"))
            {
                res.Kind = HvrVoiceIntentKind.Projection360;
                res.QueryArgument = mentionsTb ? "tb" : (mentionsSbs ? "sbs" : (mentionsMono ? "mono" : string.Empty));
                return res;
            }
            if (ContainsAny(lower, "鱼眼"))
            {
                res.Kind = HvrVoiceIntentKind.ProjectionFisheye;
                res.QueryArgument = mentionsSbs ? "sbs" : string.Empty;
                return res;
            }
            if (ContainsAny(lower, "2d巨幕", "平面巨幕", "平面模式"))
            {
                res.Kind = HvrVoiceIntentKind.Projection2D;
                res.QueryArgument = mentionsMono ? "mono" : (mentionsSbs ? "sbs" : string.Empty);
                return res;
            }
            if (mentionsSbs)
            {
                res.Kind = HvrVoiceIntentKind.StereoSbs;
                return res;
            }
            if (mentionsTb)
            {
                res.Kind = HvrVoiceIntentKind.StereoTb;
                return res;
            }
            if (mentionsMono)
            {
                res.Kind = HvrVoiceIntentKind.StereoMono;
                return res;
            }
            if (ContainsAny(lower, "交换左右眼", "切换左右眼", "反眼序"))
            {
                res.Kind = HvrVoiceIntentKind.SwapEyes;
                return res;
            }

            // 6. 显式通用搜索（必须明确包含“搜索 / 搜一下 / 查找”等搜索动词才触发；绝不将未知语句盲目当作搜索词！）
            Match mGen = GenericSearchPrefixRegex.Match(clean);
            if (mGen.Success)
            {
                string q = TrailingPunctRegex.Replace(mGen.Groups[1].Value, string.Empty);
                if (!string.IsNullOrWhiteSpace(q))
                {
                    res.Kind = HvrVoiceIntentKind.SearchCurrentSite;
                    res.QueryArgument = q;
                    return res;
                }
            }

            return res;
        }

    }
}
