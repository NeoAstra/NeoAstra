#include "neoastra.h"

static_assert(NEOASTRA_HARD_MAXIMUM_MESSAGE_SIZE == 2147483647u);

#ifdef NDEBUG
#undef NDEBUG
#endif
#include <cassert>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <string>
#include <type_traits>

namespace {

struct log_capture {
    uint32_t calls{};
    bool valid{true};
};

struct close_capture {
    uint32_t calls{};
    neoastra_decision_t* decision{};
};

void NEOASTRA_CALL capture_close(void* context, const neoastra_event_t* event) {
    auto* capture = static_cast<close_capture*>(context);
    if (!event || event->header.type != NEOASTRA_EVENT_WINDOW_CLOSE_REQUESTED) return;
    ++capture->calls;
    assert(event->value == NEOASTRA_WINDOW_CLOSE_PROGRAMMATIC);
    assert(event->native_code == 1);
    assert(event->decision != nullptr);
    assert(neoastra_decision_get_kind(event->decision) == NEOASTRA_DECISION_WINDOW_CLOSE);
    assert(neoastra_decision_get_default_action(event->decision) == NEOASTRA_DECISION_CANCEL);
    assert(neoastra_decision_get_deadline_ns(event->decision) != 0);
    assert(neoastra_decision_defer(event->decision) == NEOASTRA_OK);
    neoastra_decision_retain(event->decision);
    capture->decision = event->decision;
}

void NEOASTRA_CALL capture_log(void* context, neoastra_log_level_t level,
                                  neoastra_string_view_t category, neoastra_string_view_t message,
                                  uint64_t thread_id, uint64_t timestamp_ns, int64_t native_code, uint64_t object_id) {
    auto* capture = static_cast<log_capture*>(context);
    ++capture->calls;
    capture->valid = capture->valid && level == NEOASTRA_LOG_INFORMATION &&
        category.data != nullptr && category.length != 0 && message.data != nullptr && message.length != 0 &&
        thread_id != 0 && timestamp_ns != 0 && native_code == 0 && object_id == 0;
}

} // namespace

static_assert(std::is_same_v<std::underlying_type_t<neoastra_result_t>, int32_t>);
static_assert(std::is_same_v<std::underlying_type_t<neoastra_support_level_t>, uint32_t>);
static_assert(std::is_same_v<std::underlying_type_t<neoastra_app_shutdown_mode_t>, uint32_t>);
static_assert(std::is_same_v<std::underlying_type_t<neoastra_native_parent_kind_t>, uint32_t>);
static_assert(std::is_same_v<std::underlying_type_t<neoastra_native_handle_kind_t>, uint32_t>);
static_assert(std::is_same_v<std::underlying_type_t<neoastra_window_state_t>, uint32_t>);
static_assert(std::is_same_v<std::underlying_type_t<neoastra_title_bar_style_t>, uint32_t>);
static_assert(std::is_same_v<std::underlying_type_t<neoastra_view_setting_t>, uint32_t>);
static_assert(std::is_same_v<std::underlying_type_t<neoastra_option_state_t>, uint32_t>);
static_assert(std::is_same_v<std::underlying_type_t<neoastra_script_injection_time_t>, uint32_t>);
static_assert(std::is_same_v<std::underlying_type_t<neoastra_decision_action_t>, uint32_t>);
static_assert(std::is_same_v<std::underlying_type_t<neoastra_decision_kind_t>, uint32_t>);
static_assert(std::is_same_v<std::underlying_type_t<neoastra_window_close_reason_t>, uint32_t>);
static_assert(std::is_same_v<std::underlying_type_t<neoastra_window_attribute_t>, uint32_t>);
static_assert(std::is_same_v<std::underlying_type_t<neoastra_window_resize_edge_t>, uint32_t>);
static_assert(std::is_same_v<std::underlying_type_t<neoastra_permission_kind_t>, uint32_t>);
static_assert(std::is_same_v<std::underlying_type_t<neoastra_process_failure_kind_t>, uint32_t>);
static_assert(std::is_same_v<std::underlying_type_t<neoastra_event_type_t>, uint32_t>);
static_assert(std::is_same_v<std::underlying_type_t<neoastra_capability_t>, uint32_t>);
static_assert(std::is_same_v<std::underlying_type_t<neoastra_log_level_t>, uint32_t>);
static_assert(std::is_same_v<std::underlying_type_t<neoastra_resource_kind_t>, uint32_t>);
static_assert(std::is_same_v<std::underlying_type_t<neoastra_resource_body_kind_t>, uint32_t>);
static_assert(std::is_same_v<std::underlying_type_t<neoastra_capture_format_t>, uint32_t>);
static_assert(NEOASTRA_ERROR_SECURITY == -14);
static_assert(NEOASTRA_SUPPORT_LIMITED == 3);
static_assert(NEOASTRA_APP_SHUTDOWN_ON_MAIN_WINDOW_CLOSED == 2);
static_assert(NEOASTRA_NATIVE_PARENT_GTK_WIDGET == 3);
static_assert(NEOASTRA_NATIVE_PARENT_UIKIT_UIVIEW == 4);
static_assert(NEOASTRA_NATIVE_PARENT_ANDROID_VIEW_GROUP == 5);
static_assert(NEOASTRA_NATIVE_HANDLE_WEBKITGTK_WEBVIEW == 9);
static_assert(NEOASTRA_NATIVE_HANDLE_UIKIT_UIVIEW == 10);
static_assert(NEOASTRA_NATIVE_HANDLE_ANDROID_WEBVIEW == 12);
static_assert(NEOASTRA_WINDOW_FULLSCREEN == 3);
static_assert(NEOASTRA_OPTION_DISABLED == 2);
static_assert(NEOASTRA_SCRIPT_DOCUMENT_END == 1);
static_assert(NEOASTRA_DECISION_DOWNLOAD == 5);
static_assert(NEOASTRA_DECISION_HANDLED_EXTERNAL == 6);
static_assert(NEOASTRA_DECISION_ALLOW_SUBFRAME == 7);
static_assert(NEOASTRA_DECISION_CLIENT_CERTIFICATE == 10);
static_assert(NEOASTRA_DECISION_WINDOW_CLOSE == 11);
static_assert(NEOASTRA_WINDOW_CLOSE_PROGRAMMATIC == 5);
static_assert(NEOASTRA_PERMISSION_PERSISTENT_STORAGE == 12);
static_assert(NEOASTRA_PROCESS_FAILURE_PROCESS_UNRESPONSIVE == 3);
static_assert(NEOASTRA_EVENT_CLIENT_CERTIFICATE_REQUESTED == 33 && NEOASTRA_EVENT_APPLICATION_SESSION_END == 37 && NEOASTRA_EVENT_EXTERNAL_OPEN_COMPLETED == 38);
static_assert(NEOASTRA_EVENT_DISPLAYS_CHANGED == 39 && NEOASTRA_EVENT_WINDOW_DISPLAY_CHANGED == 40);
static_assert(NEOASTRA_EVENT_SCRIPT_MESSAGE_RECEIVED == 41);
static_assert(std::is_same_v<std::underlying_type_t<neoastra_window_capability_t>, uint32_t>);
static_assert(NEOASTRA_WINDOW_CAPABILITY_DISPLAYS == 0 && NEOASTRA_WINDOW_CAPABILITY_PLACEMENT == 1 && NEOASTRA_WINDOW_CAPABILITY_VIRTUAL_DESKTOPS == 2 && NEOASTRA_WINDOW_CAPABILITY_VIRTUAL_DESKTOP_MOVE == 3 && NEOASTRA_WINDOW_CAPABILITY_ALL_VIRTUAL_DESKTOPS == 4);
static_assert(NEOASTRA_WINDOW_SHOW_IN_TASKBAR == 3 && NEOASTRA_WINDOW_ALL_VIRTUAL_DESKTOPS == 4);
static_assert(NEOASTRA_DISPLAY_PRIMARY == 1 && NEOASTRA_DISPLAY_WORK_AREA_REPORTED == 2 && NEOASTRA_DISPLAY_ID_PERSISTENT == 4 && NEOASTRA_DISPLAY_ROTATION_REPORTED == 8);
static_assert(NEOASTRA_VIRTUAL_DESKTOP_CURRENT_KNOWN == 1 && NEOASTRA_VIRTUAL_DESKTOP_ON_CURRENT == 2);
static_assert(std::is_same_v<std::underlying_type_t<neoastra_external_open_status_t>, uint32_t>);
static_assert(NEOASTRA_EXTERNAL_OPEN_OPENED == 0 && NEOASTRA_EXTERNAL_OPEN_REFUSED == 1 && NEOASTRA_EXTERNAL_OPEN_FAILED == 2);
static_assert(NEOASTRA_NAVIGATION_REQUEST_MAIN_FRAME == 1 && NEOASTRA_NAVIGATION_REQUEST_USER_INITIATED == 2 && NEOASTRA_NEW_WINDOW_REQUEST_USER_INITIATED == 1);
static_assert(NEOASTRA_REQUEST_LINK_ACTIVATED == 4 && NEOASTRA_REQUEST_LINK_ACTIVATION_REPORTED == 8);
static_assert(NEOASTRA_NAVIGATION_REQUEST_KIND_MASK == 0xf0 && NEOASTRA_NAVIGATION_REQUEST_KIND_UNKNOWN == 0);
static_assert(NEOASTRA_NAVIGATION_REQUEST_FRAME_UNKNOWN == 0x100);
static_assert(NEOASTRA_NAVIGATION_REQUEST_KIND_NEW_DOCUMENT == 0x10 && NEOASTRA_NAVIGATION_REQUEST_KIND_RELOAD == 0x20 && NEOASTRA_NAVIGATION_REQUEST_KIND_BACK_FORWARD == 0x30);
static_assert(NEOASTRA_BUILD_FEATURE_EXTERNAL_OPEN_CHECK == 1 && NEOASTRA_BUILD_FEATURE_HISTORY_NAVIGATION == 2 && NEOASTRA_BUILD_FEATURE_NAVIGATION_COMMIT == 4 && NEOASTRA_BUILD_FEATURE_MESSAGE_BATCH == 8 && NEOASTRA_BUILD_FEATURE_DISPLAYS == 16);
static_assert(NEOASTRA_BUILD_FEATURE_SCRIPT_WORLD_CHANNEL == 32);
static_assert(NEOASTRA_BUILD_FEATURE_USER_DATA_ROOT_DELETION == 64);
static_assert(NEOASTRA_BUILD_FEATURE_PEER_CONNECTIONS == 128);
static_assert(NEOASTRA_CAPABILITY_FULLSCREEN_DECISIONS == 32 && NEOASTRA_CAPABILITY_VIEW_PLACEMENT == 33 && NEOASTRA_CAPABILITY_SCRIPT_WORLD_CHANNEL == 34);
static_assert(NEOASTRA_LOG_CRITICAL == 5);
static_assert((NEOASTRA_PROCESS_FAILURE_KIND_MASK & NEOASTRA_PROCESS_FAILURE_CRASHED) == 0);
static_assert(NEOASTRA_PROCESS_FAILURE_DOCUMENT_INTACT == (UINT64_C(1) << 35) && (NEOASTRA_PROCESS_FAILURE_KIND_MASK & NEOASTRA_PROCESS_FAILURE_DOCUMENT_INTACT) == 0);
static_assert(NEOASTRA_RESOURCE_MANIFEST == 12);
static_assert(NEOASTRA_RESOURCE_BODY_FILE == 2);
static_assert(NEOASTRA_CAPTURE_FORMAT_PNG == 0 && NEOASTRA_CAPTURE_FORMAT_JPEG == 1);
static_assert(NEOASTRA_VIEW_SETTING_DEFAULT_SCRIPT_DIALOGS == 5 && NEOASTRA_VIEW_SETTING_TAB_FOCUSES_LINKS == 6 && NEOASTRA_VIEW_SETTING_HISTORY_NAVIGATION == 7 && NEOASTRA_VIEW_SETTING_PEER_CONNECTIONS == 8);
static_assert(NEOASTRA_BRIDGE_DISABLED == 0 && NEOASTRA_BRIDGE_TRUSTED_ORIGINS == 1 && NEOASTRA_BRIDGE_TRUST_ENTIRE_VIEW == 2);
static_assert(sizeof(void*) == 8, "ABI 1.0 targets the current 64-bit primary platforms");
static_assert(sizeof(neoastra_struct_header_t) == 8);
static_assert(sizeof(neoastra_string_view_t) == 16);
static_assert(sizeof(neoastra_point_t) == 8);
static_assert(sizeof(neoastra_size_t) == 8);
static_assert(sizeof(neoastra_title_bar_t) == 32 && offsetof(neoastra_title_bar_t, right_inset) == 28);
static_assert(sizeof(neoastra_rect_t) == 16);
static_assert(sizeof(neoastra_color_t) == 4);
static_assert(sizeof(neoastra_native_parent_t) == 24 && offsetof(neoastra_native_parent_t, handle) == 16);
static_assert(sizeof(neoastra_native_handle_t) == 24 && offsetof(neoastra_native_handle_t, value) == 16);
static_assert(sizeof(neoastra_event_header_t) == 32 && offsetof(neoastra_event_header_t, sequence) == 16);
static_assert(sizeof(neoastra_event_t) == 160 && offsetof(neoastra_event_t, download) == 152);
static_assert(sizeof(neoastra_capability_info_t) == 40 && offsetof(neoastra_capability_info_t, details) == 24);
static_assert(sizeof(neoastra_app_options_t) == 56 && offsetof(neoastra_app_options_t, log_callback) == 40);
static_assert(sizeof(neoastra_environment_options_t) == 96 && offsetof(neoastra_environment_options_t, custom_scheme_stride) == 88);
static_assert(sizeof(neoastra_profile_options_t) == 32 && offsetof(neoastra_profile_options_t, ephemeral) == 24);
static_assert(sizeof(neoastra_window_options_t) == 80 && offsetof(neoastra_window_options_t, background_color) == 72);
static_assert(sizeof(neoastra_view_options_t) == 104 && offsetof(neoastra_view_options_t, bridge_policy) == 92 && offsetof(neoastra_view_options_t, bridge_origins) == 96);
// Version 1 of the script options ends before binding_name, which version 2 appends: a caller of version 1 passes 40.
static_assert(sizeof(neoastra_script_options_t) == 56 && offsetof(neoastra_script_options_t, world_name) == 24 && offsetof(neoastra_script_options_t, binding_name) == 40);
static_assert(sizeof(neoastra_capture_options_t) == 40 && offsetof(neoastra_capture_options_t, full_page) == 16 && offsetof(neoastra_capture_options_t, region) == 24);
static_assert(sizeof(neoastra_decision_response_t) == 80 && offsetof(neoastra_decision_response_t, target_view) == 64);
static_assert(sizeof(neoastra_download_info_t) == 88 && offsetof(neoastra_download_info_t, failure_reason) == 72);
static_assert(sizeof(neoastra_runtime_info_t) == 104 && offsetof(neoastra_runtime_info_t, build_features) == 88);
static_assert(sizeof(neoastra_cookie_t) == 88 && offsetof(neoastra_cookie_t, expires_unix_ms) == 72);
static_assert(sizeof(neoastra_resource_request_t) == 96 && offsetof(neoastra_resource_request_t, body_length) == 88);
static_assert(sizeof(neoastra_resource_response_t) == 120 && offsetof(neoastra_resource_response_t, release) == 112);
static_assert(sizeof(neoastra_custom_scheme_t) == 64 && offsetof(neoastra_custom_scheme_t, resource_provider) == 40);
static_assert(sizeof(neoastra_display_info_t) == 96 && offsetof(neoastra_display_info_t, id) == 8 && offsetof(neoastra_display_info_t, name) == 24);
static_assert(offsetof(neoastra_display_info_t, bounds) == 40 && offsetof(neoastra_display_info_t, work_area) == 56 && offsetof(neoastra_display_info_t, scale_factor) == 72);
static_assert(offsetof(neoastra_display_info_t, refresh_rate) == 80 && offsetof(neoastra_display_info_t, rotation_degrees) == 88 && offsetof(neoastra_display_info_t, flags) == 92);
static_assert(sizeof(neoastra_virtual_desktop_info_t) == 32 && offsetof(neoastra_virtual_desktop_info_t, flags) == 8 && offsetof(neoastra_virtual_desktop_info_t, id) == 16);

#define NEO_ASSERT_STANDARD_LAYOUT(type) static_assert(std::is_standard_layout_v<type>)
NEO_ASSERT_STANDARD_LAYOUT(neoastra_string_view_t);
NEO_ASSERT_STANDARD_LAYOUT(neoastra_struct_header_t);
NEO_ASSERT_STANDARD_LAYOUT(neoastra_native_parent_t);
NEO_ASSERT_STANDARD_LAYOUT(neoastra_native_handle_t);
NEO_ASSERT_STANDARD_LAYOUT(neoastra_event_header_t);
NEO_ASSERT_STANDARD_LAYOUT(neoastra_event_t);
NEO_ASSERT_STANDARD_LAYOUT(neoastra_capability_info_t);
NEO_ASSERT_STANDARD_LAYOUT(neoastra_app_options_t);
NEO_ASSERT_STANDARD_LAYOUT(neoastra_environment_options_t);
NEO_ASSERT_STANDARD_LAYOUT(neoastra_profile_options_t);
NEO_ASSERT_STANDARD_LAYOUT(neoastra_window_options_t);
NEO_ASSERT_STANDARD_LAYOUT(neoastra_view_options_t);
NEO_ASSERT_STANDARD_LAYOUT(neoastra_script_options_t);
NEO_ASSERT_STANDARD_LAYOUT(neoastra_capture_options_t);
NEO_ASSERT_STANDARD_LAYOUT(neoastra_decision_response_t);
NEO_ASSERT_STANDARD_LAYOUT(neoastra_download_info_t);
NEO_ASSERT_STANDARD_LAYOUT(neoastra_runtime_info_t);
NEO_ASSERT_STANDARD_LAYOUT(neoastra_cookie_t);
NEO_ASSERT_STANDARD_LAYOUT(neoastra_resource_request_t);
NEO_ASSERT_STANDARD_LAYOUT(neoastra_resource_response_t);
NEO_ASSERT_STANDARD_LAYOUT(neoastra_custom_scheme_t);
NEO_ASSERT_STANDARD_LAYOUT(neoastra_display_info_t);
NEO_ASSERT_STANDARD_LAYOUT(neoastra_virtual_desktop_info_t);
#undef NEO_ASSERT_STANDARD_LAYOUT

int main() {
    assert(neoastra_get_abi_version_major() == NEOASTRA_ABI_VERSION_MAJOR);
    assert(neoastra_get_abi_version_minor() == NEOASTRA_ABI_VERSION_MINOR);
    auto version = neoastra_get_version();
    assert(version.data != nullptr && version.length != 0);

    neoastra_runtime_info_t info{};
    info.size = sizeof(info);
    info.version = 1;
    neoastra_error_t* error = nullptr;
    assert(neoastra_get_runtime_info(&info, &error) == NEOASTRA_OK);
    assert(error == nullptr && info.backend_name.length != 0);
    assert((info.build_features & NEOASTRA_BUILD_FEATURE_EXTERNAL_OPEN_CHECK) != 0);
    assert((info.build_features & NEOASTRA_BUILD_FEATURE_HISTORY_NAVIGATION) != 0);
    assert((info.build_features & NEOASTRA_BUILD_FEATURE_NAVIGATION_COMMIT) != 0);
    assert((info.build_features & NEOASTRA_BUILD_FEATURE_MESSAGE_BATCH) != 0);
    assert((info.build_features & NEOASTRA_BUILD_FEATURE_DISPLAYS) != 0);
    assert((info.build_features & NEOASTRA_BUILD_FEATURE_SCRIPT_WORLD_CHANNEL) != 0);
    assert((info.build_features & NEOASTRA_BUILD_FEATURE_USER_DATA_ROOT_DELETION) != 0);
    // WebKit turns peer connections off for a view; Chromium has no switch for them.
#if defined(__APPLE__) || (defined(__linux__) && !defined(__ANDROID__))
    assert((info.build_features & NEOASTRA_BUILD_FEATURE_PEER_CONNECTIONS) != 0);
#else
    assert((info.build_features & NEOASTRA_BUILD_FEATURE_PEER_CONNECTIONS) == 0);
#endif

    neoastra_app_options_t options{};
    options.size = sizeof(options);
    options.version = 1;
    options.shutdown_mode = NEOASTRA_APP_SHUTDOWN_ON_LAST_WINDOW_CLOSED;
    log_capture logs{};
    options.log_callback = capture_log;
    options.log_context = &logs;
    neoastra_app_t* app = nullptr;
    assert(neoastra_app_create(&options, &app, &error) == NEOASTRA_OK);
    assert(app != nullptr && error == nullptr);
    assert(logs.calls == 1 && logs.valid);

    neoastra_window_options_t window_options{};
    window_options.size = sizeof(window_options);
    window_options.version = 1;
    window_options.bounds = {100, 100, 800, 600};
    window_options.flags = 3;
    neoastra_window_t* window = nullptr;
    assert(neoastra_app_create_window(app, &window_options, &window, &error) == NEOASTRA_OK);
    assert(window != nullptr && error == nullptr);
    // Bounds pair the window origin with its client size, so writing back what was read must leave the window unchanged.
    neoastra_rect_t bounds{};
    assert(neoastra_window_get_bounds(window, &bounds) == NEOASTRA_OK);
    assert(bounds.width == 800 && bounds.height == 600);
    const auto placed = bounds;
    for (int restore = 0; restore < 3; restore++) {
        assert(neoastra_window_set_bounds(window, bounds) == NEOASTRA_OK);
        assert(neoastra_window_get_bounds(window, &bounds) == NEOASTRA_OK);
    }
    assert(bounds.x == placed.x && bounds.y == placed.y && bounds.width == 800 && bounds.height == 600);
    assert(neoastra_window_set_bounds(window, {placed.x, placed.y, 640, 480}) == NEOASTRA_OK);
    assert(neoastra_window_get_bounds(window, &bounds) == NEOASTRA_OK);
    assert(bounds.x == placed.x && bounds.y == placed.y && bounds.width == 640 && bounds.height == 480);
    // The scale of the display is known as soon as the window exists, and not only once it changes.
    double scale_factor{};
    assert(neoastra_window_get_scale_factor(nullptr, &scale_factor) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    assert(neoastra_window_get_scale_factor(window, nullptr) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    assert(neoastra_window_get_scale_factor(window, &scale_factor) == NEOASTRA_OK);
    assert(scale_factor >= 1.0 && scale_factor <= 16.0);
    // What a window shows holds its client area and begins at the top of its frame. It is the bounds with GTK, has a title bar
    // above the client area on Windows and macOS, and begins inside the frame on Windows, whose side borders are not drawn.
    neoastra_rect_t frame{};
    assert(neoastra_window_get_frame(nullptr, &frame) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    assert(neoastra_window_get_frame(window, nullptr) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    assert(neoastra_window_get_bounds(window, &bounds) == NEOASTRA_OK);
    assert(neoastra_window_get_frame(window, &frame) == NEOASTRA_OK);
    assert(frame.y == bounds.y && frame.x >= bounds.x && frame.x - bounds.x < 64);
    assert(frame.width >= bounds.width && frame.width - bounds.width < 64 && frame.height >= bounds.height && frame.height - bounds.height < 256);
    // The displays: the primary one first and only it primary, each with an identifier, a name, and a work area within its bounds.
    uint32_t display_count{};
    assert(neoastra_app_get_display_count(nullptr, &display_count) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    assert(neoastra_app_get_display_count(app, nullptr) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    assert(neoastra_app_get_display_count(app, &display_count) == NEOASTRA_OK && display_count >= 1);
    neoastra_display_info_t display{};
    assert(neoastra_app_get_display(app, 0, &display) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    display.size = sizeof(display);
    display.version = 1;
    assert(neoastra_app_get_display(app, display_count, &display) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    for (uint32_t index = 0; index < display_count; ++index) {
        assert(neoastra_app_get_display(app, index, &display) == NEOASTRA_OK);
        assert(((display.flags & NEOASTRA_DISPLAY_PRIMARY) != 0) == (index == 0));
        assert(display.id.data != nullptr && display.id.length != 0 && display.name.data != nullptr && display.name.length != 0);
        assert(display.bounds.width > 0 && display.bounds.height > 0 && display.work_area.width > 0 && display.work_area.height > 0);
        assert(display.work_area.x >= display.bounds.x && display.work_area.y >= display.bounds.y);
        assert(int64_t{display.work_area.x} + display.work_area.width <= int64_t{display.bounds.x} + display.bounds.width);
        assert(int64_t{display.work_area.y} + display.work_area.height <= int64_t{display.bounds.y} + display.bounds.height);
        assert(display.scale_factor >= 1.0 && display.scale_factor <= 16.0 && display.refresh_rate >= 0.0);
        assert((display.flags & NEOASTRA_DISPLAY_ROTATION_REPORTED) == 0 || display.rotation_degrees % 90 == 0);
    }
    // The display of a window is the one that holds its center, also for a window that is not shown.
    assert(neoastra_window_get_display(nullptr, &display) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    assert(neoastra_window_get_display(window, nullptr) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    assert(neoastra_window_get_bounds(window, &bounds) == NEOASTRA_OK);
    assert(neoastra_app_get_display_at(app, {bounds.x + bounds.width / 2, bounds.y + bounds.height / 2}, &display) == NEOASTRA_OK);
    const std::string center_display(reinterpret_cast<const char*>(display.id.data), static_cast<size_t>(display.id.length));
    assert(neoastra_window_get_display(window, &display) == NEOASTRA_OK);
    assert(std::string(reinterpret_cast<const char*>(display.id.data), static_cast<size_t>(display.id.length)) == center_display);
    // A point far from every display is on the nearest one.
    assert(neoastra_app_get_display_at(app, {-1000000, -1000000}, &display) == NEOASTRA_OK && display.bounds.width > 0);
    neoastra_capability_info_t window_capability{};
    window_capability.size = sizeof(window_capability);
    window_capability.version = 1;
    assert(neoastra_app_get_window_capability(app, static_cast<neoastra_window_capability_t>(5), &window_capability) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    for (uint32_t capability = NEOASTRA_WINDOW_CAPABILITY_DISPLAYS; capability <= NEOASTRA_WINDOW_CAPABILITY_ALL_VIRTUAL_DESKTOPS; ++capability) {
        assert(neoastra_app_get_window_capability(app, static_cast<neoastra_window_capability_t>(capability), &window_capability) == NEOASTRA_OK);
        assert(window_capability.support <= NEOASTRA_SUPPORT_LIMITED && window_capability.details.length != 0);
    }
    assert(neoastra_app_get_window_capability(app, NEOASTRA_WINDOW_CAPABILITY_DISPLAYS, &window_capability) == NEOASTRA_OK && window_capability.support != NEOASTRA_SUPPORT_NONE);
    // A window that is not shown is at no point; a backend that does not know where windows are says so.
    neoastra_window_t* found_window = window;
    const auto found = neoastra_app_get_window_at(app, {bounds.x + bounds.width / 2, bounds.y + bounds.height / 2}, nullptr, &found_window);
    assert((found == NEOASTRA_OK || found == NEOASTRA_ERROR_NOT_SUPPORTED) && found_window == nullptr);
    assert(neoastra_app_get_window_at(app, {0, 0}, nullptr, nullptr) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    neoastra_virtual_desktop_info_t desktop{};
    assert(neoastra_window_get_virtual_desktop(window, &desktop) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    desktop.size = sizeof(desktop);
    desktop.version = 1;
    const auto desktop_result = neoastra_window_get_virtual_desktop(window, &desktop);
    assert(desktop_result == NEOASTRA_OK || desktop_result == NEOASTRA_ERROR_NOT_SUPPORTED || desktop_result == NEOASTRA_ERROR_INVALID_STATE);
    assert(desktop_result == NEOASTRA_OK || (desktop.flags == 0 && desktop.id.length == 0));
    assert(neoastra_window_move_to_virtual_desktop(window, neoastra_string_view_t{}) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    uint32_t all_desktops = 1;
    assert(neoastra_window_get_attribute(window, NEOASTRA_WINDOW_ALL_VIRTUAL_DESKTOPS, &all_desktops) == NEOASTRA_OK && all_desktops == 0);
    const auto joined = neoastra_window_set_attribute(window, NEOASTRA_WINDOW_ALL_VIRTUAL_DESKTOPS, 1);
    assert(joined == NEOASTRA_OK || joined == NEOASTRA_ERROR_NOT_SUPPORTED);
    assert(neoastra_window_get_attribute(window, NEOASTRA_WINDOW_ALL_VIRTUAL_DESKTOPS, &all_desktops) == NEOASTRA_OK && all_desktops == (joined == NEOASTRA_OK ? 1u : 0u));
    if (joined == NEOASTRA_OK) assert(neoastra_window_set_attribute(window, NEOASTRA_WINDOW_ALL_VIRTUAL_DESKTOPS, 0) == NEOASTRA_OK);
    assert(neoastra_window_set_attribute(window, static_cast<neoastra_window_attribute_t>(5), 1) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    double converted_x{}, converted_y{};
    assert(neoastra_view_point_to_screen(nullptr, 1, 2, &converted_x, &converted_y) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    assert(neoastra_view_point_from_screen(nullptr, 1, 2, &converted_x, &converted_y) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    assert(neoastra_window_set_maximum_size(window, {1200, 900}) == NEOASTRA_OK);
    assert(neoastra_window_set_minimum_size(window, {320, 200}) == NEOASTRA_OK);
    neoastra_size_t size{};
    assert(neoastra_window_get_minimum_size(window, &size) == NEOASTRA_OK);
    assert(size.width == 320 && size.height == 200);
    assert(neoastra_window_get_maximum_size(window, &size) == NEOASTRA_OK);
    assert(size.width == 1200 && size.height == 900);
    assert(neoastra_window_set_minimum_size(window, {1300, 200}) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    assert(neoastra_window_set_state(window, NEOASTRA_WINDOW_NORMAL) == NEOASTRA_OK);
    neoastra_window_state_t state{};
    assert(neoastra_window_get_state(window, &state) == NEOASTRA_OK);
    uint32_t attribute{};
    assert(neoastra_window_get_attribute(window, NEOASTRA_WINDOW_RESIZABLE, &attribute) == NEOASTRA_OK);
    assert(attribute == 1);
    assert(neoastra_window_set_attribute(window, NEOASTRA_WINDOW_RESIZABLE, 0) == NEOASTRA_OK);
    assert(neoastra_window_get_attribute(window, NEOASTRA_WINDOW_RESIZABLE, &attribute) == NEOASTRA_OK);
    assert(attribute == 0);
    assert(neoastra_window_set_attribute(window, NEOASTRA_WINDOW_RESIZABLE, 1) == NEOASTRA_OK);
    assert(neoastra_window_begin_resize(window, static_cast<neoastra_window_resize_edge_t>(99)) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    neoastra_title_bar_t title_bar{};
    assert(neoastra_window_get_title_bar(window, &title_bar) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    title_bar.size = sizeof(title_bar);
    title_bar.version = 1;
    assert(neoastra_window_get_title_bar(window, &title_bar) == NEOASTRA_OK);
    assert(title_bar.style == NEOASTRA_TITLE_BAR_DEFAULT && title_bar.left_inset == 0 && title_bar.right_inset == 0);
    title_bar.style = static_cast<neoastra_title_bar_style_t>(99);
    assert(neoastra_window_set_title_bar(window, &title_bar) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    title_bar.style = NEOASTRA_TITLE_BAR_OVERLAY;
    title_bar.height = 513;
    assert(neoastra_window_set_title_bar(window, &title_bar) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    title_bar.height = 40;
    assert(neoastra_window_set_title_bar(window, &title_bar) == NEOASTRA_OK);
    assert(neoastra_window_get_title_bar(window, &title_bar) == NEOASTRA_OK);
    assert(title_bar.style == NEOASTRA_TITLE_BAR_OVERLAY && title_bar.height >= 0 && title_bar.left_inset >= 0 && title_bar.right_inset >= 0);
    title_bar.style = NEOASTRA_TITLE_BAR_DEFAULT;
    assert(neoastra_window_set_title_bar(window, &title_bar) == NEOASTRA_OK);
    assert(neoastra_window_set_background_color(nullptr, neoastra_color_t{12, 34, 56, 255}) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    assert(neoastra_window_set_background_color(window, neoastra_color_t{12, 34, 56, 255}) == NEOASTRA_OK);
    assert(neoastra_window_set_background_color(window, neoastra_color_t{255, 255, 255, 255}) == NEOASTRA_OK);
    assert(neoastra_view_set_setting(nullptr, NEOASTRA_VIEW_SETTING_BROWSER_ACCELERATOR_KEYS, 0) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    assert(neoastra_view_open_devtools(nullptr) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    assert(neoastra_view_move_pointer(nullptr, 1, 2) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    assert(neoastra_view_set_setting(nullptr, NEOASTRA_VIEW_SETTING_DEFAULT_SCRIPT_DIALOGS, 0) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    assert(neoastra_view_set_setting(nullptr, NEOASTRA_VIEW_SETTING_TAB_FOCUSES_LINKS, 1) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    assert(neoastra_view_set_setting(nullptr, NEOASTRA_VIEW_SETTING_HISTORY_NAVIGATION, 0) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    assert(neoastra_view_set_setting(nullptr, NEOASTRA_VIEW_SETTING_PEER_CONNECTIONS, 0) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    // A batch without a view posts nothing and says so.
    const uint8_t message_bytes[] = {'{', '}'};
    const neoastra_string_view_t messages[] = {{message_bytes, sizeof(message_bytes)}, {message_bytes, sizeof(message_bytes)}};
    uint32_t posted = 7;
    assert(neoastra_view_post_messages(nullptr, messages, 2, 1, &posted, &error) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    assert(posted == 0 && error != nullptr);
    neoastra_error_release(error);
    error = nullptr;
    assert(neoastra_view_post_messages(nullptr, nullptr, 0, 1, nullptr, nullptr) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    neoastra_capture_options_t capture{};
    capture.size = sizeof(capture);
    capture.version = 1;
    neoastra_operation_t* capture_operation = reinterpret_cast<neoastra_operation_t*>(&capture);
    assert(neoastra_view_capture_async(nullptr, &capture, nullptr, nullptr, &capture_operation, &error) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    assert(capture_operation == nullptr && error != nullptr);
    neoastra_error_release(error);
    error = nullptr;
    assert(state == NEOASTRA_WINDOW_NORMAL);
    close_capture closes{};
    assert(neoastra_app_set_event_callback(app, capture_close, &closes) == NEOASTRA_OK);
    assert(neoastra_window_close(window) == NEOASTRA_OK);
    assert(neoastra_window_close(window) == NEOASTRA_OK);
    assert(closes.calls == 1 && closes.decision != nullptr);
    neoastra_decision_response_t close_response{};
    close_response.size = sizeof(close_response);
    close_response.version = 1;
    close_response.action = NEOASTRA_DECISION_CANCEL;
    assert(neoastra_decision_complete(closes.decision, &close_response, &error) == NEOASTRA_OK);
    assert(neoastra_decision_complete(closes.decision, &close_response, &error) == NEOASTRA_ERROR_INVALID_STATE);
    if (error) { neoastra_error_release(error); error = nullptr; }
    neoastra_decision_release(closes.decision);
    double zoom{};
    assert(neoastra_view_get_zoom_factor(nullptr, &zoom) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    assert(neoastra_view_set_zoom_factor(nullptr, 1.0) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    assert(neoastra_view_set_visible(nullptr, 1) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    assert(neoastra_view_focus(nullptr) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    assert(neoastra_view_set_key_chord_callback(nullptr, nullptr, nullptr) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    assert(neoastra_view_place_over(nullptr, nullptr, 0, 0, 1, 1, nullptr) == NEOASTRA_ERROR_INVALID_ARGUMENT);
    const neoastra_string_view_t some_root{reinterpret_cast<const uint8_t*>("root"), 4};
    neoastra_operation_t* deletion = nullptr;
    assert(neoastra_app_delete_user_data_root_async(nullptr, some_root, [](void*, neoastra_result_t, const neoastra_error_t*) {}, nullptr, &deletion, nullptr) == NEOASTRA_ERROR_INVALID_ARGUMENT && deletion == nullptr);
    assert(neoastra_app_delete_user_data_root_async(app, some_root, nullptr, nullptr, &deletion, nullptr) == NEOASTRA_ERROR_INVALID_ARGUMENT && deletion == nullptr);
    neoastra_app_quit(app, 7);
    neoastra_app_release(app);
    neoastra_window_release(window);
    return 0;
}
