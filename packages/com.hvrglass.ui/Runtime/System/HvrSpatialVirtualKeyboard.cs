using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace HvrGlass.UI
{
    /// <summary>
    /// 轻量暗色磨砂玻璃 VR 虚拟软键盘 + 输入微条（vr-home 与 vr-player 共享）：
    /// - 点击输入框时默认先浮出「语音直填 + 展开软键盘」微条（不干扰桌前实体键盘），
    ///   勾选“自动弹软键盘”后适合 166g 纯躺看一键输入；
    /// - 暗色磨砂圆角键帽、上仰 16° 漂浮在巨幕下方（0 遮挡搜索框），原生支持空间鼠标、6DoF 双光束打字与蓝牙遥控器焦点导航；
    /// - 内置轻量离线中文拼音候选栏 + 英文 QWERTY + 123 数字符号层 + 顶部「语音直填」一键听写。
    /// </summary>
    public sealed class HvrSpatialVirtualKeyboard : MonoBehaviour
    {
        private static readonly string[] Row1Letters = { "Q", "W", "E", "R", "T", "Y", "U", "I", "O", "P" };
        private static readonly string[] Row2Letters = { "A", "S", "D", "F", "G", "H", "J", "K", "L" };
        private static readonly string[] Row3Letters = { "Z", "X", "C", "V", "B", "N", "M" };

        private static readonly string[] Row1Symbols = { "1", "2", "3", "4", "5", "6", "7", "8", "9", "0" };
        private static readonly string[] Row2Symbols = { "-", "/", ":", ";", "(", ")", ".", ",", "?" };
        private static readonly string[] Row3Symbols = { "_", "@", "#", "+", "=", "!", "'" };

        // High-frequency Chinese Pinyin lexicon for instant offline VR browsing/search
        private static readonly Dictionary<string, string[]> PinyinLexicon = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            { "a", new[] { "啊", "阿", "爱", "安" } },
            { "ai", new[] { "爱", "艾", "矮", "爱情", "AI" } },
            { "an", new[] { "安", "暗", "按", "安全" } },
            { "ba", new[] { "吧", "把", "八", "爸", "巴" } },
            { "bai", new[] { "白", "百", "拜", "白色" } },
            { "ban", new[] { "版", "半", "办", "班" } },
            { "bao", new[] { "包", "报", "宝", "爆", "保" } },
            { "bei", new[] { "北", "被", "倍", "北京", "悲" } },
            { "ben", new[] { "本", "笨", "本地" } },
            { "bi", new[] { "比", "必", "笔", "哔哩哔哩", "B站" } },
            { "bili", new[] { "哔哩哔哩", "B站", "比例" } },
            { "bing", new[] { "冰", "并", "兵", "冰岛" } },
            { "bo", new[] { "播", "波", "博", "播放" } },
            { "bu", new[] { "不", "部", "步", "布" } },
            { "cai", new[] { "才", "菜", "猜", "彩" } },
            { "chang", new[] { "长", "唱", "场", "常" } },
            { "chao", new[] { "超", "潮", "抄", "超级" } },
            { "che", new[] { "车", "撤", "彻底" } },
            { "cheng", new[] { "成", "城", "程", "称" } },
            { "chi", new[] { "吃", "池", "迟", "持续" } },
            { "chu", new[] { "出", "初", "处", "除" } },
            { "chuan", new[] { "穿", "传", "船", "穿越" } },
            { "chun", new[] { "春", "纯", "春天" } },
            { "ci", new[] { "次", "词", "此", "磁" } },
            { "da", new[] { "大", "打", "达", "大片", "大家" } },
            { "dai", new[] { "带", "代", "戴", "待" } },
            { "dan", new[] { "但", "单", "弹幕", "淡" } },
            { "dao", new[] { "到", "道", "导", "岛", "倒" } },
            { "de", new[] { "的", "得", "地", "德" } },
            { "deng", new[] { "等", "灯", "登" } },
            { "di", new[] { "第", "地", "低", "底", "地球" } },
            { "dian", new[] { "电", "点", "电影", "电视", "电脑" } },
            { "dianying", new[] { "电影", "电影解说", "点映" } },
            { "dong", new[] { "动", "东", "冬", "动漫", "动画" } },
            { "dongman", new[] { "动漫", "东满" } },
            { "dou", new[] { "都", "豆", "斗", "抖" } },
            { "du", new[] { "度", "读", "独", "都", "杜比" } },
            { "dui", new[] { "对", "队", "堆" } },
            { "duo", new[] { "多", "朵", "躲" } },
            { "er", new[] { "二", "而", "耳", "儿" } },
            { "fa", new[] { "发", "法", "罚", "发现" } },
            { "fan", new[] { "翻", "反", "凡", "凡人修仙传", "番剧" } },
            { "fang", new[] { "放", "方", "房", "防" } },
            { "fei", new[] { "飞", "非", "费", "非常" } },
            { "fen", new[] { "分", "粉", "份", "分钟" } },
            { "feng", new[] { "风", "封", "峰", "风景", "疯狂" } },
            { "fu", new[] { "服", "复", "副", "福", "负" } },
            { "gao", new[] { "高", "搞", "告", "高清", "搞笑" } },
            { "ge", new[] { "个", "歌", "格", "哥", "歌曲" } },
            { "gei", new[] { "给" } },
            { "gen", new[] { "跟", "根" } },
            { "geng", new[] { "更", "更新" } },
            { "gong", new[] { "工", "公", "功", "宫", "攻略" } },
            { "gu", new[] { "古", "故", "谷", "故事", "孤" } },
            { "guan", new[] { "关", "观", "管", "官", "观看" } },
            { "guang", new[] { "光", "广", "逛" } },
            { "gui", new[] { "归", "鬼", "贵", "规" } },
            { "guo", new[] { "国", "过", "果", "国产" } },
            { "hai", new[] { "海", "还", "孩", "海洋" } },
            { "han", new[] { "汉", "韩", "寒", "喊" } },
            { "hao", new[] { "好", "号", "豪", "好看" } },
            { "he", new[] { "和", "合", "河", "喝", "黑" } },
            { "hei", new[] { "黑", "黑神话", "黑暗" } },
            { "hen", new[] { "很", "狠", "痕" } },
            { "hong", new[] { "红", "宏", "洪" } },
            { "hou", new[] { "后", "候", "厚", "猴" } },
            { "hu", new[] { "湖", "护", "互", "虎", "呼" } },
            { "hua", new[] { "画", "花", "华", "话", "华为" } },
            { "huan", new[] { "换", "欢", "环", "幻", "还" } },
            { "huang", new[] { "黄", "皇", "荒", "慌" } },
            { "hui", new[] { "回", "会", "灰", "汇" } },
            { "huo", new[] { "火", "活", "或", "货" } },
            { "ji", new[] { "极", "机", "集", "级", "纪录片", "极光" } },
            { "jia", new[] { "家", "加", "假", "价" } },
            { "jian", new[] { "见", "间", "简", "建", "剪辑", "剑" } },
            { "jiang", new[] { "讲", "将", "江", "降" } },
            { "jiao", new[] { "教", "角", "交", "叫", "教程" } },
            { "jie", new[] { "解", "界", "节", "接", "解说", "街" } },
            { "jin", new[] { "进", "今", "近", "金", "紧" } },
            { "jing", new[] { "景", "精", "经", "京", "镜", "经典" } },
            { "jiu", new[] { "就", "九", "旧", "酒", "久" } },
            { "ju", new[] { "剧", "巨", "聚", "局", "距", "巨幕" } },
            { "jue", new[] { "绝", "觉", "决" } },
            { "jun", new[] { "军", "君", "均" } },
            { "kai", new[] { "开", "凯", "开始" } },
            { "kan", new[] { "看", "砍", "刊" } },
            { "ke", new[] { "科", "可", "课", "客", "科幻", "科技" } },
            { "kehuan", new[] { "科幻", "科幻电影" } },
            { "keji", new[] { "科技", "科技测评" } },
            { "kong", new[] { "空", "控", "恐", "空间" } },
            { "ku", new[] { "酷", "库", "苦", "哭" } },
            { "kuai", new[] { "快", "块", "快乐" } },
            { "lai", new[] { "来", "赖" } },
            { "lan", new[] { "蓝", "兰", "懒", "栏" } },
            { "lang", new[] { "浪", "狼", "朗" } },
            { "lao", new[] { "老", "劳", "牢" } },
            { "le", new[] { "了", "乐" } },
            { "lei", new[] { "类", "雷", "累", "泪" } },
            { "li", new[] { "里", "力", "立", "离", "历史", "立体" } },
            { "lian", new[] { "连", "联", "练", "脸" } },
            { "liang", new[] { "亮", "两", "量", "凉" } },
            { "liao", new[] { "聊", "了", "料" } },
            { "lin", new[] { "林", "临", "邻" } },
            { "ling", new[] { "灵", "零", "领", "令" } },
            { "liu", new[] { "流", "六", "留", "刘", "流浪地球" } },
            { "long", new[] { "龙", "隆", "笼" } },
            { "lu", new[] { "路", "录", "陆", "旅", "露" } },
            { "lv", new[] { "旅", "绿", "率", "旅游", "旅行" } },
            { "ma", new[] { "吗", "马", "码", "妈" } },
            { "mai", new[] { "买", "卖", "麦" } },
            { "man", new[] { "满", "慢", "漫", "漫画" } },
            { "mao", new[] { "猫", "毛", "冒", "帽" } },
            { "mei", new[] { "美", "没", "每", "妹", "美食", "美景" } },
            { "men", new[] { "们", "门" } },
            { "meng", new[] { "梦", "萌", "猛", "梦想" } },
            { "mi", new[] { "秘", "密", "迷", "米" } },
            { "mian", new[] { "面", "免", "眠" } },
            { "miao", new[] { "秒", "妙", "描", "喵" } },
            { "min", new[] { "民", "敏" } },
            { "ming", new[] { "明", "名", "命", "鸣" } },
            { "mo", new[] { "魔", "模", "末", "默", "电影" } },
            { "mu", new[] { "幕", "木", "目", "母", "牧" } },
            { "na", new[] { "那", "哪", "拿", "纳" } },
            { "nan", new[] { "南", "难", "男" } },
            { "ne", new[] { "呢", "哪" } },
            { "nei", new[] { "内", "内容" } },
            { "neng", new[] { "能", "能力" } },
            { "ni", new[] { "你", "逆", "尼", "你好" } },
            { "nian", new[] { "年", "念", "粘" } },
            { "nv", new[] { "女", "女神", "女团" } },
            { "ou", new[] { "欧", "偶", "欧洲" } },
            { "pai", new[] { "拍", "排", "派", "拍摄" } },
            { "pan", new[] { "盘", "判", "盼" } },
            { "pao", new[] { "跑", "泡", "炮" } },
            { "pei", new[] { "配", "陪", "培" } },
            { "peng", new[] { "朋", "碰", "棚", "朋友" } },
            { "pi", new[] { "皮", "批", "匹" } },
            { "pian", new[] { "片", "篇", "偏", "骗" } },
            { "piao", new[] { "票", "漂", "飘" } },
            { "pin", new[] { "频", "品", "拼" } },
            { "ping", new[] { "平", "评", "屏", "评测" } },
            { "po", new[] { "破", "坡", "婆" } },
            { "pu", new[] { "普", "谱", "铺" } },
            { "qi", new[] { "起", "奇", "期", "七", "气", "奇迹" } },
            { "qian", new[] { "前", "千", "钱", "浅", "潜" } },
            { "qiang", new[] { "强", "枪", "墙" } },
            { "qiao", new[] { "桥", "巧", "敲" } },
            { "qie", new[] { "切", "且" } },
            { "qin", new[] { "亲", "琴", "秦" } },
            { "qing", new[] { "清", "情", "请", "轻", "青", "清晰" } },
            { "qiu", new[] { "球", "秋", "求" } },
            { "qu", new[] { "去", "区", "曲", "趣", "取" } },
            { "quan", new[] { "全", "拳", "圈", "全景" } },
            { "quanjing", new[] { "全景", "全景视频" } },
            { "que", new[] { "却", "确", "缺" } },
            { "ran", new[] { "然", "燃", "染" } },
            { "rang", new[] { "让" } },
            { "re", new[] { "热", "热门", "热播" } },
            { "ren", new[] { "人", "认", "任", "忍", "人生" } },
            { "ri", new[] { "日", "日本", "日常", "日漫" } },
            { "rong", new[] { "容", "融", "荣" } },
            { "rou", new[] { "柔", "肉" } },
            { "ru", new[] { "如", "入", "儒" } },
            { "ruan", new[] { "软", "软件" } },
            { "rui", new[] { "锐", "瑞" } },
            { "sa", new[] { "撒", "萨" } },
            { "san", new[] { "三", "散", "三体" } },
            { "santi", new[] { "三体" } },
            { "se", new[] { "色", "涩" } },
            { "sha", new[] { "沙", "杀", "傻" } },
            { "shan", new[] { "山", "闪", "删", "善" } },
            { "shang", new[] { "上", "商", "伤", "赏" } },
            { "shao", new[] { "少", "烧", "哨", "少女" } },
            { "she", new[] { "设", "社", "射", "摄", "摄影" } },
            { "shen", new[] { "神", "深", "什", "身", "神话", "深度" } },
            { "sheng", new[] { "声", "生", "升", "省", "圣", "声音" } },
            { "shi", new[] { "是", "时", "视", "世", "十", "视频", "世界" } },
            { "shipin", new[] { "视频" } },
            { "shijie", new[] { "世界" } },
            { "shou", new[] { "手", "首", "收", "受", "兽" } },
            { "shu", new[] { "书", "数", "树", "舒", "输", "数码" } },
            { "shuang", new[] { "双", "爽", "霜" } },
            { "shui", new[] { "水", "睡", "谁", "税" } },
            { "shun", new[] { "顺", "瞬" } },
            { "shuo", new[] { "说", "硕" } },
            { "si", new[] { "四", "思", "死", "丝", "私" } },
            { "song", new[] { "送", "松", "宋", "颂" } },
            { "sou", new[] { "搜", "搜索" } },
            { "su", new[] { "速", "素", "苏", "宿" } },
            { "suan", new[] { "算", "酸" } },
            { "sui", new[] { "岁", "随", "碎", "虽" } },
            { "sun", new[] { "孙", "损" } },
            { "suo", new[] { "所", "锁", "缩" } },
            { "ta", new[] { "他", "她", "它", "塔", "踏" } },
            { "tai", new[] { "太", "台", "态", "泰", "太空" } },
            { "tan", new[] { "探", "谈", "弹", "坦", "探索" } },
            { "tang", new[] { "躺", "唐", "堂", "汤", "糖" } },
            { "tao", new[] { "套", "逃", "淘", "讨论" } },
            { "te", new[] { "特", "特效", "特别" } },
            { "teng", new[] { "腾", "疼" } },
            { "ti", new[] { "体", "提", "题", "替", "体验" } },
            { "tian", new[] { "天", "甜", "填", "田", "天空" } },
            { "tiao", new[] { "调", "条", "跳", "挑" } },
            { "tie", new[] { "铁", "贴" } },
            { "ting", new[] { "听", "停", "厅", "挺" } },
            { "tong", new[] { "同", "通", "统", "童", "瞳" } },
            { "tou", new[] { "头", "透", "投", "偷" } },
            { "tu", new[] { "图", "突", "土", "途", "兔" } },
            { "tuan", new[] { "团", "团结" } },
            { "tui", new[] { "推", "退", "腿", "推荐" } },
            { "tun", new[] { "吞", "屯" } },
            { "tuo", new[] { "脱", "拖", "托" } },
            { "wa", new[] { "哇", "挖", "瓦" } },
            { "wai", new[] { "外", "歪" } },
            { "wan", new[] { "玩", "万", "完", "晚", "湾" } },
            { "wang", new[] { "网", "王", "往", "忘", "望" } },
            { "wei", new[] { "为", "微", "位", "未", "唯", "未来", "唯美" } },
            { "wen", new[] { "文", "问", "温", "稳", "闻" } },
            { "wo", new[] { "我", "握", "卧", "窝" } },
            { "wu", new[] { "无", "五", "物", "舞", "武", "舞蹈", "物理" } },
            { "xi", new[] { "西", "喜", "戏", "系", "希", "吸", "夕" } },
            { "xia", new[] { "下", "夏", "侠", "吓", "霞" } },
            { "xian", new[] { "先", "现", "仙", "线", "显", "现场" } },
            { "xiang", new[] { "想", "向", "像", "响", "香", "相" } },
            { "xiao", new[] { "小", "笑", "校", "效", "消", "小艺" } },
            { "xie", new[] { "写", "些", "谢", "协", "鞋" } },
            { "xin", new[] { "新", "心", "信", "欣", "新闻" } },
            { "xing", new[] { "星", "行", "性", "兴", "形", "星际", "星空", "星际穿越" } },
            { "xingji", new[] { "星际", "星际穿越", "星际迷航" } },
            { "xiong", new[] { "雄", "熊", "兄" } },
            { "xiu", new[] { "修", "秀", "休", "修仙" } },
            { "xu", new[] { "虚", "需", "续", "序", "许" } },
            { "xuan", new[] { "选", "玄", "悬", "旋", "悬疑" } },
            { "xue", new[] { "学", "雪", "血", "学习" } },
            { "xun", new[] { "寻", "迅", "训", "巡" } },
            { "ya", new[] { "呀", "压", "亚", "雅" } },
            { "yan", new[] { "演", "眼", "研", "言", "颜", "严", "演唱会" } },
            { "yang", new[] { "阳", "样", "洋", "养", "央" } },
            { "yao", new[] { "要", "摇", "遥", "药", "邀" } },
            { "ye", new[] { "也", "夜", "野", "业", "叶", "页" } },
            { "yi", new[] { "一", "以", "已", "意", "艺", "异", "亿", "医" } },
            { "yin", new[] { "音", "影", "因", "引", "银", "音乐", "影视" } },
            { "yinyue", new[] { "音乐", "音乐会" } },
            { "ying", new[] { "影", "英", "应", "硬", "赢", "影院", "影视" } },
            { "yong", new[] { "用", "永", "勇", "拥" } },
            { "you", new[] { "有", "游", "又", "右", "优", "游戏", "油管" } },
            { "youxi", new[] { "游戏", "游戏实况" } },
            { "yu", new[] { "与", "于", "宇", "语", "雨", "鱼", "宇宙", "娱乐" } },
            { "yuzhou", new[] { "宇宙", "宇宙探索" } },
            { "yuan", new[] { "元", "原", "远", "院", "圆", "源", "原神" } },
            { "yue", new[] { "月", "越", "乐", "约", "阅", "月球" } },
            { "yun", new[] { "云", "运", "韵", "允" } },
            { "za", new[] { "杂", "砸", "咱" } },
            { "zai", new[] { "在", "再", "载", "灾" } },
            { "zan", new[] { "赞", "暂", "咱" } },
            { "zao", new[] { "早", "造", "噪" } },
            { "ze", new[] { "则", "责", "择" } },
            { "zen", new[] { "怎", "怎么" } },
            { "zeng", new[] { "增", "曾" } },
            { "zha", new[] { "炸", "扎", "查" } },
            { "zhai", new[] { "宅", "摘", "窄" } },
            { "zhan", new[] { "战", "展", "站", "占", "战争" } },
            { "zhang", new[] { "长", "张", "章", "掌", "涨" } },
            { "zhao", new[] { "找", "照", "招", "着", "朝" } },
            { "zhe", new[] { "这", "者", "折", "哲" } },
            { "zhen", new[] { "真", "震", "阵", "珍", "针", "真实" } },
            { "zheng", new[] { "正", "整", "争", "证", "政", "正片" } },
            { "zhi", new[] { "之", "知", "直", "只", "制", "质", "直播", "治愈" } },
            { "zhong", new[] { "中", "重", "终", "钟", "种", "中文", "中国" } },
            { "zhou", new[] { "周", "洲", "轴", "舟" } },
            { "zhu", new[] { "主", "注", "住", "助", "祝", "珠", "主播" } },
            { "zhuan", new[] { "转", "专", "传", "赚" } },
            { "zhuang", new[] { "装", "壮", "撞", "状" } },
            { "zhui", new[] { "追", "坠", "追剧" } },
            { "zhun", new[] { "准", "准备" } },
            { "zhuo", new[] { "桌", "捉", "着", "桌面" } },
            { "zi", new[] { "字", "自", "资", "子", "紫", "自然", "字幕" } },
            { "zong", new[] { "总", "综", "纵", "宗", "综艺" } },
            { "zou", new[] { "走", "奏" } },
            { "zu", new[] { "组", "足", "族", "租", "祖" } },
            { "zui", new[] { "最", "嘴", "醉", "罪", "最新" } },
            { "zun", new[] { "尊", "遵" } },
            { "zuo", new[] { "做", "作", "左", "坐", "座", "作品" } }
        };

        private const int CandidateSlotCount = 5;

        private GameObject _microBarCanvasGo;
        private HvrCanvasFader _microBarFader;
        private GameObject _keyboardCanvasGo;
        private HvrCanvasFader _keyboardFader;

        private Text _pinyinPreviewText;
        private HvrGlassTheme.GlassButtonRefs _btnLangToggle;
        private HvrGlassTheme.GlassButtonRefs _btnSymToggle;
        private readonly List<HvrGlassTheme.GlassButtonRefs> _candidateButtons = new List<HvrGlassTheme.GlassButtonRefs>(CandidateSlotCount);
        private readonly string[] _activeCandidates = new string[CandidateSlotCount];
        private readonly List<HvrGlassTheme.GlassButtonRefs> _row1Buttons = new List<HvrGlassTheme.GlassButtonRefs>(10);
        private readonly List<HvrGlassTheme.GlassButtonRefs> _row2Buttons = new List<HvrGlassTheme.GlassButtonRefs>(9);
        private readonly List<HvrGlassTheme.GlassButtonRefs> _row3Buttons = new List<HvrGlassTheme.GlassButtonRefs>(7);

        private bool _chinesePinyinMode = true;
        private bool _symbolLayer;
        private string _pinyinBuffer = string.Empty;
        private bool _isKeyboardOpen;
        private bool _isMicroBarOpen;

        public bool IsKeyboardOpen => _isKeyboardOpen;
        public bool IsMicroBarOpen => _isMicroBarOpen;

        public event Action<string> OnCommitText;
        public event Action OnBackspace;
        public event Action OnClearAll;
        public event Action OnSubmitEnter;
        public event Action OnVoiceDictateRequested;
        public event Action OnKeyboardVisibilityChanged;

        public static HvrSpatialVirtualKeyboard Create(Transform parent, Vector3 localPos, float worldScale = 0.00126f)
        {
            var hostGo = new GameObject("HvrSpatialVirtualKeyboardHost");
            hostGo.transform.SetParent(parent, false);
            hostGo.transform.localPosition = localPos;
            hostGo.transform.localRotation = Quaternion.identity;

            var kb = hostGo.AddComponent<HvrSpatialVirtualKeyboard>();
            kb.BuildMicroBar(worldScale);
            kb.BuildFullKeyboard(worldScale);
            kb.HideAll(immediate: true);
            return kb;
        }

        public static string[] LookupPinyinCandidates(string pinyin)
        {
            if (string.IsNullOrWhiteSpace(pinyin)) return Array.Empty<string>();
            string key = pinyin.Trim().ToLowerInvariant();
            if (PinyinLexicon.TryGetValue(key, out string[] exact))
            {
                return exact;
            }

            // Prefix fallback (e.g., typing "xingj" suggests "星际", "星际穿越")
            var matches = new List<string>(CandidateSlotCount);
            foreach (var kv in PinyinLexicon)
            {
                if (kv.Key.StartsWith(key, StringComparison.OrdinalIgnoreCase))
                {
                    for (int i = 0; i < kv.Value.Length && matches.Count < CandidateSlotCount; i++)
                    {
                        if (!matches.Contains(kv.Value[i])) matches.Add(kv.Value[i]);
                    }
                    if (matches.Count >= CandidateSlotCount) break;
                }
            }
            return matches.ToArray();
        }

        public void ShowMicroBar()
        {
            if (_isKeyboardOpen) return;
            _isMicroBarOpen = true;
            _microBarFader?.SetVisible(true);
        }

        public void ShowKeyboard()
        {
            _isMicroBarOpen = false;
            _microBarFader?.SetVisible(false);
            _isKeyboardOpen = true;
            _pinyinBuffer = string.Empty;
            RefreshCandidates();
            _keyboardFader?.SetVisible(true);
            OnKeyboardVisibilityChanged?.Invoke();
        }

        public void HideAll(bool immediate = false)
        {
            bool wasOpen = _isKeyboardOpen;
            _isMicroBarOpen = false;
            _isKeyboardOpen = false;
            _pinyinBuffer = string.Empty;
            _microBarFader?.SetVisible(false, immediate);
            _keyboardFader?.SetVisible(false, immediate);
            if (wasOpen) OnKeyboardVisibilityChanged?.Invoke();
        }

        public void ToggleKeyboard()
        {
            if (_isKeyboardOpen) HideAll();
            else ShowKeyboard();
        }

        private void BuildMicroBar(float worldScale)
        {
            _microBarCanvasGo = new GameObject("InputMicroBarCanvas");
            _microBarCanvasGo.transform.SetParent(transform, false);
            _microBarCanvasGo.transform.localPosition = new Vector3(0f, 0.08f, -0.04f);
            _microBarCanvasGo.transform.localRotation = Quaternion.Euler(-12f, 0f, 0f);

            var canvas = _microBarCanvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = 45;
            var scaler = _microBarCanvasGo.AddComponent<CanvasScaler>();
            scaler.dynamicPixelsPerUnit = 4.0f;
            _microBarCanvasGo.AddComponent<GraphicRaycaster>();
            _microBarCanvasGo.AddComponent<HvrWorldCanvasPointerBridge>();

            var rt = _microBarCanvasGo.GetComponent<RectTransform>();
            rt.sizeDelta = new Vector2(416f, 58f);
            rt.localScale = Vector3.one * worldScale;
            _microBarFader = _microBarCanvasGo.AddComponent<HvrCanvasFader>();
            _microBarFader.EnsureInit(rt, disableWhenHidden: true);

            RectTransform card = HvrGlassTheme.CreateGlassPanel(rt, "MicroBarBg", Vector2.zero, new Vector2(416f, 58f), 29f);

            var btnVoice = HvrGlassTheme.CreateButton(
                card, "BtnMicroVoice", "语音直填", HvrIconKind.Mic,
                new Vector2(-108f, 0f), new Vector2(168f, 42f), 17,
                () => OnVoiceDictateRequested?.Invoke(),
                HvrButtonStyle.AccentPill);
            btnVoice.SetIconColor(HvrGlassTheme.StatusEmerald);

            HvrGlassTheme.CreateButton(
                card, "BtnMicroExpandKb", "展开软键盘", HvrIconKind.Keyboard,
                new Vector2(68f, 0f), new Vector2(158f, 42f), 17,
                ShowKeyboard,
                HvrButtonStyle.FilledPill);

            HvrGlassTheme.CreateButton(
                card, "BtnMicroClose", string.Empty, HvrIconKind.Close,
                new Vector2(174f, 0f), new Vector2(38f, 38f), 16,
                () => HideAll(),
                HvrButtonStyle.Borderless);
        }

        private void BuildFullKeyboard(float worldScale)
        {
            _keyboardCanvasGo = new GameObject("FrostedVirtualKeyboardCanvas");
            _keyboardCanvasGo.transform.SetParent(transform, false);
            _keyboardCanvasGo.transform.localPosition = new Vector3(0f, -0.04f, -0.10f);
            _keyboardCanvasGo.transform.localRotation = Quaternion.Euler(-18f, 0f, 0f);

            var canvas = _keyboardCanvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = 48;
            var scaler = _keyboardCanvasGo.AddComponent<CanvasScaler>();
            scaler.dynamicPixelsPerUnit = 4.0f;
            _keyboardCanvasGo.AddComponent<GraphicRaycaster>();
            _keyboardCanvasGo.AddComponent<HvrWorldCanvasPointerBridge>();

            var rt = _keyboardCanvasGo.GetComponent<RectTransform>();
            rt.sizeDelta = new Vector2(784f, 326f);
            rt.localScale = Vector3.one * worldScale;
            _keyboardFader = _keyboardCanvasGo.AddComponent<HvrCanvasFader>();
            _keyboardFader.EnsureInit(rt, disableWhenHidden: true);

            RectTransform deck = HvrGlassTheme.CreateGlassPanel(rt, "KeyboardGlassDeck", Vector2.zero, new Vector2(784f, 326f), 24f);

            // Top Candidate & Voice Dictation Bar (Y = +126)
            var btnVoice = HvrGlassTheme.CreateButton(
                deck, "BtnKbVoice", "语音直填", HvrIconKind.Mic,
                new Vector2(-304f, 126f), new Vector2(138f, 42f), 17,
                () => OnVoiceDictateRequested?.Invoke(),
                HvrButtonStyle.AccentPill);
            btnVoice.SetIconColor(HvrGlassTheme.StatusEmerald);

            _pinyinPreviewText = HvrGlassTheme.CreateLabel(
                deck, "PinyinPreview", string.Empty,
                new Vector2(-190f, 126f), new Vector2(78f, 36f), 17,
                TextAnchor.MiddleCenter, HvrGlassTheme.AccentSoftText, FontStyle.Bold);

            for (int i = 0; i < CandidateSlotCount; i++)
            {
                int slot = i;
                var candBtn = HvrGlassTheme.CreateButton(
                    deck, $"Cand_{i}", string.Empty, HvrIconKind.None,
                    new Vector2(-102f + i * 78f, 126f), new Vector2(72f, 38f), 16,
                    () => CommitCandidate(slot),
                    HvrButtonStyle.FilledPill);
                candBtn.Root.SetActive(false);
                _candidateButtons.Add(candBtn);
            }

            HvrGlassTheme.CreateButton(deck, "BtnKbClear", "清空", HvrIconKind.None, new Vector2(284f, 126f), new Vector2(68f, 38f), 16, HandleClearClicked, HvrButtonStyle.Borderless);
            HvrGlassTheme.CreateButton(deck, "BtnKbHide", string.Empty, HvrIconKind.Close, new Vector2(348f, 126f), new Vector2(40f, 38f), 16, () => HideAll(), HvrButtonStyle.Borderless);

            HvrGlassTheme.CreateDivider(deck, "KbTopDivider", new Vector2(0f, 96f), new Vector2(744f, 1f));

            // Row 1 (10 keys, Y = +64)
            _row1Buttons.Clear();
            for (int i = 0; i < 10; i++)
            {
                int idx = i;
                var b = HvrGlassTheme.CreateButton(
                    deck, $"R1_{i}", Row1Letters[i], HvrIconKind.None,
                    new Vector2(-328.5f + i * 73f, 64f), new Vector2(65f, 48f), 20,
                    () => HandleKeyPressed(_symbolLayer ? Row1Symbols[idx] : Row1Letters[idx]),
                    HvrButtonStyle.FilledPill);
                _row1Buttons.Add(b);
            }

            // Row 2 (9 keys, Y = +8)
            _row2Buttons.Clear();
            for (int i = 0; i < 9; i++)
            {
                int idx = i;
                var b = HvrGlassTheme.CreateButton(
                    deck, $"R2_{i}", Row2Letters[i], HvrIconKind.None,
                    new Vector2(-292f + i * 73f, 8f), new Vector2(65f, 48f), 20,
                    () => HandleKeyPressed(_symbolLayer ? Row2Symbols[idx] : Row2Letters[idx]),
                    HvrButtonStyle.FilledPill);
                _row2Buttons.Add(b);
            }

            // Row 3 (Lang toggle + 7 keys + Backspace, Y = -48)
            _btnLangToggle = HvrGlassTheme.CreateButton(
                deck, "BtnKbLang", "中/英", HvrIconKind.None,
                new Vector2(-316f, -48f), new Vector2(92f, 48f), 17,
                ToggleChineseMode,
                HvrButtonStyle.FilledPill);
            _btnLangToggle.SetSelected(_chinesePinyinMode);

            _row3Buttons.Clear();
            for (int i = 0; i < 7; i++)
            {
                int idx = i;
                var b = HvrGlassTheme.CreateButton(
                    deck, $"R3_{i}", Row3Letters[i], HvrIconKind.None,
                    new Vector2(-220f + i * 73f, -48f), new Vector2(65f, 48f), 20,
                    () => HandleKeyPressed(_symbolLayer ? Row3Symbols[idx] : Row3Letters[idx]),
                    HvrButtonStyle.FilledPill);
                _row3Buttons.Add(b);
            }

            HvrGlassTheme.CreateButton(
                deck, "BtnKbBack", "退格", HvrIconKind.Back,
                new Vector2(312f, -48f), new Vector2(104f, 48f), 17,
                HandleBackspaceClicked,
                HvrButtonStyle.FilledPill);

            // Row 4 (123 + Space + Search/Enter, Y = -108)
            _btnSymToggle = HvrGlassTheme.CreateButton(
                deck, "BtnKbSym", "123", HvrIconKind.None,
                new Vector2(-304f, -108f), new Vector2(114f, 48f), 18,
                ToggleSymbolLayer,
                HvrButtonStyle.FilledPill);

            HvrGlassTheme.CreateButton(
                deck, "BtnKbSpace", "空格", HvrIconKind.None,
                new Vector2(-12f, -108f), new Vector2(442f, 48f), 17,
                HandleSpaceClicked,
                HvrButtonStyle.FilledPill);

            HvrGlassTheme.CreateButton(
                deck, "BtnKbEnter", "搜索", HvrIconKind.Search,
                new Vector2(296f, -108f), new Vector2(132f, 48f), 18,
                HandleEnterClicked,
                HvrButtonStyle.AccentPill);
        }

        private void HandleKeyPressed(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            if (_chinesePinyinMode && !_symbolLayer && key.Length == 1 && char.IsLetter(key[0]))
            {
                _pinyinBuffer += char.ToLowerInvariant(key[0]);
                if (_pinyinBuffer.Length > 14) _pinyinBuffer = _pinyinBuffer.Substring(0, 14);
                RefreshCandidates();
                return;
            }

            CommitRawText(key.ToLowerInvariant());
        }

        private void HandleSpaceClicked()
        {
            if (!string.IsNullOrEmpty(_pinyinBuffer))
            {
                if (!string.IsNullOrEmpty(_activeCandidates[0]))
                {
                    CommitCandidate(0);
                }
                else
                {
                    CommitRawText(_pinyinBuffer);
                    _pinyinBuffer = string.Empty;
                    RefreshCandidates();
                }
                return;
            }
            CommitRawText(" ");
        }

        private void HandleBackspaceClicked()
        {
            if (!string.IsNullOrEmpty(_pinyinBuffer))
            {
                _pinyinBuffer = _pinyinBuffer.Substring(0, _pinyinBuffer.Length - 1);
                RefreshCandidates();
                return;
            }
            OnBackspace?.Invoke();
        }

        private void HandleClearClicked()
        {
            _pinyinBuffer = string.Empty;
            RefreshCandidates();
            OnClearAll?.Invoke();
        }

        private void HandleEnterClicked()
        {
            if (!string.IsNullOrEmpty(_pinyinBuffer))
            {
                string commit = !string.IsNullOrEmpty(_activeCandidates[0]) ? _activeCandidates[0] : _pinyinBuffer;
                _pinyinBuffer = string.Empty;
                RefreshCandidates();
                CommitRawText(commit);
            }
            OnSubmitEnter?.Invoke();
        }

        private void ToggleChineseMode()
        {
            if (!string.IsNullOrEmpty(_pinyinBuffer))
            {
                CommitRawText(_pinyinBuffer);
                _pinyinBuffer = string.Empty;
            }
            _chinesePinyinMode = !_chinesePinyinMode;
            _btnLangToggle?.SetSelected(_chinesePinyinMode);
            _btnLangToggle?.SetLabel(_chinesePinyinMode ? "中 / 英" : "EN");
            RefreshCandidates();
        }

        private void ToggleSymbolLayer()
        {
            _symbolLayer = !_symbolLayer;
            _btnSymToggle?.SetSelected(_symbolLayer);
            _btnSymToggle?.SetLabel(_symbolLayer ? "ABC" : "123");

            for (int i = 0; i < _row1Buttons.Count; i++) _row1Buttons[i].SetLabel(_symbolLayer ? Row1Symbols[i] : Row1Letters[i]);
            for (int i = 0; i < _row2Buttons.Count; i++) _row2Buttons[i].SetLabel(_symbolLayer ? Row2Symbols[i] : Row2Letters[i]);
            for (int i = 0; i < _row3Buttons.Count; i++) _row3Buttons[i].SetLabel(_symbolLayer ? Row3Symbols[i] : Row3Letters[i]);
        }

        private void CommitCandidate(int slot)
        {
            if (slot < 0 || slot >= CandidateSlotCount) return;
            string word = _activeCandidates[slot];
            if (string.IsNullOrEmpty(word)) return;
            _pinyinBuffer = string.Empty;
            RefreshCandidates();
            CommitRawText(word);
        }

        private void CommitRawText(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            OnCommitText?.Invoke(text);
        }

        private void RefreshCandidates()
        {
            if (_pinyinPreviewText != null)
            {
                _pinyinPreviewText.text = string.IsNullOrEmpty(_pinyinBuffer)
                    ? (_chinesePinyinMode ? "拼音" : "EN")
                    : _pinyinBuffer;
            }

            string[] found = string.IsNullOrEmpty(_pinyinBuffer)
                ? new[] { "4K", "VR180", "电影", "动漫", "纪录片" }
                : LookupPinyinCandidates(_pinyinBuffer);

            for (int i = 0; i < CandidateSlotCount; i++)
            {
                string val = i < found.Length ? found[i] : string.Empty;
                _activeCandidates[i] = val;
                if (i < _candidateButtons.Count)
                {
                    _candidateButtons[i].Root.SetActive(!string.IsNullOrEmpty(val));
                    _candidateButtons[i].SetLabel(val);
                }
            }
        }
    }
}
