#define PYROLINKVR_OVERLAY_EXPORTS
#include "pyrolinkvr_overlay.h"

#include <openvr.h>
#include <cstring>

#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3d11.h>
#include <string>
#else
#include <dlfcn.h>
#endif

namespace {

using PfnVRInitInternal2 = uint32_t(VR_CALLTYPE*)(vr::EVRInitError*, vr::EVRApplicationType, const char*);
using PfnVRShutdownInternal = void(VR_CALLTYPE*)();
using PfnVRGetGenericInterface = void*(VR_CALLTYPE*)(const char*, vr::EVRInitError*);

#ifdef _WIN32
HMODULE g_openvr_lib = nullptr;
ID3D11Device* g_d3d_device = nullptr;
ID3D11DeviceContext* g_d3d_context = nullptr;
ID3D11Texture2D* g_d3d_tex = nullptr;
uint32_t g_tex_w = 0;
uint32_t g_tex_h = 0;

std::wstring Utf8ToWide(const char* utf8)
{
    if (!utf8 || !utf8[0]) return {};
    int len = MultiByteToWideChar(CP_UTF8, 0, utf8, -1, nullptr, 0);
    if (len <= 1) return {};
    std::wstring out(static_cast<size_t>(len - 1), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, utf8, -1, out.data(), len);
    return out;
}

bool EnsureD3D11Texture(uint32_t w, uint32_t h)
{
    if (g_d3d_tex && g_tex_w == w && g_tex_h == h) return true;
    if (g_d3d_tex) { g_d3d_tex->Release(); g_d3d_tex = nullptr; }

    if (!g_d3d_device) {
        D3D_FEATURE_LEVEL levels[] = { D3D_FEATURE_LEVEL_11_0 };
        HRESULT hr = D3D11CreateDevice(
            nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            levels, 1, D3D11_SDK_VERSION,
            &g_d3d_device, nullptr, &g_d3d_context);
        if (FAILED(hr) || !g_d3d_device || !g_d3d_context) {
            if (g_d3d_context) { g_d3d_context->Release(); g_d3d_context = nullptr; }
            if (g_d3d_device)  { g_d3d_device->Release();  g_d3d_device  = nullptr; }
            return false;
        }
    }

    D3D11_TEXTURE2D_DESC desc{};
    desc.Width = w;
    desc.Height = h;
    desc.MipLevels = 1;
    desc.ArraySize = 1;
    desc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    desc.SampleDesc.Count = 1;
    desc.Usage = D3D11_USAGE_DEFAULT;
    desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;

    HRESULT hr = g_d3d_device->CreateTexture2D(&desc, nullptr, &g_d3d_tex);
    if (FAILED(hr) || !g_d3d_tex) {
        g_d3d_tex = nullptr;
        return false;
    }
    g_tex_w = w;
    g_tex_h = h;
    return true;
}

void ReleaseD3D11()
{
    if (g_d3d_tex)     { g_d3d_tex->Release();     g_d3d_tex     = nullptr; }
    if (g_d3d_context) { g_d3d_context->Release(); g_d3d_context = nullptr; }
    if (g_d3d_device)  { g_d3d_device->Release();  g_d3d_device  = nullptr; }
    g_tex_w = 0;
    g_tex_h = 0;
}
#else
void* g_openvr_lib = nullptr;
#endif

PfnVRInitInternal2 g_vr_init2 = nullptr;
PfnVRShutdownInternal g_vr_shutdown = nullptr;
PfnVRGetGenericInterface g_vr_get_iface = nullptr;

vr::IVRSystem* g_vr = nullptr;
vr::IVROverlay* g_overlay = nullptr;
vr::VROverlayHandle_t g_main = vr::k_ulOverlayHandleInvalid;
vr::VROverlayHandle_t g_thumb = vr::k_ulOverlayHandleInvalid;
uint32_t g_width = 1280;
uint32_t g_height = 800;

bool LoadOpenVrApi(const char* explicit_path)
{
    if (g_openvr_lib && g_vr_init2 && g_vr_shutdown && g_vr_get_iface) {
        return true;
    }

#ifdef _WIN32
    auto try_load = [](const char* path) -> HMODULE {
        if (!path || !path[0]) return nullptr;
        std::wstring wpath = Utf8ToWide(path);
        return wpath.empty() ? nullptr : ::LoadLibraryW(wpath.c_str());
    };
    g_openvr_lib = try_load(explicit_path);
    if (!g_openvr_lib) g_openvr_lib = ::LoadLibraryW(L"openvr_api.dll");
    if (!g_openvr_lib) return false;

    g_vr_init2 = reinterpret_cast<PfnVRInitInternal2>(::GetProcAddress(g_openvr_lib, "VR_InitInternal2"));
    g_vr_shutdown = reinterpret_cast<PfnVRShutdownInternal>(::GetProcAddress(g_openvr_lib, "VR_ShutdownInternal"));
    g_vr_get_iface = reinterpret_cast<PfnVRGetGenericInterface>(::GetProcAddress(g_openvr_lib, "VR_GetGenericInterface"));
#else
    auto try_load = [](const char* path) -> void* {
        if (!path || !path[0]) return nullptr;
        return ::dlopen(path, RTLD_NOW | RTLD_LOCAL);
    };
    g_openvr_lib = try_load(explicit_path);
    if (!g_openvr_lib) g_openvr_lib = try_load("libopenvr_api.so");
    if (!g_openvr_lib) return false;

    g_vr_init2 = reinterpret_cast<PfnVRInitInternal2>(::dlsym(g_openvr_lib, "VR_InitInternal2"));
    g_vr_shutdown = reinterpret_cast<PfnVRShutdownInternal>(::dlsym(g_openvr_lib, "VR_ShutdownInternal"));
    g_vr_get_iface = reinterpret_cast<PfnVRGetGenericInterface>(::dlsym(g_openvr_lib, "VR_GetGenericInterface"));
#endif

    if (!g_vr_init2 || !g_vr_shutdown || !g_vr_get_iface) {
#ifdef _WIN32
        ::FreeLibrary(g_openvr_lib);
#else
        ::dlclose(g_openvr_lib);
#endif
        g_openvr_lib = nullptr;
        g_vr_init2 = nullptr;
        g_vr_shutdown = nullptr;
        g_vr_get_iface = nullptr;
        return false;
    }
    return true;
}

} // namespace

extern "C" {

PL_OVERLAY_API int32_t pl_overlay_init(
    const char* key,
    const char* friendly_name,
    const char* thumb_png_path,
    const char* openvr_api_path,
    float width_meters,
    uint32_t pixel_width,
    uint32_t pixel_height)
{
    if (g_vr != nullptr && g_overlay != nullptr) {
        return 1;
    }
    if (!key || !friendly_name || pixel_width == 0 || pixel_height == 0) {
        return 0;
    }
    if (!LoadOpenVrApi(openvr_api_path)) {
        return 0;
    }

    vr::EVRInitError err = vr::VRInitError_None;
    g_vr_init2(&err, vr::VRApplication_Overlay, nullptr);
    if (err != vr::VRInitError_None) {
        return 0;
    }

    g_vr = static_cast<vr::IVRSystem*>(g_vr_get_iface(vr::IVRSystem_Version, &err));
    if (err != vr::VRInitError_None || !g_vr) {
        g_vr_shutdown();
        g_vr = nullptr;
        return 0;
    }

    g_overlay = static_cast<vr::IVROverlay*>(g_vr_get_iface(vr::IVROverlay_Version, &err));
    if (err != vr::VRInitError_None || !g_overlay) {
        g_vr_shutdown();
        g_vr = nullptr;
        g_overlay = nullptr;
        return 0;
    }

    g_width = pixel_width;
    g_height = pixel_height;

    vr::EVROverlayError oerr = g_overlay->CreateDashboardOverlay(
        key, friendly_name, &g_main, &g_thumb);
    if (oerr != vr::VROverlayError_None) {
        g_vr_shutdown();
        g_vr = nullptr;
        g_overlay = nullptr;
        g_main = vr::k_ulOverlayHandleInvalid;
        g_thumb = vr::k_ulOverlayHandleInvalid;
        return 0;
    }

    if (thumb_png_path && thumb_png_path[0] != '\0') {
        g_overlay->SetOverlayFromFile(g_thumb, thumb_png_path);
    }

    g_overlay->SetOverlayWidthInMeters(g_main, width_meters > 0.1f ? width_meters : 2.2f);
    g_overlay->SetOverlayInputMethod(g_main, vr::VROverlayInputMethod_Mouse);

    vr::HmdVector2_t scale{static_cast<float>(g_width), static_cast<float>(g_height)};
    g_overlay->SetOverlayMouseScale(g_main, &scale);

    return 1;
}

PL_OVERLAY_API void pl_overlay_shutdown(void)
{
    if (g_vr != nullptr) {
        if (g_overlay != nullptr) {
            if (g_main != vr::k_ulOverlayHandleInvalid) {
                g_overlay->DestroyOverlay(g_main);
            }
            if (g_thumb != vr::k_ulOverlayHandleInvalid) {
                g_overlay->DestroyOverlay(g_thumb);
            }
        }
        g_main = vr::k_ulOverlayHandleInvalid;
        g_thumb = vr::k_ulOverlayHandleInvalid;
        if (g_vr_shutdown) {
            g_vr_shutdown();
        }
        g_vr = nullptr;
        g_overlay = nullptr;
    }
#ifdef _WIN32
    ReleaseD3D11();
#endif
}

PL_OVERLAY_API int32_t pl_overlay_is_visible(void)
{
    if (!g_vr || !g_overlay || g_main == vr::k_ulOverlayHandleInvalid) {
        return 0;
    }
    return g_overlay->IsOverlayVisible(g_main) ? 1 : 0;
}

PL_OVERLAY_API int32_t pl_overlay_set_raw_rgba(
    const uint8_t* rgba,
    uint32_t width,
    uint32_t height)
{
    if (!g_vr || !g_overlay || g_main == vr::k_ulOverlayHandleInvalid || !rgba) {
        return 0;
    }

#ifdef _WIN32
    if (EnsureD3D11Texture(width, height)) {
        g_d3d_context->UpdateSubresource(g_d3d_tex, 0, nullptr, rgba, width * 4, 0);
        g_d3d_context->Flush();
        vr::Texture_t tex{};
        tex.handle = g_d3d_tex;
        tex.eType = vr::TextureType_DirectX;
        tex.eColorSpace = vr::ColorSpace_Auto;
        vr::EVROverlayError err = g_overlay->SetOverlayTexture(g_main, &tex);
        return (err == vr::VROverlayError_None) ? 1 : 0;
    }
#endif

    vr::EVROverlayError err = g_overlay->SetOverlayRaw(
        g_main, const_cast<uint8_t*>(rgba), width, height, 4);
    return (err == vr::VROverlayError_None) ? 1 : 0;
}

PL_OVERLAY_API int32_t pl_overlay_poll_event(PlOverlayEvent* out_event)
{
    if (!g_vr || !out_event) {
        return 0;
    }
    std::memset(out_event, 0, sizeof(*out_event));

    // 1. Always check VRSystem events first so VREvent_Quit is never delayed.
    // Do NOT detach on VREvent_ProcessQuit: SteamVR broadcasts that when helper
    // processes such as vrstartup.exe exit normally after boot.
    vr::VREvent_t sys_ev{};
    while (g_vr->PollNextEvent(&sys_ev, sizeof(sys_ev))) {
        if (sys_ev.eventType == vr::VREvent_Quit ||
            sys_ev.eventType == vr::VREvent_DriverRequestedQuit) {
            out_event->kind = 4; // quit
            return 1;
        }
    }

    // 2. Poll overlay mouse & visibility events.
    if (g_overlay && g_main != vr::k_ulOverlayHandleInvalid) {
        vr::VREvent_t ov_ev{};
        while (g_overlay->PollNextOverlayEvent(g_main, &ov_ev, sizeof(ov_ev))) {
            switch (ov_ev.eventType) {
                case vr::VREvent_MouseMove:
                    out_event->kind = 1;
                    out_event->x = ov_ev.data.mouse.x;
                    out_event->y = static_cast<float>(g_height) - ov_ev.data.mouse.y;
                    return 1;
                case vr::VREvent_MouseButtonDown:
                    if (ov_ev.data.mouse.button == vr::VRMouseButton_Left) {
                        out_event->kind = 2;
                        out_event->x = ov_ev.data.mouse.x;
                        out_event->y = static_cast<float>(g_height) - ov_ev.data.mouse.y;
                        return 1;
                    }
                    break;
                case vr::VREvent_MouseButtonUp:
                    if (ov_ev.data.mouse.button == vr::VRMouseButton_Left) {
                        out_event->kind = 3;
                        out_event->x = ov_ev.data.mouse.x;
                        out_event->y = static_cast<float>(g_height) - ov_ev.data.mouse.y;
                        return 1;
                    }
                    break;
                case vr::VREvent_OverlayShown:
                    out_event->kind = 5;
                    return 1;
                case vr::VREvent_OverlayHidden:
                    out_event->kind = 6;
                    return 1;
                default:
                    break;
            }
        }
    }
    return 0;
}

} // extern "C"
