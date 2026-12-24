# Platforms and runtime dependencies

NeoAstra shows the browser engine of the platform and does not bundle one, on the desktop and on
phones. The `NeoAstra.Core` package, which the `NeoAstra` application package depends on, carries a
native library for each of these targets:

| Operating system | Architecture / RID | Browser engine | Checked with |
| --- | --- | --- | --- |
| Windows 10 and 11 | x64 / `win-x64` | WebView2 | Native tests, unit tests that drive a live browser, and the conformance harness |
| Windows 10 and 11 | ARM64 / `win-arm64` | WebView2 | Cross-built only; not run on ARM64 hardware |
| macOS 15 or later | x64 / `osx-x64` | WKWebView | Native tests and the conformance harness |
| macOS 26 or later | ARM64 / `osx-arm64` | WKWebView | Native tests, and the conformance harness on a development machine |
| Ubuntu 24.04 or later | x64 / `linux-x64` | WebKitGTK 6.0 | Native tests and the conformance harness |
| Ubuntu 24.04 or later | ARM64 / `linux-arm64` | WebKitGTK 6.0 | Native tests; no browser run |
| iOS 15 or later (preview) | ARM64 / `ios-arm64` | WKWebView | Mobile builds; the samples run by hand on an iPhone |
| iOS Simulator (preview) | ARM64 / `iossimulator-arm64` | WKWebView | Mobile builds; the samples run by hand |
| Android 7.0 (API 24) or later (preview) | ARM64 / `android-arm64` | Android System WebView | Mobile builds; the samples run by hand on a Pixel phone |
| Android 7.0 (API 24) or later (preview) | x64 / `android-x64` | Android System WebView | Mobile builds; the samples run by hand on an emulator |

Linux distributions that use musl, such as Alpine, 32-bit architectures (Android included), the iOS
Simulator on an Intel Mac, and other RIDs are not supported.

iOS and Android are a preview: they do not have every browser feature of the desktop yet, and their
APIs may still change.

[Embedding HTTPS pages](capabilities-and-security.md#embedding-https-pages) depends on the engine:
Windows, macOS and iOS identify subframe navigation targets, Linux tells the frame only when the
response arrives, and Android loads web frames without consulting the host, within the `frame-src`
policy of the page.

The engines do not offer the same features. [Known limitations](known-limitations.md) lists what
differs, and `NeoEnvironment.GetCapability` tells an application what the engine it runs on supports.

## Runtime requirements

Every desktop platform needs:

- A .NET 10 runtime, unless the application is published self-contained or with NativeAOT.
- A graphical desktop session. Application and browser operations start on the UI thread of the
  platform.

A phone needs nothing: an iOS or Android application carries its .NET runtime. To build one, install
the .NET 11 SDK and its mobile workloads, then start from the template:

```sh
dotnet workload install ios android
dotnet new install NeoAstra.Templates::<VERSION>
dotnet new neoastra-mobile -n MyApp --appIdentifier com.example.myapp --neoAstraVersion <VERSION>
```

The application targets `net11.0-ios` and `net11.0-android`, while the NeoAstra libraries stay on
.NET 10. See [the simple host on iOS and Android](application-lifecycle-and-hosting.md#the-simple-host-on-ios-and-android-preview)
and the [mobile samples](../samples/mobile/readme.md).

### Windows

- The Microsoft Edge WebView2 Runtime, installed for the architecture of the process. Windows 11
  includes it. A host can instead name a fixed-version runtime through the environment options.
- NeoAstra links the WebView2 loader statically. It does not ship the WebView2 runtime or another
  Chromium distribution.
- Nothing else: `neoastra_native.dll` carries its C and C++ runtime, so the Microsoft Visual C++
  Redistributable is not needed. The library of NeoAstra 1.7 and earlier imported it
  (`MSVCP140.dll`, `VCRUNTIME140.dll`).

### macOS

- Nothing to install: WKWebView is part of the system.
- A native library loads on the system it was built for and on later ones. The libraries of this
  package are built on macOS 15 for x64 and on macOS 26 for ARM64, so an application on Apple silicon
  needs macOS 26.
- Browser features depend on the WKWebView of the user's macOS release. Query
  `NeoEnvironment.GetCapability` before offering an optional feature.

### Linux

- Ubuntu 24.04 or later, with glibc, GTK 4, and WebKitGTK 6.0 from the distribution:
  `sudo apt-get install libgtk-4-1 libwebkitgtk-6.0-4`. APT installs libsoup 3, GLib, and the other
  libraries they need.
- An X11 or Wayland display that GTK can connect to. The backend fails to start without one.
- Another glibc distribution may work when it provides compatible GTK 4 and WebKitGTK 6.0 libraries,
  but none is checked.
- WebKitGTK runs its web process in a sandbox that needs unprivileged user namespaces. Where a system
  restricts them, pages do not load. That was met on the Ubuntu 24.04 runner of GitHub Actions, not in
  a desktop session.
- On Wayland, where the NVIDIA driver is loaded (`/sys/module/nvidia_drm` or `/proc/driver/nvidia/version`),
  on a laptop with two GPUs too, NeoAstra sets `GSK_RENDERER=gl` (`ngl` before GTK 4.20) when it starts, if
  GTK is 4.16 or later, the variable is not set or empty, and the application has not initialized GTK itself.
  GTK's Vulkan renderer, its default on Wayland, refuses the DMA-BUF frames of WebKitGTK with that driver and
  copies each frame to memory and back; X11 already draws with GL. Start the application with
  `GSK_RENDERER=vulkan` in its environment (the shell, the `.desktop` file) to keep Vulkan. The applications
  that open an address from a page do not get the variable, but the processes that the application or
  NeoAstra's desktop services start do.
- On KDE Plasma Wayland (`XDG_CURRENT_DESKTOP` names `KDE`) with WebKitGTK 2.54, a window can stop painting
  while its page runs: clicks are received but nothing changes until the window is resized. There NeoAstra sets
  `WEBKIT_DISABLE_DMABUF_RENDERER=1` when it starts, if the variable is not set. Start the application with
  `WEBKIT_DISABLE_DMABUF_RENDERER=0` to turn that off. The applications that open an address from a page do not
  get the variable that NeoAstra set, but the processes that the application or NeoAstra's desktop services
  start do.

### iOS (preview)

- iOS 15 or later. WKWebView is part of the system: nothing to install.
- A Mac with Xcode 27 to build, since the iOS workload of .NET 11 uses the iOS 27 SDK.
- The `NeoAstra.Core` package links the native library into the application for you: iOS does not let an
  application load a library of its own at run time.

### Android (preview)

- Android 7.0 (API 24) or later, on a 64-bit device or emulator.
- An up-to-date Android System WebView. The application references `Xamarin.AndroidX.WebKit`, as the
  template does.
- The Android SDK and JDK 17 or later to build, as for any .NET for Android application.
- The application declares the permissions of the features it uses, such as `POST_NOTIFICATIONS` to show
  notifications: [desktop services](desktop-services.md) says which one each feature needs.

## Troubleshooting

### The native library does not load

`NeoApplication.Run` and `NeoApplication.AttachToCurrentThread` load the native library first. NeoAstra
tries, in order, the path in the `NEOASTRA_NATIVE_LIBRARY` environment variable, the application
directory, `runtimes/<rid>/native/` below it, and the development build directories of the
repository; then the .NET runtime tries its own default places. When nothing loads, a
`NeoAstraNativeLibraryException` is thrown. Its message gives:

- the runtime identifier, architecture, and operating system of the process;
- every path tried, with what went wrong and the error of the platform loader: the text of
  `dlerror()` on Linux and macOS, the Win32 error code and its message on Windows;
- what to do, for each kind of failure that was met.

The same details are in the properties of the exception: `Probes` (one `NeoNativeLibraryProbe` for
each path, with its `Result`, `Error`, `NativeErrorCode`, `ImageArchitectures`, and
`MissingDependencies`), `Guidance`, `RuntimeIdentifier`, `ProcessArchitecture`, and
`OperatingSystemDescription`. Log the whole message: the cause is in it.

| What the message says for a path | Cause | Fix |
| --- | --- | --- |
| `not found` for every path, and `No usable neoastra_native.dll was found` | The library is not beside the application, for example in a framework-dependent build that has no RID, or a deployment that left out `runtimes/` | Reference `NeoAstra.Core` (the `NeoAstra` package references it), publish for a supported RID (`dotnet publish -r win-x64`), or set `NEOASTRA_NATIVE_LIBRARY` to the full path of the library |
| `missing dependency MSVCP140.dll, VCRUNTIME140.dll (Win32 error 126)` | Windows: the Visual C++ runtime is not installed, for a library of NeoAstra 1.7 or earlier or one built with a shared runtime | Install the [latest Microsoft Visual C++ Redistributable](https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist) for the architecture of the process, or copy the DLLs beside the application |
| `missing dependency libwebkitgtk-6.0.so.4` (or `libgtk-4.so.1`, `libjavascriptcoregtk-6.0.so.1`, `libsoup-3.0.so.0`), with `cannot open shared object file` | Linux: GTK 4 or WebKitGTK 6.0 is not installed | `sudo apt-get install libgtk-4-1 libwebkitgtk-6.0-4` on Debian and Ubuntu; `sudo dnf install gtk4 webkitgtk6.0` on Fedora, which NeoAstra does not check. `ldd libneoastra_native.so \| grep "not found"` lists every missing library |
| `version 'GLIBC_2.xx' not found` | Linux: the glibc of the system is older than the one the library was built with | Use Ubuntu 24.04 or later, or another glibc distribution of the same age |
| `Library not loaded: ...`, or `built for macOS 26.0 which is newer than running OS` | macOS: the release is older than the one the library needs | Run the `osx-x64` library on macOS 15 or later and the `osx-arm64` library on macOS 26 or later |
| `built for X64, not Arm64` (Win32 error 11 or 193 on Windows, `incompatible architecture` on macOS) | The library is for another architecture than the process, for example an x64 library in an ARM64 process | Use `runtimes/<rid of the process>/native/`, publish for the architecture of the process, or run the application with the architecture of the library |
| `not a valid Windows native library` (or macOS, Linux) | The file is empty, truncated, a text file, or a library of another operating system | Restore the file from the `NeoAstra.Core` package |
| `NeoAstra ships native libraries for ... only; this process runs as linux-musl-x64 (X64)` | The RID of the process is not supported | Run the application as one of the RIDs in the table at the top of this page |

When the library loads but its ABI or its exports do not match the managed assemblies, the message
says from which path it was loaded: replace it with the library of the same `NeoAstra.Core` version.

### The browser does not start on Windows

The WebView2 Runtime is not needed to load the native library; it is looked for when the first
browser environment is created. Without it, that operation fails with a `NeoAstraException` whose
`Code` is `NeoErrorCode.RuntimeUnavailable` and whose message is `Microsoft Edge WebView2 Runtime is
unavailable. Install the Evergreen Runtime or configure BrowserRuntimePath.` Install the
[Evergreen WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) for the
architecture of the process, or set `NeoEnvironmentOptions.BrowserRuntimePath` to a fixed-version
runtime.

### The browser does not start on Android

NeoAstra needs two features of the Android System WebView: web message listeners and document-start
scripts. On a device whose WebView is too old for them, creating the first browser environment fails
with a `NeoAstraException` whose `Code` is `NeoErrorCode.RuntimeUnavailable`. Update Android System
WebView from Google Play, or use an emulator image with Google APIs.

## How the platforms are checked

- **Native tests** run in the native workflow for every target except Windows ARM64. They cover the
  native interface, object ownership, dispatch, and teardown, and parts of the macOS and Linux
  backends.
- **Unit tests** run on Windows x64, macOS ARM64, and Linux x64 on every push. The tests that drive a
  live browser run on Windows only.
- **The conformance harness** drives a real browser view through navigation, scripts, storage,
  messaging, the request of a page for a microphone, and [browser automation](browser-automation.md). It passes on Windows 11 x64, on macOS 15
  x64, and on Ubuntu 24.04 x64, where a workflow runs it on request. Its runners have no camera, and
  only the macOS one has a microphone, so the capture of both was run on a Windows machine and that of
  a microphone also in a Linux desktop session.
- **Mobile builds**: the native workflow builds the iOS and Android libraries and checks their exports,
  and the mobile workflow builds the mobile samples and the `neoastra-mobile` template for the iOS
  Simulator and for Android. Unit tests cover the mobile services with fakes of the platform, and the
  checklist of the [mobile samples](../samples/mobile/readme.md) is run by hand on devices.

[Building and verification](building.md) has the commands to run these checks on your own machine,
and [open follow-ups](open-follow-ups.md) lists what is still to check.
