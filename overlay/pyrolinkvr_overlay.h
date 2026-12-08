#pragma once
#include <stdint.h>

#ifdef _WIN32
  #ifdef PYROLINKVR_OVERLAY_EXPORTS
    #define PL_OVERLAY_API __declspec(dllexport)
  #else
    #define PL_OVERLAY_API __declspec(dllimport)
  #endif
#else
  #define PL_OVERLAY_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct PlOverlayEvent {
    int32_t kind;   // 0=none, 1=mouse_move, 2=mouse_down, 3=mouse_up, 4=quit, 5=shown, 6=hidden
    float x;        // pixel X in [0..width]
    float y;        // pixel Y in [0..height] (top-left origin)
} PlOverlayEvent;

// Attaches to a running SteamVR instance as VRApplication_Overlay and creates
// the dashboard tray icon + main panel. openvr_api_path may be NULL/empty to search
// the default library path, or point to <SteamVR>/bin/win64/openvr_api.dll (or .so).
// Returns 1 on success, 0 on failure.
PL_OVERLAY_API int32_t pl_overlay_init(
    const char* key,
    const char* friendly_name,
    const char* thumb_png_path,
    const char* openvr_api_path,
    float width_meters,
    uint32_t pixel_width,
    uint32_t pixel_height);

// Destroys both overlay handles and calls VR_ShutdownInternal(). Safe to call repeatedly.
PL_OVERLAY_API void pl_overlay_shutdown(void);

// Returns 1 if the dashboard overlay is currently open/visible to the user.
PL_OVERLAY_API int32_t pl_overlay_is_visible(void);

// Uploads an RGBA8 buffer (pixel_width * pixel_height * 4 bytes) to the main panel.
// Returns 1 on success, 0 on error.
PL_OVERLAY_API int32_t pl_overlay_set_raw_rgba(
    const uint8_t* rgba,
    uint32_t width,
    uint32_t height);

// Polls one pending system or overlay event. Returns 1 if an event was written, 0 if queue empty.
PL_OVERLAY_API int32_t pl_overlay_poll_event(PlOverlayEvent* out_event);

#ifdef __cplusplus
}
#endif
