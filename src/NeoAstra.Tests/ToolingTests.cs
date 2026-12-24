// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NeoAstra.Desktop;
using NeoAstra.Rpc;
using NeoAstra.Tooling;

namespace NeoAstra.Tests;

[TestClass]
public sealed class ToolingTests
{
    [TestMethod]
    public void ToolAssembly_DoesNotReferenceNeoAstraRuntimeAssemblies()
    {
        var references = typeof(NeoProjectConfiguration).Assembly
            .GetReferencedAssemblies()
            .Select(static reference => reference.Name)
            .ToArray();

        Assert.DoesNotContain("NeoAstra", references);
        Assert.DoesNotContain("NeoAstra.Core", references);
    }

    [TestMethod]
    public void ToolRuntimeConfiguration_RollsForwardToALaterMajorRuntime()
    {
        // The build runs the tool with the runtime of the SDK that builds the application, such as .NET 11 for iOS and Android.
        var runtimeConfig = Path.ChangeExtension(typeof(NeoProjectConfiguration).Assembly.Location, ".runtimeconfig.json");
        Assert.IsTrue(File.Exists(runtimeConfig), runtimeConfig);
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(runtimeConfig));
        Assert.AreEqual("Major", document.RootElement.GetProperty("runtimeOptions").GetProperty("rollForward").GetString());
    }

    [TestMethod]
    public void ProjectConfiguration_ResolvesFromConfigDirectoryAndRedactsSecrets()
    {
        using var fixture = new ProjectFixture();
        var project = NeoProjectConfiguration.Load(fixture.ConfigurationPath);
        Assert.AreEqual(Path.Combine(fixture.Root, "Client App"), project.FrontendRoot);
        Assert.AreEqual(Path.Combine(fixture.Root, "Client App", "dist"), project.DistDirectory);
        Assert.AreEqual(new Uri("http://127.0.0.1:5173/"), project.DevUrl);
        Assert.AreEqual("pnpm", project.DevCommand.Arguments[0]);
        CollectionAssert.Contains(project.ExcludedPrefixes.ToArray(), "/api"); CollectionAssert.Contains(project.ExcludedPrefixes.ToArray(), "/_neoastra");
        var inspect = project.ToInspectJson(redactSecrets: true);
        StringAssert.Contains(inspect, "[REDACTED]");
        Assert.DoesNotContain("top-secret", inspect, StringComparison.Ordinal);
    }

    [TestMethod]
    public void ProjectConfiguration_UsesStrictFrontendConventionsWhenConfigIsAbsent()
    {
        var root = Path.Combine(Path.GetTempPath(), "neoastra-conventions-" + Guid.NewGuid().ToString("N"));
        try
        {
            var frontend = Path.Combine(root, "frontend");
            Directory.CreateDirectory(frontend);
            File.WriteAllText(Path.Combine(frontend, "package.json"), "{}");
            File.WriteAllText(Path.Combine(frontend, "package-lock.json"), "{}");
            var project = NeoProjectConfiguration.Load(Path.Combine(root, "neoastra.json"));
            Assert.AreEqual("npm", project.PackageManager);
            Assert.AreEqual(Path.Combine(frontend, "dist"), project.DistDirectory);
            Assert.AreEqual(Path.Combine(root, "obj", "neoastra", "neoastra.ts"), project.GeneratedContract);
            CollectionAssert.AreEqual(new[] { "npm", "run", "build" }, project.BuildCommand.Arguments.ToArray());

            File.WriteAllText(Path.Combine(frontend, "pnpm-lock.yaml"), "lockfileVersion: 9");
            Assert.AreEqual("configuration_lockfile", Assert.ThrowsExactly<NeoToolException>(() => NeoProjectConfiguration.Load(Path.Combine(root, "neoastra.json"))).Code);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void ProjectConfiguration_UsesStaticFrontendConventionsWithoutNode()
    {
        var root = Path.Combine(Path.GetTempPath(), "neoastra-static-conventions-" + Guid.NewGuid().ToString("N"));
        try
        {
            var frontend = Path.Combine(root, "frontend");
            Directory.CreateDirectory(frontend);
            File.WriteAllText(Path.Combine(frontend, "index.html"), "<!doctype html>");

            var project = NeoProjectConfiguration.Load(Path.Combine(root, "neoastra.json"));

            Assert.IsTrue(project.IsStaticFrontend);
            Assert.AreEqual("none", project.PackageManager);
            Assert.IsNull(project.Lockfile);
            Assert.IsNull(project.GeneratedContract);
            Assert.AreEqual(frontend, project.FrontendRoot);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void PackageManagerCommand_PrefersDirectNpmThenKnownManagersAndSupportsOverride()
    {
        var direct = NeoPackageManagerCommandResolver.Discover(
            "npm",
            Environment.CurrentDirectory,
            executable => executable == "npm");
        CollectionAssert.AreEqual(new[] { "npm" }, direct.Arguments.ToArray());

        var discoveryDirectory = Path.Combine(
            Path.GetTempPath(),
            "neoastra-package-manager-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(discoveryDirectory);
        try
        {
            var npmExecutable = OperatingSystem.IsWindows() ? "npm.cmd" : "npm";
            var fnm = NeoPackageManagerCommandResolver.Discover(
                "npm",
                discoveryDirectory,
                executable => executable == "fnm");
            CollectionAssert.AreEqual(
                new[] { "fnm", "exec", "--using=default", npmExecutable },
                fnm.Arguments.ToArray());

            File.WriteAllText(Path.Combine(discoveryDirectory, ".nvmrc"), "22\n");
            var projectVersionFnm = NeoPackageManagerCommandResolver.Discover(
                "npm",
                discoveryDirectory,
                executable => executable == "fnm");
            CollectionAssert.AreEqual(
                new[] { "fnm", "exec", npmExecutable },
                projectVersionFnm.Arguments.ToArray());
        }
        finally
        {
            Directory.Delete(discoveryDirectory, recursive: true);
        }

        var volta = NeoPackageManagerCommandResolver.Discover(
            "npm",
            Environment.CurrentDirectory,
            executable => executable == "volta");
        CollectionAssert.AreEqual(new[] { "volta", "run", "npm" }, volta.Arguments.ToArray());

        using var fixture = new ProjectFixture();
        File.WriteAllText(
            fixture.ConfigurationPath,
            File.ReadAllText(fixture.ConfigurationPath).Replace(
                "\"packageManager\": \"none\"",
                "\"packageManager\": \"npm\", \"packageManagerCommand\": [\"custom-node\", \"npm\"]",
                StringComparison.Ordinal));
        var project = NeoProjectConfiguration.Load(fixture.ConfigurationPath);
        var effective = NeoPackageManagerCommandResolver.Apply(
            project,
            new NeoCommand(["npm", "run", "build"]));
        CollectionAssert.AreEqual(
            new[] { "custom-node", "npm", "run", "build" },
            effective.Arguments.ToArray());
        CollectionAssert.AreEqual(
            new[] { "custom-node", "npm" },
            project.PackageManagerCommand.Arguments.ToArray());
    }

    [TestMethod]
    public async Task CommandLine_ProvidesGeneratedHelpAndOrderIndependentOptions()
    {
        using var fixture = new ProjectFixture();
        var help = await RunToolAsync(fixture.Root, ["--help"]);
        Assert.AreEqual(0, help.ExitCode);
        StringAssert.Contains(help.StandardOutput, "Commands:");
        StringAssert.Contains(help.StandardOutput, "frontend");

        var inspect = await RunToolAsync(
            fixture.Root,
            ["inspect", "--config", fixture.ConfigurationPath]);
        Assert.AreEqual(0, inspect.ExitCode);
        StringAssert.Contains(inspect.StandardOutput, "\"identifier\": \"dev.neoastra.fixture\"");
    }

    [TestMethod]
    public void ProjectConfiguration_RejectsUnknownDuplicateVersionAndRemoteOrigin()
    {
        using var fixture = new ProjectFixture();
        var text = File.ReadAllText(fixture.ConfigurationPath);
        File.WriteAllText(fixture.ConfigurationPath, text.Replace("\"version\": 1,", "\"version\": 2,"));
        Assert.AreEqual("configuration_version", Assert.ThrowsExactly<NeoToolException>(() => NeoProjectConfiguration.Load(fixture.ConfigurationPath)).Code);
        File.WriteAllText(fixture.ConfigurationPath, text.Replace("\"version\": 1,", "\"version\": 1, \"version\": 1,"));
        StringAssert.Contains(Assert.ThrowsExactly<NeoToolException>(() => NeoProjectConfiguration.Load(fixture.ConfigurationPath)).Code, "version");
        File.WriteAllText(fixture.ConfigurationPath, text.Replace("http://127.0.0.1:5173", "http://localhost:5173"));
        Assert.AreEqual("development_origin", Assert.ThrowsExactly<NeoToolException>(() => NeoProjectConfiguration.Load(fixture.ConfigurationPath)).Code);
        File.WriteAllText(fixture.ConfigurationPath, text.Replace("\"app\":", "\"unknown\": true, \"app\":"));
        StringAssert.Contains(Assert.ThrowsExactly<NeoToolException>(() => NeoProjectConfiguration.Load(fixture.ConfigurationPath)).Code, "unknown");
    }

    [TestMethod]
    public void ProjectSchema_HasUniqueKeysAndRepresentativeRuntimeParity()
    {
        Assert.ThrowsExactly<InvalidDataException>(() => ValidateUniqueJsonProperties(Encoding.UTF8.GetBytes("{\"value\":1,\"value\":2}")));
        var schemaPath = Path.Combine(FindRepositoryRoot(), "schemas", "neoastra-project-v1.schema.json"); var schemaBytes = File.ReadAllBytes(schemaPath); ValidateUniqueJsonProperties(schemaBytes);
        using var schema = JsonDocument.Parse(schemaBytes); var root = schema.RootElement; var frontend = root.GetProperty("properties").GetProperty("frontend").GetProperty("properties");
        Assert.AreEqual(1, frontend.EnumerateObject().Count(static property => property.NameEquals("contractCommand")));
        CollectionAssert.AreEqual(new[] { "dotnet", "build", "--no-restore" }, frontend.GetProperty("contractCommand").GetProperty("default").EnumerateArray().Select(static item => item.GetString()).ToArray());
        Assert.AreEqual("^[A-Za-z_][A-Za-z0-9_]*$", root.GetProperty("$defs").GetProperty("environmentName").GetProperty("pattern").GetString());
        var assets = root.GetProperty("properties").GetProperty("assets").GetProperty("properties");
        Assert.IsTrue(assets.GetProperty("spaRoutePrefixes").GetProperty("uniqueItems").GetBoolean()); Assert.IsTrue(assets.GetProperty("excludedPrefixes").GetProperty("uniqueItems").GetBoolean());
        Assert.AreEqual(128, assets.GetProperty("referrerPolicy").GetProperty("maxLength").GetInt32()); Assert.IsTrue(assets.GetProperty("origin").TryGetProperty("not", out _)); Assert.IsTrue(assets.GetProperty("csp").TryGetProperty("allOf", out _));

        using var fixture = new ProjectFixture(); var text = File.ReadAllText(fixture.ConfigurationPath);
        CollectionAssert.AreEqual(new[] { "dotnet", "build", "--no-restore" }, NeoProjectConfiguration.Load(fixture.ConfigurationPath).ContractCommand.Arguments.ToArray());
        AssertConfigurationRejected(text.Replace("\"TOKEN\":", "\"TOKEN-NAME\":"), "frontend_environment");
        AssertConfigurationRejected(text.Replace("\"csp\":", "\"spaRoutePrefixes\": [\"/notes\", \"/notes\"], \"csp\":"), "spaRoutePrefixes");
        AssertConfigurationRejected(text.Replace("\"cacheHashedAssets\": true,", $"\"cacheHashedAssets\": true, \"referrerPolicy\": \"{new string('x', 129)}\","), "referrerPolicy");
        AssertConfigurationRejected(text.Replace("app://fixture", "http://fixture"), "origin");
        AssertConfigurationRejected(text.Replace("default-src 'self'", "default-src *"), "csp");

        void AssertConfigurationRejected(string json, string codeFragment) { File.WriteAllText(fixture.ConfigurationPath, json); StringAssert.Contains(Assert.ThrowsExactly<NeoToolException>(() => NeoProjectConfiguration.Load(fixture.ConfigurationPath)).Code, codeFragment); }
    }

    [TestMethod]
    public void RpcArtifacts_AreOutputOnlyForApplicationsThatShipThem()
    {
        // A mobile application does not ship the contract files, and the iOS SDK warns for each file without a place in its bundle.
        var targets = System.Xml.Linq.XDocument.Load(Path.Combine(FindRepositoryRoot(), "src", "NeoAstra", "Build", "Sdk", "NeoAstra.Build.targets"));
        var collect = targets.Descendants("Target").Single(static target => (string?)target.Attribute("Name") == "NeoAstraCollectRpcArtifacts");
        var items = collect.Elements("ItemGroup").Single();
        Assert.AreEqual("'$(TargetPlatformIdentifier)' != 'ios' and '$(TargetPlatformIdentifier)' != 'android'", (string?)items.Attribute("Condition"));
        Assert.AreEqual(3, items.Elements("ContentWithTargetPath").Count());
    }

    [TestMethod]
    public void PurchasesBridge_IsCheckedInAndBuiltOnlyOnRequest()
    {
        // A desktop build on macOS needs no iOS SDK, and a package packed on Windows carries the bridge that the native workflow
        // built, or fails: without it every iOS application of the package would fail to build.
        var root = FindRepositoryRoot();
        var project = System.Xml.Linq.XDocument.Load(Path.Combine(root, "src", "NeoAstra.Purchases", "NeoAstra.Purchases.csproj"));
        Assert.AreEqual("$(MSBuildThisFileDirectory)xcframework/NeoAstraPurchases.xcframework", (string)project.Descendants("NeoAstraPurchasesAppleFramework").Single());
        var build = project.Descendants("Target").Single(static target => (string?)target.Attribute("Name") == "NeoAstraBuildApplePurchases");
        StringAssert.StartsWith((string?)build.Attribute("Condition"), "'$(NeoAstraBuildApplePurchases)' == 'true'");
        var collect = project.Descendants("Target").Single(static target => (string?)target.Attribute("Name") == "NeoAstraCollectApplePurchases");
        Assert.AreEqual("!Exists('$(NeoAstraPurchasesAppleFramework)/Info.plist')", (string?)collect.Element("Error")!.Attribute("Condition"));
        var targets = System.Xml.Linq.XDocument.Load(Path.Combine(root, "src", "NeoAstra.Purchases", "Build", "NeoAstra.Purchases.targets"));
        Assert.AreEqual("$(MSBuildThisFileDirectory)../xcframework/NeoAstraPurchases.xcframework", (string)targets.Descendants("NeoAstraPurchasesAppleFramework").Single());
    }

    [TestMethod]
    public void AndroidAssets_AreLinkedWithTheSeparatorThatTheAndroidBuildStrips()
    {
        // The Android build removes the Assets prefix of a link only when the separator of the platform follows it: a link
        // written as Assets/neoastra/ kept an Assets folder in an APK built on Windows, and NeoApp did not find the assets.
        var targets = System.Xml.Linq.XDocument.Load(Path.Combine(FindRepositoryRoot(), "src", "NeoAstra", "Build", "Sdk", "NeoAstra.Build.targets"));
        var add = targets.Descendants("Target").Single(static target => (string?)target.Attribute("Name") == "NeoAstraAddAssetsToMobilePackage");
        var link = (string)add.Descendants("AndroidAsset").Single().Element("Link")!;
        Assert.AreEqual("$(_NeoAstraAndroidAssetLinkRoot)%(RecursiveDir)%(Filename)%(Extension)", link);
        var root = (string)add.Descendants("_NeoAstraAndroidAssetLinkRoot").Single();
        Assert.AreEqual("$(MonoAndroidAssetsPrefix)$(_NeoAstraAndroidAssetSeparator)neoastra$(_NeoAstraAndroidAssetSeparator)", root);
        Assert.AreEqual("$([System.IO.Path]::DirectorySeparatorChar)", (string)add.Descendants("_NeoAstraAndroidAssetSeparator").Single());
    }

    [TestMethod]
    public void Package_ShipsTheToolWithEveryAssemblyOfItsOutput()
    {
        // The package listed the assemblies of the tool by name and missed System.Diagnostics.DiagnosticSource, which a
        // dependency brought in a newer version than the framework. The host then gives the tool no copy of it at all, and
        // the tool failed on Linux and macOS when it started the package manager.
        var project = System.Xml.Linq.XDocument.Load(Path.Combine(FindRepositoryRoot(), "src", "NeoAstra", "NeoAstra.csproj"));
        var collect = project.Descendants("Target").Single(static target => (string?)target.Attribute("Name") == "NeoAstraCollectPackagedTool");
        var files = ((string)collect.Descendants("TfmSpecificPackageFile").Single().Attribute("Include")!)
            .Split(';').Select(static file => file.Trim().Split('\\')[^1]).ToArray();
        CollectionAssert.AreEquivalent(new[] { "*.dll", "NeoAstra.Tool.deps.json", "NeoAstra.Tool.runtimeconfig.json" }, files);
    }

    [TestMethod]
    public void CorePackage_DeclaresEveryImportedExportForIOSAndShipsItsMobileTargets()
    {
        var root = FindRepositoryRoot();
        var generated = File.ReadAllText(Path.Combine(root, "src", "NeoAstra.Core", "Generated", "Interop", "NativeMethods.Generated.cs"));
        var imported = System.Text.RegularExpressions.Regex.Matches(generated, "EntryPoint = \"(neoastra_[A-Za-z0-9_]+)\"").Select(static match => match.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        var symbols = System.Xml.Linq.XDocument.Load(Path.Combine(root, "src", "NeoAstra.Core", "Build", "Sdk", "NeoAstra.Core.NativeSymbols.props"));
        var declared = symbols.Descendants("ReferenceNativeSymbol").Select(static item => (string)item.Attribute("Include")!).ToHashSet(StringComparer.Ordinal);
        Assert.IsNotEmpty(imported);
        Assert.IsTrue(imported.SetEquals(declared), "Run NeoAstra.CodeGen: the iOS symbol list does not match the generated imports.");

        var project = System.Xml.Linq.XDocument.Load(Path.Combine(root, "src", "NeoAstra.Core", "NeoAstra.Core.csproj"));
        var packaged = project.Descendants("None").Select(static item => (string?)item.Attribute("PackagePath")).ToArray();
        CollectionAssert.Contains(packaged, "buildTransitive/NeoAstra.Core.targets");
        CollectionAssert.Contains(packaged, "buildTransitive/NeoAstra.Core.NativeSymbols.props");
        Assert.IsTrue(File.Exists(Path.Combine(root, "native", "src", "android", "java", "com", "neoastra", "backend", "NeoAstraInitializer.java")));
    }

    [TestMethod]
    public void AndroidEdgeToEdge_IsAnOptInThatTheTargetsMergeIntoTheManifest()
    {
        // NeoAstraAndroidEdgeToEdge=true merges an application meta-data entry, which the window reads to draw under the system
        // bars; without it the window keeps clear of them, as before.
        var root = FindRepositoryRoot();
        var targets = System.Xml.Linq.XDocument.Load(Path.Combine(root, "src", "NeoAstra.Core", "Build", "Sdk", "NeoAstra.Core.targets"));
        var overlay = targets.Descendants("AndroidManifestOverlay").Single(static item => ((string)item.Attribute("Include")!).Contains("edgetoedge/AndroidManifest.xml", StringComparison.Ordinal));
        StringAssert.Contains((string?)overlay.Parent!.Attribute("Condition"), "'$(NeoAstraAndroidEdgeToEdge)' == 'true'");

        const string Key = "com.neoastra.window.edgeToEdge";
        var manifest = File.ReadAllText(Path.Combine(root, "native", "src", "android", "java", "edgetoedge", "AndroidManifest.xml"));
        StringAssert.Contains(manifest, $"android:name=\"{Key}\"");
        StringAssert.Contains(manifest, "android:value=\"true\"");
        var window = File.ReadAllText(Path.Combine(root, "native", "src", "android", "java", "com", "neoastra", "backend", "NeoAstraWindow.java"));
        StringAssert.Contains(window, $"\"{Key}\"");
    }

    [TestMethod]
    public void AndroidEdgeToEdge_KeepsClearOfTheSystemBarsWithAWebViewThatDoesNotReportThem()
    {
        // A WebView before Chromium 136 reports only display cutouts as env(safe-area-inset-*), not the system bars, on every
        // version of Android (Android 15 and 16 emulators with WebView 124 and 133), so a page drawn under them would lie under
        // the navigation bar: the opt-in takes effect only with a WebView that reports them.
        var root = FindRepositoryRoot();
        var window = File.ReadAllText(Path.Combine(root, "native", "src", "android", "java", "com", "neoastra", "backend", "NeoAstraWindow.java"));
        StringAssert.Contains(window, "static final int EDGE_TO_EDGE_WEBVIEW = 136;");
        var method = window[window.IndexOf("private static boolean edgeToEdge(Activity activity)", StringComparison.Ordinal)..];
        method = method[..method.IndexOf("\n    }", StringComparison.Ordinal)];
        StringAssert.Contains(method, "if (webViewMajorVersion(activity) < EDGE_TO_EDGE_WEBVIEW) return false;");
        // AwDisplayCutoutController.maybeCreate returns null before Android 9, even with Chromium 136 or later.
        StringAssert.Contains(method, "if (Build.VERSION.SDK_INT < 28) return false;");
    }

    [TestMethod]
    public void AndroidWindow_GivesTheBarsTheirAppearanceThroughTheFlagsOfTheDecorViewUpToAndroid11()
    {
        // Android 11 lets the flags of the decor view override the appearance of the insets controller: Fire OS showed white
        // symbols over a light page drawn under its bars. The light navigation bar applies only under such a window, since the
        // bar keeps the color of the theme otherwise.
        var root = FindRepositoryRoot();
        var window = File.ReadAllText(Path.Combine(root, "native", "src", "android", "java", "com", "neoastra", "backend", "NeoAstraWindow.java"));
        StringAssert.Contains(window, "underSystemBars ? WindowInsetsController.APPEARANCE_LIGHT_NAVIGATION_BARS : 0");
        StringAssert.Contains(window, "Build.VERSION.SDK_INT >= 23 && Build.VERSION.SDK_INT <= 30");
        StringAssert.Contains(window, "underSystemBars && Build.VERSION.SDK_INT >= 26 ? View.SYSTEM_UI_FLAG_LIGHT_NAVIGATION_BAR : 0");
    }

    [TestMethod]
    public void AndroidKeyboardOverlay_KeepsTheInsetsListenerOfChromium()
    {
        // Up to Android 11 Chromium reads the safe area through a listener of its own on the WebView; a listener that NeoAstra set
        // there replaced it, and the page read 0 for the system bars (Fire OS on Android 11). The WebView filters the keyboard out
        // of its insets as they arrive instead.
        var root = FindRepositoryRoot();
        var backend = Path.Combine(root, "native", "src", "android", "java", "com", "neoastra", "backend");
        foreach (var file in Directory.GetFiles(backend, "*.java"))
            Assert.IsFalse(File.ReadAllText(file).Contains("webView.setOnApplyWindowInsetsListener", StringComparison.Ordinal), $"{Path.GetFileName(file)} replaces the insets listener of Chromium.");
        var keyboard = File.ReadAllText(Path.Combine(backend, "NeoAstraKeyboard.java"));
        StringAssert.Contains(keyboard, "public WindowInsets dispatchApplyWindowInsets(WindowInsets insets)");
        StringAssert.Contains(File.ReadAllText(Path.Combine(backend, "NeoAstraWebHost.java")), "new NeoAstraKeyboard.InsetsWebView(");
    }

    [TestMethod]
    public void AndroidKeyboardOverlay_IsAnOptInThatTheTargetsMergeIntoTheManifest()
    {
        // NeoAstraAndroidKeyboardOverlay=true merges an application meta-data entry, which a view reads to keep the window from
        // panning and to tell the page the height of the keyboard; without it Android pans the window, as before.
        var root = FindRepositoryRoot();
        var targets = System.Xml.Linq.XDocument.Load(Path.Combine(root, "src", "NeoAstra.Core", "Build", "Sdk", "NeoAstra.Core.targets"));
        var overlay = targets.Descendants("AndroidManifestOverlay").Single(static item => ((string)item.Attribute("Include")!).Contains("keyboardoverlay/AndroidManifest.xml", StringComparison.Ordinal));
        StringAssert.Contains((string?)overlay.Parent!.Attribute("Condition"), "'$(NeoAstraAndroidKeyboardOverlay)' == 'true'");

        const string Key = "com.neoastra.webview.keyboardOverlay";
        var manifestPath = Path.Combine(root, "native", "src", "android", "java", "keyboardoverlay", "AndroidManifest.xml");
        System.Xml.Linq.XDocument.Load(manifestPath); // The manifest merger rejects a file that is not XML, such as "--" in a comment.
        var manifest = File.ReadAllText(manifestPath);
        StringAssert.Contains(manifest, $"android:name=\"{Key}\"");
        StringAssert.Contains(manifest, "android:value=\"true\"");
        var keyboard = File.ReadAllText(Path.Combine(root, "native", "src", "android", "java", "com", "neoastra", "backend", "NeoAstraKeyboard.java"));
        StringAssert.Contains(keyboard, $"\"{Key}\"");
        StringAssert.Contains(keyboard, "SOFT_INPUT_ADJUST_NOTHING");
        StringAssert.Contains(keyboard, "--neoastra-keyboard-height");
        StringAssert.Contains(keyboard, "navigator.virtualKeyboard.overlaysContent=true");
        StringAssert.Contains(File.ReadAllText(Path.Combine(root, "native", "src", "android", "java", "com", "neoastra", "backend", "NeoAstraWebHost.java")), "NeoAstraKeyboard.attach(");
    }

    [TestMethod]
    public void AndroidFileInputs_GiveThePageReadableCopiesAndAPhotoOfTheCamera()
    {
        // A file input with the capture attribute opens the camera, which needs a content address to write the photo to: the
        // targets merge a file provider and its paths into every Android application, and the host shares only its camera folder.
        var root = FindRepositoryRoot();
        var targets = System.Xml.Linq.XDocument.Load(Path.Combine(root, "src", "NeoAstra.Core", "Build", "Sdk", "NeoAstra.Core.targets"));
        var resource = targets.Descendants("AndroidResource").Single(static item => ((string)item.Attribute("Include")!).EndsWith("xml/neoastra_file_paths.xml", StringComparison.Ordinal));
        Assert.AreEqual("'$(_NeoAstraTargetPlatform)' == 'android'", (string?)resource.Parent!.Attribute("Condition"));
        Assert.AreEqual("Resources/xml/neoastra_file_paths.xml", (string?)resource.Attribute("Link"));

        var java = Path.Combine(root, "native", "src", "android", "java");
        var manifest = System.Xml.Linq.XDocument.Load(Path.Combine(java, "AndroidManifest.xml"));
        System.Xml.Linq.XNamespace android = "http://schemas.android.com/apk/res/android";
        var provider = manifest.Descendants("provider").Single(item => (string?)item.Attribute(android + "name") == "androidx.core.content.FileProvider");
        Assert.AreEqual("${applicationId}.neoastra.files", (string?)provider.Attribute(android + "authorities"));
        Assert.AreEqual("false", (string?)provider.Attribute(android + "exported"));
        Assert.AreEqual("@xml/neoastra_file_paths", (string?)provider.Element("meta-data")!.Attribute(android + "resource"));

        var paths = System.Xml.Linq.XDocument.Load(Path.Combine(java, "xml", "neoastra_file_paths.xml"));
        var cache = paths.Root!.Elements().Single();
        Assert.AreEqual("cache-path", cache.Name.LocalName);
        Assert.AreEqual("neoastra-camera/", (string?)cache.Attribute("path"));

        var host = File.ReadAllText(Path.Combine(java, "com", "neoastra", "backend", "NeoAstraWebHost.java"));
        StringAssert.Contains(host, "parameters.isCaptureEnabled()");
        StringAssert.Contains(host, "MediaStore.ACTION_IMAGE_CAPTURE");
        StringAssert.Contains(host, "\".neoastra.files\"");
        StringAssert.Contains(host, "\"neoastra-camera\"");
        // A chosen document is copied while the result activity still holds its read permission.
        StringAssert.Contains(host, "copyChosen(context, parseChosen(resultCode, data))");
        // A multiple choice comes in the ClipData of the result, which parseResult of the platform drops.
        StringAssert.Contains(host, "data.getClipData()");
        StringAssert.Contains(host, "\"neoastra-chooser\"");
    }

    [TestMethod]
    [DataRow("NeoAstraIOSHideFormAccessoryBar", "hide-form-accessory-bar.plist", "com.neoastra.webview.hideFormAccessoryBar")]
    [DataRow("NeoAstraIOSKeyboardWithoutUserAction", "keyboard-without-user-action.plist", "com.neoastra.webview.keyboardWithoutUserAction")]
    [DataRow("NeoAstraIOSKeyboardOverlay", "keyboard-overlay.plist", "com.neoastra.webview.keyboardOverlay")]
    public void IOSKeyboardSwitch_IsAnOptInThatTheTargetsMergeIntoTheInfoPlist(string property, string file, string key)
    {
        // Each switch merges an Info.plist entry, which the iOS backend reads when it creates a view; without it the keyboard of
        // the WKWebView behaves as before. The package carries the entries beside its build files.
        var root = FindRepositoryRoot();
        var targets = System.Xml.Linq.XDocument.Load(Path.Combine(root, "src", "NeoAstra.Core", "Build", "Sdk", "NeoAstra.Core.targets"));
        var manifest = targets.Descendants("PartialAppManifest").Single(item => ((string)item.Attribute("Include")!).EndsWith(file, StringComparison.Ordinal));
        Assert.AreEqual($"'$({property})' == 'true'", (string?)manifest.Attribute("Condition"));
        StringAssert.Contains((string?)manifest.Parent!.Attribute("Condition"), "'$(_NeoAstraTargetPlatform)' == 'ios'");

        var plist = File.ReadAllText(Path.Combine(root, "native", "src", "ios", "manifest", file));
        StringAssert.Contains(plist, $"<key>{key}</key>");
        StringAssert.Contains(plist, "<true/>");
        var backend = File.ReadAllText(Path.Combine(root, "native", "src", "ios", "uikit_backend.mm"));
        StringAssert.Contains(backend, $"@\"{key}\"");
        var project = System.Xml.Linq.XDocument.Load(Path.Combine(root, "src", "NeoAstra.Core", "NeoAstra.Core.csproj"));
        Assert.IsTrue(project.Descendants("None").Any(static item => (string?)item.Attribute("PackagePath") == "ios/%(Filename)%(Extension)"));
    }

    [TestMethod]
    public void PackagedToolReference_DoesNotTakeTheRuntimeIdentifierOfTheApplication()
    {
        // An application built for a runtime identifier without an apphost, such as iossimulator-arm64, passes it as a global
        // property; the tool runs on the build machine and must be built without it.
        var project = System.Xml.Linq.XDocument.Load(Path.Combine(FindRepositoryRoot(), "src", "NeoAstra", "NeoAstra.csproj"));
        var reference = project.Descendants("ProjectReference").Single(static item => ((string?)item.Attribute("Include"))?.EndsWith("NeoAstra.Tool.csproj", StringComparison.Ordinal) == true);
        var removed = ((string?)reference.Attribute("GlobalPropertiesToRemove") ?? string.Empty).Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        CollectionAssert.Contains(removed, "RuntimeIdentifier");
        CollectionAssert.Contains(removed, "SelfContained");
        // The restore still gives the tool the runtime identifier of the application, so it never downloads the apphost of the
        // build machine; the targets run the tool as its assembly, so it has none to miss.
        var tool = System.Xml.Linq.XDocument.Load(Path.Combine(FindRepositoryRoot(), "src", "NeoAstra.Tool", "NeoAstra.Tool.csproj"));
        Assert.AreEqual("false", tool.Descendants("UseAppHost").SingleOrDefault()?.Value);
    }

    [TestMethod]
    public void CapabilityCommand_ResolvesMobilePlatformsAndRejectsUnknownOnes()
    {
        var root = Path.Combine(Path.GetTempPath(), "neoastra-capability-platforms-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var catalog = Path.Combine(root, "catalog.json");
            var capabilities = Path.Combine(root, "capabilities.json");
            File.WriteAllText(catalog, """{"version":1,"permissions":[{"id":"documents:open","version":1,"commands":["documents.open"],"risk":"sensitive","scopeFamily":"none","platforms":["ios","android"]}]}""");
            File.WriteAllText(capabilities, """{"$schema":"neoastra-capabilities-v1.schema.json","version":1,"capabilities":[{"id":"main","views":["main"],"platforms":["ios"],"permissions":["documents:open"]}]}""");
            var error = Console.Error;
            using var captured = new StringWriter();
            Console.SetError(captured);
            try
            {
                foreach (var platform in new[] { "ios", "android" })
                {
                    var output = Path.Combine(root, platform + ".resolved.json");
                    Assert.AreEqual(0, global::NeoAstra.Tool.CapabilityCommand.Resolve(capabilities, catalog, platform, "Release", output), captured.ToString());
                    using var document = JsonDocument.Parse(File.ReadAllText(output));
                    Assert.AreEqual(platform == "ios" ? 1 : 0, document.RootElement.GetProperty("capabilities").GetArrayLength());
                }

                Assert.AreEqual(1, global::NeoAstra.Tool.CapabilityCommand.Resolve(capabilities, catalog, "tvos", "Release", Path.Combine(root, "tvos.resolved.json")));
            }
            finally { Console.SetError(error); }
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void AdvancedCapabilities_ResolveForReleaseAndRestrictThePreviewView()
    {
        var root = FindRepositoryRoot(); var bytes = File.ReadAllBytes(Path.Combine(root, "samples", "NeoAstra.Sample.Advanced", "capabilities", "main.json"));
        var catalog = new NeoPermissionCatalogBuilder()
            .AddNeoAstraDesktopPermissions()
            .Build();
        var platform = OperatingSystem.IsWindows() ? NeoCapabilityPlatform.Windows : OperatingSystem.IsMacOS() ? NeoCapabilityPlatform.MacOS : NeoCapabilityPlatform.Linux;
        var manifest = NeoCapabilityManifest.Resolve(bytes, catalog, new() { Platform = platform, Release = true, Profile = NeoSecurityProfile.ProductionLocalApp });
        NeoRpcContext Context(string view) => new(new NeoRpcSessionIdentity(view, "reference-session") { WholeViewTrust = true, Platform = platform }, null, true, "reference-correlation", default, null!, null, null);
        var main = manifest.Match(new(Context("main"), "tour.hello", "tour:read", false, default));
        var allowedDesktop = manifest.Match(new(Context("preview"), "desktop.system.theme", "system-info:theme", false, default));
        var deniedDesktop = manifest.Match(new(Context("preview"), "desktop.system.metadata", "system-info:metadata", false, default));
        Assert.IsFalse(main.Allowed); Assert.AreEqual(NeoCapabilityDecisionCodes.NoMatchingCapability, main.Code);
        Assert.IsTrue(allowedDesktop.Allowed); Assert.AreEqual(NeoCapabilityDecisionCodes.Allowed, allowedDesktop.Code);
        Assert.IsFalse(deniedDesktop.Allowed); Assert.AreEqual(NeoCapabilityDecisionCodes.PermissionMissing, deniedDesktop.Code);
    }

    [TestMethod]
    public void OriginPolicy_RequiresExactIpLoopbackUnlessExplicitlyOptedIn()
    {
        Assert.AreEqual("127.0.0.1", NeoOriginPolicy.ValidateDevelopmentUrl("http://127.0.0.1:5173", false).Host);
        Assert.AreEqual("[::1]", NeoOriginPolicy.ValidateDevelopmentUrl("http://[::1]:5173", false).Host);
        Assert.ThrowsExactly<NeoToolException>(() => NeoOriginPolicy.ValidateDevelopmentUrl("http://127.0.0.2:5173", false));
        Assert.ThrowsExactly<NeoToolException>(() => NeoOriginPolicy.ValidateDevelopmentUrl("http://localhost:5173", true));
        Assert.AreEqual("192.0.2.1", NeoOriginPolicy.ValidateDevelopmentUrl("http://192.0.2.1:5173", true).Host);
    }

    [TestMethod]
    public void ProductionBuildPolicy_RejectsImplicitPackageInstallation()
    {
        using var fixture = new ProjectFixture(); var text = File.ReadAllText(fixture.ConfigurationPath).Replace("\"packageManager\": \"none\"", "\"packageManager\": \"pnpm\"");
        File.WriteAllText(fixture.ConfigurationPath, text.Replace("[\"pnpm\", \"build\"]", "[\"pnpm\", \"--silent\", \"install\"]"));
        Assert.AreEqual("implicit_install", Assert.ThrowsExactly<NeoToolException>(() => NeoCommandPolicy.EnsureProductionBuildDoesNotInstall(NeoProjectConfiguration.Load(fixture.ConfigurationPath))).Code);
    }

    [TestMethod]
    public async Task Init_ValidatesBeforeMutationAndAtomicallyPreservesForcedBackup()
    {
        using var fixture = new ProjectFixture(); var original = File.ReadAllBytes(fixture.ConfigurationPath); var backup = fixture.ConfigurationPath + ".bak";
        var invalidNew = Path.Combine(fixture.Root, "invalid-new.json");
        Assert.AreEqual(2, (await RunToolAsync(fixture.Root, InitArguments(invalidNew, "invalid", force: false))).ExitCode);
        Assert.IsFalse(File.Exists(invalidNew)); Assert.IsFalse(File.Exists(invalidNew + ".bak")); Assert.AreEqual(0, Directory.GetFiles(fixture.Root, "*.tmp").Length);

        Assert.AreEqual(2, (await RunToolAsync(fixture.Root, InitArguments(fixture.ConfigurationPath, "invalid", force: true))).ExitCode);
        CollectionAssert.AreEqual(original, File.ReadAllBytes(fixture.ConfigurationPath)); Assert.IsFalse(File.Exists(backup)); Assert.AreEqual(0, Directory.GetFiles(fixture.Root, "*.tmp").Length);

        Assert.AreEqual(0, (await RunToolAsync(fixture.Root, InitArguments(fixture.ConfigurationPath, "dev.neoastra.replaced", force: true))).ExitCode);
        CollectionAssert.AreEqual(original, File.ReadAllBytes(backup)); Assert.AreEqual("dev.neoastra.replaced", NeoProjectConfiguration.Load(fixture.ConfigurationPath).Identifier); Assert.AreEqual(0, Directory.GetFiles(fixture.Root, "*.tmp").Length);

        var replacement = File.ReadAllBytes(fixture.ConfigurationPath); var preservedBackup = File.ReadAllBytes(backup);
        Assert.AreEqual(2, (await RunToolAsync(fixture.Root, InitArguments(fixture.ConfigurationPath, "dev.neoastra.second", force: true))).ExitCode);
        CollectionAssert.AreEqual(replacement, File.ReadAllBytes(fixture.ConfigurationPath)); CollectionAssert.AreEqual(preservedBackup, File.ReadAllBytes(backup)); Assert.AreEqual(0, Directory.GetFiles(fixture.Root, "*.tmp").Length);
    }

    [TestMethod]
    public void ReadinessProbe_RejectsEveryRedirectAndUnexpectedOrigin()
    {
        var configured = new Uri("http://127.0.0.1:5173/ready");
        using var sameOrigin = new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("http://127.0.0.1:5173/final") } };
        using var otherOrigin = new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("http://127.0.0.1:5174/ready") } };
        Assert.AreEqual("readiness_redirect", Assert.ThrowsExactly<NeoToolException>(() => NeoReadinessProbe.ValidateResponse(configured, sameOrigin)).Code);
        Assert.AreEqual("readiness_redirect", Assert.ThrowsExactly<NeoToolException>(() => NeoReadinessProbe.ValidateResponse(configured, otherOrigin)).Code);
        using var ready = new HttpResponseMessage(HttpStatusCode.OK); Assert.IsTrue(NeoReadinessProbe.ValidateResponse(configured, ready));
        foreach (var status in new[] { HttpStatusCode.BadRequest, HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.NotFound, HttpStatusCode.ServiceUnavailable })
        {
            using var waiting = new HttpResponseMessage(status);
            Assert.IsFalse(NeoReadinessProbe.ValidateResponse(configured, waiting), status.ToString());
        }
    }

    [TestMethod]
    public async Task ReadinessProbe_RetriesIndividualRequestTimeoutsUntilTheOverallDeadline()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var url = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        using var stop = new CancellationTokenSource();
        var server = ServeAsync();
        try
        {
            await new NeoReadinessProbe().WaitAsync(url, TimeSpan.FromSeconds(8), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            await server.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            stop.Cancel();
            try { await server; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        async Task ServeAsync()
        {
            using var stalled = await listener.AcceptTcpClientAsync(stop.Token);
            // The first request exceeds HttpClient's two-second limit, not the overall deadline.
            await Task.Delay(TimeSpan.FromMilliseconds(2300), stop.Token);
            using var ready = await listener.AcceptTcpClientAsync(stop.Token);
            var stream = ready.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            while (await reader.ReadLineAsync(stop.Token) is { Length: > 0 }) { }
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), stop.Token);
        }
    }

    [TestMethod]
    public async Task ReadinessProbe_DistinguishesOverallTimeoutFromUserCancellation()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(); // Connections are accepted by the OS, but no response is produced.
        var url = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        var probe = new NeoReadinessProbe();
        Assert.AreEqual("readiness_timeout", (await Assert.ThrowsExactlyAsync<NeoToolException>(() =>
            probe.WaitAsync(url, TimeSpan.FromMilliseconds(100), CancellationToken.None))).Code);
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAsync<OperationCanceledException>(() => probe.WaitAsync(url, TimeSpan.FromSeconds(5), stop.Token));
        await Assert.ThrowsAsync<OperationCanceledException>(() => probe.WaitAsync(url, TimeSpan.FromSeconds(5), new CancellationToken(true)));
    }

    [TestMethod]
    public void AssetManifestBuilder_IsDeterministicSortedAndRejectsSourceMapsAndCaseCollisions()
    {
        using var fixture = new ProjectFixture(); var dist = Path.Combine(fixture.Root, "Client App", "dist"); Directory.CreateDirectory(Path.Combine(dist, "assets"));
        File.WriteAllText(Path.Combine(dist, "index.html"), "<!doctype html>"); File.WriteAllText(Path.Combine(dist, "assets", "z.01234567.js"), "z"); File.WriteAllText(Path.Combine(dist, "assets", "index-D_Fr1Co1.js"), "i"); File.WriteAllText(Path.Combine(dist, "assets", "a.css"), "a");
        var project = NeoProjectConfiguration.Load(fixture.ConfigurationPath); var first = Path.Combine(fixture.Root, "first.json"); var second = Path.Combine(fixture.Root, "second.json");
        Assert.AreEqual(NeoAssetManifestBuilder.Build(project, first), NeoAssetManifestBuilder.Build(project, second));
        CollectionAssert.AreEqual(File.ReadAllBytes(first), File.ReadAllBytes(second));
        var manifest = NeoAssetManifest.Load(first); CollectionAssert.AreEqual(manifest.Assets.OrderBy(static entry => entry.Path, StringComparer.Ordinal).ToArray(), manifest.Assets.ToArray());
        Assert.IsTrue(manifest.Assets.Where(entry => entry.Path.EndsWith(".js", StringComparison.Ordinal)).All(entry => entry.CacheControl == "public,max-age=31536000,immutable"));
        File.WriteAllText(Path.Combine(dist, "app.js.map"), "{}"); Assert.AreEqual("asset_source_map", Assert.ThrowsExactly<NeoToolException>(() => NeoAssetManifestBuilder.Build(project, first)).Code); File.Delete(Path.Combine(dist, "app.js.map"));
        File.WriteAllText(Path.Combine(dist, "A.txt"), "a"); File.WriteAllText(Path.Combine(dist, "a.txt"), "b");
        if (Directory.EnumerateFiles(dist, "*.txt").Count() == 2) Assert.AreEqual("asset_case_collision", Assert.ThrowsExactly<NeoToolException>(() => NeoAssetManifestBuilder.Build(project, first)).Code);
    }

    [TestMethod]
    public void AssetManifestCopy_VerifiesHashesAndCopiesOnlyListedFiles()
    {
        using var fixture = new ProjectFixture(); var dist = Path.Combine(fixture.Root, "Client App", "dist"); Directory.CreateDirectory(dist); File.WriteAllText(Path.Combine(dist, "index.html"), "one");
        var project = NeoProjectConfiguration.Load(fixture.ConfigurationPath); var manifest = Path.Combine(fixture.Root, "assets.json"); NeoAssetManifestBuilder.Build(project, manifest);
        File.WriteAllText(Path.Combine(dist, "index.html"), "changed");
        Assert.AreEqual("asset_copy_hash", Assert.ThrowsExactly<NeoToolException>(() => NeoAssetManifestBuilder.CopyManifestAssets(manifest, dist, Path.Combine(fixture.Root, "publish"))).Code);
    }

    [TestMethod]
    public void AssetFileSnapshot_UsesOneStreamForExactLengthAndHash()
    {
        using var fixture = new ProjectFixture(); var path = Path.Combine(fixture.Root, "snapshot.bin"); var bytes = Enumerable.Range(0, 200_000).Select(static value => (byte)(value * 31)).ToArray(); File.WriteAllBytes(path, bytes);
        var snapshot = NeoAssetManifestBuilder.ReadFileSnapshot(path);
        Assert.AreEqual(bytes.LongLength, snapshot.Length); Assert.AreEqual(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), snapshot.Sha256);
    }

    [TestMethod]
    public void AssetManifestBuilder_RejectsConfiguredSizeOverflowAndDirectoryLinks()
    {
        using var fixture = new ProjectFixture(); var dist = Path.Combine(fixture.Root, "Client App", "dist"); Directory.CreateDirectory(dist); File.WriteAllText(Path.Combine(dist, "index.html"), "too large");
        File.WriteAllText(fixture.ConfigurationPath, File.ReadAllText(fixture.ConfigurationPath).Replace("\"csp\":", "\"maximumFileBytes\": 1, \"csp\":"));
        var project = NeoProjectConfiguration.Load(fixture.ConfigurationPath); Assert.AreEqual("asset_size", Assert.ThrowsExactly<NeoToolException>(() => NeoAssetManifestBuilder.Build(project, Path.Combine(fixture.Root, "assets.json"))).Code);
        File.WriteAllText(fixture.ConfigurationPath, File.ReadAllText(fixture.ConfigurationPath).Replace("\"maximumFileBytes\": 1, ", string.Empty));
        var outside = Path.Combine(fixture.Root, "outside"); Directory.CreateDirectory(outside); File.WriteAllText(Path.Combine(outside, "escaped.js"), "escaped");
        try { Directory.CreateSymbolicLink(Path.Combine(dist, "linked"), outside); }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or PlatformNotSupportedException) { return; }
        project = NeoProjectConfiguration.Load(fixture.ConfigurationPath); Assert.AreEqual("asset_link", Assert.ThrowsExactly<NeoToolException>(() => NeoAssetManifestBuilder.Build(project, Path.Combine(fixture.Root, "assets.json"))).Code);
        Directory.Delete(Path.Combine(dist, "linked"));
        var linkedAncestor = Path.Combine(fixture.Root, "Client App", "linked-root"); Directory.CreateSymbolicLink(linkedAncestor, outside);
        Directory.CreateDirectory(Path.Combine(outside, "dist")); File.WriteAllText(Path.Combine(outside, "dist", "index.html"), "linked ancestor");
        File.WriteAllText(fixture.ConfigurationPath, File.ReadAllText(fixture.ConfigurationPath).Replace("Client App/dist", "Client App/linked-root/dist"));
        project = NeoProjectConfiguration.Load(fixture.ConfigurationPath); Assert.AreEqual("asset_link", Assert.ThrowsExactly<NeoToolException>(() => NeoAssetManifestBuilder.Build(project, Path.Combine(fixture.Root, "assets.json"))).Code);
    }

    [TestMethod]
    public void AssetManifestBuilder_EnforcesFileCountDuringEnumeration()
    {
        using var fixture = new ProjectFixture(); var dist = Path.Combine(fixture.Root, "Client App", "dist"); Directory.CreateDirectory(dist); File.WriteAllText(Path.Combine(dist, "index.html"), "entry"); File.WriteAllText(Path.Combine(dist, "second.js"), "second");
        File.WriteAllText(fixture.ConfigurationPath, File.ReadAllText(fixture.ConfigurationPath).Replace("\"csp\":", "\"maximumFiles\": 1, \"csp\":"));
        Assert.AreEqual("asset_count", Assert.ThrowsExactly<NeoToolException>(() => NeoAssetManifestBuilder.Build(NeoProjectConfiguration.Load(fixture.ConfigurationPath), Path.Combine(fixture.Root, "assets.json"))).Code);
    }

    [TestMethod]
    public void AssetPaths_RejectPortableDeviceNamesAndTrailingDotOrSpaceOnEveryPlatform()
    {
        foreach (var path in new[] { "CON", "assets/con.txt", "NUL.json", "aux.css", "PRN.js", "COM1.svg", "com9.data", "LPT1", "lpt9.txt", "assets/name.", "assets/name " })
        {
            Assert.AreEqual("asset_path", Assert.ThrowsExactly<NeoToolException>(() => NeoAssetManifestBuilder.ValidateRelativePath(path)).Code, path);
            var entries = new[] { new NeoAssetEntry(path, 0, new string('0', 64), NeoAssetManifest.GetContentType(path), "no-cache"), new NeoAssetEntry("index.html", 0, new string('0', 64), "text/html; charset=utf-8", "no-cache") }.OrderBy(static entry => entry.Path, StringComparer.Ordinal).ToArray();
            Assert.ThrowsExactly<ArgumentException>(() => new NeoAssetManifest(1, "index.html", "index.html", "app://fixture", "default-src 'self'; object-src 'none'", "no-referrer", [], ["/api", "/_neoastra"], entries), path);
        }
    }

    [TestMethod]
    public void FrontendFingerprint_TracksEffectiveInputsAndExcludesBuildOutput()
    {
        using var fixture = new ProjectFixture();
        var project = NeoProjectConfiguration.Load(fixture.ConfigurationPath);
        var source = Path.Combine(project.FrontendRoot, "source.js");
        var generated = Path.Combine(fixture.Root, "generated.js");
        var output = Path.Combine(fixture.Root, "obj", "inputs.sha256");
        Directory.CreateDirectory(project.DistDirectory);
        File.WriteAllText(source, "console.log('first');");
        File.WriteAllText(Path.Combine(project.DistDirectory, "index.html"), "first");

        var initial = NeoFrontendFingerprint.Write(project, output, prebuilt: false, "Debug", []);
        File.WriteAllText(Path.Combine(project.DistDirectory, "index.html"), "changed output");
        Assert.AreEqual(initial, NeoFrontendFingerprint.Write(project, output, prebuilt: false, "Debug", []), "Normal-build output must not feed its own fingerprint.");

        File.WriteAllText(source, "console.log('second');");
        var sourceChanged = NeoFrontendFingerprint.Write(project, output, prebuilt: false, "Debug", []);
        Assert.AreNotEqual(initial, sourceChanged);
        File.Delete(source);
        var sourceDeleted = NeoFrontendFingerprint.Write(project, output, prebuilt: false, "Debug", []);
        Assert.AreNotEqual(sourceChanged, sourceDeleted);

        var changedConfiguration = File.ReadAllText(fixture.ConfigurationPath)
            .Replace("Fixture", "Changed fixture", StringComparison.Ordinal)
            .Replace("\"packageManager\": \"none\"", "\"packageManager\": \"none\", \"lockfile\": \"external.lock\"", StringComparison.Ordinal);
        File.WriteAllText(fixture.ConfigurationPath, changedConfiguration);
        var lockfile = Path.Combine(fixture.Root, "external.lock");
        File.WriteAllText(lockfile, "lock-v1");
        project = NeoProjectConfiguration.Load(fixture.ConfigurationPath);
        var configurationChanged = NeoFrontendFingerprint.Write(project, output, prebuilt: false, "Debug", []);
        Assert.AreNotEqual(sourceDeleted, configurationChanged);
        File.WriteAllText(lockfile, "lock-v2");
        Assert.AreNotEqual(configurationChanged, NeoFrontendFingerprint.Write(project, output, prebuilt: false, "Debug", []));

        File.WriteAllText(generated, "generated-v1");
        var generatedChanged = NeoFrontendFingerprint.Write(project, output, prebuilt: false, "Debug", [generated]);
        File.WriteAllText(generated, "generated-v2");
        Assert.AreNotEqual(generatedChanged, NeoFrontendFingerprint.Write(project, output, prebuilt: false, "Debug", [generated]));

        var prebuilt = NeoFrontendFingerprint.Write(project, output, prebuilt: true, "Debug", []);
        File.WriteAllText(Path.Combine(project.DistDirectory, "index.html"), "changed prebuilt output");
        Assert.AreNotEqual(prebuilt, NeoFrontendFingerprint.Write(project, output, prebuilt: true, "Debug", []));
    }

    [TestMethod]
    public async Task FrontendDependencyRestore_UsesCommittedNpmLockfileAndIncrementalState()
    {
        using var fixture = new ProjectFixture();
        var frontend = Path.Combine(fixture.Root, "Client App");
        var lockfile = Path.Combine(frontend, "package-lock.json");
        File.WriteAllText(Path.Combine(frontend, "package.json"), "{\"name\":\"restore-fixture\"}");
        File.WriteAllText(lockfile, "{\"lockfileVersion\":3}");
        File.WriteAllText(fixture.ConfigurationPath, File.ReadAllText(fixture.ConfigurationPath)
            .Replace("\"packageManager\": \"none\"", "\"packageManager\": \"npm\", \"lockfile\": \"Client App/package-lock.json\"", StringComparison.Ordinal));
        var project = NeoProjectConfiguration.Load(fixture.ConfigurationPath);
        var first = new FakeProcess(); first.Exit(0);
        var changed = new FakeProcess(); changed.Exit(0);
        var failed = new FakeProcess(); failed.Exit(19);
        var factory = new FakeFactory([], first, changed, failed);
        var restorer = new NeoFrontendDependencyRestorer(factory);

        Assert.IsTrue(await restorer.RestoreAsync(project));
        CollectionAssert.AreEqual(new[] { "npm", "ci", "--no-audit", "--no-fund" }, factory.Starts[0].Command.Arguments.ToArray());
        Assert.IsFalse(await restorer.RestoreAsync(project));
        Assert.HasCount(1, factory.Starts);

        File.WriteAllText(lockfile, "{\"lockfileVersion\":3,\"changed\":true}");
        Assert.IsTrue(await restorer.RestoreAsync(project));
        Assert.HasCount(2, factory.Starts);

        File.WriteAllText(lockfile, "{\"lockfileVersion\":3,\"changed\":\"again\"}");
        Assert.AreEqual("package_restore_failed", (await Assert.ThrowsExactlyAsync<NeoToolException>(() => restorer.RestoreAsync(project))).Code);
        Assert.IsFalse(File.Exists(Path.Combine(frontend, "node_modules", ".neoastra-restore.sha256")));

        File.Delete(lockfile);
        Assert.AreEqual("lockfile_missing", (await Assert.ThrowsExactlyAsync<NeoToolException>(() => restorer.RestoreAsync(project))).Code);
    }

    [TestMethod]
    public async Task IntegratedFrontendBuild_IsIncrementalAndFeedsBuildRunAndPublishOutputs()
    {
        using var fixture = new IntegratedBuildFixture();
        await fixture.RestoreAsync(fixture.ProjectPath);
        using (var assets = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixture.Root, "obj", "project.assets.json"))))
        {
            var restore = assets.RootElement.GetProperty("project").GetProperty("restore");
            if (restore.TryGetProperty("sources", out var sources))
            {
                foreach (var source in sources.EnumerateObject())
                    Assert.IsTrue(new Uri(source.Name).IsFile, $"Fixture restore used a remote feed: {source.Name}");
            }
        }

        var first = await fixture.BuildAsync();
        StringAssert.Contains(first, "FRONTEND_EXECUTED");
        Assert.AreEqual("first", File.ReadAllText(fixture.BuiltIndex));
        Assert.AreEqual(
            File.ReadAllText(Path.Combine(fixture.Root, "generated.ts")),
            File.ReadAllText(Path.Combine(fixture.BuildOutput, "neoastra", "generated.ts")));
        Assert.AreEqual(
            File.ReadAllText(Path.Combine(fixture.Root, "generated.manifest.json")),
            File.ReadAllText(Path.Combine(fixture.BuildOutput, "neoastra", "generated.manifest.json")));

        var unchanged = await fixture.BuildAsync();
        Assert.IsFalse(unchanged.Contains("FRONTEND_EXECUTED", StringComparison.Ordinal));

        File.WriteAllText(fixture.SourcePath, "second");
        StringAssert.Contains(await fixture.BuildAsync(), "FRONTEND_EXECUTED");
        Assert.AreEqual("second", File.ReadAllText(fixture.BuiltIndex));

        var added = Path.Combine(fixture.FrontendRoot, "added.js");
        File.WriteAllText(added, "added");
        StringAssert.Contains(await fixture.BuildAsync(), "FRONTEND_EXECUTED");
        File.Delete(added);
        StringAssert.Contains(await fixture.BuildAsync(), "FRONTEND_EXECUTED");

        File.WriteAllText(fixture.ConfigurationPath, File.ReadAllText(fixture.ConfigurationPath).Replace("Integrated fixture", "Changed fixture", StringComparison.Ordinal));
        StringAssert.Contains(await fixture.BuildAsync(), "FRONTEND_EXECUTED");

        fixture.WriteContract(2);
        StringAssert.Contains(await fixture.BuildAsync(), "FRONTEND_EXECUTED");

        File.WriteAllText(fixture.SourcePath, "opted-out");
        var optedOut = await fixture.BuildAsync("-p:NeoAstraBuildFrontend=false");
        Assert.IsFalse(optedOut.Contains("FRONTEND_EXECUTED", StringComparison.Ordinal));
        Assert.IsFalse(File.Exists(fixture.BuiltIndex));
        StringAssert.Contains(await fixture.BuildAsync(), "FRONTEND_EXECUTED");

        var publishDirectory = Path.Combine(fixture.Root, "publish");
        var published = await fixture.RunDotNetAsync("publish", fixture.ProjectPath, "--no-restore", "--nologo", "-c", "Debug", "-o", publishDirectory);
        Assert.IsFalse(published.Contains("FRONTEND_EXECUTED", StringComparison.Ordinal));
        Assert.AreEqual("opted-out", File.ReadAllText(Path.Combine(publishDirectory, "assets", "index.html")));
        Assert.IsTrue(File.Exists(Path.Combine(publishDirectory, "neoastra", "generated.ts")));
        Assert.IsTrue(File.Exists(Path.Combine(publishDirectory, "neoastra", "generated.manifest.json")));

        File.WriteAllText(Path.Combine(fixture.PreparedAssets, "stale.js"), "stale");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(fixture.BuiltIndex)!, "stale.js"), "stale");
        File.WriteAllText(fixture.SourcePath, "stale-removed");
        StringAssert.Contains(await fixture.BuildAsync(), "FRONTEND_EXECUTED");
        Assert.IsFalse(File.Exists(Path.Combine(fixture.PreparedAssets, "stale.js")));
        Assert.IsFalse(File.Exists(Path.Combine(Path.GetDirectoryName(fixture.BuiltIndex)!, "stale.js")));

        await fixture.RunDotNetAsync("clean", fixture.ProjectPath, "--nologo", "-c", "Debug");
        StringAssert.Contains(await fixture.BuildAsync(), "FRONTEND_EXECUTED");

        await fixture.RestoreAsync(fixture.DisabledProjectPath);
        await fixture.RunDotNetAsync("build", fixture.DisabledProjectPath, "--no-restore", "--nologo", "-c", "Debug");
    }

    [TestMethod]
    public async Task IntegratedFrontendBuild_UsesExplicitPrebuiltAssetsWithoutRunningFrontendBuild()
    {
        using var fixture = new IntegratedBuildFixture();
        await fixture.RestoreAsync(fixture.ProjectPath);
        Directory.CreateDirectory(fixture.DistDirectory);
        File.WriteAllText(fixture.DistIndex, "explicit prebuilt");

        var output = await fixture.BuildAsync(
            "-p:NeoAstraPrebuiltAssets=true",
            $"-p:NeoAstraPrebuiltAssetDirectory={fixture.DistDirectory}");

        Assert.IsFalse(output.Contains("FRONTEND_EXECUTED", StringComparison.Ordinal));
        Assert.AreEqual("explicit prebuilt", File.ReadAllText(fixture.BuiltIndex));
        Assert.IsTrue(File.Exists(Path.Combine(fixture.BuildOutput, "assets", "neoastra-assets.json")));
    }

    [TestMethod]
    public async Task FrontendDependencyRestoreFailure_IsReportedAsMsBuildError()
    {
        using var fixture = new IntegratedBuildFixture();
        await fixture.RestoreAsync(fixture.ProjectPath);
        fixture.ConfigureNpmRestore();

        var result = await fixture.BuildWithoutPathAsync();

        Assert.AreNotEqual(0, result.ExitCode);
        StringAssert.Contains(result.Output, "error NEOASTRA1001:");
        StringAssert.Contains(result.Output, "executable_missing: Configured executable 'npm' was not found on PATH");
        Assert.DoesNotContain("MSB3073", result.Output, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task PackagedFrontendClient_IsStagedFromSdkAssets()
    {
        using var fixture = new IntegratedBuildFixture();
        var packagedClient = Path.Combine(fixture.Root, "packaged-client");
        Directory.CreateDirectory(Path.Combine(packagedClient, "dist"));
        File.WriteAllText(Path.Combine(packagedClient, "package.json"), "{\"name\":\"@neoastra/client\",\"version\":\"1.2.3\"}");
        File.WriteAllText(Path.Combine(packagedClient, "LICENSE"), "license");
        File.WriteAllText(Path.Combine(packagedClient, "README.md"), "readme");
        File.WriteAllText(Path.Combine(packagedClient, "provenance.json"), "{}");
        File.WriteAllText(Path.Combine(packagedClient, "dist", "index.js"), "export const value = 1;");
        File.WriteAllText(Path.Combine(packagedClient, "dist", "index.d.ts"), "export declare const value: number;");
        File.WriteAllText(Path.Combine(fixture.FrontendRoot, "package.json"), "{\"name\":\"fixture\"}");

        await fixture.RunDotNetAsync(
            "msbuild",
            fixture.ProjectPath,
            "-nologo",
            "-t:NeoAstraStageFrontendClient",
            $"-p:NeoAstraFrontendClientSourceDirectory={Path.Combine(fixture.Root, "missing-source")}",
            $"-p:NeoAstraFrontendClientPackageDirectory={packagedClient}");

        var stagedClient = Path.Combine(fixture.Root, "obj", "neoastra", "client");
        Assert.AreEqual(
            File.ReadAllText(Path.Combine(packagedClient, "package.json")),
            File.ReadAllText(Path.Combine(stagedClient, "package.json")));
        Assert.AreEqual(
            File.ReadAllText(Path.Combine(packagedClient, "dist", "index.js")),
            File.ReadAllText(Path.Combine(stagedClient, "dist", "index.js")));
    }

    [TestMethod]
    public async Task StaticFrontend_IsMaterializedWithSdkClientUnderObj()
    {
        using var fixture = new IntegratedBuildFixture();
        await fixture.RestoreAsync(fixture.StaticProjectPath);

        var first = await fixture.BuildStaticAsync();
        StringAssert.Contains(first, "Validated");
        // Preserve the project's lexical path when the child process resolves a linked
        // working-directory ancestor (for example, /var -> /private/var on macOS).
        var materialized = Path.Combine(Path.GetDirectoryName(fixture.StaticProjectPath)!, "obj", "Debug", "net10.0", "neoastra", "frontend", "materialized");
        StringAssert.Contains(first, $"STATIC_FRONTEND_ARGUMENT=--static-root \"{materialized}\"");
        Assert.AreEqual("static source", File.ReadAllText(Path.Combine(fixture.StaticBuildOutput, "assets", "index.html")));
        Assert.AreEqual("export const sdkClient = true;", File.ReadAllText(Path.Combine(fixture.StaticBuildOutput, "assets", "neoastra-client", "index.js")));
        Assert.IsFalse(File.Exists(Path.Combine(fixture.StaticBuildOutput, "assets", "neoastra-client", "testing.js")));
        Assert.IsTrue(File.Exists(Path.Combine(fixture.StaticBuildOutput, "assets", "neoastra-assets.json")));

        var unchanged = await fixture.BuildStaticAsync();
        Assert.DoesNotContain("Validated", unchanged, StringComparison.Ordinal);

        File.WriteAllText(fixture.StaticIndex, "changed source");
        StringAssert.Contains(await fixture.BuildStaticAsync(), "Validated");
        Assert.AreEqual("changed source", File.ReadAllText(Path.Combine(fixture.StaticBuildOutput, "assets", "index.html")));
    }

    [TestMethod]
    public async Task DevelopmentOrchestrator_OrdersReadinessBeforeBackendAndStopsBothOnFailure()
    {
        using var fixture = new ProjectFixture(); var project = NeoProjectConfiguration.Load(fixture.ConfigurationPath); var order = new List<string>();
        var contract = new FakeProcess(); contract.Exit(0); var frontend = new FakeProcess(); var backend = new FakeProcess(); var factory = new FakeFactory(order, contract, frontend, backend); var readiness = new FakeReadiness(order);
        var discovery = Path.Combine(fixture.Root, "discovery");
        var task = new NeoDevelopmentOrchestrator(factory, readiness) { McpDiscoveryDirectory = discovery }.RunAsync(project, CancellationToken.None);
        await readiness.Started.Task.WaitAsync(TimeSpan.FromSeconds(1)); readiness.Release.SetResult();
        // The relay starts in between: its HttpListener looks up the name of the machine, which can take seconds.
        await factory.BackendStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // The backend gets the relay of the session, which `dotnet neoastra mcp` finds in the discovery file of the project.
        var relayUrl = new Uri(factory.Starts[2].Environment["NEOASTRA_MCP_URL"]);
        var relayToken = factory.Starts[2].Environment["NEOASTRA_MCP_TOKEN"];
        Assert.IsTrue(relayUrl.IsLoopback);
        Assert.AreEqual(new NeoMcpRelaySession(relayUrl, relayToken, Environment.ProcessId), NeoMcpRelayDiscovery.TryRead(discovery, project.ProjectDirectory));
        using (var agent = new System.Net.WebSockets.ClientWebSocket())
        {
            agent.Options.SetRequestHeader("Authorization", "Bearer " + relayToken);
            await agent.ConnectAsync(new Uri(relayUrl, "/neoastra/mcp/agent"), CancellationToken.None);
        }
        backend.Exit(7);
        Assert.AreEqual(7, await task.WaitAsync(TimeSpan.FromSeconds(5)));
        // The relay goes with the session.
        Assert.IsNull(NeoMcpRelayDiscovery.TryRead(discovery, project.ProjectDirectory));
        using (var late = new System.Net.WebSockets.ClientWebSocket())
            await Assert.ThrowsAsync<System.Net.WebSockets.WebSocketException>(() => late.ConnectAsync(new Uri(relayUrl, "/neoastra/mcp/agent"), CancellationToken.None));
        CollectionAssert.AreEqual(new[] { "start:contract", "start:frontend", "readiness", "start:backend" }, order);
        Assert.IsTrue(frontend.Stopped); Assert.IsTrue(backend.Stopped);
        CollectionAssert.AreEqual(project.ContractCommand.Arguments.ToArray(), factory.Starts[0].Command.Arguments.ToArray());
        CollectionAssert.AreEqual(project.DevCommand.Arguments.ToArray(), factory.Starts[1].Command.Arguments.ToArray());
        Assert.AreEqual("false", factory.Starts[0].Environment["NeoAstraBuildFrontend"]);
        Assert.AreEqual("false", factory.Starts[2].Environment["NeoAstraBuildFrontend"]);
    }

    [TestMethod]
    public void MobileDevelopment_SelectsThePlatformFrameworkAndBuildsOnlyItsContract()
    {
        Assert.AreEqual(NeoDevelopmentPlatform.Desktop, NeoMobileTarget.ParsePlatform(null));
        Assert.AreEqual(NeoDevelopmentPlatform.IOS, NeoMobileTarget.ParsePlatform("iOS"));
        Assert.AreEqual(NeoDevelopmentPlatform.Android, NeoMobileTarget.ParsePlatform("android"));
        Assert.ThrowsExactly<NeoToolException>(() => NeoMobileTarget.ParsePlatform("windows-phone"));

        Assert.AreEqual("net11.0-android", NeoMobileLauncher.SelectFramework("net11.0-ios;net11.0-android", null, "android"));
        Assert.AreEqual("net11.0-ios26.0", NeoMobileLauncher.SelectFramework(" net11.0-ios26.0 ; net11.0-android ", null, "ios"));
        Assert.AreEqual("net11.0-android", NeoMobileLauncher.SelectFramework("", "net11.0-android", "android"));
        Assert.ThrowsExactly<NeoToolException>(() => NeoMobileLauncher.SelectFramework("net10.0", null, "ios"));

        CollectionAssert.AreEqual(new[] { "dotnet", "build", "-f", "net11.0-android" }, NeoMobileLauncher.ContractCommand(new(["dotnet", "build", "--no-restore"]), "net11.0-android").Arguments.ToArray());
        CollectionAssert.AreEqual(new[] { "dotnet", "build", "-f", "net10.0" }, NeoMobileLauncher.ContractCommand(new(["dotnet", "build", "-f", "net10.0"]), "net11.0-android").Arguments.ToArray());
        CollectionAssert.AreEqual(new[] { "make", "contract" }, NeoMobileLauncher.ContractCommand(new(["make", "contract"]), "net11.0-android").Arguments.ToArray());

        Assert.AreEqual("dev.neoastra.app", NeoMobileLauncher.ParseProperties("dev.neoastra.app\n", ["ApplicationId"])["ApplicationId"]);
        var properties = NeoMobileLauncher.ParseProperties("""{ "Properties": { "TargetFramework": "", "TargetFrameworks": "net11.0-ios;net11.0-android" } }""", ["TargetFramework", "TargetFrameworks"]);
        Assert.AreEqual("net11.0-ios;net11.0-android", properties["TargetFrameworks"]);
    }

    [TestMethod]
    public async Task DevelopmentOrchestrator_RunsAnAndroidApplicationAgainstTheServerAndRemovesItsForwardingAfterwards()
    {
        using var fixture = new ProjectFixture(); var project = NeoProjectConfiguration.Load(fixture.ConfigurationPath); var order = new List<string>();
        var factory = new ScriptedFactory(order);
        factory.Output["properties"] = new Queue<string>(["""{ "Properties": { "TargetFramework": "", "TargetFrameworks": "net11.0-ios;net11.0-android" } }""", "dev.neoastra.fixture"]);
        var readiness = new FakeReadiness(order); readiness.Release.SetResult();
        var run = new NeoDevelopmentOrchestrator(factory, readiness) { McpDiscoveryDirectory = Path.Combine(fixture.Root, "discovery") }.RunAsync(project, new NeoMobileTarget(NeoDevelopmentPlatform.Android, "emulator-5554"), CancellationToken.None);
        await factory.AppStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        factory.App!.Exit(3);
        Assert.AreEqual(3, await run.WaitAsync(TimeSpan.FromSeconds(5)));

        CollectionAssert.AreEqual(new[] { "start:properties", "start:contract", "start:frontend", "readiness", "start:build", "start:properties", "start:reverse", "start:reverse", "start:address", "start:launch", "start:launch", "start:app", "start:cleanup", "start:cleanup", "start:cleanup" }, order);
        var starts = factory.Starts;
        CollectionAssert.AreEqual(NeoMobileLauncher.ContractCommand(project.ContractCommand, "net11.0-android").Arguments.ToArray(), starts[1].Command.Arguments.ToArray());
        CollectionAssert.Contains(starts[3].Command.Arguments.ToArray(), "-t:Install");
        CollectionAssert.AreEqual(new[] { "-s", "emulator-5554", "reverse", "tcp:5173", "tcp:5173" }, starts[5].Command.Arguments.Skip(1).ToArray());
        // The relay of the session reaches the device through a forwarding of its own port, and its address and token go in a
        // file beside the address of the server.
        var relay = new Uri(starts[3].Environment["NEOASTRA_MCP_URL"]);
        var token = starts[3].Environment["NEOASTRA_MCP_TOKEN"];
        var relayPort = $"tcp:{relay.Port}";
        CollectionAssert.AreEqual(new[] { "-s", "emulator-5554", "reverse", relayPort, relayPort }, starts[6].Command.Arguments.Skip(1).ToArray());
        StringAssert.Contains(starts[7].Command.Arguments[^1], "run-as dev.neoastra.fixture");
        StringAssert.Contains(starts[7].Command.Arguments[^1], "http://127.0.0.1:5173/");
        // The token goes through the standard input of adb, never in the arguments of a process.
        StringAssert.Contains(starts[7].Command.Arguments[^1], $"cat > {NeoMobileLauncher.AndroidRelayFile}");
        // Only the application reads the files that run-as writes for it.
        StringAssert.Contains(starts[7].Command.Arguments[^1], "sh -c 'umask 077 && ");
        Assert.IsFalse(starts.Any(start => start.Command.Arguments.Any(argument => argument.Contains(token, StringComparison.Ordinal))), "The token is in the arguments of a process.");
        Assert.AreEqual($"{relay.AbsoluteUri} {token}\n", starts[7].StandardInput);
        // An emulator has no physical keys, and monkey refuses to run with its default share of system keys there.
        CollectionAssert.AreEqual(new[] { "-s", "emulator-5554", "shell", "monkey", "--pct-syskeys", "0", "-p", "dev.neoastra.fixture", "-c", "android.intent.category.LAUNCHER", "1" }, starts[9].Command.Arguments.Skip(1).ToArray());
        Assert.AreEqual("false", starts[3].Environment["NeoAstraBuildFrontend"]);
        StringAssert.Contains(starts[11].Command.Arguments[^1], $"rm -f {NeoMobileLauncher.AndroidAddressFile} {NeoMobileLauncher.AndroidRelayFile}");
        CollectionAssert.AreEqual(new[] { "-s", "emulator-5554", "reverse", "--remove", "tcp:5173" }, starts[12].Command.Arguments.Skip(1).ToArray());
        CollectionAssert.AreEqual(new[] { "-s", "emulator-5554", "reverse", "--remove", relayPort }, starts[13].Command.Arguments.Skip(1).ToArray());
    }

    [TestMethod]
    [DataRow("TERM")]
    [DataRow("HUP")]
    public async Task DevCommand_TearsDownItsProcessesWhenTerminated(string signal)
    {
        // Agents, IDEs, and job runners stop a development session with SIGTERM, a closing terminal with SIGHUP: the tool must
        // end through its teardown, which stops the frontend and the backend, instead of leaving them running.
        if (OperatingSystem.IsWindows()) { Assert.Inconclusive("SIGTERM and SIGHUP are POSIX signals."); return; }
        // Node.js builds the client of the repository, so it is there wherever these tests run.
        if (!CanRun("node")) { Assert.Inconclusive("The fixture servers need Node.js."); return; }
        using var fixture = new ProjectFixture();
        var port = FreePort();
        // Each fixture process carries the marker with its own suffix, so that the test waits for the backend and not already
        // for the frontend, while the marker alone matches both.
        var marker = "neoastra-termination-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(fixture.ConfigurationPath, $$"""
            {
              "$schema": "neoastra-project-v1.schema.json",
              "version": 1,
              "app": { "identifier": "dev.neoastra.fixture", "displayName": "Fixture" },
              "frontend": {
                "root": "Client App", "devCommand": ["node", "-e", "require('http').createServer((q, r) => r.end('ok')).listen({{port}}, '127.0.0.1')", "{{marker}}-frontend"],
                "backendCommand": ["node", "-e", "setTimeout(() => {}, 120000)", "{{marker}}-backend"],
                "contractCommand": ["node", "--version"], "devUrl": "http://127.0.0.1:{{port}}",
                "buildCommand": ["node", "--version"], "dist": "Client App/dist", "spaFallback": "index.html",
                "packageManager": "none"
              },
              "assets": {
                "origin": "app://fixture", "cacheHashedAssets": true,
                "csp": "default-src 'self'; script-src 'self'; object-src 'none'; base-uri 'none'"
              },
              "capabilities": []
            }
            """);
        var tool = Path.Combine(FindRepositoryRoot(), "src", "NeoAstra.Tool", "bin", "Release", "net10.0", "NeoAstra.Tool.dll"); Assert.IsTrue(File.Exists(tool), "NeoAstra.Tool must be built before its CLI integration test.");
        var start = new ProcessStartInfo { FileName = "dotnet", WorkingDirectory = fixture.Root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in new[] { tool, "dev", "--config", fixture.ConfigurationPath }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        try
        {
            _ = process.StandardOutput.ReadToEndAsync(); _ = process.StandardError.ReadToEndAsync();
            // The backend starts once the frontend answers: then both run.
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (!IsRunning(marker + "-backend") && DateTime.UtcNow < deadline && !process.HasExited) await Task.Delay(200);
            Assert.IsTrue(IsRunning(marker + "-backend"), "The backend of the session did not start.");
            // The session announces its relay to `dotnet neoastra mcp`, and takes the announcement back when it ends.
            var projectDirectory = NeoProjectConfiguration.Load(fixture.ConfigurationPath).ProjectDirectory;
            var session = NeoMcpRelayDiscovery.TryRead(NeoMcpRelayDiscovery.DefaultDirectory, projectDirectory);
            Assert.IsNotNull(session, "The session did not write the discovery file of its relay.");
            var discovery = NeoMcpRelayDiscovery.PathFor(NeoMcpRelayDiscovery.DefaultDirectory, projectDirectory, session.Token);
            using (var kill = Process.Start(new ProcessStartInfo("kill", ["-" + signal, process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)]))!) await kill.WaitForExitAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            deadline = DateTime.UtcNow.AddSeconds(10);
            while ((IsRunning(marker) || IsListening(port)) && DateTime.UtcNow < deadline) await Task.Delay(200);
            Assert.IsFalse(IsRunning(marker), "The frontend or the backend outlived the tool.");
            Assert.IsFalse(IsListening(port), "The frontend outlived the tool.");
            Assert.IsFalse(File.Exists(discovery), "The discovery file of the relay outlived the session.");
        }
        finally
        {
            // Both fixture processes carry the marker, so they go also when the tool is gone and left them running.
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            using var cleanup = Process.Start(new ProcessStartInfo("pkill", ["-f", marker]))!;
            await cleanup.WaitForExitAsync();
        }

        static bool CanRun(string program)
        {
            try { using var probe = Process.Start(new ProcessStartInfo(program, ["--version"]) { RedirectStandardOutput = true, RedirectStandardError = true })!; probe.WaitForExit(10_000); return probe.ExitCode == 0; }
            catch (System.ComponentModel.Win32Exception) { return false; }
        }
        static bool IsRunning(string marker)
        {
            using var pgrep = Process.Start(new ProcessStartInfo("pgrep", ["-f", marker]) { RedirectStandardOutput = true })!;
            pgrep.WaitForExit(10_000);
            return pgrep.ExitCode == 0;
        }
        static bool IsListening(int port)
        {
            try { using var client = new TcpClient(); client.Connect(IPAddress.Loopback, port); return true; }
            catch (SocketException) { return false; }
        }
        static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            try { return ((IPEndPoint)listener.LocalEndpoint).Port; } finally { listener.Stop(); }
        }
    }

    [TestMethod]
    public async Task DevelopmentOrchestrator_RemovesTheAndroidForwardingWhenTheLaunchFails()
    {
        // The forwarding and the address file are in place before the launch: a launch that fails must not leave them, or a
        // later launch of the debug build would still load the development server instead of its packaged assets.
        using var fixture = new ProjectFixture(); var project = NeoProjectConfiguration.Load(fixture.ConfigurationPath); var order = new List<string>();
        var factory = new ScriptedFactory(order);
        factory.Output["properties"] = new Queue<string>(["""{ "Properties": { "TargetFramework": "", "TargetFrameworks": "net11.0-ios;net11.0-android" } }""", "dev.neoastra.fixture"]);
        factory.ExitCodes["launch"] = 1;
        var readiness = new FakeReadiness(order); readiness.Release.SetResult();
        try { await new NeoDevelopmentOrchestrator(factory, readiness) { McpDiscoveryDirectory = Path.Combine(fixture.Root, "discovery") }.RunAsync(project, new NeoMobileTarget(NeoDevelopmentPlatform.Android, "emulator-5554"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (NeoToolException) { }

        Assert.IsFalse(factory.AppStarted.Task.IsCompleted);
        var starts = factory.Starts;
        var cleanups = starts.Where(static start => start.Label == "cleanup").ToArray();
        Assert.AreEqual(3, cleanups.Length);
        StringAssert.Contains(cleanups[0].Command.Arguments[^1], $"rm -f {NeoMobileLauncher.AndroidAddressFile} {NeoMobileLauncher.AndroidRelayFile}");
        CollectionAssert.AreEqual(new[] { "-s", "emulator-5554", "reverse", "--remove", "tcp:5173" }, cleanups[1].Command.Arguments.Skip(1).ToArray());
        CollectionAssert.AreEqual(new[] { "-s", "emulator-5554", "reverse", "--remove", $"tcp:{new Uri(starts[3].Environment["NEOASTRA_MCP_URL"]).Port}" }, cleanups[2].Command.Arguments.Skip(1).ToArray());
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(false, false)]
    public async Task MobileDevelopment_LaunchesAnIPhoneWithTheAvailableRelay(bool reachable, bool withPlugin)
    {
        // Give the launcher each relay address directly: binding a real LAN listener depends on the interfaces and privileges
        // of the machine. An iPhone tunnels the development server only through a reachable relay and with the MCP plugin;
        // a loopback fallback must build and load the packaged assets, even when the plugin is present.
        using var fixture = new ProjectFixture(); var project = NeoProjectConfiguration.Load(fixture.ConfigurationPath); var order = new List<string>();
        var output = Path.Combine(fixture.Root, "bin"); Directory.CreateDirectory(Path.Combine(output, "Fixture.app"));
        var factory = new ScriptedFactory(order);
        factory.Output["properties"] = new Queue<string>([
            "",
            $$"""{ "Properties": { "TargetDir": {{System.Text.Json.JsonSerializer.Serialize(output)}}, "ApplicationId": "dev.neoastra.fixture" } }"""]);
        factory.Output["references"] = new Queue<string>([withPlugin
            ? """{ "Items": { "PackageReference": [ { "Identity": "NeoAstra" }, { "Identity": "NeoAstra.Mcp" } ], "ProjectReference": [] } }"""
            : """{ "Items": { "PackageReference": [ { "Identity": "NeoAstra" } ] } }"""]);
        const string Device = "00008101-000A1B2C3D4E5F60";
        var environment = new Dictionary<string, string>(project.Environment, StringComparer.OrdinalIgnoreCase)
        {
            ["NEOASTRA_ENVIRONMENT"] = "Development",
            ["NEOASTRA_DEV_URL"] = project.DevUrl.AbsoluteUri,
            ["NeoAstraBuildFrontend"] = "false",
            [NeoDevelopmentOrchestrator.McpUrlVariable] = reachable ? "ws://192.168.1.20:12345/" : "ws://127.0.0.1:12345/",
            [NeoDevelopmentOrchestrator.McpTokenVariable] = "fixture-relay-token",
        };
        await using var process = await new NeoMobileLauncher(factory).StartAsync(
            project, new NeoMobileTarget(NeoDevelopmentPlatform.IOS, Device) { IsPhysical = true }, "net11.0-ios",
            environment, static (_, _, _) => { }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        factory.App!.Exit(4);
        Assert.AreEqual(4, await process.Completion.WaitAsync(TimeSpan.FromSeconds(5)));

        string[] expected = reachable
            ? ["start:references", "start:properties", "start:build", "start:properties", "start:install", "start:app"]
            : ["start:properties", "start:build", "start:properties", "start:install", "start:app"];
        CollectionAssert.AreEqual(expected, order, string.Join(", ", order));
        var build = factory.Starts.Single(static start => start.Label == "build");
        CollectionAssert.IsSubsetOf(new[] { "-r", "ios-arm64", "-p:CodesignKey=Apple Development" }, build.Command.Arguments.ToArray());
        Assert.AreEqual(reachable && withPlugin ? "false" : "true", build.Environment["NeoAstraBuildFrontend"]);
        CollectionAssert.AreEqual(new[] { "xcrun", "devicectl", "device", "install", "app", "--device", Device, Path.Combine(output, "Fixture.app") }, factory.Starts.Single(static start => start.Label == "install").Command.Arguments.ToArray());
        var app = factory.Starts.Single(static start => start.Label == "app");
        CollectionAssert.AreEqual(new[] { "xcrun", "devicectl", "device", "process", "launch", "--device", Device, "--terminate-existing", "--console", "dev.neoastra.fixture" }, app.Command.Arguments.ToArray());
        Assert.AreEqual(app.Environment["NEOASTRA_MCP_TOKEN"], app.Environment["DEVICECTL_CHILD_NEOASTRA_MCP_TOKEN"]);
        Assert.AreEqual(environment[NeoDevelopmentOrchestrator.McpUrlVariable], app.Environment["DEVICECTL_CHILD_NEOASTRA_MCP_URL"]);
        if (reachable && withPlugin)
        {
            Assert.AreEqual("http://127.0.0.1:5173/", app.Environment["DEVICECTL_CHILD_NEOASTRA_DEV_URL"]);
            Assert.AreEqual("5173", app.Environment["DEVICECTL_CHILD_NEOASTRA_MCP_TUNNEL_PORT"]);
        }
        else
        {
            Assert.IsFalse(app.Environment.ContainsKey("DEVICECTL_CHILD_NEOASTRA_DEV_URL"));
            Assert.IsFalse(app.Environment.ContainsKey("DEVICECTL_CHILD_NEOASTRA_MCP_TUNNEL_PORT"));
        }
    }

    [TestMethod]
    public async Task DevelopmentOrchestrator_TakesTheAddressOfTheRelayThatTheUserGives()
    {
        // --mcp-address takes a private IPv4 address only; one that is not of this machine leaves the relay on the loopback
        // interface, where the address that the tool would have found otherwise is not used.
        Assert.AreEqual(System.Net.IPAddress.Parse("192.168.1.20"), NeoDevelopmentOrchestrator.ParseMcpAddress(" 192.168.1.20 "));
        Assert.ThrowsExactly<NeoToolException>(() => NeoDevelopmentOrchestrator.ParseMcpAddress("8.8.8.8"));
        Assert.ThrowsExactly<NeoToolException>(() => NeoDevelopmentOrchestrator.ParseMcpAddress("fe80::1"));
        Assert.ThrowsExactly<NeoToolException>(() => NeoDevelopmentOrchestrator.ParseMcpAddress("my-mac.local"));
        if (NeoMcpRelay.FindNetworkAddress() is null) { Assert.Inconclusive("This machine has no private IPv4 address to compare with."); return; }

        using var fixture = new ProjectFixture(); var project = NeoProjectConfiguration.Load(fixture.ConfigurationPath); var order = new List<string>();
        var output = Path.Combine(fixture.Root, "bin"); Directory.CreateDirectory(Path.Combine(output, "Fixture.app"));
        var factory = new ScriptedFactory(order);
        factory.Output["properties"] = new Queue<string>([
            """{ "Properties": { "TargetFramework": "", "TargetFrameworks": "net11.0-ios;net11.0-android" } }""",
            "",
            $$"""{ "Properties": { "TargetDir": {{System.Text.Json.JsonSerializer.Serialize(output)}}, "ApplicationId": "dev.neoastra.fixture" } }"""]);
        factory.Output["references"] = new Queue<string>(["""{ "Items": { "PackageReference": [ { "Identity": "NeoAstra.Mcp" } ] } }"""]);
        var readiness = new FakeReadiness(order); readiness.Release.SetResult();
        var orchestrator = new NeoDevelopmentOrchestrator(factory, readiness) { McpDiscoveryDirectory = Path.Combine(fixture.Root, "discovery"), McpNetworkAddress = System.Net.IPAddress.Parse("192.168.254.254") };
        var run = orchestrator.RunAsync(project, new NeoMobileTarget(NeoDevelopmentPlatform.IOS, "00008101-000A1B2C3D4E5F60"), CancellationToken.None);
        await factory.AppStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        factory.App!.Exit(4);
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        var app = factory.Starts[^1];
        Assert.IsTrue(new Uri(app.Environment["DEVICECTL_CHILD_NEOASTRA_MCP_URL"]).IsLoopback);
        // The iPhone cannot reach a relay on the loopback interface, so nothing tunnels the development server: the application
        // loads the assets of its build, although it has the plugin.
        Assert.IsFalse(app.Environment.ContainsKey("DEVICECTL_CHILD_NEOASTRA_MCP_TUNNEL_PORT"));
        Assert.IsFalse(app.Environment.ContainsKey("DEVICECTL_CHILD_NEOASTRA_DEV_URL"));
        Assert.AreEqual("true", factory.Starts.Single(static start => start.Label == "build").Environment["NeoAstraBuildFrontend"]);
    }

    [TestMethod]
    public void MobileDevelopment_TellsASimulatorFromAnIPhoneByTheListOfTheSimulators()
    {
        const string List = """{ "devices": { "com.apple.CoreSimulator.SimRuntime.iOS-27-0": [ { "udid": "466D6112-4DA1-4624-A96A-38825BC7C7C4", "name": "iPhone 17e" } ] } }""";
        Assert.IsTrue(NeoMobileLauncher.IsSimulator(List, "466d6112-4da1-4624-a96a-38825bc7c7c4"));
        // A simulator given by its name is no iPhone, although a name has not the form of a simulator identifier.
        Assert.IsTrue(NeoMobileLauncher.IsSimulator(List, "iPhone 17e"));
        Assert.IsFalse(NeoMobileLauncher.IsSimulator(List, "00008101-000A1B2C3D4E5F60"));
        Assert.IsNull(NeoMobileLauncher.IsSimulator("not json", "iPhone 17e"));
        Assert.IsTrue(NeoMobileTarget.LooksLikeDevice("00008101-000A1B2C3D4E5F60"));
        Assert.IsFalse(NeoMobileTarget.LooksLikeDevice("466D6112-4DA1-4624-A96A-38825BC7C7C4"));
    }

    [TestMethod]
    public void MobileDevelopment_FindsTheMcpPluginAsAPackageOrAProject()
    {
        Assert.IsTrue(NeoMobileLauncher.ReferencesMcp("""{ "Items": { "PackageReference": [ { "Identity": "NeoAstra.Mcp" } ] } }"""));
        Assert.IsTrue(NeoMobileLauncher.ReferencesMcp("""{ "Items": { "PackageReference": [], "ProjectReference": [ { "Identity": "../src/NeoAstra.Mcp/NeoAstra.Mcp.csproj", "Filename": "NeoAstra.Mcp" } ] } }"""));
        Assert.IsFalse(NeoMobileLauncher.ReferencesMcp("""{ "Items": { "PackageReference": [ { "Identity": "NeoAstra.Mcpx" } ], "ProjectReference": [ { "Filename": "Other" } ] } }"""));
        Assert.IsFalse(NeoMobileLauncher.ReferencesMcp("""{ "Items": {} }"""));
    }

    [TestMethod]
    public async Task DevelopmentOrchestrator_LaunchesAnIOSApplicationWithTheServerInItsEnvironment()
    {
        using var fixture = new ProjectFixture(); var project = NeoProjectConfiguration.Load(fixture.ConfigurationPath); var order = new List<string>();
        var output = Path.Combine(fixture.Root, "bin"); Directory.CreateDirectory(Path.Combine(output, "Fixture.app"));
        var factory = new ScriptedFactory(order);
        factory.Output["properties"] = new Queue<string>(["""{ "Properties": { "TargetFramework": "", "TargetFrameworks": "net11.0-ios;net11.0-android" } }""", $$"""{ "Properties": { "TargetDir": {{System.Text.Json.JsonSerializer.Serialize(output)}}, "ApplicationId": "dev.neoastra.fixture" } }"""]);
        var readiness = new FakeReadiness(order); readiness.Release.SetResult();
        var run = new NeoDevelopmentOrchestrator(factory, readiness) { McpDiscoveryDirectory = Path.Combine(fixture.Root, "discovery") }.RunAsync(project, new NeoMobileTarget(NeoDevelopmentPlatform.IOS, null), CancellationToken.None);
        await factory.AppStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        factory.App!.Exit(4);
        Assert.AreEqual(4, await run.WaitAsync(TimeSpan.FromSeconds(5)));

        CollectionAssert.AreEqual(new[] { "start:properties", "start:contract", "start:frontend", "readiness", "start:build", "start:properties", "start:install", "start:app" }, order, string.Join(", ", order));
        var install = factory.Starts[5].Command.Arguments.ToArray();
        CollectionAssert.AreEqual(new[] { "xcrun", "simctl", "install", "booted", Path.Combine(output, "Fixture.app") }, install);
        var app = factory.Starts[6];
        Assert.AreEqual("http://127.0.0.1:5173/", app.Environment["SIMCTL_CHILD_NEOASTRA_DEV_URL"]);
        // The simulator shares the loopback interface: the application gets the relay of the session as it is.
        Assert.AreEqual(app.Environment["NEOASTRA_MCP_URL"], app.Environment["SIMCTL_CHILD_NEOASTRA_MCP_URL"]);
        Assert.AreEqual(app.Environment["NEOASTRA_MCP_TOKEN"], app.Environment["SIMCTL_CHILD_NEOASTRA_MCP_TOKEN"]);
        Assert.IsTrue(new Uri(app.Environment["SIMCTL_CHILD_NEOASTRA_MCP_URL"]).IsLoopback);
        CollectionAssert.AreEqual(new[] { "xcrun", "simctl", "launch", "--console-pty", "--terminate-running-process", "booted", "dev.neoastra.fixture" }, app.Command.Arguments.ToArray());
    }

    [TestMethod]
    public async Task DevelopmentOrchestrator_FailsFastWhenFrontendExitsBeforeReadiness()
    {
        using var fixture = new ProjectFixture(); var project = NeoProjectConfiguration.Load(fixture.ConfigurationPath); var order = new List<string>();
        var contract = new FakeProcess(); contract.Exit(0); var frontend = new FakeProcess(); frontend.Exit(7); var factory = new FakeFactory(order, contract, frontend); var readiness = new FakeReadiness(order);
        Assert.AreEqual(7, await new NeoDevelopmentOrchestrator(factory, readiness).RunAsync(project, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(1)));
        CollectionAssert.AreEqual(new[] { "start:contract", "start:frontend", "readiness" }, order);
        Assert.AreEqual(2, factory.Starts.Count); Assert.IsTrue(frontend.Stopped);
        try { Assert.IsTrue(readiness.Canceled, "An exited frontend must cancel and observe its readiness task."); }
        finally { readiness.Release.TrySetResult(); }
    }

    [TestMethod]
    public async Task DevelopmentOrchestrator_DoesNotStartBackendWhenReadinessAndFrontendExitAreBothComplete()
    {
        using var fixture = new ProjectFixture();
        var order = new List<string>();
        var contract = new FakeProcess(); contract.Exit(0);
        var frontend = new FakeProcess(); frontend.Exit(7);
        var readiness = new FakeReadiness(order); readiness.Release.TrySetResult();
        var factory = new FakeFactory(order, contract, frontend);
        Assert.AreEqual(7, await new NeoDevelopmentOrchestrator(factory, readiness)
            .RunAsync(NeoProjectConfiguration.Load(fixture.ConfigurationPath), CancellationToken.None));
        Assert.AreEqual(2, factory.Starts.Count);
    }

    [TestMethod]
    public async Task DevelopmentOrchestrator_UserCancellationDuringReadinessStopsFrontend()
    {
        using var fixture = new ProjectFixture();
        using var stop = new CancellationTokenSource();
        var order = new List<string>();
        var contract = new FakeProcess(); contract.Exit(0);
        var frontend = new FakeProcess();
        var readiness = new FakeReadiness(order);
        var factory = new FakeFactory(order, contract, frontend);
        var run = new NeoDevelopmentOrchestrator(factory, readiness)
            .RunAsync(NeoProjectConfiguration.Load(fixture.ConfigurationPath), stop.Token);
        await readiness.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.IsTrue(readiness.Canceled);
        Assert.IsTrue(frontend.Stopped);
        Assert.AreEqual(2, factory.Starts.Count);
    }

    private sealed class IntegratedBuildFixture : IDisposable
    {
        private readonly string _targetsPath;
        private readonly string _toolPath;

        internal IntegratedBuildFixture()
        {
            Root = Path.Combine(Path.GetTempPath(), "neoastra-integrated-build-" + Guid.NewGuid().ToString("N"));
            FrontendRoot = Path.Combine(Root, "frontend");
            DistDirectory = Path.Combine(FrontendRoot, "dist");
            SourcePath = Path.Combine(FrontendRoot, "source.txt");
            DistIndex = Path.Combine(DistDirectory, "index.html");
            ConfigurationPath = Path.Combine(Root, "neoastra.json");
            ProjectPath = Path.Combine(Root, "Fixture.csproj");
            DisabledProjectPath = Path.Combine(Root, "Disabled", "Disabled.csproj");
            StaticProjectPath = Path.Combine(Root, "Static", "Static.csproj");
            var repository = FindRepositoryRoot();
            var propsPath = Path.Combine(repository, "src", "NeoAstra", "Build", "Sdk", "NeoAstra.props");
            _targetsPath = Path.Combine(repository, "src", "NeoAstra", "Build", "Sdk", "NeoAstra.Build.targets");
            _toolPath = Path.Combine(repository, "src", "NeoAstra.Tool", "bin", "Release", "net10.0", "NeoAstra.Tool.dll");
            Assert.IsTrue(File.Exists(_toolPath), "NeoAstra.Tool must be built before its MSBuild integration test.");

            Directory.CreateDirectory(FrontendRoot);
            // The temp directory does not inherit the repository's SDK selection. Use the SDK that built the
            // tests so its net10.0 targeting pack is already available, even on runners with newer SDKs.
            var version = typeof(ToolingTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .Single(attribute => attribute.Key == "BuildSdkVersion").Value;
            File.WriteAllText(Path.Combine(Root, "global.json"), JsonSerializer.Serialize(new { sdk = new { version } }));
            File.WriteAllText(Path.Combine(Root, "NuGet.Config"),
                "<configuration><packageSources><clear /></packageSources></configuration>");
            File.WriteAllText(SourcePath, "first");
            File.WriteAllText(Path.Combine(FrontendRoot, "frontend.proj"), """
                <Project>
                  <Target Name="BuildFrontend">
                    <Message Text="FRONTEND_EXECUTED" Importance="high" />
                    <MakeDir Directories="dist" />
                    <Copy SourceFiles="source.txt" DestinationFiles="dist/index.html" />
                  </Target>
                </Project>
                """);
            File.WriteAllText(ConfigurationPath, """
                {
                  "$schema": "neoastra-project-v1.schema.json",
                  "version": 1,
                  "app": { "identifier": "dev.neoastra.integrated", "displayName": "Integrated fixture" },
                  "frontend": {
                    "root": "frontend", "devCommand": ["dotnet", "--info"], "devUrl": "http://127.0.0.1:5173",
                    "buildCommand": ["dotnet", "msbuild", "frontend.proj", "-nologo", "-v:minimal", "-t:BuildFrontend"],
                    "dist": "frontend/dist", "spaFallback": "index.html", "packageManager": "none"
                  },
                  "assets": {
                    "origin": "app://integrated", "cacheHashedAssets": true,
                    "csp": "default-src 'self'; script-src 'self'; object-src 'none'; base-uri 'none'"
                  },
                  "capabilities": []
                }
                """);
            WriteContract(1);
            File.WriteAllText(ProjectPath, $$"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <Import Project="{{Xml(propsPath)}}" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <NeoAstraToolPath>{{Xml(_toolPath)}}</NeoAstraToolPath>
                    <NeoRpcTypeScriptOutput>{{Xml(Path.Combine(Root, "generated.ts"))}}</NeoRpcTypeScriptOutput>
                    <NeoRpcManifestOutput>{{Xml(Path.Combine(Root, "generated.manifest.json"))}}</NeoRpcManifestOutput>
                  </PropertyGroup>
                  <Import Project="{{Xml(_targetsPath)}}" />
                </Project>
                """);

            Directory.CreateDirectory(Path.GetDirectoryName(DisabledProjectPath)!);
            File.WriteAllText(DisabledProjectPath, $$"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <Import Project="{{Xml(propsPath)}}" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <NeoAstraFrontendEnabled>false</NeoAstraFrontendEnabled>
                    <NeoAstraToolPath>{{Xml(Path.Combine(Root, "missing-tool.dll"))}}</NeoAstraToolPath>
                  </PropertyGroup>
                  <Import Project="{{Xml(_targetsPath)}}" />
                </Project>
                """);

            var staticRoot = Path.GetDirectoryName(StaticProjectPath)!;
            var staticFrontend = Path.Combine(staticRoot, "frontend");
            var staticClient = Path.Combine(staticRoot, "sdk-client");
            Directory.CreateDirectory(staticFrontend);
            Directory.CreateDirectory(Path.Combine(staticClient, "dist"));
            StaticIndex = Path.Combine(staticFrontend, "index.html");
            File.WriteAllText(StaticIndex, "static source");
            File.WriteAllText(Path.Combine(staticClient, "package.json"), "{\"name\":\"@neoastra/client\",\"version\":\"1.0.0\"}");
            File.WriteAllText(Path.Combine(staticClient, "LICENSE"), "license");
            File.WriteAllText(Path.Combine(staticClient, "README.md"), "readme");
            File.WriteAllText(Path.Combine(staticClient, "provenance.json"), "{}");
            foreach (var name in new[] { "index", "shared", "rpc", "desktop", "updates", "testing" })
                File.WriteAllText(Path.Combine(staticClient, "dist", name + ".js"), name == "index" ? "export const sdkClient = true;" : "export {};");
            File.WriteAllText(StaticProjectPath, $$"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <Import Project="{{Xml(propsPath)}}" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <NeoAstraToolPath>{{Xml(_toolPath)}}</NeoAstraToolPath>
                    <NeoAstraFrontendClientSourceDirectory>{{Xml(staticClient)}}</NeoAstraFrontendClientSourceDirectory>
                  </PropertyGroup>
                  <Import Project="{{Xml(_targetsPath)}}" />
                  <Target Name="ReportStaticFrontendArgument" AfterTargets="NeoAstraPrepareFrontend">
                    <Message Text="STATIC_FRONTEND_ARGUMENT=$(_NeoAstraStaticFrontendArgument)" Importance="high" />
                  </Target>
                </Project>
                """);
        }

        internal string Root { get; }
        internal string FrontendRoot { get; }
        internal string DistDirectory { get; }
        internal string DistIndex { get; }
        internal string ConfigurationPath { get; }
        internal string SourcePath { get; }
        internal string ProjectPath { get; }
        internal string DisabledProjectPath { get; }
        internal string StaticProjectPath { get; }
        internal string StaticIndex { get; }
        internal string BuiltIndex => Path.Combine(Root, "bin", "Debug", "net10.0", "assets", "index.html");
        internal string BuildOutput => Path.Combine(Root, "bin", "Debug", "net10.0");
        internal string PreparedAssets => Path.Combine(Root, "obj", "Debug", "net10.0", "neoastra", "frontend", "assets");
        internal string StaticBuildOutput => Path.Combine(Root, "Static", "bin", "Debug", "net10.0");

        internal void WriteContract(int version)
        {
            var manifest = Encoding.UTF8.GetBytes($"{{\"version\":{version}}}\n");
            File.WriteAllBytes(Path.Combine(Root, "generated.manifest.json"), manifest);
            var hash = Convert.ToHexString(SHA256.HashData(manifest)).ToLowerInvariant();
            File.WriteAllText(Path.Combine(Root, "generated.ts"), $"// <auto-generated by NeoAstra.Generator; contract {hash}>\n");
        }

        internal Task<string> BuildAsync(params string[] additionalArguments) =>
            RunDotNetCoreAsync(["build", ProjectPath, "--no-restore", "--nologo", "-c", "Debug", .. additionalArguments]);

        internal Task<string> BuildStaticAsync() =>
            RunDotNetCoreAsync(["build", StaticProjectPath, "--no-restore", "--nologo", "-c", "Debug"]);

        internal Task<string> RunDotNetAsync(params string[] arguments) => RunDotNetCoreAsync(arguments);

        internal Task<string> RestoreAsync(string project) =>
            RunDotNetCoreAsync(["restore", project, "--nologo", "--configfile", Path.Combine(Root, "NuGet.Config")]);

        internal void ConfigureNpmRestore()
        {
            File.WriteAllText(Path.Combine(FrontendRoot, "package.json"), "{\"name\":\"msbuild-error-fixture\"}");
            File.WriteAllText(Path.Combine(FrontendRoot, "package-lock.json"), "{\"lockfileVersion\":3}");
            File.WriteAllText(ConfigurationPath, File.ReadAllText(ConfigurationPath)
                .Replace("\"packageManager\": \"none\"", "\"packageManager\": \"npm\", \"lockfile\": \"frontend/package-lock.json\"", StringComparison.Ordinal));
        }

        internal async Task<(int ExitCode, string Output)> BuildWithoutPathAsync()
        {
            var dotnet = NeoChildProcess.ResolveExecutable("dotnet", Root);
            var start = new ProcessStartInfo
            {
                FileName = dotnet.Path,
                WorkingDirectory = Root,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var argument in dotnet.PrefixArguments) start.ArgumentList.Add(argument);
            foreach (var argument in new[] { "build", "--no-restore", "--nologo", "-c", "Debug", ProjectPath }) start.ArgumentList.Add(argument);
            start.Environment["NeoAstraDotNetHost"] = dotnet.Path;
            start.Environment["PATH"] = CreateIsolatedExecutablePath();
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            return (process.ExitCode, await stdout + await stderr);
        }

        private string CreateIsolatedExecutablePath()
        {
            if (OperatingSystem.IsWindows()) return string.Empty;
            var path = Path.Combine(Root, "isolated-path");
            Directory.CreateDirectory(path);
            File.CreateSymbolicLink(Path.Combine(path, "sh"), "/bin/sh");
            return path;
        }

        private async Task<string> RunDotNetCoreAsync(IReadOnlyList<string> arguments)
        {
            var start = new ProcessStartInfo
            {
                FileName = "dotnet",
                WorkingDirectory = Root,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            var output = await stdout + await stderr;
            Assert.AreEqual(0, process.ExitCode, output);
            return output;
        }

        public void Dispose() { try { Directory.Delete(Root, recursive: true); } catch { } }

        private static string Xml(string value) => System.Security.SecurityElement.Escape(value)!;
    }

    private sealed class ProjectFixture : IDisposable
    {
        internal ProjectFixture()
        {
            Root = Path.Combine(Path.GetTempPath(), "neoastra-tooling-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(Path.Combine(Root, "Client App"));
            ConfigurationPath = Path.Combine(Root, "neoastra.json"); File.WriteAllText(ConfigurationPath, """
                {
                  "$schema": "neoastra-project-v1.schema.json",
                  "version": 1,
                  "app": { "identifier": "dev.neoastra.fixture", "displayName": "Fixture" },
                  "frontend": {
                    "root": "Client App", "devCommand": ["pnpm", "dev", "--host", "127.0.0.1", "an argument with spaces", "\"quoted\""],
                    "backendCommand": ["dotnet", "watch", "run"], "devUrl": "http://127.0.0.1:5173",
                    "buildCommand": ["pnpm", "build"], "dist": "Client App/dist", "spaFallback": "index.html",
                    "packageManager": "none", "environment": { "TOKEN": "top-secret" }, "secretEnvironment": ["TOKEN"]
                  },
                  "assets": {
                    "origin": "app://fixture", "cacheHashedAssets": true,
                    "csp": "default-src 'self'; script-src 'self'; object-src 'none'; base-uri 'none'"
                  },
                  "capabilities": []
                }
                """);
        }
        internal string Root { get; }
        internal string ConfigurationPath { get; }
        public void Dispose() { try { Directory.Delete(Root, recursive: true); } catch { } }
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "schemas", "neoastra-project-v1.schema.json"))) return directory.FullName;
        throw new DirectoryNotFoundException("The repository root was not found.");
    }

    private static void ValidateUniqueJsonProperties(ReadOnlySpan<byte> utf8Json)
    {
        using var document = JsonDocument.Parse(utf8Json.ToArray(), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false, MaxDepth = 64 }); Visit(document.RootElement);
        static void Visit(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Object) { var names = new HashSet<string>(StringComparer.Ordinal); foreach (var property in value.EnumerateObject()) { if (!names.Add(property.Name)) throw new InvalidDataException($"Duplicate JSON property '{property.Name}'."); Visit(property.Value); } }
            else if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) Visit(item);
        }
    }

    private static string[] InitArguments(string configPath, string identifier, bool force)
    {
        var arguments = new List<string> { "init", "--config", configPath, "--frontend-root", "Client App", "--dev-command", "npm", "--dev-command", "run", "--dev-url", "http://127.0.0.1:5173", "--build-command", "npm", "--build-command", "run", "--dist", "Client App/dist", "--identifier", identifier, "--display-name", "Init fixture", "--package-manager", "none" };
        if (force) arguments.Add("--force"); return arguments.ToArray();
    }

    private static async Task<(int ExitCode, string StandardOutput, string StandardError)> RunToolAsync(string workingDirectory, IReadOnlyList<string> arguments)
    {
        var tool = Path.Combine(FindRepositoryRoot(), "src", "NeoAstra.Tool", "bin", "Release", "net10.0", "NeoAstra.Tool.dll"); Assert.IsTrue(File.Exists(tool), "NeoAstra.Tool must be built before its CLI integration test.");
        var start = new ProcessStartInfo { FileName = "dotnet", WorkingDirectory = workingDirectory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true }; start.ArgumentList.Add(tool); foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!; var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync(); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); return (process.ExitCode, await stdout, await stderr);
    }

    private sealed class FakeProcess : INeoChildProcess
    {
        private readonly TaskCompletionSource<int> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int? ExitCode { get; private set; }
        public Task<int> Completion => _completion.Task;
        internal bool Stopped { get; private set; }
        internal void Exit(int code) { ExitCode = code; _completion.TrySetResult(code); }
        public Task StopAsync(TimeSpan timeout) { Stopped = true; Exit(ExitCode ?? 0); return Task.CompletedTask; }
        public ValueTask DisposeAsync() { Stopped = true; Exit(ExitCode ?? 0); return ValueTask.CompletedTask; }
    }
    // Every step exits at once with success and prints its scripted output; the frontend and the application run until stopped.
    private sealed class ScriptedFactory(List<string> order) : INeoProcessFactory
    {
        internal Dictionary<string, Queue<string>> Output { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, int> ExitCodes { get; } = new(StringComparer.Ordinal);
        internal List<NeoProcessStart> Starts { get; } = [];
        internal FakeProcess? App { get; private set; }
        internal TaskCompletionSource AppStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public INeoChildProcess Start(NeoProcessStart start)
        {
            lock (order) { order.Add("start:" + start.Label); Starts.Add(start); }
            var process = new FakeProcess();
            if (Output.TryGetValue(start.Label, out var lines) && lines.Count != 0) foreach (var line in lines.Dequeue().Split('\n')) start.Log(line, false);
            if (start.Label == "app") { App = process; AppStarted.TrySetResult(); }
            else if (start.Label != "frontend") process.Exit(ExitCodes.TryGetValue(start.Label, out var code) ? code : 0);
            return process;
        }
    }
    private sealed class FakeFactory(List<string> order, params FakeProcess[] processes) : INeoProcessFactory
    {
        private int _index; internal List<NeoProcessStart> Starts { get; } = []; internal TaskCompletionSource BackendStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public INeoChildProcess Start(NeoProcessStart start) { order.Add("start:" + start.Label); Starts.Add(start); if (start.Label == "backend") BackendStarted.TrySetResult(); return processes[_index++]; }
    }
    private sealed class FakeReadiness(List<string> order) : INeoReadinessProbe
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously); internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Canceled { get; private set; }
        public async Task WaitAsync(Uri url, TimeSpan timeout, CancellationToken cancellationToken)
        {
            order.Add("readiness"); Started.TrySetResult();
            try { await Release.Task.WaitAsync(cancellationToken); }
            finally { Canceled = cancellationToken.IsCancellationRequested; }
        }
    }
}
