// iOS backend: UIKit and WKWebView.
//
// UIKit owns the application and its run loop, so an iOS application attaches to the loop that is already running
// (neoastra_app_attach) instead of running one. The backend implements the application level (creation, dispatch to the
// main queue, decision timeouts, teardown), windows, and the browser: an environment, a profile, and a view that WKWebView
// draws inside a UIView of the application or of a window. A window is a UIWindow of the active window scene, which fills
// the scene: its title is the title of the scene, and it cannot be moved, resized, or minimized. Popups, downloads,
// dialogs, permissions, and cookies answer NEOASTRA_ERROR_NOT_SUPPORTED until their implementation follows, and the
// capability report says so.
#include "../common/native_internal.hpp"

#import <CommonCrypto/CommonDigest.h>
#import <objc/runtime.h>

// Module imports make the object file name the frameworks it uses, which the linker of an application honors.
@import Foundation;
@import UIKit;
@import WebKit;

#include <algorithm>
#include <chrono>
#include <filesystem>
#include <memory>
#include <new>
#include <string>
#include <system_error>
#include <unordered_map>
#include <unordered_set>
#include <vector>

@interface NeoURLSchemeHandler : NSObject <WKURLSchemeHandler>
@property(nonatomic, assign) neoastra_environment_t* nativeEnvironment;
@property(nonatomic, assign) const neo_custom_scheme_registration* registration;
@end

@interface NeoAstraDelegate : NSObject <WKNavigationDelegate, WKUIDelegate, WKScriptMessageHandler>
@property(nonatomic, assign) neoastra_view_t* nativeView;
@end

// The script message handler of a binding, in the content world of its script only: the page and the other worlds do not see it.
@interface NeoAstraScriptChannel : NSObject <WKScriptMessageHandler> {
@public
    std::string worldName;
    std::string bindingName;
}
@property(nonatomic, assign) neoastra_view_t* nativeView;
@property(nonatomic, strong) WKContentWorld* world;
@property(nonatomic, copy) NSString* binding;
@end

// The web view of a view, which remembers when the user last touched it: WKNavigationAction tells no user gesture on iOS, so a
// link that activates right after a touch is the one the user tapped. It only notes the hit test of a touch: a gesture
// recognizer of its own would take part in the gestures of WebKit, which waits for every recognizer of the view.
@interface NeoAstraTouchWebView : WKWebView
@property(nonatomic, readonly) NSTimeInterval lastTouch;
@end

// The root view controller of a window, which reports the size of the scene as the bounds of the window.
@interface NeoAstraWindowController : UIViewController
@property(nonatomic, assign) neoastra_window_t* nativeWindow;
@end

namespace {
// `wake_pending` is true, under the platform mutex, while a drain block waits on the main queue: that one block stands for all queued work.
struct uikit_app { bool wake_pending{}; };
// `root_store` is the identifier of the store of the user-data root that the environment uses, empty when it uses none.
struct uikit_environment { WKWebsiteDataStore* data_store; std::string root_store; };
struct uikit_profile { WKWebsiteDataStore* data_store; };
struct uikit_view {
    WKWebView* webview;
    NeoAstraDelegate* delegate;
    NSMutableArray<NeoURLSchemeHandler*>* scheme_handlers;
    std::unordered_map<std::string, WKUserScript*> scripts;
    // The bindings of the scripts that have one, by the identifier of the script.
    std::unordered_map<std::string, NeoAstraScriptChannel*> channels;
    uint64_t history{};
    ~uikit_view() {
        if (delegate) delegate.nativeView = nullptr;
        for (auto& entry : channels) entry.second.nativeView = nullptr;
    }
};
struct uikit_window {
    UIWindow* window;
    NeoAstraWindowController* controller;
    id disconnect_observer;
    ~uikit_window() {
        if (controller) controller.nativeWindow = nullptr;
        if (disconnect_observer) [NSNotificationCenter.defaultCenter removeObserver:disconnect_observer];
    }
};

constexpr const char* uikit_domain = "uikit";
constexpr const char* webkit_domain = "wkwebview";

neoastra_result_t unsupported(neoastra_error_t** error, const char* what) noexcept {
    return neo_fail(error, NEOASTRA_ERROR_NOT_SUPPORTED, std::string(what) + " is not implemented by the iOS backend yet", 0, uikit_domain);
}

NSString* ns_string(const std::string& value) {
    NSString* text = [[NSString alloc] initWithBytes:value.data() length:value.size() encoding:NSUTF8StringEncoding];
    return text ? text : @"";
}
std::string utf8(NSString* value) {
    if (!value) return {};
    const char* text = value.UTF8String;
    return text ? text : "";
}

std::string request_headers(NSURLRequest* request) {
    std::string result;
    for (NSString* name in request.allHTTPHeaderFields) {
        result += utf8(name);
        result += ": ";
        result += utf8(request.allHTTPHeaderFields[name]);
        result += "\r\n";
    }
    return result;
}

// The origin of a URL as WebKit reports it for a frame, with the default port left out.
std::string url_origin(NSURL* url) {
    if (!url) return {};
    NSString* scheme = url.scheme.lowercaseString;
    NSString* host = url.host.lowercaseString;
    if (!scheme.length || !host.length) return utf8(url.absoluteString);
    NSNumber* port = url.port;
    const bool default_port = port && (([scheme isEqualToString:@"http"] && port.integerValue == 80) || ([scheme isEqualToString:@"https"] && port.integerValue == 443));
    if ([host containsString:@":"] && ![host hasPrefix:@"["]) host = [NSString stringWithFormat:@"[%@]", host];
    NSString* value = port && !default_port ? [NSString stringWithFormat:@"%@://%@:%@", scheme, host, port] : [NSString stringWithFormat:@"%@://%@", scheme, host];
    return utf8(value);
}

NSMutableDictionary<NSString*, NSString*>* response_headers(const neoastra_resource_response_t& response) {
    NSMutableDictionary<NSString*, NSString*>* result = [NSMutableDictionary dictionary];
    NSString* raw = ns_string(neo_string(response.headers));
    for (NSString* line in [raw componentsSeparatedByCharactersInSet:[NSCharacterSet newlineCharacterSet]]) {
        NSRange separator = [line rangeOfString:@":"];
        if (separator.location == NSNotFound || separator.location == 0) continue;
        NSString* name = [[line substringToIndex:separator.location] stringByTrimmingCharactersInSet:[NSCharacterSet whitespaceCharacterSet]];
        NSString* value = [[line substringFromIndex:separator.location + 1] stringByTrimmingCharactersInSet:[NSCharacterSet whitespaceCharacterSet]];
        if (name.length) result[name] = value;
    }
    return result;
}

bool contains_header(NSDictionary<NSString*, NSString*>* headers, NSString* name) {
    for (NSString* candidate in headers) if ([candidate caseInsensitiveCompare:name] == NSOrderedSame) return true;
    return false;
}

struct resource_response_guard {
    neoastra_resource_response_t& response;
    void release() noexcept {
        if (response.release && response.release_context) {
            try { response.release(response.release_context); } catch (...) { }
            response.release = nullptr;
            response.release_context = nullptr;
        }
    }
    ~resource_response_guard() { release(); }
};

void fail_scheme_task(id<WKURLSchemeTask> task, NSInteger code, NSString* message) noexcept {
    @try {
        NSError* error = [NSError errorWithDomain:@"NeoAstra.WKURLSchemeHandler" code:code userInfo:@{NSLocalizedDescriptionKey: message ? message : @"Custom-scheme request failed."}];
        [task didFailWithError:error];
    } @catch (NSException*) { }
}

// The public interface of WKNavigationAction has no user-gesture flag on iOS and no mouse button either, and a script that
// calls click() on a link activates it as well as a tap. An activated link is therefore user-initiated only when the user
// touched the view within the second before; a link that a script clicks later, or a key that activates one, is not.
constexpr NSTimeInterval link_tap_window = 1.0;
uint64_t link_activation(neoastra_view_t* view, WKNavigationAction* action, uint64_t user_initiated) {
    const bool activated = action.navigationType == WKNavigationTypeLinkActivated;
    auto* state = static_cast<uikit_view*>(view->platform);
    auto* webview = state && [state->webview isKindOfClass:[NeoAstraTouchWebView class]] ? (NeoAstraTouchWebView*)state->webview : nil;
    const NSTimeInterval touch = webview ? webview.lastTouch : 0;
    const bool tapped = touch > 0 && NSProcessInfo.processInfo.systemUptime - touch <= link_tap_window;
    return NEOASTRA_REQUEST_LINK_ACTIVATION_REPORTED | (activated ? NEOASTRA_REQUEST_LINK_ACTIVATED | (tapped ? user_initiated : 0) : 0);
}
// WKWebView names the reload and the history navigation of a submitted form with one type, which does not tell the kind.
uint64_t navigation_kind(WKNavigationAction* action) {
    switch (action.navigationType) {
        case WKNavigationTypeBackForward: return NEOASTRA_NAVIGATION_REQUEST_KIND_BACK_FORWARD;
        case WKNavigationTypeReload: return NEOASTRA_NAVIGATION_REQUEST_KIND_RELOAD;
        case WKNavigationTypeFormResubmitted: return NEOASTRA_NAVIGATION_REQUEST_KIND_UNKNOWN;
        default: return NEOASTRA_NAVIGATION_REQUEST_KIND_NEW_DOCUMENT;
    }
}

struct new_window_context { neoastra_view_t* view{}; std::string uri; };
// The backend creates no popup view: an allowed new window loads in the view that asked for it.
void new_window_decided(void* pointer, const neoastra_decision_response_t* response) noexcept {
    @autoreleasepool {
        std::unique_ptr<new_window_context> context(static_cast<new_window_context*>(pointer));
        if (response->action != NEOASTRA_DECISION_ALLOW || response->target_view) return;
        auto* state = static_cast<uikit_view*>(context->view->platform);
        NSURL* url = [NSURL URLWithString:ns_string(context->uri)];
        if (state && state->webview && url) [state->webview loadRequest:[NSURLRequest requestWithURL:url]];
    }
}

// WKWebView has no JavaScript dialogs of its own: the host answers alert, confirm, and prompt, and without a handler an alert
// is accepted and the others are canceled.
struct dialog_context { void (^completion)(BOOL, NSString*); };
void dialog_decided(void* pointer, const neoastra_decision_response_t* response) noexcept {
    @autoreleasepool {
        std::unique_ptr<dialog_context> context(static_cast<dialog_context*>(pointer));
        try {
            NSString* text = response->text.length ? ns_string(neo_string(response->text)) : nil;
            context->completion(response->action == NEOASTRA_DECISION_ALLOW, text);
        } catch (...) { context->completion(NO, nil); }
    }
}
void request_dialog(neoastra_view_t* view, neoastra_script_dialog_kind_t kind, NSString* message, NSString* initial, WKFrameInfo* frame, neoastra_decision_action_t fallback, void (^completion)(BOOL, NSString*)) {
    std::string text = utf8(message), value = utf8(initial), origin = url_origin(frame.request.URL);
    auto* decision = new neoastra_decision;
    neo_configure_decision(decision, view, NEOASTRA_DECISION_SCRIPT_DIALOG, fallback);
    decision->completion = dialog_decided;
    decision->completion_context = new dialog_context{[completion copy]};
    neo_event_details details{};
    if (kind == NEOASTRA_SCRIPT_DIALOG_PROMPT) details.text2 = &value;
    neo_emit_view_detailed(view, NEOASTRA_EVENT_SCRIPT_DIALOG_REQUESTED, 0, &text, &origin, kind, 0, decision, details);
    neo_finish_decision_event(view, decision);
    decision->release();
}

// A request for a microphone and a camera at once asks the host for each; the last answer settles it. The default answer
// lets WebKit ask the user itself.
struct permission_context { void (^handler)(WKPermissionDecision); int pending{1}; WKPermissionDecision outcome{WKPermissionDecisionGrant}; };
void permission_decided(void* pointer, const neoastra_decision_response_t* response) noexcept {
    auto* context = static_cast<permission_context*>(pointer);
    if (response->action == NEOASTRA_DECISION_DEFAULT) { if (context->outcome == WKPermissionDecisionGrant) context->outcome = WKPermissionDecisionPrompt; }
    else if (response->action != NEOASTRA_DECISION_ALLOW) context->outcome = WKPermissionDecisionDeny;
    if (--context->pending > 0) return;
    context->handler(context->outcome);
    delete context;
}

struct navigation_context { void (^handler)(WKNavigationActionPolicy); std::string uri; };
void navigation_decided(void* pointer, const neoastra_decision_response_t* response) noexcept {
    @autoreleasepool {
        std::unique_ptr<navigation_context> context(static_cast<navigation_context*>(pointer));
        const bool allowed = response->action == NEOASTRA_DECISION_ALLOW || response->action == NEOASTRA_DECISION_DEFAULT;
        context->handler(allowed ? WKNavigationActionPolicyAllow : WKNavigationActionPolicyCancel);
    }
}

// WebKit changes canGoBack and canGoForward together and notifies once for each, so the repeated pair is not reported twice.
void report_history(neoastra_view_t* view, WKWebView* webview) {
    auto* state = static_cast<uikit_view*>(view->platform);
    if (!state) return;
    const uint64_t history = neo_history_directions(view, webview.canGoBack, webview.canGoForward);
    if (state->history == history) return;
    state->history = history;
    neo_emit_view(view, NEOASTRA_EVENT_HISTORY_CHANGED, 0, nullptr, nullptr, history);
}

// WebKit selects a persistent store by identifier and keeps it in its own container, not in a directory the application chooses.
// The identifier is the SHA-256 name-based UUID (RFC 9562, version 8) of the root, as on macOS, so that one root names one store.
// A root is resolved once, the same way as on macOS, and its identifier is derived from the resolved path.
std::filesystem::path user_data_root_path(const std::string& user_data_root) {
    std::error_code failure;
    auto path = std::filesystem::weakly_canonical(std::filesystem::path(user_data_root), failure);
    if (failure) path = std::filesystem::path(user_data_root).lexically_normal();
    if (path.has_relative_path() && !path.has_filename()) path = path.parent_path();
    return path;
}
NSUUID* data_store_identifier(const std::filesystem::path& path) {
    const auto name = path.string();
    static constexpr char scope[] = "neoastra:user-data-root:";
    unsigned char digest[CC_SHA256_DIGEST_LENGTH];
    CC_SHA256_CTX hash;
    CC_SHA256_Init(&hash);
    CC_SHA256_Update(&hash, scope, sizeof(scope) - 1);
    CC_SHA256_Update(&hash, name.data(), static_cast<CC_LONG>(name.size()));
    CC_SHA256_Final(digest, &hash);
    digest[6] = (digest[6] & 0x0f) | 0x80;
    digest[8] = (digest[8] & 0x3f) | 0x80;
    return [[NSUUID alloc] initWithUUIDBytes:digest];
}
// Without a root the environment keeps the default store, which is also where data stored before roots were honored remains.
// The identifier is the store of the root, resolved once by the caller; it is nil before iOS 17, where roots share the default store.
WKWebsiteDataStore* persistent_data_store(neoastra_app_t* app, const std::string& user_data_root, NSUUID* identifier) {
    if (user_data_root.empty()) return [WKWebsiteDataStore defaultDataStore];
    if (@available(iOS 17.0, *)) return [WKWebsiteDataStore dataStoreForIdentifier:identifier];
    neo_log(app, NEOASTRA_LOG_WARNING, "environment", "WKWebView cannot give a user-data root its own store before iOS 17; the default store is shared");
    return [WKWebsiteDataStore defaultDataStore];
}
// The stores of user-data roots that live environments use, with how many use each, and the stores being deleted, by identifier.
// Both are used on the UI thread only and never destroyed: an environment can be released while the process exits.
std::unordered_map<std::string, size_t>& root_stores_in_use() { static auto* stores = new std::unordered_map<std::string, size_t>; return *stores; }
std::unordered_set<std::string>& root_stores_being_deleted() { static auto* stores = new std::unordered_set<std::string>; return *stores; }
// The operation is borrowed: the caller owns it and reads its cancellation here, and it is never completed or released by this file.
struct root_store_removal { NSUUID* identifier; std::string key; neo_platform_created_callback_t callback; void* context; neoastra_operation_t* operation; int attempts{50}; };
// Ends a removal once: its reservation goes first, so that the callback can start an environment or a deletion on the root. The
// callback takes the error, which is owned, or nullptr; a cancellation recorded on the operation is reported by the caller.
void finish_root_store_removal(root_store_removal* removal, neoastra_error_t* native_error) noexcept {
    root_stores_being_deleted().erase(removal->key);
    removal->callback(removal->context, native_error);
    delete removal;
}
// The store that clearing used is released, and its session closed, a moment after the clearing completes: until then WebKit
// answers that the store is in use or that it could not delete its files. The removal is tried again every 100 ms for 5 seconds.
// A cancellation recorded before a try stops the removal there, with no error.
void remove_root_store(root_store_removal* removal) noexcept API_AVAILABLE(ios(17.0)) {
    dispatch_after(dispatch_time(DISPATCH_TIME_NOW, 100 * NSEC_PER_MSEC), dispatch_get_main_queue(), ^{
        @autoreleasepool {
            if (removal->operation->state.load(std::memory_order_acquire) != neo_operation_state::pending) {
                finish_root_store_removal(removal, nullptr);
                return;
            }
            [WKWebsiteDataStore removeDataStoreForIdentifier:removal->identifier completionHandler:^(NSError* failure) {
                @autoreleasepool {
                    if (failure && --removal->attempts > 0) { remove_root_store(removal); return; }
                    neoastra_error_t* native_error = nullptr;
                    if (failure) neo_fail(&native_error, NEOASTRA_ERROR_NATIVE_FAILURE, "WebKit could not remove the store of the user-data root: " + utf8(failure.localizedDescription), failure.code, webkit_domain);
                    finish_root_store_removal(removal, native_error);
                }
            }];
        }
    });
}

UIView* view_parent(neoastra_view_t* view) {
    if (view->window) {
        auto* state = static_cast<uikit_window*>(view->window->platform);
        return state && state->window ? state->controller.view : nil;
    }
    return view->parent.kind == NEOASTRA_NATIVE_PARENT_UIKIT_UIVIEW ? (__bridge UIView*)view->parent.handle : nil;
}

// Puts the web view at its place among the views of its window; a hidden view is out of the window and is skipped.
void add_in_drawing_order(neoastra_view_t* view, WKWebView* webview, UIView* parent) {
    if (auto* above = neo_view_above(view, [&](neoastra_view_t* other) { return static_cast<uikit_view*>(other->platform)->webview.superview == parent; }))
        [parent insertSubview:webview belowSubview:static_cast<uikit_view*>(above->platform)->webview];
    else [parent addSubview:webview];
}

// The scene in the foreground takes a new window; while an application starts, its scene is still inactive.
UIWindowScene* active_window_scene() {
    UIWindowScene* fallback = nil;
    for (UIScene* scene in UIApplication.sharedApplication.connectedScenes) {
        if (![scene isKindOfClass:UIWindowScene.class]) continue;
        if (scene.activationState == UISceneActivationStateForegroundActive) return (UIWindowScene*)scene;
        if (!fallback || scene.activationState == UISceneActivationStateForegroundInactive) fallback = (UIWindowScene*)scene;
    }
    return fallback;
}
UIColor* ui_color(neoastra_color_t color) {
    return [UIColor colorWithRed:color.red / 255.0 green:color.green / 255.0 blue:color.blue / 255.0 alpha:color.alpha / 255.0];
}
// A window fills its scene, so its bounds are the size of the scene in points, at the origin.
void sync_window_bounds(neoastra_window_t* value, UIWindow* window, bool report) {
    if (!window) return;
    const CGSize size = window.bounds.size;
    const neoastra_rect_t bounds{0, 0, (int32_t)lround(size.width), (int32_t)lround(size.height)};
    bool changed{};
    {
        std::lock_guard lock(value->state_mutex);
        changed = value->bounds.x != bounds.x || value->bounds.y != bounds.y || value->bounds.width != bounds.width || value->bounds.height != bounds.height;
        value->bounds = bounds;
    }
    if (changed && report) neo_emit_app(value->app, NEOASTRA_EVENT_WINDOW_RESIZED, value->id);
    neo_window_set_scale_factor(value, window.traitCollection.displayScale > 0 ? window.traitCollection.displayScale : 1.0, report);
}
// A window ends with its scene, or when NeoAstra closes it; either way it leaves the screen once and is reported closed.
void close_window(neoastra_window_t* value) {
    auto* state = static_cast<uikit_window*>(value->platform);
    if (state && state->window) {
        state->window.hidden = YES;
        state->window = nil;
    }
    value->force_closing = false;
    neo_window_closed(value);
}
CGRect view_frame(neoastra_view_t* view, UIView* parent) {
    if (view->fill_parent) return parent.bounds;
    return CGRectMake(view->bounds.x, view->bounds.y, std::max(view->bounds.width, 1), std::max(view->bounds.height, 1));
}

// The keyboard behaves like the one of a native application when the Info.plist of the application asks for it (the MSBuild
// properties NeoAstraIOSHideFormAccessoryBar, NeoAstraIOSKeyboardWithoutUserAction, and NeoAstraIOSKeyboardOverlay merge the
// keys). WebKit has no public switch for any of the three, so they reach into WKContentView, the view that WKWebView puts in
// its scroll view, the way the keyboard plugins of Cordova and Capacitor do; when WebKit changes, a switch does nothing.
NSString* const hide_form_accessory_bar_key = @"com.neoastra.webview.hideFormAccessoryBar";
NSString* const keyboard_without_user_action_key = @"com.neoastra.webview.keyboardWithoutUserAction";
NSString* const keyboard_overlay_key = @"com.neoastra.webview.keyboardOverlay";

bool info_flag(NSString* key) {
    id value = [NSBundle.mainBundle objectForInfoDictionaryKey:key];
    return [value respondsToSelector:@selector(boolValue)] && [value boolValue];
}

// The bar with the previous, next, and done buttons above the keyboard is the input accessory view of WKContentView: the
// content view of this web view becomes an instance of a subclass that has none.
void hide_form_accessory_bar(WKWebView* webview) {
    UIView* content = nil;
    for (UIView* subview in webview.scrollView.subviews)
        if ([NSStringFromClass(subview.class) hasPrefix:@"WKContent"]) { content = subview; break; }
    if (!content) return;
    NSString* name = [NSStringFromClass(content.class) stringByAppendingString:@"_NeoAstraNoFormAccessoryBar"];
    Class subclass = NSClassFromString(name);
    if (!subclass) {
        subclass = objc_allocateClassPair(content.class, name.UTF8String, 0);
        if (!subclass) return;
        class_addMethod(subclass, @selector(inputAccessoryView), imp_implementationWithBlock(^id(id) { return nil; }), "@@:");
        objc_registerClassPair(subclass);
    }
    object_setClass(content, subclass);
}

// WebKit opens the keyboard for focus() only while the user interacts with the page (keyboardDisplayRequiresUserAction of
// UIWebView, which WKWebView does not offer): the content view hears of every focused element as if the user had tapped it.
// This changes WKContentView for the whole process, once.
void allow_keyboard_without_user_action() {
    static dispatch_once_t once;
    dispatch_once(&once, ^{
        Class content = NSClassFromString(@"WKContentView");
        SEL selector = sel_getUid("_elementDidFocus:userIsInteracting:blurPreviousNode:activityStateChanges:userObject:");
        Method method = content ? class_getInstanceMethod(content, selector) : nullptr;
        if (!method) return;
        // The activity state changes are an option set, passed on whole in its register.
        using element_did_focus = void (*)(id, SEL, void*, BOOL, BOOL, uintptr_t, id);
        auto original = reinterpret_cast<element_did_focus>(method_getImplementation(method));
        method_setImplementation(method, imp_implementationWithBlock(^(id self, void* information, BOOL, BOOL blur, uintptr_t changes, id user) {
            original(self, selector, information, YES, blur, changes, user);
        }));
    });
}

// WKWebView answers the keyboard notifications itself: it insets its scroll view and scrolls the focused element into view,
// which moves the whole page. Without its observers the keyboard lies over the page, which keeps its layout and learns the
// height of the keyboard instead (NeoAstraDelegate keyboardWillChangeFrame:).
void stop_webkit_keyboard_avoidance(WKWebView* webview) {
    for (NSNotificationName name in @[UIKeyboardWillShowNotification, UIKeyboardDidShowNotification, UIKeyboardWillHideNotification,
                                      UIKeyboardDidHideNotification, UIKeyboardWillChangeFrameNotification, UIKeyboardDidChangeFrameNotification])
        [NSNotificationCenter.defaultCenter removeObserver:webview name:name object:nil];
}
}  // namespace

@implementation NeoURLSchemeHandler
// The handler holds a reference to its environment, and a task holds another while the provider runs: a provider that disposes
// the view and its environment, and then fails, still finds the environment to log through.
@synthesize nativeEnvironment = _nativeEnvironment;
- (void)setNativeEnvironment:(neoastra_environment_t*)environment {
    if (environment == _nativeEnvironment) return;
    if (environment && !environment->retain()) environment = nullptr;
    auto* previous = _nativeEnvironment;
    _nativeEnvironment = environment;
    if (previous) previous->release();
}
- (void)dealloc { if (_nativeEnvironment) _nativeEnvironment->release(); }
- (void)webView:(WKWebView*)webView startURLSchemeTask:(id<WKURLSchemeTask>)task {
    (void)webView;
    auto* environment = self.nativeEnvironment;
    neo_retain_guard environment_owner(environment);
    const auto* scheme = self.registration;
    if (!environment_owner || !scheme || !scheme->provider) { fail_scheme_task(task, NEOASTRA_ERROR_DISPOSED, @"The custom-scheme provider is unavailable."); return; }
    neoastra_resource_response_t response{};
    response.size = sizeof(response);
    response.version = 1;
    resource_response_guard response_guard{response};
    @try {
        try {
            NSURLRequest* native_request = task.request;
            const auto uri = utf8(native_request.URL.absoluteString);
            const auto method = utf8(native_request.HTTPMethod.length ? native_request.HTTPMethod : @"GET");
            const auto headers = request_headers(native_request);
            NSData* request_body = native_request.HTTPBody;
            if (request_body.length > neo_maximum_buffered_resource_body_size) {
                neo_log(environment->app, NEOASTRA_LOG_ERROR, "resource", "Custom-scheme request body exceeded the 64 MiB limit");
                fail_scheme_task(task, NEOASTRA_ERROR_INVALID_ARGUMENT, @"The custom-scheme request body is too large.");
                return;
            }
            const bool main_frame = !native_request.mainDocumentURL || [native_request.URL isEqual:native_request.mainDocumentURL];
            const auto initiating_origin = main_frame ? std::string{} : url_origin(native_request.mainDocumentURL);
            if (!neo_resource_request_within_limits(uri, method, headers, initiating_origin)) {
                neo_log(environment->app, NEOASTRA_LOG_ERROR, "resource", "Custom-scheme request metadata exceeded its size limit");
                fail_scheme_task(task, NEOASTRA_ERROR_INVALID_ARGUMENT, @"The custom-scheme request metadata is too large.");
                return;
            }
            neoastra_resource_request_t request{};
            request.size = sizeof(request);
            request.version = 1;
            request.uri = neo_string_view(uri);
            request.method = neo_string_view(method);
            request.headers = neo_string_view(headers);
            request.initiating_origin = neo_string_view(initiating_origin);
            request.resource_kind = main_frame ? NEOASTRA_RESOURCE_DOCUMENT : NEOASTRA_RESOURCE_OTHER;
            request.main_frame = main_frame ? 1u : 0u;
            request.body = static_cast<const uint8_t*>(request_body.bytes);
            request.body_length = request_body.length;
            neoastra_result_t provider_result = NEOASTRA_ERROR_NATIVE_FAILURE;
            try { provider_result = scheme->provider(scheme->provider_context, &request, &response); }
            catch (...) { provider_result = NEOASTRA_ERROR_NATIVE_FAILURE; }
            if (provider_result != NEOASTRA_OK) {
                neo_log(environment->app, NEOASTRA_LOG_ERROR, "resource", "Custom-scheme resource provider failed", provider_result);
                response_guard.release();
                response = {};
                response.size = sizeof(response);
                response.version = 1;
                response.status_code = 500;
            }
            if (!neo_valid_resource_response(response) || response.byte_length > NSUIntegerMax) {
                neo_log(environment->app, NEOASTRA_LOG_ERROR, "resource", "Custom-scheme resource provider returned an invalid response");
                fail_scheme_task(task, NEOASTRA_ERROR_INVALID_ARGUMENT, @"The custom-scheme provider returned an invalid response.");
                return;
            }
            NSMutableDictionary<NSString*, NSString*>* native_headers = response_headers(response);
            if (response.mime_type.length && !contains_header(native_headers, @"Content-Type")) native_headers[@"Content-Type"] = ns_string(neo_string(response.mime_type));
            if (response.content_length != UINT64_MAX && !contains_header(native_headers, @"Content-Length")) native_headers[@"Content-Length"] = [NSString stringWithFormat:@"%llu", static_cast<unsigned long long>(response.content_length)];
            NSHTTPURLResponse* native_response = [[NSHTTPURLResponse alloc] initWithURL:native_request.URL statusCode:response.status_code HTTPVersion:@"HTTP/1.1" headerFields:native_headers];
            if (!native_response) { fail_scheme_task(task, NEOASTRA_ERROR_NATIVE_FAILURE, @"WKWebView could not create the custom-scheme response."); return; }
            NSData* data = nil;
            if (response.body_kind == NEOASTRA_RESOURCE_BODY_BYTES) data = [NSData dataWithBytes:response.bytes length:(NSUInteger)response.byte_length];
            else if (response.body_kind == NEOASTRA_RESOURCE_BODY_FILE) {
                NSError* file_error = nil;
                data = [NSData dataWithContentsOfFile:ns_string(neo_string(response.file_path)) options:NSDataReadingMappedIfSafe error:&file_error];
                if (!data) {
                    neo_log(environment->app, NEOASTRA_LOG_ERROR, "resource", "Could not map a custom-scheme file response", file_error.code);
                    [task didFailWithError:file_error ? file_error : [NSError errorWithDomain:@"NeoAstra.WKURLSchemeHandler" code:NEOASTRA_ERROR_NATIVE_FAILURE userInfo:nil]];
                    return;
                }
            }
            [task didReceiveResponse:native_response];
            if (data.length) [task didReceiveData:data];
            [task didFinish];
        } catch (...) {
            neo_log(environment->app, NEOASTRA_LOG_ERROR, "resource", "Custom-scheme request handling failed");
            fail_scheme_task(task, NEOASTRA_ERROR_NATIVE_FAILURE, @"Custom-scheme request handling failed.");
        }
    } @catch (NSException* exception) {
        neo_log(environment->app, NEOASTRA_LOG_ERROR, "resource", "WKWebView custom-scheme request handling raised an exception");
        fail_scheme_task(task, NEOASTRA_ERROR_NATIVE_FAILURE, exception.reason ? exception.reason : @"Custom-scheme request handling failed.");
    }
}
- (void)webView:(WKWebView*)webView stopURLSchemeTask:(id<WKURLSchemeTask>)task { (void)webView; (void)task; }
@end

@implementation NeoAstraTouchWebView
- (UIView*)hitTest:(CGPoint)point withEvent:(UIEvent*)event {
    UIView* hit = [super hitTest:point withEvent:event];
    if (hit && event.type == UIEventTypeTouches) _lastTouch = NSProcessInfo.processInfo.systemUptime;
    return hit;
}
@end

@implementation NeoAstraWindowController
- (void)viewDidLayoutSubviews {
    [super viewDidLayoutSubviews];
    auto* value = self.nativeWindow;
    neo_retain_guard owner(value);
    if (owner) sync_window_bounds(value, self.view.window, true);
}
@end

@implementation NeoAstraDelegate
- (void)webView:(WKWebView*)webView decidePolicyForNavigationAction:(WKNavigationAction*)action decisionHandler:(void (^)(WKNavigationActionPolicy))handler {
    (void)webView;
    auto* view = self.nativeView;
    // The view stays alive until the callback returns, also when a handler of its event disposes it.
    neo_retain_guard owner(view);
    if (!owner) { handler(WKNavigationActionPolicyCancel); return; }
    // An action without a target frame asks for a new window: WebKit asks to create its view next, and that request decides.
    if (!action.targetFrame) { handler(WKNavigationActionPolicyAllow); return; }
    const uint64_t kind = navigation_kind(action);
    if (neo_refuses_navigation(view, kind)) { handler(WKNavigationActionPolicyCancel); return; }
    std::string uri = utf8(action.request.URL.absoluteString);
    auto* decision = new neoastra_decision;
    neo_configure_decision(decision, view, NEOASTRA_DECISION_NAVIGATION, NEOASTRA_DECISION_ALLOW);
    decision->completion = navigation_decided;
    decision->completion_context = new navigation_context{[handler copy], uri};
    decision->external_uri = uri;
    const uint64_t flags = (action.targetFrame.isMainFrame ? NEOASTRA_NAVIGATION_REQUEST_MAIN_FRAME : 0) | link_activation(view, action, NEOASTRA_NAVIGATION_REQUEST_USER_INITIATED) | kind;
    neo_emit_view(view, NEOASTRA_EVENT_NAVIGATION_REQUESTED, 0, nullptr, &uri, flags, 0, decision);
    neo_finish_decision_event(view, decision);
    decision->release();
}
- (void)webView:(WKWebView*)webView runJavaScriptAlertPanelWithMessage:(NSString*)message initiatedByFrame:(WKFrameInfo*)frame completionHandler:(void (^)(void))completionHandler {
    (void)webView;
    auto* view = self.nativeView;
    // The view stays alive until the callback returns, also when a handler of its event disposes it.
    neo_retain_guard owner(view);
    if (!owner) { completionHandler(); return; }
    request_dialog(view, NEOASTRA_SCRIPT_DIALOG_ALERT, message, nil, frame, NEOASTRA_DECISION_ALLOW, ^(BOOL, NSString*) { completionHandler(); });
}
- (void)webView:(WKWebView*)webView runJavaScriptConfirmPanelWithMessage:(NSString*)message initiatedByFrame:(WKFrameInfo*)frame completionHandler:(void (^)(BOOL))completionHandler {
    (void)webView;
    auto* view = self.nativeView;
    // The view stays alive until the callback returns, also when a handler of its event disposes it.
    neo_retain_guard owner(view);
    if (!owner) { completionHandler(NO); return; }
    request_dialog(view, NEOASTRA_SCRIPT_DIALOG_CONFIRM, message, nil, frame, NEOASTRA_DECISION_CANCEL, ^(BOOL accepted, NSString*) { completionHandler(accepted); });
}
- (void)webView:(WKWebView*)webView runJavaScriptTextInputPanelWithPrompt:(NSString*)prompt defaultText:(NSString*)defaultText initiatedByFrame:(WKFrameInfo*)frame completionHandler:(void (^)(NSString*))completionHandler {
    (void)webView;
    auto* view = self.nativeView;
    // The view stays alive until the callback returns, also when a handler of its event disposes it.
    neo_retain_guard owner(view);
    if (!owner) { completionHandler(nil); return; }
    request_dialog(view, NEOASTRA_SCRIPT_DIALOG_PROMPT, prompt, defaultText, frame, NEOASTRA_DECISION_CANCEL, ^(BOOL accepted, NSString* value) { completionHandler(accepted ? (value ? value : @"") : nil); });
}
- (void)webView:(WKWebView*)webView requestMediaCapturePermissionForOrigin:(WKSecurityOrigin*)topOrigin initiatedByFrame:(WKFrameInfo*)frame type:(WKMediaCaptureType)type decisionHandler:(void (^)(WKPermissionDecision))handler {
    (void)webView;
    (void)topOrigin;
    auto* view = self.nativeView;
    // The view stays alive until the callback returns, also when a handler of its event disposes it.
    neo_retain_guard owner(view);
    // WebKit passes the top document's origin even when an embedded document asks for capture.
    WKSecurityOrigin* origin = frame.securityOrigin;
    if (!owner || !origin.protocol.length || !origin.host.length) { handler(WKPermissionDecisionDeny); return; }
    NSString* raw = origin.port ? [NSString stringWithFormat:@"%@://%@:%ld", origin.protocol, origin.host, (long)origin.port] : [NSString stringWithFormat:@"%@://%@", origin.protocol, origin.host];
    std::string uri = utf8(raw);
    const bool both = type == WKMediaCaptureTypeCameraAndMicrophone;
    const int count = both ? 2 : 1;
    const neoastra_permission_kind_t kinds[2] = {both || type == WKMediaCaptureTypeMicrophone ? NEOASTRA_PERMISSION_MICROPHONE : type == WKMediaCaptureTypeCamera ? NEOASTRA_PERMISSION_CAMERA : NEOASTRA_PERMISSION_UNKNOWN, NEOASTRA_PERMISSION_CAMERA};
    auto* context = new permission_context{[handler copy], count};
    for (int index = 0; index < count; ++index) {
        auto* decision = new neoastra_decision;
        neo_configure_decision(decision, view, NEOASTRA_DECISION_PERMISSION, NEOASTRA_DECISION_DENY);
        decision->completion = permission_decided;
        decision->completion_context = context;
        neo_emit_view(view, NEOASTRA_EVENT_PERMISSION_REQUESTED, 0, nullptr, &uri, kinds[index], 0, decision);
        neo_finish_decision_event(view, decision);
        decision->release();
    }
}
// A link with a target or window.open asks for a new window. The host decides; a popup view is not created, so WebKit gets none.
- (WKWebView*)webView:(WKWebView*)webView createWebViewWithConfiguration:(WKWebViewConfiguration*)configuration forNavigationAction:(WKNavigationAction*)action windowFeatures:(WKWindowFeatures*)features {
    (void)webView;
    (void)configuration;
    (void)features;
    auto* view = self.nativeView;
    // The view stays alive until the callback returns, also when a handler of its event disposes it.
    neo_retain_guard owner(view);
    if (!owner) return nil;
    std::string uri = utf8(action.request.URL.absoluteString);
    std::string name;
    auto* decision = new neoastra_decision;
    neo_configure_decision(decision, view, NEOASTRA_DECISION_NEW_WINDOW, NEOASTRA_DECISION_CANCEL);
    decision->completion = new_window_decided;
    decision->completion_context = new new_window_context{view, uri};
    decision->external_uri = uri;
    neo_emit_view(view, NEOASTRA_EVENT_NEW_WINDOW_REQUESTED, 0, &name, &uri, link_activation(view, action, NEOASTRA_NEW_WINDOW_REQUEST_USER_INITIATED), 0, decision);
    neo_finish_decision_event(view, decision);
    decision->release();
    return nil;
}
- (void)webView:(WKWebView*)webView didStartProvisionalNavigation:(WKNavigation*)navigation {
    (void)navigation;
    auto* view = self.nativeView;
    // The view stays alive until the callback returns, also when a handler of its event disposes it.
    neo_retain_guard owner(view);
    if (!owner) return;
    std::string uri = utf8(webView.URL.absoluteString);
    neo_emit_view(view, NEOASTRA_EVENT_NAVIGATION_STARTED, 0, nullptr, &uri, 1);
}
// The document is replaced here; a download, an answer without content, or a stopped navigation never commits.
- (void)webView:(WKWebView*)webView didCommitNavigation:(WKNavigation*)navigation {
    (void)navigation;
    auto* view = self.nativeView;
    // The view stays alive until the callback returns, also when a handler of its event disposes it.
    neo_retain_guard owner(view);
    if (!owner) return;
    std::string uri = utf8(webView.URL.absoluteString);
    neo_emit_view(view, NEOASTRA_EVENT_NAVIGATION_COMMITTED, 0, nullptr, &uri);
}
- (void)webView:(WKWebView*)webView didFinishNavigation:(WKNavigation*)navigation {
    (void)navigation;
    auto* view = self.nativeView;
    // The view stays alive until the callback returns, also when a handler of its event disposes it.
    neo_retain_guard owner(view);
    if (!owner) return;
    std::string uri = utf8(webView.URL.absoluteString);
    neo_emit_view(view, NEOASTRA_EVENT_NAVIGATION_COMPLETED, 0, nullptr, &uri);
}
- (void)webView:(WKWebView*)webView didFailNavigation:(WKNavigation*)navigation withError:(NSError*)error {
    (void)navigation;
    auto* view = self.nativeView;
    // The view stays alive until the callback returns, also when a handler of its event disposes it.
    neo_retain_guard owner(view);
    if (!owner) return;
    std::string uri = utf8(webView.URL.absoluteString);
    neo_emit_view(view, NEOASTRA_EVENT_NAVIGATION_FAILED, 0, nullptr, &uri, NEOASTRA_ERROR_NATIVE_FAILURE, error.code);
}
- (void)webView:(WKWebView*)webView didFailProvisionalNavigation:(WKNavigation*)navigation withError:(NSError*)error { [self webView:webView didFailNavigation:navigation withError:error]; }
// iOS ends the web content process of a view under memory pressure, and a view that lost its process shows nothing. The
// application recreates the view, as it does on the desktop.
- (void)webViewWebContentProcessDidTerminate:(WKWebView*)webView {
    (void)webView;
    auto* view = self.nativeView;
    // The view stays alive until the callback returns, also when a handler of its event disposes it.
    neo_retain_guard owner(view);
    if (owner) neo_emit_view(view, NEOASTRA_EVENT_WEB_PROCESS_TERMINATED, 0, nullptr, nullptr, NEOASTRA_PROCESS_FAILURE_WEB_PROCESS_EXITED | NEOASTRA_PROCESS_FAILURE_RECREATE_VIEW);
}
- (void)userContentController:(WKUserContentController*)controller didReceiveScriptMessage:(WKScriptMessage*)message {
    (void)controller;
    auto* view = self.nativeView;
    // The view stays alive until the callback returns, also when a handler of its event disposes it.
    neo_retain_guard owner(view);
    if (!owner) return;
    @try {
        try {
            NSError* error = nil;
            NSData* data = [NSJSONSerialization dataWithJSONObject:message.body options:NSJSONWritingFragmentsAllowed error:&error];
            std::string text;
            if (data && !error) text.assign((const char*)data.bytes, data.length);
            else text = utf8([message.body description]);
            std::string uri = url_origin(message.frameInfo.request.URL);
            neo_emit_bridge_message(view, text, uri, message.frameInfo.mainFrame);
        } catch (...) { neo_log(view->environment->app, NEOASTRA_LOG_ERROR, "bridge", "WKWebView web-message handling failed"); }
    } @catch (NSException*) { neo_log(view->environment->app, NEOASTRA_LOG_ERROR, "bridge", "WKWebView web-message handling raised an exception"); }
}
- (void)observeValueForKeyPath:(NSString*)keyPath ofObject:(id)object change:(NSDictionary<NSKeyValueChangeKey, id>*)change context:(void*)context {
    (void)change;
    (void)context;
    auto* view = self.nativeView;
    // The view stays alive until the callback returns, also when a handler of its event disposes it.
    neo_retain_guard owner(view);
    if (!owner) return;
    WKWebView* webview = (WKWebView*)object;
    if ([keyPath isEqualToString:@"title"]) {
        view->title = utf8(webview.title);
        neo_emit_view(view, NEOASTRA_EVENT_TITLE_CHANGED, 0, &view->title);
    } else if ([keyPath isEqualToString:@"URL"]) {
        view->source = utf8(webview.URL.absoluteString);
        neo_emit_view(view, NEOASTRA_EVENT_SOURCE_CHANGED, 0, nullptr, &view->source);
    } else if ([keyPath isEqualToString:@"canGoBack"] || [keyPath isEqualToString:@"canGoForward"]) report_history(view, webview);
}
// With the keyboard over the page, the page learns how much of the view it covers: the CSS variable
// --neoastra-keyboard-height on the root element and a neoastrakeyboard event with the height and the duration of the
// animation of the keyboard, in seconds. A hidden keyboard covers 0.
- (void)keyboardWillChangeFrame:(NSNotification*)notification {
    auto* view = self.nativeView;
    // The view stays alive until the callback returns, also when a handler of its event disposes it.
    neo_retain_guard owner(view);
    auto* state = owner ? static_cast<uikit_view*>(view->platform) : nullptr;
    WKWebView* webview = state ? state->webview : nil;
    UIScreen* screen = webview.window.windowScene.screen;
    if (!webview || !screen) return;
    const CGRect keyboard = [webview convertRect:[notification.userInfo[UIKeyboardFrameEndUserInfoKey] CGRectValue] fromCoordinateSpace:screen.coordinateSpace];
    const CGRect covered = CGRectIntersection(webview.bounds, keyboard);
    const double height = CGRectIsEmpty(covered) ? 0 : std::round(CGRectGetMaxY(webview.bounds) - CGRectGetMinY(covered));
    const double duration = [notification.userInfo[UIKeyboardAnimationDurationUserInfoKey] doubleValue];
    NSString* script = [NSString stringWithFormat:@"document.documentElement.style.setProperty('--neoastra-keyboard-height','%gpx');"
                                                   "window.dispatchEvent(new CustomEvent('neoastrakeyboard',{detail:{height:%g,duration:%g}}));", height, height, duration];
    [webview evaluateJavaScript:script completionHandler:nil];
}
@end

bool neo_platform_initialize(neoastra_app_t* app, neoastra_error_t** error) noexcept {
    auto* state = new (std::nothrow) uikit_app{};
    if (!state) { neo_fail(error, NEOASTRA_ERROR_NATIVE_FAILURE, "the iOS application state could not be allocated", 0, uikit_domain); return false; }
    app->platform = state;
    return true;
}
void neo_platform_shutdown(neoastra_app_t* app) noexcept {
    delete static_cast<uikit_app*>(app->platform);
    app->platform = nullptr;
}
bool neo_platform_schedule_app_destruction(neoastra_app_t* app) noexcept {
    dispatch_async(dispatch_get_main_queue(), ^{ neo_destroy_app_on_ui(app); });
    return true;
}
// UIApplicationMain owns the run loop of an iOS process; an application attaches to it instead.
int32_t neo_platform_run(neoastra_app_t*) noexcept { return NEOASTRA_ERROR_NOT_SUPPORTED; }
// An iOS application cannot end its own process, so a quit request only leaves the application state.
void neo_platform_quit(neoastra_app_t*) noexcept {}
// Called under the platform mutex. A drain runs for one slice, so that touches, drawing, and the messages of the page are not held
// behind a busy queue; the rest waits for a new block, after the events of the run loop.
void neo_platform_wake(neoastra_app_t* app) noexcept {
    auto* state = static_cast<uikit_app*>(app->platform);
    if (!state || state->wake_pending) return;
    state->wake_pending = true;
    app->retain();
    dispatch_async(dispatch_get_main_queue(), ^{
        {
            std::lock_guard lock(app->platform_mutex);
            if (auto* current = static_cast<uikit_app*>(app->platform)) current->wake_pending = false;
        }
        if (neo_drain_dispatch_slice(app)) neo_wake_app(app);
        app->release();
    });
}
bool neo_platform_schedule_decision_timeout(neoastra_app_t*, neoastra_decision_t* decision) noexcept {
    const auto remaining = std::chrono::duration_cast<std::chrono::nanoseconds>(decision->deadline - std::chrono::steady_clock::now()).count();
    decision->retain();
    dispatch_after(dispatch_time(DISPATCH_TIME_NOW, std::max<int64_t>(remaining, 1)), dispatch_get_main_queue(), ^{ decision->expire(); decision->release(); });
    return true;
}

bool neo_platform_window_create(neoastra_window_t* window, const neoastra_window_options_t* options, neoastra_error_t** error) noexcept {
    @autoreleasepool {
        @try {
            if (options->owner) { unsupported(error, "An owned window"); return false; }
            UIWindowScene* scene = active_window_scene();
            if (!scene) { neo_fail(error, NEOASTRA_ERROR_INVALID_STATE, "The application has no connected window scene", 0, uikit_domain); return false; }
            auto state = std::make_unique<uikit_window>();
            state->controller = [NeoAstraWindowController new];
            state->window = [[UIWindow alloc] initWithWindowScene:scene];
            if (!state->controller || !state->window) { neo_fail(error, NEOASTRA_ERROR_NATIVE_FAILURE, "UIKit could not create the window", 0, uikit_domain); return false; }
            state->controller.view.backgroundColor = ui_color(window->background_color);
            state->window.rootViewController = state->controller;
            scene.title = ns_string(window->title);
            neoastra_window_t* target = window;
            state->disconnect_observer = [NSNotificationCenter.defaultCenter addObserverForName:UISceneDidDisconnectNotification object:scene queue:nil usingBlock:^(NSNotification*) { close_window(target); }];
            {
                std::lock_guard lock(window->state_mutex);
                window->state = NEOASTRA_WINDOW_NORMAL;
            }
            window->platform = state.get();
            sync_window_bounds(window, state->window, false);
            state->controller.nativeWindow = window;
            if (options->flags & 4u) [state->window makeKeyAndVisible];
            state.release();
            return true;
        } @catch (NSException* exception) {
            window->platform = nullptr;
            neo_fail(error, NEOASTRA_ERROR_NATIVE_FAILURE, utf8(exception.reason), 0, uikit_domain);
            return false;
        }
    }
}
void neo_platform_window_destroy(neoastra_window_t* window) noexcept {
    @autoreleasepool {
        auto* state = static_cast<uikit_window*>(window->platform);
        if (!state) return;
        if (state->window) state->window.hidden = YES;
        delete state;
        window->platform = nullptr;
    }
}
neoastra_result_t neo_platform_window_show(neoastra_window_t* window, bool visible) noexcept {
    auto* state = static_cast<uikit_window*>(window->platform);
    if (!state || !state->window) return NEOASTRA_ERROR_DISPOSED;
    if (visible) [state->window makeKeyAndVisible]; else state->window.hidden = YES;
    return NEOASTRA_OK;
}
neoastra_result_t neo_platform_window_activate(neoastra_window_t* window) noexcept {
    auto* state = static_cast<uikit_window*>(window->platform);
    if (!state || !state->window) return NEOASTRA_ERROR_DISPOSED;
    [state->window makeKeyAndVisible];
    return NEOASTRA_OK;
}
neoastra_result_t neo_platform_window_force_close(neoastra_window_t* window) noexcept {
    auto* state = static_cast<uikit_window*>(window->platform);
    if (!state || !state->window) return NEOASTRA_ERROR_DISPOSED;
    close_window(window);
    return NEOASTRA_OK;
}
neoastra_result_t neo_platform_window_set_title(neoastra_window_t* window) noexcept {
    auto* state = static_cast<uikit_window*>(window->platform);
    if (!state || !state->window) return NEOASTRA_ERROR_DISPOSED;
    std::string title;
    {
        std::lock_guard lock(window->state_mutex);
        title = window->title;
    }
    state->window.windowScene.title = ns_string(title);
    return NEOASTRA_OK;
}
// A window fills its scene: the scene, not the application, decides where it is and how large.
neoastra_result_t neo_platform_window_set_bounds(neoastra_window_t*) noexcept { return NEOASTRA_ERROR_NOT_SUPPORTED; }
neoastra_result_t neo_platform_window_set_size_constraints(neoastra_window_t*) noexcept { return NEOASTRA_ERROR_NOT_SUPPORTED; }
neoastra_result_t neo_platform_window_get_frame(neoastra_window_t* window, neoastra_rect_t* value) noexcept {
    auto* state = static_cast<uikit_window*>(window->platform);
    if (!state || !state->window) return NEOASTRA_ERROR_DISPOSED;
    sync_window_bounds(window, state->window, false);
    std::lock_guard lock(window->state_mutex);
    *value = window->bounds;
    return NEOASTRA_OK;
}
neoastra_result_t neo_platform_window_set_state(neoastra_window_t* window) noexcept {
    std::lock_guard lock(window->state_mutex);
    return window->state == NEOASTRA_WINDOW_NORMAL ? NEOASTRA_OK : NEOASTRA_ERROR_NOT_SUPPORTED;
}
neoastra_result_t neo_platform_window_set_attribute(neoastra_window_t*, neoastra_window_attribute_t, bool) noexcept { return NEOASTRA_ERROR_NOT_SUPPORTED; }
neoastra_result_t neo_platform_window_begin_drag(neoastra_window_t*) noexcept { return NEOASTRA_ERROR_NOT_SUPPORTED; }
neoastra_result_t neo_platform_window_begin_resize(neoastra_window_t*, neoastra_window_resize_edge_t) noexcept { return NEOASTRA_ERROR_NOT_SUPPORTED; }
neoastra_result_t neo_platform_window_set_title_bar(neoastra_window_t*) noexcept { return NEOASTRA_ERROR_NOT_SUPPORTED; }
neoastra_result_t neo_platform_window_set_background_color(neoastra_window_t* window) noexcept {
    auto* state = static_cast<uikit_window*>(window->platform);
    if (!state || !state->window) return NEOASTRA_ERROR_DISPOSED;
    state->controller.view.backgroundColor = ui_color(window->background_color);
    return NEOASTRA_OK;
}
neoastra_result_t neo_platform_window_get_title_bar(neoastra_window_t*, neoastra_title_bar_t*) noexcept { return NEOASTRA_ERROR_NOT_SUPPORTED; }
neoastra_result_t neo_platform_window_get_handle(neoastra_window_t* window, neoastra_native_handle_kind_t kind, neoastra_native_handle_t* handle) noexcept {
    auto* state = static_cast<uikit_window*>(window->platform);
    if (!state || !state->window) return NEOASTRA_ERROR_DISPOSED;
    if (kind != NEOASTRA_NATIVE_HANDLE_UIKIT_UIVIEW) return NEOASTRA_ERROR_NOT_SUPPORTED;
    handle->value = (__bridge void*)state->controller.view;
    handle->kind = kind;
    return NEOASTRA_OK;
}

// The displays are the screens of the connected scenes, in points as the bounds of a window, each at the origin: a scene
// fills its screen, and UIKit tells no layout of screens, no persistent identifier, and no work area apart from the safe area.
void neo_platform_get_displays(neoastra_app_t*, std::vector<neo_display>& displays) noexcept {
    @autoreleasepool {
        try {
            displays.clear();
            for (UIScene* scene in UIApplication.sharedApplication.connectedScenes) {
                if (![scene isKindOfClass:UIWindowScene.class]) continue;
                UIScreen* screen = ((UIWindowScene*)scene).screen;
                const auto handle = static_cast<uint64_t>(reinterpret_cast<uintptr_t>((__bridge void*)screen));
                if (std::any_of(displays.begin(), displays.end(), [handle](const neo_display& value) { return value.handle == handle; })) continue;
                neo_display value;
                value.handle = handle;
                const CGSize size = screen.bounds.size;
                value.bounds = {0, 0, (int32_t)lround(size.width), (int32_t)lround(size.height)};
                value.work_area = value.bounds;
                value.scale_factor = screen.scale > 0 ? screen.scale : 1.0;
                value.refresh_rate = screen.maximumFramesPerSecond;
                value.id = "uikit:" + std::to_string(displays.size());
                displays.push_back(std::move(value));
            }
        } catch (...) { displays.clear(); }
    }
}
uint64_t neo_platform_window_display_handle(neoastra_window_t* window) noexcept {
    auto* state = static_cast<uikit_window*>(window->platform);
    if (!state || !state->window || !state->window.windowScene) return 0;
    return static_cast<uint64_t>(reinterpret_cast<uintptr_t>((__bridge void*)state->window.windowScene.screen));
}
void neo_platform_window_capability(neoastra_app_t*, neoastra_window_capability_t capability, neoastra_capability_info_t* info) noexcept {
    static const std::string displays = "UIScreen of each connected window scene, at the origin and in points; no persistent identifier, no work area, and no rotation";
    static const std::string placement = "A window fills its scene: iOS, not the application, decides where it is and how large";
    static const std::string desktops = "iOS has no virtual desktops";
    switch (capability) {
        case NEOASTRA_WINDOW_CAPABILITY_DISPLAYS: info->support = NEOASTRA_SUPPORT_LIMITED; info->details = neo_string_view(displays); break;
        case NEOASTRA_WINDOW_CAPABILITY_PLACEMENT: info->details = neo_string_view(placement); break;
        case NEOASTRA_WINDOW_CAPABILITY_VIRTUAL_DESKTOPS:
        case NEOASTRA_WINDOW_CAPABILITY_VIRTUAL_DESKTOP_MOVE:
        case NEOASTRA_WINDOW_CAPABILITY_ALL_VIRTUAL_DESKTOPS: info->details = neo_string_view(desktops); break;
        default: break;
    }
}
neoastra_result_t neo_platform_window_get_virtual_desktop(neoastra_window_t* window, uint32_t*, std::string*) noexcept {
    auto* state = static_cast<uikit_window*>(window->platform);
    return !state || !state->window ? NEOASTRA_ERROR_DISPOSED : NEOASTRA_ERROR_NOT_SUPPORTED;
}
neoastra_result_t neo_platform_window_move_to_virtual_desktop(neoastra_window_t* window, const std::string&) noexcept {
    auto* state = static_cast<uikit_window*>(window->platform);
    return !state || !state->window ? NEOASTRA_ERROR_DISPOSED : NEOASTRA_ERROR_NOT_SUPPORTED;
}
// The windows of the scenes share no coordinate space that a point could name.
neoastra_result_t neo_platform_window_at(neoastra_app_t*, neoastra_point_t, const neoastra_window_t*, uint64_t*) noexcept { return NEOASTRA_ERROR_NOT_SUPPORTED; }
neoastra_result_t neo_platform_view_convert_point(neoastra_view_t* view, bool, double, double, double*, double*) noexcept {
    auto* state = static_cast<uikit_view*>(view->platform);
    return !state || !state->webview ? NEOASTRA_ERROR_NOT_INITIALIZED : NEOASTRA_ERROR_NOT_SUPPORTED;
}


bool neo_platform_environment_create_async(neoastra_environment_t* environment, const neoastra_environment_options_t* options, neo_platform_created_callback_t callback, void* context, neoastra_error_t** error) noexcept {
    @autoreleasepool {
        @try {
            try {
                for (const auto& scheme : environment->custom_schemes) {
                    NSString* name = ns_string(scheme.name);
                    if ((scheme.flags & NEOASTRA_CUSTOM_SCHEME_SERVICE_WORKERS) != 0) {
                        neo_fail(error, NEOASTRA_ERROR_NOT_SUPPORTED, "WKWebView custom schemes do not support service workers", 0, webkit_domain);
                        return false;
                    }
                    if (!name || [WKWebView handlesURLScheme:name]) {
                        neo_fail(error, NEOASTRA_ERROR_NOT_SUPPORTED, "WKWebView cannot replace a built-in URL scheme", 0, webkit_domain);
                        return false;
                    }
                }
                // The root resolves once: its identifier names both the store of the environment and its entry in the registry.
                const auto root = neo_string(options->user_data_root);
                NSUUID* identifier = nil;
                if (!options->private_mode && !root.empty()) {
                    if (@available(iOS 17.0, *)) identifier = data_store_identifier(user_data_root_path(root));
                }
                std::string root_store = identifier ? utf8(identifier.UUIDString) : std::string{};
                if (!root_store.empty() && root_stores_being_deleted().count(root_store)) {
                    neo_fail(error, NEOASTRA_ERROR_INVALID_STATE, "The user-data root is being deleted", 0, webkit_domain);
                    return false;
                }
                auto state = std::make_unique<uikit_environment>();
                state->data_store = options->private_mode ? [WKWebsiteDataStore nonPersistentDataStore] : persistent_data_store(environment->app, root, identifier);
                state->root_store = std::move(root_store);
                if (!state->root_store.empty()) ++root_stores_in_use()[state->root_store];
                environment->platform = state.release();
                callback(context, nullptr);
                return true;
            } catch (const std::exception& exception) {
                neo_fail(error, NEOASTRA_ERROR_NATIVE_FAILURE, exception.what(), 0, webkit_domain);
                return false;
            }
        } @catch (NSException* exception) {
            neo_fail(error, NEOASTRA_ERROR_NATIVE_FAILURE, utf8(exception.reason).c_str(), 0, webkit_domain);
            return false;
        }
    }
}
void neo_platform_environment_destroy(neoastra_environment_t* environment) noexcept {
    auto* state = static_cast<uikit_environment*>(environment->platform);
    if (state && !state->root_store.empty()) {
        auto& stores = root_stores_in_use();
        if (const auto found = stores.find(state->root_store); found != stores.end() && --found->second == 0) stores.erase(found);
    }
    delete state;
    environment->platform = nullptr;
}
// WebKit refuses to remove a store that a web view or a data-store object still uses; the registry of live environments
// refuses the roots of this application first, so that the caller learns it before anything is removed.
// A start that fails reserves nothing and does not call back: the reservation is taken only after every step that can fail.
neoastra_result_t neo_platform_delete_user_data_root(neoastra_app_t*, const std::string& root, neo_platform_created_callback_t callback, void* context, neoastra_operation_t* operation, std::function<void()>&, neoastra_error_t** error) noexcept {
    @autoreleasepool {
        if (@available(iOS 17.0, *)) {
            try {
                const auto path = user_data_root_path(root);
                if (path.relative_path().empty()) return neo_fail(error, NEOASTRA_ERROR_INVALID_ARGUMENT, "The root of a file system is not a user-data root", 0, webkit_domain);
                NSUUID* identifier = data_store_identifier(path);
                const auto key = utf8(identifier.UUIDString);
                if (root_stores_in_use().count(key)) return neo_fail(error, NEOASTRA_ERROR_INVALID_STATE, "An environment on the user-data root is still alive", 0, webkit_domain);
                if (root_stores_being_deleted().count(key)) return neo_fail(error, NEOASTRA_ERROR_INVALID_STATE, "The user-data root is already being deleted", 0, webkit_domain);
                std::unique_ptr<root_store_removal> removal(new root_store_removal{identifier, key, callback, context, operation});
                root_stores_being_deleted().insert(key);
                // Removing a store deletes its files, but the network process keeps the cookies it read in memory, and a store on the
                // same identifier would find them again in this run. Clearing everything through the store first leaves nothing behind.
                auto* pending = removal.get();
                @try {
                    [[WKWebsiteDataStore dataStoreForIdentifier:identifier] removeDataOfTypes:[WKWebsiteDataStore allWebsiteDataTypes] modifiedSince:[NSDate distantPast] completionHandler:^{ remove_root_store(pending); }];
                } @catch (NSException* exception) {
                    root_stores_being_deleted().erase(key);
                    return neo_fail(error, NEOASTRA_ERROR_NATIVE_FAILURE, utf8(exception.reason).c_str(), 0, webkit_domain);
                }
                removal.release();
                return NEOASTRA_OK;
            } catch (const std::exception& exception) {
                return neo_fail(error, NEOASTRA_ERROR_NATIVE_FAILURE, exception.what(), 0, webkit_domain);
            }
        }
        return neo_fail(error, NEOASTRA_ERROR_NOT_SUPPORTED, "WKWebView gives a user-data root a store of its own only from iOS 17", 0, webkit_domain);
    }
}
// A profile that is not ephemeral is the store of its environment, so it follows the environment's user-data root and private mode.
bool neo_platform_profile_create(neoastra_profile_t* profile, neoastra_error_t** error) noexcept {
    @autoreleasepool {
        auto* environment = static_cast<uikit_environment*>(profile->environment->platform);
        if (!environment || !environment->data_store) { neo_fail(error, NEOASTRA_ERROR_INVALID_STATE, "WKWebView environment is unavailable", 0, webkit_domain); return false; }
        auto* state = new (std::nothrow) uikit_profile{};
        if (!state) { neo_fail(error, NEOASTRA_ERROR_NATIVE_FAILURE, "Could not allocate WKWebView profile state", 0, webkit_domain); return false; }
        state->data_store = profile->ephemeral ? [WKWebsiteDataStore nonPersistentDataStore] : environment->data_store;
        profile->platform = state;
        return true;
    }
}
void neo_platform_profile_destroy(neoastra_profile_t* profile) noexcept {
    delete static_cast<uikit_profile*>(profile->platform);
    profile->platform = nullptr;
}
neoastra_result_t neo_platform_profile_get_cookies(neoastra_profile_t*, const std::string&, neoastra_buffer_callback_t, void*, neoastra_operation_t*, neoastra_error_t** error) noexcept { return unsupported(error, "Cookie access"); }
neoastra_result_t neo_platform_profile_set_cookie(neoastra_profile_t*, const neoastra_cookie_t*, neoastra_completion_callback_t, void*, neoastra_operation_t*, neoastra_error_t** error) noexcept { return unsupported(error, "Cookie access"); }
neoastra_result_t neo_platform_profile_delete_cookie(neoastra_profile_t*, const neoastra_cookie_t*, neoastra_completion_callback_t, void*, neoastra_operation_t*, neoastra_error_t** error) noexcept { return unsupported(error, "Cookie access"); }
neoastra_result_t neo_platform_profile_clear_data(neoastra_profile_t*, neoastra_data_kind_t, int64_t, int64_t, neoastra_completion_callback_t, void*, neoastra_operation_t*, neoastra_error_t** error) noexcept { return unsupported(error, "Clearing browser data"); }

bool neo_platform_view_create_async(neoastra_view_t* view, const neoastra_view_options_t* options, neo_platform_created_callback_t callback, void* context, neoastra_error_t** error) noexcept {
    @autoreleasepool {
        @try {
            try {
                if (options->popup_request) { unsupported(error, "A popup view"); return false; }
                auto* environment = static_cast<uikit_environment*>(view->environment->platform);
                UIView* parent = view_parent(view);
                if (!environment || !parent) {
                    neo_fail(error, NEOASTRA_ERROR_INVALID_STATE, "WKWebView environment or parent is unavailable", 0, webkit_domain);
                    return false;
                }
                auto state = std::make_unique<uikit_view>();
                WKWebViewConfiguration* configuration = [WKWebViewConfiguration new];
                if (!configuration) {
                    neo_fail(error, NEOASTRA_ERROR_NATIVE_FAILURE, "WKWebView could not allocate a view configuration", 0, webkit_domain);
                    return false;
                }
                auto* profile = view->profile ? static_cast<uikit_profile*>(view->profile->platform) : nullptr;
                configuration.websiteDataStore = profile ? profile->data_store : environment->data_store;
                state->scheme_handlers = [NSMutableArray arrayWithCapacity:view->environment->custom_schemes.size()];
                for (const auto& scheme : view->environment->custom_schemes) {
                    NeoURLSchemeHandler* handler = [NeoURLSchemeHandler new];
                    if (!handler) throw std::bad_alloc();
                    handler.nativeEnvironment = view->environment;
                    handler.registration = &scheme;
                    [configuration setURLSchemeHandler:handler forURLScheme:ns_string(scheme.name)];
                    [state->scheme_handlers addObject:handler];
                }
                state->delegate = [NeoAstraDelegate new];
                if (!state->delegate) throw std::bad_alloc();
                state->delegate.nativeView = view;
                if (view->bridge_policy != NEOASTRA_BRIDGE_DISABLED)
                    [configuration.userContentController addScriptMessageHandler:state->delegate name:@"_neoastra_transport_v1"];
                state->webview = [[NeoAstraTouchWebView alloc] initWithFrame:view_frame(view, parent) configuration:configuration];
                if (!state->webview) {
                    neo_fail(error, NEOASTRA_ERROR_NATIVE_FAILURE, "WKWebView could not create the browser view", 0, webkit_domain);
                    return false;
                }
                state->webview.navigationDelegate = state->delegate;
                state->webview.UIDelegate = state->delegate;
                if (view->fill_parent) state->webview.autoresizingMask = UIViewAutoresizingFlexibleWidth | UIViewAutoresizingFlexibleHeight;
                // The page meets the safe area itself, through env(safe-area-inset-*): a scroll view that also insets its content for
                // the status bar (iOS 26 does) would move the page down by it a second time.
                state->webview.scrollView.contentInsetAdjustmentBehavior = UIScrollViewContentInsetAdjustmentNever;
                [state->webview addObserver:state->delegate forKeyPath:@"title" options:NSKeyValueObservingOptionNew context:nullptr];
                [state->webview addObserver:state->delegate forKeyPath:@"URL" options:NSKeyValueObservingOptionNew context:nullptr];
                [state->webview addObserver:state->delegate forKeyPath:@"canGoBack" options:NSKeyValueObservingOptionNew context:nullptr];
                [state->webview addObserver:state->delegate forKeyPath:@"canGoForward" options:NSKeyValueObservingOptionNew context:nullptr];
                if (info_flag(hide_form_accessory_bar_key)) hide_form_accessory_bar(state->webview);
                if (info_flag(keyboard_without_user_action_key)) allow_keyboard_without_user_action();
                if (info_flag(keyboard_overlay_key)) {
                    stop_webkit_keyboard_avoidance(state->webview);
                    [NSNotificationCenter.defaultCenter addObserver:state->delegate selector:@selector(keyboardWillChangeFrame:) name:UIKeyboardWillChangeFrameNotification object:nil];
                }
                add_in_drawing_order(view, state->webview, parent);
                view->platform = state.release();
                callback(context, nullptr);
                return true;
            } catch (const std::exception& exception) {
                neo_fail(error, NEOASTRA_ERROR_NATIVE_FAILURE, exception.what(), 0, webkit_domain);
                return false;
            }
        } @catch (NSException* exception) {
            neo_fail(error, NEOASTRA_ERROR_NATIVE_FAILURE, utf8(exception.reason).c_str(), 0, webkit_domain);
            return false;
        }
    }
}
@implementation NeoAstraScriptChannel
- (void)userContentController:(WKUserContentController*)controller didReceiveScriptMessage:(WKScriptMessage*)message {
    (void)controller;
    auto* view = self.nativeView;
    // The view stays alive until the callback returns, also when a handler of its event disposes it.
    neo_retain_guard owner(view);
    if (!owner) return;
    @try {
        try {
            auto* state = static_cast<uikit_view*>(view->platform);
            // Only this binding of this world of this view: the handler is registered nowhere else, and is checked all the same.
            if (!state || message.webView != state->webview || message.world != self.world || ![message.name isEqualToString:self.binding]) return;
            if (![message.body isKindOfClass:[NSString class]]) {
                neo_log(view->environment->app, NEOASTRA_LOG_WARNING, "bridge", "Blocked a script message that is not a string");
                return;
            }
            const auto text = utf8((NSString*)message.body);
            const auto uri = url_origin(message.frameInfo.request.URL);
            neo_emit_script_message(view, worldName, bindingName, text, uri, message.frameInfo.mainFrame);
        } catch (...) { neo_log(view->environment->app, NEOASTRA_LOG_ERROR, "bridge", "WKWebView script message handling failed"); }
    } @catch (NSException*) { neo_log(view->environment->app, NEOASTRA_LOG_ERROR, "bridge", "WKWebView script message handling raised an exception"); }
}
@end

namespace {
// Takes the handler of a binding out of its world, so that no later message of the world reaches the view.
void remove_script_channel(uikit_view* state, NeoAstraScriptChannel* channel) noexcept {
    channel.nativeView = nullptr;
    @try { [state->webview.configuration.userContentController removeScriptMessageHandlerForName:channel.binding contentWorld:channel.world]; }
    @catch (NSException*) { }
}
}  // namespace

bool neo_platform_script_worlds_supported() noexcept { return true; }

void neo_platform_view_destroy(neoastra_view_t* view) noexcept {
    @autoreleasepool {
        auto* state = static_cast<uikit_view*>(view->platform);
        if (!state) return;
        @try {
            [state->webview removeObserver:state->delegate forKeyPath:@"title"];
            [state->webview removeObserver:state->delegate forKeyPath:@"URL"];
            [state->webview removeObserver:state->delegate forKeyPath:@"canGoBack"];
            [state->webview removeObserver:state->delegate forKeyPath:@"canGoForward"];
        } @catch (NSException*) { }
        [NSNotificationCenter.defaultCenter removeObserver:state->delegate name:UIKeyboardWillChangeFrameNotification object:nil];
        state->delegate.nativeView = nullptr;
        state->webview.navigationDelegate = nil;
        state->webview.UIDelegate = nil;
        if (view->bridge_policy != NEOASTRA_BRIDGE_DISABLED)
            [state->webview.configuration.userContentController removeScriptMessageHandlerForName:@"_neoastra_transport_v1"];
        for (auto& entry : state->channels) remove_script_channel(state, entry.second);
        state->channels.clear();
        [state->webview removeFromSuperview];
        delete state;
        view->platform = nullptr;
    }
}
neoastra_result_t neo_platform_view_set_visible(neoastra_view_t* view) noexcept {
    auto* state = static_cast<uikit_view*>(view->platform);
    if (!state || !state->webview) return NEOASTRA_ERROR_NOT_INITIALIZED;
    // WebKit on iOS tells a page that it is hidden only when its view leaves the window: the hidden flag of the view does not.
    if (!view->visible) {
        [state->webview removeFromSuperview];
        return NEOASTRA_OK;
    }
    if (state->webview.superview) return NEOASTRA_OK;
    UIView* parent = view_parent(view);
    if (!parent) return NEOASTRA_ERROR_INVALID_STATE;
    state->webview.frame = view_frame(view, parent);
    add_in_drawing_order(view, state->webview, parent);
    return NEOASTRA_OK;
}
neoastra_result_t neo_platform_view_css_scale(const neoastra_view_t*, double*) noexcept { return NEOASTRA_ERROR_NOT_SUPPORTED; }
neoastra_result_t neo_platform_view_set_window(neoastra_view_t*, neoastra_window_t*) noexcept { return NEOASTRA_ERROR_NOT_SUPPORTED; }
neoastra_result_t neo_platform_view_focus(neoastra_view_t* view) noexcept {
    auto* state = static_cast<uikit_view*>(view->platform);
    if (!state || !state->webview) return NEOASTRA_ERROR_NOT_INITIALIZED;
    return [state->webview becomeFirstResponder] ? NEOASTRA_OK : NEOASTRA_ERROR_INVALID_STATE;
}
neoastra_result_t neo_platform_view_set_bounds(neoastra_view_t* view) noexcept {
    auto* state = static_cast<uikit_view*>(view->platform);
    if (!state || !state->webview) return NEOASTRA_ERROR_NOT_INITIALIZED;
    UIView* parent = view_parent(view);
    if (!parent) return NEOASTRA_ERROR_INVALID_STATE;
    state->webview.frame = view_frame(view, parent);
    state->webview.autoresizingMask = view->fill_parent ? (UIViewAutoresizingFlexibleWidth | UIViewAutoresizingFlexibleHeight) : UIViewAutoresizingNone;
    return NEOASTRA_OK;
}
neoastra_result_t neo_platform_view_navigate(neoastra_view_t* view, const std::string& uri, neoastra_error_t** error) noexcept {
    @autoreleasepool {
        auto* state = static_cast<uikit_view*>(view->platform);
        NSURL* url = [NSURL URLWithString:ns_string(uri)];
        if (!state || !state->webview || !url) return neo_fail(error, NEOASTRA_ERROR_INVALID_ARGUMENT, "Invalid WKWebView navigation URI", 0, webkit_domain);
        [state->webview loadRequest:[NSURLRequest requestWithURL:url]];
        return NEOASTRA_OK;
    }
}
neoastra_result_t neo_platform_view_navigate_request(neoastra_view_t* view, const std::string& uri, const std::string& method, const std::string& headers, const uint8_t* body, uint64_t body_length, neoastra_error_t** error) noexcept {
    @autoreleasepool {
        auto* state = static_cast<uikit_view*>(view->platform);
        NSURL* url = [NSURL URLWithString:ns_string(uri)];
        if (!state || !state->webview || !url || method.empty() || body_length > NSUIntegerMax) return neo_fail(error, NEOASTRA_ERROR_INVALID_ARGUMENT, "Invalid WKWebView navigation request", 0, webkit_domain);
        NSMutableURLRequest* request = [NSMutableURLRequest requestWithURL:url];
        request.HTTPMethod = ns_string(method);
        if (body_length) request.HTTPBody = [NSData dataWithBytes:body length:(NSUInteger)body_length];
        for (NSString* line in [ns_string(headers) componentsSeparatedByCharactersInSet:[NSCharacterSet newlineCharacterSet]]) {
            NSRange separator = [line rangeOfString:@":"];
            if (separator.location == NSNotFound) continue;
            NSString* name = [[line substringToIndex:separator.location] stringByTrimmingCharactersInSet:[NSCharacterSet whitespaceCharacterSet]];
            NSString* value = [[line substringFromIndex:separator.location + 1] stringByTrimmingCharactersInSet:[NSCharacterSet whitespaceCharacterSet]];
            if (name.length) [request setValue:value forHTTPHeaderField:name];
        }
        [state->webview loadRequest:request];
        return NEOASTRA_OK;
    }
}
neoastra_result_t neo_platform_view_load_html(neoastra_view_t* view, const std::string& html, const std::string& base, neoastra_error_t**) noexcept {
    @autoreleasepool {
        auto* state = static_cast<uikit_view*>(view->platform);
        if (!state || !state->webview) return NEOASTRA_ERROR_NOT_INITIALIZED;
        NSURL* url = base.empty() ? nil : [NSURL URLWithString:ns_string(base)];
        [state->webview loadHTMLString:ns_string(html) baseURL:url];
        return NEOASTRA_OK;
    }
}
neoastra_result_t neo_platform_view_command(neoastra_view_t* view, uint32_t command) noexcept {
    auto* state = static_cast<uikit_view*>(view->platform);
    if (!state || !state->webview) return NEOASTRA_ERROR_NOT_INITIALIZED;
    switch (command) {
        case 0: [state->webview stopLoading]; break;
        case 1: [state->webview reload]; break;
        case 2: [state->webview reloadFromOrigin]; break;
        case 3: [state->webview goBack]; break;
        case 4: [state->webview goForward]; break;
        default: return NEOASTRA_ERROR_INVALID_ARGUMENT;
    }
    return NEOASTRA_OK;
}
neoastra_result_t neo_platform_view_evaluate(neoastra_view_t* view, const std::string& script, neoastra_string_callback_t callback, void* context, neoastra_operation_t* operation, neoastra_error_t**) noexcept {
    @autoreleasepool {
        auto* state = static_cast<uikit_view*>(view->platform);
        if (!state || !state->webview) return NEOASTRA_ERROR_NOT_INITIALIZED;
        [state->webview evaluateJavaScript:ns_string(script) completionHandler:^(id value, NSError* error) {
            neoastra_result_t requested = error ? NEOASTRA_ERROR_NATIVE_FAILURE : NEOASTRA_OK, actual{};
            neoastra_error_t* native_error = nullptr;
            if (error) neo_fail(&native_error, requested, utf8(error.localizedDescription), error.code, webkit_domain);
            std::string output = "null";
            // NSJSONSerialization raises an exception for a value without a JSON form, such as a date or a number that is not finite.
            if (value) {
                @try {
                    NSData* data = [NSJSONSerialization dataWithJSONObject:value options:NSJSONWritingFragmentsAllowed error:nil];
                    if (data) output.assign((const char*)data.bytes, data.length);
                } @catch (NSException*) { output = "null"; }
            }
            if (operation->try_complete(requested, actual)) callback(context, actual, actual == NEOASTRA_OK ? neo_string_view(output) : neoastra_string_view_t{}, native_error);
            if (native_error) native_error->release();
            operation->release();
        }];
        return NEOASTRA_OK;
    }
}
// A script of an isolated world runs in the content world of its name; one with a binding runs after the object of the binding,
// in the same script, so that no reordering of the scripts of the view separates them, and its handler exists in that world only.
neoastra_result_t neo_platform_view_add_script(neoastra_view_t* view, const std::string& script, const neoastra_script_options_t* options, neoastra_string_callback_t callback, void* context, neoastra_operation_t* operation, neoastra_error_t** error) noexcept {
    @autoreleasepool {
        auto* state = static_cast<uikit_view*>(view->platform);
        if (!state || !state->webview) return NEOASTRA_ERROR_NOT_INITIALIZED;
        auto time = options->injection_time == NEOASTRA_SCRIPT_DOCUMENT_END ? WKUserScriptInjectionTimeAtDocumentEnd : WKUserScriptInjectionTimeAtDocumentStart;
        std::string identifier = utf8([NSUUID UUID].UUIDString);
        auto* manager = state->webview.configuration.userContentController;
        NeoAstraScriptChannel* channel = nil;
        bool handler_added = false;
        // Undoes what a failure left behind: the handler of the binding and the entries of the script.
        const auto undo = [&] {
            if (channel && handler_added) remove_script_channel(state, channel);
            if (channel) channel.nativeView = nullptr;
            state->channels.erase(identifier);
            state->scripts.erase(identifier);
        };
        @try {
            try {
                WKUserScript* user_script = nil;
                if (options->isolated_world) {
                    const auto world_name = neo_string(options->world_name);
                    const auto binding = neo_string(options->binding_name);
                    WKContentWorld* world = [WKContentWorld worldWithName:ns_string(world_name)];
                    std::string source = script;
                    if (!binding.empty()) {
                        for (const auto& entry : state->channels)
                            if (entry.second->worldName == world_name && entry.second->bindingName == binding)
                                return neo_fail(error, NEOASTRA_ERROR_INVALID_STATE, "The world of the view already has a script with this binding", 0, webkit_domain);
                        channel = [NeoAstraScriptChannel new];
                        if (!channel) throw std::bad_alloc();
                        channel->worldName = world_name;
                        channel->bindingName = binding;
                        channel.world = world;
                        channel.binding = ns_string(binding);
                        source = neo_script_channel_bootstrap(binding, identifier) + script;
                    }
                    user_script = [[WKUserScript alloc] initWithSource:ns_string(source) injectionTime:time forMainFrameOnly:options->main_frame_only != 0 inContentWorld:world];
                    if (user_script && channel) {
                        [manager addScriptMessageHandler:channel contentWorld:world name:channel.binding];
                        handler_added = true;
                        channel.nativeView = view;
                    }
                } else user_script = [[WKUserScript alloc] initWithSource:ns_string(script) injectionTime:time forMainFrameOnly:options->main_frame_only != 0];
                if (!user_script) { undo(); return neo_fail(error, NEOASTRA_ERROR_NATIVE_FAILURE, "WKWebView could not create the script", 0, webkit_domain); }
                state->scripts.emplace(identifier, user_script);
                if (channel) state->channels.emplace(identifier, channel);
                [manager addUserScript:user_script];
            } catch (...) { undo(); return neo_fail(error, NEOASTRA_ERROR_NATIVE_FAILURE, "WKWebView could not add the script", 0, webkit_domain); }
        } @catch (NSException*) { undo(); return neo_fail(error, NEOASTRA_ERROR_NATIVE_FAILURE, "WKWebView refused the script or its binding", 0, webkit_domain); }
        // A script whose operation was canceled first is not handed to anyone, so it does not stay in the view either.
        const bool retained = view->retain();
        dispatch_async(dispatch_get_main_queue(), ^{
            neoastra_result_t actual{};
            const bool completed = operation->try_complete(NEOASTRA_OK, actual);
            if ((!completed || actual != NEOASTRA_OK) && retained) neo_platform_view_remove_script(view, identifier);
            if (completed) callback(context, actual, actual == NEOASTRA_OK ? neo_string_view(identifier) : neoastra_string_view_t{}, nullptr);
            operation->release();
            if (retained) view->release();
        });
        return NEOASTRA_OK;
    }
}
// Delivers a message to the binding of a script in its world of the current main-frame document.
neoastra_result_t neo_platform_view_post_script_message(neoastra_view_t* view, const std::string& identifier, const std::string& message, neoastra_error_t** error) noexcept {
    @autoreleasepool {
        auto* state = static_cast<uikit_view*>(view->platform);
        if (!state || !state->webview) return neo_fail(error, NEOASTRA_ERROR_NOT_INITIALIZED, "WKWebView view is not initialized", 0, webkit_domain);
        auto found = state->channels.find(identifier);
        if (found == state->channels.end()) return neo_fail(error, NEOASTRA_ERROR_INVALID_ARGUMENT, "No script with a binding has this identifier", 0, webkit_domain);
        NSString* text = ns_string(message);
        if (!text) return neo_fail(error, NEOASTRA_ERROR_INVALID_ARGUMENT, "The script message is not UTF-8", 0, webkit_domain);
        @try {
            [state->webview callAsyncJavaScript:@(neo_script_channel_delivery) arguments:@{@"name": found->second.binding, @"key": ns_string(found->first), @"message": text} inFrame:nil inContentWorld:found->second.world completionHandler:nil];
        } @catch (NSException*) { return neo_fail(error, NEOASTRA_ERROR_NATIVE_FAILURE, "WKWebView refused the script message", 0, webkit_domain); }
        return NEOASTRA_OK;
    }
}
neoastra_result_t neo_platform_view_remove_script(neoastra_view_t* view, const std::string& identifier) noexcept {
    @autoreleasepool {
        auto* state = static_cast<uikit_view*>(view->platform);
        if (!state || !state->webview) return NEOASTRA_ERROR_NOT_INITIALIZED;
        auto found = state->scripts.find(identifier);
        if (found == state->scripts.end()) return NEOASTRA_ERROR_INVALID_ARGUMENT;
        state->scripts.erase(found);
        if (auto channel = state->channels.find(identifier); channel != state->channels.end()) {
            NeoAstraScriptChannel* value = channel->second;
            state->channels.erase(channel);
            remove_script_channel(state, value);
        }
        auto* manager = state->webview.configuration.userContentController;
        [manager removeAllUserScripts];
        for (const auto& entry : state->scripts) [manager addUserScript:entry.second];
        return NEOASTRA_OK;
    }
}
neoastra_result_t neo_platform_view_post_message(neoastra_view_t* view, const std::string& message, bool json, neoastra_error_t**) noexcept {
    @autoreleasepool {
        auto* state = static_cast<uikit_view*>(view->platform);
        if (!state || !state->webview) return NEOASTRA_ERROR_NOT_INITIALIZED;
        std::string script;
        try { neo_append_post_script(script, message, json); } catch (...) { return NEOASTRA_ERROR_NATIVE_FAILURE; }
        [state->webview evaluateJavaScript:ns_string(script) completionHandler:nil];
        return NEOASTRA_OK;
    }
}
// A batch is one script, which dispatches the messages in order.
neoastra_result_t neo_platform_view_post_messages(neoastra_view_t* view, const neoastra_string_view_t* messages, uint32_t count, bool json, uint32_t* posted, neoastra_error_t**) noexcept {
    @autoreleasepool {
        auto* state = static_cast<uikit_view*>(view->platform);
        if (!state || !state->webview) return NEOASTRA_ERROR_NOT_INITIALIZED;
        try {
            std::string script;
            size_t size = 0;
            for (uint32_t index = 0; index < count; index++) size += static_cast<size_t>(messages[index].length) + 64;
            script.reserve(size);
            for (uint32_t index = 0; index < count; index++) neo_append_post_script(script, neo_view_text(messages[index]), json);
            [state->webview evaluateJavaScript:ns_string(script) completionHandler:nil];
        } catch (...) { return NEOASTRA_ERROR_NATIVE_FAILURE; }
        if (posted) *posted = count;
        return NEOASTRA_OK;
    }
}
neoastra_result_t neo_platform_view_get_zoom_factor(const neoastra_view_t*, double*) noexcept { return NEOASTRA_ERROR_NOT_SUPPORTED; }
neoastra_result_t neo_platform_view_set_zoom_factor(neoastra_view_t*, double) noexcept { return NEOASTRA_ERROR_NOT_SUPPORTED; }
// WebKit has no public switch for peer connections. Its PeerConnectionEnabled preference removes RTCPeerConnection and the
// interfaces that come with it from the documents a view loads afterwards, in every frame, and is reached by its key. The
// value is read back: a WebKit without the preference must not be reported as switched.
static bool set_peer_connections(WKPreferences* preferences, bool enabled) noexcept {
    @try {
        [preferences setValue:@(enabled) forKey:@"peerConnectionEnabled"];
        id value = [preferences valueForKey:@"peerConnectionEnabled"];
        return [value respondsToSelector:@selector(boolValue)] && [value boolValue] == enabled;
    } @catch (NSException*) { return false; }
}
neoastra_result_t neo_platform_view_set_setting(neoastra_view_t* view, neoastra_view_setting_t setting, bool enabled) noexcept {
    @autoreleasepool {
        auto* state = static_cast<uikit_view*>(view->platform);
        if (!state || !state->webview) return NEOASTRA_ERROR_NOT_INITIALIZED;
        switch (setting) {
            // WKWebView has no browser shortcuts, status bar, or script dialogs of its own, and a touch screen has no context
            // menu and no Tab key, so there is nothing to turn off, and enabling one reports that it is missing.
            case NEOASTRA_VIEW_SETTING_BROWSER_ACCELERATOR_KEYS:
            case NEOASTRA_VIEW_SETTING_STATUS_BAR:
            case NEOASTRA_VIEW_SETTING_DEFAULT_SCRIPT_DIALOGS:
            case NEOASTRA_VIEW_SETTING_DEFAULT_CONTEXT_MENUS:
            case NEOASTRA_VIEW_SETTING_ZOOM_CONTROLS:
            case NEOASTRA_VIEW_SETTING_TAB_FOCUSES_LINKS:
                return enabled ? NEOASTRA_ERROR_NOT_SUPPORTED : NEOASTRA_OK;
            case NEOASTRA_VIEW_SETTING_DEVTOOLS:
                if (@available(iOS 16.4, *)) { state->webview.inspectable = enabled; return NEOASTRA_OK; }
                return enabled ? NEOASTRA_ERROR_NOT_SUPPORTED : NEOASTRA_OK;
            // The requests that walk the history are refused as they come. The swipe of WKWebView is off unless a host turns it on
            // through the native view, and it stays off here.
            case NEOASTRA_VIEW_SETTING_HISTORY_NAVIGATION:
                if (!enabled) state->webview.allowsBackForwardNavigationGestures = NO;
                report_history(view, state->webview);
                return NEOASTRA_OK;
            case NEOASTRA_VIEW_SETTING_PEER_CONNECTIONS:
                return set_peer_connections(state->webview.configuration.preferences, enabled) ? NEOASTRA_OK : NEOASTRA_ERROR_NOT_SUPPORTED;
            default: return NEOASTRA_ERROR_INVALID_ARGUMENT;
        }
    }
}
// A web address that the system takes opens in its default browser, and the system reports no reason when it does not.
bool neo_platform_open_external(const std::string& uri, int64_t* native_code) noexcept {
    @autoreleasepool {
        if (native_code) *native_code = 0;
        NSURL* url = [NSURL URLWithString:ns_string(uri)];
        if (!url) return false;
        [[UIApplication sharedApplication] openURL:url options:@{} completionHandler:nil];
        return true;
    }
}
neoastra_result_t neo_platform_view_move_pointer(neoastra_view_t*, double, double) noexcept { return NEOASTRA_ERROR_NOT_SUPPORTED; }
neoastra_result_t neo_platform_view_open_devtools(neoastra_view_t* view) noexcept {
    auto* state = static_cast<uikit_view*>(view->platform);
    return !state || !state->webview ? NEOASTRA_ERROR_NOT_INITIALIZED : NEOASTRA_ERROR_NOT_SUPPORTED;
}
// WKWebView snapshots what the view shows; it has no call for the part of a document outside the viewport.
neoastra_result_t neo_platform_view_capture(neoastra_view_t* view, const neoastra_capture_options_t& options, neoastra_buffer_callback_t callback, void* context, neoastra_operation_t* operation, neoastra_error_t** error) noexcept {
    @autoreleasepool {
        auto* state = static_cast<uikit_view*>(view->platform);
        if (!state || !state->webview) return neo_fail(error, NEOASTRA_ERROR_NOT_INITIALIZED, "WKWebView view is not initialized", 0, webkit_domain);
        if (options.full_page) return neo_fail(error, NEOASTRA_ERROR_NOT_SUPPORTED, "WKWebView cannot capture a whole document", 0, webkit_domain);
        WKSnapshotConfiguration* configuration = [[WKSnapshotConfiguration alloc] init];
        if (options.region.width > 0 && options.region.height > 0) {
            // The rectangle is in the points of the view, whose origin is the top-left corner, and a CSS pixel is one point.
            const CGRect requested = CGRectIntersection(CGRectMake(options.region.x, options.region.y, options.region.width, options.region.height), state->webview.bounds);
            if (CGRectIsNull(requested) || CGRectIsEmpty(requested)) return neo_fail(error, NEOASTRA_ERROR_INVALID_ARGUMENT, "The capture region is outside the visible viewport", 0, webkit_domain);
            configuration.rect = requested;
        }
        const auto format = options.format;
        const auto quality = options.quality ? options.quality : 80u;
        [state->webview takeSnapshotWithConfiguration:configuration completionHandler:^(UIImage* image, NSError* failure) {
            @autoreleasepool {
                NSData* data = nil;
                if (image) data = format == NEOASTRA_CAPTURE_FORMAT_JPEG ? UIImageJPEGRepresentation(image, quality / 100.0) : UIImagePNGRepresentation(image);
                neoastra_result_t requested = data.length ? NEOASTRA_OK : NEOASTRA_ERROR_NATIVE_FAILURE, actual{};
                neoastra_error_t* native_error = nullptr;
                neoastra_buffer_t* buffer = nullptr;
                if (requested == NEOASTRA_OK) {
                    try {
                        const auto* bytes = static_cast<const uint8_t*>(data.bytes);
                        buffer = new neoastra_buffer(std::vector<uint8_t>(bytes, bytes + data.length));
                    } catch (...) { requested = NEOASTRA_ERROR_NATIVE_FAILURE; }
                }
                if (requested != NEOASTRA_OK) neo_fail(&native_error, requested, failure ? utf8(failure.localizedDescription) : std::string("WKWebView returned no capture"), failure ? failure.code : 0, webkit_domain);
                if (operation->try_complete(requested, actual)) {
                    callback(context, actual, actual == NEOASTRA_OK ? buffer : nullptr, actual == requested ? native_error : nullptr);
                    if (actual != NEOASTRA_OK && buffer) buffer->release();
                } else if (buffer) buffer->release();
                if (native_error) native_error->release();
                operation->release();
            }
        }];
        return NEOASTRA_OK;
    }
}
neoastra_result_t neo_platform_view_get_handle(neoastra_view_t* view, neoastra_native_handle_kind_t kind, neoastra_native_handle_t* handle) noexcept {
    if (kind != NEOASTRA_NATIVE_HANDLE_WKWEBVIEW && kind != NEOASTRA_NATIVE_HANDLE_UIKIT_UIVIEW) return NEOASTRA_ERROR_NOT_SUPPORTED;
    auto* state = static_cast<uikit_view*>(view->platform);
    if (!state || !state->webview) return NEOASTRA_ERROR_NOT_INITIALIZED;
    handle->kind = kind;
    handle->value = (__bridge void*)state->webview;
    return NEOASTRA_OK;
}
