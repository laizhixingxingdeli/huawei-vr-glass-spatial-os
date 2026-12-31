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
    public static class HvrVoiceIntentParser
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

        public static float ParseDurationSecondsOrDefault(string text, float fallbackSec)
        {
            if (string.IsNullOrEmpty(text)) return fallbackSec;

            if (text.Contains("半分钟")) return 30f;
            if (text.Contains("一分半")) return 90f;

            bool isMinutes = text.Contains("分");
            Match digitMatch = Regex.Match(text, @"(\d+(?:\.\d+)?)");
            if (digitMatch.Success && float.TryParse(digitMatch.Groups[1].Value, out float num) && num > 0f)
            {
                return Math.Min(3600f, isMinutes ? num * 60f : num);
            }

            float cnVal = ParseSimpleChineseNumber(text);
            if (cnVal > 0f)
            {
                return Math.Min(3600f, isMinutes ? cnVal * 60f : cnVal);
            }

            return fallbackSec;
        }

        private static bool TryParseClickVideoCardIndex(string lower, out int oneBasedIndex)
        {
            oneBasedIndex = 0;
            if (string.IsNullOrEmpty(lower)) return false;

            Match m = Regex.Match(
                lower,
                @"(?:点开|点击|打开|播放|看|选|进入)?\s*第\s*([0-9一二两三四五六七八九十]{1,3})\s*(?:个|条|部|项)?\s*(?:视频|结果|作品|卡片|影片)?$");
            if (!m.Success)
            {
                m = Regex.Match(
                    lower,
                    @"(?:点开|点击|打开|播放|看|选)\s*第\s*([0-9一二两三四五六七八九十]{1,3})\s*(?:个|条|部|项)");
            }
            if (!m.Success) return false;

            // 必须带动词或“视频/结果/个”避免误拦截“第2集/第3分钟”
            if (lower.Contains("集") || lower.Contains("分钟") || lower.Contains("秒") || lower.Contains("步"))
            {
                return false;
            }
            if (!ContainsAny(lower, "点开", "点击", "打开", "播放", "视频", "结果", "个", "条", "部"))
            {
                return false;
            }

            string rawNum = m.Groups[1].Value;
            if (int.TryParse(rawNum, out int n) && n >= 1 && n <= 20)
            {
                oneBasedIndex = n;
                return true;
            }

            int cn = (int)Math.Round(ParseSimpleChineseNumber(rawNum));
            if (cn >= 1 && cn <= 20)
            {
                oneBasedIndex = cn;
                return true;
            }
            return false;
        }

        private static float ParseSimpleChineseNumber(string s)
        {
            if (s.Contains("九十")) return 90f;
            if (s.Contains("六十")) return 60f;
            if (s.Contains("五十")) return 50f;
            if (s.Contains("四十")) return 40f;
            if (s.Contains("三十")) return 30f;
            if (s.Contains("二十")) return 20f;
            if (s.Contains("十五")) return 15f;
            if (s.Contains("十四")) return 14f;
            if (s.Contains("十三")) return 13f;
            if (s.Contains("十二")) return 12f;
            if (s.Contains("十一")) return 11f;
            if (s.Contains("十")) return 10f;
            if (s.Contains("九")) return 9f;
            if (s.Contains("八")) return 8f;
            if (s.Contains("七")) return 7f;
            if (s.Contains("六")) return 6f;
            if (s.Contains("五")) return 5f;
            if (s.Contains("四")) return 4f;
            if (s.Contains("三")) return 3f;
            if (s.Contains("两") || s.Contains("二")) return 2f;
            if (s.Contains("一")) return 1f;
            return 0f;
        }

        private static bool TryParsePlaybackSpeed(string lower, out float speed)
        {
            speed = 1.0f;
            if (!lower.Contains("倍速") && !lower.Contains("原速") && !lower.Contains("慢放"))
            {
                return false;
            }

            if (ContainsAny(lower, "2.0", "2倍", "二倍", "两倍")) { speed = 2.0f; return true; }
            if (ContainsAny(lower, "1.5", "一点五", "一倍半")) { speed = 1.5f; return true; }
            if (ContainsAny(lower, "1.25", "一点二五")) { speed = 1.25f; return true; }
            if (ContainsAny(lower, "0.75", "零点七五")) { speed = 0.75f; return true; }
            if (ContainsAny(lower, "0.5", "零点五", "慢放")) { speed = 0.5f; return true; }
            if (ContainsAny(lower, "1.0", "一倍", "正常", "原速", "恢复倍速")) { speed = 1.0f; return true; }
            return false;
        }

        private static bool TryParseDiopterPrescription(string lower, out float leftDeg, out float rightDeg)
        {
            leftDeg = -1f;
            rightDeg = -1f;

            if (ContainsAny(lower, "近视归零", "度数归零", "不近视", "取消近视配平", "重置近视", "平光"))
            {
                leftDeg = 0f;
                rightDeg = 0f;
                return true;
            }

            bool hasLeft = lower.Contains("左眼") || lower.Contains("左镜");
            bool hasRight = lower.Contains("右眼") || lower.Contains("右镜");
            bool hasBinocularKeyword = ContainsAny(lower, "双眼", "两眼", "近视", "近视度数", "光学配平", "度数配平");
            if (!hasLeft && !hasRight && !hasBinocularKeyword)
            {
                return false;
            }

            if (hasLeft || hasRight)
            {
                if (hasLeft)
                {
                    int li = lower.IndexOf("左眼", StringComparison.Ordinal);
                    if (li < 0) li = lower.IndexOf("左镜", StringComparison.Ordinal);
                    int ri = lower.IndexOf("右眼", StringComparison.Ordinal);
                    if (ri < 0) ri = lower.IndexOf("右镜", StringComparison.Ordinal);
                    string seg = (ri > li) ? lower.Substring(li, ri - li) : lower.Substring(li);
                    if (TryExtractDiopterDegrees(seg, out float lv))
                    {
                        leftDeg = lv;
                    }
                }
                if (hasRight)
                {
                    int ri = lower.IndexOf("右眼", StringComparison.Ordinal);
                    if (ri < 0) ri = lower.IndexOf("右镜", StringComparison.Ordinal);
                    int li = lower.IndexOf("左眼", StringComparison.Ordinal);
                    if (li < 0) li = lower.IndexOf("左镜", StringComparison.Ordinal);
                    string seg = (li > ri) ? lower.Substring(ri, li - ri) : lower.Substring(ri);
                    if (TryExtractDiopterDegrees(seg, out float rv))
                    {
                        rightDeg = rv;
                    }
                }
                return leftDeg >= 0f || rightDeg >= 0f;
            }

            // 双眼同度数（如“双眼400度” / “近视350度”）
            if (TryExtractDiopterDegrees(lower, out float bothVal))
            {
                leftDeg = bothVal;
                rightDeg = bothVal;
                return true;
            }
            return false;
        }

        private static bool TryExtractDiopterDegrees(string segment, out float deg)
        {
            deg = -1f;
            if (string.IsNullOrEmpty(segment)) return false;

            if (ContainsAny(segment, "平光", "不近视", "归零"))
            {
                deg = 0f;
                return true;
            }

            Match dm = Regex.Match(segment, @"(\d{1,3}(?:\.\d+)?)");
            if (dm.Success && float.TryParse(dm.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float num))
            {
                // 若用户说 "-4.25" 或 "4.25D" (0 < num <= 7.0 且带小数点或 d) 则自动换算为 425°
                if (num > 0f && num <= 7.0f && (segment.Contains(".") || segment.Contains("d")))
                {
                    num *= 100f;
                }
                deg = Math.Min(700f, Math.Max(0f, num));
                return true;
            }

            if (segment.Contains("零度"))
            {
                deg = 0f;
                return true;
            }

            Match cm = Regex.Match(segment, @"([零一二两三四五六七八九百十]+)");
            if (cm.Success && TryParseChineseDiopterNumber(cm.Groups[1].Value, out float cnVal))
            {
                deg = Math.Min(700f, Math.Max(0f, cnVal));
                return true;
            }
            return false;
        }

        private static bool TryParseChineseDiopterNumber(string cn, out float value)
        {
            value = 0f;
            if (string.IsNullOrEmpty(cn)) return false;
            if (cn == "零") { value = 0f; return true; }

            int hundreds = 0;
            int tens = 0;
            int ones = 0;

            int baiIdx = cn.IndexOf('百');
            if (baiIdx >= 0)
            {
                hundreds = baiIdx > 0 ? ChineseDigitValue(cn[baiIdx - 1]) : 1;
                string rem = cn.Substring(baiIdx + 1);
                if (rem.Length == 1 && rem[0] != '零' && rem[0] != '十')
                {
                    // 口语习惯：“三百五” = 350 度，“二百二” = 220 度
                    tens = ChineseDigitValue(rem[0]);
                }
                else if (rem.Length > 0)
                {
                    int shiIdx = rem.IndexOf('十');
                    if (shiIdx >= 0)
                    {
                        tens = shiIdx > 0 && rem[shiIdx - 1] != '零' ? ChineseDigitValue(rem[shiIdx - 1]) : 1;
                        if (shiIdx + 1 < rem.Length) ones = ChineseDigitValue(rem[shiIdx + 1]);
                    }
                    else if (rem[0] == '零' && rem.Length >= 2)
                    {
                        ones = ChineseDigitValue(rem[1]);
                    }
                }
                value = hundreds * 100f + tens * 10f + ones;
                return value >= 0f;
            }

            int sIdx = cn.IndexOf('十');
            if (sIdx >= 0)
            {
                tens = sIdx > 0 ? ChineseDigitValue(cn[sIdx - 1]) : 1;
                if (sIdx + 1 < cn.Length) ones = ChineseDigitValue(cn[sIdx + 1]);
                value = tens * 10f + ones;
                return value > 0f;
            }

            return false;
        }

        private static int ChineseDigitValue(char c)
        {
            switch (c)
            {
                case '一': return 1;
                case '二':
                case '两': return 2;
                case '三': return 3;
                case '四': return 4;
                case '五': return 5;
                case '六': return 6;
                case '七': return 7;
                case '八': return 8;
                case '九': return 9;
                default: return 0;
            }
        }

        private static bool TryExtractFirstFloat(string text, out float value)
        {
            value = 0f;
            if (string.IsNullOrEmpty(text)) return false;
            Match m = Regex.Match(text, @"(\d+(?:\.\d+)?)");
            if (m.Success && float.TryParse(
                    m.Groups[1].Value,
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out float parsed))
            {
                value = parsed;
                return true;
            }
            return false;
        }

        private static bool ContainsAny(string haystack, params string[] needles)
        {
            for (int i = 0; i < needles.Length; i++)
            {
                if (haystack.Contains(needles[i])) return true;
            }
            return false;
        }

        private static bool EqualsAny(string value, params string[] candidates)
        {
            for (int i = 0; i < candidates.Length; i++)
            {
                if (string.Equals(value, candidates[i], StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
    }
}
