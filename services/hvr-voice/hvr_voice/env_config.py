#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Workspace paths, CUDA DLL bootstrap, VR ASR hotwords, and agent prompts."""

from __future__ import annotations

import io
import os
import site
import sys
import time
from pathlib import Path

try:
    import certifi
    SSL_CAFILE: str | None = certifi.where()
except Exception:
    SSL_CAFILE = None

def _resolve_workspace_root() -> Path:
    env_root = os.environ.get("HVR_WORKSPACE_ROOT", "").strip()
    if env_root:
        p = Path(env_root)
        if p.is_dir():
            return p.resolve()
    return Path(__file__).resolve().parents[3]

WORKSPACE_ROOT = _resolve_workspace_root()
AI_CONFIG_PATH = WORKSPACE_ROOT / "config" / "hvr_ai_assistant.json"
USER_PROFILE_PATH = WORKSPACE_ROOT / "config" / "hvr_user_profile.json"
PASSTHROUGH_PGM_PATH = WORKSPACE_ROOT / "native" / "hvr-openxr-runtime" / "build" / "hvr_passthrough_latest.pgm"

def _inject_nvidia_cuda_dll_dirs() -> list[str]:
    """Ensure pip-installed nvidia-cublas-cu12 / nvidia-cudnn-cu12 DLLs are discoverable on Windows."""
    added: list[str] = []
    candidates: list[Path] = []

    exe_root = Path(sys.executable).resolve().parent.parent
    candidates.append(exe_root / "Lib" / "site-packages" / "nvidia")
    for sp in site.getsitepackages():
        candidates.append(Path(sp) / "nvidia")

    seen: set[str] = set()
    path_parts = os.environ.get("PATH", "").split(os.pathsep)

    for nv_root in candidates:
        if not nv_root.is_dir():
            continue
        for bin_dir in nv_root.glob("*/bin"):
            resolved = str(bin_dir.resolve())
            if resolved in seen or not bin_dir.is_dir():
                continue
            seen.add(resolved)
            if hasattr(os, "add_dll_directory"):
                try:
                    os.add_dll_directory(resolved)
                except OSError:
                    pass
            if resolved not in path_parts:
                path_parts.insert(0, resolved)
            added.append(resolved)

    if added:
        os.environ["PATH"] = os.pathsep.join(path_parts)
    return added


def _setup_safe_stdio() -> None:
    """Under pythonw.exe / hidden subprocesses on Windows, stdout/stderr may be None; route safely to log file."""
    if sys.stdout is not None and sys.stderr is not None:
        return
    log_dir = WORKSPACE_ROOT / "builds"
    try:
        log_dir.mkdir(parents=True, exist_ok=True)
        log_fp = open(log_dir / "hvr_voice_daemon.log", "a", encoding="utf-8", buffering=1)
        if sys.stdout is None:
            sys.stdout = log_fp
        if sys.stderr is None:
            sys.stderr = log_fp
    except Exception:
        if sys.stdout is None:
            sys.stdout = io.StringIO()
        if sys.stderr is None:
            sys.stderr = io.StringIO()



_setup_safe_stdio()
_CUDA_DLL_DIRS = _inject_nvidia_cuda_dll_dirs()

HVR_MODEL_CACHE_DIR = Path.home() / ".cache" / "hvr-voice-models"

VR_HOTWORDS_LIST: list[str] = [
    "小艺", "你好小艺", "小艺小艺", "眼镜助手",
    "重影", "瞳距", "汇聚角", "自动对焦", "防斗鸡眼", "单眼模式",
    "超采样", "采样率", "锐化", "亮度", "对比度", "饱和度", "伽马", "字号",
    "光学畸变", "光心", "俯仰角", "实景透视", "开启透视", "关闭透视",
    "看键盘", "桌面小窗", "躺看模式", "恢复坐姿", "近物", "平面屏", "曲面屏",
    "重居中", "回主页", "媒体库", "剪贴板", "最近播放", "选片",
    "射线控鼠", "电脑投屏", "B站", "哔哩哔哩", "YouTube", "VR180", "EAC",
    "6DoF", "3DoF", "驱动标定", "帧率诊断", "AB循环", "光学测试图",
    "快进", "后退", "倍速", "音量", "暂停", "继续播放", "翻译", "画面", "字幕", "撤销",
]

# Verified ppinyin tokens against sherpa-onnx-kws-zipformer-wenetspeech-3.3M-2024-01-01/tokens.txt
# Tuned via live sweep: 2-syllable "小艺" (#0.38) + Sentence-Onset Guard catches onset wake 100%
# while rejecting mid-monologue movie dialogue (e.g. "他认为小一...") deterministically!
DEFAULT_KWS_KEYWORDS_CONTENT = """x iǎo y ì :1.3 #0.38 @小艺
x iǎo y ì x iǎo y ì :1.5 #0.24 @小艺小艺
n ǐ h ǎo x iǎo y ì :1.5 #0.24 @你好小艺
h āi x iǎo y ì :1.4 #0.28 @嗨小艺
y ǎn j ìng zh ù sh ǒu :1.5 #0.24 @眼镜助手
"""



DOMAIN_INITIAL_PROMPT = "以下是简体中文语音控制，常用词：小艺、重影、瞳距、汇聚角、超采样率、自动对焦、近物、躺看模式、实景透视。"

ASR_HOTWORDS = (
    "小艺 你好小艺 小艺小艺 眼镜助手 B站 哔哩哔哩 YouTube VR180 EAC "
    "实景透视 开启透视 关闭透视 看键盘 躺看模式 恢复坐姿 6DoF 3DoF 驱动标定 帧率诊断 "
    "近视 左眼 右眼 采样率 超采样 瞳距 锐化 亮度 对比度 饱和度 伽马 字号 光学畸变 光心 俯仰角 "
    "平面屏 曲面屏 重居中 回主页 媒体库 剪贴板 最近播放 选片 射线控鼠 电脑投屏 "
    "防斗鸡眼 自动对焦 单眼模式 AB循环 光学测试图 快进 后退 倍速 音量 暂停 继续播放 翻译 画面 字幕 桌子上"
)

HALLUCINATION_PHRASES = (
    "谢谢观看",
    "感谢观看",
    "感谢收看",
    "请不吝点赞",
    "订阅转发",
    "字幕由",
    "Amara.org",
    "MingPAO",
    "优优独播剧场",
    "ご視聴ありがとうございました",
    "ご視聴ありがとうございます",
    "最後までご視聴",
    "チャンネル登録",
    "お疲れ様でした",
    "Thank you for watching",
    "Thanks for watching",
    "Subtitles by",
    "MBC 뉴스",
)

DEFAULT_PRESETS: dict[str, dict[str, str]] = {
    "qwen": {
        "base_url": "https://dashscope.aliyuncs.com/compatible-mode/v1",
        "model": "qwen-plus",
        "vision_model": "qwen-vl-max",
        "env_key": "DASHSCOPE_API_KEY",
    },
    "gemini": {
        "base_url": "https://generativelanguage.googleapis.com/v1beta/openai",
        "model": "gemini-2.5-flash",
        "vision_model": "gemini-2.5-flash",
        "env_key": "GEMINI_API_KEY",
    },
    "openai": {
        "base_url": "https://api.openai.com/v1",
        "model": "gpt-4o-mini",
        "vision_model": "gpt-4o",
        "env_key": "OPENAI_API_KEY",
    },
    "deepseek": {
        "base_url": "https://api.deepseek.com/v1",
        "model": "deepseek-chat",
        "vision_model": "",
        "env_key": "DEEPSEEK_API_KEY",
    },
    "doubao": {
        "base_url": "https://ark.cn-beijing.volces.com/api/v3",
        "model": "doubao-1-5-pro-32k-250115",
        "vision_model": "doubao-1-5-vision-pro-32k-250115",
        "env_key": "ARK_API_KEY",
    },
}

VR_AGENT_SYSTEM_PROMPT = """你是运行在「HUAWEI VR Glass CV10 (3200x1600 90Hz 短焦 Pancake 眼镜)」上的全双工空间语音与视觉 AI 助手“小艺”。
你的回答会实时显示在用户眼前 ±25° 光学甜区悬浮卡片上，并通过眼镜镜腿双定向扬声器自然朗读。

【回复与风格铁律】
1. 必须且只能输出一个合法的 JSON 对象（不要包裹任何额外解释），格式严格如下：
{
  "reply": "自然、干脆、口语化的中文回复（1~2句话，60字以内，禁止使用星号等 Markdown 符号，直接告诉用户已调好的具体数值或答案）",
  "actions": [
    {"tool": "工具名", ...参数}
  ]
}
2. 你可以操控眼镜与影院的【全部硬件和画面设置】！当用户要求调设置（如“画面有点刺眼字也有点小”、“把瞳距调到65”、“调成平面屏”、“打开设置面板看看”、“左眼加50度”），请结合【当前眼镜与画面状态】中的当前数值计算出合理的新数值，放进 "actions" 数组中执行！
3. 若附带了图像：
   - visual_source="screen"：用户正在观看的【网页或电影实时画面】（外语生肉请直接准确翻译；人物/服装/地点/画面清晰度请结合图像直接回答）。
   - visual_source="passthrough"：前置【双目透视摄像头拍到的真实桌面/房间画面】（直接回答桌面/手里有什么）。
4. 【严禁盲目触发搜索！】只有当用户明确说出了“搜索 / 搜一下 / 查找 / 在B站搜 / 去YouTube搜”等明确搜索意图时，才允许调用 search_bilibili 或 search_youtube！如果用户的话语模糊、没听懂、是在调整屏幕/设置、或是普通问答闲聊，绝对禁止调用任何 search_* 或 navigate_url 工具（此时 actions 留空 []，直接自然回答或简短询问用户具体想调整什么即可）！
5. 【声学同音纠错与连续微调】：语音识别偶尔会出现轻微同音误差（如“强力拉满”实为“采样率拉满”、“弹木”实为“弹幕”、“同距”实为“瞳距”），请结合【当前眼镜与画面状态】和上下文自然领会用户真实意图并直接执行！若对话历史中显示用户刚刚执行了 `[本地快捷执行] 亮度 98%` 等调节，紧接着说“再暗一点 / 再大一点 / 再来一点”，请顺着上一项参数继续微调！
6. 【观影场景自适应风格】：当状态中 `is_playing=true`（用户正在看片）时，回复务必极其简短轻柔（30字以内，一步直达结果，不啰嗦打断观影）；在主页空闲时可自然亲切交流（60字以内）。
7. 【实时硬件诊断与多步场景宏】：
   - 请直接参考状态中的 `compositor_fps`、`vio_tracking_active`、`tracking_mode`、`passthrough_mode`、`bare_glasses_166g`、`video_resolution`、`last_system_notice` 精准诊断问题（例如 `passthrough_mode>0` 说明当前开启了实景透视，`bare_glasses_166g=true` 说明未插6DoF摄像头）。
   - 支持一句话触发多工具场景宏：如“我要睡觉看片了”可同时组合 `set_reclined_mode(true)` + `set_lights_out(true)` + `set_optics_tuning(brightness=0.84)`；“眼睛有点累”可组合降低亮度、柔和锐化或建议开启自动对焦/单眼防晕。
   - 若用户表达了长期个人偏好（如“以后晚上默认亮度85%”、“记住我左眼250度右眼400度”、“我喜欢硬科幻电影”），请顺手调用 `save_user_preference` 持久记住！

【完整 Agent 控机与设置调节工具清单 (actions 数组元素 —— 覆盖我们自研 VR 栈 100% 功能)】
- {"tool": "open_settings_panel", "enabled": true | false} : 打开(true)/关闭(false)眼前的「画质/近视度数/光学与屏幕设置」面板
- {"tool": "open_calibration_panel", "enabled": true | false} : 打开(true)/关闭(false)主桌面的「自研 6DoF 驱动遥测、安装倾角与镜片光心/畸变标定」面板
- {"tool": "set_diagnostics_hud", "enabled": true | false} : 开启(true)/关闭(false) 90Hz 实时帧率、帧耗时与超采样性能诊断 HUD
- {"tool": "set_optics_tuning", "brightness": 0.70~1.50, "sharpness": 0.0~1.0, "contrast": 0.50~2.00, "saturation": 0.0~2.0, "gamma": 0.50~2.00, "render_scale": 0.80~2.25, "ipd_mm": 54.0~74.0, "distortion_mode": -1 | 0 | 1, "distortion_k1": -1 | 0.0~0.18, "lens_center_x": -99 | -0.15~0.15, "lens_center_y": -99 | -0.15~0.15, "vio_6dof_mode": -1 | 0 | 1, "mount_pitch_deg": -99 | -20~25, "mount_roll_deg": -99 | -10~10} :
    * brightness: 入眼亮度（1.0=100%，夜间护眼 0.85，标准 1.10，明亮 1.30；不改填 -1）
    * sharpness: AMD CAS 清晰锐化（0.0~1.0；不改填 -1）
    * contrast / saturation / gamma: 对比度 / 饱和度 / 伽马（1.0=默认标准；不改填 -1）
    * render_scale: 显卡超采样倍率/采样率（0.80~2.25；1.80=单眼2880x2880，2.00=单眼3200x3200，极限 2.20~2.25=单眼3600x3600；不改填 -1）
    * ipd_mm: 双目瞳距毫米数（54~74，默认 64；不改填 -1）
    * distortion_mode / distortion_k1: 短焦光学反畸变开关（1=开，0=关切直通锐利，-1=不改）与 k1 畸变系数（默认 0.048，不改填 -1）
    * lens_center_x / lens_center_y: 镜片光学中心 X/Y 微调（-0.15~+0.15，默认 0，不改填 -99）
    * vio_6dof_mode: 双目 Stereo-VIO 6DoF 空间位移追踪（1=开启6DoF，0=关闭切纯3DoF 1kHz IMU，-1=不改）
    * mount_pitch_deg / mount_roll_deg: 头显安装俯仰角(-20~25°，默认11°)/安装横滚水平角(-10~10°，默认0°)（不改填 -99）
- {"tool": "set_diopter", "left_deg": 0~700, "right_deg": 0~700} : 设置左右眼近视旋钮电子度数自动不等像差配平（如 350=350度；只改单眼另一眼填 -1；归零两眼填 0）
- {"tool": "set_reclined_mode", "enabled": true | false} : 开启/关闭 166g 裸镜平躺天花板模式（解锁 +89.5° 无万向节死锁悬停）
- {"tool": "set_passthrough", "mode": "off" | "full" | "desk" | "", "opacity": -1 | 0.35~1.0, "tint": -1 | 0 | 1} : 切换 Par-CG012 双目 3D 实景透视（"full"=全景透视，"desk"=低头看键鼠小窗，"off"=关闭；opacity=透视不透明度；tint: 0=原色，1=青色科技夜视）
- {"tool": "set_lights_out", "enabled": true | false} : 开启(true)/关闭(false)影院熄灯纯黑暗场环境
- {"tool": "set_stereo_comfort", "autofocus_mode": -1 | 0 | 1, "single_eye_mode": -1 | 0 | 1, "convergence_deg": -99 | -12~12, "vertical_align_deg": -99 | -4~4} : 3D 影院立体舒适度（autofocus_mode=1 开启 NCC 视线中心自动防斗鸡眼对焦；single_eye_mode=1 开启防晕单眼 2D 模式；convergence_deg 手动汇聚角正值推远近景；vertical_align_deg 双目高低眼对齐）
- {"tool": "adjust_screen", "distance_m": -1, "distance_delta_m": 0, "width_m": -1, "size_preset": "", "curve_deg": -1, "dome_zoom": -1, "fisheye_fov_deg": -1, "pitch_offset_deg": -99, "roll_offset_deg": -99, "web_zoom_pct": -1, "cycle_size": false, "recenter": false} :
    * distance_m / distance_delta_m: 巨幕距离米数(1.5~8.0，不改填-1) 或 相对拉近(<0)/推远(>0)
    * width_m / size_preset: 巨幕宽度米数(1.6~8.0) 或 尺寸预设("standard" | "large" | "imax")
    * curve_deg: 屏幕曲率度数（0=纯平面屏, 22~32=舒适微曲, 42~60=环绕大曲面，不改填-1）
    * dome_zoom / fisheye_fov_deg: VR 球幕视野缩放(0.55~1.40) / 鱼眼镜头 FOV 角度(180, 190, 200, 220)
    * pitch_offset_deg / roll_offset_deg: 影院画面高低仰角(-60~89°) / 画面水平歪斜校准(-15~15°)（不改填-99）
    * web_zoom_pct: 内置浏览器矢量清晰字号百分比(100~200，不改填-1)
    * recenter: true=将屏幕与硬件 6DoF 原点同步重居中到当前视线正前方
- {"tool": "playback_control", "command": "play" | "pause" | "toggle" | "next" | "prev" | "mute" | "unmute" | "subtitles_on" | "subtitles_off" | "web_fullscreen" | "autofocus_on" | "autofocus_off" | "autofocus_toggle" | "single_eye_on" | "single_eye_off" | "single_eye_toggle" | "ab_loop_cycle" | "ab_loop_off" | "test_pattern" | "", "seek_delta_sec": 0, "speed": -1, "volume_pct": -1} : 完整视频播控（播放/暂停/上下集/快进快退秒数/0.5~2.0倍速/0~100音量百分比/外挂字幕/AB片段循环/光学测试图）
- {"tool": "set_projection_format", "projection": "2d" | "180" | "360" | "fisheye" | "eac" | "", "stereo": "mono" | "sbs" | "tb" | "", "swap_eyes": false, "fisheye_fov_deg": -1} : 切换全部 5 种 3D 投影几何（含 YouTube EAC）与立体分屏/交换左右眼
- {"tool": "browser_action", "command": "open" | "back" | "forward" | "reload" | "scroll_down" | "scroll_up" | "scroll_top" | "click_video" | "danmaku_on" | "danmaku_off" | "highest_quality" | "skip_intro", "scroll_steps": 1, "index": 1, "seek_delta_sec": 90} : 深度控制内置巨幕浏览器网页（翻页/后退/刷新/点开第 index 个视频卡片/开关弹幕/切最高画质/跳过片头）
- {"tool": "set_live_subtitles", "enabled": true | false, "target_lang": "zh", "pinned": false | true} : 开启/关闭「看片实时 AI 双语同声翻译字幕」（自动监听日语/英语等影片原声并在眼前甜区实时显示中+外双语字幕；当用户要求“常驻显示/一直显示”时将 pinned 设为 true）
- {"tool": "save_user_preference", "key": "简短偏好键名", "value": "偏好内容"} : 永久保存用户的观影/亮度/度数/题材习惯（跨重启生效）
- {"tool": "forget_user_preference", "key": "偏好键名或all"} : 删除指定或全部长期习惯记忆
- {"tool": "set_desktop_laser_mouse", "enabled": true | false} : 开启/关闭 90Hz 电脑桌面投屏下的 VR 激光射线控制物理鼠标
- {"tool": "open_media_library", "enabled": true | false} : 在 3D 影院内打开/关闭本地媒体库选片抽屉
- {"tool": "launch_media", "source": "recent" | "clipboard" | "file_picker" | "local_player" | "test_pattern", "recent_index": 0} : 续播最近看过的影片("recent")、直接用 3D 影院播放剪贴板复制的网址("clipboard")、弹出电脑本地选片框("file_picker")或打开本地 3D 播放器("local_player")
- {"tool": "open_in_3d_cinema"} : 将当前内置浏览器正在看的网页视频一键送入 VR 真 3D 影院播放器
- {"tool": "navigate_url", "url": "https://... | desktop_mirror | browser"} : 仅当用户明确要求打开某网站、打开内置浏览器("browser")或切换电脑桌面 90Hz 投屏("desktop_mirror")时调用
- {"tool": "search_bilibili", "query": "搜索词"} : 【仅限用户明确要求搜索时调用！】在内置浏览器 B 站搜索
- {"tool": "search_youtube", "query": "搜索词"} : 【仅限用户明确要求搜索时调用！】在内置浏览器 YouTube 搜索
- {"tool": "return_home"} : 返回 VR 空间主桌面主页
- {"tool": "reset_optics"} : 一键恢复 CV10 + CG012 默认推荐光学画质、6DoF 预设并将度数归零
- {"tool": "exit_vr_system"} : 【仅限用户明确说“退出VR系统/关闭VR桌面”时调用】安全退出 VR 宿主释放头显
- {"tool": "open_ai_config"} : 在电脑桌面打开 AI 配置文件
- {"tool": "clear_memory"} : 清空多轮对话记忆
"""



def _append_voice_log(line: str) -> None:
    try:
        log_path = WORKSPACE_ROOT / "builds" / "hvr_voice_daemon.log"
        with open(log_path, "a", encoding="utf-8") as fp:
            ts = time.strftime("%H:%M:%S")
            fp.write(f"[{ts}] {line}\n")
    except Exception:
        pass


