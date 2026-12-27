#pragma once

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#ifdef HVR_DXVA_PLAYER_EXPORTS
#define HVR_DXVA_API __declspec(dllexport)
#else
#define HVR_DXVA_API __declspec(dllimport)
#endif

enum HvrDxvaState {
    HVR_DXVA_IDLE      = 0,
    HVR_DXVA_OPENING   = 1,
    HVR_DXVA_READY     = 2,
    HVR_DXVA_PLAYING   = 3,
    HVR_DXVA_PAUSED    = 4,
    HVR_DXVA_COMPLETED = 5,
    HVR_DXVA_ERROR     = 6
};

typedef struct HvrDxvaInfo {
    int32_t  state;
    uint32_t width;
    uint32_t height;
    double   duration_sec;
    double   current_time_sec;
    double   fps;
    int32_t  has_audio;
    uint32_t audio_sample_rate;
    uint32_t audio_channels;
    int32_t  is_seeking;
    int32_t  is_hardware_zero_copy;
    uint64_t decoded_frames;
    uint64_t presented_frames;
} HvrDxvaInfo;

// Create/destroy a decoder session. Returns session_id >= 1 (also used as eventId for GL.IssuePluginEvent).
HVR_DXVA_API int32_t hvr_dxva_create_session(void);
HVR_DXVA_API void    hvr_dxva_destroy_session(int32_t session_id);

// Open a local video file asynchronously using D3D11VA hardware zero-copy decoding (supports up to 8K 60fps 10-bit HEVC/AV1/H.264).
// Returns 1 if open started, 0 on invalid arguments.
HVR_DXVA_API int32_t hvr_dxva_open(
    int32_t session_id,
    const char* path_utf8,
    uint32_t target_audio_sample_rate,
    double start_sec,
    int32_t auto_play,
    int32_t loop);

// Register Unity's RenderTexture.GetNativeTexturePtr() (ID3D11Texture2D*) as the zero-copy GPU destination.
HVR_DXVA_API void  hvr_dxva_set_unity_target_texture(int32_t session_id, void* d3d11_tex2d_ptr);

// Returns void(__stdcall *)(int eventId) callback for Unity GL.IssuePluginEvent(func, session_id).
HVR_DXVA_API void* hvr_dxva_get_render_event_func(void);

// Direct synchronous VRAM copy for standalone native tests (must be called on the target texture's D3D11 thread).
HVR_DXVA_API int32_t hvr_dxva_blit_to_external_texture_sync(int32_t session_id, void* d3d11_tex2d_ptr);

HVR_DXVA_API void hvr_dxva_play(int32_t session_id);
HVR_DXVA_API void hvr_dxva_pause(int32_t session_id);
HVR_DXVA_API void hvr_dxva_stop(int32_t session_id);
HVR_DXVA_API void hvr_dxva_seek(int32_t session_id, double seconds);
HVR_DXVA_API void hvr_dxva_set_speed(int32_t session_id, float speed);
HVR_DXVA_API void hvr_dxva_set_loop(int32_t session_id, int32_t loop);

typedef struct HvrDxvaBufferStats {
    uint32_t buffered_video_frames;
    uint32_t buffered_audio_ms;
    uint64_t dropped_frames;
    int32_t  is_network_stream;
} HvrDxvaBufferStats;

HVR_DXVA_API int32_t hvr_dxva_get_info(int32_t session_id, HvrDxvaInfo* out_info);
HVR_DXVA_API int32_t hvr_dxva_get_buffer_stats(int32_t session_id, HvrDxvaBufferStats* out_stats);
HVR_DXVA_API int32_t hvr_dxva_get_error(int32_t session_id, char* dst_utf8, uint32_t dst_bytes);

// Lock-free audio thread pull (called from Unity OnAudioFilterRead). Writes interleaved float32 PCM.
// Returns number of audio frames written (remaining frames are zero-filled).
HVR_DXVA_API uint32_t hvr_dxva_read_audio_pcm(
    int32_t session_id,
    float* dst_interleaved,
    uint32_t frames_requested,
    uint32_t dst_channels);

#ifdef __cplusplus
}
#endif
