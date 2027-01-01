using System;
using System.Text.RegularExpressions;

namespace HvrGlass.Input
{
    public enum HvrVoiceIntentKind
    {
        None = 0,

        // 3D Passthrough & Mixed Reality Desk Portal
        PassthroughFull,
        PassthroughDeskPortal,
        PassthroughOff,
        PassthroughCycle,

        // Voice Search (Zero Typing in VR!)
        SearchBilibili,
        SearchYouTube,
        SearchCurrentSite,

        // Site, App, Browser & Launcher Navigation
        OpenBilibiliHome,
        OpenYouTubeHome,
        OpenYouTubeVr180,
        OpenEmbeddedBrowser,
        OpenIn3DCinema,
        OpenLocalPlayer,
        OpenDesktopMirror,
        PlayRecentVideo,
        PlayClipboardUrl,
        OpenFilePicker,
        OpenMediaLibrary,
        CloseMediaLibrary,
        BrowserBack,
        BrowserForward,
        BrowserReload,
        ScrollDown,
        ScrollUp,
        ScrollTop,
        LaserMouseOn,
        LaserMouseOff,
        ReturnHome,
        ExitVrSystem,

        // Comfort, Optics, 6DoF Driver Calibration, Diagnostics, Reclined Ceiling Mode & Per-Eye Myopia Diopter Auto-Balancing
        OpenSettings,
        CloseSettings,
        OpenDriverCalibration,
        DiagnosticsOn,
        DiagnosticsOff,
        Vio6DofOn,
        Vio6DofOff,
        ResetOptics,
        Recenter,
        ReclinedModeOn,
        ReclinedModeOff,
        SetDiopter,
        SetBrightness,
        BrightnessUp,
        BrightnessDown,
        SetSharpness,
        SharpnessUp,
        SharpnessDown,
        SetRenderScale,
        RenderScaleUp,
        RenderScaleDown,
        SetIpd,
        IpdUp,
        IpdDown,
        DistortionOn,
        DistortionOff,
        WebZoomIn,
        WebZoomOut,
        SetWebZoom,
        ScreenFlat,
        ScreenCurved,
        WakeWordOn,
        WakeWordOff,
        LightsOut,
        LightsOn,
        WebFullscreen,
        ScreenCloser,
        ScreenFarther,
        ScreenCycleSize,
        HideHud,
        ShowHud,

        // Media Playback, Anti-Cross-Eye Comfort & 3D Projection Controls
        Play,
        Pause,
        TogglePlayPause,
        NextVideo,
        PreviousVideo,
        SeekForward,
        SeekBackward,
        SetSpeed,
        SetVolume,
        VolumeUp,
        VolumeDown,
        Mute,
        Unmute,
        SubtitlesOn,
        SubtitlesOff,
        AbLoopCycle,
        AbLoopOff,
        AutofocusOn,
        AutofocusOff,
        SingleEyeOn,
        SingleEyeOff,
        OpenTestPattern,
        Projection2D,
        Projection180,
        Projection360,
        ProjectionFisheye,
        ProjectionEac,
        StereoMono,
        StereoSbs,
        StereoTb,
        SwapEyes,

        // 5-8s Voice Undo Safety Net ("撤销 / 还原刚才")
        UndoLastAction,

        // Interaction EQ: Quiet Dismiss / Sleep ("不用了 / 下去吧 / 退下 / 闭嘴")
        DismissAssistant,

        // Real-Time AI Live Translation Subtitles ("开启实时翻译字幕 / 开启双语字幕 / 双语字幕常驻显示")
        LiveSubtitlesOn,
        LiveSubtitlesOff,
        LiveSubtitlesPinOn,
        LiveSubtitlesPinOff,

        // Deep Embedded Browser JS Voice Controls ("点开第2个视频 / 关掉弹幕 / 最高画质 / 跳过片头")
        BrowserClickVideoIndex,
        BrowserDanmakuOn,
        BrowserDanmakuOff,
        BrowserHighestQuality,
        SkipIntro
    }

    public struct HvrVoiceIntent
    {
        public HvrVoiceIntentKind Kind;
        public string RawText;
        public string CleanText;
        public string QueryArgument;
        public float FloatArgument;          // e.g. seek seconds, playback speed, or Left eye diopter deg (-1 = keep current)
        public float SecondaryFloatArgument; // e.g. Right eye diopter deg (-1 = keep current)
    }

    /// <summary>
    /// 眼镜双麦语音自然语言意图路由器（纯本地毫秒级规则+语义槽位提取，100% 确定性可单元测试）：
    /// 支持中英混杂影视搜片、3D 实景透视/看键盘小窗开关、巨幕远近/熄灯、以及视频倍速/精确秒数快进/3D 格式切换。
    /// </summary>
    public static partial class HvrVoiceIntentParser
    {
        private static readonly Regex TrailingPunctRegex =
            new Regex(@"^[\s，。！？、,.!?：:""“”'‘’]+|[\s，。！？、,.!?：:""“”'‘’]+$", RegexOptions.Compiled);

        private static readonly Regex BiliSearchPrefixRegex =
            new Regex(@"^(?:帮我|请)?\s*(?:在|去|打开|用)?(?:b站|B站|哔哩哔哩|bilibili)\s*(?:里|上)?\s*(?:搜索|搜一下|搜一搜|搜片|搜|查找|查一下)\s*(.+)$",
                RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex YtSearchPrefixRegex =
            new Regex(@"^(?:帮我|请)?\s*(?:在|去|打开|用)?(?:youtube|油管|yt)\s*(?:里|上)?\s*(?:搜索|搜一下|搜一搜|搜片|搜|查找|查一下)\s*(.+)$",
                RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex GenericSearchPrefixRegex =
            new Regex(@"^(?:帮我|请)?\s*(?:在当前页|在网页里)?\s*(?:搜索|搜一下|搜一搜|搜片|查找|查一下)\s*(.+)$",
                RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex AiWakePrefixRegex =
            new Regex(@"^(?:嗯|啊|喂|欸|诶)?[\s，,。、]*(?:你好|嗨|哈喽|hey|hi)?[\s，,。、]*(?:[小晓][艺易意翼艾亿谊译议益亦忆](?:[\s，,]*[小晓][艺易意翼艾亿谊译议益亦忆])?|眼镜助手|语音助手|ai助手|智能助手)(?:[\s，,。！？!?：:、]+|$)",
                RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex BackgroundWakeScanRegex =
            new Regex(@"^(?:嗯|啊|喂|欸|诶)?[\s，,。、]*(?:你好|嗨|哈喽|hey|hi)?[\s，,。、]*(?:[小晓][艺易意翼艾亿谊译议益亦忆](?:[\s，,]*[小晓][艺易意翼艾亿谊译议益亦忆])?|眼镜助手|语音助手|智能助手)",
                RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex HomophoneIpdRegex = new Regex(@"[瞳同铜童桐彤统][距具锯句巨剧聚据局]", RegexOptions.Compiled);
        private static readonly Regex HomophoneAdjustIpdRegex = new Regex(@"(调整|调大|调小|调|改|设|把)从[距具]", RegexOptions.Compiled);
        private static readonly Regex HomophoneGhostingRegex = new Regex(@"(有点|感觉|画面|眼睛|出现|还有|没有|太)[从宠重][硬劲影意]", RegexOptions.Compiled);
        private static readonly Regex HomophoneConvergenceRegex = new Regex(@"[会汇][聚巨][脚角]", RegexOptions.Compiled);
        private static readonly Regex HomophoneSuperSampleRegex = new Regex(@"超[采才彩材踩][样养羊杨央]", RegexOptions.Compiled);
        private static readonly Regex HomophoneRenderScaleRegex = new Regex(@"[采才彩材踩][样养羊杨央][率律虑绿旅]", RegexOptions.Compiled);
        private static readonly Regex HomophoneSharpnessRegex = new Regex(@"[锐瑞睿][化话画划]", RegexOptions.Compiled);
        private static readonly Regex HomophoneDistortionRegex = new Regex(@"(光学|反|开启|关闭)[畸机基积激鸡][变便辨遍]", RegexOptions.Compiled);
        private static readonly Regex HomophoneReclinedRegex = new Regex(@"[躺汤堂倘趟][看砍][模魔摩][式室事]", RegexOptions.Compiled);
        private static readonly Regex HomophoneFastSeekRegex = new Regex(@"快点\s*([0-9一二两三四五六七八九十]+)\s*(秒|分)", RegexOptions.Compiled);

        /// <summary>
        /// ASR 常见 VR 专业术语同音字纠错归一化（基于拼音声韵母字符类，大幅提高口语与轻声识别命中率）。
        /// </summary>
        public static string NormalizeAsrHomophones(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            string s = HomophoneIpdRegex.Replace(text, "瞳距");
            s = HomophoneAdjustIpdRegex.Replace(s, "$1瞳距");
            s = HomophoneGhostingRegex.Replace(s, "$1重影");
            s = HomophoneConvergenceRegex.Replace(s, "汇聚角");
            s = HomophoneSuperSampleRegex.Replace(s, "超采样");
            s = HomophoneRenderScaleRegex.Replace(s, "采样率");
            s = HomophoneSharpnessRegex.Replace(s, "锐化");
            s = HomophoneDistortionRegex.Replace(s, "$1畸变");
            s = HomophoneReclinedRegex.Replace(s, "躺看模式");
            s = s.Replace("看劲舞", "看近物").Replace("看《禁物》", "看近物").Replace("看禁物", "看近物");
            s = s.Replace("简贴板", "剪贴板").Replace("剪贴版", "剪贴板").Replace("粘贴板", "剪贴板");
            s = s.Replace("斗鸡眼", "斗鸡眼").Replace("抖鸡眼", "斗鸡眼").Replace("豆鸡眼", "斗鸡眼");
            s = s.Replace("六自由度", "6DoF").Replace("三自由度", "3DoF");
            s = s.Replace("字好", "字号").Replace("自号", "字号");
            s = s.Replace("回主业", "回主页").Replace("主业", "主页");
            s = s.Replace("强力拉满", "采样率拉满").Replace("强力调到", "采样率调到");
            s = s.Replace("响音响一", "小艺小艺").Replace("小音响一", "小艺小艺").Replace("响音", "小艺");
            s = s.Replace("弹木", "弹幕").Replace("淡幕", "弹幕").Replace("单幕", "弹幕");
            s = s.Replace("同生字幕", "同声字幕").Replace("同声译", "同声翻译").Replace("实实字幕", "实时字幕");
            s = s.Replace("双一只木", "双语字幕").Replace("双语木", "双语字幕").Replace("开取双语", "开启双语");
            s = s.Replace("长柱显示", "常驻显示").Replace("长险", "常驻");
            s = s.Replace("逗鸡眼", "斗鸡眼").Replace("调整重剧", "调整瞳距").Replace("重剧", "瞳距");
            s = s.Replace("再会计", "再快进").Replace("再快捷", "再快进").Replace("快剪", "快进").Replace("再快几", "再快进");
            s = HomophoneFastSeekRegex.Replace(s, "快进$1$2");
            s = s.Replace("签下一个", "切下一个").Replace("调整倍数", "调整倍速");
            return s;
        }

        private static readonly Regex PureWakeGreetingTailRegex =
            new Regex(@"^(?:你好|在吗|在不在|听得见吗|出来吧|唤醒)?$",
                RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static string StripAiWakePrefix(string rawTranscript, out bool hadWakeWord)
        {
            hadWakeWord = false;
            if (string.IsNullOrWhiteSpace(rawTranscript))
            {
                return string.Empty;
            }

            string trimmed = NormalizeAsrHomophones(rawTranscript.Trim());
            Match m = AiWakePrefixRegex.Match(trimmed);
            if (m.Success)
            {
                hadWakeWord = true;
                string rest = trimmed.Substring(m.Length).Trim();
                return TrailingPunctRegex.Replace(rest, string.Empty);
            }

            return TrailingPunctRegex.Replace(trimmed, string.Empty);
        }

        /// <summary>
        /// 免按键后台常驻语音唤醒匹配器（兼容 Whisper 对“小艺”的所有同音字：小易/小意/小翼/小艾）：
        /// - 若不含唤醒词（如电影台词、旁人说话、咳嗽）：返回 false（后台 100% 静默忽略，零弹窗零打扰）；
        /// - 若仅喊“小艺小艺 / 你好小艺”：返回 true 且 commandAfterWake 为空 -> 播放双音“叮咚”并切入主动聆听；
        /// - 若一口气连说“小艺，开启躺看模式 / 你好小艺翻译画面字幕”：返回 true 且提取出后半句指令立即一步到位执行！
        /// </summary>
        public static bool TryMatchWakeWordUtterance(
            string rawTranscript,
            out string matchedWakeWord,
            out string commandAfterWake)
        {
            matchedWakeWord = string.Empty;
            commandAfterWake = string.Empty;

            if (string.IsNullOrWhiteSpace(rawTranscript))
            {
                return false;
            }

            string clean = NormalizeAsrHomophones(TrailingPunctRegex.Replace(rawTranscript.Trim(), string.Empty));
            if (string.IsNullOrWhiteSpace(clean))
            {
                return false;
            }

            Match m = BackgroundWakeScanRegex.Match(clean);
            // 唤醒词必须严格位于语句开头（拒绝“太棒了小艺…”、“他认为小一…”等电影台词句中误触发！）
            if (!m.Success || m.Index != 0)
            {
                return false;
            }

            matchedWakeWord = TrailingPunctRegex.Replace(m.Value, string.Empty);
            string after = clean.Substring(m.Index + m.Length).Trim();
            after = TrailingPunctRegex.Replace(after, string.Empty);

            // 若重复喊了两次（如“小艺，小艺帮我...”），继续剥离紧跟的第二个“小艺”
            Match m2 = AiWakePrefixRegex.Match(after);
            if (m2.Success)
            {
                after = TrailingPunctRegex.Replace(after.Substring(m2.Length).Trim(), string.Empty);
            }

            if (string.IsNullOrWhiteSpace(after) || PureWakeGreetingTailRegex.IsMatch(after))
            {
                commandAfterWake = string.Empty;
                return true;
            }

            commandAfterWake = after;
            return true;
        }

        /// <summary>
        /// 双层混合大脑路由器：
        /// - 单一明确的播控/透视/躺看/近视配平/搜片词（即使前面带了唤醒词如“小艺，开启躺看模式”）返回 false -> 走 <1ms 本地零延迟秒控！
        /// - 自然问答、影视推荐、画面字幕翻译、透视桌面识物、多步复合控机返回 true -> 走云端大模型 + 多模态视觉 + TTS 语音播报。
        /// </summary>
        public static bool ShouldRouteToAiAssistant(
            string rawTranscript,
            bool browserOpen,
            HvrGlass.Core.HvrPassthroughMode activePassthroughMode,
            out HvrVoiceIntent fastIntent,
            out HvrAiVisualSource visualSource,
            out string cleanedAiQuery)
        {
            fastIntent = default;
            visualSource = HvrAiVisualSource.None;
            cleanedAiQuery = StripAiWakePrefix(rawTranscript, out bool hadWakeWord);

            if (string.IsNullOrWhiteSpace(cleanedAiQuery))
            {
                if (hadWakeWord)
                {
                    cleanedAiQuery = "你好，请用一句话介绍你能帮我做什么";
                    return true;
                }
                return false;
            }

            string lower = cleanedAiQuery.ToLowerInvariant();

            // 优先放行高确定性交互/开关指令（退下休眠、撤销、实时翻译字幕开关），绝不误触发视觉识图或云端闲聊！
            HvrVoiceIntent priorityFast = Parse(cleanedAiQuery, defaultToSearchWhenUnmatched: false);
            if (priorityFast.Kind == HvrVoiceIntentKind.DismissAssistant ||
                priorityFast.Kind == HvrVoiceIntentKind.UndoLastAction ||
                priorityFast.Kind == HvrVoiceIntentKind.LiveSubtitlesOn ||
                priorityFast.Kind == HvrVoiceIntentKind.LiveSubtitlesOff ||
                priorityFast.Kind == HvrVoiceIntentKind.LiveSubtitlesPinOn ||
                priorityFast.Kind == HvrVoiceIntentKind.LiveSubtitlesPinOff ||
                priorityFast.Kind == HvrVoiceIntentKind.BrowserClickVideoIndex ||
                priorityFast.Kind == HvrVoiceIntentKind.BrowserDanmakuOn ||
                priorityFast.Kind == HvrVoiceIntentKind.BrowserDanmakuOff ||
                priorityFast.Kind == HvrVoiceIntentKind.BrowserHighestQuality ||
                priorityFast.Kind == HvrVoiceIntentKind.SkipIntro)
            {
                fastIntent = priorityFast;
                return false;
            }

            visualSource = ClassifyVisualSource(lower, activePassthroughMode, hasActiveMediaScreen: browserOpen);

            if (visualSource != HvrAiVisualSource.None)
            {
                return true;
            }

            // 复合多意图连词（如“躺看模式顺便推荐一部科幻片”、“调暗一点并且在B站搜星际穿越”）
            bool isCompound = ContainsAny(
                lower,
                "顺便", "并且", "然后", "同时", "另外", "再帮我", "并帮我", "完了再", "接着");

            // 模糊舒适度目标 / AI 配置 / 对话问答与推荐词（注意：单一“调暗一点/亮度调到80/字太小”走 <1ms 本地瞬时调节并播报语音；多条件复合交给 AI）
            bool isAiOrConversational = ContainsAny(
                lower,
                "推荐", "介绍", "解释", "总结", "概括", "分析", "翻译",
                "为什么", "怎么", "如何", "是什么", "什么是", "是谁", "哪部", "哪一部", "哪些", "几部", "多少",
                "好不好看", "讲了什么", "讲的是什么", "演的什么", "有没有", "能不能", "可以吗",
                "准备睡觉", "睡觉看", "头晕", "舒服一点",
                "天气", "新闻", "讲个", "聊聊", "你是谁", "你能做什么",
                "打开ai配置", "配置ai", "设置api", "填写密钥", "配置大模型", "清空记忆", "清空对话", "忘掉刚才");

            bool hasQuestionEnding =
                (rawTranscript != null && (rawTranscript.Contains("？") || rawTranscript.Contains("?"))) ||
                lower.EndsWith("吗") || lower.EndsWith("呢") || lower.EndsWith("么");

            if (isCompound || isAiOrConversational || hasQuestionEnding)
            {
                return true;
            }

            // 优先检查明确的单步确定性命令（严禁将未匹配语句盲目兜底为网页搜索！只有明确说了“搜索/搜一下/B站搜...”才会触发搜索）
            fastIntent = Parse(cleanedAiQuery, defaultToSearchWhenUnmatched: false);
            if (fastIntent.Kind != HvrVoiceIntentKind.None)
            {
                return false;
            }

            // 所有非固定开关的自然语句 / 模糊表达 -> 交由 AI 大脑自然理解回复（绝不胡乱触发网页搜索）
            return cleanedAiQuery.Length >= 2;
        }

        public static HvrAiVisualSource ClassifyVisualSource(
            string lowerQuery,
            HvrGlass.Core.HvrPassthroughMode activePassthroughMode)
        {
            return ClassifyVisualSource(lowerQuery, activePassthroughMode, hasActiveMediaScreen: false);
        }

        public static HvrAiVisualSource ClassifyVisualSource(
            string lowerQuery,
            HvrGlass.Core.HvrPassthroughMode activePassthroughMode,
            bool hasActiveMediaScreen)
        {
            if (string.IsNullOrEmpty(lowerQuery))
            {
                return HvrAiVisualSource.None;
            }

            // 1. 显式询问真实桌面 / 手里 / 房间环境（调用 Par-CG012 透视双摄快照）
            bool asksRealWorld = ContainsAny(
                lowerQuery,
                "桌上", "桌子", "桌面上", "手里", "手上", "拿着什么", "拿的是什么",
                "面前有什么", "前面有什么", "房间里", "屋里", "透视画面", "摄像头看",
                "水杯在哪", "手机在哪", "遥控器在哪", "键盘在哪", "鼠标在哪", "看看桌");
            if (asksRealWorld)
            {
                return HvrAiVisualSource.PassthroughCamera;
            }

            // 2. 显式询问当前观看的网页 / 视频 / 字幕画面（如外语生肉翻译、人物/电影识别、内容总结）
            bool asksScreen = ContainsAny(
                lowerQuery,
                "画面", "屏幕里", "屏幕上的", "屏幕上", "视频里", "网页里", "网页上",
                "字幕", "上面写的", "写着什么", "写了什么", "翻译", "生肉",
                "总结这个", "总结当前", "总结一下这", "这是什么电影", "这是什么动漫", "这是什么番",
                "这是哪一部", "这是哪一集", "这个人是谁", "图里", "照片里", "现在播的",
                "这个视频讲", "这视频讲", "讲的是什么");
            if (asksScreen)
            {
                return HvrAiVisualSource.ActiveScreen;
            }

            // 2b. 主动隐式视觉指代（无需用户生硬说出“画面/字幕”，看片或浏览时自然指代“这个人/这演员/穿的什么/哪拍的/怎么这么糊”即自动附带当前单眼截帧）
            bool asksImplicitVisual = ContainsAny(
                lowerQuery,
                "这个人", "这演员", "这女的", "这男的", "女主角", "男主角", "主角是谁", "谁演的",
                "穿的什么", "这句话什么意思", "这句啥意思", "刚才那句", "哪拍的", "在哪拍",
                "这是哪里", "什么地方拍", "怎么这么糊", "为什么这么糊", "为什么糊", "怎么糊了",
                "为什么花屏", "怎么花屏", "怎么重影");
            if (asksImplicitVisual)
            {
                return activePassthroughMode == HvrGlass.Core.HvrPassthroughMode.FullStereo && !hasActiveMediaScreen
                    ? HvrAiVisualSource.PassthroughCamera
                    : HvrAiVisualSource.ActiveScreen;
            }

            // 3. 泛指“看看这是什么 / 眼前是什么”：若当前开着 3D 透视则拍现实透视相机，否则抓虚拟巨幕画面
            if (ContainsAny(lowerQuery, "看看这是什么", "这是什么东西", "眼前是什么", "帮我看看这"))
            {
                return activePassthroughMode != HvrGlass.Core.HvrPassthroughMode.Off
                    ? HvrAiVisualSource.PassthroughCamera
                    : HvrAiVisualSource.ActiveScreen;
            }

            return HvrAiVisualSource.None;
        }

    }
}
