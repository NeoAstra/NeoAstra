#pragma once

#include <gio/gio.h>
#include <glib.h>

// What the choice of the renderer of GTK depends on, read once GTK has opened its display.
struct neo_gtk_renderer_facts {
    const char* gsk_renderer{};      // GSK_RENDERER, or null when it is not set.
    unsigned gtk_minor_version{};
    bool gtk_initialized_before{};   // By the application that hosts NeoAstra, which has chosen the renderer of its windows.
    bool wayland{};
    bool nvidia_driver_loaded{};
};

// GTK 4.16 and later draw windows with Vulkan on Wayland, and with GL on X11. The Vulkan renderer refuses the DMA-BUF
// formats of the NVIDIA driver (its compressed modifiers) in which WebKitGTK hands each frame of a page: GTK then reads
// the whole frame back to memory and uploads it again, on its main thread, at every frame. GL imports those frames as
// they are. A renderer that GSK_RENDERER names, even "vulkan", stays the one of the user; an empty one names none and
// GTK ignores it. Returns the renderer to name in GSK_RENDERER, or null to leave the variable alone.
inline const char* neo_gtk_renderer_override(const neo_gtk_renderer_facts& facts) noexcept {
    if ((facts.gsk_renderer != nullptr && *facts.gsk_renderer != '\0') || facts.gtk_initialized_before || !facts.wayland ||
        !facts.nvidia_driver_loaded || facts.gtk_minor_version < 16)
        return nullptr;
    // Up to GTK 4.18, ngl names the GL renderer, and gl the old one or a warning. From GTK 4.20 on, gl names it and ngl
    // draws a warning. 4.19 is a development series.
    return facts.gtk_minor_version < 20 ? "ngl" : "gl";
}

// The kernel modules of the NVIDIA driver, proprietary or open, are loaded as soon as it drives a GPU, of a laptop
// with two GPUs too. Nouveau loads neither.
inline bool neo_nvidia_driver_loaded() noexcept {
    return g_file_test("/sys/module/nvidia_drm", G_FILE_TEST_IS_DIR) || g_file_test("/proc/driver/nvidia/version", G_FILE_TEST_EXISTS);
}

struct neo_webkit_dmabuf_facts {
    const char* variable{};  // WEBKIT_DISABLE_DMABUF_RENDERER, or null when it is not set.
    bool wayland{};
    const char* desktop{};   // XDG_CURRENT_DESKTOP, or null when it is not set.
    unsigned webkit_major_version{};
    unsigned webkit_minor_version{};
};

// On KDE Plasma Wayland with WebKitGTK 2.54 a window can stop painting while its page runs, unless the DMABUF renderer
// of WebKitGTK is off: https://github.com/CodeAlta/CodeAlta/issues/706. Remove once a fixed WebKitGTK is known. A value
// of the variable, "0" or an empty one too, is the choice of the user.
inline bool neo_webkit_disable_dmabuf(const neo_webkit_dmabuf_facts& facts) noexcept {
    if (facts.variable != nullptr || !facts.wayland || facts.desktop == nullptr ||
        facts.webkit_major_version != 2 || facts.webkit_minor_version != 54)
        return false;
    // XDG_CURRENT_DESKTOP is a list separated by colons.
    for (const char* name = facts.desktop;;) {
        const auto* end = name;
        while (*end != '\0' && *end != ':') ++end;
        if (end - name == 3 && g_ascii_strncasecmp(name, "KDE", 3) == 0) return true;
        if (*end == '\0') return false;
        name = end + 1;
    }
}

// An application that opens an address gets the environment of this process, without the renderers that NeoAstra chose
// for its own windows: the same name means another renderer, or a warning, in another version of GTK, and the web views
// of another application need no workaround of ours. Null when neither variable is NeoAstra's. The caller releases the
// context.
inline GAppLaunchContext* neo_external_launch_context(bool renderer_set_by_neoastra, bool dmabuf_set_by_neoastra) noexcept {
    if (!renderer_set_by_neoastra && !dmabuf_set_by_neoastra) return nullptr;
    auto* context = g_app_launch_context_new();
    if (renderer_set_by_neoastra) g_app_launch_context_unsetenv(context, "GSK_RENDERER");
    if (dmabuf_set_by_neoastra) g_app_launch_context_unsetenv(context, "WEBKIT_DISABLE_DMABUF_RENDERER");
    return context;
}
