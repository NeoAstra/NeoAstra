#include "native_internal.hpp"
#include "operation_completion.hpp"

#include <algorithm>
#include <cctype>
#include <cmath>
#include <cstddef>
#include <cstring>
#include <new>
#include <stdexcept>

#if defined(__APPLE__)
#include <TargetConditionals.h>
#endif

namespace {

constexpr uint32_t known_custom_scheme_flags = NEOASTRA_CUSTOM_SCHEME_HAS_AUTHORITY |
    NEOASTRA_CUSTOM_SCHEME_SECURE | NEOASTRA_CUSTOM_SCHEME_CORS_ENABLED |
    NEOASTRA_CUSTOM_SCHEME_APPLICATION | NEOASTRA_CUSTOM_SCHEME_SERVICE_WORKERS;

bool valid_user_data_root(neoastra_string_view_t root) noexcept {
    return neo_valid_utf8(root) && neo_view_text(root).find('\0') == std::string_view::npos;
}

bool valid_scheme_name(std::string_view name) noexcept {
    if (name.empty() || !std::isalpha(static_cast<unsigned char>(name.front()))) return false;
    for (const auto character : name) {
        const auto byte = static_cast<unsigned char>(character);
        if (!std::isalnum(byte) && character != '+' && character != '-' && character != '.') return false;
    }
    return true;
}

bool built_in_scheme_name(std::string_view name) noexcept {
    constexpr std::string_view built_in_schemes[]{
        "about", "blob", "data", "file", "ftp", "http", "https", "javascript", "ws", "wss"
    };
    for (const auto built_in : built_in_schemes) if (name == built_in) return true;
    return false;
}

bool valid_port(std::string_view port) noexcept {
    if (port.empty()) return false;
    uint32_t value{};
    for (const auto character : port) {
        if (!std::isdigit(static_cast<unsigned char>(character))) return false;
        value = value * 10u + static_cast<uint32_t>(character - '0');
        if (value > 65535u) return false;
    }
    return true;
}

bool valid_origin(std::string_view origin) noexcept {
    while (origin.size() > 1 && origin.back() == '/') origin.remove_suffix(1);
    const auto separator = origin.find("://");
    if (separator == std::string_view::npos || !valid_scheme_name(origin.substr(0, separator)) ||
        separator + 3 >= origin.size() || origin.find_first_of("/?#", separator + 3) != std::string_view::npos) return false;
    const auto authority = origin.substr(separator + 3);
    if (authority.find('@') != std::string_view::npos || authority.find('\\') != std::string_view::npos) return false;
    for (const auto character : authority) {
        const auto byte = static_cast<unsigned char>(character);
        if (byte <= 0x20 || byte == 0x7f) return false;
    }
    if (authority.front() == '[') {
        const auto close = authority.find(']');
        if (close == std::string_view::npos || close == 1) return false;
        if (close + 1 == authority.size()) return true;
        return authority[close + 1] == ':' && valid_port(authority.substr(close + 2));
    }
    const auto port = authority.find(':');
    if (port == 0 || (port != std::string_view::npos &&
        (authority.find(':', port + 1) != std::string_view::npos || !valid_port(authority.substr(port + 1))))) return false;
    return true;
}

const neoastra_custom_scheme_t& custom_scheme_at(const neoastra_environment_options_t* options, uint32_t index) noexcept {
    const auto* bytes = reinterpret_cast<const uint8_t*>(options->custom_schemes);
    return *reinterpret_cast<const neoastra_custom_scheme_t*>(bytes + static_cast<size_t>(index) * options->custom_scheme_stride);
}

bool valid_custom_schemes(const neoastra_environment_options_t* options) noexcept {
    if (options->custom_scheme_count == 0) return options->custom_schemes == nullptr && options->custom_scheme_stride == 0;
    if (!options->custom_schemes || reinterpret_cast<uintptr_t>(options->custom_schemes) % alignof(neoastra_custom_scheme_t) != 0 ||
        options->custom_scheme_stride < sizeof(neoastra_custom_scheme_t) ||
        options->custom_scheme_stride % alignof(neoastra_custom_scheme_t) != 0 ||
        options->custom_scheme_count > SIZE_MAX / options->custom_scheme_stride) return false;
    std::vector<std::string> names;
    try {
        names.reserve(options->custom_scheme_count);
        for (uint32_t index = 0; index < options->custom_scheme_count; ++index) {
            const auto& scheme = custom_scheme_at(options, index);
            if (scheme.size < sizeof(scheme) || scheme.size > options->custom_scheme_stride || scheme.version != 1 || !neo_valid_utf8(scheme.name) ||
                !valid_scheme_name(neo_string(scheme.name)) || !scheme.resource_provider ||
                (scheme.flags & ~known_custom_scheme_flags) != 0 ||
                ((scheme.allowed_origin_count != 0) != (scheme.allowed_origins != nullptr))) return false;
            auto name = neo_string(scheme.name);
            std::transform(name.begin(), name.end(), name.begin(), [](unsigned char value) { return static_cast<char>(std::tolower(value)); });
            if (built_in_scheme_name(name) || std::find(names.begin(), names.end(), name) != names.end()) return false;
            names.push_back(std::move(name));
            for (uint32_t origin = 0; origin < scheme.allowed_origin_count; ++origin) {
                if (!neo_valid_utf8(scheme.allowed_origins[origin]) || !valid_origin(neo_string(scheme.allowed_origins[origin]))) return false;
            }
        }
        return true;
    } catch (...) { return false; }
}

void copy_custom_schemes(neoastra_environment_t* environment, const neoastra_environment_options_t* options) {
    environment->custom_schemes.reserve(options->custom_scheme_count);
    for (uint32_t index = 0; index < options->custom_scheme_count; ++index) {
        const auto& source = custom_scheme_at(options, index);
        neo_custom_scheme_registration target;
        target.name = neo_string(source.name);
        std::transform(target.name.begin(), target.name.end(), target.name.begin(), [](unsigned char value) { return static_cast<char>(std::tolower(value)); });
        target.flags = source.flags;
        target.provider = source.resource_provider;
        target.provider_context = source.resource_provider_context;
        target.allowed_origins.reserve(source.allowed_origin_count);
        for (uint32_t origin = 0; origin < source.allowed_origin_count; ++origin) target.allowed_origins.push_back(neo_string(source.allowed_origins[origin]));
        environment->custom_schemes.push_back(std::move(target));
    }
}

void drain_ui_destructions(neoastra_app_t* app) noexcept {
    for (;;) {
        neo_ui_ref_counted* pending{};
        {
            std::lock_guard lock(app->ui_lifetime_mutex);
            pending = app->pending_ui_destructions;
            app->pending_ui_destructions = nullptr;
        }
        if (!pending) return;
        while (pending) {
            auto* next = pending->pending_ui_next;
            pending->pending_ui_next = nullptr;
            delete pending;
            pending = next;
        }
    }
}

} // namespace

bool neo_bridge_access_allowed(const neoastra_view_t* view, std::string_view uri) noexcept {
    if (!view) return false;
    return neo_bridge_access_allowed_for(view->environment->custom_schemes, view->bridge_origins, view->bridge_policy, uri);
}

bool neo_emit_bridge_message(neoastra_view_t* view, const std::string& message, const std::string& uri, bool main_frame) noexcept {
    if (!view) return false;
    const auto destroyed = view->ui_destroyed.load(std::memory_order_acquire) || view->destroying;
    if (neo_bridge_message_allowed_for(view->environment->custom_schemes, view->bridge_origins,
                                       view->bridge_policy, view->maximum_message_size, destroyed, main_frame, message, uri)) {
        neo_emit_view_message(view, message, uri, main_frame ? 1u : 0u);
        return true;
    }
    if (destroyed) return false;
    if (!main_frame) {
        neo_log(view->environment->app, NEOASTRA_LOG_WARNING, "bridge", "Blocked a web message of a frame that is not the top-level document");
        return false;
    }
    if (!neo_bridge_access_allowed(view, uri)) {
        neo_log(view->environment->app, NEOASTRA_LOG_WARNING, "bridge", "Blocked a web message by the configured bridge policy");
        return false;
    }
    if (message.size() > view->maximum_message_size) {
        neo_log(view->environment->app, NEOASTRA_LOG_WARNING, "bridge", "Blocked a web message that exceeded the configured size limit");
        return false;
    }
    return false;
}

// The object of a binding receives the messages of the host under a key of its script only: a document keeps the object of a
// script removed while it was shown, under the binding name that a script added later takes.
static std::string script_channel_object(std::string_view key) {
    std::string object = "const target=new EventTarget();let onmessage=null;"
              "const channel={postMessage(message){if(typeof message!==\"string\")throw new TypeError(\"A script channel message must be a string.\");post(message);},"
              "addEventListener(type,listener,options){target.addEventListener(type,listener,options);},"
              "removeEventListener(type,listener,options){target.removeEventListener(type,listener,options);},"
              "get onmessage(){return onmessage;},set onmessage(value){onmessage=typeof value===\"function\"?value:null;}};"
              "Object.defineProperty(channel,Symbol.for(\"neoastra.scriptChannel.deliver:";
    object.append(key);
    object += "\"),{value(data){const event=new MessageEvent(\"message\",{data});"
              "if(onmessage){try{onmessage.call(channel,event);}catch(error){setTimeout(()=>{throw error;});}}target.dispatchEvent(event);}});"
              "Object.defineProperty(globalThis,name,{value:Object.freeze(channel),enumerable:false,configurable:false,writable:false});})();\n";
    return object;
}

std::string neo_script_channel_bootstrap_with_origin(std::string_view binding, std::string_view handler) {
    std::string script = "(()=>{\"use strict\";const name=\"";
    script.append(binding);
    script += "\";const handlers=globalThis.webkit&&globalThis.webkit.messageHandlers;const handler=handlers&&handlers[\"";
    script.append(handler);
    script += "\"];if(!handler||Object.prototype.hasOwnProperty.call(globalThis,name))return;"
              "const send=handler.postMessage.bind(handler);const place=globalThis.location;const post=message=>send(place.origin+\"\\n\"+message);";
    return script + script_channel_object(handler);
}

std::string neo_script_channel_bootstrap(std::string_view binding, std::string_view key) {
    std::string script = "(()=>{\"use strict\";const name=\"";
    script.append(binding);
    script += "\";const handlers=globalThis.webkit&&globalThis.webkit.messageHandlers;const handler=handlers&&handlers[name];"
              "if(!handler||Object.prototype.hasOwnProperty.call(globalThis,name))return;"
              "const post=handler.postMessage.bind(handler);";
    return script + script_channel_object(key);
}

std::string neo_script_channel_bootstrap_for_function(std::string_view binding, std::string_view function) {
    std::string script = "(()=>{\"use strict\";const name=\"";
    script.append(binding);
    script += "\";const source=\"";
    script.append(function);
    script += "\";const raw=globalThis[source];try{delete globalThis[source];}catch(_){}"
              "if(window!==window.top||typeof raw!==\"function\"||Object.prototype.hasOwnProperty.call(globalThis,name))return;"
              "const post=message=>raw(message);";
    return script + script_channel_object(function);
}

const char* const neo_script_channel_delivery =
    "const channel=globalThis[name];const deliver=channel&&channel[Symbol.for(\"neoastra.scriptChannel.deliver:\"+key)];"
    "if(typeof deliver===\"function\")deliver(message);";

neoastra_app::~neoastra_app() {
    events.clear();
    logs.clear();
}

void neoastra_app::on_zero_references() noexcept {
    if (ui_thread == std::this_thread::get_id()) {
        if (stopped.load(std::memory_order_acquire) || !platform) {
            delete this;
            return;
        }
        neo_complete_app_shutdown(this);
        delete this;
        return;
    }

    bool delete_now{};
    {
        std::lock_guard lock(platform_mutex);
        delete_now = stopped.load(std::memory_order_acquire) || !platform;
        if (!delete_now) {
            // Failure means that the owning loop can no longer accept work. Keep this
            // zero-reference object pending rather than performing platform teardown here.
            (void)neo_platform_schedule_app_destruction(this);
        }
    }
    if (delete_now) delete this;
}
neoastra_environment::~neoastra_environment() { destroy_ui_once(); }
void neoastra_environment::destroy_ui() noexcept { neo_platform_environment_destroy(this); }
neoastra_profile::~neoastra_profile() { destroy_ui_once(); environment->release(); }
void neoastra_profile::destroy_ui() noexcept { neo_platform_profile_destroy(this); }
neoastra_window::~neoastra_window() {
    destroy_ui_once();
    if (owner) owner->release();
}
void neoastra_window::unregister() noexcept {
    std::lock_guard lock(app->windows_mutex);
    const auto found = app->windows.find(id);
    if (found != app->windows.end() && found->second == this) app->windows.erase(found);
}
void neoastra_window::on_zero_references() noexcept {
    // Lookups retain under the same lock. Remove the weak entry before storage
    // can be deleted, including when platform destruction must wait for the UI.
    unregister();
    neo_ui_ref_counted::on_zero_references();
}
void neoastra_window::destroy_ui() noexcept {
    // Shutdown can destroy the platform window while callers still own handles.
    unregister();
    if (pending_close) {
        auto* decision = pending_close;
        pending_close = nullptr;
        decision->abandon();
        decision->release();
    }
    neo_platform_window_destroy(this);
}
neoastra_view::~neoastra_view() {
    destroy_ui_once();
    if (profile) profile->release();
    if (window) window->release();
    environment->release();
}
void neoastra_view::destroy_ui() noexcept {
    for (;;) {
        neoastra_decision_t* decision{};
        {
            std::lock_guard lock(decisions_mutex);
            destroying = true;
            decision = decisions;
            if (!decision) break;
            decisions = decision->owner_next;
            if (decisions) decisions->owner_previous = nullptr;
            decision->owner = nullptr;
            decision->owner_previous = nullptr;
            decision->owner_next = nullptr;
        }
        decision->abandon();
        decision->release();
    }
    while (!downloads.empty()) {
        auto* download = downloads.back();
        if (!download->retain()) {
            // Its destruction is queued for this thread and can run after this view is deleted.
            download->view = nullptr;
            downloads.pop_back();
            continue;
        }
        download->destroy_ui_once();
        download->release();
    }
    events.clear();
    neo_platform_view_destroy(this);
    if (window) {
        auto& views = window->views;
        views.erase(std::remove(views.begin(), views.end(), this), views.end());
    }
}

bool neo_valid_utf8(neoastra_string_view_t text) noexcept {
    if (text.length == 0) return true;
    if (!text.data || text.length > static_cast<uint64_t>(SIZE_MAX)) return false;
    const auto* current = text.data;
    const auto* end = current + static_cast<size_t>(text.length);
    while (current < end) {
        const uint8_t lead = *current++;
        if (lead <= 0x7f) continue;
        uint32_t codepoint{};
        uint32_t continuation{};
        if (lead >= 0xc2 && lead <= 0xdf) { codepoint = lead & 0x1f; continuation = 1; }
        else if (lead >= 0xe0 && lead <= 0xef) { codepoint = lead & 0x0f; continuation = 2; }
        else if (lead >= 0xf0 && lead <= 0xf4) { codepoint = lead & 0x07; continuation = 3; }
        else return false;
        if (static_cast<size_t>(end - current) < continuation) return false;
        for (uint32_t index = 0; index < continuation; ++index) {
            const uint8_t value = *current++;
            if ((value & 0xc0) != 0x80) return false;
            codepoint = (codepoint << 6) | (value & 0x3f);
        }
        if ((continuation == 2 && codepoint < 0x800) ||
            (continuation == 3 && codepoint < 0x10000) ||
            codepoint > 0x10ffff || (codepoint >= 0xd800 && codepoint <= 0xdfff)) return false;
    }
    return true;
}

std::string neo_string(neoastra_string_view_t text) {
    if (!neo_valid_utf8(text)) throw std::invalid_argument("The string is not valid UTF-8");
    if (text.length == 0) return {};
    return {reinterpret_cast<const char*>(text.data), static_cast<size_t>(text.length)};
}

neoastra_result_t neo_fail(neoastra_error_t** output, neoastra_result_t code, std::string message, int64_t native_code, std::string domain) noexcept {
    if (output) {
        *output = nullptr;
        try { *output = new neoastra_error(code, native_code, std::move(domain), std::move(message)); }
        catch (...) { }
    }
    return code;
}

namespace {

template<class T> void retain(T* value) noexcept { if (value) value->retain(); }
template<class T> void release(T* value) noexcept { if (value) value->release(); }

bool valid_struct(const void* value, uint32_t supplied, size_t required, uint32_t version = 1) noexcept {
    if (!value || supplied < required) return false;
    uint32_t actual_version{};
    std::memcpy(&actual_version, static_cast<const uint8_t*>(value) + sizeof(uint32_t), sizeof(actual_version));
    return actual_version >= 1 && actual_version <= version;
}

// Version 1 of neoastra_script_options_t ends before binding_name.
constexpr uint32_t script_options_v1_size = static_cast<uint32_t>(offsetof(neoastra_script_options_t, binding_name));

bool valid_world_name(std::string_view name) noexcept {
    if (name.empty() || name.size() > 128) return false;
    return std::all_of(name.begin(), name.end(), [](char c) { return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '.' || c == '_' || c == '-'; });
}

// A binding is a global of its world: an identifier, not one of NeoAstra, and none that the world already has.
bool valid_binding_name(std::string_view name) noexcept {
    if (name.empty() || name.size() > 64 || name.substr(0, 9) == "_neoastra") return false;
    const auto start = [](char c) { return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '_' || c == '$'; };
    if (!start(name.front()) || !std::all_of(name.begin() + 1, name.end(), [&](char c) { return start(c) || (c >= '0' && c <= '9'); })) return false;
    for (const std::string_view reserved : {"webkit", "chrome", "window", "self", "globalThis", "document", "top", "parent", "frames", "location", "opener", "navigator", "console"})
        if (name == reserved) return false;
    return true;
}

// Copies the options of any known version into the latest one, which the backends read: a caller of version 1 has no
// binding, whatever lies after its structure, and an isolated world without a name gets the default one.
bool normalize_script_options(const neoastra_script_options_t* options, neoastra_script_options_t& normalized) noexcept {
    if (!options || options->size < script_options_v1_size || options->version < 1 || options->version > 2) return false;
    if (options->version >= 2 && options->size < sizeof(neoastra_script_options_t)) return false;
    std::memcpy(&normalized, options, script_options_v1_size);
    normalized.size = sizeof(normalized);
    normalized.version = 2;
    normalized.binding_name = options->version >= 2 ? options->binding_name : neoastra_string_view_t{};
    if (!neo_valid_utf8(normalized.world_name) || !neo_valid_utf8(normalized.binding_name)) return false;
    const auto world = neo_view_text(normalized.world_name);
    const auto binding = neo_view_text(normalized.binding_name);
    if (!normalized.isolated_world) return world.empty() && binding.empty();
    if (world.empty()) {
        if (!binding.empty()) return false;
        normalized.world_name = {reinterpret_cast<const uint8_t*>(neo_default_script_world.data()), neo_default_script_world.size()};
    } else if (!valid_world_name(world)) return false;
    return binding.empty() || (valid_binding_name(binding) && normalized.main_frame_only != 0);
}

bool valid_native_parent(const neoastra_native_parent_t& parent) noexcept {
    const auto is_default = parent.size == 0 && parent.version == 0 &&
        parent.kind == NEOASTRA_NATIVE_PARENT_NONE && parent.handle == nullptr;
    return is_default || valid_struct(&parent, parent.size, sizeof(parent));
}

bool valid_shutdown_mode(neoastra_app_shutdown_mode_t value) noexcept {
    return value >= NEOASTRA_APP_SHUTDOWN_EXPLICIT && value <= NEOASTRA_APP_SHUTDOWN_ON_MAIN_WINDOW_CLOSED;
}

bool valid_decision_action(neoastra_decision_action_t value) noexcept {
    return value >= NEOASTRA_DECISION_DEFAULT && value <= NEOASTRA_DECISION_ALLOW_SUBFRAME;
}

bool check_ui(const neoastra_app_t* app) noexcept {
    return app && app->ui_thread == std::this_thread::get_id();
}

bool accepts_ui_objects(const neoastra_app_t* app) noexcept {
    if (!app) return false;
    const auto state = app->state.load(std::memory_order_acquire);
    return state == neo_app_state::created || state == neo_app_state::running;
}

struct event_strings {
    std::string text;
    std::string uri;
    std::string text2;
    std::string text3;
};

void initialize_event(neoastra_app_t* app, neoastra_event_t& event, event_strings& strings, neoastra_event_type_t type, uint64_t object_id,
                      const std::string* text, const std::string* uri, uint64_t value, int64_t native_code,
                      neoastra_decision_t* decision, const neo_event_details* details = nullptr) {
    event.header = {sizeof(event), 1, type, app ? app->next_sequence.fetch_add(1, std::memory_order_relaxed) : 0, neo_timestamp_ns()};
    event.object_id = object_id;
    // A handler can synchronously navigate or trigger another event that changes
    // the owner's strings. Keep this event's borrowed bytes stable until return.
    if (text) { strings.text = *text; event.text = neo_string_view(strings.text); }
    if (uri) { strings.uri = *uri; event.uri = neo_string_view(strings.uri); }
    event.value = value;
    event.native_code = native_code;
    event.decision = decision;
    if (details) {
        if (details->text2) { strings.text2 = *details->text2; event.text2 = neo_string_view(strings.text2); }
        if (details->text3) { strings.text3 = *details->text3; event.text3 = neo_string_view(strings.text3); }
        event.value2 = details->value2;
        event.bounds = details->bounds;
        event.download = details->download;
    }
}

struct environment_completion final : neo_operation_completion {
    neoastra_environment_created_callback_t callback{}; void* context{};
    neoastra_environment_t* value{}; neoastra_error_t* error{};
    environment_completion(neoastra_environment_created_callback_t callback, void* context,
                           neoastra_operation_t* operation, neoastra_environment_t* value)
        : neo_operation_completion(value->app), callback(callback), context(context), value(value) { accept(operation); }
    ~environment_completion() override {
        if (value) value->release();
        if (error) error->release();
    }
    void invoke(neoastra_operation_t* pending, bool shutdown) override {
        neoastra_result_t result{};
        const auto requested = shutdown ? NEOASTRA_ERROR_CANCELED : error ? error->code : NEOASTRA_OK;
        if (pending->try_complete(requested, result)) {
            auto* transferred = result == NEOASTRA_OK ? std::exchange(value, nullptr) : nullptr;
            callback(context, result, transferred, !shutdown && result == requested ? error : nullptr);
        }
        callback = nullptr;
        context = nullptr;
    }
};
void platform_environment_created(void* pointer, neoastra_error_t* error) noexcept {
    auto* state = static_cast<environment_completion*>(pointer);
    state->error = error;
    state->submit();
    state->release(); // Native source ownership; the registry owns terminal delivery.
}

struct root_deletion_completion final : neo_operation_completion {
    neoastra_completion_callback_t callback;
    void* context;
    neoastra_error_t* error{};
    std::function<void()> release_root;
    // The backend can still consult cancellation after shutdown delivered the public callback.
    neo_retain_guard source_operation;

    root_deletion_completion(neoastra_app_t* app, neoastra_completion_callback_t callback, void* context, neoastra_operation_t* operation)
        : neo_operation_completion(app), callback(callback), context(context), source_operation(operation) { accept(operation); }
    ~root_deletion_completion() override {
        if (release_root) release_root(); // A late worker finished after shutdown delivered cancellation.
        if (error) error->release();
    }
    void invoke(neoastra_operation_t* pending, bool shutdown) override {
        const auto requested = shutdown ? NEOASTRA_ERROR_CANCELED : error ? error->code : NEOASTRA_OK;
        neoastra_result_t actual{};
        if (!shutdown && release_root) { release_root(); release_root = {}; }
        if (pending->try_complete(requested, actual)) callback(context, actual, !shutdown && actual == requested ? error : nullptr);
    }
    static void finished(void* pointer, neoastra_error_t* error) noexcept {
        auto* state = static_cast<root_deletion_completion*>(pointer);
        state->error = error;
        if (check_ui(state->app)) state->deliver_inline();
        else state->submit();
        state->release();
    }
};

struct profile_completion {
    neoastra_profile_created_callback_t callback{}; void* context{}; neoastra_operation_t* operation{}; neoastra_profile_t* value{};
};
void NEOASTRA_CALL complete_profile(void* pointer) {
    auto* state = static_cast<profile_completion*>(pointer);
    neoastra_result_t result{};
    if (state->operation->try_complete(NEOASTRA_OK, result)) {
        state->callback(state->context, result, result == NEOASTRA_OK ? state->value : nullptr, nullptr);
        if (result != NEOASTRA_OK) state->value->release();
    } else state->value->release();
    state->operation->release();
    delete state;
}

struct view_completion final : neo_operation_completion {
    neoastra_view_created_callback_t callback{}; void* context{};
    neoastra_view_t* value{}; neoastra_error_t* error{}; bool popup{};
    view_completion(neoastra_view_created_callback_t callback, void* context, neoastra_operation_t* operation,
                    neoastra_view_t* value, bool popup)
        : neo_operation_completion(value->environment->app), callback(callback), context(context), value(value), popup(popup) { accept(operation); }
    ~view_completion() override {
        if (value) value->release();
        if (error) error->release();
    }
    void invoke(neoastra_operation_t* pending, bool shutdown) override {
        neoastra_result_t result{};
        const auto requested = shutdown ? NEOASTRA_ERROR_CANCELED : error ? error->code : NEOASTRA_OK;
        if (pending->try_complete(requested, result)) {
            auto* transferred = result == NEOASTRA_OK ? std::exchange(value, nullptr) : nullptr;
            callback(context, result, transferred, !shutdown && result == requested ? error : nullptr);
        }
        callback = nullptr;
        context = nullptr;
    }
};
void platform_view_created(void* pointer, neoastra_error_t* error) noexcept {
    auto* state = static_cast<view_completion*>(pointer);
    state->error = error;
    state->submit();
    if (state->popup && check_ui(state->app)) {
        // WKWebView and WebKitGTK require a popup target before their synchronous
        // new-window callback returns. Preserve that existing completion exception.
        state->deliver_inline();
    }
    state->release();
}

neoastra_operation_t* make_operation(neoastra_operation_t** output) {
    auto* operation = new neoastra_operation;
    if (output) { operation->retain(); *output = operation; }
    return operation;
}

neoastra_result_t schedule(neoastra_app_t* app, neoastra_dispatch_callback_t callback, void* context,
                              neoastra_error_t** error, const char* message) noexcept {
    const auto result = neoastra_app_dispatch(app, callback, context);
    return result == NEOASTRA_OK ? result : neo_fail(error, result, message);
}

template<class TStarter>
neoastra_result_t start_profile_operation(neoastra_profile_t* profile, neoastra_completion_callback_t callback,
                                             neoastra_operation_t** output, neoastra_error_t** error,
                                             TStarter&& starter) {
    if (output) *output = nullptr;
    if (!profile || !callback) return neo_fail(error, NEOASTRA_ERROR_INVALID_ARGUMENT, "invalid profile operation");
    if (!check_ui(profile->environment->app)) return neo_fail(error, NEOASTRA_ERROR_WRONG_THREAD, "profile operations must begin on the UI thread");
    neoastra_operation_t* operation{};
    try {
        operation = make_operation(output);
        const auto result = starter(operation);
        if (result != NEOASTRA_OK) {
            operation->release();
            if (output && *output) { (*output)->release(); *output = nullptr; }
        }
        return result;
    } catch (const std::exception& exception) {
        if (operation) operation->release();
        if (output && *output) { (*output)->release(); *output = nullptr; }
        return neo_fail(error, NEOASTRA_ERROR_NATIVE_FAILURE, exception.what());
    } catch (...) {
        if (operation) operation->release();
        if (output && *output) { (*output)->release(); *output = nullptr; }
        return neo_fail(error, NEOASTRA_ERROR_NATIVE_FAILURE, "profile operation failed");
    }
}

} // namespace

void neo_emit_app(neoastra_app_t* app, neoastra_event_type_t type, uint64_t object_id, const std::string* text,
                  const std::string* uri, uint64_t value, int64_t native_code, neoastra_decision_t* decision) noexcept {
    neo_retain_guard owner(app);
    neo_retain_guard decision_owner(decision);
    if (!owner || (decision && !decision_owner)) return;
    try {
        neoastra_event_t event{};
        event_strings strings;
        initialize_event(app, event, strings, type, object_id, text, uri, value, native_code, decision);
        app->events.invoke([&](auto callback, void* context) { callback(context, &event); });
    } catch (...) { /* Allocation failure must not cross a platform callback. */ }
}

void neo_log(neoastra_app_t* app, neoastra_log_level_t level, std::string_view category, std::string_view message,
             int64_t native_code, uint64_t object_id) noexcept {
    if (!app || neo_active_callback_count(&app->logs) != 0 || !app->retain()) return;
    try {
        const neoastra_string_view_t category_view{
            reinterpret_cast<const uint8_t*>(category.data()), static_cast<uint64_t>(category.size())};
        const neoastra_string_view_t message_view{
            reinterpret_cast<const uint8_t*>(message.data()), static_cast<uint64_t>(message.size())};
        const auto hashed_thread_id = static_cast<uint64_t>(std::hash<std::thread::id>{}(std::this_thread::get_id()));
        const auto thread_id = hashed_thread_id == 0 ? UINT64_C(1) : hashed_thread_id;
        const auto timestamp = neo_timestamp_ns();
        app->logs.invoke([&](auto callback, void* context) {
            callback(context, level, category_view, message_view, thread_id, timestamp, native_code, object_id);
        });
    } catch (...) {
        // Logging is diagnostic and must never affect the operation that emitted it.
    }
    app->release();
}

void neo_emit_view(neoastra_view_t* view, neoastra_event_type_t type, uint64_t object_id, const std::string* text,
                   const std::string* uri, uint64_t value, int64_t native_code, neoastra_decision_t* decision) noexcept {
    neo_retain_guard owner(view);
    neo_retain_guard decision_owner(decision);
    if (!owner || view->ui_destroyed.load(std::memory_order_acquire) || (decision && !decision_owner)) return;
    if (decision && type == NEOASTRA_EVENT_NAVIGATION_REQUESTED) decision->navigation_flags = value;
    try {
        neoastra_event_t event{};
        event_strings strings;
        initialize_event(view->environment->app, event, strings, type, object_id, text, uri, value, native_code, decision);
        view->events.invoke([&](auto callback, void* context) { callback(context, &event); });
    } catch (...) { /* Allocation failure must not cross a platform callback. */ }
}

// A message of the page can be as large as the view allows: it is lent to the handler instead of being copied. It is a local of
// the backend callback that received it, which no handler can reach, so it stays as it is while the handler runs.
void neo_emit_view_message(neoastra_view_t* view, const std::string& message, const std::string& uri, uint64_t value) noexcept {
    neo_retain_guard owner(view);
    if (!owner || view->ui_destroyed.load(std::memory_order_acquire)) return;
    try {
        neoastra_event_t event{};
        event_strings strings;
        initialize_event(view->environment->app, event, strings, NEOASTRA_EVENT_MESSAGE_RECEIVED, 0, nullptr, &uri, value, 0, nullptr);
        event.text = neo_string_view(message);
        view->events.invoke([&](auto callback, void* context) { callback(context, &event); });
    } catch (...) { /* Allocation failure must not cross a platform callback. */ }
}

bool neo_emit_script_message(neoastra_view_t* view, const std::string& world, const std::string& binding, const std::string& message, const std::string& uri, bool main_frame) noexcept {
    if (!view || view->ui_destroyed.load(std::memory_order_acquire) || view->destroying) return false;
    if (!main_frame) {
        neo_log(view->environment->app, NEOASTRA_LOG_WARNING, "bridge", "Blocked a script message of a frame that is not the top-level document");
        return false;
    }
    if (message.size() > view->maximum_message_size || !neo_valid_utf8(neo_string_view(message))) {
        neo_log(view->environment->app, NEOASTRA_LOG_WARNING, "bridge", "Blocked a script message that exceeded the configured size limit or was not UTF-8");
        return false;
    }
    neo_retain_guard owner(view);
    if (!owner) return false;
    try {
        neoastra_event_t event{};
        event_strings strings;
        initialize_event(view->environment->app, event, strings, NEOASTRA_EVENT_SCRIPT_MESSAGE_RECEIVED, 0, nullptr, &uri, 1, 0, nullptr);
        // The message, the world, and the binding are locals of the backend callback, which no handler can reach.
        event.text = neo_string_view(message);
        event.text2 = neo_string_view(world);
        event.text3 = neo_string_view(binding);
        view->events.invoke([&](auto callback, void* context) { callback(context, &event); });
    } catch (...) { /* Allocation failure must not cross a platform callback. */ }
    return true;
}

void neo_emit_view_detailed(neoastra_view_t* view, neoastra_event_type_t type, uint64_t object_id, const std::string* text,
                            const std::string* uri, uint64_t value, int64_t native_code, neoastra_decision_t* decision,
                            const neo_event_details& details) noexcept {
    neo_retain_guard owner(view);
    neo_retain_guard decision_owner(decision);
    neo_retain_guard download_owner(details.download);
    if (!owner || view->ui_destroyed.load(std::memory_order_acquire) ||
        (decision && !decision_owner) || (details.download && !download_owner)) return;
    try {
        neoastra_event_t event{};
        event_strings strings;
        initialize_event(view->environment->app, event, strings, type, object_id, text, uri, value, native_code, decision, &details);
        view->events.invoke([&](auto callback, void* context) { callback(context, &event); });
    } catch (...) { /* Allocation failure must not cross a platform callback. */ }
}

// Sends the address of a decision outside the view when it is a web address, and tells the view what became of it.
static void open_external(neoastra_view_t* view, const std::string& uri) noexcept {
    int64_t native_code = 0;
    auto status = NEOASTRA_EXTERNAL_OPEN_REFUSED;
    if (neo_external_uri_allowed(uri)) status = neo_platform_open_external(uri, &native_code) ? NEOASTRA_EXTERNAL_OPEN_OPENED : NEOASTRA_EXTERNAL_OPEN_FAILED;
    if (!view) return;
    if (status == NEOASTRA_EXTERNAL_OPEN_REFUSED) neo_log(view->environment->app, NEOASTRA_LOG_WARNING, "navigation", "An address that is not a web address was not opened outside the view");
    else if (status == NEOASTRA_EXTERNAL_OPEN_FAILED) neo_log(view->environment->app, NEOASTRA_LOG_WARNING, "navigation", "The system could not open a web address outside the view", native_code);
    neo_emit_view(view, NEOASTRA_EVENT_EXTERNAL_OPEN_COMPLETED, 0, nullptr, &uri, status, native_code);
}

void neo_download_emit(neoastra_download_t* download, neoastra_event_type_t type) noexcept {
    neo_retain_guard owner(download);
    if (!owner || !download->view || !download->event_published) return;
    neo_retain_guard view_owner(download->view);
    if (!view_owner) return;
    neo_event_details details{};
    details.value2 = download->total_bytes.load(std::memory_order_acquire);
    details.download = download;
    neo_emit_view_detailed(download->view, type, download->id, &download->destination_path, &download->source_uri,
                           download->bytes_received.load(std::memory_order_acquire), 0, nullptr, details);
}

bool neo_dispatch_pending(neoastra_app_t* app) noexcept {
    if (!app) return false;
    {
        std::lock_guard lock(app->dispatch_mutex);
        if (!app->dispatches.empty() || app->ready_completions) return true;
    }
    std::lock_guard lock(app->ui_lifetime_mutex);
    return app->pending_ui_destructions != nullptr;
}

bool neo_dispatch_backlog(neoastra_app_t* app) noexcept {
    if (!app) return false;
    std::lock_guard lock(app->dispatch_mutex);
    const auto dispatches = app->dispatches.size();
    return dispatches > 1 || neo_operation_completion::ready_beyond(app, dispatches == 1 ? 0 : 1);
}

// A bounded drain checks its slice between callbacks and returns true when it stopped with work left.
static bool drain_dispatch(neoastra_app_t* app, bool bounded, std::chrono::steady_clock::duration slice) noexcept {
    if (!app || !check_ui(app) || !app->retain()) return false;
    const auto deadline = bounded ? std::chrono::steady_clock::now() + slice : std::chrono::steady_clock::time_point{};
    bool remaining{};
    drain_ui_destructions(app);
    for (;;) {
        if (auto* completion = neo_operation_completion::take(app)) {
            completion->deliver(false);
            drain_ui_destructions(app);
        } else {
            neo_dispatch_item item{};
            {
                std::lock_guard lock(app->dispatch_mutex);
                if (app->dispatches.empty()) break;
                item = app->dispatches.front();
                app->dispatches.pop_front();
            }
            try { item.callback(item.context); } catch (...) { }
            app->release();
            drain_ui_destructions(app);
        }
        // Quit drains to the end, as shutdown expects, whatever the slice.
        if (bounded && std::chrono::steady_clock::now() >= deadline && !app->quit_requested.load(std::memory_order_acquire)) {
            remaining = neo_dispatch_pending(app);
            break;
        }
    }
    drain_ui_destructions(app);
    // Work left for the next wake-up runs before the shutdown that a quit requested meanwhile.
    if (!remaining && app->quit_requested.load(std::memory_order_acquire)) {
        {
            std::lock_guard lock(app->dispatch_mutex);
            app->stopping.store(true, std::memory_order_release);
            app->state.store(neo_app_state::stopping, std::memory_order_release);
        }
        neo_cancel_pending_completions(app);
        neo_complete_ui_shutdown(app);
    }
    app->release();
    return remaining;
}

void neo_drain_dispatch(neoastra_app_t* app) noexcept { drain_dispatch(app, false, {}); }

bool neo_drain_dispatch_slice(neoastra_app_t* app, std::chrono::steady_clock::duration slice) noexcept { return drain_dispatch(app, true, slice); }

void neo_complete_ui_shutdown(neoastra_app_t* app) noexcept {
    if (!app || !check_ui(app)) return;
    {
        std::lock_guard lock(app->ui_lifetime_mutex);
        if (app->ui_shutdown_complete) return;
        app->ui_shutdown_started = true;
    }
    app->events.clear();
    app->logs.clear();

    for (;;) {
        drain_ui_destructions(app);
        neo_ui_ref_counted* candidate{};
        bool candidate_retained{};
        {
            std::lock_guard lock(app->ui_lifetime_mutex);
            for (auto* value = app->ui_objects; value; value = value->ui_next) {
                if (!value->ui_destroyed.load(std::memory_order_acquire) &&
                    (!candidate || value->ui_destruction_phase < candidate->ui_destruction_phase)) {
                    candidate = value;
                }
            }
            if (candidate) candidate_retained = candidate->retain();
            if (!candidate && !app->pending_ui_destructions) {
                app->ui_shutdown_complete = true;
                return;
            }
        }
        if (candidate) {
            candidate->destroy_ui_once();
            if (candidate_retained) candidate->release();
        }
    }
}

namespace {
void abandon_app_decisions(neoastra_app_t* app) noexcept {
    for (;;) {
        neoastra_decision_t* decision{};
        {
            std::lock_guard lock(app->decisions_mutex);
            decision = app->decisions;
            if (decision) decision->retain();
        }
        if (!decision) return;
        decision->abandon();
        // A terminal decision should already have detached in resolve; this also makes
        // teardown robust if a platform placed a terminal decision in the list.
        decision->detach_app();
        decision->release();
    }
}
}

void neo_complete_app_shutdown(neoastra_app_t* app) noexcept {
    if (!app || !check_ui(app) || app->stopped.load(std::memory_order_acquire)) return;
    {
        std::lock_guard lock(app->dispatch_mutex);
        if (app->stopped.load(std::memory_order_relaxed)) return;
        app->stopping.store(true, std::memory_order_release);
        app->state.store(neo_app_state::stopping, std::memory_order_release);
    }

    neo_log(app, NEOASTRA_LOG_INFORMATION, "application", "Native application shutdown started");
    neo_drain_dispatch(app);
    neo_cancel_pending_completions(app);
    neo_complete_ui_shutdown(app);
    abandon_app_decisions(app);
    app->events.clear();
    app->logs.clear();
    {
        std::lock_guard lock(app->platform_mutex);
        if (app->platform) neo_platform_shutdown(app);
    }
    app->stopped.store(true, std::memory_order_release);
    app->state.store(neo_app_state::stopped, std::memory_order_release);
}

void neo_destroy_app_on_ui(neoastra_app_t* app) noexcept {
    if (!app || !check_ui(app) || app->references.load(std::memory_order_acquire) != 0) return;
    neo_complete_app_shutdown(app);
    delete app;
}

void neo_window_closed(neoastra_window_t* window, bool publish) noexcept {
    if (!window || window->closed.exchange(true, std::memory_order_acq_rel)) return;
    auto* app = window->app;
    neo_retain_guard app_owner(app);
    if (!app_owner) return;
    const auto id = window->id;
    bool should_quit{};
    {
        std::lock_guard lock(app->windows_mutex);
        auto found = app->windows.find(window->id);
        if (found != app->windows.end()) {
            app->windows.erase(found);
        }
        if (window->was_registered) {
            should_quit = (app->shutdown_mode == NEOASTRA_APP_SHUTDOWN_ON_LAST_WINDOW_CLOSED && app->windows.empty()) ||
                          (app->shutdown_mode == NEOASTRA_APP_SHUTDOWN_ON_MAIN_WINDOW_CLOSED && app->main_window_id == window->id);
        }
    }
    if (publish) neo_emit_app(app, NEOASTRA_EVENT_WINDOW_CLOSED, id);
    if (should_quit) neoastra_app_quit(app, 0);
}

void neo_window_set_scale_factor(neoastra_window_t* window, double scale_factor, bool report) noexcept {
    if (!window || !(scale_factor > 0) || !std::isfinite(scale_factor)) return;
    {
        std::lock_guard lock(window->state_mutex);
        if (window->scale_factor == scale_factor) return;
        window->scale_factor = scale_factor;
    }
    // The event carries thousandths, which every scale a display takes is a whole number of.
    if (report) neo_emit_app(window->app, NEOASTRA_EVENT_WINDOW_SCALE_FACTOR_CHANGED, window->id, nullptr, nullptr, static_cast<uint64_t>(std::llround(scale_factor * 1000.0)));
}

void neo_finish_decision_event(neoastra_app_t* app, neoastra_decision_t* decision) noexcept {
    const auto state=decision->state.load(std::memory_order_acquire);
    if(state==neo_decision_state::pending){
        neoastra_decision_response_t response{};response.size=sizeof(response);response.version=1;response.action=decision->default_action;
        neoastra_decision_complete(decision,&response,nullptr);
    }else if(state==neo_decision_state::deferred&&!neo_platform_schedule_decision_timeout(app,decision)){
        decision->abandon();
    }
}

namespace {
void complete_window_close(void* context, const neoastra_decision_response_t* response) noexcept {
    auto* window = static_cast<neoastra_window_t*>(context);
    if (!window) return;
    if (window->pending_close) {
        auto* retained = window->pending_close;
        window->pending_close = nullptr;
        retained->release();
    }
    if (response && (response->action == NEOASTRA_DECISION_ALLOW || response->action == NEOASTRA_DECISION_DEFAULT)) {
        window->force_closing = true;
        (void)neo_platform_window_force_close(window);
    }
    window->release();
}
}

void neo_window_request_close(neoastra_window_t* window, neoastra_window_close_reason_t reason,
                              bool cancellation_permitted) noexcept {
    neo_retain_guard owner(window);
    if (!owner || window->closed.load(std::memory_order_acquire) || window->pending_close) return;
    auto* decision = new(std::nothrow) neoastra_decision_t;
    if (!decision) {
        neo_log(window->app, NEOASTRA_LOG_ERROR, "window.close", "Unable to allocate a close decision; close was canceled", 0, window->id);
        return;
    }
    decision->kind = NEOASTRA_DECISION_WINDOW_CLOSE;
    decision->default_action = cancellation_permitted ? NEOASTRA_DECISION_CANCEL : NEOASTRA_DECISION_ALLOW;
    decision->deadline = std::chrono::steady_clock::now() + (cancellation_permitted ? std::chrono::seconds(30) : std::chrono::seconds(2));
    decision->completion = complete_window_close;
    decision->completion_context = window;
    decision->attach_app(window->app);
    window->retain();
    decision->retain(); // Owned by pending_close until completion or window teardown.
    window->pending_close = decision;
    neo_emit_app(window->app, NEOASTRA_EVENT_WINDOW_CLOSE_REQUESTED, window->id, nullptr, nullptr,
                 static_cast<uint64_t>(reason), cancellation_permitted ? 1 : 0, decision);
    neo_finish_decision_event(window->app, decision);
    decision->release();
}

namespace {
int64_t overlap(const neoastra_rect_t& left, const neoastra_rect_t& right) noexcept {
    const auto width = std::min<int64_t>(int64_t{left.x} + left.width, int64_t{right.x} + right.width) - std::max<int64_t>(left.x, right.x);
    const auto height = std::min<int64_t>(int64_t{left.y} + left.height, int64_t{right.y} + right.height) - std::max<int64_t>(left.y, right.y);
    return width > 0 && height > 0 ? width * height : 0;
}

bool contains(const neoastra_rect_t& rect, neoastra_point_t point) noexcept {
    return point.x >= rect.x && point.y >= rect.y && int64_t{point.x} < int64_t{rect.x} + rect.width && int64_t{point.y} < int64_t{rect.y} + rect.height;
}

// The display that holds the point, or else the one whose bounds are nearest to it.
size_t display_at(const std::vector<neo_display>& displays, neoastra_point_t point) noexcept {
    size_t best{};
    auto best_distance = std::numeric_limits<int64_t>::max();
    for (size_t index = 0; index < displays.size(); ++index) {
        const auto& bounds = displays[index].bounds;
        const int64_t left = bounds.x, top = bounds.y, right = left + bounds.width - 1, bottom = top + bounds.height - 1;
        const auto across = point.x < left ? left - point.x : point.x > right ? point.x - right : 0;
        const auto down = point.y < top ? top - point.y : point.y > bottom ? point.y - bottom : 0;
        const auto distance = across * across + down * down;
        if (distance < best_distance) { best = index; best_distance = distance; }
    }
    return best;
}

// The displays of the platform, the primary one first, with one primary display and identifiers that differ from each other.
std::vector<neo_display> read_displays(neoastra_app_t* app) {
    std::vector<neo_display> displays;
    neo_platform_get_displays(app, displays);
    displays.erase(std::remove_if(displays.begin(), displays.end(), [](const neo_display& display) {
        return display.bounds.width <= 0 || display.bounds.height <= 0;
    }), displays.end());
    if (displays.empty()) return displays;
    auto primary = std::find_if(displays.begin(), displays.end(), [](const neo_display& display) { return (display.flags & NEOASTRA_DISPLAY_PRIMARY) != 0; });
    // Without a primary display of the platform, the one that window positions are measured from is.
    if (primary == displays.end()) primary = std::find_if(displays.begin(), displays.end(), [](const neo_display& display) { return contains(display.bounds, {0, 0}); });
    if (primary == displays.end()) primary = displays.begin();
    for (auto& display : displays) {
        if (&display == &*primary) display.flags |= NEOASTRA_DISPLAY_PRIMARY; else display.flags &= ~NEOASTRA_DISPLAY_PRIMARY;
        if (!(display.scale_factor > 0) || !std::isfinite(display.scale_factor)) display.scale_factor = 1.0;
        if (!(display.refresh_rate > 0) || !std::isfinite(display.refresh_rate)) display.refresh_rate = 0;
        // A work area is within the bounds; a platform that tells none has the bounds for it.
        if ((display.flags & NEOASTRA_DISPLAY_WORK_AREA_REPORTED) == 0 || display.work_area.width <= 0 || display.work_area.height <= 0 || overlap(display.work_area, display.bounds) == 0) {
            display.work_area = display.bounds;
            display.flags &= ~NEOASTRA_DISPLAY_WORK_AREA_REPORTED;
        }
        if (!neo_valid_utf8(neo_string_view(display.name))) display.name.clear();
        if (display.id.empty() || !neo_valid_utf8(neo_string_view(display.id))) { display.id = "display:" + std::to_string(display.handle); display.flags &= ~NEOASTRA_DISPLAY_ID_PERSISTENT; }
        if (display.name.empty()) display.name = display.id;
    }
    std::stable_partition(displays.begin(), displays.end(), [](const neo_display& display) { return (display.flags & NEOASTRA_DISPLAY_PRIMARY) != 0; });
    // Two identical monitors can share an identifier; the second one is told apart by its place in the list, which can change.
    for (size_t index = 1; index < displays.size(); ++index) {
        for (size_t other = 0; other < index; ++other) {
            if (displays[other].id != displays[index].id) continue;
            displays[index].id += "#" + std::to_string(index + 1);
            displays[index].flags &= ~NEOASTRA_DISPLAY_ID_PERSISTENT;
            other = static_cast<size_t>(-1);
        }
    }
    return displays;
}

// What a change of the displays is told from.
std::string describe_displays(const std::vector<neo_display>& displays) {
    std::string value;
    for (const auto& display : displays) {
        value += display.id; value += '\n'; value += display.name; value += '\n';
        for (const auto number : {display.bounds.x, display.bounds.y, display.bounds.width, display.bounds.height, display.work_area.x, display.work_area.y, display.work_area.width, display.work_area.height}) { value += std::to_string(number); value += ','; }
        value += std::to_string(std::llround(display.scale_factor * 1000.0)); value += ',';
        value += std::to_string(std::llround(display.refresh_rate * 1000.0)); value += ',';
        value += std::to_string(display.rotation_degrees); value += ','; value += std::to_string(display.flags); value += '\n';
    }
    return value;
}

// The display of a window: the one the platform names, or else the one its bounds cover most, or else the primary one.
size_t window_display(neoastra_window_t* window, const std::vector<neo_display>& displays, uint64_t handle) noexcept {
    if (handle) {
        for (size_t index = 0; index < displays.size(); ++index) if (displays[index].handle == handle) return index;
    }
    neoastra_rect_t bounds{};
    { std::lock_guard lock(window->state_mutex); bounds = window->bounds; }
    size_t best{};
    int64_t best_overlap{};
    for (size_t index = 0; index < displays.size(); ++index) {
        const auto area = overlap(bounds, displays[index].bounds);
        if (area > best_overlap) { best = index; best_overlap = area; }
    }
    return best;
}

void fill_display(const neo_display& display, neoastra_display_info_t* info) noexcept {
    info->id = neo_string_view(display.id);
    info->name = neo_string_view(display.name);
    info->bounds = display.bounds;
    info->work_area = display.work_area;
    info->scale_factor = display.scale_factor;
    info->refresh_rate = display.refresh_rate;
    info->rotation_degrees = display.rotation_degrees;
    info->flags = display.flags;
}
}

void neo_window_display_changed(neoastra_window_t* window, bool force, bool report) noexcept {
    neo_retain_guard owner(window);
    if (!owner || !check_ui(window->app) || window->closed.load(std::memory_order_acquire) || window->ui_destroyed.load(std::memory_order_acquire) || !window->platform) return;
    const auto handle = neo_platform_window_display_handle(window);
    if (!force && window->display_known && (handle == window->display_handle || handle == 0)) return;
    try {
        // Read apart from the displays that the application handed out, whose strings stay valid.
        const auto displays = read_displays(window->app);
        if (displays.empty()) return;
        const auto& display = displays[window_display(window, displays, handle)];
        const auto known = window->display_known;
        window->display_handle = handle;
        window->display_known = true;
        if (display.id == window->display_id) return;
        window->display_id = display.id;
        if (report && known) neo_emit_app(window->app, NEOASTRA_EVENT_WINDOW_DISPLAY_CHANGED, window->id);
    } catch (...) { /* Allocation failure must not cross a platform callback. */ }
}

void neo_app_displays_changed(neoastra_app_t* app) noexcept {
    neo_retain_guard owner(app);
    if (!owner || !check_ui(app) || !accepts_ui_objects(app)) return;
    try {
        auto current = describe_displays(read_displays(app));
        const auto changed = current != app->reported_displays;
        app->reported_displays = std::move(current);
        if (changed) neo_emit_app(app, NEOASTRA_EVENT_DISPLAYS_CHANGED);
        std::vector<neoastra_window_t*> windows;
        {
            std::lock_guard lock(app->windows_mutex);
            windows.reserve(app->windows.size());
            for (const auto& entry : app->windows) if (entry.second->retain()) windows.push_back(entry.second);
        }
        // A display that went away or changed its place can leave a window on another one without moving it.
        for (auto* window : windows) { neo_window_display_changed(window, true); window->release(); }
    } catch (...) { /* Allocation failure must not cross a platform callback. */ }
}

extern "C" {

uint32_t NEOASTRA_CALL neoastra_get_abi_version_major() { return NEOASTRA_ABI_VERSION_MAJOR; }
uint32_t NEOASTRA_CALL neoastra_get_abi_version_minor() { return NEOASTRA_ABI_VERSION_MINOR; }
neoastra_string_view_t NEOASTRA_CALL neoastra_get_version() { static const std::string value = "0.1.0"; return neo_string_view(value); }

neoastra_result_t NEOASTRA_CALL neoastra_get_runtime_info(neoastra_runtime_info_t* info, neoastra_error_t** error) {
    if (!valid_struct(info, info ? info->size : 0, sizeof(neoastra_runtime_info_t))) return neo_fail(error, NEOASTRA_ERROR_INVALID_ARGUMENT, "runtime info has an invalid size or version");
#if defined(_WIN32)
    static const std::string backend="webview2", os="windows";
#elif defined(__APPLE__)
    static const std::string backend="wkwebview", os="macos";
#else
    static const std::string backend="webkitgtk", os="linux";
#endif
#if defined(_M_ARM64) || defined(__aarch64__)
    static const std::string architecture="arm64";
#elif defined(_M_IX86) || defined(__i386__)
    static const std::string architecture="x86";
#else
    static const std::string architecture="x64";
#endif
    static const std::string version="system";
    info->backend_name=neo_string_view(backend); info->backend_version=neo_string_view(version);
    info->browser_version=neo_string_view(version); info->operating_system=neo_string_view(os);
    info->architecture=neo_string_view(architecture); info->build_features=NEOASTRA_BUILD_FEATURE_EXTERNAL_OPEN_CHECK|NEOASTRA_BUILD_FEATURE_HISTORY_NAVIGATION|NEOASTRA_BUILD_FEATURE_NAVIGATION_COMMIT|NEOASTRA_BUILD_FEATURE_MESSAGE_BATCH|NEOASTRA_BUILD_FEATURE_DISPLAYS|NEOASTRA_BUILD_FEATURE_SCRIPT_WORLD_CHANNEL|NEOASTRA_BUILD_FEATURE_USER_DATA_ROOT_DELETION;
    // WebKit has a switch for peer connections; Chromium (WebView2, the Android WebView) has none.
#if defined(__APPLE__) || (defined(__linux__) && !defined(__ANDROID__))
    info->build_features|=NEOASTRA_BUILD_FEATURE_PEER_CONNECTIONS;
#endif
#ifdef NDEBUG
    info->debug_build=0;
#else
    info->debug_build=1;
#endif
    return NEOASTRA_OK;
}

#define NEO_LIFETIME(name) void NEOASTRA_CALL neoastra_##name##_retain(neoastra_##name##_t* value){retain(value);} void NEOASTRA_CALL neoastra_##name##_release(neoastra_##name##_t* value){release(value);}
NEO_LIFETIME(app) NEO_LIFETIME(environment) NEO_LIFETIME(profile) NEO_LIFETIME(window) NEO_LIFETIME(view)
NEO_LIFETIME(operation) NEO_LIFETIME(decision) NEO_LIFETIME(download) NEO_LIFETIME(error) NEO_LIFETIME(buffer) NEO_LIFETIME(stream)
#undef NEO_LIFETIME

neoastra_result_t NEOASTRA_CALL neoastra_error_get_code(const neoastra_error_t* value) { return value ? value->code : NEOASTRA_ERROR_INVALID_ARGUMENT; }
int64_t NEOASTRA_CALL neoastra_error_get_native_code(const neoastra_error_t* value) { return value ? value->native_code : 0; }
neoastra_string_view_t NEOASTRA_CALL neoastra_error_get_domain(const neoastra_error_t* value) { return value ? neo_string_view(value->domain) : neoastra_string_view_t{}; }
neoastra_string_view_t NEOASTRA_CALL neoastra_error_get_message(const neoastra_error_t* value) { return value ? neo_string_view(value->message) : neoastra_string_view_t{}; }
const uint8_t* NEOASTRA_CALL neoastra_buffer_get_data(const neoastra_buffer_t* value) { return value && !value->bytes.empty() ? value->bytes.data() : nullptr; }
uint64_t NEOASTRA_CALL neoastra_buffer_get_length(const neoastra_buffer_t* value) { return value ? static_cast<uint64_t>(value->bytes.size()) : 0; }
void NEOASTRA_CALL neoastra_operation_cancel(neoastra_operation_t* value) { if (value) value->cancel(); }

neoastra_result_t NEOASTRA_CALL neoastra_decision_defer(neoastra_decision_t* value) {
    if (!value) return NEOASTRA_ERROR_INVALID_ARGUMENT;
    neo_retain_guard owner(value);
    if (!owner) return NEOASTRA_ERROR_DISPOSED;
    const auto initial_state=value->state.load(std::memory_order_acquire);
    if(initial_state==neo_decision_state::timed_out)return NEOASTRA_ERROR_TIMED_OUT;
    if(initial_state!=neo_decision_state::pending)return NEOASTRA_ERROR_INVALID_STATE;
    if(value->completion_thread!=std::thread::id{}&&value->completion_thread!=std::this_thread::get_id())return NEOASTRA_ERROR_WRONG_THREAD;
    if (value->expire()) return NEOASTRA_ERROR_TIMED_OUT;
    auto expected=neo_decision_state::pending;
    value->retain();
    if (value->state.compare_exchange_strong(expected,neo_decision_state::deferred,std::memory_order_acq_rel)) return NEOASTRA_OK;
    value->release();
    return NEOASTRA_ERROR_INVALID_STATE;
}
neoastra_result_t NEOASTRA_CALL neoastra_decision_complete(neoastra_decision_t* value, const neoastra_decision_response_t* response, neoastra_error_t** error) {
    if (!value || !valid_struct(response, response ? response->size : 0, sizeof(*response)) || !valid_decision_action(response->action)) return neo_fail(error, NEOASTRA_ERROR_INVALID_ARGUMENT, "invalid decision response");
    neo_retain_guard owner(value);
    if (!owner) return neo_fail(error, NEOASTRA_ERROR_DISPOSED, "decision is disposed");
    const auto initial_state=value->state.load(std::memory_order_acquire);
    if(initial_state!=neo_decision_state::pending&&initial_state!=neo_decision_state::deferred) return neo_fail(error, NEOASTRA_ERROR_INVALID_STATE, "decision is already complete");
    if(value->completion_thread!=std::thread::id{}&&value->completion_thread!=std::this_thread::get_id()) return neo_fail(error, NEOASTRA_ERROR_WRONG_THREAD, "decision completion must run on the UI thread");
    if (!neo_valid_utf8(response->text) || !neo_valid_utf8(response->secondary_text) || (response->path_count && !response->paths)) return neo_fail(error, NEOASTRA_ERROR_INVALID_ARGUMENT, "decision response contains invalid strings");
    if (response->action == NEOASTRA_DECISION_ALLOW_SUBFRAME && value->kind != NEOASTRA_DECISION_NAVIGATION) return neo_fail(error, NEOASTRA_ERROR_INVALID_ARGUMENT, "only a navigation request is allowed in a subframe");
    if (response->target_view && (value->kind != NEOASTRA_DECISION_NEW_WINDOW || !value->owner || response->target_view->environment != value->owner->environment || response->target_view->profile != value->owner->profile)) return neo_fail(error, NEOASTRA_ERROR_INVALID_ARGUMENT, "popup target is not opener-compatible");
    for (uint32_t index=0; index<response->path_count; ++index) if (!neo_valid_utf8(response->paths[index])) return neo_fail(error, NEOASTRA_ERROR_INVALID_ARGUMENT, "decision response contains invalid paths");
    if (value->expire()) return neo_fail(error, NEOASTRA_ERROR_TIMED_OUT, "decision expired");
    auto current=value->state.load(std::memory_order_acquire);
    while(current==neo_decision_state::pending || current==neo_decision_state::deferred) {
        if(value->state.compare_exchange_weak(current,neo_decision_state::completed,std::memory_order_acq_rel,std::memory_order_acquire)) {
            const auto was_deferred=current==neo_decision_state::deferred;
            // Only a host sends an address outside the view, so it is done here and not where a decision falls back to its default.
            // Resolving detaches the decision from the view that asked, which is told what became of the address.
            const bool external=response->action==NEOASTRA_DECISION_OPEN_EXTERNAL&&(value->kind==NEOASTRA_DECISION_NAVIGATION||value->kind==NEOASTRA_DECISION_NEW_WINDOW);
            auto* view=external?value->owner:nullptr;
            if(view&&!view->retain())view=nullptr;
            // A backend that told the frame of the navigation gets ALLOW or CANCEL; one that could not settles ALLOW_SUBFRAME itself.
            neoastra_decision_response_t settled=*response;
            if(settled.action==NEOASTRA_DECISION_ALLOW_SUBFRAME&&!(value->navigation_flags&NEOASTRA_NAVIGATION_REQUEST_FRAME_UNKNOWN))settled.action=(value->navigation_flags&NEOASTRA_NAVIGATION_REQUEST_MAIN_FRAME)?NEOASTRA_DECISION_CANCEL:NEOASTRA_DECISION_ALLOW;
            value->resolve(settled);
            if(external)open_external(view,value->external_uri);
            if(view)view->release();
            if(was_deferred)value->release();
            return NEOASTRA_OK;
        }
    }
    return neo_fail(error, NEOASTRA_ERROR_INVALID_STATE, "decision is already complete");
}

neoastra_decision_kind_t NEOASTRA_CALL neoastra_decision_get_kind(const neoastra_decision_t* value) { return value ? value->kind : NEOASTRA_DECISION_UNKNOWN; }
neoastra_decision_action_t NEOASTRA_CALL neoastra_decision_get_default_action(const neoastra_decision_t* value) { return value ? value->default_action : NEOASTRA_DECISION_DENY; }
uint64_t NEOASTRA_CALL neoastra_decision_get_deadline_ns(const neoastra_decision_t* value) { return value ? static_cast<uint64_t>(std::chrono::duration_cast<std::chrono::nanoseconds>(value->deadline.time_since_epoch()).count()) : 0; }
neoastra_result_t NEOASTRA_CALL neoastra_download_get_info(const neoastra_download_t* value, neoastra_download_info_t* info) {
    if (!value || !valid_struct(info, info ? info->size : 0, sizeof(*info))) return NEOASTRA_ERROR_INVALID_ARGUMENT;
    if (!check_ui(value->destruction_app)) return NEOASTRA_ERROR_WRONG_THREAD;
    info->id=value->id;info->state=value->state.load(std::memory_order_acquire);info->can_pause=value->can_pause?1u:0u;
    info->source_uri=neo_string_view(value->source_uri);info->destination_path=neo_string_view(value->destination_path);
    info->bytes_received=value->bytes_received.load(std::memory_order_acquire);info->total_bytes=value->total_bytes.load(std::memory_order_acquire);
    info->failure_reason=neo_string_view(value->failure_reason);return NEOASTRA_OK;
}
static neoastra_result_t download_command(neoastra_download_t* value,uint32_t command) {
    neo_retain_guard owner(value);
    if(value&&!owner)return NEOASTRA_ERROR_DISPOSED;
    if(!value)return NEOASTRA_ERROR_INVALID_ARGUMENT;if(!check_ui(value->destruction_app))return NEOASTRA_ERROR_WRONG_THREAD;
    neo_retain_guard view_owner(value->view);
    const auto state=value->state.load(std::memory_order_acquire);if(state==NEOASTRA_DOWNLOAD_COMPLETED||state==NEOASTRA_DOWNLOAD_CANCELED||state==NEOASTRA_DOWNLOAD_FAILED)return NEOASTRA_ERROR_INVALID_STATE;
    if(!value->command)return NEOASTRA_ERROR_NOT_SUPPORTED;return value->command(value,command);
}
neoastra_result_t NEOASTRA_CALL neoastra_download_cancel(neoastra_download_t* value){return download_command(value,0);}
neoastra_result_t NEOASTRA_CALL neoastra_download_pause(neoastra_download_t* value){return download_command(value,1);}
neoastra_result_t NEOASTRA_CALL neoastra_download_resume(neoastra_download_t* value){return download_command(value,2);}

neoastra_result_t NEOASTRA_CALL neoastra_app_create(const neoastra_app_options_t* options, neoastra_app_t** output, neoastra_error_t** error) {
    if (output) *output=nullptr;
    if (!output || !valid_struct(options, options ? options->size : 0, sizeof(*options)) || !valid_shutdown_mode(options->shutdown_mode) || !neo_valid_utf8(options->application_name)) return neo_fail(error, NEOASTRA_ERROR_INVALID_ARGUMENT, "invalid application options");
    try {
        auto* app=new neoastra_app;
        app->ui_thread=std::this_thread::get_id(); app->shutdown_mode=options->shutdown_mode;
        if(options->maximum_pending_dispatches) app->dispatch_limit=options->maximum_pending_dispatches;
        app->logs.set(options->log_callback,options->log_context);
        if(!neo_platform_initialize(app,error)){app->release();return error&&*error?(*error)->code:NEOASTRA_ERROR_BACKEND_UNAVAILABLE;}
        app->wake_ui=neo_platform_wake;
        // A change is what differs from the displays there are now.
        app->reported_displays=describe_displays(read_displays(app));
        neo_log(app, NEOASTRA_LOG_INFORMATION, "application", "Native application initialized");
        *output=app;
        return NEOASTRA_OK;
    } catch(const std::exception& ex){return neo_fail(error,NEOASTRA_ERROR_NATIVE_FAILURE,ex.what());}
}
neoastra_result_t NEOASTRA_CALL neoastra_app_attach(const neoastra_app_options_t* options, neoastra_app_t** output, neoastra_error_t** error) {
    const auto result = neoastra_app_create(options, output, error);
    if (result != NEOASTRA_OK) return result;
    if (!output || !*output) return neo_fail(error, NEOASTRA_ERROR_NATIVE_FAILURE, "application creation returned no instance");
    (*output)->embedded = true;
    return NEOASTRA_OK;
}
neoastra_result_t NEOASTRA_CALL neoastra_app_detach(neoastra_app_t* app, neoastra_error_t** error) {
    if (error) *error = nullptr;
    if (!app) return neo_fail(error, NEOASTRA_ERROR_INVALID_ARGUMENT, "application is null");
    if (!app->retain()) return neo_fail(error, NEOASTRA_ERROR_DISPOSED, "application is disposed");
    if (!check_ui(app)) {
        app->release();
        return neo_fail(error, NEOASTRA_ERROR_WRONG_THREAD, "application detach must run on the owning UI thread");
    }
    const auto state = app->state.load(std::memory_order_acquire);
    if (!app->embedded && state == neo_app_state::running) {
        app->release();
        return neo_fail(error, NEOASTRA_ERROR_INVALID_STATE, "a running standalone application is shut down by its run loop");
    }
    neo_complete_app_shutdown(app);
    app->release();
    return NEOASTRA_OK;
}
int32_t NEOASTRA_CALL neoastra_app_run(neoastra_app_t* app) {
    if(!app || app->embedded) return NEOASTRA_ERROR_INVALID_STATE;
    if(!check_ui(app)) return NEOASTRA_ERROR_WRONG_THREAD;
    if(!app->retain()) return NEOASTRA_ERROR_DISPOSED;
    auto expected=neo_app_state::created;
    if(!app->state.compare_exchange_strong(expected,neo_app_state::running)){app->release();return NEOASTRA_ERROR_INVALID_STATE;}
    const auto result=neo_platform_run(app);
    neo_complete_app_shutdown(app);
    app->release();
    return result;
}
void NEOASTRA_CALL neoastra_app_quit(neoastra_app_t* app, int32_t code) { if(!app)return; app->exit_code.store(code); app->quit_requested.store(true,std::memory_order_release); std::lock_guard lock(app->platform_mutex); if(app->platform&&!app->stopped.load(std::memory_order_acquire)){neo_platform_wake(app);neo_platform_quit(app);} }
neoastra_result_t NEOASTRA_CALL neoastra_platform_call(neoastra_string_view_t service, neoastra_string_view_t request, neoastra_buffer_t** response, neoastra_error_t** error) {
    if (error) *error = nullptr;
    if (!response || !neo_valid_utf8(service) || !neo_valid_utf8(request) || service.length == 0 || service.length > 64) return neo_fail(error, NEOASTRA_ERROR_INVALID_ARGUMENT, "invalid platform service call");
    *response = nullptr;
#if defined(__ANDROID__)
    try { return neo_android_platform_call(neo_string(service), neo_string(request), response, error); }
    catch (...) { return neo_fail(error, NEOASTRA_ERROR_NATIVE_FAILURE, "the platform service call failed"); }
#else
    return neo_fail(error, NEOASTRA_ERROR_NOT_SUPPORTED, "this backend offers no platform services");
#endif
}
neoastra_result_t NEOASTRA_CALL neoastra_app_dispatch(neoastra_app_t* app, neoastra_dispatch_callback_t callback, void* context) {
    if(!app||!callback)return NEOASTRA_ERROR_INVALID_ARGUMENT;
    if(!app->retain())return NEOASTRA_ERROR_DISPOSED;
    neoastra_result_t result=NEOASTRA_OK;
    try { std::lock_guard lock(app->dispatch_mutex); if(app->stopping.load()||app->stopped.load())result=NEOASTRA_ERROR_DISPOSED;else if(app->dispatches.size()>=app->dispatch_limit)result=NEOASTRA_ERROR_INVALID_STATE;else app->dispatches.push_back({callback,context}); }
    catch (...) { result=NEOASTRA_ERROR_NATIVE_FAILURE; }
    if(result!=NEOASTRA_OK){
        if(result==NEOASTRA_ERROR_INVALID_STATE)neo_log(app,NEOASTRA_LOG_WARNING,"dispatcher","Native dispatcher queue limit reached");
        app->release();return result;
    }
    neo_wake_app(app); return NEOASTRA_OK;
}
neoastra_result_t NEOASTRA_CALL neoastra_app_set_event_callback(neoastra_app_t* app, neoastra_event_callback_t callback, void* context){if(!app)return NEOASTRA_ERROR_INVALID_ARGUMENT;app->events.set(callback,context);return NEOASTRA_OK;}
neoastra_result_t NEOASTRA_CALL neoastra_app_create_window(neoastra_app_t* app,const neoastra_window_options_t* options,neoastra_window_t** output,neoastra_error_t** error){
    if(output)*output=nullptr;
    neo_retain_guard owner(app);
    if(app&&!owner)return neo_fail(error,NEOASTRA_ERROR_DISPOSED,"application is disposed");
    if(!app||!output||!valid_struct(options,options?options->size:0,sizeof(*options))||!neo_valid_utf8(options->title)||options->bounds.width<=0||options->bounds.height<=0||options->minimum_size.width<0||options->minimum_size.height<0||options->maximum_size.width<0||options->maximum_size.height<0||options->state>NEOASTRA_WINDOW_FULLSCREEN||(options->maximum_size.width>0&&options->minimum_size.width>options->maximum_size.width)||(options->maximum_size.height>0&&options->minimum_size.height>options->maximum_size.height))return neo_fail(error,NEOASTRA_ERROR_INVALID_ARGUMENT,"invalid window arguments");
    if(!check_ui(app))return neo_fail(error,NEOASTRA_ERROR_WRONG_THREAD,"window creation must run on the UI thread");
    if(!accepts_ui_objects(app))return neo_fail(error,NEOASTRA_ERROR_DISPOSED,"application shutdown has begun");
    try{
        auto* window=new neoastra_window(app);window->id=app->next_id.fetch_add(1);window->title=neo_string(options->title);window->bounds=options->bounds;window->minimum_size=options->minimum_size;window->maximum_size=options->maximum_size;window->state=options->state;window->attributes=(options->flags&3u)|((options->flags&8u)>>1)|((options->flags&16u)>>1);window->title_bar.size=sizeof(neoastra_title_bar_t);window->title_bar.version=1;window->title_bar.style=(options->flags&256u)==0?NEOASTRA_TITLE_BAR_DEFAULT:(options->flags&512u)?NEOASTRA_TITLE_BAR_HIDDEN:NEOASTRA_TITLE_BAR_OVERLAY;window->background_color=options->background_color;
        if(options->owner){window->owner=options->owner;window->owner->retain();}
        if(!neo_platform_window_create(window,options,error)){window->release();return error&&*error?(*error)->code:NEOASTRA_ERROR_NATIVE_FAILURE;}
        {std::lock_guard lock(app->windows_mutex);app->windows.emplace(window->id,window);window->was_registered=true;if(!app->main_window_id)app->main_window_id=window->id;}
        // The display a window starts on is not a change.
        neo_window_display_changed(window,true,false);
        *output=window;return NEOASTRA_OK;
    }catch(const std::exception& ex){return neo_fail(error,NEOASTRA_ERROR_NATIVE_FAILURE,ex.what());}
}
uint64_t NEOASTRA_CALL neoastra_app_get_window_count(const neoastra_app_t* app){if(!app)return 0;std::lock_guard lock(const_cast<neoastra_app_t*>(app)->windows_mutex);return app->windows.size();}
neoastra_result_t NEOASTRA_CALL neoastra_app_get_window(neoastra_app_t* app,uint64_t id,neoastra_window_t** output){if(output)*output=nullptr;if(!app||!output)return NEOASTRA_ERROR_INVALID_ARGUMENT;std::lock_guard lock(app->windows_mutex);auto found=app->windows.find(id);if(found==app->windows.end()||!found->second->retain())return NEOASTRA_ERROR_INVALID_ARGUMENT;*output=found->second;return NEOASTRA_OK;}

uint64_t NEOASTRA_CALL neoastra_window_get_id(const neoastra_window_t* w){return w?w->id:0;}
neoastra_result_t NEOASTRA_CALL neoastra_window_get_bounds(const neoastra_window_t* w,neoastra_rect_t* value){if(!w||!value)return NEOASTRA_ERROR_INVALID_ARGUMENT;std::lock_guard lock(const_cast<neoastra_window_t*>(w)->state_mutex);*value=w->bounds;return NEOASTRA_OK;}
neoastra_result_t NEOASTRA_CALL neoastra_window_set_bounds(neoastra_window_t* w,neoastra_rect_t value){neo_retain_guard owner(w);if(w&&!owner)return NEOASTRA_ERROR_DISPOSED;if(!w)return NEOASTRA_ERROR_INVALID_ARGUMENT;if(!check_ui(w->app))return NEOASTRA_ERROR_WRONG_THREAD;if(value.width<=0||value.height<=0)return NEOASTRA_ERROR_INVALID_ARGUMENT;{std::lock_guard lock(w->state_mutex);w->bounds=value;}return neo_platform_window_set_bounds(w);}
neoastra_result_t NEOASTRA_CALL neoastra_window_get_frame(neoastra_window_t* w,neoastra_rect_t* value){if(!w||!value)return NEOASTRA_ERROR_INVALID_ARGUMENT;if(!check_ui(w->app))return NEOASTRA_ERROR_WRONG_THREAD;{std::lock_guard lock(w->state_mutex);*value=w->bounds;}return neo_platform_window_get_frame(w,value);}
neoastra_result_t NEOASTRA_CALL neoastra_window_get_scale_factor(const neoastra_window_t* w,double* value){if(!w||!value)return NEOASTRA_ERROR_INVALID_ARGUMENT;std::lock_guard lock(const_cast<neoastra_window_t*>(w)->state_mutex);*value=w->scale_factor;return NEOASTRA_OK;}
neoastra_result_t NEOASTRA_CALL neoastra_window_get_minimum_size(const neoastra_window_t* w,neoastra_size_t* value){if(!w||!value)return NEOASTRA_ERROR_INVALID_ARGUMENT;std::lock_guard lock(const_cast<neoastra_window_t*>(w)->state_mutex);*value=w->minimum_size;return NEOASTRA_OK;}
neoastra_result_t NEOASTRA_CALL neoastra_window_set_minimum_size(neoastra_window_t* w,neoastra_size_t value){neo_retain_guard owner(w);if(w&&!owner)return NEOASTRA_ERROR_DISPOSED;if(!w)return NEOASTRA_ERROR_INVALID_ARGUMENT;if(!check_ui(w->app))return NEOASTRA_ERROR_WRONG_THREAD;if(value.width<0||value.height<0)return NEOASTRA_ERROR_INVALID_ARGUMENT;neoastra_size_t previous{};{std::lock_guard lock(w->state_mutex);if((w->maximum_size.width>0&&value.width>w->maximum_size.width)||(w->maximum_size.height>0&&value.height>w->maximum_size.height))return NEOASTRA_ERROR_INVALID_ARGUMENT;previous=w->minimum_size;w->minimum_size=value;}const auto result=neo_platform_window_set_size_constraints(w);if(result!=NEOASTRA_OK){std::lock_guard lock(w->state_mutex);w->minimum_size=previous;}return result;}
neoastra_result_t NEOASTRA_CALL neoastra_window_get_maximum_size(const neoastra_window_t* w,neoastra_size_t* value){if(!w||!value)return NEOASTRA_ERROR_INVALID_ARGUMENT;std::lock_guard lock(const_cast<neoastra_window_t*>(w)->state_mutex);*value=w->maximum_size;return NEOASTRA_OK;}
neoastra_result_t NEOASTRA_CALL neoastra_window_set_maximum_size(neoastra_window_t* w,neoastra_size_t value){neo_retain_guard owner(w);if(w&&!owner)return NEOASTRA_ERROR_DISPOSED;if(!w)return NEOASTRA_ERROR_INVALID_ARGUMENT;if(!check_ui(w->app))return NEOASTRA_ERROR_WRONG_THREAD;if(value.width<0||value.height<0)return NEOASTRA_ERROR_INVALID_ARGUMENT;neoastra_size_t previous{};{std::lock_guard lock(w->state_mutex);if((value.width>0&&w->minimum_size.width>value.width)||(value.height>0&&w->minimum_size.height>value.height))return NEOASTRA_ERROR_INVALID_ARGUMENT;previous=w->maximum_size;w->maximum_size=value;}const auto result=neo_platform_window_set_size_constraints(w);if(result!=NEOASTRA_OK){std::lock_guard lock(w->state_mutex);w->maximum_size=previous;}return result;}
neoastra_result_t NEOASTRA_CALL neoastra_window_get_state(const neoastra_window_t* w,neoastra_window_state_t* value){if(!w||!value)return NEOASTRA_ERROR_INVALID_ARGUMENT;std::lock_guard lock(const_cast<neoastra_window_t*>(w)->state_mutex);*value=w->state;return NEOASTRA_OK;}
neoastra_result_t NEOASTRA_CALL neoastra_window_set_state(neoastra_window_t* w,neoastra_window_state_t value){neo_retain_guard owner(w);if(w&&!owner)return NEOASTRA_ERROR_DISPOSED;if(!w||value>NEOASTRA_WINDOW_FULLSCREEN)return NEOASTRA_ERROR_INVALID_ARGUMENT;if(!check_ui(w->app))return NEOASTRA_ERROR_WRONG_THREAD;neoastra_window_state_t previous{};{std::lock_guard lock(w->state_mutex);previous=w->state;w->state=value;}const auto result=neo_platform_window_set_state(w);if(result!=NEOASTRA_OK){std::lock_guard lock(w->state_mutex);w->state=previous;}return result;}
neoastra_result_t NEOASTRA_CALL neoastra_window_get_attribute(const neoastra_window_t* w,neoastra_window_attribute_t attribute,uint32_t* value){if(!w||!value||attribute>NEOASTRA_WINDOW_ALL_VIRTUAL_DESKTOPS)return NEOASTRA_ERROR_INVALID_ARGUMENT;std::lock_guard lock(const_cast<neoastra_window_t*>(w)->state_mutex);*value=(w->attributes&(1u<<attribute))!=0;return NEOASTRA_OK;}
neoastra_result_t NEOASTRA_CALL neoastra_window_set_attribute(neoastra_window_t* w,neoastra_window_attribute_t attribute,uint32_t enabled){neo_retain_guard owner(w);if(w&&!owner)return NEOASTRA_ERROR_DISPOSED;if(!w||attribute>NEOASTRA_WINDOW_ALL_VIRTUAL_DESKTOPS||enabled>1)return NEOASTRA_ERROR_INVALID_ARGUMENT;if(!check_ui(w->app))return NEOASTRA_ERROR_WRONG_THREAD;{std::lock_guard lock(w->state_mutex);if(((w->attributes&(1u<<attribute))!=0)==(enabled!=0))return NEOASTRA_OK;}const auto result=neo_platform_window_set_attribute(w,attribute,enabled!=0);if(result==NEOASTRA_OK){std::lock_guard lock(w->state_mutex);if(enabled)w->attributes|=1u<<attribute;else w->attributes&=~(1u<<attribute);}return result;}
neoastra_string_view_t NEOASTRA_CALL neoastra_window_get_title(const neoastra_window_t* w){if(!w)return {};std::lock_guard lock(const_cast<neoastra_window_t*>(w)->state_mutex);return neo_string_view(w->title);}
neoastra_result_t NEOASTRA_CALL neoastra_window_set_title(neoastra_window_t* w,neoastra_string_view_t value){neo_retain_guard owner(w);if(w&&!owner)return NEOASTRA_ERROR_DISPOSED;if(!w||!neo_valid_utf8(value))return NEOASTRA_ERROR_INVALID_ARGUMENT;if(!check_ui(w->app))return NEOASTRA_ERROR_WRONG_THREAD;try{{std::lock_guard lock(w->state_mutex);w->title=neo_string(value);}return neo_platform_window_set_title(w);}catch(...){return NEOASTRA_ERROR_INVALID_ARGUMENT;}}
neoastra_result_t NEOASTRA_CALL neoastra_window_show(neoastra_window_t* w){neo_retain_guard owner(w);return !w?NEOASTRA_ERROR_INVALID_ARGUMENT:!owner?NEOASTRA_ERROR_DISPOSED:!check_ui(w->app)?NEOASTRA_ERROR_WRONG_THREAD:neo_platform_window_show(w,true);}
neoastra_result_t NEOASTRA_CALL neoastra_window_hide(neoastra_window_t* w){neo_retain_guard owner(w);return !w?NEOASTRA_ERROR_INVALID_ARGUMENT:!owner?NEOASTRA_ERROR_DISPOSED:!check_ui(w->app)?NEOASTRA_ERROR_WRONG_THREAD:neo_platform_window_show(w,false);}
neoastra_result_t NEOASTRA_CALL neoastra_window_activate(neoastra_window_t* w){neo_retain_guard owner(w);return !w?NEOASTRA_ERROR_INVALID_ARGUMENT:!owner?NEOASTRA_ERROR_DISPOSED:!check_ui(w->app)?NEOASTRA_ERROR_WRONG_THREAD:neo_platform_window_activate(w);}
neoastra_result_t NEOASTRA_CALL neoastra_window_begin_drag(neoastra_window_t* w){neo_retain_guard owner(w);return !w?NEOASTRA_ERROR_INVALID_ARGUMENT:!owner?NEOASTRA_ERROR_DISPOSED:!check_ui(w->app)?NEOASTRA_ERROR_WRONG_THREAD:neo_platform_window_begin_drag(w);}
neoastra_result_t NEOASTRA_CALL neoastra_window_begin_resize(neoastra_window_t* w,neoastra_window_resize_edge_t edge){neo_retain_guard owner(w);return !w||edge>NEOASTRA_WINDOW_RESIZE_BOTTOM_RIGHT?NEOASTRA_ERROR_INVALID_ARGUMENT:!owner?NEOASTRA_ERROR_DISPOSED:!check_ui(w->app)?NEOASTRA_ERROR_WRONG_THREAD:neo_platform_window_begin_resize(w,edge);}
neoastra_result_t NEOASTRA_CALL neoastra_window_get_title_bar(neoastra_window_t* w,neoastra_title_bar_t* value){if(!w||!valid_struct(value,value?value->size:0,sizeof(*value)))return NEOASTRA_ERROR_INVALID_ARGUMENT;if(!check_ui(w->app))return NEOASTRA_ERROR_WRONG_THREAD;*value=w->title_bar;value->left_inset=0;value->right_inset=0;return neo_platform_window_get_title_bar(w,value);}
neoastra_result_t NEOASTRA_CALL neoastra_window_set_title_bar(neoastra_window_t* w,const neoastra_title_bar_t* value){neo_retain_guard owner(w);if(w&&!owner)return NEOASTRA_ERROR_DISPOSED;if(!w||!valid_struct(value,value?value->size:0,sizeof(*value))||value->style>NEOASTRA_TITLE_BAR_HIDDEN||value->height<0||value->height>512)return NEOASTRA_ERROR_INVALID_ARGUMENT;if(!check_ui(w->app))return NEOASTRA_ERROR_WRONG_THREAD;const auto previous=w->title_bar;w->title_bar.style=value->style;w->title_bar.height=value->height;w->title_bar.symbol_color=value->symbol_color;w->title_bar.background_color=value->background_color;const auto result=neo_platform_window_set_title_bar(w);if(result!=NEOASTRA_OK)w->title_bar=previous;return result;}
neoastra_result_t NEOASTRA_CALL neoastra_window_set_background_color(neoastra_window_t* w,neoastra_color_t value){neo_retain_guard owner(w);if(w&&!owner)return NEOASTRA_ERROR_DISPOSED;if(!w)return NEOASTRA_ERROR_INVALID_ARGUMENT;if(!check_ui(w->app))return NEOASTRA_ERROR_WRONG_THREAD;const auto previous=w->background_color;w->background_color=value;const auto result=neo_platform_window_set_background_color(w);if(result!=NEOASTRA_OK)w->background_color=previous;return result;}
neoastra_result_t NEOASTRA_CALL neoastra_window_close(neoastra_window_t* w){neo_retain_guard owner(w);if(w&&!owner)return NEOASTRA_ERROR_DISPOSED;if(!w)return NEOASTRA_ERROR_INVALID_ARGUMENT;if(!check_ui(w->app))return NEOASTRA_ERROR_WRONG_THREAD;neo_window_request_close(w,NEOASTRA_WINDOW_CLOSE_PROGRAMMATIC,true);return NEOASTRA_OK;}
neoastra_result_t NEOASTRA_CALL neoastra_window_force_close(neoastra_window_t* w){neo_retain_guard owner(w);if(w&&!owner)return NEOASTRA_ERROR_DISPOSED;if(!w)return NEOASTRA_ERROR_INVALID_ARGUMENT;if(!check_ui(w->app))return NEOASTRA_ERROR_WRONG_THREAD;w->force_closing=true;return neo_platform_window_force_close(w);}
neoastra_result_t NEOASTRA_CALL neoastra_window_get_native_handle(neoastra_window_t* w,neoastra_native_handle_kind_t kind,neoastra_native_handle_t* h){if(!w||!valid_struct(h,h?h->size:0,sizeof(*h)))return NEOASTRA_ERROR_INVALID_ARGUMENT;return neo_platform_window_get_handle(w,kind,h);}

neoastra_result_t NEOASTRA_CALL neoastra_app_get_display_count(neoastra_app_t* app, uint32_t* count) {
    if (count) *count = 0;
    neo_retain_guard owner(app);
    if (!app || !count) return NEOASTRA_ERROR_INVALID_ARGUMENT;
    if (!owner) return NEOASTRA_ERROR_DISPOSED;
    if (!check_ui(app)) return NEOASTRA_ERROR_WRONG_THREAD;
    try { app->displays = read_displays(app); } catch (...) { return NEOASTRA_ERROR_NATIVE_FAILURE; }
    *count = static_cast<uint32_t>(std::min<size_t>(app->displays.size(), UINT32_MAX));
    return NEOASTRA_OK;
}
neoastra_result_t NEOASTRA_CALL neoastra_app_get_display(neoastra_app_t* app, uint32_t index, neoastra_display_info_t* info) {
    neo_retain_guard owner(app);
    if (!app || !valid_struct(info, info ? info->size : 0, sizeof(*info))) return NEOASTRA_ERROR_INVALID_ARGUMENT;
    if (!owner) return NEOASTRA_ERROR_DISPOSED;
    if (!check_ui(app)) return NEOASTRA_ERROR_WRONG_THREAD;
    if (index >= app->displays.size()) return NEOASTRA_ERROR_INVALID_ARGUMENT;
    fill_display(app->displays[index], info);
    return NEOASTRA_OK;
}
neoastra_result_t NEOASTRA_CALL neoastra_app_get_display_at(neoastra_app_t* app, neoastra_point_t point, neoastra_display_info_t* info) {
    neo_retain_guard owner(app);
    if (!app || !valid_struct(info, info ? info->size : 0, sizeof(*info))) return NEOASTRA_ERROR_INVALID_ARGUMENT;
    if (!owner) return NEOASTRA_ERROR_DISPOSED;
    if (!check_ui(app)) return NEOASTRA_ERROR_WRONG_THREAD;
    try {
        auto displays = read_displays(app);
        if (displays.empty()) return NEOASTRA_ERROR_NOT_SUPPORTED;
        app->display_result = std::move(displays[display_at(displays, point)]);
    } catch (...) { return NEOASTRA_ERROR_NATIVE_FAILURE; }
    fill_display(app->display_result, info);
    return NEOASTRA_OK;
}
neoastra_result_t NEOASTRA_CALL neoastra_app_get_window_capability(neoastra_app_t* app, neoastra_window_capability_t capability, neoastra_capability_info_t* info) {
    if (!app || capability > NEOASTRA_WINDOW_CAPABILITY_ALL_VIRTUAL_DESKTOPS || !valid_struct(info, info ? info->size : 0, sizeof(*info))) return NEOASTRA_ERROR_INVALID_ARGUMENT;
    info->support = NEOASTRA_SUPPORT_NONE; info->capability_version = 1; info->flags = 0; info->details = {};
    neo_platform_window_capability(app, capability, info);
    return NEOASTRA_OK;
}
neoastra_result_t NEOASTRA_CALL neoastra_app_get_window_at(neoastra_app_t* app, neoastra_point_t point, neoastra_window_t* excluded, neoastra_window_t** window) {
    if (window) *window = nullptr;
    neo_retain_guard owner(app);
    if (!app || !window || (excluded && excluded->app != app)) return NEOASTRA_ERROR_INVALID_ARGUMENT;
    if (!owner) return NEOASTRA_ERROR_DISPOSED;
    if (!check_ui(app)) return NEOASTRA_ERROR_WRONG_THREAD;
    uint64_t id{};
    const auto result = neo_platform_window_at(app, point, excluded, &id);
    if (result != NEOASTRA_OK || id == 0) return result;
    std::lock_guard lock(app->windows_mutex);
    const auto found = app->windows.find(id);
    if (found != app->windows.end() && found->second != excluded && found->second->retain()) *window = found->second;
    return NEOASTRA_OK;
}
neoastra_result_t NEOASTRA_CALL neoastra_window_get_display(neoastra_window_t* w, neoastra_display_info_t* info) {
    neo_retain_guard owner(w);
    if (!w || !valid_struct(info, info ? info->size : 0, sizeof(*info))) return NEOASTRA_ERROR_INVALID_ARGUMENT;
    if (!owner || w->closed.load(std::memory_order_acquire)) return NEOASTRA_ERROR_DISPOSED;
    if (!check_ui(w->app)) return NEOASTRA_ERROR_WRONG_THREAD;
    try {
        auto displays = read_displays(w->app);
        if (displays.empty()) return NEOASTRA_ERROR_NOT_SUPPORTED;
        w->app->display_result = std::move(displays[window_display(w, displays, w->platform ? neo_platform_window_display_handle(w) : 0)]);
    } catch (...) { return NEOASTRA_ERROR_NATIVE_FAILURE; }
    fill_display(w->app->display_result, info);
    return NEOASTRA_OK;
}
neoastra_result_t NEOASTRA_CALL neoastra_window_get_virtual_desktop(neoastra_window_t* w, neoastra_virtual_desktop_info_t* info) {
    neo_retain_guard owner(w);
    if (!w || !valid_struct(info, info ? info->size : 0, sizeof(*info))) return NEOASTRA_ERROR_INVALID_ARGUMENT;
    if (!owner || w->closed.load(std::memory_order_acquire) || !w->platform) return NEOASTRA_ERROR_DISPOSED;
    if (!check_ui(w->app)) return NEOASTRA_ERROR_WRONG_THREAD;
    info->flags = 0; info->reserved = 0; info->id = {};
    try {
        uint32_t flags{};
        std::string id;
        const auto result = neo_platform_window_get_virtual_desktop(w, &flags, &id);
        if (result != NEOASTRA_OK) return result;
        w->virtual_desktop_id = std::move(id);
        info->flags = flags & (NEOASTRA_VIRTUAL_DESKTOP_CURRENT_KNOWN | NEOASTRA_VIRTUAL_DESKTOP_ON_CURRENT);
        if ((info->flags & NEOASTRA_VIRTUAL_DESKTOP_CURRENT_KNOWN) == 0) info->flags = 0;
        info->id = neo_string_view(w->virtual_desktop_id);
        return NEOASTRA_OK;
    } catch (...) { return NEOASTRA_ERROR_NATIVE_FAILURE; }
}
neoastra_result_t NEOASTRA_CALL neoastra_window_move_to_virtual_desktop(neoastra_window_t* w, neoastra_string_view_t id) {
    neo_retain_guard owner(w);
    if (!w || id.length == 0 || id.length > 256 || !neo_valid_utf8(id)) return NEOASTRA_ERROR_INVALID_ARGUMENT;
    if (!owner || w->closed.load(std::memory_order_acquire) || !w->platform) return NEOASTRA_ERROR_DISPOSED;
    if (!check_ui(w->app)) return NEOASTRA_ERROR_WRONG_THREAD;
    try { return neo_platform_window_move_to_virtual_desktop(w, neo_string(id)); } catch (...) { return NEOASTRA_ERROR_NATIVE_FAILURE; }
}

neoastra_result_t NEOASTRA_CALL neoastra_environment_create_async(neoastra_app_t* app,const neoastra_environment_options_t* options,neoastra_environment_created_callback_t callback,void* context,neoastra_operation_t** outop,neoastra_error_t** error){
    if(outop)*outop=nullptr;if(!app||!callback||!valid_struct(options,options?options->size:0,sizeof(*options))||!valid_user_data_root(options->user_data_root)||!neo_valid_utf8(options->browser_runtime_path)||!neo_valid_utf8(options->browser_arguments)||!neo_valid_utf8(options->preferred_languages)||!valid_custom_schemes(options))return neo_fail(error,NEOASTRA_ERROR_INVALID_ARGUMENT,"invalid environment arguments");
    if(!check_ui(app))return neo_fail(error,NEOASTRA_ERROR_WRONG_THREAD,"environment creation must begin on the UI thread");
    if(!accepts_ui_objects(app))return neo_fail(error,NEOASTRA_ERROR_DISPOSED,"application shutdown has begun");
    neoastra_operation_t* op{};
    neoastra_environment_t* value{};
    try {
        op=make_operation(outop);
        value=new neoastra_environment(app);
        copy_custom_schemes(value,options);
        auto* state=new environment_completion(callback,context,op,value);
        // Provider ownership transfers only once every potentially throwing allocation has succeeded.
        for(uint32_t index=0;index<options->custom_scheme_count;++index)value->custom_schemes[index].release_provider_context=custom_scheme_at(options,index).release_resource_provider_context;
        neoastra_error_t* start_error=nullptr;
        if(!neo_platform_environment_create_async(value,options,platform_environment_created,state,&start_error))platform_environment_created(state,start_error);
        return NEOASTRA_OK;
    } catch(const std::exception& ex) {
        if(value)value->release();
        if(op)op->release();
        if(outop&&*outop){(*outop)->release();*outop=nullptr;}
        return neo_fail(error,NEOASTRA_ERROR_NATIVE_FAILURE,ex.what());
    }
}
neoastra_result_t NEOASTRA_CALL neoastra_app_delete_user_data_root_async(neoastra_app_t* app,neoastra_string_view_t root,neoastra_completion_callback_t callback,void* context,neoastra_operation_t** outop,neoastra_error_t** error){
    if(outop)*outop=nullptr;
    if(!app||!callback||root.length==0||!valid_user_data_root(root))return neo_fail(error,NEOASTRA_ERROR_INVALID_ARGUMENT,"a user-data root is required");
    if(!check_ui(app))return neo_fail(error,NEOASTRA_ERROR_WRONG_THREAD,"user-data roots must be deleted on the UI thread");
    if(!accepts_ui_objects(app))return neo_fail(error,NEOASTRA_ERROR_DISPOSED,"application shutdown has begun");
    neoastra_operation_t* op{};
    try {
        const auto path = neo_string(root);
        op = make_operation(outop);
        auto* completion = new root_deletion_completion(app, callback, context, op);
        const auto result = neo_platform_delete_user_data_root(app, path, root_deletion_completion::finished, completion, op, completion->release_root, error);
        if (result != NEOASTRA_OK) {
            completion->discard_start();
            completion->release();
            op->release();
            if (outop && *outop) { (*outop)->release(); *outop = nullptr; }
        }
        return result;
    } catch(const std::exception& ex) {
        if(op)op->release();
        if(outop&&*outop){(*outop)->release();*outop=nullptr;}
        return neo_fail(error,NEOASTRA_ERROR_NATIVE_FAILURE,ex.what());
    }
}
neoastra_result_t NEOASTRA_CALL neoastra_environment_create_profile_async(neoastra_environment_t* env,const neoastra_profile_options_t* options,neoastra_profile_created_callback_t callback,void* context,neoastra_operation_t** outop,neoastra_error_t** error){
    if(outop)*outop=nullptr;if(!env||!callback||!valid_struct(options,options?options->size:0,sizeof(*options))||!neo_valid_utf8(options->name))return neo_fail(error,NEOASTRA_ERROR_INVALID_ARGUMENT,"invalid profile arguments");if(!check_ui(env->app))return neo_fail(error,NEOASTRA_ERROR_WRONG_THREAD,"profile creation must begin on the UI thread");if(!accepts_ui_objects(env->app))return neo_fail(error,NEOASTRA_ERROR_DISPOSED,"application shutdown has begun");
    try{auto* op=make_operation(outop);auto* value=new neoastra_profile(env);value->name=neo_string(options->name);value->ephemeral=options->ephemeral!=0;if(!neo_platform_profile_create(value,error)){value->release();op->release();if(outop&&*outop){(*outop)->release();*outop=nullptr;}return error&&*error?(*error)->code:NEOASTRA_ERROR_NATIVE_FAILURE;}auto* state=new profile_completion{callback,context,op,value};auto r=schedule(env->app,complete_profile,state,error,"could not schedule profile completion");if(r!=NEOASTRA_OK){value->release();op->release();delete state;if(outop&&*outop){(*outop)->release();*outop=nullptr;}}return r;}catch(const std::exception& ex){return neo_fail(error,NEOASTRA_ERROR_NATIVE_FAILURE,ex.what());}}
neoastra_result_t NEOASTRA_CALL neoastra_environment_create_view_async(neoastra_environment_t* env,const neoastra_view_options_t* options,neoastra_view_created_callback_t callback,void* context,neoastra_operation_t** outop,neoastra_error_t** error){
    if(outop)*outop=nullptr;if(!env||!callback||!valid_struct(options,options?options->size:0,sizeof(*options))||!valid_native_parent(options->parent)||options->maximum_message_size>NEOASTRA_HARD_MAXIMUM_MESSAGE_SIZE||options->decision_timeout_ms>600000||options->bridge_policy>NEOASTRA_BRIDGE_TRUST_ENTIRE_VIEW||((options->bridge_origin_count!=0)!=(options->bridge_origins!=nullptr))||(options->bridge_policy==NEOASTRA_BRIDGE_DISABLED&&options->bridge_origin_count!=0)||(options->bridge_policy==NEOASTRA_BRIDGE_TRUSTED_ORIGINS&&options->bridge_origin_count==0)||(options->bridge_policy==NEOASTRA_BRIDGE_TRUST_ENTIRE_VIEW&&options->bridge_origin_count!=0))return neo_fail(error,NEOASTRA_ERROR_INVALID_ARGUMENT,"invalid view arguments");for(uint32_t index=0;index<options->bridge_origin_count;++index)if(!neo_valid_utf8(options->bridge_origins[index])||!valid_origin(neo_string(options->bridge_origins[index])))return neo_fail(error,NEOASTRA_ERROR_INVALID_ARGUMENT,"invalid bridge origin");if(!check_ui(env->app))return neo_fail(error,NEOASTRA_ERROR_WRONG_THREAD,"view creation must begin on the UI thread");if(!accepts_ui_objects(env->app))return neo_fail(error,NEOASTRA_ERROR_DISPOSED,"application shutdown has begun");
    if(options->profile&&options->profile->environment!=env)return neo_fail(error,NEOASTRA_ERROR_INVALID_ARGUMENT,"view profile belongs to a different environment");
    if(options->popup_request){auto* request=options->popup_request;if(request->kind!=NEOASTRA_DECISION_NEW_WINDOW||request->owner==nullptr||request->owner->environment!=env||options->profile!=request->owner->profile||request->state.load(std::memory_order_acquire)>neo_decision_state::deferred)return neo_fail(error,NEOASTRA_ERROR_INVALID_STATE,"popup request is no longer valid or opener-compatible");if(request->popup_creation_started.exchange(true,std::memory_order_acq_rel))return neo_fail(error,NEOASTRA_ERROR_INVALID_STATE,"popup target creation has already started");}
    try{auto* op=make_operation(outop);auto* value=new neoastra_view(env);value->profile=options->profile;if(value->profile)value->profile->retain();value->window=options->window;if(value->window){value->window->retain();auto& views=value->window->views;views.insert(options->fill_parent?std::find_if(views.begin(),views.end(),[](const neoastra_view_t* other){return !other->fill_parent;}):views.end(),value);}value->parent=options->parent;value->bounds=options->bounds;value->fill_parent=options->fill_parent!=0;if(options->maximum_message_size)value->maximum_message_size=options->maximum_message_size;value->bridge_policy=options->bridge_policy;if(options->decision_timeout_ms)value->decision_timeout=std::chrono::milliseconds(options->decision_timeout_ms);value->bridge_origins.reserve(options->bridge_origin_count);for(uint32_t index=0;index<options->bridge_origin_count;++index)value->bridge_origins.push_back(neo_string(options->bridge_origins[index]));auto* state=new view_completion(callback,context,op,value,options->popup_request!=nullptr);neoastra_error_t* start_error=nullptr;if(!neo_platform_view_create_async(value,options,platform_view_created,state,&start_error))platform_view_created(state,start_error);return NEOASTRA_OK;}catch(const std::exception& ex){return neo_fail(error,NEOASTRA_ERROR_NATIVE_FAILURE,ex.what());}}
neoastra_result_t NEOASTRA_CALL neoastra_environment_get_capability(const neoastra_environment_t* env,neoastra_capability_t capability,neoastra_capability_info_t* info){
    if(!env||capability<NEOASTRA_CAPABILITY_CUSTOM_SCHEME||capability>NEOASTRA_CAPABILITY_SCRIPT_WORLD_CHANNEL||!valid_struct(info,info?info->size:0,sizeof(*info)))return NEOASTRA_ERROR_INVALID_ARGUMENT;
    static const std::string available="Implemented by the active NeoAstra backend";
    static const std::string unavailable="Not exposed by the current portable implementation";
#if defined(__linux__)
    static const std::string linux_custom_scheme="WebKitGTK supports synchronous byte/file responses, secure and CORS scheme flags, and request bodies up to 64 MiB; authority, allowed-origin, service-worker, initiator, frame and resource-kind semantics and application-scheme bridge trust are unavailable";
    static const std::string linux_message_origin="WebKitGTK 6.0 script messages do not expose trustworthy source-origin data";
#endif
    info->support=NEOASTRA_SUPPORT_NONE;info->capability_version=1;info->flags=0;
    // An isolated world and its binding come together or not at all; a backend without them never falls back to the page.
    if(capability==NEOASTRA_CAPABILITY_SCRIPT_ISOLATED_WORLD||capability==NEOASTRA_CAPABILITY_SCRIPT_WORLD_CHANNEL){
        info->support=neo_platform_script_worlds_supported()?NEOASTRA_SUPPORT_NATIVE:NEOASTRA_SUPPORT_NONE;
        info->details=neo_string_view(info->support==NEOASTRA_SUPPORT_NONE?unavailable:available);
        return NEOASTRA_OK;
    }
#if defined(__APPLE__) && TARGET_OS_IOS
    // The iOS backend reports what it implements; the list for the other platforms promises more than it offers so far.
    switch(capability){
        case NEOASTRA_CAPABILITY_SCRIPT_DOCUMENT_START:
        case NEOASTRA_CAPABILITY_SCRIPT_DOCUMENT_END:
        case NEOASTRA_CAPABILITY_SCRIPT_ALL_FRAMES:
        case NEOASTRA_CAPABILITY_PROFILE_EPHEMERAL:
        case NEOASTRA_CAPABILITY_CAPTURE_VIEWPORT:
        case NEOASTRA_CAPABILITY_MESSAGE_ORIGIN:
            info->support=NEOASTRA_SUPPORT_NATIVE;break;
        case NEOASTRA_CAPABILITY_CUSTOM_SCHEME:
            info->support=NEOASTRA_SUPPORT_LIMITED;break;
        default:break;
    }
    info->details=neo_string_view(info->support==NEOASTRA_SUPPORT_NONE?unavailable:available);
    return NEOASTRA_OK;
#endif
#if defined(__ANDROID__)
    // The Android backend reports what it implements. Custom schemes are served as projected HTTPS origins, which is a limit.
    switch(capability){
        case NEOASTRA_CAPABILITY_SCRIPT_DOCUMENT_START:
        case NEOASTRA_CAPABILITY_SCRIPT_ALL_FRAMES:
        case NEOASTRA_CAPABILITY_CAPTURE_VIEWPORT:
        case NEOASTRA_CAPABILITY_MESSAGE_ORIGIN:
            info->support=NEOASTRA_SUPPORT_NATIVE;break;
        case NEOASTRA_CAPABILITY_CUSTOM_SCHEME:
            info->support=NEOASTRA_SUPPORT_LIMITED;break;
        default:break;
    }
    info->details=neo_string_view(info->support==NEOASTRA_SUPPORT_NONE?unavailable:available);
    return NEOASTRA_OK;
#endif
    switch(capability){
        case NEOASTRA_CAPABILITY_SCRIPT_DOCUMENT_START:
        case NEOASTRA_CAPABILITY_SCRIPT_ALL_FRAMES:
        case NEOASTRA_CAPABILITY_COOKIES:
        case NEOASTRA_CAPABILITY_PROFILE_EPHEMERAL:
        case NEOASTRA_CAPABILITY_ZOOM:
        case NEOASTRA_CAPABILITY_DOWNLOADS:
        case NEOASTRA_CAPABILITY_TRACKED_POPUPS:
        case NEOASTRA_CAPABILITY_SCRIPT_DIALOGS:
        case NEOASTRA_CAPABILITY_HTTP_AUTHENTICATION:
        case NEOASTRA_CAPABILITY_CAPTURE_VIEWPORT:
            info->support=NEOASTRA_SUPPORT_NATIVE;break;
#if !defined(__APPLE__)
        case NEOASTRA_CAPABILITY_CAPTURE_FULL_PAGE:
            info->support=NEOASTRA_SUPPORT_NATIVE;break;
#endif
#if defined(_WIN32)
        case NEOASTRA_CAPABILITY_CUSTOM_SCHEME:
        case NEOASTRA_CAPABILITY_MESSAGE_ORIGIN:
        case NEOASTRA_CAPABILITY_PERMISSIONS:
        case NEOASTRA_CAPABILITY_PERMISSION_PERSISTENCE:
        case NEOASTRA_CAPABILITY_DOWNLOAD_PAUSE:
            info->support=NEOASTRA_SUPPORT_NATIVE;break;
#elif defined(__APPLE__)
        case NEOASTRA_CAPABILITY_CUSTOM_SCHEME:
            info->support=NEOASTRA_SUPPORT_LIMITED;break;
        case NEOASTRA_CAPABILITY_MESSAGE_ORIGIN:
            info->support=NEOASTRA_SUPPORT_NATIVE;break;
        case NEOASTRA_CAPABILITY_PERMISSIONS:
            info->support=NEOASTRA_SUPPORT_LIMITED;break;
#else
        case NEOASTRA_CAPABILITY_CUSTOM_SCHEME:
        case NEOASTRA_CAPABILITY_PERMISSIONS:
            info->support=NEOASTRA_SUPPORT_LIMITED;break;
#endif
#if !defined(_WIN32)
        case NEOASTRA_CAPABILITY_SCRIPT_DOCUMENT_END:
        case NEOASTRA_CAPABILITY_FILE_CHOOSER:
            info->support=NEOASTRA_SUPPORT_NATIVE;break;
#endif
#if defined(_WIN32)
        case NEOASTRA_CAPABILITY_CLIENT_CERTIFICATES:
        case NEOASTRA_CAPABILITY_TLS_ERROR_DECISIONS:
            info->support=NEOASTRA_SUPPORT_NATIVE;break;
#elif defined(__APPLE__)
        case NEOASTRA_CAPABILITY_TLS_ERROR_DECISIONS:
            info->support=NEOASTRA_SUPPORT_NATIVE;break;
#endif
#if defined(_WIN32) || defined(__linux__)
        case NEOASTRA_CAPABILITY_FULLSCREEN_DECISIONS:
            info->support=NEOASTRA_SUPPORT_NATIVE;break;
#endif
#if !defined(__ANDROID__)
        case NEOASTRA_CAPABILITY_VIEW_PLACEMENT:
            info->support=NEOASTRA_SUPPORT_NATIVE;break;
#endif
#if defined(_WIN32)
        case NEOASTRA_CAPABILITY_PROFILE_NAMED:
        case NEOASTRA_CAPABILITY_CLEAR_DATA_BY_TIME:
            info->support=NEOASTRA_SUPPORT_NATIVE;break;
#else
        case NEOASTRA_CAPABILITY_CLEAR_DATA_BY_TIME:
            info->support=NEOASTRA_SUPPORT_LIMITED;break;
#endif
        default:break;
    }
#if defined(__linux__)
    if(capability==NEOASTRA_CAPABILITY_CUSTOM_SCHEME)info->details=neo_string_view(linux_custom_scheme);
    else if(capability==NEOASTRA_CAPABILITY_MESSAGE_ORIGIN)info->details=neo_string_view(linux_message_origin);
    else info->details=neo_string_view(info->support==NEOASTRA_SUPPORT_NONE?unavailable:available);
#else
    info->details=neo_string_view(info->support==NEOASTRA_SUPPORT_NONE?unavailable:available);
#endif
    return NEOASTRA_OK;
}

neoastra_result_t NEOASTRA_CALL neoastra_profile_get_cookies_async(neoastra_profile_t* p,neoastra_string_view_t uri,neoastra_buffer_callback_t cb,void* ctx,neoastra_operation_t** outop,neoastra_error_t** error){if(outop)*outop=nullptr;if(!p||!cb||!neo_valid_utf8(uri))return neo_fail(error,NEOASTRA_ERROR_INVALID_ARGUMENT,"invalid cookie arguments");if(!check_ui(p->environment->app))return neo_fail(error,NEOASTRA_ERROR_WRONG_THREAD,"cookie operations must begin on the UI thread");try{auto native_uri=neo_string(uri);auto* op=make_operation(outop);auto result=neo_platform_profile_get_cookies(p,native_uri,cb,ctx,op,error);if(result!=NEOASTRA_OK){op->release();if(outop&&*outop){(*outop)->release();*outop=nullptr;}}return result;}catch(const std::exception& ex){return neo_fail(error,NEOASTRA_ERROR_INVALID_ARGUMENT,ex.what());}}
static bool valid_cookie(const neoastra_cookie_t* cookie) noexcept {return valid_struct(cookie,cookie?cookie->size:0,sizeof(*cookie))&&neo_valid_utf8(cookie->name)&&neo_valid_utf8(cookie->value)&&neo_valid_utf8(cookie->domain)&&neo_valid_utf8(cookie->path)&&cookie->name.length>0&&cookie->domain.length>0&&(cookie->flags&~7u)==0&&cookie->same_site<=3;}
neoastra_result_t NEOASTRA_CALL neoastra_profile_set_cookie_async(neoastra_profile_t* p,const neoastra_cookie_t* cookie,neoastra_completion_callback_t cb,void* ctx,neoastra_operation_t** op,neoastra_error_t** e){if(!valid_cookie(cookie))return neo_fail(e,NEOASTRA_ERROR_INVALID_ARGUMENT,"invalid cookie");return start_profile_operation(p,cb,op,e,[&](auto* operation){return neo_platform_profile_set_cookie(p,cookie,cb,ctx,operation,e);});}
neoastra_result_t NEOASTRA_CALL neoastra_profile_delete_cookie_async(neoastra_profile_t* p,const neoastra_cookie_t* cookie,neoastra_completion_callback_t cb,void* ctx,neoastra_operation_t** op,neoastra_error_t** e){if(!valid_cookie(cookie))return neo_fail(e,NEOASTRA_ERROR_INVALID_ARGUMENT,"invalid cookie");return start_profile_operation(p,cb,op,e,[&](auto* operation){return neo_platform_profile_delete_cookie(p,cookie,cb,ctx,operation,e);});}
neoastra_result_t NEOASTRA_CALL neoastra_profile_clear_data_async(neoastra_profile_t* p,neoastra_data_kind_t kinds,int64_t start,int64_t end,neoastra_completion_callback_t cb,void* ctx,neoastra_operation_t** op,neoastra_error_t** e){constexpr auto known=NEOASTRA_DATA_COOKIES|NEOASTRA_DATA_CACHE|NEOASTRA_DATA_LOCAL_STORAGE|NEOASTRA_DATA_INDEXED_DB|NEOASTRA_DATA_SERVICE_WORKERS|NEOASTRA_DATA_PERMISSIONS|NEOASTRA_DATA_DOWNLOAD_HISTORY;if(kinds==0||(kinds!=NEOASTRA_DATA_ALL&&(kinds&~known)!=0)||start>end)return neo_fail(e,NEOASTRA_ERROR_INVALID_ARGUMENT,"invalid data range");return start_profile_operation(p,cb,op,e,[&](auto* operation){return neo_platform_profile_clear_data(p,kinds,start,end,cb,ctx,operation,e);});}

neoastra_result_t NEOASTRA_CALL neoastra_view_set_event_callback(neoastra_view_t* v,neoastra_event_callback_t cb,void* ctx){if(!v)return NEOASTRA_ERROR_INVALID_ARGUMENT;v->events.set(cb,ctx);return NEOASTRA_OK;}
neoastra_result_t NEOASTRA_CALL neoastra_view_set_bounds(neoastra_view_t* v,neoastra_rect_t bounds,uint32_t fill){neo_retain_guard owner(v);if(v&&!owner)return NEOASTRA_ERROR_DISPOSED;if(!v)return NEOASTRA_ERROR_INVALID_ARGUMENT;if(!check_ui(v->environment->app))return NEOASTRA_ERROR_WRONG_THREAD;v->bounds=bounds;v->fill_parent=fill!=0;return neo_platform_view_set_bounds(v);}
neoastra_result_t NEOASTRA_CALL neoastra_view_set_visible(neoastra_view_t* v,uint32_t visible){neo_retain_guard owner(v);if(v&&!owner)return NEOASTRA_ERROR_DISPOSED;if(!v)return NEOASTRA_ERROR_INVALID_ARGUMENT;if(!check_ui(v->environment->app))return NEOASTRA_ERROR_WRONG_THREAD;v->visible=visible!=0;return neo_platform_view_set_visible(v);}
// These two are internal C++ helpers among the exported C functions.
extern "C++" {
std::string neo_key_name_for_character(uint32_t c){
    if(c>='a'&&c<='z')c-='a'-'A';
    if((c>='A'&&c<='Z')||(c>='0'&&c<='9'))return std::string(1,static_cast<char>(c));
    switch(c){case ',':return "Comma";case '.':return "Period";case '-':return "Minus";case '=':return "Equal";case '/':return "Slash";case ';':return "Semicolon";case '\'':return "Quote";case '[':return "BracketLeft";case ']':return "BracketRight";case '\\':return "Backslash";case '`':return "Backquote";default:return {};}
}
bool neo_view_key_chord(neoastra_view_t* view,bool control,bool alt,bool shift,bool meta,const std::string& key) noexcept {
    neo_retain_guard owner(view);
    if(!owner||view->ui_destroyed.load(std::memory_order_acquire)||key.empty())return false;
    const bool function_key=key.size()>=2&&key[0]=='F'&&key[1]>='0'&&key[1]<='9';
    if(!control&&!alt&&!meta&&!function_key)return false;
    try {
        std::string chord;
        if(control)chord+="Ctrl+";
        if(alt)chord+="Alt+";
        if(shift)chord+="Shift+";
        if(meta)chord+="Meta+";
        chord+=key;
        bool handled=false;
        const neoastra_string_view_t text{reinterpret_cast<const uint8_t*>(chord.data()),chord.size()};
        view->key_chords.invoke([&](auto callback,void* context){handled=callback(context,text)!=0;});
        return handled;
    } catch(...) { return false; }
}
}
neoastra_result_t NEOASTRA_CALL neoastra_view_set_key_chord_callback(neoastra_view_t* v,neoastra_key_chord_callback_t cb,void* ctx){if(!v)return NEOASTRA_ERROR_INVALID_ARGUMENT;v->key_chords.set(cb,ctx);return NEOASTRA_OK;}
neoastra_result_t NEOASTRA_CALL neoastra_view_place_over(neoastra_view_t* v,neoastra_view_t* anchor,double x,double y,double width,double height,neoastra_rect_t* placed){
    neo_retain_guard owner(v);
    neo_retain_guard anchor_owner(anchor);
    if((v&&!owner)||(anchor&&!anchor_owner))return NEOASTRA_ERROR_DISPOSED;
    if(!v||!anchor||v==anchor||!placed||!std::isfinite(x)||!std::isfinite(y)||!std::isfinite(width)||!std::isfinite(height)||width<=0||height<=0||v->environment->app!=anchor->environment->app)return NEOASTRA_ERROR_INVALID_ARGUMENT;
    if(!check_ui(v->environment->app))return NEOASTRA_ERROR_WRONG_THREAD;
    if(v->fill_parent||!v->window||!anchor->window||anchor->window->closed.load(std::memory_order_acquire))return NEOASTRA_ERROR_INVALID_STATE;
    double scale{};
    auto result=neo_platform_view_css_scale(anchor,&scale);
    if(result!=NEOASTRA_OK)return result;
    const double origin_x=anchor->fill_parent?0:anchor->bounds.x,origin_y=anchor->fill_parent?0:anchor->bounds.y;
    const auto whole=[](double value){return static_cast<int32_t>(std::clamp(std::round(value),-1073741824.0,1073741824.0));};
    const auto left=whole(origin_x+x*scale),top=whole(origin_y+y*scale);
    const neoastra_rect_t bounds{left,top,std::max(whole(origin_x+(x+width)*scale)-left,1),std::max(whole(origin_y+(y+height)*scale)-top,1)};
    if(v->window!=anchor->window){
        auto* previous=v->window;
        auto* target=anchor->window;
        target->retain();
        auto& views=previous->views;
        views.erase(std::remove(views.begin(),views.end(),v),views.end());
        target->views.push_back(v);
        v->window=target;
        result=neo_platform_view_set_window(v,previous);
        if(result!=NEOASTRA_OK){
            // A view destroyed during the move has left the list of its target, and must not enter another one.
            if(v->ui_destroyed.load(std::memory_order_acquire)){previous->release();return result;}
            auto& moved=target->views;
            moved.erase(std::remove(moved.begin(),moved.end(),v),moved.end());
            previous->views.push_back(v);
            v->window=previous;
            target->release();
            return result;
        }
        previous->release();
    }
    v->bounds=bounds;
    result=neo_platform_view_set_bounds(v);
    if(result==NEOASTRA_OK)*placed=bounds;
    return result;
}
neoastra_result_t NEOASTRA_CALL neoastra_view_focus(neoastra_view_t* v){neo_retain_guard owner(v);if(v&&!owner)return NEOASTRA_ERROR_DISPOSED;if(!v)return NEOASTRA_ERROR_INVALID_ARGUMENT;if(!check_ui(v->environment->app))return NEOASTRA_ERROR_WRONG_THREAD;if(!v->visible)return NEOASTRA_ERROR_INVALID_STATE;return neo_platform_view_focus(v);}
neoastra_result_t NEOASTRA_CALL neoastra_view_navigate(neoastra_view_t* v,neoastra_string_view_t uri,neoastra_error_t** e){neo_retain_guard owner(v);if(v&&!owner)return neo_fail(e,NEOASTRA_ERROR_DISPOSED,"view is disposed");if(!v||!neo_valid_utf8(uri))return neo_fail(e,NEOASTRA_ERROR_INVALID_ARGUMENT,"invalid view or URI");if(!check_ui(v->environment->app))return neo_fail(e,NEOASTRA_ERROR_WRONG_THREAD,"navigation must run on the UI thread");try{v->source=neo_string(uri);const auto native_uri=v->source;return neo_platform_view_navigate(v,native_uri,e);}catch(...){return neo_fail(e,NEOASTRA_ERROR_INVALID_ARGUMENT,"invalid URI");}}
neoastra_result_t NEOASTRA_CALL neoastra_view_navigate_request(neoastra_view_t* v,neoastra_string_view_t uri,neoastra_string_view_t method,neoastra_string_view_t headers,const uint8_t* body,uint64_t length,neoastra_error_t** e){neo_retain_guard owner(v);if(v&&!owner)return neo_fail(e,NEOASTRA_ERROR_DISPOSED,"view is disposed");if(!v||!neo_valid_utf8(uri)||!neo_valid_utf8(method)||!neo_valid_utf8(headers)||(length&&!body))return neo_fail(e,NEOASTRA_ERROR_INVALID_ARGUMENT,"invalid navigation request");if(!check_ui(v->environment->app))return neo_fail(e,NEOASTRA_ERROR_WRONG_THREAD,"navigation must run on the UI thread");try{v->source=neo_string(uri);const auto native_uri=v->source;return neo_platform_view_navigate_request(v,native_uri,neo_string(method),neo_string(headers),body,length,e);}catch(...){return neo_fail(e,NEOASTRA_ERROR_INVALID_ARGUMENT,"invalid navigation request");}}
neoastra_result_t NEOASTRA_CALL neoastra_view_load_html(neoastra_view_t* v,neoastra_string_view_t html,neoastra_string_view_t base,neoastra_error_t** e){neo_retain_guard owner(v);if(v&&!owner)return neo_fail(e,NEOASTRA_ERROR_DISPOSED,"view is disposed");if(!v||!neo_valid_utf8(html)||!neo_valid_utf8(base))return neo_fail(e,NEOASTRA_ERROR_INVALID_ARGUMENT,"invalid HTML arguments");if(!check_ui(v->environment->app))return neo_fail(e,NEOASTRA_ERROR_WRONG_THREAD,"HTML loading must run on the UI thread");try{return neo_platform_view_load_html(v,neo_string(html),neo_string(base),e);}catch(...){return neo_fail(e,NEOASTRA_ERROR_INVALID_ARGUMENT,"invalid HTML");}}
neoastra_result_t NEOASTRA_CALL neoastra_view_stop(neoastra_view_t* v){neo_retain_guard owner(v);return !v?NEOASTRA_ERROR_INVALID_ARGUMENT:!owner?NEOASTRA_ERROR_DISPOSED:!check_ui(v->environment->app)?NEOASTRA_ERROR_WRONG_THREAD:neo_platform_view_command(v,0);}
neoastra_result_t NEOASTRA_CALL neoastra_view_reload(neoastra_view_t* v,uint32_t ignore){neo_retain_guard owner(v);return !v?NEOASTRA_ERROR_INVALID_ARGUMENT:!owner?NEOASTRA_ERROR_DISPOSED:!check_ui(v->environment->app)?NEOASTRA_ERROR_WRONG_THREAD:neo_platform_view_command(v,ignore?2:1);}
neoastra_result_t NEOASTRA_CALL neoastra_view_go_back(neoastra_view_t* v){neo_retain_guard owner(v);return !v?NEOASTRA_ERROR_INVALID_ARGUMENT:!owner?NEOASTRA_ERROR_DISPOSED:!check_ui(v->environment->app)?NEOASTRA_ERROR_WRONG_THREAD:v->history_navigation_disabled?NEOASTRA_ERROR_INVALID_STATE:neo_platform_view_command(v,3);}
neoastra_result_t NEOASTRA_CALL neoastra_view_go_forward(neoastra_view_t* v){neo_retain_guard owner(v);return !v?NEOASTRA_ERROR_INVALID_ARGUMENT:!owner?NEOASTRA_ERROR_DISPOSED:!check_ui(v->environment->app)?NEOASTRA_ERROR_WRONG_THREAD:v->history_navigation_disabled?NEOASTRA_ERROR_INVALID_STATE:neo_platform_view_command(v,4);}
neoastra_result_t NEOASTRA_CALL neoastra_view_evaluate_script_async(neoastra_view_t* v,neoastra_string_view_t script,neoastra_string_callback_t cb,void* ctx,neoastra_operation_t** outop,neoastra_error_t** e){if(outop)*outop=nullptr;if(!v||!cb||!neo_valid_utf8(script))return neo_fail(e,NEOASTRA_ERROR_INVALID_ARGUMENT,"invalid script arguments");if(!check_ui(v->environment->app))return neo_fail(e,NEOASTRA_ERROR_WRONG_THREAD,"script evaluation must begin on the UI thread");try{auto* op=make_operation(outop);auto r=neo_platform_view_evaluate(v,neo_string(script),cb,ctx,op,e);if(r!=NEOASTRA_OK)op->release();return r;}catch(...){return neo_fail(e,NEOASTRA_ERROR_INVALID_ARGUMENT,"invalid script");}}
neoastra_result_t NEOASTRA_CALL neoastra_view_add_script_async(neoastra_view_t* v,neoastra_string_view_t script,const neoastra_script_options_t* options,neoastra_string_callback_t cb,void* ctx,neoastra_operation_t** outop,neoastra_error_t** e){if(outop)*outop=nullptr;neoastra_script_options_t normalized{};if(!v||!cb||!neo_valid_utf8(script)||!normalize_script_options(options,normalized))return neo_fail(e,NEOASTRA_ERROR_INVALID_ARGUMENT,"invalid persistent script arguments");if(!check_ui(v->environment->app))return neo_fail(e,NEOASTRA_ERROR_WRONG_THREAD,"script injection must begin on the UI thread");try{auto* op=make_operation(outop);auto r=neo_platform_view_add_script(v,neo_string(script),&normalized,cb,ctx,op,e);if(r!=NEOASTRA_OK)op->release();return r;}catch(...){return neo_fail(e,NEOASTRA_ERROR_INVALID_ARGUMENT,"invalid persistent script");}}
neoastra_result_t NEOASTRA_CALL neoastra_view_remove_script(neoastra_view_t* v,neoastra_string_view_t identifier){if(!v||!neo_valid_utf8(identifier))return NEOASTRA_ERROR_INVALID_ARGUMENT;if(!check_ui(v->environment->app))return NEOASTRA_ERROR_WRONG_THREAD;try{return neo_platform_view_remove_script(v,neo_string(identifier));}catch(...){return NEOASTRA_ERROR_INVALID_ARGUMENT;}}
neoastra_result_t NEOASTRA_CALL neoastra_view_post_script_message(neoastra_view_t* v,neoastra_string_view_t identifier,neoastra_string_view_t message,neoastra_error_t** e){
    neo_retain_guard owner(v);
    if(v&&!owner)return neo_fail(e,NEOASTRA_ERROR_DISPOSED,"view is disposed");
    if(!v||identifier.length==0||!neo_valid_utf8(identifier)||!neo_valid_utf8(message))return neo_fail(e,NEOASTRA_ERROR_INVALID_ARGUMENT,"invalid script message");
    if(message.length>v->maximum_message_size)return neo_fail(e,NEOASTRA_ERROR_INVALID_ARGUMENT,"the script message exceeds the maximum message size of the view");
    if(!check_ui(v->environment->app))return neo_fail(e,NEOASTRA_ERROR_WRONG_THREAD,"script messages must be posted on the UI thread");
    try{return neo_platform_view_post_script_message(v,neo_string(identifier),neo_string(message),e);}catch(...){return neo_fail(e,NEOASTRA_ERROR_INVALID_ARGUMENT,"invalid script message");}
}
neoastra_result_t NEOASTRA_CALL neoastra_view_post_message(neoastra_view_t* v,neoastra_string_view_t msg,uint32_t json,neoastra_error_t** e){neo_retain_guard owner(v);if(v&&!owner)return neo_fail(e,NEOASTRA_ERROR_DISPOSED,"view is disposed");if(!v||!neo_valid_utf8(msg))return neo_fail(e,NEOASTRA_ERROR_INVALID_ARGUMENT,"invalid message");if(json&&!neo_valid_json(neo_view_text(msg)))return neo_fail(e,NEOASTRA_ERROR_INVALID_ARGUMENT,"the message is not JSON");if(!check_ui(v->environment->app))return neo_fail(e,NEOASTRA_ERROR_WRONG_THREAD,"message posting must run on the UI thread");if(!neo_bridge_access_allowed(v,v->source))return neo_fail(e,NEOASTRA_ERROR_SECURITY,"Web messaging is blocked by the configured bridge policy",0,"bridge");try{return neo_platform_view_post_message(v,neo_string(msg),json!=0,e);}catch(...){return neo_fail(e,NEOASTRA_ERROR_INVALID_ARGUMENT,"invalid message");}}
// Every message is checked before the first is posted: an invalid batch posts nothing.
neoastra_result_t NEOASTRA_CALL neoastra_view_post_messages(neoastra_view_t* v,const neoastra_string_view_t* messages,uint32_t count,uint32_t json,uint32_t* posted,neoastra_error_t** e){
    if(posted)*posted=0;
    neo_retain_guard owner(v);
    if(v&&!owner)return neo_fail(e,NEOASTRA_ERROR_DISPOSED,"view is disposed");
    if(!v||(count!=0&&!messages))return neo_fail(e,NEOASTRA_ERROR_INVALID_ARGUMENT,"invalid messages");
    for(uint32_t index=0;index<count;index++){
        if(!neo_valid_utf8(messages[index]))return neo_fail(e,NEOASTRA_ERROR_INVALID_ARGUMENT,"invalid message");
        if(json&&!neo_valid_json(neo_view_text(messages[index])))return neo_fail(e,NEOASTRA_ERROR_INVALID_ARGUMENT,"the message is not JSON");
    }
    if(!check_ui(v->environment->app))return neo_fail(e,NEOASTRA_ERROR_WRONG_THREAD,"message posting must run on the UI thread");
    if(!neo_bridge_access_allowed(v,v->source))return neo_fail(e,NEOASTRA_ERROR_SECURITY,"Web messaging is blocked by the configured bridge policy",0,"bridge");
    if(count==0)return NEOASTRA_OK;
    return neo_platform_view_post_messages(v,messages,count,json!=0,posted,e);
}
neoastra_result_t NEOASTRA_CALL neoastra_view_get_zoom_factor(const neoastra_view_t* v,double* factor){if(!v||!factor)return NEOASTRA_ERROR_INVALID_ARGUMENT;if(!check_ui(v->environment->app))return NEOASTRA_ERROR_WRONG_THREAD;return neo_platform_view_get_zoom_factor(v,factor);}
neoastra_result_t NEOASTRA_CALL neoastra_view_set_setting(neoastra_view_t* v,neoastra_view_setting_t setting,uint32_t enabled){
    neo_retain_guard owner(v);
    if(v&&!owner)return NEOASTRA_ERROR_DISPOSED;
    if(!v||setting>NEOASTRA_VIEW_SETTING_PEER_CONNECTIONS||enabled>1)return NEOASTRA_ERROR_INVALID_ARGUMENT;if(!check_ui(v->environment->app))return NEOASTRA_ERROR_WRONG_THREAD;
    if(setting!=NEOASTRA_VIEW_SETTING_HISTORY_NAVIGATION)return neo_platform_view_set_setting(v,setting,enabled!=0);
    // The view refuses the requests and the commands itself. The backend switches the swipe of its engine and reports the
    // directions of the history again, which it reads from the view.
    const bool previous=v->history_navigation_disabled;v->history_navigation_disabled=enabled==0;
    const auto result=neo_platform_view_set_setting(v,setting,enabled!=0);
    if(result!=NEOASTRA_OK)v->history_navigation_disabled=previous;
    return result;
}
neoastra_result_t NEOASTRA_CALL neoastra_view_move_pointer(neoastra_view_t* v,double x,double y){neo_retain_guard owner(v);return !v||!std::isfinite(x)||!std::isfinite(y)?NEOASTRA_ERROR_INVALID_ARGUMENT:!owner?NEOASTRA_ERROR_DISPOSED:!check_ui(v->environment->app)?NEOASTRA_ERROR_WRONG_THREAD:neo_platform_view_move_pointer(v,x,y);}
neoastra_result_t NEOASTRA_CALL neoastra_view_open_devtools(neoastra_view_t* v){neo_retain_guard owner(v);return !v?NEOASTRA_ERROR_INVALID_ARGUMENT:!owner?NEOASTRA_ERROR_DISPOSED:!check_ui(v->environment->app)?NEOASTRA_ERROR_WRONG_THREAD:neo_platform_view_open_devtools(v);}
namespace {
neoastra_result_t convert_view_point(neoastra_view_t* view, bool to_screen, double x, double y, double* out_x, double* out_y) noexcept {
    if (out_x) *out_x = 0;
    if (out_y) *out_y = 0;
    neo_retain_guard owner(view);
    if (!view || !out_x || !out_y || !std::isfinite(x) || !std::isfinite(y)) return NEOASTRA_ERROR_INVALID_ARGUMENT;
    if (!owner || view->ui_destroyed.load(std::memory_order_acquire)) return NEOASTRA_ERROR_DISPOSED;
    if (!check_ui(view->environment->app)) return NEOASTRA_ERROR_WRONG_THREAD;
    const auto result = neo_platform_view_convert_point(view, to_screen, x, y, out_x, out_y);
    if (result == NEOASTRA_OK && (!std::isfinite(*out_x) || !std::isfinite(*out_y))) { *out_x = 0; *out_y = 0; return NEOASTRA_ERROR_NATIVE_FAILURE; }
    return result;
}
}
neoastra_result_t NEOASTRA_CALL neoastra_view_point_to_screen(neoastra_view_t* v,double x,double y,double* screen_x,double* screen_y){return convert_view_point(v,true,x,y,screen_x,screen_y);}
neoastra_result_t NEOASTRA_CALL neoastra_view_point_from_screen(neoastra_view_t* v,double screen_x,double screen_y,double* x,double* y){return convert_view_point(v,false,screen_x,screen_y,x,y);}
neoastra_result_t NEOASTRA_CALL neoastra_view_capture_async(neoastra_view_t* v,const neoastra_capture_options_t* options,neoastra_buffer_callback_t cb,void* ctx,neoastra_operation_t** outop,neoastra_error_t** e){
    if(outop)*outop=nullptr;
    if(!v||!cb||!valid_struct(options,options?options->size:0,sizeof(*options))||options->format>NEOASTRA_CAPTURE_FORMAT_JPEG||options->quality>100||options->full_page>1||options->region.width<0||options->region.height<0)return neo_fail(e,NEOASTRA_ERROR_INVALID_ARGUMENT,"invalid capture arguments");
    if(!check_ui(v->environment->app))return neo_fail(e,NEOASTRA_ERROR_WRONG_THREAD,"capture must begin on the UI thread");
    neoastra_operation_t* op{};
    try{op=make_operation(outop);const auto result=neo_platform_view_capture(v,*options,cb,ctx,op,e);if(result!=NEOASTRA_OK){op->release();if(outop&&*outop){(*outop)->release();*outop=nullptr;}}return result;}
    catch(...){if(op)op->release();if(outop&&*outop){(*outop)->release();*outop=nullptr;}return neo_fail(e,NEOASTRA_ERROR_NATIVE_FAILURE,"capture could not be started");}
}
neoastra_result_t NEOASTRA_CALL neoastra_view_set_zoom_factor(neoastra_view_t* v,double factor){neo_retain_guard owner(v);if(v&&!owner)return NEOASTRA_ERROR_DISPOSED;if(!v||!std::isfinite(factor)||factor<0.25||factor>5.0)return NEOASTRA_ERROR_INVALID_ARGUMENT;if(!check_ui(v->environment->app))return NEOASTRA_ERROR_WRONG_THREAD;return neo_platform_view_set_zoom_factor(v,factor);}
neoastra_result_t NEOASTRA_CALL neoastra_view_get_native_handle(neoastra_view_t* v,neoastra_native_handle_kind_t kind,neoastra_native_handle_t* h){if(!v||!valid_struct(h,h?h->size:0,sizeof(*h)))return NEOASTRA_ERROR_INVALID_ARGUMENT;return neo_platform_view_get_handle(v,kind,h);}
neoastra_result_t NEOASTRA_CALL neoastra_query_extension(const void*,neoastra_string_view_t name,uint32_t,const void** table){if(table)*table=nullptr;if(!table||!neo_valid_utf8(name))return NEOASTRA_ERROR_INVALID_ARGUMENT;return NEOASTRA_ERROR_NOT_SUPPORTED;}

} // extern C
