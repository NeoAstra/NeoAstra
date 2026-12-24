#include "neoastra.h"
#include "../src/linux/gtk_permissions.hpp"
#include "../src/linux/gtk_renderer.hpp"
#include "../src/linux/user_data_root_paths.hpp"

#include <gtk/gtk.h>
#include <webkit/webkit.h>

#ifdef NDEBUG
#undef NDEBUG
#endif
#include <algorithm>
#include <atomic>
#include <cassert>
#include <chrono>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <string>
#include <system_error>
#include <thread>
#include <unistd.h>
#include <utility>
#include <vector>

namespace {

struct completion {
    bool done{};
    neoastra_result_t result{NEOASTRA_ERROR_UNKNOWN};
    void* value{};
    std::string text;
};

neoastra_string_view_t string_view(const std::string& value) {
    return {reinterpret_cast<const uint8_t*>(value.data()), value.size()};
}

// The application is attached, so the tests iterate the main context that delivers native completions.
template<typename TCondition> void wait_until(TCondition&& condition) {
    const auto deadline = g_get_monotonic_time() + 60 * G_USEC_PER_SEC;
    while (!condition()) {
        assert(g_get_monotonic_time() < deadline);
        if (!g_main_context_iteration(nullptr, FALSE)) g_usleep(1000);
    }
}

void wait_for(const completion& state) { wait_until([&] { return state.done; }); }

void complete(void* context, neoastra_result_t result, void* value) {
    auto* state = static_cast<completion*>(context);
    state->result = result;
    state->value = value;
    state->done = true;
}

void NEOASTRA_CALL environment_created(void* context, neoastra_result_t result, neoastra_environment_t* value, const neoastra_error_t*) { complete(context, result, value); }
void NEOASTRA_CALL profile_created(void* context, neoastra_result_t result, neoastra_profile_t* value, const neoastra_error_t*) { complete(context, result, value); }
void NEOASTRA_CALL view_created(void* context, neoastra_result_t result, neoastra_view_t* value, const neoastra_error_t*) { complete(context, result, value); }
void NEOASTRA_CALL operation_completed(void* context, neoastra_result_t result, const neoastra_error_t*) { complete(context, result, nullptr); }

void NEOASTRA_CALL cookies_read(void* context, neoastra_result_t result, neoastra_buffer_t* buffer, const neoastra_error_t*) {
    auto* state = static_cast<completion*>(context);
    if (buffer) {
        state->text.assign(reinterpret_cast<const char*>(neoastra_buffer_get_data(buffer)), static_cast<size_t>(neoastra_buffer_get_length(buffer)));
        neoastra_buffer_release(buffer);
    }
    complete(context, result, nullptr);
}

completion start_environment(neoastra_app_t* app, const std::string& user_data_root, bool private_mode) {
    neoastra_environment_options_t options{};
    options.size = sizeof(options);
    options.version = 1;
    if (!user_data_root.empty()) options.user_data_root = string_view(user_data_root);
    options.private_mode = private_mode ? 1 : 0;
    completion state;
    assert(neoastra_environment_create_async(app, &options, environment_created, &state, nullptr, nullptr) == NEOASTRA_OK);
    wait_for(state);
    return state;
}

neoastra_environment_t* create_environment(neoastra_app_t* app, const std::string& user_data_root, bool private_mode = false) {
    const auto state = start_environment(app, user_data_root, private_mode);
    assert(state.result == NEOASTRA_OK && state.value != nullptr);
    return static_cast<neoastra_environment_t*>(state.value);
}

// Starts deleting a root. A start that is refused sets the completion to its result.
neoastra_result_t start_deletion(neoastra_app_t* app, const std::string& user_data_root, completion& state) {
    const auto result = neoastra_app_delete_user_data_root_async(app, string_view(user_data_root), operation_completed, &state, nullptr, nullptr);
    if (result != NEOASTRA_OK) { state.result = result; state.done = true; }
    return result;
}

neoastra_result_t delete_root(neoastra_app_t* app, const std::string& user_data_root) {
    completion state;
    if (start_deletion(app, user_data_root, state) == NEOASTRA_OK) wait_for(state);
    return state.result;
}

neoastra_profile_t* create_profile(neoastra_environment_t* environment, bool ephemeral = false) {
    neoastra_profile_options_t options{};
    options.size = sizeof(options);
    options.version = 1;
    options.ephemeral = ephemeral ? 1 : 0;
    completion state;
    assert(neoastra_environment_create_profile_async(environment, &options, profile_created, &state, nullptr, nullptr) == NEOASTRA_OK);
    wait_for(state);
    assert(state.result == NEOASTRA_OK && state.value != nullptr);
    return static_cast<neoastra_profile_t*>(state.value);
}

neoastra_window_t* create_window(neoastra_app_t* app) {
    neoastra_window_options_t options{};
    options.size = sizeof(options);
    options.version = 1;
    options.bounds = {100, 100, 640, 480};
    options.flags = 3;
    neoastra_window_t* window = nullptr;
    assert(neoastra_app_create_window(app, &options, &window, nullptr) == NEOASTRA_OK && window != nullptr);
    return window;
}

neoastra_view_t* create_view(neoastra_environment_t* environment, neoastra_window_t* window, neoastra_profile_t* profile = nullptr) {
    neoastra_view_options_t options{};
    options.size = sizeof(options);
    options.version = 1;
    options.profile = profile;
    options.window = window;
    options.fill_parent = 1;
    completion state;
    assert(neoastra_environment_create_view_async(environment, &options, view_created, &state, nullptr, nullptr) == NEOASTRA_OK);
    wait_for(state);
    assert(state.result == NEOASTRA_OK && state.value != nullptr);
    return static_cast<neoastra_view_t*>(state.value);
}

WebKitWebView* web_view(neoastra_view_t* view) {
    neoastra_native_handle_t handle{};
    handle.size = sizeof(handle);
    handle.version = 1;
    assert(neoastra_view_get_native_handle(view, NEOASTRA_NATIVE_HANDLE_WEBKITGTK_WEBVIEW, &handle) == NEOASTRA_OK);
    return WEBKIT_WEB_VIEW(handle.value);
}

GtkWindow* gtk_window(neoastra_window_t* window) {
    neoastra_native_handle_t handle{};
    handle.size = sizeof(handle);
    handle.version = 1;
    assert(neoastra_window_get_native_handle(window, NEOASTRA_NATIVE_HANDLE_GTK_WINDOW, &handle) == NEOASTRA_OK);
    return GTK_WINDOW(handle.value);
}

// GTK draws with GL instead of Vulkan on Wayland where the NVIDIA driver is loaded, whose DMA-BUF frames Vulkan would
// read back to memory at every frame. GTK before 4.16 and on X11 draws with GL by itself. The renderer that GSK_RENDERER
// names is the one of the user, and so are those of an application that initialized GTK before NeoAstra.
void test_renderer_is_gl_on_wayland_with_the_nvidia_driver() {
    const auto renderer = [](const char* variable, unsigned minor, bool initialized_before, bool wayland, bool nvidia) {
        return neo_gtk_renderer_override({variable, minor, initialized_before, wayland, nvidia});
    };
    assert(g_strcmp0(renderer(nullptr, 22, false, true, true), "gl") == 0);
    assert(g_strcmp0(renderer(nullptr, 20, false, true, true), "gl") == 0);
    // GTK 4.18 warns that gl named the old GL renderer, which it has removed, and 4.16 still draws with that one.
    assert(g_strcmp0(renderer(nullptr, 19, false, true, true), "ngl") == 0);
    assert(g_strcmp0(renderer(nullptr, 18, false, true, true), "ngl") == 0);
    assert(g_strcmp0(renderer(nullptr, 17, false, true, true), "ngl") == 0);
    assert(g_strcmp0(renderer(nullptr, 16, false, true, true), "ngl") == 0);
    assert(renderer(nullptr, 14, false, true, true) == nullptr);
    // GTK ignores an empty variable.
    assert(g_strcmp0(renderer("", 22, false, true, true), "gl") == 0);
    assert(renderer(nullptr, 22, false, true, false) == nullptr);
    assert(renderer(nullptr, 22, false, false, true) == nullptr);
    assert(renderer(nullptr, 22, true, true, true) == nullptr);
    assert(renderer("vulkan", 22, false, true, true) == nullptr);
    assert(renderer("cairo", 22, false, true, true) == nullptr);
}

// The DMABUF renderer of WebKitGTK is turned off only where it freezes windows: KDE, Wayland, WebKitGTK 2.54. A value
// of the variable, "0" and "" too, is the choice of the user.
void test_dmabuf_renderer_is_off_on_kde_wayland_with_webkitgtk_2_54() {
    const auto disable = [](const char* variable, bool wayland, const char* desktop, unsigned major, unsigned minor) {
        return neo_webkit_disable_dmabuf({variable, wayland, desktop, major, minor});
    };
    assert(disable(nullptr, true, "KDE", 2, 54));
    assert(disable(nullptr, true, "ubuntu:KDE", 2, 54));
    assert(disable(nullptr, true, "kde", 2, 54));
    assert(!disable("1", true, "KDE", 2, 54));
    assert(!disable("0", true, "KDE", 2, 54));
    assert(!disable("", true, "KDE", 2, 54));
    assert(!disable(nullptr, false, "KDE", 2, 54));
    assert(!disable(nullptr, true, "GNOME", 2, 54));
    assert(!disable(nullptr, true, "NotKDE", 2, 54));
    assert(!disable(nullptr, true, nullptr, 2, 54));
    assert(!disable(nullptr, true, "KDE", 2, 52));
    assert(!disable(nullptr, true, "KDE", 2, 56));
    assert(!disable(nullptr, true, "KDE", 3, 54));
}

bool environment_has(const gchar* const* environment, const char* name) {
    for (auto* entry = environment; entry && *entry; ++entry)
        if (g_str_has_prefix(*entry, name) && (*entry)[strlen(name)] == '=') return true;
    return false;
}

// The applications that NeoAstra opens addresses with do not get the renderers it chose: in another version of GTK, the
// same name is another renderer or a warning, and their web views need no workaround of ours. A renderer of the user is
// theirs to pass on.
void test_opened_applications_do_not_get_the_renderer_of_neoastra() {
    auto* before = g_strdup(g_getenv("GSK_RENDERER"));
    auto* dmabuf_before = g_strdup(g_getenv("WEBKIT_DISABLE_DMABUF_RENDERER"));
    g_setenv("GSK_RENDERER", "gl", TRUE);
    g_setenv("WEBKIT_DISABLE_DMABUF_RENDERER", "1", TRUE);
    assert(neo_external_launch_context(false, false) == nullptr);
    for (const bool renderer_set : {false, true})
        for (const bool dmabuf_set : {false, true}) {
            if (!renderer_set && !dmabuf_set) continue;
            auto* context = neo_external_launch_context(renderer_set, dmabuf_set);
            assert(context != nullptr);
            auto* environment = g_app_launch_context_get_environment(context);
            assert(environment_has(environment, "GSK_RENDERER") == !renderer_set);
            assert(environment_has(environment, "WEBKIT_DISABLE_DMABUF_RENDERER") == !dmabuf_set);
            assert(environment_has(environment, "XDG_DATA_HOME"));
            g_strfreev(environment);
            g_object_unref(context);
        }
    if (before) g_setenv("GSK_RENDERER", before, TRUE);
    else g_unsetenv("GSK_RENDERER");
    if (dmabuf_before) g_setenv("WEBKIT_DISABLE_DMABUF_RENDERER", dmabuf_before, TRUE);
    else g_unsetenv("WEBKIT_DISABLE_DMABUF_RENDERER");
    g_free(before);
    g_free(dmabuf_before);
}

int gsk_warnings{};
GLogWriterOutput count_gsk_warnings(GLogLevelFlags level, const GLogField* fields, gsize count, gpointer data) {
    if (level & (G_LOG_LEVEL_WARNING | G_LOG_LEVEL_CRITICAL))
        for (gsize index = 0; index < count; ++index)
            if (g_str_equal(fields[index].key, "GLIB_DOMAIN") && fields[index].length < 0 && g_str_equal(static_cast<const char*>(fields[index].value), "Gsk")) ++gsk_warnings;
    return g_log_writer_default(level, fields, count, data);
}

// The renderer is chosen once GTK has opened its display, before the first window. `before` is GSK_RENDERER before the
// attach. A window of a session on Wayland with the NVIDIA driver and GTK 4.16 or later draws with GL, without a warning.
void test_windows_draw_with_the_renderer_chosen_for_them(neoastra_app_t* app, const char* before) {
    const auto minor = gtk_get_minor_version();
    auto* display = gdk_display_get_default();
    const auto wayland_type = g_type_from_name("GdkWaylandDisplay");
    const bool wayland = display && wayland_type && G_TYPE_CHECK_INSTANCE_TYPE(display, wayland_type);
    const bool chosen = wayland && neo_nvidia_driver_loaded() && minor >= 16 && (!before || !*before);
    assert(g_strcmp0(g_getenv("GSK_RENDERER"), chosen ? (minor >= 20 ? "gl" : "ngl") : before) == 0);
    if (!chosen) {
        std::fprintf(stderr, "SKIP the renderer of windows: NeoAstra chooses none here (GTK 4.%u, %s, NVIDIA driver %s, GSK_RENDERER %s)\n",
            minor, wayland ? "Wayland" : "not Wayland", neo_nvidia_driver_loaded() ? "loaded" : "not loaded", before ? before : "not set");
        return;
    }
    const auto warnings = gsk_warnings;
    auto* window = create_window(app);
    auto* host = gtk_window(window);
    assert(neoastra_window_show(window) == NEOASTRA_OK);
    wait_until([&] { return gtk_widget_get_width(GTK_WIDGET(host)) > 0; });
    auto* renderer = gtk_native_get_renderer(GTK_NATIVE(host));
    assert(renderer != nullptr);
    // Up to GTK 4.17 GskGLRenderer is the old GL renderer, and GskNglRenderer the one of ngl.
    assert(g_str_equal(G_OBJECT_TYPE_NAME(renderer), minor >= 18 ? "GskGLRenderer" : "GskNglRenderer"));
    assert(gsk_warnings == warnings);
    neoastra_window_release(window);
}

// A window reports the size it has. The size it was asked for is what it starts with: once it is on screen GTK lays
// it out, and the user, a screen, or a size limit can give it another size. The backend used to wait for the width and
// height properties of the window, which a GTK 4 window does not have, and kept reporting the size it had asked for.
void test_window_reports_the_size_it_has(neoastra_app_t* app) {
    auto* window = create_window(app);
    auto* host = gtk_window(window);
    neoastra_rect_t bounds{};
    assert(neoastra_window_get_bounds(window, &bounds) == NEOASTRA_OK && bounds.width == 640 && bounds.height == 480);
    double scale_factor{};
    assert(neoastra_window_get_scale_factor(window, &scale_factor) == NEOASTRA_OK);
    assert(scale_factor == gtk_widget_get_scale_factor(GTK_WIDGET(host)));
    assert(neoastra_window_show(window) == NEOASTRA_OK);
    wait_until([&] { return gtk_widget_get_width(GTK_WIDGET(host)) > 0; });
    // A size the window takes without being asked through this library is what dragging an edge gives it.
    gtk_window_set_default_size(host, 700, 500);
    wait_until([&] { return gtk_widget_get_width(GTK_WIDGET(host)) == 700 && gtk_widget_get_height(GTK_WIDGET(host)) == 500; });
    wait_until([&] { return neoastra_window_get_bounds(window, &bounds) == NEOASTRA_OK && bounds.width == 700 && bounds.height == 500; });
    // A size asked for through the library is the one reported once the window has it.
    assert(neoastra_window_set_bounds(window, {bounds.x, bounds.y, 520, 420}) == NEOASTRA_OK);
    wait_until([&] { return gtk_widget_get_width(GTK_WIDGET(host)) == 520 && gtk_widget_get_height(GTK_WIDGET(host)) == 420; });
    assert(neoastra_window_get_bounds(window, &bounds) == NEOASTRA_OK && bounds.width == 520 && bounds.height == 420);
    // A hidden window keeps the size it had, and takes a size it is asked for when it is shown again.
    assert(neoastra_window_hide(window) == NEOASTRA_OK);
    assert(neoastra_window_set_bounds(window, {bounds.x, bounds.y, 600, 450}) == NEOASTRA_OK);
    assert(neoastra_window_get_bounds(window, &bounds) == NEOASTRA_OK && bounds.width == 600 && bounds.height == 450);
    assert(neoastra_window_show(window) == NEOASTRA_OK);
    wait_until([&] { return gtk_widget_get_width(GTK_WIDGET(host)) == 600 && gtk_widget_get_height(GTK_WIDGET(host)) == 450; });
    assert(neoastra_window_get_bounds(window, &bounds) == NEOASTRA_OK && bounds.width == 600 && bounds.height == 450);
    neoastra_window_release(window);
}

// A GTK window has one child, so the views of a window share a stack that the window keeps. A view that goes away
// has to leave the stack, or its widget is freed a second time when the window hosts the next view or closes.
void test_view_leaves_its_window(neoastra_app_t* app) {
    auto* environment = create_environment(app, "", true);
    auto* window = create_window(app);
    auto* host = gtk_window(window);
    GtkWidget* stack = nullptr;
    for (int index = 0; index < 2; index++) {
        auto* view = create_view(environment, window);
        // The window gets its stack with its first view and keeps it for the next one.
        assert(GTK_IS_OVERLAY(gtk_window_get_child(host)));
        assert(stack == nullptr || stack == gtk_window_get_child(host));
        stack = gtk_window_get_child(host);
        assert(gtk_widget_get_parent(GTK_WIDGET(web_view(view))) == stack);
        neoastra_view_release(view);
        assert(gtk_window_get_child(host) == stack);
        assert(gtk_widget_get_first_child(stack) == nullptr);
    }
    neoastra_window_release(window);
    neoastra_environment_release(environment);
}

struct releasing_drop_events { neoastra_view_t* view{}; unsigned messages{}; };
void NEOASTRA_CALL release_view_from_drop(void* context, const neoastra_event_t* event) {
    auto* events = static_cast<releasing_drop_events*>(context);
    if (event->header.type != NEOASTRA_EVENT_MESSAGE_RECEIVED) return;
    ++events->messages;
    if (auto* view = std::exchange(events->view, nullptr)) neoastra_view_release(view);
}

// One native drop reports its paths and its links separately. Releasing the caller's last view reference in the first
// notification must not free the view before the native handler reports the second one and finishes its cleanup.
void test_view_can_be_released_from_a_multi_event_drop(neoastra_app_t* app) {
    auto* environment = create_environment(app, "", true);
    auto* window = create_window(app);
    auto* view = create_view(environment, window);
    auto* native = WEBKIT_WEB_VIEW(g_object_ref(web_view(view)));
    auto* controllers = gtk_widget_observe_controllers(GTK_WIDGET(native));
    GtkDropTarget* target{};
    for (guint index = 0; index < g_list_model_get_n_items(controllers); ++index) {
        auto* controller = g_list_model_get_item(controllers, index);
        if (GTK_IS_DROP_TARGET(controller) && g_signal_handler_find(controller, G_SIGNAL_MATCH_DATA, 0, 0, nullptr, nullptr, view)) target = GTK_DROP_TARGET(controller);
        else g_object_unref(controller);
    }
    g_object_unref(controllers);
    assert(target);
    releasing_drop_events events{view};
    assert(neoastra_view_set_event_callback(view, release_view_from_drop, &events) == NEOASTRA_OK);
    GFile* files[] = {g_file_new_for_path("/tmp/neoastra-drop-test.txt"), g_file_new_for_uri("https://neoastra.test/drop")};
    GValue value = G_VALUE_INIT;
    g_value_init(&value, GDK_TYPE_FILE_LIST);
    g_value_take_boxed(&value, gdk_file_list_new_from_array(files, 2));
    for (auto* file : files) g_object_unref(file);
    gboolean handled{};
    g_signal_emit_by_name(target, "drop", &value, 0.0, 0.0, &handled);
    assert(handled && events.view == nullptr && events.messages == 2);
    assert(g_object_get_data(G_OBJECT(native), "neoastra.native-view") == nullptr);
    g_value_unset(&value);
    g_object_unref(target);
    g_object_unref(native);
    neoastra_window_release(window);
    neoastra_environment_release(environment);
}

// Native handles are borrowed but a host may retain the GTK objects. Every signal and controller carrying a weak NeoAstra
// userdata pointer must be detached before the corresponding view is freed, even if a controller was removed by the host.
void test_retained_native_widgets_do_not_keep_freed_view_userdata(neoastra_app_t* app) {
    auto* environment = create_environment(app, "", true);
    auto* window = create_window(app);
    auto* view = create_view(environment, window);
    auto* native = WEBKIT_WEB_VIEW(g_object_ref(web_view(view)));
    auto* observed = gtk_widget_observe_controllers(GTK_WIDGET(native));
    std::vector<GtkEventController*> controllers;
    for (guint index = 0; index < g_list_model_get_n_items(observed); ++index) {
        auto* controller = GTK_EVENT_CONTROLLER(g_list_model_get_item(observed, index));
        if (g_signal_handler_find(controller, G_SIGNAL_MATCH_DATA, 0, 0, nullptr, nullptr, view)) {
            controllers.push_back(controller);
        } else g_object_unref(controller);
    }
    g_object_unref(observed);
    // The drop target, the key presses, and the releases of the keys that the host took.
    assert(controllers.size() == 3);
    for (auto* controller : controllers) gtk_widget_remove_controller(GTK_WIDGET(native), controller);
    neoastra_view_release(view);
    assert(g_object_get_data(G_OBJECT(native), "neoastra.native-view") == nullptr);
    assert(!g_signal_handler_find(native, G_SIGNAL_MATCH_DATA, 0, 0, nullptr, nullptr, view));
    assert(!g_signal_handler_find(webkit_web_view_get_back_forward_list(native), G_SIGNAL_MATCH_DATA, 0, 0, nullptr, nullptr, view));
    assert(!g_signal_handler_find(webkit_web_view_get_user_content_manager(native), G_SIGNAL_MATCH_DATA, 0, 0, nullptr, nullptr, view));
    for (auto* controller : controllers) {
        assert(!g_signal_handler_find(controller, G_SIGNAL_MATCH_DATA, 0, 0, nullptr, nullptr, view));
        g_object_unref(controller);
    }
    // Emissions on a retained widget no longer enter callbacks with freed userdata.
    g_object_notify(G_OBJECT(native), "title");
    g_signal_emit_by_name(native, "load-changed", WEBKIT_LOAD_FINISHED);
    g_object_unref(native);
    neoastra_window_release(window);
    neoastra_environment_release(environment);
}

void test_retained_history_list_detaches_when_the_widget_dies_first(neoastra_app_t* app) {
    auto* environment = create_environment(app, "", true);
    auto* window = create_window(app);
    auto* view = create_view(environment, window);
    auto* native = web_view(view);
    auto* history = WEBKIT_BACK_FORWARD_LIST(g_object_ref(webkit_web_view_get_back_forward_list(native)));
    auto* parent = gtk_widget_get_parent(GTK_WIDGET(native));
    assert(GTK_IS_OVERLAY(parent));
    gtk_overlay_remove_overlay(GTK_OVERLAY(parent), GTK_WIDGET(native));
    // The host removed the only widget reference; the backend's weak pointer is now null, but the history list still exists.
    neoastra_view_release(view);
    assert(!g_signal_handler_find(history, G_SIGNAL_MATCH_DATA, 0, 0, nullptr, nullptr, view));
    g_signal_emit_by_name(history, "changed", nullptr, nullptr);
    g_object_unref(history);
    neoastra_window_release(window);
    neoastra_environment_release(environment);
}

void NEOASTRA_CALL approve_retained_window_close(void* context, const neoastra_event_t* event) {
    if (event->header.type == NEOASTRA_EVENT_WINDOW_CLOSE_REQUESTED) {
        neoastra_decision_response_t response{};
        response.size = sizeof(response);
        response.version = 1;
        response.action = NEOASTRA_DECISION_ALLOW;
        assert(neoastra_decision_complete(event->decision, &response, nullptr) == NEOASTRA_OK);
    } else if (event->header.type == NEOASTRA_EVENT_WINDOW_CLOSED) {
        *static_cast<bool*>(context) = true;
    }
}

void test_retained_closed_window_does_not_write_to_freed_backend_state(neoastra_app_t* app) {
    auto* window = create_window(app);
    auto* native = GTK_WINDOW(g_object_ref(gtk_window(window)));
    bool closed{};
    assert(neoastra_app_set_event_callback(app, approve_retained_window_close, &closed) == NEOASTRA_OK);
    assert(neoastra_window_close(window) == NEOASTRA_OK);
    assert(closed);
    assert(neoastra_app_set_event_callback(app, nullptr, nullptr) == NEOASTRA_OK);
    assert(!g_signal_handler_find(native, G_SIGNAL_MATCH_DATA, 0, 0, nullptr, nullptr, window));
    neoastra_window_release(window);
    // Weak pointers must be unregistered before freeing gtk_window, even if a host retains the closed native window.
    g_object_unref(native);
}

struct releasing_resource {
    neoastra_view_t* view{};
    neoastra_environment_t* environment{};
    unsigned requests{}, releases{}, failures{};
    bool finished{};
};
void NEOASTRA_CALL release_resource_response(void* context) { ++static_cast<releasing_resource*>(context)->releases; }
neoastra_result_t NEOASTRA_CALL resource_disposes_owners(void* context, const neoastra_resource_request_t*, neoastra_resource_response_t* response) {
    auto* resource = static_cast<releasing_resource*>(context);
    ++resource->requests;
    static const std::string body = "<!doctype html><title>Retained request</title>";
    static const std::string mime = "text/html";
    response->status_code = 200;
    response->body_kind = NEOASTRA_RESOURCE_BODY_BYTES;
    response->bytes = reinterpret_cast<const uint8_t*>(body.data());
    response->byte_length = body.size();
    response->content_length = body.size();
    response->mime_type = string_view(mime);
    response->release = release_resource_response;
    response->release_context = resource;
    neoastra_view_release(std::exchange(resource->view, nullptr));
    neoastra_environment_release(std::exchange(resource->environment, nullptr));
    return NEOASTRA_OK;
}

// A provider may drop the last public references while its native request and response-release callback are still in use.
// A retained WebKit widget/context must also stop calling that provider once its NeoAstra environment is gone.
void test_resource_callback_can_release_its_view_and_environment(neoastra_app_t* app) {
    releasing_resource resource;
    const std::string name = "callback";
    neoastra_custom_scheme_t scheme{};
    scheme.size = sizeof(scheme);
    scheme.version = 1;
    scheme.name = string_view(name);
    scheme.flags = NEOASTRA_CUSTOM_SCHEME_HAS_AUTHORITY | NEOASTRA_CUSTOM_SCHEME_SECURE;
    scheme.resource_provider = resource_disposes_owners;
    scheme.resource_provider_context = &resource;
    neoastra_environment_options_t options{};
    options.size = sizeof(options);
    options.version = 1;
    options.private_mode = 1;
    options.custom_scheme_count = 1;
    options.custom_schemes = &scheme;
    options.custom_scheme_stride = sizeof(scheme);
    completion created;
    assert(neoastra_environment_create_async(app, &options, environment_created, &created, nullptr, nullptr) == NEOASTRA_OK);
    wait_for(created);
    assert(created.result == NEOASTRA_OK && created.value);
    resource.environment = static_cast<neoastra_environment_t*>(created.value);
    auto* window = create_window(app);
    resource.view = create_view(resource.environment, window);
    auto* native = WEBKIT_WEB_VIEW(g_object_ref(web_view(resource.view)));
    g_signal_connect(native, "load-changed", G_CALLBACK(+[](WebKitWebView*, WebKitLoadEvent event, void* context) {
        if (event == WEBKIT_LOAD_FINISHED) static_cast<releasing_resource*>(context)->finished = true;
    }), &resource);
    g_signal_connect(native, "load-failed", G_CALLBACK(+[](WebKitWebView*, WebKitLoadEvent, const char*, GError*, void* context) -> gboolean {
        ++static_cast<releasing_resource*>(context)->failures;
        return TRUE;
    }), &resource);
    webkit_web_view_load_uri(native, "callback://neoastra/first");
    wait_until([&] { return resource.finished && resource.releases != 0; });
    assert(resource.requests == 1 && resource.releases == 1 && resource.failures == 0);
    assert(!resource.view && !resource.environment);
    assert(g_object_get_data(G_OBJECT(native), "neoastra.native-view") == nullptr);
    webkit_web_view_load_uri(native, "callback://neoastra/after-disposal");
    wait_until([&] { return resource.failures != 0; });
    assert(resource.requests == 1 && resource.releases == 1);
    g_signal_handlers_disconnect_by_data(native, &resource);
    g_object_unref(native);
    neoastra_window_release(window);
}

// WebKitGTK stops on links with the Tab key unless it is told otherwise, and the setting of a view reaches its settings.
void test_tab_key_setting_reaches_the_view(neoastra_app_t* app) {
    auto* environment = create_environment(app, "", true);
    auto* window = create_window(app);
    auto* view = create_view(environment, window);
    auto* settings = webkit_web_view_get_settings(web_view(view));
    assert(webkit_settings_get_enable_tabs_to_links(settings));
    assert(neoastra_view_set_setting(view, NEOASTRA_VIEW_SETTING_TAB_FOCUSES_LINKS, 0) == NEOASTRA_OK);
    assert(!webkit_settings_get_enable_tabs_to_links(settings));
    assert(neoastra_view_set_setting(view, NEOASTRA_VIEW_SETTING_TAB_FOCUSES_LINKS, 1) == NEOASTRA_OK);
    assert(webkit_settings_get_enable_tabs_to_links(settings));
    neoastra_view_release(view);
    neoastra_window_release(window);
    neoastra_environment_release(environment);
}

// WebKitGTK before 2.46 gives a page no microphone or camera to ask for unless the setting is on, which it is for every view.
void test_media_capture_is_available_to_the_view(neoastra_app_t* app) {
    auto* environment = create_environment(app, "", true);
    auto* window = create_window(app);
    auto* view = create_view(environment, window);
    assert(webkit_settings_get_enable_media_stream(webkit_web_view_get_settings(web_view(view))));
    neoastra_view_release(view);
    neoastra_window_release(window);
    neoastra_environment_release(environment);
}

// What a view asked its host about capture, as the kind and the origin of each request, and what the test answers for
// each device.
struct capture_events {
    bool loaded{};
    std::vector<std::pair<uint64_t, std::string>> requests;
    neoastra_decision_action_t microphone{NEOASTRA_DECISION_ALLOW};
    neoastra_decision_action_t camera{NEOASTRA_DECISION_ALLOW};
};

void NEOASTRA_CALL record_capture_event(void* context, const neoastra_event_t* event) {
    auto* events = static_cast<capture_events*>(context);
    if (event->header.type == NEOASTRA_EVENT_NAVIGATION_COMPLETED) events->loaded = true;
    if (event->header.type != NEOASTRA_EVENT_PERMISSION_REQUESTED) return;
    std::string origin;
    if (event->uri.data) origin.assign(reinterpret_cast<const char*>(event->uri.data), static_cast<size_t>(event->uri.length));
    events->requests.emplace_back(event->value, origin);
    neoastra_decision_response_t response{};
    response.size = sizeof(response);
    response.version = 1;
    response.action = event->value == NEOASTRA_PERMISSION_MICROPHONE ? events->microphone
        : event->value == NEOASTRA_PERMISSION_CAMERA ? events->camera : NEOASTRA_DECISION_DENY;
    assert(neoastra_decision_complete(event->decision, &response, nullptr) == NEOASTRA_OK);
}

void NEOASTRA_CALL script_evaluated(void* context, neoastra_result_t result, neoastra_string_view_t value, const neoastra_error_t*) {
    auto* state = static_cast<completion*>(context);
    if (value.data) state->text.assign(reinterpret_cast<const char*>(value.data), static_cast<size_t>(value.length));
    complete(context, result, nullptr);
}

// Returns the JSON text of the value the script evaluates to.
std::string evaluate(neoastra_view_t* view, const std::string& script) {
    completion state;
    assert(neoastra_view_evaluate_script_async(view, string_view(script), script_evaluated, &state, nullptr, nullptr) == NEOASTRA_OK);
    wait_for(state);
    assert(state.result == NEOASTRA_OK);
    return state.text;
}

const std::string capture_origin = "https://capture.invalid";

// Loads the page anew, since WebKit answers the later requests of a page from the first answer it got, lets the page ask
// for the devices of `constraints`, and checks what the host was asked and what the page got: the number of tracks it
// captured, or the name of its error.
void expect_capture(neoastra_view_t* view, capture_events& events, const std::string& constraints,
                    const std::vector<uint64_t>& asked, const std::string& got) {
    events.loaded = false;
    events.requests.clear();
    const std::string page = "<!doctype html><title>Capture</title><p>Capture</p>";
    const std::string base = capture_origin + "/";
    assert(neoastra_view_load_html(view, string_view(page), string_view(base), nullptr) == NEOASTRA_OK);
    wait_until([&] { return events.loaded; });
    wait_until([&] { return evaluate(view, "document.visibilityState") == "\"visible\""; });
    evaluate(view, "globalThis.outcome='pending';navigator.mediaDevices.getUserMedia(" + constraints + ").then("
        "stream=>{globalThis.outcome=String(stream.getTracks().length);stream.getTracks().forEach(track=>track.stop());},"
        "error=>{globalThis.outcome=error.name;});0");
    std::string outcome;
    wait_until([&] { outcome = evaluate(view, "globalThis.outcome"); return outcome != "\"pending\""; });
    bool as_expected = outcome == "\"" + got + "\"" && events.requests.size() == asked.size();
    for (size_t index = 0; as_expected && index < asked.size(); ++index)
        as_expected = events.requests[index].first == asked[index] && events.requests[index].second == capture_origin;
    if (!as_expected) {
        std::fprintf(stderr, "A page that asked for %s got %s instead of \"%s\", and the host was asked %zu times:", constraints.c_str(), outcome.c_str(), got.c_str(), events.requests.size());
        for (const auto& made : events.requests) std::fprintf(stderr, " kind %llu from '%s'", static_cast<unsigned long long>(made.first), made.second.c_str());
        std::fprintf(stderr, "\n");
        assert(false);
    }
}

// A page that asks for a microphone and a camera together makes one request, which WebKitGTK answers once. The host is
// asked about the microphone and about the camera, and the page captures when the host allows both. The devices are the
// ones that WebKitGTK makes up for tests, which need no hardware. The window is shown: WebKit keeps the request of a
// page for the time when the page is visible.
void test_a_microphone_and_a_camera_are_asked_about_one_by_one(neoastra_app_t* app) {
    auto* environment = create_environment(app, "", true);
    auto* window = create_window(app);
    auto* view = create_view(environment, window);
    webkit_settings_set_enable_mock_capture_devices(webkit_web_view_get_settings(web_view(view)), TRUE);
    capture_events events;
    assert(neoastra_view_set_event_callback(view, record_capture_event, &events) == NEOASTRA_OK);
    assert(neoastra_window_show(window) == NEOASTRA_OK);

    const uint64_t microphone = NEOASTRA_PERMISSION_MICROPHONE, camera = NEOASTRA_PERMISSION_CAMERA;
    expect_capture(view, events, "{audio:true}", {microphone}, "1");
    expect_capture(view, events, "{video:true}", {camera}, "1");
    expect_capture(view, events, "{audio:true,video:true}", {microphone, camera}, "2");
    events.camera = NEOASTRA_DECISION_DENY;
    expect_capture(view, events, "{audio:true,video:true}", {microphone, camera}, "NotAllowedError");
    events.camera = NEOASTRA_DECISION_ALLOW;
    events.microphone = NEOASTRA_DECISION_DENY;
    expect_capture(view, events, "{audio:true,video:true}", {microphone, camera}, "NotAllowedError");

    assert(neoastra_view_set_event_callback(view, nullptr, nullptr) == NEOASTRA_OK);
    neoastra_view_release(view);
    neoastra_window_release(window);
    neoastra_environment_release(environment);
}

// What a view asked its host about a file input, and the decision that the test keeps to answer later, as a host does that
// shows a dialog of its own.
struct chooser_events {
    bool loaded{};
    unsigned requests{};
    uint64_t multiple{};
    neoastra_decision_t* decision{};
};

void NEOASTRA_CALL defer_file_chooser(void* context, const neoastra_event_t* event) {
    auto* events = static_cast<chooser_events*>(context);
    if (event->header.type == NEOASTRA_EVENT_NAVIGATION_COMPLETED) events->loaded = true;
    if (event->header.type != NEOASTRA_EVENT_FILE_CHOOSER_REQUESTED) return;
    ++events->requests;
    events->multiple = event->value;
    assert(!events->decision && event->decision);
    neoastra_decision_retain(event->decision);
    assert(neoastra_decision_defer(event->decision) == NEOASTRA_OK);
    events->decision = event->decision;
}

// A host answers a file input once the user has chosen in a dialog of its own, after the signal of WebKitGTK returned. The
// input waits for that answer and gets the chosen file, where it was canceled at once before.
void test_file_input_waits_for_a_deferred_answer(neoastra_app_t* app) {
    char* created = g_dir_make_tmp("neoastra-file-chooser-XXXXXX", nullptr);
    assert(created != nullptr);
    const auto folder = std::filesystem::path(created);
    g_free(created);
    const auto chosen = (folder / "neoastra-chosen.txt").string();
    assert(g_file_set_contents(chosen.c_str(), "chosen", -1, nullptr));
    auto* environment = create_environment(app, "", true);
    auto* window = create_window(app);
    auto* view = create_view(environment, window);
    chooser_events events;
    assert(neoastra_view_set_event_callback(view, defer_file_chooser, &events) == NEOASTRA_OK);
    assert(neoastra_window_show(window) == NEOASTRA_OK);
    const std::string page = "<!doctype html><title>Files</title><input type=file id=files multiple>";
    const std::string base = "https://files.invalid/";
    assert(neoastra_view_load_html(view, string_view(page), string_view(base), nullptr) == NEOASTRA_OK);
    wait_until([&] { return events.loaded; });
    // A script of the host runs with a user gesture, which a file input needs to open.
    evaluate(view, "globalThis.outcome='pending';const input=document.getElementById('files');"
        "input.addEventListener('change',()=>{globalThis.outcome=Array.from(input.files,file=>file.name).join(',');});"
        "input.addEventListener('cancel',()=>{globalThis.outcome='canceled';});input.click();0");
    wait_until([&] { return events.decision != nullptr; });
    assert(events.requests == 1 && events.multiple == 1);
    // Nothing answered for the host while the main loop ran.
    const auto until = g_get_monotonic_time() + G_USEC_PER_SEC / 2;
    while (g_get_monotonic_time() < until) if (!g_main_context_iteration(nullptr, FALSE)) g_usleep(1000);
    assert(evaluate(view, "globalThis.outcome") == "\"pending\"");

    const neoastra_string_view_t paths[] = {string_view(chosen)};
    neoastra_decision_response_t response{};
    response.size = sizeof(response);
    response.version = 1;
    response.action = NEOASTRA_DECISION_ALLOW;
    response.paths = paths;
    response.path_count = 1;
    assert(neoastra_decision_complete(events.decision, &response, nullptr) == NEOASTRA_OK);
    neoastra_decision_release(std::exchange(events.decision, nullptr));
    std::string outcome;
    wait_until([&] { outcome = evaluate(view, "globalThis.outcome"); return outcome != "\"pending\""; });
    if (outcome != "\"neoastra-chosen.txt\"") {
        std::fprintf(stderr, "A file input answered after its signal got %s instead of the chosen file.\n", outcome.c_str());
        assert(false);
    }

    assert(neoastra_view_set_event_callback(view, nullptr, nullptr) == NEOASTRA_OK);
    neoastra_view_release(view);
    neoastra_window_release(window);
    neoastra_environment_release(environment);
    std::error_code ignored;
    std::filesystem::remove_all(folder, ignored);
}

// The kind of a request that is not a capture comes from its type alone, which needs no page: a page cannot read the
// clipboard headless, since WebKitGTK refuses the read under Xvfb before it asks (no user activation that a test can give).
// A request for the clipboard is a ClipboardRead request, found by the name of its type, which WebKitGTK registers before a
// page can make one; a capture is told by its devices in permission_requested, not by its type.
void test_permission_kinds_follow_the_request_type() {
    assert(neo_gtk_permission_kind(WEBKIT_TYPE_GEOLOCATION_PERMISSION_REQUEST) == NEOASTRA_PERMISSION_GEOLOCATION);
    assert(neo_gtk_permission_kind(WEBKIT_TYPE_NOTIFICATION_PERMISSION_REQUEST) == NEOASTRA_PERMISSION_NOTIFICATIONS);
    assert(neo_gtk_permission_kind(WEBKIT_TYPE_USER_MEDIA_PERMISSION_REQUEST) == NEOASTRA_PERMISSION_UNKNOWN);
    assert(neo_gtk_permission_kind(G_TYPE_OBJECT) == NEOASTRA_PERMISSION_UNKNOWN);
#if WEBKIT_CHECK_VERSION(2, 42, 0)
    assert(neo_gtk_permission_kind(WEBKIT_TYPE_CLIPBOARD_PERMISSION_REQUEST) == NEOASTRA_PERMISSION_CLIPBOARD_READ);
#endif
}

// The peer connections setting is enable-webrtc of the view it is given to, and of no other view. Its default is the one
// of the build of WebKitGTK.
void test_peer_connections_setting_reaches_the_view(neoastra_app_t* app) {
    auto* environment = create_environment(app, "", true);
    auto* window = create_window(app);
    auto* view = create_view(environment, window);
    auto* other = create_view(environment, window);
    auto* settings = webkit_web_view_get_settings(web_view(view));
    auto* other_settings = webkit_web_view_get_settings(web_view(other));
    assert(settings != other_settings);
    webkit_settings_set_enable_webrtc(other_settings, TRUE);
    assert(neoastra_view_set_setting(view, NEOASTRA_VIEW_SETTING_PEER_CONNECTIONS, 1) == NEOASTRA_OK);
    assert(webkit_settings_get_enable_webrtc(settings));
    assert(neoastra_view_set_setting(view, NEOASTRA_VIEW_SETTING_PEER_CONNECTIONS, 0) == NEOASTRA_OK);
    assert(!webkit_settings_get_enable_webrtc(settings));
    assert(webkit_settings_get_enable_webrtc(other_settings));
    neoastra_runtime_info_t info{};
    info.size = sizeof(info);
    info.version = 1;
    assert(neoastra_get_runtime_info(&info, nullptr) == NEOASTRA_OK);
    assert((info.build_features & NEOASTRA_BUILD_FEATURE_PEER_CONNECTIONS) != 0);
    neoastra_view_release(other);
    neoastra_view_release(view);
    neoastra_window_release(window);
    neoastra_environment_release(environment);
}

// The swipe of WebKitGTK that walks the history is off while history navigation is off for a view, which then refuses the
// commands of the history. Turning history navigation on again does not turn the swipe on: a host does that itself.
void test_history_navigation_setting_reaches_the_view(neoastra_app_t* app) {
    auto* environment = create_environment(app, "", true);
    auto* window = create_window(app);
    auto* view = create_view(environment, window);
    auto* settings = webkit_web_view_get_settings(web_view(view));
    webkit_settings_set_enable_back_forward_navigation_gestures(settings, TRUE);
    assert(neoastra_view_set_setting(view, NEOASTRA_VIEW_SETTING_HISTORY_NAVIGATION, 1) == NEOASTRA_OK);
    assert(webkit_settings_get_enable_back_forward_navigation_gestures(settings));
    assert(neoastra_view_go_back(view) == NEOASTRA_OK);
    assert(neoastra_view_set_setting(view, NEOASTRA_VIEW_SETTING_HISTORY_NAVIGATION, 0) == NEOASTRA_OK);
    assert(!webkit_settings_get_enable_back_forward_navigation_gestures(settings));
    assert(neoastra_view_go_back(view) == NEOASTRA_ERROR_INVALID_STATE);
    assert(neoastra_view_go_forward(view) == NEOASTRA_ERROR_INVALID_STATE);
    assert(neoastra_view_set_setting(view, NEOASTRA_VIEW_SETTING_HISTORY_NAVIGATION, 1) == NEOASTRA_OK);
    assert(!webkit_settings_get_enable_back_forward_navigation_gestures(settings));
    assert(neoastra_view_go_forward(view) == NEOASTRA_OK);
    neoastra_view_release(view);
    neoastra_window_release(window);
    neoastra_environment_release(environment);
}

// The host of the frame test: what the view asked it about, and what became of its navigations. It allows the pages of the
// application, allows the host "embedded", the origin that nothing answers and an address without an origin in a subframe
// only, and cancels everything else. With allow_embedded it allows the host "embedded" in any frame.
struct frame_events {
    std::vector<std::pair<std::string, uint64_t>> requests;
    unsigned completed{}, failed{};
    bool allow_embedded{};
    std::string unreachable_origin;
};
// An origin of the loopback address whose port nothing listens on: the port that the system gave a socket that is closed again.
std::string unreachable_loopback_origin() {
    GError* error{};
    GSocket* socket = g_socket_new(G_SOCKET_FAMILY_IPV4, G_SOCKET_TYPE_STREAM, G_SOCKET_PROTOCOL_TCP, &error);
    assert(socket && !error);
    GInetAddress* loopback = g_inet_address_new_loopback(G_SOCKET_FAMILY_IPV4);
    GSocketAddress* any_port = g_inet_socket_address_new(loopback, 0);
    assert(g_socket_bind(socket, any_port, FALSE, &error) && !error);
    GSocketAddress* bound = g_socket_get_local_address(socket, &error);
    assert(bound && !error);
    const auto port = g_inet_socket_address_get_port(G_INET_SOCKET_ADDRESS(bound));
    assert(g_socket_close(socket, &error) && !error);
    g_object_unref(bound);
    g_object_unref(any_port);
    g_object_unref(loopback);
    g_object_unref(socket);
    return "http://127.0.0.1:" + std::to_string(port);
}
std::string host_of(const std::string& uri) {
    const auto start = uri.find("://");
    if (start == std::string::npos) return {};
    return uri.substr(start + 3, uri.find('/', start + 3) - start - 3);
}
void NEOASTRA_CALL decide_frame_navigation(void* context, const neoastra_event_t* event) {
    auto* events = static_cast<frame_events*>(context);
    if (event->header.type == NEOASTRA_EVENT_NAVIGATION_COMPLETED) ++events->completed;
    if (event->header.type == NEOASTRA_EVENT_NAVIGATION_FAILED) ++events->failed;
    if (event->header.type != NEOASTRA_EVENT_NAVIGATION_REQUESTED) return;
    const std::string uri(reinterpret_cast<const char*>(event->uri.data), static_cast<size_t>(event->uri.length));
    events->requests.emplace_back(uri, event->value);
    const auto host = host_of(uri);
    neoastra_decision_response_t response{};
    response.size = sizeof(response);
    response.version = 1;
    response.action = host == "app" || (host == "embedded" && events->allow_embedded) ? NEOASTRA_DECISION_ALLOW
        : host == "embedded" || uri.rfind(events->unreachable_origin + "/", 0) == 0 || uri.rfind("data:", 0) == 0 ? NEOASTRA_DECISION_ALLOW_SUBFRAME : NEOASTRA_DECISION_CANCEL;
    assert(neoastra_decision_complete(event->decision, &response, nullptr) == NEOASTRA_OK);
}
// Every address of the scheme is a document that tells its parent, when it has one, which host it was loaded from.
neoastra_result_t NEOASTRA_CALL serve_frame_page(void* context, const neoastra_resource_request_t* request, neoastra_resource_response_t* response) {
    static const std::string body = "<!doctype html><title>page</title><script>if(parent!==window)parent.postMessage('framed:'+location.host,'*')</script>";
    static const std::string mime = "text/html";
    static_cast<std::vector<std::string>*>(context)->emplace_back(reinterpret_cast<const char*>(request->uri.data), static_cast<size_t>(request->uri.length));
    response->status_code = 200;
    response->body_kind = NEOASTRA_RESOURCE_BODY_BYTES;
    response->bytes = reinterpret_cast<const uint8_t*>(body.data());
    response->byte_length = body.size();
    response->content_length = body.size();
    response->mime_type = string_view(mime);
    return NEOASTRA_OK;
}

// WebKitGTK does not tell the frame of a navigation when it asks about it. An address that the host allows in a subframe only
// loads in a frame, and is refused as the document of the main frame once its response tells the frame.
void test_an_address_allowed_in_a_subframe_does_not_load_in_the_main_frame(neoastra_app_t* app) {
    std::vector<std::string> served;
    const std::string name = "frames";
    neoastra_custom_scheme_t scheme{};
    scheme.size = sizeof(scheme);
    scheme.version = 1;
    scheme.name = string_view(name);
    scheme.flags = NEOASTRA_CUSTOM_SCHEME_HAS_AUTHORITY | NEOASTRA_CUSTOM_SCHEME_SECURE;
    scheme.resource_provider = serve_frame_page;
    scheme.resource_provider_context = &served;
    neoastra_environment_options_t options{};
    options.size = sizeof(options);
    options.version = 1;
    options.private_mode = 1;
    options.custom_scheme_count = 1;
    options.custom_schemes = &scheme;
    options.custom_scheme_stride = sizeof(scheme);
    completion created;
    assert(neoastra_environment_create_async(app, &options, environment_created, &created, nullptr, nullptr) == NEOASTRA_OK);
    wait_for(created);
    assert(created.result == NEOASTRA_OK && created.value);
    auto* environment = static_cast<neoastra_environment_t*>(created.value);
    auto* window = create_window(app);
    auto* view = create_view(environment, window);
    frame_events events;
    assert(neoastra_view_set_event_callback(view, decide_frame_navigation, &events) == NEOASTRA_OK);
    const std::string home = "frames://app/home";
    assert(neoastra_view_navigate(view, string_view(home), nullptr) == NEOASTRA_OK);
    wait_until([&] { return events.completed == 1; });
    // The request of the main frame says that its frame is not known, and is reported as one of the main frame.
    const uint64_t unknown_main = NEOASTRA_NAVIGATION_REQUEST_MAIN_FRAME | NEOASTRA_NAVIGATION_REQUEST_FRAME_UNKNOWN;
    assert(events.requests.size() == 1 && events.requests[0].first == home && (events.requests[0].second & unknown_main) == unknown_main);
    const auto served_from = [&](const std::string& uri) { return std::count(served.begin(), served.end(), uri); };
    const auto frame = [&](const std::string& uri) {
        assert(evaluate(view, "{const frame=document.createElement('iframe');frame.src='" + uri + "';document.body.append(frame);1}") == "1");
    };

    // In a frame the address loads, and so does a second one of its origin.
    assert(evaluate(view, "window.framed=[];addEventListener('message',event=>framed.push(event.data));1") == "1");
    frame("frames://embedded/first");
    wait_until([&] { return evaluate(view, "framed.join()") == "\"framed:embedded\""; });
    assert((events.requests.back().second & unknown_main) == unknown_main);

    // As the document of the main frame it is requested and its response is refused: the view stays on its page.
    assert(evaluate(view, "location.href='frames://embedded/top';1") == "1");
    wait_until([&] { return events.failed == 1; });
    assert(served_from("frames://embedded/top") == 1);
    assert(std::string(webkit_web_view_get_uri(web_view(view))) == home);
    assert(evaluate(view, "location.host+'/'+framed.length") == "\"app/1\"");

    // An address without an origin has no response to check, so it is canceled. What the host cancels is not requested.
    frame("data:text/html,<script>parent.postMessage(`framed:data`,`*`)</script>");
    frame("frames://other/page");
    frame("frames://embedded/second");
    wait_until([&] { return evaluate(view, "framed.join()") == "\"framed:embedded,framed:embedded\""; });
    assert(served_from("frames://other/page") == 0 && served_from("frames://embedded/second") == 1);

    // The origin stays one of subframes for the view: a later answer that allows it does not let it into the main frame.
    events.allow_embedded = true;
    assert(evaluate(view, "location.href='frames://embedded/later';1") == "1");
    wait_until([&] { return events.failed == 2; });
    assert(served_from("frames://embedded/later") == 1);
    assert(evaluate(view, "location.host+'/'+framed.length") == "\"app/2\"");

    // A request that fails has no response to refuse. WebKitGTK would show its error page as a document of the address that
    // failed: the view shows none, and stays on its page.
    events.unreachable_origin = unreachable_loopback_origin();
    assert(evaluate(view, "location.href='" + events.unreachable_origin + "/top';1") == "1");
    wait_until([&] { return events.failed == 3; });
    assert(evaluate(view, "location.host+'/'+framed.length") == "\"app/2\"");
    assert(std::string(webkit_web_view_get_uri(web_view(view))) == home);

    assert(neoastra_view_set_event_callback(view, nullptr, nullptr) == NEOASTRA_OK);
    neoastra_view_release(view);
    neoastra_window_release(window);
    neoastra_environment_release(environment);
}

// The views of a window are stacked in the order they were created in, the newest on top, and each of them goes away
// without taking another one with it. A second view used to take the place of the first, whose widget was destroyed.
void test_views_share_their_window(neoastra_app_t* app) {
    auto* environment = create_environment(app, "", true);
    auto* window = create_window(app);
    auto* host = gtk_window(window);
    auto* first = create_view(environment, window);
    auto* first_widget = GTK_WIDGET(web_view(first));
    auto* stack = gtk_window_get_child(host);
    auto* second = create_view(environment, window);
    auto* second_widget = GTK_WIDGET(web_view(second));
    assert(gtk_window_get_child(host) == stack);
    // The first view is still there, and still the widget that its handle names.
    assert(GTK_WIDGET(web_view(first)) == first_widget);
    assert(gtk_widget_get_parent(first_widget) == stack && gtk_widget_get_parent(second_widget) == stack);
    // A later sibling is drawn over an earlier one.
    assert(gtk_widget_get_first_child(stack) == first_widget && gtk_widget_get_next_sibling(first_widget) == second_widget);
    auto* third = create_view(environment, window);
    auto* third_widget = GTK_WIDGET(web_view(third));
    assert(gtk_widget_get_last_child(stack) == third_widget);
    // A view in the middle of the stack leaves the others where they are.
    neoastra_view_release(second);
    assert(gtk_widget_get_first_child(stack) == first_widget && gtk_widget_get_next_sibling(first_widget) == third_widget);
    neoastra_view_release(first);
    assert(gtk_widget_get_first_child(stack) == third_widget && gtk_widget_get_next_sibling(third_widget) == nullptr);
    neoastra_view_release(third);
    assert(gtk_window_get_child(host) == stack && gtk_widget_get_first_child(stack) == nullptr);
    neoastra_window_release(window);
    neoastra_environment_release(environment);
}

struct key_chords {
    int count{};
    std::string last;
};

// Takes Ctrl+Shift+P and leaves every other chord to the page.
uint32_t NEOASTRA_CALL take_chord(void* context, neoastra_string_view_t chord) {
    auto* state = static_cast<key_chords*>(context);
    state->count++;
    state->last.assign(reinterpret_cast<const char*>(chord.data), static_cast<size_t>(chord.length));
    return state->last == "Ctrl+Shift+P" ? 1 : 0;
}

// What the key controller of a view answers for a press, which GTK then keeps from the page when it is true.
gboolean press_key(GtkWidget* widget, guint keyval, GdkModifierType modifiers) {
    GdkKeymapKey* keys{};
    int count{};
    assert(gdk_display_map_keyval(gtk_widget_get_display(widget), keyval, &keys, &count) && count > 0);
    const auto keycode = keys[0].keycode;
    g_free(keys);
    auto* controllers = gtk_widget_observe_controllers(widget);
    gboolean handled = FALSE;
    bool found = false;
    for (guint index = 0; !found && index < g_list_model_get_n_items(controllers); index++) {
        auto* controller = static_cast<GtkEventController*>(g_list_model_get_item(controllers, index));
        if (GTK_IS_EVENT_CONTROLLER_KEY(controller) && gtk_event_controller_get_propagation_phase(controller) == GTK_PHASE_CAPTURE) {
            g_signal_emit_by_name(controller, "key-pressed", keyval, keycode, modifiers, &handled);
            found = true;
        }
        g_object_unref(controller);
    }
    g_object_unref(controllers);
    assert(found);
    return handled;
}

// A chord goes to the host before the page, and only one that the host takes stops there. A plain key is not a chord.
void test_key_chords_reach_the_host(neoastra_app_t* app) {
    auto* environment = create_environment(app, "", true);
    auto* window = create_window(app);
    auto* view = create_view(environment, window);
    auto* widget = GTK_WIDGET(web_view(view));
    assert(neoastra_window_show(window) == NEOASTRA_OK);
    key_chords chords;
    assert(neoastra_view_set_key_chord_callback(view, take_chord, &chords) == NEOASTRA_OK);
    const auto control_shift = static_cast<GdkModifierType>(GDK_CONTROL_MASK | GDK_SHIFT_MASK);
    assert(press_key(widget, GDK_KEY_P, control_shift) && chords.count == 1 && chords.last == "Ctrl+Shift+P");
    assert(!press_key(widget, GDK_KEY_K, control_shift) && chords.count == 2 && chords.last == "Ctrl+Shift+K");
    assert(!press_key(widget, GDK_KEY_a, static_cast<GdkModifierType>(0)) && chords.count == 2);
    assert(neoastra_view_set_key_chord_callback(view, nullptr, nullptr) == NEOASTRA_OK);
    assert(!press_key(widget, GDK_KEY_P, control_shift) && chords.count == 2);
    neoastra_view_release(view);
    neoastra_window_release(window);
    neoastra_environment_release(environment);
}

// A view on explicit bounds sits at its place from the top-left corner of the window, beside a view that fills it, and
// does not size the window. It fills the window again when it is asked to.
// A view on explicit bounds stays above a view that fills the window, also when the filling view comes second.
void test_filling_view_goes_below_a_bounded_view(neoastra_app_t* app) {
    auto* environment = create_environment(app, "", true);
    auto* window = create_window(app);
    neoastra_view_options_t options{};
    options.size = sizeof(options);
    options.version = 1;
    options.window = window;
    options.bounds = {10, 10, 100, 100};
    completion state;
    assert(neoastra_environment_create_view_async(environment, &options, view_created, &state, nullptr, nullptr) == NEOASTRA_OK);
    wait_for(state);
    assert(state.result == NEOASTRA_OK);
    auto* bounded = static_cast<neoastra_view_t*>(state.value);
    auto* filling = create_view(environment, window);
    auto* second_filling = create_view(environment, window);
    auto* stack = gtk_widget_get_parent(GTK_WIDGET(web_view(bounded)));
    assert(gtk_widget_get_first_child(stack) == GTK_WIDGET(web_view(filling)));
    assert(gtk_widget_get_next_sibling(GTK_WIDGET(web_view(filling))) == GTK_WIDGET(web_view(second_filling)));
    assert(gtk_widget_get_last_child(stack) == GTK_WIDGET(web_view(bounded)));
    neoastra_view_release(second_filling);
    neoastra_view_release(filling);
    neoastra_view_release(bounded);
    neoastra_window_release(window);
    neoastra_environment_release(environment);
}

void test_bounded_view_keeps_its_place(neoastra_app_t* app) {
    auto* environment = create_environment(app, "", true);
    auto* window = create_window(app);
    auto* host = gtk_window(window);
    auto* filling = create_view(environment, window);
    auto* filling_widget = GTK_WIDGET(web_view(filling));
    neoastra_view_options_t options{};
    options.size = sizeof(options);
    options.version = 1;
    options.window = window;
    options.bounds = {40, 30, 200, 100};
    completion state;
    assert(neoastra_environment_create_view_async(environment, &options, view_created, &state, nullptr, nullptr) == NEOASTRA_OK);
    wait_for(state);
    assert(state.result == NEOASTRA_OK && state.value != nullptr);
    auto* bounded = static_cast<neoastra_view_t*>(state.value);
    auto* bounded_widget = GTK_WIDGET(web_view(bounded));
    auto* stack = gtk_widget_get_parent(bounded_widget);
    assert(neoastra_window_show(window) == NEOASTRA_OK);
    const auto placed = [&](float x, float y, int width, int height) {
        graphene_rect_t rect{};
        return gtk_widget_compute_bounds(bounded_widget, stack, &rect) && rect.origin.x == x && rect.origin.y == y &&
            gtk_widget_get_width(bounded_widget) == width && gtk_widget_get_height(bounded_widget) == height;
    };
    wait_until([&] { return placed(40, 30, 200, 100); });
    wait_until([&] { return gtk_widget_get_width(filling_widget) == gtk_widget_get_width(GTK_WIDGET(host)); });
    assert(neoastra_view_set_bounds(bounded, {60, 50, 300, 120}, 0) == NEOASTRA_OK);
    wait_until([&] { return placed(60, 50, 300, 120); });
    // A view partly left of and above its window keeps that place, as over a part of a page scrolled away.
    assert(neoastra_view_set_bounds(bounded, {-30, -20, 300, 120}, 0) == NEOASTRA_OK);
    wait_until([&] { return placed(-30, -20, 300, 120); });
    // A view on bounds larger than the window does not make the window grow.
    const auto window_width = gtk_widget_get_width(GTK_WIDGET(host));
    assert(neoastra_view_set_bounds(bounded, {0, 0, window_width + 200, 100}, 0) == NEOASTRA_OK);
    wait_until([&] { return gtk_widget_get_width(bounded_widget) == window_width + 200; });
    assert(gtk_widget_get_width(GTK_WIDGET(host)) == window_width);
    // A view that the host hid stays hidden when its window hides and comes back.
    assert(neoastra_view_set_visible(bounded, 0) == NEOASTRA_OK && !gtk_widget_get_visible(bounded_widget));
    assert(neoastra_window_hide(window) == NEOASTRA_OK && neoastra_window_show(window) == NEOASTRA_OK);
    assert(!gtk_widget_get_visible(bounded_widget) && gtk_widget_get_visible(filling_widget));
    assert(neoastra_view_focus(bounded) == NEOASTRA_ERROR_INVALID_STATE);
    assert(neoastra_view_set_visible(bounded, 1) == NEOASTRA_OK && gtk_widget_get_visible(bounded_widget));
    // The keyboard goes to the sibling when the view that holds it hides.
    const auto holds_keyboard = [&](GtkWidget* widget) {
        auto* focus = gtk_root_get_focus(GTK_ROOT(host));
        return focus && (focus == widget || gtk_widget_is_ancestor(focus, widget));
    };
    assert(neoastra_view_focus(bounded) == NEOASTRA_OK);
    wait_until([&] { return holds_keyboard(bounded_widget); });
    assert(neoastra_view_set_visible(bounded, 0) == NEOASTRA_OK);
    wait_until([&] { return holds_keyboard(filling_widget); });
    assert(neoastra_view_set_visible(bounded, 1) == NEOASTRA_OK);
    assert(neoastra_view_set_bounds(bounded, {60, 50, 300, 120}, 1) == NEOASTRA_OK);
    wait_until([&] { return gtk_widget_get_width(bounded_widget) == gtk_widget_get_width(stack) && gtk_widget_get_height(bounded_widget) == gtk_widget_get_height(stack); });
    neoastra_view_release(bounded);
    neoastra_view_release(filling);
    neoastra_window_release(window);
    neoastra_environment_release(environment);
}

// The menu presenter of the managed side (LinuxMenus.cs) puts a box, which it marks, between a window and its content
// for a menu bar above the content. The views of the window stay together inside that box, whether the box came after
// the first of them or before it.
void test_views_follow_the_menu_host(neoastra_app_t* app) {
    auto* environment = create_environment(app, "", true);
    for (int box_first = 0; box_first < 2; box_first++) {
        auto* window = create_window(app);
        auto* host = gtk_window(window);
        auto* first = box_first ? nullptr : create_view(environment, window);
        // What the menu presenter does for the first menu bar of a window.
        auto* content = gtk_window_get_child(host);
        if (content) g_object_ref(content);
        gtk_window_set_child(host, nullptr);
        auto* box = gtk_box_new(GTK_ORIENTATION_VERTICAL, 0);
        g_object_set_data(G_OBJECT(box), "neoastra.menu-host", box);
        gtk_window_set_child(host, box);
        if (content) {
            gtk_box_append(GTK_BOX(box), content);
            g_object_unref(content);
        }
        auto* bar = gtk_label_new("menu bar");
        gtk_box_prepend(GTK_BOX(box), bar);

        auto* second = create_view(environment, window);
        // The box is still the child of the window, with the menu bar above the one stack.
        assert(gtk_window_get_child(host) == box);
        auto* stack = gtk_widget_get_parent(GTK_WIDGET(web_view(second)));
        assert(GTK_IS_OVERLAY(stack) && gtk_widget_get_parent(stack) == box);
        assert(gtk_widget_get_first_child(box) == bar && gtk_widget_get_next_sibling(bar) == stack && gtk_widget_get_next_sibling(stack) == nullptr);
        if (first) {
            assert(gtk_widget_get_parent(GTK_WIDGET(web_view(first))) == stack);
            neoastra_view_release(first);
        }
        neoastra_view_release(second);
        assert(gtk_widget_get_first_child(stack) == nullptr);
        neoastra_window_release(window);
    }
    neoastra_environment_release(environment);
}

// Returns the session that a view of the environment keeps its website data in. The environment or the profile keeps it alive.
WebKitNetworkSession* view_session(neoastra_environment_t* environment, neoastra_window_t* window, neoastra_profile_t* profile = nullptr) {
    auto* view = create_view(environment, window, profile);
    auto* session = webkit_web_view_get_network_session(web_view(view));
    assert(session != nullptr);
    neoastra_view_release(view);
    return session;
}

std::string data_directory(WebKitNetworkSession* session) {
    const auto* value = webkit_website_data_manager_get_base_data_directory(webkit_network_session_get_website_data_manager(session));
    return value ? value : "";
}

std::string cache_directory(WebKitNetworkSession* session) {
    const auto* value = webkit_website_data_manager_get_base_cache_directory(webkit_network_session_get_website_data_manager(session));
    return value ? value : "";
}

const std::string cookie_name = "neoastra-backend-test";
const std::string cookie_domain = "neoastra.test";
const std::string cookie_path = "/";

void set_cookie(neoastra_profile_t* profile, const std::string& value) {
    neoastra_cookie_t cookie{};
    cookie.size = sizeof(cookie);
    cookie.version = 1;
    cookie.name = string_view(cookie_name);
    cookie.value = string_view(value);
    cookie.domain = string_view(cookie_domain);
    cookie.path = string_view(cookie_path);
    cookie.expires_unix_ms = g_get_real_time() / 1000 + 3600 * 1000;
    completion state;
    assert(neoastra_profile_set_cookie_async(profile, &cookie, operation_completed, &state, nullptr, nullptr) == NEOASTRA_OK);
    wait_for(state);
    assert(state.result == NEOASTRA_OK);
}

void clear_cookies(neoastra_profile_t* profile) {
    completion state;
    assert(neoastra_profile_clear_data_async(profile, NEOASTRA_DATA_COOKIES, INT64_MIN, INT64_MAX, operation_completed, &state, nullptr, nullptr) == NEOASTRA_OK);
    wait_for(state);
    assert(state.result == NEOASTRA_OK);
}

bool has_cookie(neoastra_profile_t* profile, const std::string& value) {
    const std::string uri = "https://" + cookie_domain + "/";
    completion state;
    assert(neoastra_profile_get_cookies_async(profile, string_view(uri), cookies_read, &state, nullptr, nullptr) == NEOASTRA_OK);
    wait_for(state);
    assert(state.result == NEOASTRA_OK);
    return state.text.find("\"" + value + "\"") != std::string::npos;
}

// Roots overlap by whole path components, and a root is resolved to one key however it is spelled. Nothing here touches the
// file system beyond resolving paths.
void test_root_path_rules(const std::filesystem::path& base) {
    assert(overlaps("/x/a", "/x/a"));
    assert(overlaps("/x", "/x/a/data") && overlaps("/x/a/data", "/x/a"));
    assert(!overlaps("/x/a", "/x/ab") && !overlaps("/x/a", "/y"));
    assert(is_ancestor_or_self("/", "/x") && !is_ancestor_or_self("/x", "/"));
    std::error_code failure;
    const auto spelled = resolved_user_data_root(base / "sub" / "." / "" / "x" / "..", failure);
    assert(!failure && spelled && *spelled == base / "sub");
    const auto trailing = resolved_user_data_root(base / "sub" / "", failure);
    assert(!failure && trailing && *trailing == base / "sub");
}

// The network process of WebKitGTK still writes under a root for a moment after its last environment is released. The removal
// of a root that is written to starts again until the writing stops, and a failure that waiting cannot mend is reported at once.
void test_root_removal_outlasts_a_writer(const std::filesystem::path& base) {
    using namespace std::chrono;
    const auto root = base / "written";
    std::filesystem::create_directories(root / "data");
    std::atomic<bool> stop{false};
    std::atomic<int> written{0};
    // The writer never creates a directory, so its writing ends with the directory at the latest.
    std::thread writer([&] {
        for (int index = 0; !stop.load(); ++index) {
            auto* file = std::fopen((root / "data" / std::to_string(index)).c_str(), "w");
            if (!file) break;
            std::fclose(file);
            written.fetch_add(1);
        }
    });
    while (written.load() < 64) std::this_thread::yield();
    std::thread stopper([&] { std::this_thread::sleep_for(milliseconds(300)); stop.store(true); });
    const auto failure = remove_user_data_root(root, seconds(30), [] { return true; });
    stopper.join();
    writer.join();
    assert(!failure && !std::filesystem::exists(root));

    // A removal is not started again once its caller gave up: a root that is not there needs one, and reports nothing.
    assert(!remove_user_data_root(base / "never-written", seconds(30), [] { return false; }));

    // A directory that may not be changed is no interruption. Root may change every directory, so there is nothing to see then.
    if (geteuid() != 0) {
        const auto locked = base / "locked";
        std::filesystem::create_directories(locked / "kept");
        assert(g_file_set_contents((locked / "kept" / "file").c_str(), "keep", 4, nullptr));
        std::filesystem::permissions(locked / "kept", std::filesystem::perms::owner_read | std::filesystem::perms::owner_exec);
        const auto started = steady_clock::now();
        assert(remove_user_data_root(locked, seconds(30), [] { return true; }));
        assert(steady_clock::now() - started < seconds(10));
        assert(std::filesystem::exists(locked / "kept" / "file"));
        std::filesystem::permissions(locked / "kept", std::filesystem::perms::owner_all);
        assert(!remove_user_data_root(locked, seconds(30), [] { return true; }));
    }
}

// Environments on different user-data roots must not share cookies, local storage, or any other website data.
void test_user_data_roots(neoastra_app_t* app, const std::filesystem::path& base) {
    const std::string first_root = base / "a";
    const std::string second_root = base / "b";
    const std::string private_root = base / "private";
    // The first root again, through a symbolic link, a parent segment, and a trailing separator.
    assert(symlink(base.c_str(), (base / "link").c_str()) == 0);
    const std::string first_root_alias = (base / "link" / "unused" / ".." / "a").string() + "/";

    auto* window = create_window(app);
    auto* first = create_environment(app, first_root);
    auto* first_again = create_environment(app, first_root_alias);
    auto* second = create_environment(app, second_root);
    auto* unrooted = create_environment(app, "");
    auto* private_environment = create_environment(app, private_root, true);

    auto* first_profile = create_profile(first);
    auto* first_again_profile = create_profile(first_again);
    auto* second_profile = create_profile(second);
    auto* unrooted_profile = create_profile(unrooted);
    auto* ephemeral_profile = create_profile(first, true);
    auto* private_profile = create_profile(private_environment);

    auto* first_session = view_session(first, window);
    auto* second_session = view_session(second, window);
    auto* unrooted_session = view_session(unrooted, window);
    auto* private_session = view_session(private_environment, window);

    // Without a root, and in private mode, the environment keeps the sessions it always had. A private one stores
    // nothing, so it does not create its root either.
    assert(unrooted_session == webkit_network_session_get_default());
    assert(webkit_network_session_is_ephemeral(private_session));
    assert(!std::filesystem::exists(private_root));

    // Each root has a persistent session of its own, which a second environment on the same root shares.
    assert(first_session != unrooted_session && second_session != unrooted_session && first_session != second_session);
    assert(!webkit_network_session_is_ephemeral(first_session) && !webkit_network_session_is_ephemeral(second_session));
    assert(view_session(first_again, window) == first_session);

    // A root must keep its directories across runs and releases: they are all that finds its stored data again.
    assert(data_directory(first_session) == first_root + "/data" && cache_directory(first_session) == first_root + "/cache");
    assert(data_directory(second_session) == second_root + "/data" && cache_directory(second_session) == second_root + "/cache");
    assert(std::filesystem::is_directory(first_root + "/data") && std::filesystem::is_directory(first_root + "/cache"));

    // A profile that is not ephemeral is the environment's own session, including in a private environment.
    assert(view_session(first, window, first_profile) == first_session);
    assert(view_session(unrooted, window, unrooted_profile) == unrooted_session);
    assert(webkit_network_session_is_ephemeral(view_session(first, window, ephemeral_profile)));
    assert(view_session(private_environment, window, private_profile) == private_session);

    // What one root stores is visible through that root only, and clearing it leaves the other roots alone.
    set_cookie(first_profile, "first-root");
    set_cookie(second_profile, "second-root");
    // WebKitGTK keeps cookies in memory unless it is given a file for them, which a root provides.
    wait_until([&] { return std::filesystem::exists(first_root + "/data/cookies.sqlite"); });
    assert(has_cookie(first_again_profile, "first-root") && !has_cookie(first_again_profile, "second-root"));
    assert(has_cookie(second_profile, "second-root") && !has_cookie(second_profile, "first-root"));
    assert(!has_cookie(unrooted_profile, "first-root") && !has_cookie(unrooted_profile, "second-root"));
    clear_cookies(first_profile);
    assert(!has_cookie(first_again_profile, "first-root") && has_cookie(second_profile, "second-root"));
    clear_cookies(second_profile);
    assert(!has_cookie(second_profile, "second-root"));

    // A root whose environment is alive, however it is spelled, is refused before anything is deleted.
    set_cookie(first_profile, "deleted-root");
    set_cookie(second_profile, "kept-root");
    assert(delete_root(app, first_root) == NEOASTRA_ERROR_INVALID_STATE);
    assert(delete_root(app, first_root_alias) == NEOASTRA_ERROR_INVALID_STATE);
    assert(has_cookie(first_profile, "deleted-root"));
    // A root around live roots, and a directory inside a live root, are refused as well: either one reaches their data.
    assert(delete_root(app, base) == NEOASTRA_ERROR_INVALID_STATE);
    assert(delete_root(app, first_root + "/data") == NEOASTRA_ERROR_INVALID_STATE);
    assert(has_cookie(first_profile, "deleted-root") && has_cookie(second_profile, "kept-root"));

    neoastra_profile_release(private_profile);
    neoastra_profile_release(ephemeral_profile);
    neoastra_profile_release(unrooted_profile);
    neoastra_profile_release(second_profile);
    neoastra_profile_release(first_again_profile);
    neoastra_profile_release(first_profile);
    neoastra_environment_release(private_environment);
    neoastra_environment_release(unrooted);
    neoastra_environment_release(second);
    neoastra_environment_release(first_again);
    neoastra_environment_release(first);

    // A root that every environment has left can be opened again.
    auto* reopened = create_environment(app, first_root);
    assert(data_directory(view_session(reopened, window)) == first_root + "/data");
    neoastra_environment_release(reopened);

    // Once its environments are released, the root goes with everything in it, and an environment on it starts empty. Until
    // then the root takes no new environment.
    completion deletion;
    assert(start_deletion(app, first_root_alias, deletion) == NEOASTRA_OK);
    // Both are refused at once; waiting for the refused environment lets the deletion complete.
    completion second_deletion;
    assert(start_deletion(app, first_root, second_deletion) == NEOASTRA_ERROR_INVALID_STATE);
    assert(start_environment(app, first_root, false).result == NEOASTRA_ERROR_INVALID_STATE);
    wait_for(deletion);
    assert(deletion.result == NEOASTRA_OK);
    assert(!std::filesystem::exists(first_root) && std::filesystem::exists(second_root + "/data/cookies.sqlite"));
    auto* deleted = create_environment(app, first_root);
    auto* kept = create_environment(app, second_root);
    auto* deleted_profile = create_profile(deleted);
    auto* kept_profile = create_profile(kept);
    assert(!has_cookie(deleted_profile, "deleted-root"));
    assert(has_cookie(kept_profile, "kept-root"));
    neoastra_profile_release(kept_profile);
    neoastra_profile_release(deleted_profile);
    neoastra_environment_release(kept);
    neoastra_environment_release(deleted);

    // A deletion in progress refuses the roots that overlap it, both ways, until its callback has run. Each refusal is decided
    // before the main context is iterated, so the deletion is still in progress then. Only paths under base are deleted.
    completion nested_deletion, inside_refused, around_refused;
    assert(start_deletion(app, base / "nested", nested_deletion) == NEOASTRA_OK);
    assert(start_deletion(app, base / "nested" / "inside", inside_refused) == NEOASTRA_ERROR_INVALID_STATE);
    assert(start_deletion(app, base, around_refused) == NEOASTRA_ERROR_INVALID_STATE);
    assert(start_environment(app, (base / "nested" / "inside").string(), false).result == NEOASTRA_ERROR_INVALID_STATE);
    wait_for(nested_deletion);
    assert(nested_deletion.result == NEOASTRA_OK);

    // A regular file is not a root: it is refused and it stays. A path through a file cannot be resolved, and is refused too.
    const std::string plain_file = (base / "plain-file").string();
    assert(g_file_set_contents(plain_file.c_str(), "keep", 4, nullptr));
    assert(delete_root(app, plain_file) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    assert(delete_root(app, plain_file + "/root") != NEOASTRA_OK);
    assert(std::filesystem::is_regular_file(plain_file));

    // A root that does not exist has nothing to delete; the root of the file system and no root are not roots.
    assert(delete_root(app, base / "never") == NEOASTRA_OK);
    assert(delete_root(app, "/") == NEOASTRA_ERROR_INVALID_ARGUMENT);
    assert(neoastra_app_delete_user_data_root_async(app, {}, operation_completed, nullptr, nullptr, nullptr) == NEOASTRA_ERROR_INVALID_ARGUMENT);

    // A root that cannot hold the data is an error, not a silent fallback to another store.
    assert(g_file_set_contents((base / "file").c_str(), "", 0, nullptr));
    const auto unusable = start_environment(app, base / "file" / "root", false);
    assert(unusable.result == NEOASTRA_ERROR_NATIVE_FAILURE && unusable.value == nullptr);

    neoastra_window_release(window);
}

} // namespace

// What GTK really draws for the widget, which a snapshot of the web process would not tell: its bottom-right corner, away
// from the content of the test page, is pure green.
static bool widget_draws_green(GtkWidget* widget) {
    const auto width = gtk_widget_get_width(widget), height = gtk_widget_get_height(widget);
    auto* native = gtk_widget_get_native(widget);
    if (width <= 0 || height <= 0 || !native || !gtk_widget_get_mapped(widget)) return false;
    auto* paintable = gtk_widget_paintable_new(widget);
    auto* snapshot = gtk_snapshot_new();
    gdk_paintable_snapshot(paintable, snapshot, width, height);
    auto* node = gtk_snapshot_free_to_node(snapshot);
    g_object_unref(paintable);
    if (!node) return false;
    // The software renderer: reading back must not depend on the graphics memory of the machine that runs the test.
    auto* renderer = gsk_cairo_renderer_new();
    assert(gsk_renderer_realize_for_display(renderer, gtk_widget_get_display(widget), nullptr));
    auto* texture = gsk_renderer_render_texture(renderer, node, nullptr);
    gsk_renderer_unrealize(renderer);
    g_object_unref(renderer);
    gsk_render_node_unref(node);
    const auto texture_width = gdk_texture_get_width(texture), texture_height = gdk_texture_get_height(texture);
    std::vector<uint8_t> pixels(static_cast<size_t>(texture_width) * texture_height * 4);
    gdk_texture_download(texture, pixels.data(), static_cast<size_t>(texture_width) * 4);
    g_object_unref(texture);
    const auto* pixel = pixels.data() + (static_cast<size_t>(texture_height - 4) * texture_width + texture_width - 4) * 4;
    return pixel[0] < 40 && pixel[1] > 200 && pixel[2] < 40;
}

// A view placed over a view of another window moves there without a reload, on the rectangle of the anchor in its zoom.
void test_view_moves_to_the_window_of_its_anchor(neoastra_app_t* app) {
    auto* environment = create_environment(app, "", true);
    auto* first = create_window(app);
    auto* second = create_window(app);
    auto* home = create_view(environment, first);
    auto* anchor = create_view(environment, second);
    neoastra_view_options_t options{};
    options.size = sizeof(options);
    options.version = 1;
    options.window = first;
    options.bounds = {0, 0, 100, 100};
    completion state;
    assert(neoastra_environment_create_view_async(environment, &options, view_created, &state, nullptr, nullptr) == NEOASTRA_OK);
    wait_for(state);
    assert(state.result == NEOASTRA_OK);
    auto* view = static_cast<neoastra_view_t*>(state.value);
    auto* widget = GTK_WIDGET(web_view(view));
    assert(neoastra_window_show(first) == NEOASTRA_OK && neoastra_window_show(second) == NEOASTRA_OK);
    const std::string page = "<!doctype html><title>moved</title><body style='background:#0f0'><input id=typed>";
    const std::string base = "http://localhost/";
    assert(neoastra_view_load_html(view, string_view(page), string_view(base), nullptr) == NEOASTRA_OK);
    wait_until([&] { return !webkit_web_view_is_loading(WEBKIT_WEB_VIEW(widget)) && evaluate(view, "document.readyState") == "\"complete\""; });
    assert(evaluate(view, "window.kept='state';document.getElementById('typed').value='typed';1") == "1");
    wait_until([&] { return widget_draws_green(widget); });
    assert(neoastra_view_set_zoom_factor(anchor, 1.5) == NEOASTRA_OK);
    neoastra_rect_t placed{};
    assert(neoastra_view_place_over(view, anchor, 20, 10, 100, 40, &placed) == NEOASTRA_OK);
    assert(placed.x == 30 && placed.y == 15 && placed.width == 150 && placed.height == 60);
    assert(GTK_WIDGET(web_view(view)) == widget && gtk_widget_get_root(widget) == GTK_ROOT(gtk_window(second)));
    wait_until([&] {
        graphene_rect_t rect{};
        return gtk_widget_compute_bounds(widget, gtk_widget_get_parent(widget), &rect) && rect.origin.x == 30 && rect.origin.y == 15 &&
            gtk_widget_get_width(widget) == 150 && gtk_widget_get_height(widget) == 60;
    });
    // The document is the one that was loaded: a reload would have lost the state of its script and the value of its input.
    // performance.timeOrigin does not tell it: WebKit computes it from the clocks at each read, and it changes with them.
    assert(evaluate(view, "window.kept+'/'+document.getElementById('typed').value") == "\"state/typed\"");
    // Both windows are on the screen: the page is drawn again after each move, there and back. At the same size WebKit has
    // no reason of its own to present to the new surface, which only a compositor shows: the page must see a resize.
    wait_until([&] { return widget_draws_green(widget); });
    wait_until([&] { return evaluate(view, "innerHeight") == "60"; });
    assert(evaluate(view, "window.resized=0;addEventListener('resize',()=>window.resized++);1") == "1");
    assert(neoastra_view_set_zoom_factor(home, 1.5) == NEOASTRA_OK);
    assert(neoastra_view_place_over(view, home, 20, 10, 100, 40, &placed) == NEOASTRA_OK);
    assert(placed.width == 150 && placed.height == 60 && gtk_widget_get_root(widget) == GTK_ROOT(gtk_window(first)));
    wait_until([&] { return evaluate(view, "window.resized>0") == "true"; });
    wait_until([&] { return gtk_widget_get_height(widget) == 60 && evaluate(view, "innerHeight") == "60"; });
    wait_until([&] { return widget_draws_green(widget); });
    neoastra_view_release(view);
    neoastra_view_release(home);
    neoastra_view_release(anchor);
    neoastra_window_release(first);
    neoastra_window_release(second);
    neoastra_environment_release(environment);
}

struct world_messages {
    std::vector<std::string> received;
    std::string world;
    std::string origin;
};

void NEOASTRA_CALL record_world_message(void* context, const neoastra_event_t* event) {
    if (event->header.type != NEOASTRA_EVENT_SCRIPT_MESSAGE_RECEIVED) return;
    auto* state = static_cast<world_messages*>(context);
    state->received.emplace_back(reinterpret_cast<const char*>(event->text.data), static_cast<size_t>(event->text.length));
    state->world.assign(reinterpret_cast<const char*>(event->text2.data), static_cast<size_t>(event->text2.length));
    state->origin.assign(reinterpret_cast<const char*>(event->uri.data), static_cast<size_t>(event->uri.length));
}

// A binding of an isolated world is reached by that world only: the page finds neither it nor its handler, and cannot post.
void test_script_world_channel(neoastra_app_t* app) {
    auto* environment = create_environment(app, "", true);
    auto* window = create_window(app);
    auto* view = create_view(environment, window);
    world_messages messages;
    assert(neoastra_view_set_event_callback(view, record_world_message, &messages) == NEOASTRA_OK);
    const std::string source = "exampleToolbar.onmessage=e=>exampleToolbar.postMessage('echo:'+e.data);exampleToolbar.postMessage('ready:'+typeof window.pageSecret);";
    const std::string world = "example.toolbar", binding = "exampleToolbar";
    neoastra_script_options_t options{};
    options.size = sizeof(options);
    options.version = 2;
    options.injection_time = NEOASTRA_SCRIPT_DOCUMENT_END;
    options.main_frame_only = 1;
    options.isolated_world = 1;
    options.world_name = string_view(world);
    options.binding_name = string_view(binding);
    // A script whose operation is canceled first does not stay, so that its binding is free again.
    completion canceled;
    neoastra_operation_t* operation{};
    assert(neoastra_view_add_script_async(view, string_view(source), &options, script_evaluated, &canceled, &operation, nullptr) == NEOASTRA_OK);
    neoastra_operation_cancel(operation);
    wait_for(canceled);
    assert(canceled.result == NEOASTRA_ERROR_CANCELED);
    const auto removed = g_get_monotonic_time() + 100 * 1000;
    wait_until([&] { return g_get_monotonic_time() > removed; });
    completion added;
    assert(neoastra_view_add_script_async(view, string_view(source), &options, script_evaluated, &added, nullptr, nullptr) == NEOASTRA_OK);
    wait_for(added);
    assert(added.result == NEOASTRA_OK && !added.text.empty());
    const std::string page = "<!doctype html><title>hostile</title><iframe srcdoc='<title>frame</title>'></iframe>";
    const std::string base = "http://localhost/";
    assert(neoastra_view_load_html(view, string_view(page), string_view(base), nullptr) == NEOASTRA_OK);
    wait_until([&] { return !messages.received.empty(); });
    assert(messages.received[0] == "ready:undefined" && messages.world == world && messages.origin == "http://localhost");
    assert(evaluate(view, "window.pageSecret='secret';1") == "1");
    for (const char* attack : {"typeof window.exampleToolbar", "new Function('return typeof exampleToolbar')()", "typeof window.webkit?.messageHandlers?._neoastra_channel_1",
                               "typeof document.querySelector('iframe').contentWindow.exampleToolbar"})
        assert(evaluate(view, attack) == "\"undefined\"");
    (void)evaluate(view, "(()=>{try{exampleToolbar.postMessage('forged')}catch{}try{webkit.messageHandlers._neoastra_channel_1.postMessage('forged')}catch{}return 1})()");
    const auto settle = g_get_monotonic_time() + 300 * 1000;
    wait_until([&] { return g_get_monotonic_time() > settle; });
    assert(messages.received.size() == 1);
    const std::string hostile = "quote' \" \\ </script> ${1+1} \xe2\x98\x83";
    assert(neoastra_view_post_script_message(view, string_view(added.text), string_view(hostile), nullptr) == NEOASTRA_OK);
    wait_until([&] { return messages.received.size() == 2; });
    assert(messages.received[1] == "echo:" + hostile);
    // WebKitGTK does not tell the frame of a message: a world with a binding takes no script that runs in all frames, and a world
    // with such a script takes no binding. Another world is not concerned.
    neoastra_script_options_t all_frames{};
    all_frames.size = sizeof(all_frames);
    all_frames.version = 1;
    all_frames.injection_time = NEOASTRA_SCRIPT_DOCUMENT_START;
    all_frames.isolated_world = 1;
    all_frames.world_name = string_view(world);
    const std::string plain = "window.plain=1;";
    assert(neoastra_view_add_script_async(view, string_view(plain), &all_frames, script_evaluated, &canceled, nullptr, nullptr) == NEOASTRA_ERROR_NOT_SUPPORTED);
    const std::string other_world = "example.other";
    all_frames.world_name = string_view(other_world);
    completion elsewhere;
    assert(neoastra_view_add_script_async(view, string_view(plain), &all_frames, script_evaluated, &elsewhere, nullptr, nullptr) == NEOASTRA_OK);
    wait_for(elsewhere);
    assert(elsewhere.result == NEOASTRA_OK);
    // A removed script has no channel any more.
    assert(neoastra_view_remove_script(view, string_view(added.text)) == NEOASTRA_OK);
    assert(neoastra_view_post_script_message(view, string_view(added.text), string_view(hostile), nullptr) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    all_frames.world_name = string_view(world);
    completion everywhere;
    assert(neoastra_view_add_script_async(view, string_view(plain), &all_frames, script_evaluated, &everywhere, nullptr, nullptr) == NEOASTRA_OK);
    wait_for(everywhere);
    assert(everywhere.result == NEOASTRA_OK);
    assert(neoastra_view_add_script_async(view, string_view(source), &options, script_evaluated, &canceled, nullptr, nullptr) == NEOASTRA_ERROR_NOT_SUPPORTED);
    // Once that script is gone, the world takes a binding again.
    assert(neoastra_view_remove_script(view, string_view(everywhere.text)) == NEOASTRA_OK);
    completion again;
    assert(neoastra_view_add_script_async(view, string_view(source), &options, script_evaluated, &again, nullptr, nullptr) == NEOASTRA_OK);
    wait_for(again);
    assert(again.result == NEOASTRA_OK);
    assert(neoastra_view_remove_script(view, string_view(again.text)) == NEOASTRA_OK);
    assert(neoastra_view_remove_script(view, string_view(elsewhere.text)) == NEOASTRA_OK);
    assert(neoastra_view_set_event_callback(view, nullptr, nullptr) == NEOASTRA_OK);
    neoastra_view_release(view);
    neoastra_window_release(window);
    neoastra_environment_release(environment);
}

int main() {
    // Before anything logs: the renderer test counts the warnings of GTK's renderers.
    g_log_set_writer_func(count_gsk_warnings, nullptr, nullptr);
    char* created = g_dir_make_tmp("neoastra-linux-backend-tests-XXXXXX", nullptr);
    assert(created != nullptr);
    const auto base = std::filesystem::canonical(created);
    g_free(created);
    // Keeps what the default session stores inside the directory that the test removes.
    g_setenv("XDG_DATA_HOME", (base / "xdg-data").c_str(), TRUE);
    g_setenv("XDG_CACHE_HOME", (base / "xdg-cache").c_str(), TRUE);
    // The pages of these tests are their own text. WebKitGTK cannot start the sandbox of its web process where a system
    // keeps unprivileged user namespaces from it, as a runner of GitHub Actions does, and a page then does not load.
    g_setenv("WEBKIT_DISABLE_SANDBOX_THIS_IS_DANGEROUS", "1", TRUE);

    test_renderer_is_gl_on_wayland_with_the_nvidia_driver();
    test_dmabuf_renderer_is_off_on_kde_wayland_with_webkitgtk_2_54();
    test_permission_kinds_follow_the_request_type();
    test_root_path_rules(base);
    test_root_removal_outlasts_a_writer(base);
    test_opened_applications_do_not_get_the_renderer_of_neoastra();
    // A copy: the attach may set the variable, which can free the value read before.
    auto* renderer_before = g_strdup(g_getenv("GSK_RENDERER"));
    assert(!gtk_is_initialized());

    neoastra_app_options_t options{};
    options.size = sizeof(options);
    options.version = 1;
    options.shutdown_mode = NEOASTRA_APP_SHUTDOWN_EXPLICIT;
    neoastra_app_t* app = nullptr;
    assert(neoastra_app_attach(&options, &app, nullptr) == NEOASTRA_OK && app != nullptr);

    test_windows_draw_with_the_renderer_chosen_for_them(app, renderer_before);
    g_free(renderer_before);
    test_window_reports_the_size_it_has(app);
    test_view_leaves_its_window(app);
    test_view_can_be_released_from_a_multi_event_drop(app);
    test_retained_native_widgets_do_not_keep_freed_view_userdata(app);
    test_retained_history_list_detaches_when_the_widget_dies_first(app);
    test_retained_closed_window_does_not_write_to_freed_backend_state(app);
    test_resource_callback_can_release_its_view_and_environment(app);
    test_views_share_their_window(app);
    test_bounded_view_keeps_its_place(app);
    test_filling_view_goes_below_a_bounded_view(app);
    test_key_chords_reach_the_host(app);
    test_view_moves_to_the_window_of_its_anchor(app);
    test_script_world_channel(app);
    test_views_follow_the_menu_host(app);
    test_tab_key_setting_reaches_the_view(app);
    test_media_capture_is_available_to_the_view(app);
    test_a_microphone_and_a_camera_are_asked_about_one_by_one(app);
    test_file_input_waits_for_a_deferred_answer(app);
    test_history_navigation_setting_reaches_the_view(app);
    test_an_address_allowed_in_a_subframe_does_not_load_in_the_main_frame(app);
    test_peer_connections_setting_reaches_the_view(app);
    test_user_data_roots(app, base);

    assert(neoastra_app_detach(app, nullptr) == NEOASTRA_OK);
    neoastra_app_release(app);

    std::error_code ignored;
    std::filesystem::remove_all(base, ignored);
    return 0;
}
