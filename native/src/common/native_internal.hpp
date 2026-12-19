#pragma once

#include "neoastra.h"

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cctype>
#include <condition_variable>
#include <cstddef>
#include <cstdint>
#include <deque>
#include <functional>
#include <limits>
#include <mutex>
#include <new>
#include <string>
#include <string_view>
#include <thread>
#include <unordered_map>
#include <utility>
#include <vector>

struct neo_callback_activation {
    const void* slot;
    const neo_callback_activation* previous;
};

inline thread_local const neo_callback_activation* neo_active_callbacks = nullptr;

inline uint32_t neo_active_callback_count(const void* slot) noexcept {
    uint32_t count{};
    for (auto* active = neo_active_callbacks; active; active = active->previous) {
        if (active->slot == slot) ++count;
    }
    return count;
}

template<typename TCallback>
class neo_callback_slot final {
public:
    neo_callback_slot() = default;
    neo_callback_slot(const neo_callback_slot&) = delete;
    neo_callback_slot& operator=(const neo_callback_slot&) = delete;

    void set(TCallback callback, void* context) noexcept {
        std::unique_lock lock(_mutex);
        _callback = nullptr;
        _context = nullptr;
        const auto current_thread_active = neo_active_callback_count(this);
        _quiesced.wait(lock, [this, current_thread_active] { return _active <= current_thread_active; });
        _callback = callback;
        _context = callback ? context : nullptr;
    }

    void clear() noexcept { set(nullptr, nullptr); }

    template<typename TInvoker>
    bool invoke(TInvoker&& invoker) noexcept {
        TCallback callback{};
        void* context{};
        {
            std::lock_guard lock(_mutex);
            callback = _callback;
            if (!callback) return false;
            context = _context;
            ++_active;
        }

        const neo_callback_activation activation{this, neo_active_callbacks};
        neo_active_callbacks = &activation;
        try {
            invoker(callback, context);
        } catch (...) {
            // No exception may cross an ABI callback boundary.
        }
        neo_active_callbacks = activation.previous;

        {
            std::lock_guard lock(_mutex);
            --_active;
            _quiesced.notify_all();
        }
        return true;
    }

private:
    std::mutex _mutex;
    std::condition_variable _quiesced;
    TCallback _callback{};
    void* _context{};
    uint32_t _active{};
};

struct neo_ref_counted {
    std::atomic<uint32_t> references{1};
    virtual ~neo_ref_counted() = default;

    bool retain() noexcept {
        auto count = references.load(std::memory_order_relaxed);
        for (;;) {
            if (count == 0 || count == std::numeric_limits<uint32_t>::max()) return false;
            if (references.compare_exchange_weak(count, count + 1, std::memory_order_relaxed, std::memory_order_relaxed)) return true;
        }
    }

    bool release() noexcept {
        auto count = references.load(std::memory_order_acquire);
        for (;;) {
            if (count == 0) return false;
            if (!references.compare_exchange_weak(count, count - 1, std::memory_order_acq_rel, std::memory_order_acquire)) continue;
            if (count == 1) on_zero_references();
            return true;
        }
    }

protected:
    virtual void on_zero_references() noexcept { delete this; }
};

// Keep an owner alive through an entire reentrant platform/API operation, not
// just its event delivery. A failed retain never resurrects a tearing-down object.
class neo_retain_guard final {
public:
    explicit neo_retain_guard(neo_ref_counted* value) noexcept
        : _value(value && value->retain() ? value : nullptr) { }
    ~neo_retain_guard() { if (_value) _value->release(); }
    neo_retain_guard(const neo_retain_guard&) = delete;
    neo_retain_guard& operator=(const neo_retain_guard&) = delete;
    explicit operator bool() const noexcept { return _value != nullptr; }

private:
    neo_ref_counted* _value;
};

struct neoastra_error final : neo_ref_counted {
    const neoastra_result_t code;
    const int64_t native_code;
    const std::string domain;
    const std::string message;

    neoastra_error(neoastra_result_t value_code, int64_t value_native_code, std::string value_domain, std::string value_message)
        : code(value_code), native_code(value_native_code), domain(std::move(value_domain)), message(std::move(value_message)) { }
};

struct neoastra_buffer final : neo_ref_counted {
    const std::vector<uint8_t> bytes;
    explicit neoastra_buffer(std::vector<uint8_t> value = {}) : bytes(std::move(value)) { }
};

struct neoastra_stream final : neo_ref_counted { };

enum class neo_operation_state : uint32_t { pending, cancel_requested, completed };

struct neoastra_operation final : neo_ref_counted {
    std::atomic<neo_operation_state> state{neo_operation_state::pending};

    void cancel() noexcept {
        auto expected = neo_operation_state::pending;
        state.compare_exchange_strong(expected, neo_operation_state::cancel_requested, std::memory_order_acq_rel);
    }

    bool try_complete(neoastra_result_t requested, neoastra_result_t& actual) noexcept {
        auto current = state.load(std::memory_order_acquire);
        for (;;) {
            if (current == neo_operation_state::completed) return false;
            actual = current == neo_operation_state::cancel_requested ? NEOASTRA_ERROR_CANCELED : requested;
            if (state.compare_exchange_weak(current, neo_operation_state::completed, std::memory_order_acq_rel, std::memory_order_acquire)) return true;
        }
    }
};

struct neo_custom_scheme_registration final {
    std::string name;
    uint32_t flags{};
    std::vector<std::string> allowed_origins;
    neoastra_resource_provider_callback_t provider{};
    void* provider_context{};
    neoastra_context_release_callback_t release_provider_context{};

    neo_custom_scheme_registration() = default;
    neo_custom_scheme_registration(const neo_custom_scheme_registration&) = delete;
    neo_custom_scheme_registration& operator=(const neo_custom_scheme_registration&) = delete;
    neo_custom_scheme_registration(neo_custom_scheme_registration&& other) noexcept
        : name(std::move(other.name)), flags(other.flags), allowed_origins(std::move(other.allowed_origins)),
          provider(other.provider), provider_context(other.provider_context),
          release_provider_context(other.release_provider_context) {
        other.provider = nullptr;
        other.provider_context = nullptr;
        other.release_provider_context = nullptr;
    }
    neo_custom_scheme_registration& operator=(neo_custom_scheme_registration&&) = delete;
    ~neo_custom_scheme_registration() {
        if (release_provider_context && provider_context) {
            try { release_provider_context(provider_context); } catch (...) { }
        }
    }
};

inline bool neo_bridge_access_allowed_for(const std::vector<neo_custom_scheme_registration>& custom_schemes,
                                          const std::vector<std::string>& bridge_origins,
                                          neoastra_bridge_policy_t policy, std::string_view uri) noexcept {
    (void)custom_schemes;
    if (policy == NEOASTRA_BRIDGE_TRUST_ENTIRE_VIEW) return true;
    if (policy != NEOASTRA_BRIDGE_TRUSTED_ORIGINS) return false;
    for (const auto& origin : bridge_origins) {
        auto normalized_origin = std::string_view(origin);
        while (normalized_origin.size() > 1 && normalized_origin.back() == '/') normalized_origin.remove_suffix(1);
        const auto prefix_matches = uri.size() >= normalized_origin.size() && std::equal(normalized_origin.begin(), normalized_origin.end(), uri.begin(),
            [](unsigned char left, unsigned char right) { return std::tolower(left) == std::tolower(right); });
        if (prefix_matches &&
            (uri.size() == normalized_origin.size() || uri[normalized_origin.size()] == '/' || uri[normalized_origin.size()] == '?' || uri[normalized_origin.size()] == '#')) return true;
    }
    return false;
}

// Only the top-level document reaches the bridge, whatever the policy: a frame, even of a trusted origin, is refused. WebView2
// raises the message event of a view for its top-level document only, WKWebView tells the frame of each message, and the
// WebKitGTK backend gives the handler to the top-level document alone.
inline bool neo_bridge_message_allowed_for(const std::vector<neo_custom_scheme_registration>& custom_schemes,
                                           const std::vector<std::string>& bridge_origins,
                                           neoastra_bridge_policy_t policy, uint32_t maximum_message_size, bool destroyed,
                                           bool main_frame, std::string_view message, std::string_view uri) noexcept {
    return !destroyed && main_frame && message.size() <= maximum_message_size &&
        neo_bridge_access_allowed_for(custom_schemes, bridge_origins, policy, uri);
}

// Whether text, which the caller checked is UTF-8, is one JSON value as RFC 8259 defines it, with whitespace around it and
// nothing else. A message posted as JSON is checked with it before any backend sees it: WebView2 parses it again, and the
// WebKit backends hand it to JSON.parse of the page, which then cannot fail on it. Nesting is followed without recursion.
inline bool neo_valid_json(std::string_view text) noexcept {
    try {
        std::string open;
        size_t index = 0;
        const size_t size = text.size();
        const auto skip_space = [&] {
            while (index < size && (text[index] == ' ' || text[index] == '\t' || text[index] == '\n' || text[index] == '\r')) index++;
        };
        const auto hex = [](char value) {
            return (value >= '0' && value <= '9') || (value >= 'a' && value <= 'f') || (value >= 'A' && value <= 'F');
        };
        const auto string = [&] {
            if (index >= size || text[index] != '"') return false;
            for (index++; index < size; index++) {
                const auto value = static_cast<unsigned char>(text[index]);
                if (value == '"') { index++; return true; }
                if (value < 0x20) return false;
                if (value != '\\') continue;
                if (++index >= size) return false;
                const auto escape = text[index];
                if (escape == 'u') {
                    if (size - index < 5 || !hex(text[index + 1]) || !hex(text[index + 2]) || !hex(text[index + 3]) || !hex(text[index + 4])) return false;
                    index += 4;
                } else if (escape != '"' && escape != '\\' && escape != '/' && escape != 'b' && escape != 'f' && escape != 'n' && escape != 'r' && escape != 't') {
                    return false;
                }
            }
            return false;
        };
        const auto digits = [&] {
            const auto start = index;
            while (index < size && text[index] >= '0' && text[index] <= '9') index++;
            return index > start;
        };
        const auto number = [&] {
            if (text[index] == '-') index++;
            if (index >= size) return false;
            if (text[index] == '0') index++;
            else if (!digits()) return false;
            if (index < size && text[index] == '.') { index++; if (!digits()) return false; }
            if (index < size && (text[index] == 'e' || text[index] == 'E')) {
                index++;
                if (index < size && (text[index] == '+' || text[index] == '-')) index++;
                if (!digits()) return false;
            }
            return true;
        };
        const auto literal = [&](std::string_view word) {
            if (text.substr(index, word.size()) != word) return false;
            index += word.size();
            return true;
        };
        const auto key = [&] {
            skip_space();
            if (!string()) return false;
            skip_space();
            if (index >= size || text[index] != ':') return false;
            index++;
            return true;
        };
        while (true) {
            skip_space();
            if (index >= size) return false;
            const auto value = text[index];
            if (value == '{' || value == '[') {
                index++;
                skip_space();
                if (index < size && text[index] == (value == '{' ? '}' : ']')) index++;
                else {
                    open.push_back(value);
                    if (value == '{' && !key()) return false;
                    continue;
                }
            } else if (value == '"') {
                if (!string()) return false;
            } else if (value == '-' || (value >= '0' && value <= '9')) {
                if (!number()) return false;
            } else if (!literal("true") && !literal("false") && !literal("null")) {
                return false;
            }
            // The value ends what it was in: the next element follows a comma, or the containers it ends close.
            while (true) {
                skip_space();
                if (open.empty()) return index == size;
                if (index >= size) return false;
                const auto container = open.back();
                if (text[index] == ',') {
                    index++;
                    if (container == '{' && !key()) return false;
                    break;
                }
                if (text[index] != (container == '{' ? '}' : ']')) return false;
                open.pop_back();
                index++;
            }
        }
    } catch (...) {
        return false;
    }
}

// Appends UTF-8 text as a JavaScript string literal that evaluates to it: quotes, backslashes, control characters, the line and
// paragraph separators, and the angle brackets are escaped, so that the text is data wherever the script goes.
inline void neo_append_js_string(std::string& script, std::string_view text) {
    static constexpr char digits[] = "0123456789abcdef";
    script.reserve(script.size() + text.size() + 2);
    script.push_back('"');
    size_t copied = 0;
    for (size_t index = 0; index < text.size(); index++) {
        const auto value = static_cast<unsigned char>(text[index]);
        const bool separator = value == 0xE2 && index + 2 < text.size() && static_cast<unsigned char>(text[index + 1]) == 0x80 &&
            (static_cast<unsigned char>(text[index + 2]) == 0xA8 || static_cast<unsigned char>(text[index + 2]) == 0xA9);
        if (!separator && value != '"' && value != '\\' && value >= 0x20 && value != 0x7F && value != '<' && value != '>') continue;
        script.append(text.data() + copied, index - copied);
        if (value == '"') script += "\\\"";
        else if (value == '\\') script += "\\\\";
        else if (separator) {
            script += static_cast<unsigned char>(text[index + 2]) == 0xA8 ? "\\u2028" : "\\u2029";
            index += 2;
        } else {
            const char escape[] = {'\\', 'u', '0', '0', digits[value >> 4], digits[value & 15]};
            script.append(escape, sizeof(escape));
        }
        copied = index + 1;
    }
    script.append(text.data() + copied, text.size() - copied);
    script.push_back('"');
}

// The script by which a WebKit backend dispatches one posted message to the page; a batch is these scripts one after the
// other, in one evaluation. The message is a string literal, never script: JSON is parsed by JSON.parse, as WebView2 parses
// it, and any other text is given as the string it is, as WebView2 gives it.
inline void neo_append_post_script(std::string& script, std::string_view message, bool json) {
    script += "window.dispatchEvent(new CustomEvent('neoastramessage',{detail:";
    if (json) {
        script += "JSON.parse(";
        neo_append_js_string(script, message);
        script += ")";
    } else {
        neo_append_js_string(script, message);
    }
    script += "}));";
}

enum class neo_decision_state : uint32_t { pending, deferred, completed, timed_out, abandoned };

struct neoastra_decision final : neo_ref_counted {
    std::atomic<neo_decision_state> state{neo_decision_state::pending};
    neoastra_decision_kind_t kind{NEOASTRA_DECISION_UNKNOWN};
    neoastra_decision_action_t default_action{NEOASTRA_DECISION_DENY};
    std::atomic<neoastra_decision_action_t> resolved_action{NEOASTRA_DECISION_DEFAULT};
    std::atomic_bool popup_creation_started{};
    std::thread::id completion_thread{};
    neoastra_view_t* resolved_target{};
    std::chrono::steady_clock::time_point deadline{std::chrono::steady_clock::now() + std::chrono::seconds(30)};
    void (*completion)(void* context, const neoastra_decision_response_t* response) noexcept{};
    void* completion_context{};
    neoastra_view_t* owner{};
    std::atomic<neoastra_app_t*> app_owner{};
    neoastra_decision_t* app_previous{};
    neoastra_decision_t* app_next{};
    neoastra_decision_t* owner_previous{};
    neoastra_decision_t* owner_next{};
    void* popup_context{};
    void (*popup_context_release)(void*) noexcept{};
    // The address of a navigation or new-window request, which an OPEN_EXTERNAL response sends outside the view.
    std::string external_uri;
    // The value of the NEOASTRA_EVENT_NAVIGATION_REQUESTED that asked, which tells an ALLOW_SUBFRAME response the frame. A
    // request that was not raised is one of the main frame, where that response cancels.
    uint64_t navigation_flags{NEOASTRA_NAVIGATION_REQUEST_MAIN_FRAME};

    void detach_owner() noexcept;
    void attach_app(neoastra_app_t* app) noexcept;
    void detach_app() noexcept;
    void resolve(const neoastra_decision_response_t& response) noexcept;
    void resolve(neoastra_decision_action_t action) noexcept;
    void abandon() noexcept;
    bool expire() noexcept;
    ~neoastra_decision() override;
};

struct neo_dispatch_item {
    neoastra_dispatch_callback_t callback{};
    void* context{};
};

enum class neo_app_state : uint32_t { created, running, stopping, stopped };

struct neo_ui_ref_counted;
struct neo_operation_completion;

// A display as a backend reads it. The handle names it for the backend during the session (an HMONITOR, a CGDirectDisplayID, a
// GdkMonitor), and the rest is what neoastra_display_info_t tells.
struct neo_display {
    uint64_t handle{};
    std::string id;
    std::string name;
    neoastra_rect_t bounds{};
    neoastra_rect_t work_area{};
    double scale_factor{1.0};
    double refresh_rate{};
    uint32_t rotation_degrees{};
    uint32_t flags{};
};

struct neoastra_app final : neo_ref_counted {
    bool embedded{};
    std::atomic<bool> quit_requested{false};
    std::atomic<bool> stopping{false}; // Used by the platform loop after common shutdown has drained.
    std::atomic<bool> stopped{false};
    std::atomic<uint32_t> session_end_phase{0}; // 0=none, 1=query, 2=final.
    std::atomic<neo_app_state> state{neo_app_state::created};
    std::atomic<int32_t> exit_code{0};
    std::thread::id ui_thread;
    neoastra_app_shutdown_mode_t shutdown_mode{NEOASTRA_APP_SHUTDOWN_ON_LAST_WINDOW_CLOSED};
    uint32_t dispatch_limit{65536};
    std::mutex dispatch_mutex;
    std::deque<neo_dispatch_item> dispatches;
    neo_operation_completion* pending_completions{};
    neo_operation_completion* ready_completions{};
    neo_operation_completion* ready_completions_tail{};
    std::mutex platform_mutex;
    std::mutex decisions_mutex;
    neoastra_decision_t* decisions{};
    std::mutex ui_lifetime_mutex;
    neo_ui_ref_counted* ui_objects{};
    neo_ui_ref_counted* pending_ui_destructions{};
    bool ui_shutdown_started{};
    bool ui_shutdown_complete{};
    void (*wake_ui)(neoastra_app_t*) noexcept{};
    neo_callback_slot<neoastra_event_callback_t> events;
    neo_callback_slot<neoastra_log_callback_t> logs;
    std::atomic<uint64_t> next_id{1};
    std::atomic<uint64_t> next_sequence{1};
    std::mutex windows_mutex;
    std::unordered_map<uint64_t, neoastra_window_t*> windows;
    uint64_t main_window_id{};
    // UI-thread-only: the displays that neoastra_app_get_display_count read last, the display that neoastra_app_get_display_at or
    // neoastra_window_get_display returned last, whose strings these functions hand out, and what was last reported of the displays.
    std::vector<neo_display> displays;
    neo_display display_result;
    std::string reported_displays;
    void* platform{};
    ~neoastra_app() override;

protected:
    void on_zero_references() noexcept override;
};

inline void neo_wake_app(neoastra_app_t* app) noexcept {
    if (!app) return;
    std::lock_guard lock(app->platform_mutex);
    if (app->platform && app->wake_ui && !app->stopped.load(std::memory_order_acquire)) app->wake_ui(app);
}

struct neo_ui_ref_counted : neo_ref_counted {
    neoastra_app_t* const destruction_app;
    const uint32_t ui_destruction_phase;
    neo_ui_ref_counted* ui_previous{};
    neo_ui_ref_counted* ui_next{};
    neo_ui_ref_counted* pending_ui_next{};
    bool ui_registered{};
    std::atomic<bool> ui_destroyed{false};

    explicit neo_ui_ref_counted(neoastra_app_t* app, uint32_t destruction_phase = 0);
    ~neo_ui_ref_counted() override;

    void destroy_ui_once() noexcept {
        if (!ui_destroyed.exchange(true, std::memory_order_acq_rel)) destroy_ui();
    }

    virtual void destroy_ui() noexcept = 0;

protected:
    void on_zero_references() noexcept override;
};

inline neo_ui_ref_counted::neo_ui_ref_counted(neoastra_app_t* app, uint32_t destruction_phase)
    : destruction_app(app), ui_destruction_phase(destruction_phase) {
    if (!app || !app->retain()) throw std::bad_alloc();
    try {
        std::lock_guard lock(app->ui_lifetime_mutex);
        ui_next = app->ui_objects;
        if (ui_next) ui_next->ui_previous = this;
        app->ui_objects = this;
        ui_registered = true;
    } catch (...) {
        app->release();
        throw;
    }
}

inline neo_ui_ref_counted::~neo_ui_ref_counted() {
    {
        std::lock_guard lock(destruction_app->ui_lifetime_mutex);
        if (ui_registered) {
            if (ui_previous) ui_previous->ui_next = ui_next;
            else destruction_app->ui_objects = ui_next;
            if (ui_next) ui_next->ui_previous = ui_previous;
            ui_registered = false;
        }
    }
    destruction_app->release();
}

inline void neo_ui_ref_counted::on_zero_references() noexcept {
    auto* app = destruction_app;
    if (app->ui_thread == std::this_thread::get_id()) {
        delete this;
        return;
    }

    bool queued{};
    void (*wake)(neoastra_app_t*) noexcept{};
    {
        std::lock_guard lock(app->ui_lifetime_mutex);
        if (!app->ui_shutdown_complete) {
            if (ui_registered) {
                if (ui_previous) ui_previous->ui_next = ui_next;
                else app->ui_objects = ui_next;
                if (ui_next) ui_next->ui_previous = ui_previous;
                ui_previous = nullptr;
                ui_next = nullptr;
                ui_registered = false;
            }
            pending_ui_next = app->pending_ui_destructions;
            app->pending_ui_destructions = this;
            queued = true;
            if (!app->ui_shutdown_started) wake = app->wake_ui;
        } else if (ui_registered) {
            if (ui_previous) ui_previous->ui_next = ui_next;
            else app->ui_objects = ui_next;
            if (ui_next) ui_next->ui_previous = ui_previous;
            ui_registered = false;
        }
    }

    if (queued) {
        if (wake) neo_wake_app(app);
    } else delete this;
}

struct neoastra_environment final : neo_ui_ref_counted {
    neoastra_app_t* app{};
    std::vector<neo_custom_scheme_registration> custom_schemes;
    void* platform{};
    explicit neoastra_environment(neoastra_app_t* value) : neo_ui_ref_counted(value, 3), app(value) { }
    ~neoastra_environment() override;
    void destroy_ui() noexcept override;
};

struct neoastra_profile final : neo_ui_ref_counted {
    neoastra_environment_t* environment{};
    bool ephemeral{};
    std::string name;
    void* platform{};
    explicit neoastra_profile(neoastra_environment_t* value) : neo_ui_ref_counted(value->app, 2), environment(value) { environment->retain(); }
    ~neoastra_profile() override;
    void destroy_ui() noexcept override;
};

struct neoastra_window final : neo_ui_ref_counted {
    neoastra_app_t* app{};
    neoastra_window_t* owner{};
    uint64_t id{};
    std::mutex state_mutex;
    std::string title;
    neoastra_rect_t bounds{};
    neoastra_size_t minimum_size{};
    neoastra_size_t maximum_size{};
    double scale_factor{1.0}; // Display pixels per logical unit of the display the window is on.
    neoastra_window_state_t state{NEOASTRA_WINDOW_NORMAL};
    uint32_t attributes{};
    neoastra_title_bar_t title_bar{}; // UI-thread-only requested style, height, and colors.
    neoastra_color_t background_color{255, 255, 255, 255}; // UI-thread-only; shown before and behind the content.
    std::atomic<bool> closed{false};
    bool was_registered{}; // Set before publication; preserves close policy after weak-entry removal.
    neoastra_decision_t* pending_close{}; // UI-thread-only retained decision.
    bool force_closing{}; // UI-thread-only; permits one platform close without renegotiation.
    std::vector<neoastra_view_t*> views; // UI-thread-only weak references.
    // UI-thread-only: the backend handle and the identifier of the display the window was last on, and the identifier of its
    // virtual desktop that neoastra_window_get_virtual_desktop handed out.
    uint64_t display_handle{};
    std::string display_id;
    bool display_known{};
    std::string virtual_desktop_id;
    void* platform{};
    explicit neoastra_window(neoastra_app_t* value) : neo_ui_ref_counted(value, 1), app(value) { }
    ~neoastra_window() override;
    void destroy_ui() noexcept override;

private:
    void unregister() noexcept;
    void on_zero_references() noexcept override;
};

struct neoastra_view final : neo_ui_ref_counted {
    neoastra_environment_t* environment{};
    neoastra_profile_t* profile{};
    neoastra_window_t* window{};
    neoastra_native_parent_t parent{};
    neoastra_rect_t bounds{};
    bool fill_parent{true};
    bool visible{true}; // What the host asked for; a hidden window hides the view as well, without changing this.
    neo_callback_slot<neoastra_key_chord_callback_t> key_chords;
    std::chrono::milliseconds decision_timeout{std::chrono::seconds(30)};
    std::mutex decisions_mutex;
    neoastra_decision_t* decisions{};
    std::vector<neoastra_download_t*> downloads; // UI-thread-only weak references.
    bool destroying{};
    std::string source;
    std::string title;
    uint32_t maximum_message_size{NEOASTRA_HARD_MAXIMUM_MESSAGE_SIZE};
    neoastra_bridge_policy_t bridge_policy{NEOASTRA_BRIDGE_DISABLED};
    std::vector<std::string> bridge_origins;
    // UI-thread-only: NEOASTRA_VIEW_SETTING_HISTORY_NAVIGATION is off.
    bool history_navigation_disabled{};
    neo_callback_slot<neoastra_event_callback_t> events;
    void* platform{};
    explicit neoastra_view(neoastra_environment_t* value) : neo_ui_ref_counted(value->app), environment(value) { environment->retain(); }
    ~neoastra_view() override;
    void destroy_ui() noexcept override;
};

// Whether a navigation request with these bits is refused without asking the host: an entry of the history while history
// navigation is off for the view.
inline bool neo_refuses_navigation(const neoastra_view_t* view, uint64_t flags) noexcept {
    return view->history_navigation_disabled && (flags & NEOASTRA_NAVIGATION_REQUEST_KIND_MASK) == NEOASTRA_NAVIGATION_REQUEST_KIND_BACK_FORWARD;
}
// The value of NEOASTRA_EVENT_HISTORY_CHANGED: no direction while history navigation is off for the view.
inline uint64_t neo_history_directions(const neoastra_view_t* view, bool back, bool forward) noexcept {
    return view->history_navigation_disabled ? 0u : (back ? 1u : 0u) | (forward ? 2u : 0u);
}
void neo_download_emit(neoastra_download_t* download, neoastra_event_type_t type) noexcept;
bool neo_bridge_access_allowed(const neoastra_view_t* view, std::string_view uri) noexcept;
bool neo_emit_bridge_message(neoastra_view_t* view, const std::string& message, const std::string& uri, bool main_frame) noexcept;
// Raises NEOASTRA_EVENT_SCRIPT_MESSAGE_RECEIVED for a message that the binding of a script posted in its isolated world. Only a
// message of the main frame within the maximum message size of the view is raised; the backend checks that the message comes
// through that binding of that world before it calls this.
bool neo_emit_script_message(neoastra_view_t* view, const std::string& world, const std::string& binding, const std::string& message, const std::string& uri, bool main_frame) noexcept;
// The world of an isolated script whose options name none.
inline constexpr std::string_view neo_default_script_world = "neoastra.default";
// The script that gives a WebKit content world the object of its binding: postMessage(string) through the script message
// handler of that world, and the message events that neo_script_channel_delivery dispatches for the key of its script. It runs
// before the script of the binding, in the same world, and does nothing where the world has no such handler (a popup that
// copied the scripts). A key is unique to its script, for the life of the view, and needs no escape in a JavaScript string.
std::string neo_script_channel_bootstrap(std::string_view binding, std::string_view key);
// The same for a WebKit backend whose handler tells neither the frame nor the origin of a message: the handler has its own name,
// which is the key, and each message starts with the origin of the document that posted it and a line feed, which the page
// cannot change.
std::string neo_script_channel_bootstrap_with_origin(std::string_view binding, std::string_view handler);
// The same over a global function of the world that posts a string, such as a DevTools protocol binding, whose name is the key.
// The function is removed from the world, and the channel exists only in the top-level frame.
std::string neo_script_channel_bootstrap_for_function(std::string_view binding, std::string_view function);
// The body of the function that a backend calls in the world of a binding, with the arguments "name" (the binding), "key" (that
// of the script, from its bootstrap), and "message". The object of another script under that name, which a document keeps after
// its script was removed, does not receive the message.
extern const char* const neo_script_channel_delivery;

struct neoastra_download final : neo_ui_ref_counted {
    neoastra_view_t* view{};
    uint64_t id{};
    std::atomic<neoastra_download_state_t> state{NEOASTRA_DOWNLOAD_REQUESTED};
    std::atomic<uint64_t> bytes_received{};
    std::atomic<uint64_t> total_bytes{UINT64_MAX};
    std::atomic<bool> lifecycle_released{};
    std::string source_uri;
    std::string destination_path;
    std::string failure_reason;
    bool can_pause{};
    bool event_published{};
    bool destructing{};
    void* platform{};
    neoastra_result_t (*command)(neoastra_download_t*, uint32_t) noexcept{};
    void (*platform_destroy)(neoastra_download_t*) noexcept{};

    explicit neoastra_download(neoastra_view_t* owner)
        : neo_ui_ref_counted(owner->environment->app), view(owner), id(owner->environment->app->next_id.fetch_add(1)) {
        owner->downloads.push_back(this);
    }
    ~neoastra_download() override { destructing = true; destroy_ui_once(); }
    void destroy_ui() noexcept override {
        const auto current = state.load(std::memory_order_acquire);
        if (current == NEOASTRA_DOWNLOAD_REQUESTED || current == NEOASTRA_DOWNLOAD_IN_PROGRESS) {
            state.store(NEOASTRA_DOWNLOAD_CANCELED, std::memory_order_release);
            if (command) command(this, 0);
            neo_download_emit(this, NEOASTRA_EVENT_DOWNLOAD_COMPLETED);
        }
        if (platform_destroy) platform_destroy(this);
        platform = nullptr;
        if (view) {
            auto& tracked = view->downloads;
            tracked.erase(std::remove(tracked.begin(), tracked.end(), this), tracked.end());
            view = nullptr;
        }
        if (destructing) lifecycle_released.store(true, std::memory_order_release);
        else release_lifecycle();
    }

    void release_lifecycle() noexcept {
        if (!lifecycle_released.exchange(true, std::memory_order_acq_rel)) {
            destroy_ui_once();
            release();
        }
    }
};

struct neo_event_details {
    const std::string* text2{};
    const std::string* text3{};
    uint64_t value2{};
    neoastra_rect_t bounds{};
    neoastra_download_t* download{};
};

inline void neo_configure_decision(neoastra_decision_t* decision, const neoastra_view_t* view,
                                   neoastra_decision_kind_t kind, neoastra_decision_action_t default_action) noexcept {
    decision->kind = kind;
    decision->default_action = default_action;
    decision->deadline = std::chrono::steady_clock::now() + view->decision_timeout;
    decision->completion_thread = view->environment->app->ui_thread;
    auto* mutable_view = const_cast<neoastra_view_t*>(view);
    std::lock_guard lock(mutable_view->decisions_mutex);
    if (!mutable_view->destroying) {
        decision->owner = mutable_view;
        decision->owner_next = mutable_view->decisions;
        if (decision->owner_next) decision->owner_next->owner_previous = decision;
        mutable_view->decisions = decision;
        decision->retain();
    }
}

// The second check behind the one of the host: what the system is asked to open is a web address, which is an absolute http
// or https address with a host, without credentials, and without a control or white-space character. Anything else, such as
// a file, a script, or the scheme of another application, could start a program instead of showing a page. The address is the
// one a browser engine wrote, so a host or a port that no engine writes is refused rather than interpreted.
inline bool neo_external_uri_allowed(std::string_view uri) noexcept {
    constexpr size_t maximum_length = 32768;
    if (uri.empty() || uri.size() > maximum_length) return false;
    const auto byte = [&uri](size_t index) noexcept { return index < uri.size() ? static_cast<unsigned char>(uri[index]) : 0u; };
    for (size_t index = 0; index < uri.size(); ++index) {
        const auto first = byte(index), second = byte(index + 1), third = byte(index + 2);
        if (first <= 0x20 || first == 0x7f) return false;
        // The controls, spaces, and invisible marks of Unicode, in UTF-8: U+0080 to U+00A0, U+1680, U+2000 to U+200F,
        // U+2028 to U+202F, U+205F to U+206F, and U+3000.
        if ((first == 0xc2 && second <= 0xa0) || (first == 0xe1 && second == 0x9a && third == 0x80) ||
            (first == 0xe2 && second == 0x80 && (third <= 0x8f || (third >= 0xa8 && third <= 0xaf))) ||
            (first == 0xe2 && second == 0x81 && third >= 0x9f && third <= 0xaf) || (first == 0xe3 && second == 0x80 && third == 0x80)) return false;
    }
    const auto has_prefix = [&uri](std::string_view prefix) noexcept {
        if (uri.size() < prefix.size()) return false;
        for (size_t index = 0; index < prefix.size(); ++index) {
            const auto character = uri[index];
            if ((character >= 'A' && character <= 'Z' ? static_cast<char>(character + ('a' - 'A')) : character) != prefix[index]) return false;
        }
        return true;
    };
    const size_t scheme_length = has_prefix("https://") ? 8 : has_prefix("http://") ? 7 : 0;
    if (scheme_length == 0) return false;
    const auto authority = uri.substr(scheme_length, uri.find_first_of("/?#", scheme_length) - scheme_length);
    if (authority.empty()) return false;
    // An address in brackets is an IPv6 address; any other host has none of the characters that end or escape a host.
    // A backslash ends the host for a browser and not for every other parser, and an at sign ends the credentials.
    size_t host_length = 0;
    if (authority.front() == '[') {
        host_length = authority.find(']');
        if (host_length == std::string_view::npos || host_length < 3) return false;
        if (authority.substr(1, host_length - 1).find_first_not_of("0123456789abcdefABCDEF:.") != std::string_view::npos) return false;
        ++host_length;
    } else {
        const auto colon = authority.find(':');
        host_length = colon == std::string_view::npos ? authority.size() : colon;
        if (host_length == 0 || authority.substr(0, host_length).find_first_of("@\\[]<>\"^`{|}%") != std::string_view::npos) return false;
    }
    const auto port = authority.substr(host_length);
    return port.empty() || (port.front() == ':' && port.find_first_not_of("0123456789", 1) == std::string_view::npos);
}

inline void neoastra_decision::detach_owner() noexcept {
    auto* view = owner;
    if (!view) return;
    bool detached{};
    {
        std::lock_guard lock(view->decisions_mutex);
        if (owner == view) {
            if (owner_previous) owner_previous->owner_next = owner_next;
            else view->decisions = owner_next;
            if (owner_next) owner_next->owner_previous = owner_previous;
            owner = nullptr;
            owner_previous = nullptr;
            owner_next = nullptr;
            detached = true;
        }
    }
    if (detached) release();
}

inline void neoastra_decision::attach_app(neoastra_app_t* app) noexcept {
    if (!app) return;
    std::lock_guard lock(app->decisions_mutex);
    if (app_owner.load(std::memory_order_relaxed)) return;
    completion_thread = app->ui_thread;
    retain(); // Owned by the application's intrusive decision list until terminal resolution.
    app_owner.store(app, std::memory_order_release);
    app_next = app->decisions;
    if (app_next) app_next->app_previous = this;
    app->decisions = this;
}

inline void neoastra_decision::detach_app() noexcept {
    auto* app = app_owner.load(std::memory_order_acquire);
    if (!app) return;
    bool detached{};
    {
        std::lock_guard lock(app->decisions_mutex);
        if (app_owner.load(std::memory_order_relaxed) == app) {
            if (app_previous) app_previous->app_next = app_next;
            else app->decisions = app_next;
            if (app_next) app_next->app_previous = app_previous;
            app_owner.store(nullptr, std::memory_order_release);
            app_previous = nullptr;
            app_next = nullptr;
            detached = true;
        }
    }
    if (detached) release();
}

inline void neoastra_decision::resolve(const neoastra_decision_response_t& response) noexcept {
    resolved_action.store(response.action, std::memory_order_release);
    if (response.target_view && response.target_view->retain()) resolved_target = response.target_view;
    const auto callback = completion;
    const auto context = completion_context;
    completion = nullptr;
    completion_context = nullptr;
    if (callback) callback(context, &response);
    detach_owner();
    detach_app();
}

inline void neoastra_decision::resolve(neoastra_decision_action_t action) noexcept {
    neoastra_decision_response_t response{};
    response.size = sizeof(response);
    response.version = 1;
    response.action = action;
    resolve(response);
}

inline void neoastra_decision::abandon() noexcept {
    auto current = state.load(std::memory_order_acquire);
    while (current == neo_decision_state::pending || current == neo_decision_state::deferred) {
        const auto was_deferred = current == neo_decision_state::deferred;
        if (state.compare_exchange_weak(current, neo_decision_state::abandoned, std::memory_order_acq_rel, std::memory_order_acquire)) {
            resolve(default_action);
            if (was_deferred) release();
            return;
        }
    }
}

inline bool neoastra_decision::expire() noexcept {
    if (std::chrono::steady_clock::now() < deadline) return false;
    auto current = state.load(std::memory_order_acquire);
    while (current == neo_decision_state::pending || current == neo_decision_state::deferred) {
        const auto was_deferred = current == neo_decision_state::deferred;
        if (state.compare_exchange_weak(current, neo_decision_state::timed_out, std::memory_order_acq_rel, std::memory_order_acquire)) {
            resolve(default_action);
            if (was_deferred) release();
            return true;
        }
    }
    return current == neo_decision_state::timed_out;
}

inline neoastra_decision::~neoastra_decision() {
    abandon();
    if (resolved_target) resolved_target->release();
    if (popup_context_release && popup_context) popup_context_release(popup_context);
}

inline neoastra_string_view_t neo_string_view(const std::string& text) noexcept {
    return {reinterpret_cast<const uint8_t*>(text.data()), static_cast<uint64_t>(text.size())};
}

// The bytes of a view as text, where they lie; the length of a view that the caller checked fits a size_t.
inline std::string_view neo_view_text(neoastra_string_view_t text) noexcept {
    return text.length == 0 ? std::string_view() : std::string_view(reinterpret_cast<const char*>(text.data), static_cast<size_t>(text.length));
}

inline uint64_t neo_timestamp_ns() noexcept {
    return static_cast<uint64_t>(std::chrono::duration_cast<std::chrono::nanoseconds>(std::chrono::steady_clock::now().time_since_epoch()).count());
}

bool neo_valid_utf8(neoastra_string_view_t text) noexcept;
std::string neo_string(neoastra_string_view_t text);

constexpr uint64_t neo_maximum_buffered_resource_body_size = 64ull * 1024ull * 1024ull;
constexpr uint64_t neo_maximum_resource_header_size = 1024ull * 1024ull;
constexpr uint64_t neo_maximum_resource_metadata_size = 32ull * 1024ull;

inline bool neo_resource_request_within_limits(std::string_view uri, std::string_view method,
                                               std::string_view headers, std::string_view initiating_origin = {}) noexcept {
    return uri.size() <= neo_maximum_resource_metadata_size &&
        method.size() <= neo_maximum_resource_metadata_size &&
        headers.size() <= neo_maximum_resource_header_size &&
        initiating_origin.size() <= neo_maximum_resource_metadata_size;
}

inline bool neo_absolute_resource_path(neoastra_string_view_t path) noexcept {
    if (path.length == 0 || !path.data) return false;
#if defined(_WIN32)
    if (path.length >= 3 && std::isalpha(path.data[0]) && path.data[1] == ':' && (path.data[2] == '/' || path.data[2] == '\\')) return true;
    return path.length >= 2 && (path.data[0] == '/' || path.data[0] == '\\') && (path.data[1] == '/' || path.data[1] == '\\');
#else
    return path.data[0] == '/';
#endif
}

inline bool neo_valid_resource_response_shape(const neoastra_resource_response_t& response) noexcept {
    return response.size >= sizeof(response) && response.version == 1 &&
        response.status_code >= 100 && response.status_code <= 599 &&
        response.body_kind <= NEOASTRA_RESOURCE_BODY_FILE &&
        response.reason_phrase.length <= neo_maximum_resource_metadata_size &&
        response.headers.length <= neo_maximum_resource_header_size &&
        response.mime_type.length <= neo_maximum_resource_metadata_size &&
        response.file_path.length <= neo_maximum_resource_metadata_size &&
        !(response.body_kind == NEOASTRA_RESOURCE_BODY_BYTES && response.byte_length && !response.bytes) &&
        !(response.body_kind == NEOASTRA_RESOURCE_BODY_EMPTY && (response.bytes || response.byte_length || response.file_path.length)) &&
        !(response.body_kind == NEOASTRA_RESOURCE_BODY_BYTES && response.file_path.length) &&
        !(response.body_kind == NEOASTRA_RESOURCE_BODY_FILE && (response.bytes || response.byte_length || !response.file_path.length)) &&
        (response.body_kind != NEOASTRA_RESOURCE_BODY_BYTES ||
            (response.byte_length <= neo_maximum_buffered_resource_body_size &&
             (response.content_length == UINT64_MAX || response.content_length == response.byte_length))) &&
        (response.body_kind != NEOASTRA_RESOURCE_BODY_FILE || neo_absolute_resource_path(response.file_path)) &&
        ((response.release_context != nullptr) == (response.release != nullptr));
}

inline bool neo_valid_response_header_name(std::string_view name) noexcept {
    if (name.empty()) return false;
    for (const auto character : name) {
        const auto byte = static_cast<unsigned char>(character);
        const auto alphanumeric = (byte >= 'a' && byte <= 'z') || (byte >= 'A' && byte <= 'Z') || (byte >= '0' && byte <= '9');
        if (!alphanumeric && std::string_view("!#$%&'*+-.^_`|~").find(character) == std::string_view::npos) return false;
    }
    return true;
}

inline bool neo_valid_response_headers(std::string_view headers) noexcept {
    for (size_t position = 0; position < headers.size();) {
        const auto end = headers.find('\n', position);
        auto line = headers.substr(position, end == std::string_view::npos ? headers.size() - position : end - position);
        if (!line.empty() && line.back() == '\r') line.remove_suffix(1);
        if (line.empty()) return false;
        const auto separator = line.find(':');
        if (separator == std::string_view::npos || !neo_valid_response_header_name(line.substr(0, separator))) return false;
        for (const auto character : line.substr(separator + 1)) {
            const auto byte = static_cast<unsigned char>(character);
            if (byte == 0 || byte == '\r' || (byte < 0x20 && byte != '\t') || byte == 0x7f) return false;
        }
        if (end == std::string_view::npos) break;
        position = end + 1;
    }
    return true;
}

inline bool neo_valid_single_line_text(std::string_view text) noexcept {
    return std::none_of(text.begin(), text.end(), [](char character) {
        const auto byte = static_cast<unsigned char>(character);
        return byte == 0 || byte == '\r' || byte == '\n' || (byte < 0x20 && byte != '\t') || byte == 0x7f;
    });
}

inline bool neo_valid_resource_response(const neoastra_resource_response_t& response) noexcept {
    if (!neo_valid_resource_response_shape(response) ||
        !neo_valid_utf8(response.reason_phrase) || !neo_valid_utf8(response.headers) ||
        !neo_valid_utf8(response.mime_type) || !neo_valid_utf8(response.file_path)) return false;
    const auto as_text = [](neoastra_string_view_t value) noexcept {
        return value.length == 0 ? std::string_view{} :
            std::string_view(reinterpret_cast<const char*>(value.data), static_cast<size_t>(value.length));
    };
    const auto reason = as_text(response.reason_phrase);
    const auto headers = as_text(response.headers);
    const auto mime = as_text(response.mime_type);
    return neo_valid_single_line_text(reason) && neo_valid_response_headers(headers) && neo_valid_single_line_text(mime);
}

struct neo_resource_response_release_guard final {
    neoastra_resource_response_t& response;

    void release_once() noexcept {
        const auto release = response.release;
        auto* context = response.release_context;
        response.release = nullptr;
        response.release_context = nullptr;
        if (release && context) {
            try { release(context); } catch (...) { }
        }
    }

    ~neo_resource_response_release_guard() { release_once(); }
};

neoastra_result_t neo_fail(neoastra_error_t** error, neoastra_result_t code, std::string message, int64_t native_code = 0, std::string domain = "neoastra") noexcept;
void neo_log(neoastra_app_t* app, neoastra_log_level_t level, std::string_view category, std::string_view message,
             int64_t native_code = 0, uint64_t object_id = 0) noexcept;
void neo_emit_app(neoastra_app_t* app, neoastra_event_type_t type, uint64_t object_id = 0, const std::string* text = nullptr, const std::string* uri = nullptr, uint64_t value = 0, int64_t native_code = 0, neoastra_decision_t* decision = nullptr) noexcept;
void neo_emit_view(neoastra_view_t* view, neoastra_event_type_t type, uint64_t object_id = 0, const std::string* text = nullptr, const std::string* uri = nullptr, uint64_t value = 0, int64_t native_code = 0, neoastra_decision_t* decision = nullptr) noexcept;
void neo_emit_view_detailed(neoastra_view_t* view, neoastra_event_type_t type, uint64_t object_id, const std::string* text, const std::string* uri, uint64_t value, int64_t native_code, neoastra_decision_t* decision, const neo_event_details& details) noexcept;
// NEOASTRA_EVENT_MESSAGE_RECEIVED with the message lent, not copied: the caller keeps it, unchanged, until this returns.
void neo_emit_view_message(neoastra_view_t* view, const std::string& message, const std::string& uri, uint64_t value) noexcept;
void neo_download_emit(neoastra_download_t* download, neoastra_event_type_t type) noexcept;
void neo_finish_decision_event(neoastra_app_t* app, neoastra_decision_t* decision) noexcept;
inline void neo_finish_decision_event(neoastra_view_t* view, neoastra_decision_t* decision) noexcept { neo_finish_decision_event(view->environment->app, decision); }
// Runs ready completions and queued dispatches until none is left; shutdown and the quit message use it.
void neo_drain_dispatch(neoastra_app_t* app) noexcept;
// The longest that one wake-up of the UI thread runs queued work before it returns to the platform loop.
inline constexpr std::chrono::milliseconds neo_dispatch_slice{8};
// Runs ready completions and queued dispatches in order, at least one and then until `slice` has elapsed, so that input,
// painting, and timers of the platform loop are not held behind a busy queue. Returns true when work remains: the
// platform then arms its wake-up again and returns to its loop. Once quit is requested it drains to the end as before.
bool neo_drain_dispatch_slice(neoastra_app_t* app, std::chrono::steady_clock::duration slice = neo_dispatch_slice) noexcept;
// True when completions, dispatches, or UI destructions wait for the UI thread.
bool neo_dispatch_pending(neoastra_app_t* app) noexcept;
// True when more than one completion or dispatch waits: work is queued behind the callback that runs next.
bool neo_dispatch_backlog(neoastra_app_t* app) noexcept;
#if defined(__ANDROID__)
// Answers neoastra_platform_call through the Java side of the Android backend.
neoastra_result_t neo_android_platform_call(const std::string& service, const std::string& request, neoastra_buffer_t** response, neoastra_error_t** error) noexcept;
#endif
void neo_complete_ui_shutdown(neoastra_app_t* app) noexcept;
void neo_complete_app_shutdown(neoastra_app_t* app) noexcept;
void neo_destroy_app_on_ui(neoastra_app_t* app) noexcept;
// Applies the shutdown policy of a closed window; `publish` is false for a window released to zero references.
void neo_window_closed(neoastra_window_t* window, bool publish = true) noexcept;
// Records the scale of the display a window is on. A change is reported unless the window is still being created.
void neo_window_set_scale_factor(neoastra_window_t* window, double scale_factor, bool report = true) noexcept;
void neo_window_request_close(neoastra_window_t* window, neoastra_window_close_reason_t reason,
                              bool cancellation_permitted = true) noexcept;
// Reads the displays again on the UI thread and reports NEOASTRA_EVENT_DISPLAYS_CHANGED when they differ from what was reported
// last, then the windows that are on another display than before. Backends call it when the platform says the displays changed.
void neo_app_displays_changed(neoastra_app_t* app) noexcept;
// Reports NEOASTRA_EVENT_WINDOW_DISPLAY_CHANGED when the window is on another display than before. Unless forced, it reads the
// displays only when the backend handle of the display of the window changed, so that a backend can call it on every move.
void neo_window_display_changed(neoastra_window_t* window, bool force = false, bool report = true) noexcept;

bool neo_platform_initialize(neoastra_app_t* app, neoastra_error_t** error) noexcept;
void neo_platform_shutdown(neoastra_app_t* app) noexcept;
bool neo_platform_schedule_app_destruction(neoastra_app_t* app) noexcept;
int32_t neo_platform_run(neoastra_app_t* app) noexcept;
void neo_platform_quit(neoastra_app_t* app) noexcept;
void neo_platform_wake(neoastra_app_t* app) noexcept;
bool neo_platform_schedule_decision_timeout(neoastra_app_t* app, neoastra_decision_t* decision) noexcept;
inline bool neo_platform_schedule_decision_timeout(neoastra_view_t* view, neoastra_decision_t* decision) noexcept { return neo_platform_schedule_decision_timeout(view->environment->app, decision); }
bool neo_platform_window_create(neoastra_window_t* window, const neoastra_window_options_t* options, neoastra_error_t** error) noexcept;
void neo_platform_window_destroy(neoastra_window_t* window) noexcept;
neoastra_result_t neo_platform_window_show(neoastra_window_t* window, bool visible) noexcept;
neoastra_result_t neo_platform_window_activate(neoastra_window_t* window) noexcept;
neoastra_result_t neo_platform_window_force_close(neoastra_window_t* window) noexcept;
neoastra_result_t neo_platform_window_set_title(neoastra_window_t* window) noexcept;
neoastra_result_t neo_platform_window_set_bounds(neoastra_window_t* window) noexcept;
neoastra_result_t neo_platform_window_set_size_constraints(neoastra_window_t* window) noexcept;
// Replaces the bounds, which the value holds, with the rectangle that the window shows on screen.
neoastra_result_t neo_platform_window_get_frame(neoastra_window_t* window, neoastra_rect_t* value) noexcept;
neoastra_result_t neo_platform_window_set_state(neoastra_window_t* window) noexcept;
neoastra_result_t neo_platform_window_set_attribute(neoastra_window_t* window, neoastra_window_attribute_t attribute, bool enabled) noexcept;
neoastra_result_t neo_platform_window_begin_drag(neoastra_window_t* window) noexcept;
neoastra_result_t neo_platform_window_begin_resize(neoastra_window_t* window, neoastra_window_resize_edge_t edge) noexcept;
// Applies window->title_bar; the caller restores the previous value on failure.
neoastra_result_t neo_platform_window_set_title_bar(neoastra_window_t* window) noexcept;
neoastra_result_t neo_platform_window_set_background_color(neoastra_window_t* window) noexcept;
// Fills the effective height and native-control insets; style and colors are already populated.
neoastra_result_t neo_platform_window_get_title_bar(neoastra_window_t* window, neoastra_title_bar_t* value) noexcept;
neoastra_result_t neo_platform_window_get_handle(neoastra_window_t* window, neoastra_native_handle_kind_t kind, neoastra_native_handle_t* handle) noexcept;
// Replaces the displays with those of the platform, in the units of the bounds of a window. Called on the UI thread.
void neo_platform_get_displays(neoastra_app_t* app, std::vector<neo_display>& displays) noexcept;
// The handle of the display that the platform says holds most of the window, or 0 when it does not tell.
uint64_t neo_platform_window_display_handle(neoastra_window_t* window) noexcept;
// Sets the support and the details (a static string) of a window capability.
void neo_platform_window_capability(neoastra_app_t* app, neoastra_window_capability_t capability, neoastra_capability_info_t* info) noexcept;
// Sets NEOASTRA_VIRTUAL_DESKTOP_* flags and the identifier of the desktop of the window.
neoastra_result_t neo_platform_window_get_virtual_desktop(neoastra_window_t* window, uint32_t* flags, std::string* id) noexcept;
neoastra_result_t neo_platform_window_move_to_virtual_desktop(neoastra_window_t* window, const std::string& id) noexcept;
// Sets the identifier of the front-most window of the application at the point, or 0. NEOASTRA_ERROR_NOT_SUPPORTED where unknown.
neoastra_result_t neo_platform_window_at(neoastra_app_t* app, neoastra_point_t point, const neoastra_window_t* excluded, uint64_t* id) noexcept;
// Converts between CSS pixels of the view and the coordinates of window bounds; `to_screen` tells the direction.
neoastra_result_t neo_platform_view_convert_point(neoastra_view_t* view, bool to_screen, double x, double y, double* out_x, double* out_y) noexcept;

using neo_platform_created_callback_t = void (*)(void* context, neoastra_error_t* error) noexcept;
bool neo_platform_environment_create_async(neoastra_environment_t* environment, const neoastra_environment_options_t* options, neo_platform_created_callback_t callback, void* context, neoastra_error_t** error) noexcept;
void neo_platform_environment_destroy(neoastra_environment_t* environment) noexcept;
// On success, call back once from any thread, transferring any error. The operation is borrowed until then
// for cancellation checks. On start failure do not call back. A worker-backed store can supply a release action
// for its reservation: common runs it before UI delivery, or when the late worker finishes after shutdown.
neoastra_result_t neo_platform_delete_user_data_root(neoastra_app_t* app, const std::string& root, neo_platform_created_callback_t callback, void* context, neoastra_operation_t* operation, std::function<void()>& release_root, neoastra_error_t** error) noexcept;
bool neo_platform_profile_create(neoastra_profile_t* profile, neoastra_error_t** error) noexcept;
void neo_platform_profile_destroy(neoastra_profile_t* profile) noexcept;
neoastra_result_t neo_platform_profile_get_cookies(neoastra_profile_t* profile, const std::string& uri, neoastra_buffer_callback_t callback, void* context, neoastra_operation_t* operation, neoastra_error_t** error) noexcept;
neoastra_result_t neo_platform_profile_set_cookie(neoastra_profile_t* profile, const neoastra_cookie_t* cookie, neoastra_completion_callback_t callback, void* context, neoastra_operation_t* operation, neoastra_error_t** error) noexcept;
neoastra_result_t neo_platform_profile_delete_cookie(neoastra_profile_t* profile, const neoastra_cookie_t* cookie, neoastra_completion_callback_t callback, void* context, neoastra_operation_t* operation, neoastra_error_t** error) noexcept;
neoastra_result_t neo_platform_profile_clear_data(neoastra_profile_t* profile, neoastra_data_kind_t kinds, int64_t start_unix_ms, int64_t end_unix_ms, neoastra_completion_callback_t callback, void* context, neoastra_operation_t* operation, neoastra_error_t** error) noexcept;
bool neo_platform_view_create_async(neoastra_view_t* view, const neoastra_view_options_t* options, neo_platform_created_callback_t callback, void* context, neoastra_error_t** error) noexcept;
void neo_platform_view_destroy(neoastra_view_t* view) noexcept;
neoastra_result_t neo_platform_view_set_bounds(neoastra_view_t* view) noexcept;
neoastra_result_t neo_platform_view_set_visible(neoastra_view_t* view) noexcept;
neoastra_result_t neo_platform_view_focus(neoastra_view_t* view) noexcept;
// How many units of its parent one CSS pixel of the view is, with its zoom.
neoastra_result_t neo_platform_view_css_scale(const neoastra_view_t* view, double* scale) noexcept;
// Moves the native view to view->window, already set, from the previous window, keeping its page.
neoastra_result_t neo_platform_view_set_window(neoastra_view_t* view, neoastra_window_t* previous) noexcept;
// The portable name of a key that types a character: A, 7, Comma. Empty for any other character.
std::string neo_key_name_for_character(uint32_t character);
// Offers a key press to the host before the page. Only a press with Ctrl, Alt or Meta, or of a function key, is a chord.
// Returns whether the host keeps it from the page. The host may release the view from the callback.
bool neo_view_key_chord(neoastra_view_t* view, bool control, bool alt, bool shift, bool meta, const std::string& key) noexcept;
// The first other view of the window of a view that the host shows, which takes the keyboard when that view is hidden.
inline neoastra_view_t* neo_visible_sibling(const neoastra_view_t* view) noexcept {
    if (!view->window) return nullptr;
    for (auto* sibling : view->window->views) if (sibling != view && sibling->visible && sibling->platform) return sibling;
    return nullptr;
}
// The next view of the window in drawing order that the backend has in place, which a view being added goes below. The views of
// a window are in the order that they are drawn: those that fill it first, those on explicit bounds above them.
template<typename TInPlace> neoastra_view_t* neo_view_above(const neoastra_view_t* view, TInPlace&& in_place) noexcept {
    if (!view->window) return nullptr;
    const auto& views = view->window->views;
    auto next = std::find(views.begin(), views.end(), view);
    if (next == views.end()) return nullptr;
    while (++next != views.end()) if ((*next)->platform && in_place(*next)) return *next;
    return nullptr;
}
neoastra_result_t neo_platform_view_navigate(neoastra_view_t* view, const std::string& uri, neoastra_error_t** error) noexcept;
neoastra_result_t neo_platform_view_navigate_request(neoastra_view_t* view, const std::string& uri, const std::string& method, const std::string& headers, const uint8_t* body, uint64_t body_length, neoastra_error_t** error) noexcept;
neoastra_result_t neo_platform_view_load_html(neoastra_view_t* view, const std::string& html, const std::string& base_uri, neoastra_error_t** error) noexcept;
neoastra_result_t neo_platform_view_command(neoastra_view_t* view, uint32_t command) noexcept;
neoastra_result_t neo_platform_view_evaluate(neoastra_view_t* view, const std::string& script, neoastra_string_callback_t callback, void* context, neoastra_operation_t* operation, neoastra_error_t** error) noexcept;
neoastra_result_t neo_platform_view_add_script(neoastra_view_t* view, const std::string& script, const neoastra_script_options_t* options, neoastra_string_callback_t callback, void* context, neoastra_operation_t* operation, neoastra_error_t** error) noexcept;
neoastra_result_t neo_platform_view_remove_script(neoastra_view_t* view, const std::string& identifier) noexcept;
// Delivers a message to the binding of a script; the caller checked the view, the thread, and the size of the message.
neoastra_result_t neo_platform_view_post_script_message(neoastra_view_t* view, const std::string& identifier, const std::string& message, neoastra_error_t** error) noexcept;
// Whether the backend has isolated worlds with bindings that only they reach: Android asks the WebView of the device.
bool neo_platform_script_worlds_supported() noexcept;
neoastra_result_t neo_platform_view_post_message(neoastra_view_t* view, const std::string& message, bool json, neoastra_error_t** error) noexcept;
// Posts the messages in order, which the caller validated, and counts in *posted (when not null) those it posted.
neoastra_result_t neo_platform_view_post_messages(neoastra_view_t* view, const neoastra_string_view_t* messages, uint32_t count, bool json, uint32_t* posted, neoastra_error_t** error) noexcept;
neoastra_result_t neo_platform_view_get_zoom_factor(const neoastra_view_t* view, double* factor) noexcept;
neoastra_result_t neo_platform_view_set_zoom_factor(neoastra_view_t* view, double factor) noexcept;
// Enabling a feature the engine does not have reports NEOASTRA_ERROR_NOT_SUPPORTED; disabling one succeeds.
neoastra_result_t neo_platform_view_set_setting(neoastra_view_t* view, neoastra_view_setting_t setting, bool enabled) noexcept;
neoastra_result_t neo_platform_view_open_devtools(neoastra_view_t* view) noexcept;
neoastra_result_t neo_platform_view_move_pointer(neoastra_view_t* view, double x, double y) noexcept;
// Asks the system to open a web address in its default browser. Returns whether the system took it, and what it reported when it did not.
bool neo_platform_open_external(const std::string& uri, int64_t* native_code) noexcept;
// The options are already validated. A region without area means the whole viewport, and it is ignored for a full-page capture.
neoastra_result_t neo_platform_view_capture(neoastra_view_t* view, const neoastra_capture_options_t& options, neoastra_buffer_callback_t callback, void* context, neoastra_operation_t* operation, neoastra_error_t** error) noexcept;
neoastra_result_t neo_platform_view_get_handle(neoastra_view_t* view, neoastra_native_handle_kind_t kind, neoastra_native_handle_t* handle) noexcept;
