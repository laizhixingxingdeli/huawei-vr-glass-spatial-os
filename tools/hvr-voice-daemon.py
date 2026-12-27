#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
HUAWEI VR Glass Self-Owned Local GPU ASR + Cloud LLM/Vision Agent + Neural TTS Daemon (hvr-voice-daemon.py)
- Audio Input : Glasses built-in dual-MEMS array ('麦克风 (HUAWEI GLASS CV10)') -> faster-whisper-large-v3-turbo
                in FP16 on NVIDIA RTX 4070 SUPER (~110-140ms local offline ASR).
- AI Brain    : 0-VRAM OpenAI-compatible Cloud LLM + Multimodal Vision ('所见即所问': Screen / Video / Passthrough Camera)
                + Structured VR OS Agent Tool-Calling (search, reclined 166g mode, diopter auto-balance, optics, playback).
- Voice Reply : Microsoft Edge Neural TTS (zh-CN-XiaoxiaoNeural / YunxiNeural) decoded in-memory via PyAV to 24kHz PCM16 WAV
                with automatic offline Windows SAPI fallback -> played directly to '扬声器 (HUAWEI GLASS CV10)'.
- Strictly binds to 127.0.0.1:17890.
"""

import argparse
import asyncio
import base64
import io
import json
import os
import re
import site
import ssl
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import wave
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path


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
    log_dir = Path(__file__).resolve().parent.parent / "builds"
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

import av  # noqa: E402
import collections  # noqa: E402
import numpy as np  # noqa: E402

try:
    from funasr import AutoModel as FunAsrAutoModel  # noqa: E402
    HAS_FUNASR = True
except Exception:
    FunAsrAutoModel = None  # type: ignore
    HAS_FUNASR = False

try:
    from faster_whisper import WhisperModel  # noqa: E402
    HAS_FASTER_WHISPER = True
except Exception:
    WhisperModel = None  # type: ignore
    HAS_FASTER_WHISPER = False

try:
    import pyaudiowpatch as pyaudio_loopback  # noqa: E402
    HAS_WASAPI_LOOPBACK = True
except Exception:
    pyaudio_loopback = None  # type: ignore
    HAS_WASAPI_LOOPBACK = False

try:
    import edge_tts  # noqa: E402
    HAS_EDGE_TTS = True
except Exception:
    edge_tts = None  # type: ignore
    HAS_EDGE_TTS = False

try:
    import certifi  # noqa: E402
    SSL_CAFILE: str | None = certifi.where()
except Exception:
    SSL_CAFILE = None


WORKSPACE_ROOT = Path(__file__).resolve().parent.parent
AI_CONFIG_PATH = WORKSPACE_ROOT / "config" / "hvr_ai_assistant.json"
PASSTHROUGH_PGM_PATH = WORKSPACE_ROOT / "native" / "hvr-openxr-runtime" / "build" / "hvr_passthrough_latest.pgm"

DOMAIN_INITIAL_PROMPT = "以下是普通话语音控制与对话，请输出准确简体中文："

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
   - visual_source="screen"：用户正在观看的【网页或电影实时画面】（外语生肉请直接准确翻译）。
   - visual_source="passthrough"：前置【双目透视摄像头拍到的真实桌面/房间画面】（直接回答桌面/手里有什么）。
4. 【严禁盲目触发搜索！】只有当用户明确说出了“搜索 / 搜一下 / 查找 / 在B站搜 / 去YouTube搜”等明确搜索意图时，才允许调用 search_bilibili 或 search_youtube！如果用户的话语模糊、没听懂、是在调整屏幕/设置、或是普通问答闲聊，绝对禁止调用任何 search_* 或 navigate_url 工具（此时 actions 留空 []，直接自然回答或简短询问用户具体想调整什么即可）！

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
- {"tool": "set_passthrough", "mode": "off" | "full" | "desk" | "", "opacity": -1 | 0.20~1.0, "tint": -1 | 0 | 1} : 切换 Par-CG012 双目 3D 实景透视（"full"=全景透视，"desk"=低头看键鼠小窗，"off"=关闭；opacity=透视不透明度；tint: 0=原色，1=青色科技夜视）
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
- {"tool": "browser_action", "command": "open" | "back" | "forward" | "reload" | "scroll_down" | "scroll_up" | "scroll_top", "scroll_steps": 1} : 内置巨幕浏览器网页前进/后退/刷新/免手上下翻页滚动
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


def ensure_glasses_audio_endpoints_optimal() -> dict:
    """
    Windows USB Audio Class defaults '麦克风 (HUAWEI GLASS CV10)' to ~53% scalar (-44 dB logarithmic attenuation!),
    which makes normal speech 150x quieter (RMS ~0.00002) and causes '未听到说话声'.
    Automatically unmute and set CV10 Mic to 100% (0 dB full sensitivity) and ensure CV10 Speakers are unmuted.
    """
    result = {"mic_boosted": False, "speaker_checked": False}
    if os.name != "nt":
        return result

    try:
        import ctypes
        import uuid
        from ctypes import wintypes

        ole32 = ctypes.oledll.ole32
        ole32.CoInitialize(None)

        class GUID(ctypes.Structure):
            _fields_ = [
                ("Data1", wintypes.DWORD),
                ("Data2", wintypes.WORD),
                ("Data3", wintypes.WORD),
                ("Data4", wintypes.BYTE * 8),
            ]

            def __init__(self, s: str) -> None:
                ctypes.memmove(ctypes.byref(self), uuid.UUID(s).bytes_le, 16)

        class PROPERTYKEY(ctypes.Structure):
            _fields_ = [("fmtid", GUID), ("pid", wintypes.DWORD)]

        class PROPVARIANT(ctypes.Structure):
            _fields_ = [
                ("vt", wintypes.WORD),
                ("r1", wintypes.WORD),
                ("r2", wintypes.WORD),
                ("r3", wintypes.WORD),
                ("p", ctypes.c_wchar_p),
                ("p2", ctypes.c_void_p),
            ]

        clsid_enum = GUID("{BCDE0395-E52F-467C-8E3D-C4579291692E}")
        iid_enum = GUID("{A95664D2-9614-4F35-A746-DE8DB63617E6}")
        iid_epv = GUID("{5CDF2C82-841E-4546-9722-0CF74078229A}")
        pkey_name = PROPERTYKEY(GUID("{A45C254E-DF1C-4EFD-8020-67D146A850E0}"), 14)

        enum_ptr = ctypes.c_void_p()
        ole32.CoCreateInstance(
            ctypes.byref(clsid_enum), None, 23, ctypes.byref(iid_enum), ctypes.byref(enum_ptr)
        )
        vtbl_enum = ctypes.cast(
            ctypes.cast(enum_ptr, ctypes.POINTER(ctypes.c_void_p))[0], ctypes.POINTER(ctypes.c_void_p)
        )
        enum_endpoints = ctypes.WINFUNCTYPE(
            ctypes.HRESULT, ctypes.c_void_p, ctypes.c_int, wintypes.DWORD, ctypes.POINTER(ctypes.c_void_p)
        )(vtbl_enum[3])

        for flow_id, is_capture in ((1, True), (0, False)):
            coll_ptr = ctypes.c_void_p()
            enum_endpoints(enum_ptr, flow_id, 1, ctypes.byref(coll_ptr))
            vtbl_coll = ctypes.cast(
                ctypes.cast(coll_ptr, ctypes.POINTER(ctypes.c_void_p))[0], ctypes.POINTER(ctypes.c_void_p)
            )
            get_count = ctypes.WINFUNCTYPE(
                ctypes.HRESULT, ctypes.c_void_p, ctypes.POINTER(wintypes.UINT)
            )(vtbl_coll[3])
            get_item = ctypes.WINFUNCTYPE(
                ctypes.HRESULT, ctypes.c_void_p, wintypes.UINT, ctypes.POINTER(ctypes.c_void_p)
            )(vtbl_coll[4])

            cnt = wintypes.UINT()
            get_count(coll_ptr, ctypes.byref(cnt))
            for idx in range(cnt.value):
                dev = ctypes.c_void_p()
                get_item(coll_ptr, idx, ctypes.byref(dev))
                vtbl_dev = ctypes.cast(
                    ctypes.cast(dev, ctypes.POINTER(ctypes.c_void_p))[0], ctypes.POINTER(ctypes.c_void_p)
                )
                activate = ctypes.WINFUNCTYPE(
                    ctypes.HRESULT,
                    ctypes.c_void_p,
                    ctypes.POINTER(GUID),
                    wintypes.DWORD,
                    ctypes.c_void_p,
                    ctypes.POINTER(ctypes.c_void_p),
                )(vtbl_dev[3])
                open_store = ctypes.WINFUNCTYPE(
                    ctypes.HRESULT, ctypes.c_void_p, wintypes.DWORD, ctypes.POINTER(ctypes.c_void_p)
                )(vtbl_dev[4])

                store = ctypes.c_void_p()
                open_store(dev, 0, ctypes.byref(store))
                vtbl_store = ctypes.cast(
                    ctypes.cast(store, ctypes.POINTER(ctypes.c_void_p))[0], ctypes.POINTER(ctypes.c_void_p)
                )
                get_val = ctypes.WINFUNCTYPE(
                    ctypes.HRESULT,
                    ctypes.c_void_p,
                    ctypes.POINTER(PROPERTYKEY),
                    ctypes.POINTER(PROPVARIANT),
                )(vtbl_store[5])
                pv = PROPVARIANT()
                get_val(store, ctypes.byref(pkey_name), ctypes.byref(pv))
                fname = (pv.p or "").upper()
                if ("HUAWEI" not in fname) and ("CV10" not in fname) and ("GLASS" not in fname):
                    continue

                epv = ctypes.c_void_p()
                activate(dev, ctypes.byref(iid_epv), 23, None, ctypes.byref(epv))
                vtbl_epv = ctypes.cast(
                    ctypes.cast(epv, ctypes.POINTER(ctypes.c_void_p))[0], ctypes.POINTER(ctypes.c_void_p)
                )
                set_vol = ctypes.WINFUNCTYPE(
                    ctypes.HRESULT, ctypes.c_void_p, ctypes.c_float, ctypes.c_void_p
                )(vtbl_epv[7])
                get_vol = ctypes.WINFUNCTYPE(
                    ctypes.HRESULT, ctypes.c_void_p, ctypes.POINTER(ctypes.c_float)
                )(vtbl_epv[9])
                set_mute = ctypes.WINFUNCTYPE(
                    ctypes.HRESULT, ctypes.c_void_p, wintypes.BOOL, ctypes.c_void_p
                )(vtbl_epv[14])

                cur_vol = ctypes.c_float()
                get_vol(epv, ctypes.byref(cur_vol))
                set_mute(epv, 0, None)
                if is_capture:
                    if cur_vol.value < 0.98:
                        set_vol(epv, 1.0, None)
                    result["mic_boosted"] = True
                else:
                    if cur_vol.value < 0.45:
                        set_vol(epv, 0.80, None)
                    result["speaker_checked"] = True
    except Exception as ex:
        sys.stderr.write(f"[HVR-AUDIO] CoreAudio CV10 gain check warning: {ex}\n")

    return result


def resolve_local_whisper_model() -> tuple[str, str]:
    """Locate pre-cached faster-whisper-large-v3-turbo on disk first for instant offline startup."""
    env_override = os.environ.get("HVR_WHISPER_MODEL_PATH", "").strip()
    if env_override and Path(env_override).exists():
        return env_override, Path(env_override).name

    hf_hub = Path.home() / ".cache" / "huggingface" / "hub"
    preferred = [
        ("models--mobiuslabsgmbh--faster-whisper-large-v3-turbo", "faster-whisper-large-v3-turbo"),
        ("models--Systran--faster-whisper-tiny", "faster-whisper-tiny"),
    ]
    for repo_dir_name, friendly_name in preferred:
        snaps_dir = hf_hub / repo_dir_name / "snapshots"
        if snaps_dir.is_dir():
            for snap in sorted(snaps_dir.iterdir(), reverse=True):
                if (snap / "model.bin").exists() and (snap / "config.json").exists():
                    return str(snap), friendly_name

    return "mobiuslabsgmbh/faster-whisper-large-v3-turbo", "faster-whisper-large-v3-turbo"


def decode_audio_bytes_to_16k_f32(raw_bytes: bytes, fmt_header: str) -> np.ndarray:
    """Decode WAV or raw 16kHz mono PCM16 bytes into normalized 16kHz mono float32 [-1, 1]."""
    if not raw_bytes:
        return np.zeros(0, dtype=np.float32)

    if fmt_header == "pcm16_16k" or raw_bytes[:4] != b"RIFF":
        pcm = np.frombuffer(raw_bytes, dtype=np.int16).astype(np.float32) / 32768.0
        return pcm

    with wave.open(io.BytesIO(raw_bytes), "rb") as wf:
        channels = wf.getnchannels()
        sampwidth = wf.getsampwidth()
        framerate = wf.getframerate()
        nframes = wf.getnframes()
        frames = wf.readframes(nframes)

    if sampwidth == 2:
        audio = np.frombuffer(frames, dtype=np.int16).astype(np.float32) / 32768.0
    elif sampwidth == 4:
        audio = np.frombuffer(frames, dtype=np.int32).astype(np.float32) / 2147483648.0
    elif sampwidth == 1:
        audio = (np.frombuffer(frames, dtype=np.uint8).astype(np.float32) - 128.0) / 128.0
    else:
        raise ValueError(f"Unsupported WAV sample width: {sampwidth}")

    if channels > 1:
        audio = audio.reshape(-1, channels).mean(axis=1)

    if framerate != 16000 and audio.size > 0:
        target_len = max(1, int(round(audio.size * 16000.0 / float(framerate))))
        x_old = np.linspace(0.0, 1.0, num=audio.size, endpoint=False)
        x_new = np.linspace(0.0, 1.0, num=target_len, endpoint=False)
        audio = np.interp(x_new, x_old, audio).astype(np.float32)

    return audio


def wrap_pcm16_mono_to_wav(pcm16_bytes: bytes, sample_rate: int = 24000, pad_lead_ms: int = 65) -> bytes:
    """Wrap raw signed 16-bit little-endian mono PCM bytes into a RIFF WAVE container with soft DAC wake lead-in."""
    lead_samples = max(0, int(sample_rate * pad_lead_ms / 1000))
    lead_silence = b"\x00\x00" * lead_samples
    tail_silence = b"\x00\x00" * int(sample_rate * 0.04)
    buf = io.BytesIO()
    with wave.open(buf, "wb") as wf:
        wf.setnchannels(1)
        wf.setsampwidth(2)
        wf.setframerate(sample_rate)
        wf.writeframes(lead_silence + pcm16_bytes + tail_silence)
    return buf.getvalue()


def decode_compressed_audio_to_wav_24k(audio_bytes: bytes, target_rate: int = 24000) -> bytes:
    """
    Decode MP3/Opus/AAC/WAV bytes in-memory via PyAV into gapless 24kHz 16-bit Mono PCM WAV.
    IMPORTANT: Slice exact `of.samples * 2` bytes (never `bytes(of.planes[0])`, which includes
    FFmpeg's 64-byte SIMD alignment padding at the end of every 24ms MP3 frame and causes 41Hz stutter!).
    """
    if not audio_bytes:
        return b""
    if audio_bytes[:4] == b"RIFF" and b"WAVE" in audio_bytes[:16]:
        return audio_bytes

    pcm_chunks: list[bytes] = []
    with av.open(io.BytesIO(audio_bytes)) as container:
        resampler = av.AudioResampler(format="s16", layout="mono", rate=target_rate)
        for frame in container.decode(audio=0):
            out_frames = resampler.resample(frame)
            if not isinstance(out_frames, list):
                out_frames = [out_frames] if out_frames is not None else []
            for of in out_frames:
                valid_bytes = of.samples * 2
                if valid_bytes > 0:
                    pcm_chunks.append(bytes(memoryview(of.planes[0])[:valid_bytes]))
        tail = resampler.resample(None)
        if tail:
            if not isinstance(tail, list):
                tail = [tail]
            for of in tail:
                valid_bytes = of.samples * 2
                if valid_bytes > 0:
                    pcm_chunks.append(bytes(memoryview(of.planes[0])[:valid_bytes]))

    raw_pcm = b"".join(pcm_chunks)
    return wrap_pcm16_mono_to_wav(raw_pcm, target_rate) if raw_pcm else b""


def load_passthrough_pgm_as_jpeg_base64(pgm_path: Path | None = None, max_age_sec: float = 20.0) -> tuple[str, str]:
    """Read latest 640x480 P5 PGM exported by C++ OpenXR runtime and encode to JPEG base64 via PyAV."""
    target = pgm_path or PASSTHROUGH_PGM_PATH
    if not target.exists():
        return "", "未找到前置透视相机快照（当前可能处于 166g 裸镜无摄像头模式）"

    try:
        age = time.time() - target.stat().st_mtime
        if age > max_age_sec:
            return "", f"透视相机快照已过期 ({age:.0f}s 前)，请确认 6DoF 摄像头已插好"

        raw = target.read_bytes()
        if not raw.startswith(b"P5"):
            return "", "透视快照格式无效"

        # Parse P5 header: P5 <width> <height> <maxval>\n<binary>
        idx = 0
        tokens: list[bytes] = []
        n = len(raw)
        while len(tokens) < 4 and idx < n:
            while idx < n and raw[idx] in b" \t\r\n":
                idx += 1
            if idx < n and raw[idx] == ord("#"):
                while idx < n and raw[idx] != ord("\n"):
                    idx += 1
                continue
            start = idx
            while idx < n and raw[idx] not in b" \t\r\n":
                idx += 1
            if idx > start:
                tokens.append(raw[start:idx])

        if len(tokens) < 4:
            return "", "PGM 头解析失败"

        # Skip single whitespace byte before raster
        if idx < n and raw[idx] in b" \t\r\n":
            idx += 1

        w = int(tokens[1])
        h = int(tokens[2])
        pixels = raw[idx : idx + w * h]
        if len(pixels) < w * h:
            return "", "PGM 像素长度不足"

        gray = np.frombuffer(pixels, dtype=np.uint8).reshape((h, w))
        rgb = np.stack([gray, gray, gray], axis=-1)

        out_buf = io.BytesIO()
        with av.open(out_buf, mode="w", format="mjpeg") as container:
            stream = container.add_stream("mjpeg", rate=1)
            if hasattr(stream, "codec_context") and stream.codec_context is not None:
                stream.codec_context.width = w
                stream.codec_context.height = h
                stream.codec_context.pix_fmt = "yuvj420p"
            else:
                stream.width = w
                stream.height = h
                stream.pix_fmt = "yuvj420p"
            vframe = av.VideoFrame.from_ndarray(rgb, format="rgb24")
            for packet in stream.encode(vframe):
                container.mux(packet)
            for packet in stream.encode(None):
                container.mux(packet)

        jpg_bytes = out_buf.getvalue()
        if not jpg_bytes:
            return "", "JPEG 编码为空"
        return base64.b64encode(jpg_bytes).decode("ascii"), ""
    except Exception as ex:
        return "", f"读取透视画面失败: {ex}"


def clean_text_for_speech(text: str) -> str:
    """Strip markdown symbols, URLs, and code fences so TTS sounds natural in the glasses."""
    if not text:
        return ""
    s = re.sub(r"https?://\S+", "", text)
    s = re.sub(r"[*_`#~>]+", "", s)
    s = re.sub(r"\s+", " ", s).strip()
    return s[:360]


class TtsEngine:
    """Low-latency Neural TTS (LRU cached Edge Neural -> Windows SAPI offline fallback) outputting gapless 24kHz WAV."""

    def __init__(self) -> None:
        self._cache_lock = threading.Lock()
        self._cache: dict[str, tuple[bytes, str]] = {}

    def synthesize_wav(self, text: str, voice: str = "zh-CN-XiaoxiaoNeural", rate: str = "+10%") -> tuple[bytes, str]:
        clean = clean_text_for_speech(text)
        if not clean:
            return b"", "empty"

        cache_key = f"{voice}|{rate}|{clean}"
        with self._cache_lock:
            cached = self._cache.get(cache_key)
            if cached is not None:
                return cached

        # 1. Primary: Microsoft Edge Neural TTS (ultra-natural Xiaoxiao / Yunxi, 0 VRAM, ~400-1200ms)
        if HAS_EDGE_TTS:
            for attempt in range(2):
                try:
                    mp3_bytes = asyncio.run(
                        asyncio.wait_for(self._edge_tts_collect_mp3(clean, voice, rate), timeout=6.5)
                    )
                    if mp3_bytes:
                        wav_bytes = decode_compressed_audio_to_wav_24k(mp3_bytes, 24000)
                        if len(wav_bytes) > 100:
                            self._store_cache(cache_key, wav_bytes, f"edge_neural:{voice}")
                            return wav_bytes, f"edge_neural:{voice}"
                except Exception as ex:
                    if attempt == 1:
                        sys.stderr.write(f"[HVR-TTS] Edge Neural TTS failed ({ex}), falling back to Windows SAPI...\n")

        # 2. Offline Fallback: Windows SAPI (Microsoft Huihui Desktop)
        try:
            wav_bytes = self._windows_sapi_wav(clean)
            if len(wav_bytes) > 100:
                wav_24k = decode_compressed_audio_to_wav_24k(wav_bytes, 24000)
                final_wav = wav_24k if len(wav_24k) > 100 else wav_bytes
                self._store_cache(cache_key, final_wav, "windows_sapi")
                return final_wav, "windows_sapi"
        except Exception as ex:
            sys.stderr.write(f"[HVR-TTS] Windows SAPI fallback failed: {ex}\n")

        return b"", "failed"

    def _store_cache(self, key: str, wav_bytes: bytes, backend: str) -> None:
        if len(wav_bytes) > 1_200_000:
            return
        with self._cache_lock:
            if len(self._cache) >= 64:
                oldest = next(iter(self._cache))
                self._cache.pop(oldest, None)
            self._cache[key] = (wav_bytes, backend)

    @staticmethod
    async def _edge_tts_collect_mp3(text: str, voice: str, rate: str) -> bytes:
        comm = edge_tts.Communicate(text=text, voice=voice or "zh-CN-XiaoxiaoNeural", rate=rate or "+10%")
        chunks: list[bytes] = []
        async for chunk in comm.stream():
            if chunk.get("type") == "audio" and chunk.get("data"):
                chunks.append(chunk["data"])
        return b"".join(chunks)

    @staticmethod
    def _windows_sapi_wav(text: str) -> bytes:
        b64_text = base64.b64encode(text.encode("utf-8")).decode("ascii")
        ps_cmd = (
            "Add-Type -AssemblyName System.Speech; "
            f"$t = [System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String('{b64_text}')); "
            "$ms = New-Object System.IO.MemoryStream; "
            "$s = New-Object System.Speech.Synthesis.SpeechSynthesizer; "
            "$s.Rate = 1; "
            "$s.SetOutputToWaveStream($ms); "
            "$s.Speak($t); "
            "[System.Convert]::ToBase64String($ms.ToArray())"
        )
        creationflags = getattr(subprocess, "CREATE_NO_WINDOW", 0x08000000) if os.name == "nt" else 0
        proc = subprocess.run(
            ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", ps_cmd],
            capture_output=True,
            text=True,
            timeout=8,
            creationflags=creationflags,
        )
        if proc.returncode == 0 and proc.stdout.strip():
            return base64.b64decode(proc.stdout.strip())
        return b""


class CloudAiAssistant:
    """Zero-VRAM OpenAI-Compatible Cloud Chat + Multimodal Vision + VR OS Agent Router."""

    def __init__(self, tts: TtsEngine) -> None:
        self.tts = tts
        self.lock = threading.Lock()
        self.history: list[dict[str, str]] = []

    def load_config(self) -> dict:
        cfg: dict = {}
        if AI_CONFIG_PATH.exists():
            try:
                cfg = json.loads(AI_CONFIG_PATH.read_text(encoding="utf-8-sig"))
            except Exception as ex:
                sys.stderr.write(f"[HVR-AI] Failed to parse {AI_CONFIG_PATH}: {ex}\n")
        return cfg

    def resolve_endpoints(self, cfg: dict | None = None) -> dict:
        cfg = cfg if cfg is not None else self.load_config()
        presets = dict(DEFAULT_PRESETS)
        if isinstance(cfg.get("presets"), dict):
            for k, v in cfg["presets"].items():
                if isinstance(v, dict):
                    merged = dict(presets.get(k, {}))
                    merged.update(v)
                    presets[k] = merged

        active_prov = str(cfg.get("active_provider", "auto") or "auto").strip().lower()
        explicit_key = str(cfg.get("api_key", "") or os.environ.get("HVR_AI_API_KEY", "")).strip()
        explicit_base = str(cfg.get("base_url", "") or os.environ.get("HVR_AI_BASE_URL", "")).strip()
        explicit_model = str(cfg.get("model", "") or os.environ.get("HVR_AI_MODEL", "")).strip()

        chosen_prov = active_prov
        api_key = explicit_key
        base_url = explicit_base
        model = explicit_model

        if chosen_prov == "auto":
            if explicit_key and explicit_base:
                chosen_prov = "custom"
            else:
                # Auto-detect by preset env vars, or if explicit_key matches prefix/default qwen/deepseek
                for pname in ("qwen", "gemini", "openai", "deepseek", "doubao"):
                    env_name = presets[pname].get("env_key", "")
                    env_val = os.environ.get(env_name, "").strip() if env_name else ""
                    if env_val:
                        chosen_prov = pname
                        api_key = env_val
                        break
                if chosen_prov == "auto" and explicit_key:
                    chosen_prov = "deepseek" if not explicit_base else "custom"

        if chosen_prov in presets:
            p = presets[chosen_prov]
            if not base_url:
                base_url = p.get("base_url", "")
            if not model:
                model = p.get("model", "")
            if not api_key and p.get("env_key"):
                api_key = os.environ.get(p["env_key"], "").strip()

        # Resolve Vision endpoint (can share main provider or use dedicated vision_provider!)
        vis_prov = str(cfg.get("vision_provider", "auto") or "auto").strip().lower()
        vis_key = str(cfg.get("vision_api_key", "") or "").strip()
        vis_base = str(cfg.get("vision_base_url", "") or "").strip()
        vis_model = str(cfg.get("vision_model", "") or os.environ.get("HVR_AI_VISION_MODEL", "")).strip()

        if vis_prov == "auto":
            if vis_model and (vis_base or base_url):
                vis_prov = chosen_prov
            elif chosen_prov in presets and presets[chosen_prov].get("vision_model"):
                vis_prov = chosen_prov
            else:
                for vcand in ("qwen", "gemini", "openai", "doubao"):
                    ek = presets[vcand].get("env_key", "")
                    ev = os.environ.get(ek, "").strip() if ek else ""
                    if ev:
                        vis_prov = vcand
                        vis_key = vis_key or ev
                        break

        if vis_prov in presets:
            vp = presets[vis_prov]
            vis_base = vis_base or vp.get("base_url", "")
            vis_model = vis_model or vp.get("vision_model", "")
            if not vis_key:
                if vis_prov == chosen_prov and api_key:
                    vis_key = api_key
                elif vp.get("env_key"):
                    vis_key = os.environ.get(vp["env_key"], "").strip()
        else:
            vis_base = vis_base or base_url
            vis_key = vis_key or api_key

        return {
            "configured": bool(api_key and base_url and model),
            "provider": chosen_prov if chosen_prov != "auto" else "unconfigured",
            "base_url": base_url.rstrip("/"),
            "api_key": api_key,
            "model": model,
            "vision_configured": bool(vis_key and vis_base and vis_model),
            "vision_provider": vis_prov,
            "vision_base_url": vis_base.rstrip("/"),
            "vision_api_key": vis_key,
            "vision_model": vis_model,
            "temperature": float(cfg.get("temperature", 0.35)),
            "max_tokens": int(cfg.get("max_tokens", 420)),
            "timeout_seconds": float(cfg.get("timeout_seconds", 22.0)),
            "max_history_turns": int(cfg.get("max_history_turns", 8)),
            "tts_enabled": bool(cfg.get("tts_enabled", True)),
            "tts_voice": str(cfg.get("tts_voice", "zh-CN-XiaoxiaoNeural") or "zh-CN-XiaoxiaoNeural"),
            "tts_rate": str(cfg.get("tts_rate", "+10%") or "+10%"),
            "audio_ducking_ratio": float(cfg.get("audio_ducking_ratio", 0.22)),
            "always_on_wake_enabled": bool(cfg.get("always_on_wake_enabled", True)),
        }

    def clear_history(self) -> None:
        with self.lock:
            self.history.clear()

    def handle_query(self, req_data: dict) -> dict:
        t0 = time.perf_counter()
        query = str(req_data.get("query", "") or "").strip()
        if not query:
            return {"ok": False, "error": "Empty query"}

        ep = self.resolve_endpoints()
        want_tts = bool(req_data.get("tts_enabled", ep["tts_enabled"]))
        visual_source = str(req_data.get("visual_source", "none") or "none").strip().lower()
        image_b64 = str(req_data.get("image_jpeg_base64", "") or "").strip()
        app_ctx = req_data.get("app_context") if isinstance(req_data.get("app_context"), dict) else {}

        # Quick local AI meta-commands that work even before API key is filled
        lower_q = query.lower()
        if any(k in lower_q for k in ("打开ai配置", "配置ai", "设置api", "填写密钥", "配置大模型")):
            reply = "已在电脑桌面为您打开 AI 助手配置文件，填入通义千问、DeepSeek、Gemini 或 OpenAI 的密钥保存即可立即生效。"
            return self._finalize_response(
                reply_text=reply,
                actions=[{"tool": "open_ai_config"}],
                provider=ep["provider"],
                model=ep["model"],
                used_vision=False,
                vision_source="none",
                want_tts=want_tts,
                ep=ep,
                t0=t0,
            )

        if any(k in lower_q for k in ("清空记忆", "清空对话", "忘掉刚才", "重置对话")):
            self.clear_history()
            return self._finalize_response(
                reply_text="好的，已清空刚才的多轮对话上下文记忆。",
                actions=[{"tool": "clear_memory"}],
                provider=ep["provider"],
                model=ep["model"],
                used_vision=False,
                vision_source="none",
                want_tts=want_tts,
                ep=ep,
                t0=t0,
            )

        # If not configured yet, return clear spoken & HUD instructions instead of a raw error
        if not ep["configured"]:
            guide = (
                "云端 AI 助手尚未填入 API Key。请点击主桌面右上角 AI 配置，或编辑 config 目录下的 "
                "hvr_ai_assistant.json，填入通义千问、DeepSeek、Gemini 或 OpenAI 密钥即可立即对话与识图。"
            )
            res = self._finalize_response(
                reply_text=guide,
                actions=[],
                provider="unconfigured",
                model="none",
                used_vision=False,
                vision_source="none",
                want_tts=want_tts,
                ep=ep,
                t0=t0,
            )
            res["needs_api_key"] = True
            return res

        # Load physical passthrough camera snapshot if requested
        vision_note = ""
        if visual_source == "passthrough" and not image_b64:
            pt_b64, pt_err = load_passthrough_pgm_as_jpeg_base64()
            if pt_b64:
                image_b64 = pt_b64
            else:
                vision_note = f"（系统提示：{pt_err}）"
                visual_source = "none"

        use_vision = bool(image_b64)
        active_base = ep["base_url"]
        active_key = ep["api_key"]
        active_model = ep["model"]
        active_prov = ep["provider"]

        if use_vision:
            if ep["vision_configured"]:
                active_base = ep["vision_base_url"]
                active_key = ep["vision_api_key"]
                active_model = ep["vision_model"]
                active_prov = ep["vision_provider"]
            else:
                # Active text model does not have a vision model configured (e.g., DeepSeek text-only)
                use_vision = False
                vision_note = (
                    "（系统提示：当前仅配置了纯文本模型 "
                    f"{ep['model']}，未配置多模态视觉模型 vision_model，请根据当前页面标题/上下文尽力回答，并简短提醒用户可在配置中开启千问VL或Gemini视觉模型）"
                )

        ctx_summary = json.dumps(app_ctx, ensure_ascii=False)
        user_prompt_text = f"【当前眼镜与画面状态】{ctx_summary}\n"
        if vision_note:
            user_prompt_text += f"{vision_note}\n"
        if use_vision:
            user_prompt_text += f"【附带实时视觉帧来源】visual_source={visual_source}\n"
        user_prompt_text += f"【用户语音输入】{query}"

        messages: list[dict] = [{"role": "system", "content": VR_AGENT_SYSTEM_PROMPT}]
        with self.lock:
            for h in self.history[-(ep["max_history_turns"] * 2) :]:
                messages.append(dict(h))

        if use_vision:
            messages.append(
                {
                    "role": "user",
                    "content": [
                        {"type": "text", "text": user_prompt_text},
                        {
                            "type": "image_url",
                            "image_url": {"url": f"data:image/jpeg;base64,{image_b64}"},
                        },
                    ],
                }
            )
        else:
            messages.append({"role": "user", "content": user_prompt_text})

        early_tts_holder: dict = {"text": "", "thread": None, "wav": b"", "backend": ""}

        def _on_early_reply_ready(early_reply: str) -> None:
            if not want_tts or not early_reply or early_tts_holder["thread"] is not None:
                return
            early_tts_holder["text"] = early_reply

            def _tts_worker() -> None:
                try:
                    wb, bk = self.tts.synthesize_wav(
                        early_reply,
                        voice=ep.get("tts_voice", "zh-CN-XiaoxiaoNeural"),
                        rate=ep.get("tts_rate", "+10%"),
                    )
                    early_tts_holder["wav"] = wb
                    early_tts_holder["backend"] = bk
                except Exception:
                    pass

            th = threading.Thread(target=_tts_worker, daemon=True)
            early_tts_holder["thread"] = th
            th.start()

        try:
            raw_content = self._call_openai_compatible_chat_streaming(
                base_url=active_base,
                api_key=active_key,
                model=active_model,
                messages=messages,
                temperature=ep["temperature"],
                max_tokens=ep["max_tokens"],
                timeout_sec=ep["timeout_seconds"],
                on_reply_ready=_on_early_reply_ready if want_tts else None,
            )
            reply_text, actions = self.parse_structured_agent_output(raw_content)
            # Hard Guard: NEVER execute search_bilibili / search_youtube unless user explicitly expressed search intent!
            has_explicit_search_intent = bool(
                re.search(
                    r"(搜索|搜一下|搜一搜|搜片|查找|查一下|(?:在|去|用)?(?:b站|哔哩哔哩|bilibili|youtube|油管)\s*(?:里|上)?\s*(?:搜|找|查)|(?:^|\s|帮我|请)搜\S)",
                    query,
                    re.IGNORECASE,
                )
            )
            if not has_explicit_search_intent and actions:
                actions = [
                    a for a in actions
                    if str(a.get("tool", "")).lower() not in ("search_bilibili", "search_youtube")
                ]
        except Exception as ex:
            err_msg = f"云端大模型请求失败：{ex}"
            sys.stderr.write(f"[HVR-AI] {err_msg}\n")
            return self._finalize_response(
                reply_text=f"连接云端 AI 服务时遇到网络或密钥错误：{str(ex)[:90]}",
                actions=[],
                provider=active_prov,
                model=active_model,
                used_vision=use_vision,
                vision_source=visual_source if use_vision else "none",
                want_tts=want_tts,
                ep=ep,
                t0=t0,
            )

        # Save lightweight text turn in multi-turn memory
        if any(isinstance(a, dict) and a.get("tool") == "clear_memory" for a in actions):
            self.clear_history()
        else:
            with self.lock:
                self.history.append({"role": "user", "content": query})
                self.history.append({"role": "assistant", "content": reply_text})
                max_items = max(2, ep["max_history_turns"] * 2)
                if len(self.history) > max_items:
                    self.history = self.history[-max_items:]

        return self._finalize_response(
            reply_text=reply_text,
            actions=actions,
            provider=active_prov,
            model=active_model,
            used_vision=use_vision,
            vision_source=visual_source if use_vision else "none",
            want_tts=want_tts,
            ep=ep,
            t0=t0,
            early_tts_holder=early_tts_holder,
        )

    def _finalize_response(
        self,
        reply_text: str,
        actions: list[dict],
        provider: str,
        model: str,
        used_vision: bool,
        vision_source: str,
        want_tts: bool,
        ep: dict,
        t0: float,
        early_tts_holder: dict | None = None,
    ) -> dict:
        llm_ms = (time.perf_counter() - t0) * 1000.0
        tts_t0 = time.perf_counter()
        tts_b64 = ""
        tts_backend = "disabled"

        if want_tts and reply_text:
            reused_wav = b""
            reused_backend = ""
            if early_tts_holder and early_tts_holder.get("thread") is not None and early_tts_holder.get("text") == reply_text:
                early_tts_holder["thread"].join(timeout=8.0)
                reused_wav = early_tts_holder.get("wav") or b""
                reused_backend = early_tts_holder.get("backend") or ""

            if reused_wav:
                wav_bytes, tts_backend = reused_wav, f"{reused_backend}_stream_prewarm"
            else:
                wav_bytes, tts_backend = self.tts.synthesize_wav(
                    reply_text,
                    voice=ep.get("tts_voice", "zh-CN-XiaoxiaoNeural"),
                    rate=ep.get("tts_rate", "+10%"),
                )
            if wav_bytes:
                tts_b64 = base64.b64encode(wav_bytes).decode("ascii")

        tts_ms = (time.perf_counter() - tts_t0) * 1000.0
        return {
            "ok": True,
            "reply_text": reply_text,
            "actions_json": json.dumps(actions, ensure_ascii=False),
            "actions": actions,
            "provider": provider,
            "model": model,
            "used_vision": used_vision,
            "vision_source": vision_source,
            "latency_ms": round(llm_ms, 1),
            "tts_ms": round(tts_ms, 1),
            "tts_backend": tts_backend,
            "tts_wav_base64": tts_b64,
            "audio_ducking_ratio": ep.get("audio_ducking_ratio", 0.22),
        }

    @staticmethod
    def _call_openai_compatible_chat(
        base_url: str,
        api_key: str,
        model: str,
        messages: list[dict],
        temperature: float,
        max_tokens: int,
        timeout_sec: float,
    ) -> str:
        url = base_url.rstrip("/")
        if not url.endswith("/chat/completions"):
            url += "/chat/completions"

        payload = {
            "model": model,
            "messages": messages,
            "temperature": temperature,
            "max_tokens": max_tokens,
        }
        body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        req = urllib.request.Request(
            url,
            data=body,
            method="POST",
            headers={
                "Content-Type": "application/json; charset=utf-8",
                "Authorization": f"Bearer {api_key}",
                "User-Agent": "HvrGlassAiAssistant/1.0",
            },
        )

        parsed_url = urllib.parse.urlparse(url)
        host_lower = (parsed_url.hostname or "").lower()
        is_loopback = host_lower in ("127.0.0.1", "localhost", "::1")

        try:
            if is_loopback:
                # Bypass Windows system HTTP proxy (e.g. Clash 127.0.0.1:7890 'all' proxy) for local gateways like 127.0.0.1:8045
                handlers: list = [urllib.request.ProxyHandler({})]
                if parsed_url.scheme == "https":
                    ctx = ssl.create_default_context(cafile=SSL_CAFILE) if SSL_CAFILE else ssl.create_default_context()
                    handlers.append(urllib.request.HTTPSHandler(context=ctx))
                opener = urllib.request.build_opener(*handlers)
                with opener.open(req, timeout=timeout_sec) as resp:
                    resp_json = json.loads(resp.read().decode("utf-8"))
            else:
                ctx = ssl.create_default_context(cafile=SSL_CAFILE) if SSL_CAFILE else ssl.create_default_context()
                with urllib.request.urlopen(req, timeout=timeout_sec, context=ctx) as resp:
                    resp_json = json.loads(resp.read().decode("utf-8"))
        except urllib.error.HTTPError as http_err:
            detail = ""
            try:
                detail = http_err.read().decode("utf-8", errors="replace")[:240]
            except Exception:
                pass
            raise RuntimeError(f"HTTP {http_err.code}: {detail or http_err.reason}") from http_err

        choices = resp_json.get("choices") or []
        if not choices:
            raise RuntimeError("API 返回 choices 为空")
        msg = choices[0].get("message") or {}
        content = msg.get("content", "")
        if isinstance(content, list):
            parts = [str(p.get("text", "")) for p in content if isinstance(p, dict)]
            content = "".join(parts)
        return str(content or "").strip()

    @staticmethod
    def extract_completed_json_reply(partial_text: str) -> str | None:
        """
        Incrementally extract a completed `"reply": "..."` JSON string while SSE tokens are still streaming,
        allowing Edge-TTS synthesis to start in parallel while `"actions": [...]` is still generating.
        """
        if not partial_text:
            return None
        cleaned = re.sub(r"<think>[\s\S]*?</think>", "", partial_text)
        if "<think>" in cleaned and "</think>" not in cleaned:
            return None

        match = re.search(r'"(?:reply|reply_text|answer)"\s*:\s*"', cleaned)
        if not match:
            return None

        i = match.end()
        n = len(cleaned)
        escaped = False
        while i < n:
            ch = cleaned[i]
            if escaped:
                escaped = False
            elif ch == "\\":
                escaped = True
            elif ch == '"':
                raw_json_str = cleaned[match.end() - 1 : i + 1]
                try:
                    decoded = json.loads(raw_json_str)
                    if isinstance(decoded, str) and decoded.strip():
                        return decoded.strip()
                except Exception:
                    return None
                return None
            i += 1
        return None

    @classmethod
    def _call_openai_compatible_chat_streaming(
        cls,
        base_url: str,
        api_key: str,
        model: str,
        messages: list[dict],
        temperature: float,
        max_tokens: int,
        timeout_sec: float,
        on_reply_ready=None,
    ) -> str:
        """SSE streaming chat completion with parallel early TTS callback and automatic non-stream fallback."""
        url = base_url.rstrip("/")
        if not url.endswith("/chat/completions"):
            url += "/chat/completions"

        payload = {
            "model": model,
            "messages": messages,
            "temperature": temperature,
            "max_tokens": max_tokens,
            "stream": True,
        }
        body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        req = urllib.request.Request(
            url,
            data=body,
            method="POST",
            headers={
                "Content-Type": "application/json; charset=utf-8",
                "Accept": "text/event-stream, application/json",
                "Authorization": f"Bearer {api_key}",
                "User-Agent": "HvrGlassAiAssistant/1.0",
            },
        )

        parsed_url = urllib.parse.urlparse(url)
        host_lower = (parsed_url.hostname or "").lower()
        is_loopback = host_lower in ("127.0.0.1", "localhost", "::1")

        def _open_req():
            if is_loopback:
                handlers: list = [urllib.request.ProxyHandler({})]
                if parsed_url.scheme == "https":
                    ctx = ssl.create_default_context(cafile=SSL_CAFILE) if SSL_CAFILE else ssl.create_default_context()
                    handlers.append(urllib.request.HTTPSHandler(context=ctx))
                opener = urllib.request.build_opener(*handlers)
                return opener.open(req, timeout=timeout_sec)
            ctx = ssl.create_default_context(cafile=SSL_CAFILE) if SSL_CAFILE else ssl.create_default_context()
            return urllib.request.urlopen(req, timeout=timeout_sec, context=ctx)

        try:
            with _open_req() as resp:
                ctype = (resp.headers.get("Content-Type") or "").lower()
                if "application/json" in ctype and "text/event-stream" not in ctype:
                    resp_json = json.loads(resp.read().decode("utf-8"))
                    choices = resp_json.get("choices") or []
                    if not choices:
                        raise RuntimeError("API 返回 choices 为空")
                    msg = choices[0].get("message") or {}
                    content = msg.get("content", "")
                    if isinstance(content, list):
                        content = "".join(str(p.get("text", "")) for p in content if isinstance(p, dict))
                    return str(content or "").strip()

                chunks: list[str] = []
                fired_early = False
                for raw_line in resp:
                    line = raw_line.decode("utf-8", errors="replace").strip()
                    if not line or not line.startswith("data:"):
                        continue
                    data_str = line[5:].strip()
                    if data_str == "[DONE]":
                        break
                    try:
                        evt = json.loads(data_str)
                    except Exception:
                        continue
                    choices = evt.get("choices") or []
                    if not choices:
                        continue
                    delta = choices[0].get("delta") or choices[0].get("message") or {}
                    piece = delta.get("content")
                    if isinstance(piece, list):
                        piece = "".join(str(p.get("text", "")) for p in piece if isinstance(p, dict))
                    if piece:
                        chunks.append(str(piece))
                        if on_reply_ready is not None and not fired_early:
                            joined = "".join(chunks)
                            early_reply = cls.extract_completed_json_reply(joined)
                            if early_reply:
                                fired_early = True
                                on_reply_ready(early_reply)

                full_text = "".join(chunks).strip()
                if full_text:
                    return full_text
        except urllib.error.HTTPError as http_err:
            if http_err.code in (400, 422, 501):
                # Provider rejected stream=true; fall back cleanly to standard non-streaming call
                return cls._call_openai_compatible_chat(
                    base_url=base_url,
                    api_key=api_key,
                    model=model,
                    messages=messages,
                    temperature=temperature,
                    max_tokens=max_tokens,
                    timeout_sec=timeout_sec,
                )
            detail = ""
            try:
                detail = http_err.read().decode("utf-8", errors="replace")[:240]
            except Exception:
                pass
            raise RuntimeError(f"HTTP {http_err.code}: {detail or http_err.reason}") from http_err

        return cls._call_openai_compatible_chat(
            base_url=base_url,
            api_key=api_key,
            model=model,
            messages=messages,
            temperature=temperature,
            max_tokens=max_tokens,
            timeout_sec=timeout_sec,
        )

    @staticmethod
    def parse_structured_agent_output(raw_text: str) -> tuple[str, list[dict]]:
        """Extract {"reply": "...", "actions": [...]} reliably even if wrapped in ```json fences or plain text."""
        if not raw_text:
            return "抱歉，我没有听清或云端未返回内容。", []

        cleaned = raw_text.strip()
        # Strip <think>...</think> blocks if user connected a reasoning model like deepseek-reasoner
        cleaned = re.sub(r"<think>[\s\S]*?</think>", "", cleaned).strip()

        candidates: list[str] = [cleaned]
        fence_match = re.search(r"```(?:json)?\s*(\{[\s\S]*?\})\s*```", cleaned, re.IGNORECASE)
        if fence_match:
            candidates.insert(0, fence_match.group(1).strip())
        else:
            first_brace = cleaned.find("{")
            last_brace = cleaned.rfind("}")
            if 0 <= first_brace < last_brace:
                candidates.append(cleaned[first_brace : last_brace + 1])

        for cand in candidates:
            try:
                obj = json.loads(cand)
                if isinstance(obj, dict):
                    reply = str(obj.get("reply") or obj.get("reply_text") or obj.get("answer") or "").strip()
                    raw_actions = obj.get("actions")
                    valid_actions: list[dict] = []
                    if isinstance(raw_actions, list):
                        for item in raw_actions:
                            if isinstance(item, dict) and isinstance(item.get("tool"), str) and item["tool"].strip():
                                valid_actions.append(item)
                    if reply or valid_actions:
                        return reply or "好的，已为您执行操作。", valid_actions
            except Exception:
                continue

        # Plain-text graceful fallback
        return cleaned[:360], []


def highpass_speech_band_16k(audio_16k: np.ndarray) -> np.ndarray:
    """Strip DC offset and <105Hz nasal breath / airflow rumble (<0.1ms vectorized 129-tap FIR high-pass)."""
    if audio_16k.size == 0:
        return audio_16k
    x = (audio_16k - float(np.mean(audio_16k))).astype(np.float32)
    win = 129
    if x.size > win:
        kernel = np.ones(win, dtype=np.float32) / float(win)
        return (x - np.convolve(x, kernel, mode="same")).astype(np.float32)
    return x


def highpass_and_normalize_speech_16k(audio_16k: np.ndarray, max_gain: float = 6.0) -> tuple[np.ndarray, float, float]:
    """
    1) Strip DC & <105Hz nasal breath wind right under CV10 frame;
    2) Apply gentle capped AGC (max 6.0x, NEVER 22x which blew up silence into hallucinations!).
    """
    if audio_16k.size == 0:
        return audio_16k, 0.0, 0.0

    y = highpass_speech_band_16k(audio_16k)
    peak = float(np.max(np.abs(y)))
    rms = float(np.sqrt(np.mean(y * y)))
    if peak < 1e-6 or rms < 1e-6:
        return y, peak, rms

    p99 = float(np.percentile(np.abs(y), 99.2))
    target_gain = min(max_gain, max(1.0, 0.075 / max(rms, 0.0050)))
    if p99 > 1e-4 and p99 * target_gain > 0.78:
        target_gain = max(1.0, 0.78 / p99)

    if target_gain > 1.05:
        y = np.tanh(y * target_gain * 1.08).astype(np.float32) * np.float32(0.90)

    return y, peak, rms


class SpeakerLoopbackMonitor:
    """
    Real-time Windows WASAPI Loopback reference capture on '扬声器 (HUAWEI GLASS CV10)' + Default Windows Speaker.
    Maintains a wall-clock synchronized 14s 16kHz reference timeline so leaked movie/video dialogue & BGM
    from the glasses' temple speakers (8cm from CV10 mics) is subtracted and blocked from false-waking '小艺'!
    """

    def __init__(self) -> None:
        self._lock = threading.Lock()
        self._chunks: collections.deque[tuple[float, np.ndarray]] = collections.deque()
        self._max_history_sec = 14.5
        self._pa = None
        self._streams: list = []
        self.active = False
        self.device_names: list[str] = []

    def start(self) -> None:
        if not HAS_WASAPI_LOOPBACK or os.name != "nt":
            return
        try:
            pa = pyaudio_loopback.PyAudio()
            self._pa = pa
            targets: dict[int, dict] = {}

            try:
                default_lb = pa.get_default_wasapi_loopback()
                if default_lb and int(default_lb.get("maxInputChannels", 0)) > 0:
                    targets[int(default_lb["index"])] = default_lb
            except Exception:
                pass

            for dev in pa.get_loopback_device_info_generator():
                name_up = str(dev.get("name", "")).upper()
                if ("HUAWEI" in name_up or "CV10" in name_up or "HUAWEIAV03" in name_up) and int(dev.get("maxInputChannels", 0)) > 0:
                    targets[int(dev["index"])] = dev

            for idx, dev in targets.items():
                rate = int(round(float(dev.get("defaultSampleRate", 48000.0))))
                channels = max(1, min(2, int(dev.get("maxInputChannels", 2))))
                frames_per_buf = max(256, int(rate * 0.04))  # 40ms callback

                def _make_cb(src_rate: int, src_ch: int):
                    def _cb(in_data, frame_count, time_info, status_flags):
                        if in_data:
                            self._ingest_pcm_float32(in_data, frame_count, src_rate, src_ch)
                        return (None, pyaudio_loopback.paContinue)
                    return _cb

                stream = pa.open(
                    format=pyaudio_loopback.paFloat32,
                    channels=channels,
                    rate=rate,
                    input=True,
                    input_device_index=idx,
                    frames_per_buffer=frames_per_buf,
                    stream_callback=_make_cb(rate, channels),
                )
                stream.start_stream()
                self._streams.append(stream)
                self.device_names.append(str(dev.get("name", f"Loopback#{idx}")))

            self.active = len(self._streams) > 0
            if self.active:
                sys.stdout.write(f"[HVR-AEC] WASAPI Speaker Loopback active on: {', '.join(self.device_names)}\n")
                sys.stdout.flush()
        except Exception as ex:
            sys.stderr.write(f"[HVR-AEC] WASAPI Loopback init warning: {ex}\n")

    def _ingest_pcm_float32(self, raw_bytes: bytes, frame_count: int, src_rate: int, src_ch: int) -> None:
        try:
            now = time.monotonic()
            arr = np.frombuffer(raw_bytes, dtype=np.float32)
            if src_ch > 1 and arr.size >= src_ch:
                usable = (arr.size // src_ch) * src_ch
                mono = arr[:usable].reshape(-1, src_ch).mean(axis=1)
            else:
                mono = arr

            if mono.size == 0:
                return

            if src_rate == 48000 and mono.size >= 3:
                usable3 = (mono.size // 3) * 3
                mono_16k = mono[:usable3].reshape(-1, 3).mean(axis=1).astype(np.float32)
            elif src_rate == 16000:
                mono_16k = mono.astype(np.float32, copy=True)
            else:
                out_n = max(1, int(round(mono.size * 16000.0 / float(src_rate))))
                xo = np.linspace(0.0, 1.0, num=mono.size, endpoint=False)
                xn = np.linspace(0.0, 1.0, num=out_n, endpoint=False)
                mono_16k = np.interp(xn, xo, mono).astype(np.float32)

            cutoff = now - self._max_history_sec
            with self._lock:
                self._chunks.append((now, mono_16k))
                while self._chunks and self._chunks[0][0] < cutoff:
                    self._chunks.popleft()
        except Exception:
            pass

    def get_recent_reference_16k(self, window_sec: float) -> np.ndarray:
        n_samples = max(1, int(round(window_sec * 16000.0)))
        out = np.zeros(n_samples, dtype=np.float32)
        if not self.active:
            return out

        now = time.monotonic()
        win_start = now - window_sec
        with self._lock:
            snap = list(self._chunks)

        for end_ts, chunk in snap:
            c_len = chunk.size
            if c_len == 0:
                continue
            end_idx = int(round((end_ts - win_start) * 16000.0))
            start_idx = end_idx - c_len
            if end_idx <= 0 or start_idx >= n_samples:
                continue
            dst_s = max(0, start_idx)
            dst_e = min(n_samples, end_idx)
            src_s = dst_s - start_idx
            src_e = src_s + (dst_e - dst_s)
            if dst_e > dst_s:
                out[dst_s:dst_e] += chunk[src_s:src_e]

        return np.clip(out, -1.0, 1.0)


def cancel_speaker_echo_16k(mic_16k: np.ndarray, ref_16k: np.ndarray) -> tuple[np.ndarray, float, float, float, float]:
    """
    Delay-aligned STFT Wiener / Linear Acoustic Echo Cancellation (AEC):
    Aligns speaker loopback `ref_16k` against `mic_16k` via FFT cross-correlation, estimates complex
    speaker-to-frame-mic acoustic coupling H(f), subtracts speaker echo, and returns:
      (clean_residual_16k, raw_mic_rms, ref_rms, residual_rms, echo_coherence)
    """
    mic_hp = highpass_speech_band_16k(mic_16k)
    n = mic_hp.size
    if n == 0:
        return mic_hp, 0.0, 0.0, 0.0, 0.0

    raw_mic_rms = float(np.sqrt(np.mean(mic_hp * mic_hp)))
    if ref_16k.size < n:
        return mic_hp, raw_mic_rms, 0.0, raw_mic_rms, 0.0

    ref_hp = highpass_speech_band_16k(ref_16k)
    ref_rms = float(np.sqrt(np.mean(ref_hp * ref_hp)))
    if ref_rms < 0.0035 or raw_mic_rms < 1e-6:
        return mic_hp, raw_mic_rms, ref_rms, raw_mic_rms, 0.0

    max_lag = ref_hp.size - n
    if max_lag > 0:
        fft_len = 1 << int(np.ceil(np.log2(ref_hp.size + n)))
        R = np.fft.rfft(ref_hp, n=fft_len)
        M = np.fft.rfft(mic_hp, n=fft_len)
        cc = np.fft.irfft(R * np.conj(M), n=fft_len)
        valid_cc = np.abs(cc[: max_lag + 1])
        best_lag = int(np.argmax(valid_cc))
        ref_aligned = ref_hp[best_lag : best_lag + n]
    else:
        ref_aligned = ref_hp[:n]

    ref_aligned_rms = float(np.sqrt(np.mean(ref_aligned * ref_aligned)))
    if ref_aligned_rms < 0.0030:
        return mic_hp, raw_mic_rms, ref_aligned_rms, raw_mic_rms, 0.0

    n_fft = 512
    hop = 160
    if n < n_fft:
        alpha = float(np.dot(mic_hp, ref_aligned) / (np.dot(ref_aligned, ref_aligned) + 1e-7))
        res = (mic_hp - alpha * ref_aligned).astype(np.float32)
        res_rms = float(np.sqrt(np.mean(res * res)))
        coh = float(max(0.0, min(1.0, 1.0 - (res_rms * res_rms) / (raw_mic_rms * raw_mic_rms + 1e-9))))
        return res, raw_mic_rms, ref_aligned_rms, res_rms, coh

    window = np.hanning(n_fft).astype(np.float32)
    pad_len = n_fft
    y_pad = np.pad(mic_hp, (n_fft // 2, pad_len), mode="constant")
    x_pad = np.pad(ref_aligned, (n_fft // 2, pad_len), mode="constant")
    n_frames = 1 + (y_pad.size - n_fft) // hop

    shape = (n_frames, n_fft)
    strides_y = (y_pad.strides[0] * hop, y_pad.strides[0])
    strides_x = (x_pad.strides[0] * hop, x_pad.strides[0])
    y_frames = np.lib.stride_tricks.as_strided(y_pad, shape=shape, strides=strides_y) * window
    x_frames = np.lib.stride_tricks.as_strided(x_pad, shape=shape, strides=strides_x) * window

    Y = np.fft.rfft(y_frames, axis=1)
    X = np.fft.rfft(x_frames, axis=1)

    cross_yx = np.sum(Y * np.conj(X), axis=0)
    power_xx = np.sum(np.abs(X) ** 2, axis=0) + 1e-6
    H = cross_yx / power_xx

    echo_est = X * H[None, :]
    total_y_pow = float(np.sum(np.abs(Y) ** 2)) + 1e-9
    echo_pow = float(np.sum(np.abs(echo_est) ** 2))
    coherence = float(max(0.0, min(1.0, echo_pow / total_y_pow)))

    E_lin = Y - echo_est
    echo_mag = np.abs(echo_est)
    lin_mag = np.abs(E_lin) + 1e-7
    wiener_gain = np.clip(1.0 - 0.85 * (echo_mag / (lin_mag + echo_mag)), 0.10, 1.0)
    E_clean = E_lin * wiener_gain

    e_frames = np.fft.irfft(E_clean, n=n_fft, axis=1).astype(np.float32) * window
    out_buf = np.zeros(y_pad.size, dtype=np.float32)
    win_norm = np.zeros(y_pad.size, dtype=np.float32)
    win_sq = window * window
    for idx in range(n_frames):
        s = idx * hop
        out_buf[s : s + n_fft] += e_frames[idx]
        win_norm[s : s + n_fft] += win_sq

    valid_mask = win_norm > 1e-5
    out_buf[valid_mask] /= win_norm[valid_mask]
    residual = out_buf[n_fft // 2 : n_fft // 2 + n].astype(np.float32)
    residual_rms = float(np.sqrt(np.mean(residual * residual)))
    return residual, raw_mic_rms, ref_aligned_rms, residual_rms, coherence


def normalize_vr_mandarin_homophones(text: str) -> str:
    """Clean up VR optical/hardware homophones using strict 4th-tone wake variants (no '小一/小姨' movie collisions!)."""
    if not text:
        return ""
    s = text
    s = re.sub(
        r"^(你好|嗨|哈喽)?(\s*[，,]?\s*)[小晓][艺易意翼艾亿谊译议益亦忆](\s*[，,]?\s*[小晓][艺易意翼艾亿谊译议益亦忆])?",
        lambda m: (m.group(1) or "") + (m.group(2) or "") + ("小艺小艺" if m.group(3) else "小艺"),
        s,
    )
    s = re.sub(r"[瞳同铜童桐彤统][距具锯句巨剧聚据局]", "瞳距", s)
    s = re.sub(r"超[采才彩材踩][样养羊杨央]", "超采样", s)
    s = re.sub(r"[采才彩材踩][样养羊杨央][率律虑绿旅]", "采样率", s)
    s = re.sub(r"[锐瑞睿][化话画划]", "锐化", s)
    s = re.sub(r"(光学|反|开启|关闭)[畸机基积激鸡][变便辨遍]", r"\1畸变", s)
    s = re.sub(r"[躺汤堂倘趟][看砍][模魔摩][式室事]", "躺看模式", s)
    s = s.replace("简贴板", "剪贴板").replace("剪贴版", "剪贴板").replace("粘贴板", "剪贴板")
    s = s.replace("抖鸡眼", "斗鸡眼").replace("豆鸡眼", "斗鸡眼")
    s = s.replace("六自由度", "6DoF").replace("三自由度", "3DoF")
    s = s.replace("字好", "字号").replace("自号", "字号").replace("回主业", "回主页")
    return s


def resolve_local_sensevoice_model() -> str | None:
    """Locate pre-cached Alibaba SenseVoiceSmall in local ModelScope cache."""
    env_sv = os.environ.get("HVR_SENSEVOICE_MODEL_PATH", "").strip()
    if env_sv and (Path(env_sv) / "model.pt").exists():
        return env_sv
    ms_dir = Path.home() / ".cache" / "modelscope" / "hub" / "models" / "iic" / "SenseVoiceSmall"
    if (ms_dir / "model.pt").exists():
        return str(ms_dir)
    return None


SENSEVOICE_TAG_REGEX = re.compile(r"<\|([^|>]+?)\|>")
NON_SPEECH_SINGLE_CHARS = set("我嗯啊哦呃唉哈嘿噢唔吧呢吗了的在是好对")


def _append_voice_log(line: str) -> None:
    try:
        log_path = WORKSPACE_ROOT / "builds" / "hvr_voice_daemon.log"
        with open(log_path, "a", encoding="utf-8") as fp:
            ts = time.strftime("%H:%M:%S")
            fp.write(f"[{ts}] {line}\n")
    except Exception:
        pass


class AsrEngine:
    """
    Industrial Non-Autoregressive Mandarin Speech Engine:
    - Primary: Alibaba Tongyi SenseVoiceSmall (400,000h Mandarin SOTA, 0% autoregressive prompt/subtitle hallucinations,
      native <|nospeech|>/<|BGM|> event filtering, 0 MB GPU VRAM so RTX 4070S stays 100% dedicated to 90Hz VR rendering);
    - Pre-ASR Stage: WASAPI Speaker Loopback Acoustic Echo Cancellation (AEC) + Near-Field SNR Gate so movie/Bilibili
      audio playing out of CV10 temple speakers never false-triggers '小艺'!
    """

    def __init__(self) -> None:
        self.lock = threading.Lock()
        self.ready = False
        self.backend_kind = "initializing"
        self.device = "initializing"
        self.compute_type = "unknown"
        self.model_name = "unknown"
        self.load_ms = 0.0
        self.sensevoice_model = None
        self.whisper_model = None
        self.error: str | None = None

    def load(self) -> None:
        t0 = time.perf_counter()
        sv_path = resolve_local_sensevoice_model()

        if HAS_FUNASR and sv_path:
            try:
                self.sensevoice_model = FunAsrAutoModel(
                    model=sv_path,
                    trust_remote_code=False,
                    disable_update=True,
                    device="cpu",
                    ncpu=6,
                )
                warm = np.zeros(16000, dtype=np.float32)
                _ = self.sensevoice_model.generate(
                    input=warm, cache={}, language="zh", use_itn=True, batch_size_s=60, disable_pbar=True
                )
                self.backend_kind = "sensevoice"
                self.model_name = "SenseVoiceSmall"
                self.device = "cpu-6t (0-VRAM)"
                self.compute_type = "fp32-non-autoregressive"
                self.load_ms = (time.perf_counter() - t0) * 1000.0
                self.ready = True
                sys.stdout.write(
                    f"[HVR-ASR] Ready: Alibaba {self.model_name} ({self.compute_type}) "
                    f"loaded+warmed in {self.load_ms:.0f} ms\n"
                )
                sys.stdout.flush()
                return
            except Exception as sv_err:
                sys.stderr.write(f"[HVR-ASR] SenseVoiceSmall load failed ({sv_err}), falling back to Whisper...\n")

        if not HAS_FASTER_WHISPER:
            raise RuntimeError("Neither SenseVoiceSmall nor faster-whisper could be loaded")

        model_path, friendly = resolve_local_whisper_model()
        self.model_name = friendly
        self.backend_kind = "whisper"
        try:
            self.whisper_model = WhisperModel(
                model_path,
                device="cuda",
                compute_type="float16",
                local_files_only=Path(model_path).exists(),
            )
            self.device = "cuda"
            self.compute_type = "float16"
        except Exception:
            self.whisper_model = WhisperModel(
                model_path,
                device="cpu",
                compute_type="int8",
                cpu_threads=6,
                local_files_only=Path(model_path).exists(),
            )
            self.device = "cpu"
            self.compute_type = "int8"

        warm_audio = np.zeros(8000, dtype=np.float32)
        segs, _ = self.whisper_model.transcribe(warm_audio, beam_size=1, vad_filter=False)
        for _ in segs:
            pass

        self.load_ms = (time.perf_counter() - t0) * 1000.0
        self.ready = True

    def transcribe(
        self,
        audio_16k: np.ndarray,
        lang_hint: str | None = None,
        is_wake_probe: bool = False,
        speaker_ref_16k: np.ndarray | None = None,
    ) -> dict:
        if not self.ready:
            return {"ok": False, "error": "ASR model not ready"}

        if audio_16k.size < 3200:  # < 0.20s
            return {"ok": True, "text": "", "empty": True, "latency_ms": 0.0, "device": self.device}

        dur_sec = audio_16k.size / 16000.0

        # Stage 0: WASAPI Speaker Loopback Acoustic Echo Cancellation & Speaker-Leak Rejection Gate
        ref_buf = (
            speaker_ref_16k
            if speaker_ref_16k is not None
            else SPEAKER_MONITOR.get_recent_reference_16k(dur_sec + 0.50)
        )
        aec_16k, raw_mic_rms, ref_rms, residual_rms, echo_coh = cancel_speaker_echo_16k(audio_16k, ref_buf)

        if is_wake_probe:
            # 1) Minimum near-field speech RMS required for hands-free background wake
            if raw_mic_rms < 0.0065 or residual_rms < 0.0055:
                return {"ok": True, "text": "", "empty": True, "latency_ms": 0.2, "device": self.device}
            # 2) When speakers are playing a video/BGM (ref_rms >= 0.008), reject pure speaker acoustic leakage!
            if ref_rms >= 0.0080:
                if (echo_coh >= 0.36 and residual_rms < 0.0145) or (raw_mic_rms < 0.0140 and ref_rms >= 0.0140):
                    return {
                        "ok": True,
                        "text": "",
                        "empty": True,
                        "echo_rejected": True,
                        "latency_ms": 0.8,
                        "device": self.device,
                    }

        clean_16k, speech_peak, speech_rms = highpass_and_normalize_speech_16k(
            aec_16k, max_gain=4.5 if is_wake_probe else 6.5
        )
        if speech_peak < 0.0040 or speech_rms < 0.0012:
            return {"ok": True, "text": "", "empty": True, "latency_ms": 0.2, "device": self.device}

        t0 = time.perf_counter()
        text = ""

        if self.backend_kind == "sensevoice" and self.sensevoice_model is not None:
            with self.lock:
                res_list = self.sensevoice_model.generate(
                    input=clean_16k,
                    cache={},
                    language=lang_hint if lang_hint else "auto",
                    use_itn=True,
                    batch_size_s=60,
                    disable_pbar=True,
                )
            raw_out = str(res_list[0].get("text", "")) if res_list else ""
            tags = {m.upper() for m in SENSEVOICE_TAG_REGEX.findall(raw_out)}
            stripped = SENSEVOICE_TAG_REGEX.sub("", raw_out).strip()

            if "NOSPEECH" in tags:
                stripped = ""
            elif ("BGM" in tags or "MUSIC" in tags or "COUGH" in tags or "BREATH" in tags) and "SPEECH" not in tags:
                stripped = ""

            bare_chars = stripped.strip("，。！？、,.!?：: ")
            if len(bare_chars) == 1 and bare_chars in NON_SPEECH_SINGLE_CHARS and (is_wake_probe or raw_mic_rms < 0.015):
                stripped = ""
            text = stripped
        elif self.whisper_model is not None:
            with self.lock:
                segments, _ = self.whisper_model.transcribe(
                    clean_16k,
                    language=lang_hint if lang_hint else "zh",
                    beam_size=4,
                    temperature=0.0,
                    without_timestamps=True,
                    condition_on_previous_text=False,
                    vad_filter=True,
                )
                text = " ".join(seg.text.strip() for seg in segments if seg.text.strip()).strip()

        dt_ms = (time.perf_counter() - t0) * 1000.0

        while len(text) >= 4 and text[-1] == text[-2] == text[-3]:
            text = text[:-1].rstrip("，。、,. ")

        for bad in HALLUCINATION_PHRASES:
            if text == bad or (len(text) <= len(bad) + 3 and bad in text):
                text = ""
                break

        if text:
            text = normalize_vr_mandarin_homophones(text)

        if is_wake_probe and len(text.strip("，。！？、,.!? ")) <= 1:
            text = ""

        mode_tag = "WAKE" if is_wake_probe else "FG"
        if text or not is_wake_probe:
            _append_voice_log(
                f"[{mode_tag}:{self.model_name}] dur={dur_sec:.2f}s mic={raw_mic_rms:.4f} ref={ref_rms:.4f} "
                f"res={residual_rms:.4f} coh={echo_coh:.2f} asr={dt_ms:.0f}ms -> '{text}'"
            )

        return {
            "ok": True,
            "text": text,
            "empty": len(text) == 0,
            "language": "zh",
            "duration_sec": round(dur_sec, 2),
            "latency_ms": round(dt_ms, 1),
            "device": self.device,
            "model": self.model_name,
        }


SPEAKER_MONITOR = SpeakerLoopbackMonitor()
ENGINE = AsrEngine()
TTS_ENGINE = TtsEngine()
AI_ASSISTANT = CloudAiAssistant(TTS_ENGINE)
SERVER_REF: ThreadingHTTPServer | None = None


class AsrRequestHandler(BaseHTTPRequestHandler):
    def log_message(self, fmt: str, *args) -> None:
        return

    def _send_json(self, code: int, payload: dict) -> None:
        body = json.dumps(payload, ensure_ascii=True).encode("ascii")
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self) -> None:
        if self.path.startswith("/health"):
            ep = AI_ASSISTANT.resolve_endpoints()
            self._send_json(
                200,
                {
                    "ok": True,
                    "ready": ENGINE.ready,
                    "device": ENGINE.device,
                    "compute_type": ENGINE.compute_type,
                    "model": ENGINE.model_name,
                    "load_ms": round(ENGINE.load_ms, 1),
                    "error": ENGINE.error,
                    "ai_configured": ep["configured"],
                    "ai_provider": ep["provider"],
                    "ai_model": ep["model"],
                    "ai_vision_configured": ep["vision_configured"],
                    "ai_vision_model": ep["vision_model"],
                    "tts_enabled": ep["tts_enabled"],
                    "tts_voice": ep["tts_voice"],
                    "edge_tts_available": HAS_EDGE_TTS,
                    "always_on_wake_enabled": ep["always_on_wake_enabled"],
                    "asr_backend": ENGINE.backend_kind,
                    "aec_loopback_active": SPEAKER_MONITOR.active,
                },
            )
            return
        self._send_json(404, {"ok": False, "error": "Not found"})

    def do_POST(self) -> None:
        if self.path.startswith("/shutdown"):
            self._send_json(200, {"ok": True, "shutting_down": True})
            if SERVER_REF is not None:
                threading.Thread(target=SERVER_REF.shutdown, daemon=True).start()
            return

        if self.path.startswith("/transcribe"):
            try:
                length = int(self.headers.get("Content-Length", "0"))
                if length <= 0 or length > 25 * 1024 * 1024:
                    self._send_json(400, {"ok": False, "error": "Invalid audio payload size"})
                    return
                raw = self.rfile.read(length)
                fmt_hdr = self.headers.get("X-Audio-Format", "wav").strip().lower()
                lang_hdr = self.headers.get("X-Language", "").strip().lower() or None
                wake_hdr = self.headers.get("X-Wake-Probe", "0").strip() == "1"
                audio_f32 = decode_audio_bytes_to_16k_f32(raw, fmt_hdr)
                res = ENGINE.transcribe(audio_f32, lang_hdr, is_wake_probe=wake_hdr)
                self._send_json(200, res)
            except Exception as ex:
                self._send_json(500, {"ok": False, "error": str(ex)})
            return

        if self.path.startswith("/assistant/clear_memory"):
            AI_ASSISTANT.clear_history()
            self._send_json(200, {"ok": True, "cleared": True})
            return

        if self.path.startswith("/assistant"):
            try:
                length = int(self.headers.get("Content-Length", "0"))
                if length <= 0 or length > 20 * 1024 * 1024:
                    self._send_json(400, {"ok": False, "error": "Invalid JSON payload size"})
                    return
                raw = self.rfile.read(length).decode("utf-8")
                req_data = json.loads(raw)
                res = AI_ASSISTANT.handle_query(req_data)
                self._send_json(200, res)
            except Exception as ex:
                self._send_json(500, {"ok": False, "error": str(ex)})
            return

        if self.path.startswith("/tts"):
            try:
                length = int(self.headers.get("Content-Length", "0"))
                if length <= 0 or length > 512 * 1024:
                    self._send_json(400, {"ok": False, "error": "Invalid payload size"})
                    return
                req_data = json.loads(self.rfile.read(length).decode("utf-8"))
                ep = AI_ASSISTANT.resolve_endpoints()
                text = str(req_data.get("text", "") or "").strip()
                voice = str(req_data.get("voice", "") or ep["tts_voice"])
                rate = str(req_data.get("rate", "") or ep["tts_rate"])
                t0 = time.perf_counter()
                wav_bytes, backend = TTS_ENGINE.synthesize_wav(text, voice=voice, rate=rate)
                dt_ms = (time.perf_counter() - t0) * 1000.0
                self._send_json(
                    200,
                    {
                        "ok": bool(wav_bytes),
                        "tts_backend": backend,
                        "tts_ms": round(dt_ms, 1),
                        "tts_wav_base64": base64.b64encode(wav_bytes).decode("ascii") if wav_bytes else "",
                    },
                )
            except Exception as ex:
                self._send_json(500, {"ok": False, "error": str(ex)})
            return

        self._send_json(404, {"ok": False, "error": "Not found"})


def _open_local_no_proxy(req_or_url, timeout: float = 0.6):
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    return opener.open(req_or_url, timeout=timeout)


def is_already_running(host: str, port: int) -> bool:
    try:
        with _open_local_no_proxy(f"http://{host}:{port}/health", timeout=0.6) as resp:
            if resp.status == 200:
                data = json.loads(resp.read().decode("utf-8"))
                return bool(data.get("ok")) and ("asr_backend" in data)
    except Exception:
        pass
    return False


def stop_stale_daemon_if_needed(host: str, port: int) -> None:
    """If an older pre-SenseVoice daemon is bound on 17890 without 'asr_backend', ask it to /shutdown cleanly."""
    try:
        with _open_local_no_proxy(f"http://{host}:{port}/health", timeout=0.5) as resp:
            data = json.loads(resp.read().decode("utf-8"))
            if data.get("ok") and ("asr_backend" not in data):
                req = urllib.request.Request(f"http://{host}:{port}/shutdown", data=b"{}", method="POST")
                _open_local_no_proxy(req, timeout=0.8).read()
                time.sleep(0.35)
    except Exception:
        pass


def main() -> int:
    global SERVER_REF
    parser = argparse.ArgumentParser(description="HVR Glasses SenseVoice + WASAPI AEC + Cloud AI Agent + Neural TTS Daemon")
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=17890)
    args = parser.parse_args()

    stop_stale_daemon_if_needed(args.host, args.port)
    if is_already_running(args.host, args.port):
        sys.stdout.write(f"[HVR-AI] Daemon already active at http://{args.host}:{args.port}\n")
        return 0

    try:
        SERVER_REF = ThreadingHTTPServer((args.host, args.port), AsrRequestHandler)
    except OSError as bind_err:
        if is_already_running(args.host, args.port):
            return 0
        sys.stderr.write(f"[HVR-AI] Failed to bind {args.host}:{args.port}: {bind_err}\n")
        return 1

    def _loader():
        try:
            ensure_glasses_audio_endpoints_optimal()
            SPEAKER_MONITOR.start()
            ENGINE.load()
        except Exception as e:
            ENGINE.error = str(e)
            sys.stderr.write(f"[HVR-ASR] Fatal load error: {e}\n")

    threading.Thread(target=_loader, daemon=True).start()
    try:
        SERVER_REF.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        SERVER_REF.server_close()
    return 0


if __name__ == "__main__":
    sys.exit(main())
