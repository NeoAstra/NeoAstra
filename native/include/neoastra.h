#ifndef NEOASTRA_H
#define NEOASTRA_H

#include <stddef.h>
#include <stdint.h>
#include "neoastra_version.h"

/** Hard upper bound accepted for a view's incoming or outgoing message size. */
/* Matches the managed runtime's signed 32-bit byte lengths. */
#define NEOASTRA_HARD_MAXIMUM_MESSAGE_SIZE 2147483647u

#if defined(_WIN32)
# if defined(NEOASTRA_BUILD)
#  define NEOASTRA_API __declspec(dllexport)
# else
#  define NEOASTRA_API __declspec(dllimport)
# endif
# define NEOASTRA_CALL __cdecl
#else
# define NEOASTRA_API __attribute__((visibility("default")))
# define NEOASTRA_CALL
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct neoastra_app neoastra_app_t;
typedef struct neoastra_environment neoastra_environment_t;
typedef struct neoastra_profile neoastra_profile_t;
typedef struct neoastra_window neoastra_window_t;
typedef struct neoastra_view neoastra_view_t;
typedef struct neoastra_operation neoastra_operation_t;
typedef struct neoastra_decision neoastra_decision_t;
typedef struct neoastra_download neoastra_download_t;
typedef struct neoastra_error neoastra_error_t;
typedef struct neoastra_buffer neoastra_buffer_t;
typedef struct neoastra_stream neoastra_stream_t;
typedef struct neoastra_resource_request neoastra_resource_request_t;
typedef struct neoastra_resource_response neoastra_resource_response_t;
typedef struct neoastra_custom_scheme neoastra_custom_scheme_t;

typedef struct neoastra_string_view {
    const uint8_t* data;
    uint64_t length;
} neoastra_string_view_t;

typedef struct neoastra_struct_header { uint32_t size; uint32_t version; } neoastra_struct_header_t;
typedef struct neoastra_point { int32_t x; int32_t y; } neoastra_point_t;
typedef struct neoastra_size { int32_t width; int32_t height; } neoastra_size_t;
typedef struct neoastra_rect { int32_t x; int32_t y; int32_t width; int32_t height; } neoastra_rect_t;
typedef struct neoastra_color { uint8_t red; uint8_t green; uint8_t blue; uint8_t alpha; } neoastra_color_t;

typedef enum neoastra_result : int32_t {
    NEOASTRA_OK = 0,
    NEOASTRA_ERROR_UNKNOWN = -1,
    NEOASTRA_ERROR_INVALID_ARGUMENT = -2,
    NEOASTRA_ERROR_INVALID_STATE = -3,
    NEOASTRA_ERROR_NOT_SUPPORTED = -4,
    NEOASTRA_ERROR_NOT_INITIALIZED = -5,
    NEOASTRA_ERROR_ALREADY_INITIALIZED = -6,
    NEOASTRA_ERROR_WRONG_THREAD = -7,
    NEOASTRA_ERROR_CANCELED = -8,
    NEOASTRA_ERROR_TIMED_OUT = -9,
    NEOASTRA_ERROR_BACKEND_UNAVAILABLE = -10,
    NEOASTRA_ERROR_RUNTIME_UNAVAILABLE = -11,
    NEOASTRA_ERROR_NATIVE_FAILURE = -12,
    NEOASTRA_ERROR_DISPOSED = -13,
    NEOASTRA_ERROR_SECURITY = -14
} neoastra_result_t;

typedef enum neoastra_support_level : uint32_t { NEOASTRA_SUPPORT_NONE = 0, NEOASTRA_SUPPORT_NATIVE = 1, NEOASTRA_SUPPORT_EMULATED = 2, NEOASTRA_SUPPORT_LIMITED = 3 } neoastra_support_level_t;
typedef enum neoastra_app_shutdown_mode : uint32_t { NEOASTRA_APP_SHUTDOWN_EXPLICIT = 0, NEOASTRA_APP_SHUTDOWN_ON_LAST_WINDOW_CLOSED = 1, NEOASTRA_APP_SHUTDOWN_ON_MAIN_WINDOW_CLOSED = 2 } neoastra_app_shutdown_mode_t;
typedef enum neoastra_native_parent_kind : uint32_t { NEOASTRA_NATIVE_PARENT_NONE = 0, NEOASTRA_NATIVE_PARENT_WIN32_HWND = 1, NEOASTRA_NATIVE_PARENT_COCOA_NSVIEW = 2, NEOASTRA_NATIVE_PARENT_GTK_WIDGET = 3, NEOASTRA_NATIVE_PARENT_UIKIT_UIVIEW = 4, NEOASTRA_NATIVE_PARENT_ANDROID_VIEW_GROUP = 5 } neoastra_native_parent_kind_t;
typedef enum neoastra_native_handle_kind : uint32_t { NEOASTRA_NATIVE_HANDLE_NONE = 0, NEOASTRA_NATIVE_HANDLE_WIN32_HWND = 1, NEOASTRA_NATIVE_HANDLE_COCOA_NSWINDOW = 2, NEOASTRA_NATIVE_HANDLE_COCOA_NSVIEW = 3, NEOASTRA_NATIVE_HANDLE_GTK_WINDOW = 4, NEOASTRA_NATIVE_HANDLE_GTK_WIDGET = 5, NEOASTRA_NATIVE_HANDLE_WEBVIEW2_CONTROLLER = 6, NEOASTRA_NATIVE_HANDLE_WEBVIEW2_CORE = 7, NEOASTRA_NATIVE_HANDLE_WKWEBVIEW = 8, NEOASTRA_NATIVE_HANDLE_WEBKITGTK_WEBVIEW = 9, NEOASTRA_NATIVE_HANDLE_UIKIT_UIVIEW = 10, NEOASTRA_NATIVE_HANDLE_ANDROID_VIEW_GROUP = 11, NEOASTRA_NATIVE_HANDLE_ANDROID_WEBVIEW = 12 } neoastra_native_handle_kind_t;
typedef enum neoastra_window_state : uint32_t { NEOASTRA_WINDOW_NORMAL = 0, NEOASTRA_WINDOW_MINIMIZED = 1, NEOASTRA_WINDOW_MAXIMIZED = 2, NEOASTRA_WINDOW_FULLSCREEN = 3 } neoastra_window_state_t;
/** ALL_VIRTUAL_DESKTOPS shows the window on every virtual desktop (a Space of macOS); NEOASTRA_WINDOW_CAPABILITY_ALL_VIRTUAL_DESKTOPS tells where a backend has it. A library from before it refuses it as an invalid argument. */
typedef enum neoastra_window_attribute : uint32_t { NEOASTRA_WINDOW_RESIZABLE = 0, NEOASTRA_WINDOW_DECORATED = 1, NEOASTRA_WINDOW_ALWAYS_ON_TOP = 2, NEOASTRA_WINDOW_SHOW_IN_TASKBAR = 3, NEOASTRA_WINDOW_ALL_VIRTUAL_DESKTOPS = 4 } neoastra_window_attribute_t;
typedef enum neoastra_window_resize_edge : uint32_t { NEOASTRA_WINDOW_RESIZE_LEFT = 0, NEOASTRA_WINDOW_RESIZE_TOP = 1, NEOASTRA_WINDOW_RESIZE_RIGHT = 2, NEOASTRA_WINDOW_RESIZE_BOTTOM = 3, NEOASTRA_WINDOW_RESIZE_TOP_LEFT = 4, NEOASTRA_WINDOW_RESIZE_TOP_RIGHT = 5, NEOASTRA_WINDOW_RESIZE_BOTTOM_LEFT = 6, NEOASTRA_WINDOW_RESIZE_BOTTOM_RIGHT = 7 } neoastra_window_resize_edge_t;
/** Title-bar presentation. OVERLAY extends content into the title bar and keeps native window controls; HIDDEN also removes those controls. */
typedef enum neoastra_title_bar_style : uint32_t { NEOASTRA_TITLE_BAR_DEFAULT = 0, NEOASTRA_TITLE_BAR_OVERLAY = 1, NEOASTRA_TITLE_BAR_HIDDEN = 2 } neoastra_title_bar_style_t;
/** Engine-provided browser features a host can turn off. Accelerator keys cover find, print, reload, and zoom shortcuts, never text editing or the DevTools shortcut. While default script dialogs are off, alert, confirm, prompt, and beforeunload reach NEOASTRA_EVENT_SCRIPT_DIALOG_REQUESTED only and the engine shows no dialog of its own; WebView2 applies that switch to the documents it loads afterwards. With TAB_FOCUSES_LINKS the Tab key stops on links as it does on form controls: WKWebView skips links unless it is on, WebKitGTK and WebView2 stop on them, and WebView2 cannot turn it off. While HISTORY_NAVIGATION is off the view loads no document from its history: a navigation request of the kind BACK_FORWARD is refused in any frame without NEOASTRA_EVENT_NAVIGATION_REQUESTED, whatever asked for it (a mouse button, a key, a swipe, a menu, history.back() of a page), neoastra_view_go_back and neoastra_view_go_forward return NEOASTRA_ERROR_INVALID_STATE, NEOASTRA_EVENT_HISTORY_CHANGED reports no direction to go in, and the swipe that walks the history is off. A reload is not a history navigation, and the entries that a document adds for itself, with history.pushState or a fragment, load no document and stay with the page. */
typedef enum neoastra_view_setting : uint32_t { NEOASTRA_VIEW_SETTING_BROWSER_ACCELERATOR_KEYS = 0, NEOASTRA_VIEW_SETTING_DEFAULT_CONTEXT_MENUS = 1, NEOASTRA_VIEW_SETTING_DEVTOOLS = 2, NEOASTRA_VIEW_SETTING_STATUS_BAR = 3, NEOASTRA_VIEW_SETTING_ZOOM_CONTROLS = 4, NEOASTRA_VIEW_SETTING_DEFAULT_SCRIPT_DIALOGS = 5, NEOASTRA_VIEW_SETTING_TAB_FOCUSES_LINKS = 6, NEOASTRA_VIEW_SETTING_HISTORY_NAVIGATION = 7,
    /* Peer connections (WebRTC: RTCPeerConnection and the interfaces that come with it) of the documents the view loads
       from then on, in every frame. Off is held by the engine, not by a script: WKWebView (the PeerConnectionEnabled
       preference) and WebKitGTK (enable-webrtc, whose default depends on the build of WebKitGTK) take it; WebView2
       and the Android WebView have no such switch and refuse off with NEOASTRA_ERROR_NOT_SUPPORTED, as does a WebKit
       without the preference. Set it before the first navigation: a document that is already loaded keeps what it has.
       A popup view starts with the setting of its opener and has its own from then on. */
    NEOASTRA_VIEW_SETTING_PEER_CONNECTIONS = 8 } neoastra_view_setting_t;
typedef enum neoastra_option_state : uint32_t { NEOASTRA_OPTION_DEFAULT = 0, NEOASTRA_OPTION_ENABLED = 1, NEOASTRA_OPTION_DISABLED = 2 } neoastra_option_state_t;
typedef enum neoastra_script_injection_time : uint32_t { NEOASTRA_SCRIPT_DOCUMENT_START = 0, NEOASTRA_SCRIPT_DOCUMENT_END = 1 } neoastra_script_injection_time_t;
/** OPEN_EXTERNAL answers a navigation or new-window request by leaving the view where it is and handing the requested address to the system, which opens it in the default browser. Only an absolute http or https address with a host and without credentials is handed over; NEOASTRA_EVENT_EXTERNAL_OPEN_COMPLETED then tells what became of it. ALLOW_SUBFRAME answers a navigation request only: it allows the navigation in a subframe and cancels it in the main frame. Where the request came with NEOASTRA_NAVIGATION_REQUEST_FRAME_UNKNOWN, the request is sent, and the view refuses from then on every response of the origin of that address that turns out to be the document of its main frame, and shows no error page for a request of that origin that failed; an address without an origin is canceled, as is one of more than 256 such origins in a view. A library from before it refuses it as an invalid argument. */
typedef enum neoastra_decision_action : uint32_t { NEOASTRA_DECISION_DEFAULT = 0, NEOASTRA_DECISION_ALLOW = 1, NEOASTRA_DECISION_DENY = 2, NEOASTRA_DECISION_CANCEL = 3, NEOASTRA_DECISION_OPEN_EXTERNAL = 4, NEOASTRA_DECISION_DOWNLOAD = 5, NEOASTRA_DECISION_HANDLED_EXTERNAL = 6, NEOASTRA_DECISION_ALLOW_SUBFRAME = 7 } neoastra_decision_action_t;
typedef enum neoastra_decision_kind : uint32_t { NEOASTRA_DECISION_UNKNOWN = 0, NEOASTRA_DECISION_NAVIGATION = 1, NEOASTRA_DECISION_NEW_WINDOW = 2, NEOASTRA_DECISION_PERMISSION = 3, NEOASTRA_DECISION_DOWNLOAD_REQUEST = 4, NEOASTRA_DECISION_SCRIPT_DIALOG = 5, NEOASTRA_DECISION_FILE_CHOOSER = 6, NEOASTRA_DECISION_AUTHENTICATION = 7, NEOASTRA_DECISION_CERTIFICATE_ERROR = 8, NEOASTRA_DECISION_FULLSCREEN = 9, NEOASTRA_DECISION_CLIENT_CERTIFICATE = 10, NEOASTRA_DECISION_WINDOW_CLOSE = 11, NEOASTRA_DECISION_APPLICATION_QUIT = 12 } neoastra_decision_kind_t;
/** Portable reason for a native window close request. */
typedef enum neoastra_window_close_reason : uint32_t { NEOASTRA_WINDOW_CLOSE_USER = 0, NEOASTRA_WINDOW_CLOSE_OWNER = 1, NEOASTRA_WINDOW_CLOSE_APPLICATION_QUIT = 2, NEOASTRA_WINDOW_CLOSE_SESSION_END = 3, NEOASTRA_WINDOW_CLOSE_SYSTEM = 4, NEOASTRA_WINDOW_CLOSE_PROGRAMMATIC = 5 } neoastra_window_close_reason_t;
/** What became of an address that a decision sent outside the view: handed to the system, refused because it is not a web address, or not opened by the system. */
typedef enum neoastra_external_open_status : uint32_t { NEOASTRA_EXTERNAL_OPEN_OPENED = 0, NEOASTRA_EXTERNAL_OPEN_REFUSED = 1, NEOASTRA_EXTERNAL_OPEN_FAILED = 2 } neoastra_external_open_status_t;
typedef enum neoastra_script_dialog_kind : uint32_t { NEOASTRA_SCRIPT_DIALOG_ALERT = 0, NEOASTRA_SCRIPT_DIALOG_CONFIRM = 1, NEOASTRA_SCRIPT_DIALOG_PROMPT = 2, NEOASTRA_SCRIPT_DIALOG_BEFORE_UNLOAD = 3 } neoastra_script_dialog_kind_t;
typedef enum neoastra_download_state : uint32_t { NEOASTRA_DOWNLOAD_REQUESTED = 0, NEOASTRA_DOWNLOAD_IN_PROGRESS = 1, NEOASTRA_DOWNLOAD_COMPLETED = 2, NEOASTRA_DOWNLOAD_CANCELED = 3, NEOASTRA_DOWNLOAD_FAILED = 4 } neoastra_download_state_t;
typedef enum neoastra_permission_kind : uint32_t { NEOASTRA_PERMISSION_UNKNOWN = 0, NEOASTRA_PERMISSION_GEOLOCATION, NEOASTRA_PERMISSION_CAMERA, NEOASTRA_PERMISSION_MICROPHONE, NEOASTRA_PERMISSION_NOTIFICATIONS, NEOASTRA_PERMISSION_CLIPBOARD_READ, NEOASTRA_PERMISSION_CLIPBOARD_WRITE, NEOASTRA_PERMISSION_MIDI, NEOASTRA_PERMISSION_SCREEN_CAPTURE, NEOASTRA_PERMISSION_POINTER_LOCK, NEOASTRA_PERMISSION_LOCAL_FONTS, NEOASTRA_PERMISSION_FILE_SYSTEM, NEOASTRA_PERMISSION_PERSISTENT_STORAGE } neoastra_permission_kind_t;
typedef enum neoastra_process_failure_kind : uint32_t { NEOASTRA_PROCESS_FAILURE_UNKNOWN = 0, NEOASTRA_PROCESS_FAILURE_WEB_PROCESS_EXITED, NEOASTRA_PROCESS_FAILURE_BROWSER_PROCESS_EXITED, NEOASTRA_PROCESS_FAILURE_PROCESS_UNRESPONSIVE } neoastra_process_failure_kind_t;
typedef enum neoastra_event_type : uint32_t {
    NEOASTRA_EVENT_NONE = 0,
    NEOASTRA_EVENT_WINDOW_CLOSE_REQUESTED, NEOASTRA_EVENT_WINDOW_CLOSED, NEOASTRA_EVENT_WINDOW_MOVED, NEOASTRA_EVENT_WINDOW_RESIZED, NEOASTRA_EVENT_WINDOW_FOCUS_CHANGED, NEOASTRA_EVENT_WINDOW_SCALE_FACTOR_CHANGED, NEOASTRA_EVENT_WINDOW_STATE_CHANGED,
    NEOASTRA_EVENT_NAVIGATION_REQUESTED, NEOASTRA_EVENT_NAVIGATION_STARTED, NEOASTRA_EVENT_NAVIGATION_REDIRECTED, NEOASTRA_EVENT_NAVIGATION_COMMITTED, NEOASTRA_EVENT_NAVIGATION_COMPLETED, NEOASTRA_EVENT_NAVIGATION_FAILED,
    NEOASTRA_EVENT_SOURCE_CHANGED, NEOASTRA_EVENT_TITLE_CHANGED, NEOASTRA_EVENT_HISTORY_CHANGED, NEOASTRA_EVENT_LOADING_PROGRESS_CHANGED, NEOASTRA_EVENT_FAVICON_CHANGED,
    NEOASTRA_EVENT_MESSAGE_RECEIVED, NEOASTRA_EVENT_CONSOLE_MESSAGE, NEOASTRA_EVENT_NEW_WINDOW_REQUESTED, NEOASTRA_EVENT_PERMISSION_REQUESTED, NEOASTRA_EVENT_DOWNLOAD_REQUESTED, NEOASTRA_EVENT_SCRIPT_DIALOG_REQUESTED, NEOASTRA_EVENT_FILE_CHOOSER_REQUESTED, NEOASTRA_EVENT_AUTHENTICATION_REQUESTED, NEOASTRA_EVENT_CERTIFICATE_ERROR, NEOASTRA_EVENT_FULLSCREEN_REQUESTED, NEOASTRA_EVENT_WEB_PROCESS_TERMINATED,
    NEOASTRA_EVENT_DOWNLOAD_STARTED, NEOASTRA_EVENT_DOWNLOAD_PROGRESS_CHANGED, NEOASTRA_EVENT_DOWNLOAD_COMPLETED, NEOASTRA_EVENT_CLIENT_CERTIFICATE_REQUESTED,
    NEOASTRA_EVENT_APPLICATION_ACTIVATED, NEOASTRA_EVENT_APPLICATION_OPEN_FILE, NEOASTRA_EVENT_APPLICATION_OPEN_URL, NEOASTRA_EVENT_APPLICATION_SESSION_END,
    /* A view event that follows an OPEN_EXTERNAL decision: the address is the uri, the value a neoastra_external_open_status_t, and the native code what the system reported when it could not open the address. */
    NEOASTRA_EVENT_EXTERNAL_OPEN_COMPLETED,
    /* An application event, without an object, when the displays, their bounds, work areas, scales, names, or the primary one changed. */
    NEOASTRA_EVENT_DISPLAYS_CHANGED,
    /* A window event when the display that holds most of the window became another one, as neoastra_window_get_display tells. */
    NEOASTRA_EVENT_WINDOW_DISPLAY_CHANGED,
    /* A view event with a message that a script of an isolated world posted through its binding (neoastra_script_options_t
       binding_name), never one of the page: the text is the message, the uri the origin of the main frame that posted it, text2
       the name of the world, text3 the name of the binding, and the value 1 for the main frame, the only one whose messages are
       raised. Only the script of that world reaches the binding; the page and the other worlds do not see it. */
    NEOASTRA_EVENT_SCRIPT_MESSAGE_RECEIVED
} neoastra_event_type_t;
typedef enum neoastra_capability : uint32_t { NEOASTRA_CAPABILITY_CUSTOM_SCHEME = 0, NEOASTRA_CAPABILITY_SCRIPT_DOCUMENT_START, NEOASTRA_CAPABILITY_SCRIPT_DOCUMENT_END, NEOASTRA_CAPABILITY_SCRIPT_ISOLATED_WORLD, NEOASTRA_CAPABILITY_SCRIPT_ALL_FRAMES, NEOASTRA_CAPABILITY_MESSAGE_ORIGIN, NEOASTRA_CAPABILITY_MESSAGE_SUBFRAMES, NEOASTRA_CAPABILITY_PROFILE_NAMED, NEOASTRA_CAPABILITY_PROFILE_EPHEMERAL, NEOASTRA_CAPABILITY_COOKIES, NEOASTRA_CAPABILITY_CLEAR_DATA_BY_TIME, NEOASTRA_CAPABILITY_DOWNLOADS, NEOASTRA_CAPABILITY_DOWNLOAD_PAUSE, NEOASTRA_CAPABILITY_PERMISSIONS, NEOASTRA_CAPABILITY_PERMISSION_PERSISTENCE, NEOASTRA_CAPABILITY_NETWORK_OBSERVATION, NEOASTRA_CAPABILITY_NETWORK_INTERCEPTION, NEOASTRA_CAPABILITY_PRINT_DIALOG, NEOASTRA_CAPABILITY_PRINT_PDF, NEOASTRA_CAPABILITY_CAPTURE_VIEWPORT, NEOASTRA_CAPABILITY_CAPTURE_FULL_PAGE, NEOASTRA_CAPABILITY_DEVTOOLS, NEOASTRA_CAPABILITY_FIND, NEOASTRA_CAPABILITY_TRANSPARENT_BACKGROUND, NEOASTRA_CAPABILITY_COMPOSITION, NEOASTRA_CAPABILITY_ZOOM, NEOASTRA_CAPABILITY_TRACKED_POPUPS, NEOASTRA_CAPABILITY_SCRIPT_DIALOGS, NEOASTRA_CAPABILITY_FILE_CHOOSER, NEOASTRA_CAPABILITY_HTTP_AUTHENTICATION, NEOASTRA_CAPABILITY_CLIENT_CERTIFICATES, NEOASTRA_CAPABILITY_TLS_ERROR_DECISIONS, NEOASTRA_CAPABILITY_FULLSCREEN_DECISIONS, NEOASTRA_CAPABILITY_VIEW_PLACEMENT,
    /* A script of an isolated world with a binding that only that world reaches (neoastra_script_options_t binding_name),
       NEOASTRA_EVENT_SCRIPT_MESSAGE_RECEIVED, and neoastra_view_post_script_message. A backend without it refuses such a
       script with NEOASTRA_ERROR_NOT_SUPPORTED: it never gives the binding to the page instead. */
    NEOASTRA_CAPABILITY_SCRIPT_WORLD_CHANNEL } neoastra_capability_t;
/** What a backend can do with displays and the placement of windows, which neoastra_app_get_window_capability tells. DISPLAYS: the displays and the display of a window; PLACEMENT: a position given to a window is where it goes; VIRTUAL_DESKTOPS: whether a window is on the current virtual desktop, and its identifier; VIRTUAL_DESKTOP_MOVE: neoastra_window_move_to_virtual_desktop; ALL_VIRTUAL_DESKTOPS: NEOASTRA_WINDOW_ALL_VIRTUAL_DESKTOPS. */
typedef enum neoastra_window_capability : uint32_t { NEOASTRA_WINDOW_CAPABILITY_DISPLAYS = 0, NEOASTRA_WINDOW_CAPABILITY_PLACEMENT = 1, NEOASTRA_WINDOW_CAPABILITY_VIRTUAL_DESKTOPS = 2, NEOASTRA_WINDOW_CAPABILITY_VIRTUAL_DESKTOP_MOVE = 3, NEOASTRA_WINDOW_CAPABILITY_ALL_VIRTUAL_DESKTOPS = 4 } neoastra_window_capability_t;
typedef enum neoastra_log_level : uint32_t { NEOASTRA_LOG_TRACE = 0, NEOASTRA_LOG_DEBUG, NEOASTRA_LOG_INFORMATION, NEOASTRA_LOG_WARNING, NEOASTRA_LOG_ERROR, NEOASTRA_LOG_CRITICAL } neoastra_log_level_t;
typedef enum neoastra_resource_kind : uint32_t { NEOASTRA_RESOURCE_OTHER = 0, NEOASTRA_RESOURCE_DOCUMENT, NEOASTRA_RESOURCE_STYLESHEET, NEOASTRA_RESOURCE_IMAGE, NEOASTRA_RESOURCE_MEDIA, NEOASTRA_RESOURCE_FONT, NEOASTRA_RESOURCE_SCRIPT, NEOASTRA_RESOURCE_XML_HTTP_REQUEST, NEOASTRA_RESOURCE_FETCH, NEOASTRA_RESOURCE_TEXT_TRACK, NEOASTRA_RESOURCE_EVENT_SOURCE, NEOASTRA_RESOURCE_WEBSOCKET, NEOASTRA_RESOURCE_MANIFEST } neoastra_resource_kind_t;
typedef enum neoastra_resource_body_kind : uint32_t { NEOASTRA_RESOURCE_BODY_EMPTY = 0, NEOASTRA_RESOURCE_BODY_BYTES = 1, NEOASTRA_RESOURCE_BODY_FILE = 2 } neoastra_resource_body_kind_t;
typedef enum neoastra_bridge_policy : uint32_t { NEOASTRA_BRIDGE_DISABLED = 0, NEOASTRA_BRIDGE_TRUSTED_ORIGINS = 1, NEOASTRA_BRIDGE_TRUST_ENTIRE_VIEW = 2 } neoastra_bridge_policy_t;
/** Encoding of a captured view image. */
typedef enum neoastra_capture_format : uint32_t { NEOASTRA_CAPTURE_FORMAT_PNG = 0, NEOASTRA_CAPTURE_FORMAT_JPEG = 1 } neoastra_capture_format_t;

typedef uint64_t neoastra_data_kind_t;
#define NEOASTRA_DATA_COOKIES (1ull << 0)
#define NEOASTRA_DATA_CACHE (1ull << 1)
#define NEOASTRA_DATA_LOCAL_STORAGE (1ull << 2)
#define NEOASTRA_DATA_INDEXED_DB (1ull << 3)
#define NEOASTRA_DATA_SERVICE_WORKERS (1ull << 4)
#define NEOASTRA_DATA_PERMISSIONS (1ull << 5)
#define NEOASTRA_DATA_DOWNLOAD_HISTORY (1ull << 6)
#define NEOASTRA_DATA_ALL UINT64_MAX
#define NEOASTRA_PROCESS_FAILURE_KIND_MASK UINT64_C(0xffffffff)
#define NEOASTRA_PROCESS_FAILURE_CRASHED (UINT64_C(1) << 32)
#define NEOASTRA_PROCESS_FAILURE_RECREATE_VIEW (UINT64_C(1) << 33)
#define NEOASTRA_PROCESS_FAILURE_RESTART_APPLICATION (UINT64_C(1) << 34)
/* DOCUMENT_INTACT says that the main document of the view still runs: the process that failed was a GPU, utility, sandbox,
   or plugin process, or the renderer of subframes only (the kind is then UNKNOWN or WEB_PROCESS_EXITED), or the renderer of the
   document stopped answering without exiting. A failure without it ended the main document. WebView2 is the only backend that
   reports it; a library from before the bit reports every failure without it. */
#define NEOASTRA_PROCESS_FAILURE_DOCUMENT_INTACT (UINT64_C(1) << 35)
/* Bits of the value of NEOASTRA_EVENT_NAVIGATION_REQUESTED and NEOASTRA_EVENT_NEW_WINDOW_REQUESTED.
   USER_INITIATED says that the engine attributes the request to an action of the user and that it is not a redirect: WebView2 and
   WebKitGTK report the user gesture a script runs in, so a navigation that a script starts from a click handler has it; WKWebView
   only tells that the user clicked a link or pressed Enter on it, and cannot tell the redirect of such a link from the link.
   LINK_ACTIVATED says that a link was activated, which a script does as well with click() on an anchor. It is meaningful when
   LINK_ACTIVATION_REPORTED is set: WebView2 does not report it.
   The bits of NEOASTRA_NAVIGATION_REQUEST_KIND_MASK hold the kind of a navigation request: NEW_DOCUMENT for an address that the
   host, a link, a form or a script asks for, RELOAD for the document of the frame loaded again, BACK_FORWARD for an entry of the
   history. UNKNOWN is a request whose kind the engine does not tell: WebView2 tells it from the runtime 115 on, and WKWebView and
   WebKitGTK name the reload and the history navigation of a submitted form with one type that does not tell which it is. A
   library from before these bits leaves them UNKNOWN too.
   FRAME_UNKNOWN says that the engine does not tell the frame of a navigation request, and MAIN_FRAME is then set whatever the
   frame: WebKitGTK tells the frame only when the response arrives. NEOASTRA_DECISION_ALLOW_SUBFRAME answers such a request for
   an address that only a subframe may load. */
#define NEOASTRA_NAVIGATION_REQUEST_MAIN_FRAME (UINT64_C(1) << 0)
#define NEOASTRA_NAVIGATION_REQUEST_USER_INITIATED (UINT64_C(1) << 1)
#define NEOASTRA_NEW_WINDOW_REQUEST_USER_INITIATED (UINT64_C(1) << 0)
#define NEOASTRA_REQUEST_LINK_ACTIVATED (UINT64_C(1) << 2)
#define NEOASTRA_REQUEST_LINK_ACTIVATION_REPORTED (UINT64_C(1) << 3)
#define NEOASTRA_NAVIGATION_REQUEST_KIND_MASK (UINT64_C(15) << 4)
#define NEOASTRA_NAVIGATION_REQUEST_KIND_UNKNOWN (UINT64_C(0) << 4)
#define NEOASTRA_NAVIGATION_REQUEST_KIND_NEW_DOCUMENT (UINT64_C(1) << 4)
#define NEOASTRA_NAVIGATION_REQUEST_KIND_RELOAD (UINT64_C(2) << 4)
#define NEOASTRA_NAVIGATION_REQUEST_KIND_BACK_FORWARD (UINT64_C(3) << 4)
#define NEOASTRA_NAVIGATION_REQUEST_FRAME_UNKNOWN (UINT64_C(1) << 8)
/* Bits of the native_code of NEOASTRA_EVENT_PERMISSION_REQUESTED, whose value is the neoastra_permission_kind_t and whose uri is
   the origin that asks, when the backend tells it. USER_INITIATED says that an action of the user started the request, and
   CAN_PERSIST that the backend keeps an answer given with persist for the next requests of that origin. A backend that cannot
   tell either leaves the bit clear: WebView2 reports both, WKWebView and WebKitGTK neither. */
#define NEOASTRA_PERMISSION_REQUEST_USER_INITIATED (INT64_C(1) << 0)
#define NEOASTRA_PERMISSION_REQUEST_CAN_PERSIST (INT64_C(1) << 1)
/* Bits of neoastra_runtime_info_t.build_features. EXTERNAL_OPEN_CHECK says that this library hands only a web address to the
   system for an OPEN_EXTERNAL decision and raises NEOASTRA_EVENT_EXTERNAL_OPEN_COMPLETED; a library without it opens any address
   and reports nothing. HISTORY_NAVIGATION says that this library reports the kind of a navigation request and has
   NEOASTRA_VIEW_SETTING_HISTORY_NAVIGATION; a library without it reports no kind and refuses that setting as an invalid argument.
   NAVIGATION_COMMIT says that this library raises NEOASTRA_EVENT_NAVIGATION_COMMITTED when a main-frame navigation replaces the
   document, between NEOASTRA_EVENT_NAVIGATION_STARTED and the end of the navigation, and not for a navigation that leaves the document
   in place (a download, an answer without content, a stopped or superseded navigation, or a same-document navigation).
   MESSAGE_BATCH says that this library has neoastra_view_post_messages.
   DISPLAYS says that this library has the display and virtual-desktop functions, NEOASTRA_WINDOW_ALL_VIRTUAL_DESKTOPS, and raises
   NEOASTRA_EVENT_DISPLAYS_CHANGED and NEOASTRA_EVENT_WINDOW_DISPLAY_CHANGED.
   SCRIPT_WORLD_CHANNEL says that this library reads version 2 of neoastra_script_options_t, has neoastra_view_post_script_message,
   and raises NEOASTRA_EVENT_SCRIPT_MESSAGE_RECEIVED where NEOASTRA_CAPABILITY_SCRIPT_WORLD_CHANNEL is supported; a library
   without it refuses version 2 as an invalid argument.
   USER_DATA_ROOT_DELETION says that this library has neoastra_app_delete_user_data_root_async.
   PEER_CONNECTIONS says that this library has NEOASTRA_VIEW_SETTING_PEER_CONNECTIONS and that its engine turns peer connections
   off for a view (WKWebView and WebKitGTK); a library for WebView2 or the Android WebView has the setting, refuses off, and
   leaves the bit clear, and a library from before the setting refuses it as an invalid argument. The bit is the one of the
   build: a WebKit without the preference still refuses the setting, which is what tells for a view. */
#define NEOASTRA_BUILD_FEATURE_EXTERNAL_OPEN_CHECK (UINT64_C(1) << 0)
#define NEOASTRA_BUILD_FEATURE_HISTORY_NAVIGATION (UINT64_C(1) << 1)
#define NEOASTRA_BUILD_FEATURE_NAVIGATION_COMMIT (UINT64_C(1) << 2)
#define NEOASTRA_BUILD_FEATURE_MESSAGE_BATCH (UINT64_C(1) << 3)
#define NEOASTRA_BUILD_FEATURE_DISPLAYS (UINT64_C(1) << 4)
#define NEOASTRA_BUILD_FEATURE_SCRIPT_WORLD_CHANNEL (UINT64_C(1) << 5)
#define NEOASTRA_BUILD_FEATURE_USER_DATA_ROOT_DELETION (UINT64_C(1) << 6)
#define NEOASTRA_BUILD_FEATURE_PEER_CONNECTIONS (UINT64_C(1) << 7)
/* Bits of neoastra_display_info_t.flags. PRIMARY marks the one primary display. WORK_AREA_REPORTED says that the platform told
   the part of the display that the menu bar, the taskbar, the Dock, or the panels leave to windows; without it the work area is
   the bounds (GTK on Wayland). ID_PERSISTENT says that the identifier comes from the monitor and its connection and is the same
   after a restart; without it the identifier lasts for the session only. ROTATION_REPORTED says that rotation_degrees is known. */
#define NEOASTRA_DISPLAY_PRIMARY (1u << 0)
#define NEOASTRA_DISPLAY_WORK_AREA_REPORTED (1u << 1)
#define NEOASTRA_DISPLAY_ID_PERSISTENT (1u << 2)
#define NEOASTRA_DISPLAY_ROTATION_REPORTED (1u << 3)
/* Bits of neoastra_virtual_desktop_info_t.flags. CURRENT_KNOWN says that the platform told whether the window is on the current
   virtual desktop, and ON_CURRENT that it is. */
#define NEOASTRA_VIRTUAL_DESKTOP_CURRENT_KNOWN (1u << 0)
#define NEOASTRA_VIRTUAL_DESKTOP_ON_CURRENT (1u << 1)
#define NEOASTRA_CUSTOM_SCHEME_HAS_AUTHORITY (1u << 0)
#define NEOASTRA_CUSTOM_SCHEME_SECURE (1u << 1)
#define NEOASTRA_CUSTOM_SCHEME_CORS_ENABLED (1u << 2)
#define NEOASTRA_CUSTOM_SCHEME_APPLICATION (1u << 3)
#define NEOASTRA_CUSTOM_SCHEME_SERVICE_WORKERS (1u << 4)

typedef struct neoastra_native_parent { uint32_t size; uint32_t version; neoastra_native_parent_kind_t kind; void* handle; } neoastra_native_parent_t;
typedef struct neoastra_native_handle { uint32_t size; uint32_t version; neoastra_native_handle_kind_t kind; void* value; } neoastra_native_handle_t;
typedef struct neoastra_event_header { uint32_t size; uint32_t version; neoastra_event_type_t type; uint64_t sequence; uint64_t timestamp_ns; } neoastra_event_header_t;
typedef struct neoastra_event { neoastra_event_header_t header; uint64_t object_id; neoastra_string_view_t text; neoastra_string_view_t uri; uint64_t value; int64_t native_code; neoastra_decision_t* decision; neoastra_string_view_t text2; neoastra_string_view_t text3; uint64_t value2; neoastra_rect_t bounds; neoastra_download_t* download; } neoastra_event_t;
typedef struct neoastra_capability_info { uint32_t size; uint32_t version; neoastra_support_level_t support; uint32_t capability_version; uint64_t flags; neoastra_string_view_t details; } neoastra_capability_info_t;

typedef void (NEOASTRA_CALL *neoastra_dispatch_callback_t)(void* context);
typedef void (NEOASTRA_CALL *neoastra_event_callback_t)(void* context, const neoastra_event_t* event);
/* Called on the UI thread before the page gets a key chord such as Ctrl+Shift+P. A nonzero result keeps the chord from the page. */
typedef uint32_t (NEOASTRA_CALL *neoastra_key_chord_callback_t)(void* context, neoastra_string_view_t chord);
typedef void (NEOASTRA_CALL *neoastra_log_callback_t)(void* context, neoastra_log_level_t level, neoastra_string_view_t category, neoastra_string_view_t message, uint64_t thread_id, uint64_t timestamp_ns, int64_t native_code, uint64_t object_id);

typedef struct neoastra_app_options { uint32_t size; uint32_t version; neoastra_string_view_t application_name; neoastra_app_shutdown_mode_t shutdown_mode; uint32_t maximum_pending_dispatches; uint32_t reserved; neoastra_log_callback_t log_callback; void* log_context; } neoastra_app_options_t;
typedef struct neoastra_environment_options { uint32_t size; uint32_t version; neoastra_string_view_t user_data_root; neoastra_string_view_t browser_runtime_path; neoastra_string_view_t browser_arguments; neoastra_string_view_t preferred_languages; uint32_t private_mode; uint32_t custom_scheme_count; const neoastra_custom_scheme_t* custom_schemes; uint32_t custom_scheme_stride; uint32_t reserved; } neoastra_environment_options_t;
typedef struct neoastra_profile_options { uint32_t size; uint32_t version; neoastra_string_view_t name; uint32_t ephemeral; uint32_t reserved; } neoastra_profile_options_t;
typedef struct neoastra_window_options { uint32_t size; uint32_t version; neoastra_string_view_t title; neoastra_rect_t bounds; neoastra_size_t minimum_size; neoastra_size_t maximum_size; neoastra_window_t* owner; neoastra_window_state_t state; uint32_t flags; neoastra_color_t background_color; } neoastra_window_options_t;
/** Title-bar configuration and layout in logical units. A zero height selects the platform default, a zero-alpha symbol color follows the system theme, and a zero-alpha background is transparent. The insets are outputs describing space reserved for native window controls. */
typedef struct neoastra_title_bar { uint32_t size; uint32_t version; neoastra_title_bar_style_t style; int32_t height; neoastra_color_t symbol_color; neoastra_color_t background_color; int32_t left_inset; int32_t right_inset; } neoastra_title_bar_t;
typedef struct neoastra_view_options { uint32_t size; uint32_t version; neoastra_profile_t* profile; neoastra_native_parent_t parent; neoastra_window_t* window; neoastra_rect_t bounds; uint32_t fill_parent; uint32_t maximum_message_size; uint64_t decision_timeout_ms; neoastra_decision_t* popup_request; uint32_t bridge_origin_count; neoastra_bridge_policy_t bridge_policy; const neoastra_string_view_t* bridge_origins; } neoastra_view_options_t;
/* A persistent script. Version 1 ends with world_name; a caller of version 1 passes the size it knows, which ends before
   binding_name. With isolated_world, the script runs in the world named world_name, or in the world "neoastra.default" when the
   name is empty; a name has 1 to 128 ASCII letters, digits, '.', '_' or '-'. Version 2 adds binding_name: the name of a binding,
   an identifier of 1 to 64 ASCII characters that does not begin with "_neoastra", which the script finds as a global of its
   world with postMessage(string), onmessage, and addEventListener("message"). A binding needs isolated_world, a world_name,
   and main_frame_only, since only the main frame can post through it; one binding name is used once per world of a view. The
   identifier of the script names its channel to neoastra_view_post_script_message, and removing the script removes the binding. */
typedef struct neoastra_script_options { uint32_t size; uint32_t version; neoastra_script_injection_time_t injection_time; uint32_t main_frame_only; uint32_t isolated_world; neoastra_string_view_t world_name; neoastra_string_view_t binding_name; } neoastra_script_options_t;
/** View capture request. The region is in CSS pixels of the top-level document, measured from the top-left corner of the visible viewport, and is clipped to that viewport; a region without area selects the whole viewport. A nonzero full_page captures the whole document instead and ignores the region. The quality, from 1 through 100, applies to JPEG only; zero selects the backend default. */
typedef struct neoastra_capture_options { uint32_t size; uint32_t version; neoastra_capture_format_t format; uint32_t quality; uint32_t full_page; uint32_t reserved; neoastra_rect_t region; } neoastra_capture_options_t;
typedef struct neoastra_decision_response { uint32_t size; uint32_t version; neoastra_decision_action_t action; neoastra_string_view_t text; const neoastra_string_view_t* paths; uint32_t path_count; uint32_t persist; neoastra_string_view_t secondary_text; neoastra_view_t* target_view; uint32_t selected_index; uint32_t reserved; } neoastra_decision_response_t;
typedef struct neoastra_download_info { uint32_t size; uint32_t version; uint64_t id; neoastra_download_state_t state; uint32_t can_pause; neoastra_string_view_t source_uri; neoastra_string_view_t destination_path; uint64_t bytes_received; uint64_t total_bytes; neoastra_string_view_t failure_reason; } neoastra_download_info_t;
typedef struct neoastra_runtime_info { uint32_t size; uint32_t version; neoastra_string_view_t backend_name; neoastra_string_view_t backend_version; neoastra_string_view_t browser_version; neoastra_string_view_t operating_system; neoastra_string_view_t architecture; uint64_t build_features; uint32_t debug_build; uint32_t reserved; } neoastra_runtime_info_t;
typedef struct neoastra_cookie { uint32_t size; uint32_t version; neoastra_string_view_t name; neoastra_string_view_t value; neoastra_string_view_t domain; neoastra_string_view_t path; int64_t expires_unix_ms; uint32_t flags; uint32_t same_site; } neoastra_cookie_t;
/** A display, in the coordinates and units of the bounds of a window: measured from the top-left corner of the primary display with
    the vertical axis pointing down, in logical units on macOS and with GTK and in the units that the system gives the process on
    Windows (the pixels of the display for a process aware of display scaling). The work area is the part of the bounds that the
    menu bar, the taskbar, the Dock, or the panels leave to windows. The scale factor is the number of pixels of the display for one
    logical unit, as neoastra_window_get_scale_factor tells it for a window on the display. The refresh rate is in hertz, 0 when
    unknown. The identifier and the name are UTF-8. Those of neoastra_app_get_display stay valid until the next call of
    neoastra_app_get_display_count, and those of neoastra_app_get_display_at and neoastra_window_get_display until the next call of
    either, on the UI thread of the application. */
typedef struct neoastra_display_info { uint32_t size; uint32_t version; neoastra_string_view_t id; neoastra_string_view_t name; neoastra_rect_t bounds; neoastra_rect_t work_area; double scale_factor; double refresh_rate; uint32_t rotation_degrees; uint32_t flags; } neoastra_display_info_t;
/** Where a window is among the virtual desktops. The identifier is opaque UTF-8, empty when unknown, and stays valid until the next
    virtual-desktop call of the window on the UI thread. */
typedef struct neoastra_virtual_desktop_info { uint32_t size; uint32_t version; uint32_t flags; uint32_t reserved; neoastra_string_view_t id; } neoastra_virtual_desktop_info_t;
struct neoastra_resource_request { uint32_t size; uint32_t version; neoastra_string_view_t uri; neoastra_string_view_t method; neoastra_string_view_t headers; neoastra_string_view_t initiating_origin; neoastra_resource_kind_t resource_kind; uint32_t main_frame; const uint8_t* body; uint64_t body_length; };
typedef void (NEOASTRA_CALL *neoastra_context_release_callback_t)(void* context);
struct neoastra_resource_response { uint32_t size; uint32_t version; uint32_t status_code; neoastra_resource_body_kind_t body_kind; neoastra_string_view_t reason_phrase; neoastra_string_view_t headers; neoastra_string_view_t mime_type; uint64_t content_length; const uint8_t* bytes; uint64_t byte_length; neoastra_string_view_t file_path; void* release_context; neoastra_context_release_callback_t release; };
typedef neoastra_result_t (NEOASTRA_CALL *neoastra_resource_provider_callback_t)(void* context, const neoastra_resource_request_t* request, neoastra_resource_response_t* response);
struct neoastra_custom_scheme { uint32_t size; uint32_t version; neoastra_string_view_t name; uint32_t flags; uint32_t allowed_origin_count; const neoastra_string_view_t* allowed_origins; neoastra_resource_provider_callback_t resource_provider; void* resource_provider_context; neoastra_context_release_callback_t release_resource_provider_context; };

typedef void (NEOASTRA_CALL *neoastra_environment_created_callback_t)(void*, neoastra_result_t, neoastra_environment_t*, const neoastra_error_t*);
typedef void (NEOASTRA_CALL *neoastra_profile_created_callback_t)(void*, neoastra_result_t, neoastra_profile_t*, const neoastra_error_t*);
typedef void (NEOASTRA_CALL *neoastra_view_created_callback_t)(void*, neoastra_result_t, neoastra_view_t*, const neoastra_error_t*);
typedef void (NEOASTRA_CALL *neoastra_string_callback_t)(void*, neoastra_result_t, neoastra_string_view_t, const neoastra_error_t*);
typedef void (NEOASTRA_CALL *neoastra_completion_callback_t)(void*, neoastra_result_t, const neoastra_error_t*);
typedef void (NEOASTRA_CALL *neoastra_buffer_callback_t)(void*, neoastra_result_t, neoastra_buffer_t*, const neoastra_error_t*);

NEOASTRA_API uint32_t NEOASTRA_CALL neoastra_get_abi_version_major(void);
NEOASTRA_API uint32_t NEOASTRA_CALL neoastra_get_abi_version_minor(void);
NEOASTRA_API neoastra_string_view_t NEOASTRA_CALL neoastra_get_version(void);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_get_runtime_info(neoastra_runtime_info_t*, neoastra_error_t**);

#define NEOASTRA_DECLARE_LIFETIME(name) NEOASTRA_API void NEOASTRA_CALL neoastra_##name##_retain(neoastra_##name##_t*); NEOASTRA_API void NEOASTRA_CALL neoastra_##name##_release(neoastra_##name##_t*)
NEOASTRA_DECLARE_LIFETIME(app);
NEOASTRA_DECLARE_LIFETIME(environment);
NEOASTRA_DECLARE_LIFETIME(profile);
NEOASTRA_DECLARE_LIFETIME(window);
NEOASTRA_DECLARE_LIFETIME(view);
NEOASTRA_DECLARE_LIFETIME(operation);
NEOASTRA_DECLARE_LIFETIME(decision);
NEOASTRA_DECLARE_LIFETIME(download);
NEOASTRA_DECLARE_LIFETIME(error);
NEOASTRA_DECLARE_LIFETIME(buffer);
NEOASTRA_DECLARE_LIFETIME(stream);
#undef NEOASTRA_DECLARE_LIFETIME

NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_error_get_code(const neoastra_error_t*);
NEOASTRA_API int64_t NEOASTRA_CALL neoastra_error_get_native_code(const neoastra_error_t*);
NEOASTRA_API neoastra_string_view_t NEOASTRA_CALL neoastra_error_get_domain(const neoastra_error_t*);
NEOASTRA_API neoastra_string_view_t NEOASTRA_CALL neoastra_error_get_message(const neoastra_error_t*);
NEOASTRA_API const uint8_t* NEOASTRA_CALL neoastra_buffer_get_data(const neoastra_buffer_t*);
NEOASTRA_API uint64_t NEOASTRA_CALL neoastra_buffer_get_length(const neoastra_buffer_t*);
NEOASTRA_API void NEOASTRA_CALL neoastra_operation_cancel(neoastra_operation_t*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_decision_defer(neoastra_decision_t*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_decision_complete(neoastra_decision_t*, const neoastra_decision_response_t*, neoastra_error_t**);
NEOASTRA_API neoastra_decision_kind_t NEOASTRA_CALL neoastra_decision_get_kind(const neoastra_decision_t*);
NEOASTRA_API neoastra_decision_action_t NEOASTRA_CALL neoastra_decision_get_default_action(const neoastra_decision_t*);
NEOASTRA_API uint64_t NEOASTRA_CALL neoastra_decision_get_deadline_ns(const neoastra_decision_t*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_download_get_info(const neoastra_download_t*, neoastra_download_info_t*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_download_cancel(neoastra_download_t*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_download_pause(neoastra_download_t*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_download_resume(neoastra_download_t*);

NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_app_create(const neoastra_app_options_t*, neoastra_app_t**, neoastra_error_t**);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_app_attach(const neoastra_app_options_t*, neoastra_app_t**, neoastra_error_t**);
/* Must be called on the owning UI thread before an attached host stops pumping.
   Drains accepted dispatch work, rejects new work, and completes platform teardown. Idempotent after shutdown. */
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_app_detach(neoastra_app_t*, neoastra_error_t**);
NEOASTRA_API int32_t NEOASTRA_CALL neoastra_app_run(neoastra_app_t*);
NEOASTRA_API void NEOASTRA_CALL neoastra_app_quit(neoastra_app_t*, int32_t);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_app_dispatch(neoastra_app_t*, neoastra_dispatch_callback_t, void*);
/** Calls a platform service that only the native backend can reach, with a JSON request and a JSON response that the caller
    releases. Only the Android backend offers services; the other backends answer NEOASTRA_ERROR_NOT_SUPPORTED. */
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_platform_call(neoastra_string_view_t service, neoastra_string_view_t request, neoastra_buffer_t** response, neoastra_error_t** error);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_app_set_event_callback(neoastra_app_t*, neoastra_event_callback_t, void*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_app_create_window(neoastra_app_t*, const neoastra_window_options_t*, neoastra_window_t**, neoastra_error_t**);
NEOASTRA_API uint64_t NEOASTRA_CALL neoastra_app_get_window_count(const neoastra_app_t*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_app_get_window(neoastra_app_t*, uint64_t, neoastra_window_t**);
/* Reads the displays again and tells how many there are, at least one when the platform reports any. Must be called on the UI
   thread; neoastra_app_get_display then reads them, the primary one first. */
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_app_get_display_count(neoastra_app_t*, uint32_t*);
/* One of the displays that neoastra_app_get_display_count read last, by index. The info must have its size and version set.
   NEOASTRA_ERROR_INVALID_ARGUMENT for an index beyond the count. Must be called on the UI thread. */
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_app_get_display(neoastra_app_t*, uint32_t, neoastra_display_info_t*);
/* Reads the displays again and returns the one that holds the point, in the coordinates of the bounds of a window, or else the
   one nearest to it. NEOASTRA_ERROR_NOT_SUPPORTED when the platform reports no display. Must be called on the UI thread. */
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_app_get_display_at(neoastra_app_t*, neoastra_point_t, neoastra_display_info_t*);
/* What the backend can do with displays, the placement of windows, and virtual desktops. */
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_app_get_window_capability(neoastra_app_t*, neoastra_window_capability_t, neoastra_capability_info_t*);
/* The front-most window of the application whose frame (what neoastra_window_get_frame returns) holds the point, in the
   coordinates of the bounds of a window, among its visible windows that are not minimized and are on the current virtual desktop.
   The windows of other applications are not looked at. The excluded window, when not null, is passed over. The window is
   retained, or null when none holds the point. NEOASTRA_ERROR_NOT_SUPPORTED where the backend knows neither where its windows
   are nor their order (GTK). Must be called on the UI thread. */
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_app_get_window_at(neoastra_app_t*, neoastra_point_t, neoastra_window_t*, neoastra_window_t**);

NEOASTRA_API uint64_t NEOASTRA_CALL neoastra_window_get_id(const neoastra_window_t*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_window_get_bounds(const neoastra_window_t*, neoastra_rect_t*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_window_set_bounds(neoastra_window_t*, neoastra_rect_t);
/* The rectangle that the window shows on screen, in the units of its bounds: its frame with its title bar, without the borders
   of the frame that are not drawn. The bounds pair the corner of the frame with the size of the client area, so the two differ:
   on Windows the frame of a window that can be resized has borders that are not drawn on its left, right, and bottom sides, and
   on Windows and macOS a standard title bar is above the client area. With GTK the bounds are that rectangle. Must be called on
   the UI thread. */
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_window_get_frame(neoastra_window_t*, neoastra_rect_t*);
/* Display pixels per logical unit of the display the window is on: 1.5 at 150 percent, 2 on a Retina display.
   NEOASTRA_EVENT_WINDOW_SCALE_FACTOR_CHANGED reports a change, with the scale in thousandths as its value. */
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_window_get_scale_factor(const neoastra_window_t*, double*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_window_get_minimum_size(const neoastra_window_t*, neoastra_size_t*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_window_set_minimum_size(neoastra_window_t*, neoastra_size_t);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_window_get_maximum_size(const neoastra_window_t*, neoastra_size_t*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_window_set_maximum_size(neoastra_window_t*, neoastra_size_t);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_window_get_state(const neoastra_window_t*, neoastra_window_state_t*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_window_set_state(neoastra_window_t*, neoastra_window_state_t);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_window_get_attribute(const neoastra_window_t*, neoastra_window_attribute_t, uint32_t*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_window_set_attribute(neoastra_window_t*, neoastra_window_attribute_t, uint32_t);
NEOASTRA_API neoastra_string_view_t NEOASTRA_CALL neoastra_window_get_title(const neoastra_window_t*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_window_set_title(neoastra_window_t*, neoastra_string_view_t);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_window_show(neoastra_window_t*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_window_hide(neoastra_window_t*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_window_activate(neoastra_window_t*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_window_begin_drag(neoastra_window_t*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_window_begin_resize(neoastra_window_t*, neoastra_window_resize_edge_t);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_window_get_title_bar(neoastra_window_t*, neoastra_title_bar_t*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_window_set_title_bar(neoastra_window_t*, const neoastra_title_bar_t*);
/* The color a window shows before and behind its content, as the background of its browser views where the engine allows. */
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_window_set_background_color(neoastra_window_t*, neoastra_color_t);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_window_close(neoastra_window_t*);
/* Internal/backend teardown entry point. It bypasses close negotiation and is not exposed to renderers. */
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_window_force_close(neoastra_window_t*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_window_get_native_handle(neoastra_window_t*, neoastra_native_handle_kind_t, neoastra_native_handle_t*);
/* Reads the displays again and returns the one that holds most of the window, also for a hidden window: the one the platform
   says the window is on, or else the one its bounds cover most, or else the primary one. NEOASTRA_EVENT_WINDOW_DISPLAY_CHANGED
   tells when it becomes another one. NEOASTRA_ERROR_NOT_SUPPORTED when the platform reports no display. Must be called on the
   UI thread. */
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_window_get_display(neoastra_window_t*, neoastra_display_info_t*);
/* Whether the window is on the current virtual desktop and the identifier of its desktop, as far as the platform tells.
   NEOASTRA_ERROR_NOT_SUPPORTED where the platform tells neither, NEOASTRA_ERROR_INVALID_STATE while the platform tracks no
   desktop for the window (a window that was never shown). Must be called on the UI thread. */
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_window_get_virtual_desktop(neoastra_window_t*, neoastra_virtual_desktop_info_t*);
/* Moves the window to the virtual desktop of an identifier that neoastra_window_get_virtual_desktop returned.
   NEOASTRA_ERROR_NOT_SUPPORTED where the platform cannot move a window, NEOASTRA_ERROR_INVALID_ARGUMENT for an identifier of no
   desktop, NEOASTRA_ERROR_INVALID_STATE while the platform tracks no desktop for the window. Must be called on the UI thread. */
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_window_move_to_virtual_desktop(neoastra_window_t*, neoastra_string_view_t);

NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_environment_create_async(neoastra_app_t*, const neoastra_environment_options_t*, neoastra_environment_created_callback_t, void*, neoastra_operation_t**, neoastra_error_t**);
/* Deletes the website data that environments on a user-data root stored, and the store of the engine for it: on macOS 14 and
   iOS 17 and later the WebKit store that the root names, which WebKit keeps outside the root; on Windows and Linux the root
   directory with everything in it, including unrelated files. Use a dedicated directory not shared with another process.
   A root with nothing stored completes with NEOASTRA_OK. The call is refused with
   NEOASTRA_ERROR_INVALID_STATE while an environment is using the store, before anything is deleted. On
   Windows the root is moved aside before it is deleted, retrying a sharing or access error for up to 30 seconds: the
   browser process of the last environment on it exits a moment after its last view closed. A root still in use then is left
   whole, and the deletion fails with NEOASTRA_ERROR_INVALID_STATE. During deletion, creating an environment that uses the store
   fails with NEOASTRA_ERROR_INVALID_STATE. Canceling is best effort: part or all of the data can be deleted when the operation
   completes with NEOASTRA_ERROR_CANCELED. NEOASTRA_ERROR_NOT_SUPPORTED where roots have no store of their own: macOS before 14, iOS before 17, and Android. A
   library has it when it reports NEOASTRA_BUILD_FEATURE_USER_DATA_ROOT_DELETION. Must be called on the UI thread. */
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_app_delete_user_data_root_async(neoastra_app_t*, neoastra_string_view_t, neoastra_completion_callback_t, void*, neoastra_operation_t**, neoastra_error_t**);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_environment_create_profile_async(neoastra_environment_t*, const neoastra_profile_options_t*, neoastra_profile_created_callback_t, void*, neoastra_operation_t**, neoastra_error_t**);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_environment_create_view_async(neoastra_environment_t*, const neoastra_view_options_t*, neoastra_view_created_callback_t, void*, neoastra_operation_t**, neoastra_error_t**);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_environment_get_capability(const neoastra_environment_t*, neoastra_capability_t, neoastra_capability_info_t*);

NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_profile_get_cookies_async(neoastra_profile_t*, neoastra_string_view_t, neoastra_buffer_callback_t, void*, neoastra_operation_t**, neoastra_error_t**);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_profile_set_cookie_async(neoastra_profile_t*, const neoastra_cookie_t*, neoastra_completion_callback_t, void*, neoastra_operation_t**, neoastra_error_t**);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_profile_delete_cookie_async(neoastra_profile_t*, const neoastra_cookie_t*, neoastra_completion_callback_t, void*, neoastra_operation_t**, neoastra_error_t**);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_profile_clear_data_async(neoastra_profile_t*, neoastra_data_kind_t, int64_t, int64_t, neoastra_completion_callback_t, void*, neoastra_operation_t**, neoastra_error_t**);

NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_view_set_event_callback(neoastra_view_t*, neoastra_event_callback_t, void*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_view_set_bounds(neoastra_view_t*, neoastra_rect_t, uint32_t);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_view_set_visible(neoastra_view_t*, uint32_t);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_view_focus(neoastra_view_t*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_view_set_key_chord_callback(neoastra_view_t*, neoastra_key_chord_callback_t, void*);
/* Places a view with explicit bounds over a rectangle of the anchor, given in the CSS pixels of the anchor, moving it to the window of the anchor first, without reloading it. The last argument receives the resulting bounds. */
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_view_place_over(neoastra_view_t*, neoastra_view_t*, double, double, double, double, neoastra_rect_t*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_view_navigate(neoastra_view_t*, neoastra_string_view_t, neoastra_error_t**);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_view_navigate_request(neoastra_view_t*, neoastra_string_view_t, neoastra_string_view_t, neoastra_string_view_t, const uint8_t*, uint64_t, neoastra_error_t**);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_view_load_html(neoastra_view_t*, neoastra_string_view_t, neoastra_string_view_t, neoastra_error_t**);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_view_stop(neoastra_view_t*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_view_reload(neoastra_view_t*, uint32_t);
/* Go to the previous or the next entry of the history. NEOASTRA_ERROR_INVALID_STATE while NEOASTRA_VIEW_SETTING_HISTORY_NAVIGATION is off. */
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_view_go_back(neoastra_view_t*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_view_go_forward(neoastra_view_t*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_view_evaluate_script_async(neoastra_view_t*, neoastra_string_view_t, neoastra_string_callback_t, void*, neoastra_operation_t**, neoastra_error_t**);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_view_add_script_async(neoastra_view_t*, neoastra_string_view_t, const neoastra_script_options_t*, neoastra_string_callback_t, void*, neoastra_operation_t**, neoastra_error_t**);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_view_remove_script(neoastra_view_t*, neoastra_string_view_t);
/* Delivers a string to the binding of a script added with binding_name, in its world of the current main-frame document, as a
   message event with that string as data. The message is at most the maximum message size of the view. Where the engine reaches
   a world only through its last message (Android), the world has to have posted in the current document first, otherwise the
   result is NEOASTRA_ERROR_INVALID_STATE; a navigation of the main frame forgets that reply channel. An identifier that names no
   script with a binding is NEOASTRA_ERROR_INVALID_ARGUMENT, and a backend without NEOASTRA_CAPABILITY_SCRIPT_WORLD_CHANNEL
   answers NEOASTRA_ERROR_NOT_SUPPORTED. The bridge policy of the view does not apply: the binding is not the page's. */
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_view_post_script_message(neoastra_view_t*, neoastra_string_view_t script_identifier, neoastra_string_view_t message, neoastra_error_t**);
/* Posts a message to the page. With a nonzero json, the message must be one JSON value (RFC 8259), which the page receives parsed;
   anything else is refused with NEOASTRA_ERROR_INVALID_ARGUMENT. With a zero json, the page receives the message as a string. The
   WebKit backends give the message to the page as a string literal of their script, parsed by JSON.parse: it is never script. */
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_view_post_message(neoastra_view_t*, neoastra_string_view_t, uint32_t, neoastra_error_t**);
/* Posts count messages to the page in order, as neoastra_view_post_message posts each with the same json flag, in one call:
   WebView2 posts them one after the other, and WKWebView and WebKitGTK dispatch them all with one script. Every message is checked
   first, and nothing is posted when one is invalid (not UTF-8, or not JSON with a nonzero json). *posted, when not null,
   is the number of messages posted: all of them on success, those before the one the engine refused on a failure. A library
   has it when it reports NEOASTRA_BUILD_FEATURE_MESSAGE_BATCH. */
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_view_post_messages(neoastra_view_t*, const neoastra_string_view_t*, uint32_t, uint32_t, uint32_t*, neoastra_error_t**);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_view_get_zoom_factor(const neoastra_view_t*, double*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_view_set_zoom_factor(neoastra_view_t*, double);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_view_set_setting(neoastra_view_t*, neoastra_view_setting_t, uint32_t);
/* Moves the pointer of the engine over a point of the view, in CSS pixels of its main viewport, without moving the system
   cursor: hover state, :hover styles, and trusted pointer events follow. NEOASTRA_ERROR_NOT_SUPPORTED where the engine
   takes no such input. */
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_view_move_pointer(neoastra_view_t*, double, double);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_view_open_devtools(neoastra_view_t*);
/* Converts a point of the view, in CSS pixels of its main viewport as a page reports clientX and clientY, to the coordinates and
   units of the bounds of a window, and back: the bounds of the view in its window, the place of the client area of the window on
   screen, the scale of its display, and the zoom of the view are counted in. NEOASTRA_ERROR_NOT_SUPPORTED where the backend does
   not know where a window is on screen (GTK). Must be called on the UI thread. */
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_view_point_to_screen(neoastra_view_t*, double, double, double*, double*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_view_point_from_screen(neoastra_view_t*, double, double, double*, double*);
/* Completes with the encoded image of what the view currently shows. Its pixel size is the captured size in CSS pixels times the zoom and device scale of the view.
   A view that is not being drawn, such as one in a hidden window, can fail or never complete: cancel the operation to stop waiting. */
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_view_capture_async(neoastra_view_t*, const neoastra_capture_options_t*, neoastra_buffer_callback_t, void*, neoastra_operation_t**, neoastra_error_t**);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_view_get_native_handle(neoastra_view_t*, neoastra_native_handle_kind_t, neoastra_native_handle_t*);
NEOASTRA_API neoastra_result_t NEOASTRA_CALL neoastra_query_extension(const void*, neoastra_string_view_t, uint32_t, const void**);

#ifdef __cplusplus
}
#endif
#endif
