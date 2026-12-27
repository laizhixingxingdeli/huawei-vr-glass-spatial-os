using System;

namespace HvrGlass.Input
{
    /// <summary>
    /// 多模态「所见即所问」视觉采样源：
    /// - None             : 纯文本对话 / 影视推荐 / 复合 Agent 控机（最快响应）
    /// - ActiveScreen     : 抓取当前正在观看的网页 / 视频 / 电脑巨幕画面（生肉字幕翻译、剧情/画面问答）
    /// - PassthroughCamera: 抓取 Par-CG012 前置双目透视摄像头真实环境快照（看桌面物品、手里拿的什么）
    /// </summary>
    public enum HvrAiVisualSource
    {
        None = 0,
        ActiveScreen = 1,
        PassthroughCamera = 2
    }

    [Serializable]
    public sealed class HvrAiAppContext
    {
        public string app = "vr-home";
        public string active_view = "browser";
        public string current_url = string.Empty;
        public string current_title = string.Empty;
        public bool reclined_mode;
        public bool bare_glasses_166g;
        public bool vio_6dof_enabled = true;
        public int passthrough_mode;
        public float passthrough_opacity = 0.92f;
        public int passthrough_tint;
        public float left_diopter_deg;
        public float right_diopter_deg;
        public float brightness = 1.12f;
        public float sharpness = 0.55f;
        public float contrast = 1.0f;
        public float saturation = 1.0f;
        public float gamma = 1.0f;
        public float render_scale = 1.80f;
        public int eye_pixel_size = 2880;
        public float ipd_mm = 64.0f;
        public bool distortion_enabled = true;
        public float distortion_k1 = 0.048f;
        public float lens_center_x;
        public float lens_center_y;
        public float mount_pitch_deg = 11.0f;
        public float mount_roll_deg;
        public float screen_distance_m = 2.65f;
        public float screen_curve_deg = 22f;
        public int web_zoom_pct = 155;
        public bool comfort_panel_open;
        public bool is_playing;
        public string projection_mode = string.Empty;
        public string stereo_mode = string.Empty;
        public float dome_zoom = 1.0f;
        public float fisheye_fov_deg = 180f;
        public float convergence_deg;
        public bool autofocus_enabled;
        public bool single_eye_mode;
        public bool subtitles_enabled;
        public bool laser_mouse_enabled;
        public bool diagnostics_visible;
        public int recent_video_count;
    }

    [Serializable]
    public sealed class HvrAiAssistantRequest
    {
        public string query = string.Empty;
        public string visual_source = "none";
        public string image_jpeg_base64 = string.Empty;
        public bool tts_enabled = true;
        public HvrAiAppContext app_context = new HvrAiAppContext();
    }

    [Serializable]
    public sealed class HvrAiAgentAction
    {
        public string tool = string.Empty;
        public string query = string.Empty;
        public string url = string.Empty;
        public string mode = string.Empty;
        public string command = string.Empty;
        public string projection = string.Empty;
        public string stereo = string.Empty;
        public string size_preset = string.Empty;
        public string source = string.Empty;
        public bool enabled;
        public bool swap_eyes;
        public bool cycle_size;
        public bool recenter;
        public float left_deg = -1f;
        public float right_deg = -1f;
        public float brightness = -1f;
        public float sharpness = -1f;
        public float contrast = -1f;
        public float saturation = -1f;
        public float gamma = -1f;
        public float render_scale = -1f;
        public float ipd_mm = -1f;
        public int distortion_mode = -1;
        public float distortion_k1 = -1f;
        public float lens_center_x = -99f;
        public float lens_center_y = -99f;
        public int vio_6dof_mode = -1;
        public float mount_pitch_deg = -99f;
        public float mount_roll_deg = -99f;
        public float opacity = -1f;
        public int tint = -1;
        public float distance_m = -1f;
        public float distance_delta_m = 0f;
        public float width_m = -1f;
        public float curve_deg = -1f;
        public float dome_zoom = -1f;
        public float fisheye_fov_deg = -1f;
        public float pitch_offset_deg = -99f;
        public float roll_offset_deg = -99f;
        public float convergence_deg = -99f;
        public float vertical_align_deg = -99f;
        public int autofocus_mode = -1;
        public int single_eye_mode = -1;
        public int web_zoom_pct = -1;
        public float seek_delta_sec = 0f;
        public float speed = -1f;
        public int volume_pct = -1;
        public int scroll_steps = 0;
        public int recent_index = 0;
    }

    [Serializable]
    public sealed class HvrAiAssistantResponse
    {
        public bool ok;
        public bool needs_api_key;
        public string reply_text = string.Empty;
        public string provider = string.Empty;
        public string model = string.Empty;
        public bool used_vision;
        public string vision_source = "none";
        public float latency_ms;
        public float tts_ms;
        public string tts_backend = string.Empty;
        public string tts_wav_base64 = string.Empty;
        public float audio_ducking_ratio = 0.22f;
        public string error = string.Empty;
        public HvrAiAgentAction[] actions;
    }

    [Serializable]
    public sealed class HvrTtsOnlyRequest
    {
        public string text = string.Empty;
    }

    [Serializable]
    public sealed class HvrTtsOnlyResponse
    {
        public bool ok;
        public string tts_backend = string.Empty;
        public float tts_ms;
        public string tts_wav_base64 = string.Empty;
        public string error = string.Empty;
    }
}
