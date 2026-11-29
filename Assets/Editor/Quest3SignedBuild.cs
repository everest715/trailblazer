using System;
using System.IO;
using System.IO.Compression;
using System.Text;
// The request file allows an already-open Unity Editor to start a queued build after a domain reload.
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

[InitializeOnLoad]
public static class Quest3SignedBuild
{
    private const string RequestPath = ".superpowers/diagnostics/quest3-build.request";
    private const string ResultPath = ".superpowers/diagnostics/quest3-build-result.txt";
    private const string OpenXRSettingsPath = "Assets/XR/Settings/OpenXR Package Settings.asset";
    private const string ScenePath = "Assets/Scenes/BikeScene.unity";
    private const string OutputPath = "Build/Quest3/RoomKarting.apk";

    [Serializable]
    private sealed class Credentials
    {
        public string keystorePath;
        public string alias;
        public string storePassword;
        public string keyPassword;
    }

    static Quest3SignedBuild()
    {
        EditorApplication.delayCall += RunRequestedBuild;
    }

    private static void RunRequestedBuild()
    {
        if (!File.Exists(RequestPath)) return;
        File.Delete(RequestPath);
        BuildSignedApk();
    }

    [MenuItem("Tools/Quest 3/Build Signed APK")]
    public static void BuildSignedApk()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ResultPath));
        File.Delete(ResultPath);
        try
        {
            ConfigureQuest3();
            ConfigureAndroidPlayer();
            PatchMetaAarNamespaces();
            ApplySigningCredentials();
            AssetDatabase.SaveAssets();

            var outputPath = Path.GetFullPath(OutputPath);
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath));
            Debug.Log("QUEST3_BUILD scenes=" + ScenePath);
            Debug.Log("QUEST3_BUILD package=com.CoffeeXR.RoomKarting backend=IL2CPP architecture=ARM64 signing=custom");

            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = new[] { ScenePath },
                locationPathName = outputPath,
                target = BuildTarget.Android,
                targetGroup = BuildTargetGroup.Android,
                options = BuildOptions.None
            });

            var summary = report.summary;
            if (summary.result != BuildResult.Succeeded)
                throw new InvalidOperationException("Unity build failed: " + summary.result);
            if (!File.Exists(outputPath) || new FileInfo(outputPath).Length == 0)
                throw new FileNotFoundException("Unity reported success but the APK is missing or empty.", outputPath);

            var message = $"QUEST3_BUILD_SUCCESS\nResult: {summary.result}\nErrors: {summary.totalErrors}\nWarnings: {summary.totalWarnings}\nOutput: {outputPath}\nBytes: {new FileInfo(outputPath).Length}";
            File.WriteAllText(ResultPath, message);
            Debug.Log(message);
        }
        catch (Exception exception)
        {
            File.WriteAllText(ResultPath, "QUEST3_BUILD_FAILED\n" + exception);
            Debug.LogException(exception);
        }
        finally
        {
            ClearTemporarySigningCredentials();
        }
    }

    private static void ConfigureQuest3()
    {
        var assets = AssetDatabase.LoadAllAssetsAtPath(OpenXRSettingsPath);
        bool questFeatureFound = false;

        foreach (var asset in assets)
        {
            if (asset == null) continue;
            if (asset.name != "MetaQuestFeature Android" && asset.name != "OculusQuestFeature Android")
                continue;

            var serialized = new SerializedObject(asset);
            var enabled = serialized.FindProperty("m_enabled");
            if (enabled == null)
                throw new InvalidOperationException(asset.name + " has no m_enabled property.");

            bool isMetaQuest = asset.name == "MetaQuestFeature Android";
            enabled.boolValue = isMetaQuest;
            if (isMetaQuest)
            {
                questFeatureFound = true;
                var targetDevices = serialized.FindProperty("targetDevices");
                if (targetDevices != null && targetDevices.isArray)
                {
                    for (int i = 0; i < targetDevices.arraySize; i++)
                    {
                        var device = targetDevices.GetArrayElementAtIndex(i);
                        var visibleName = device.FindPropertyRelative("visibleName");
                        var deviceEnabled = device.FindPropertyRelative("enabled");
                        if (visibleName != null && deviceEnabled != null)
                            deviceEnabled.boolValue = visibleName.stringValue == "Quest 3";
                    }
                }
            }
            serialized.ApplyModifiedPropertiesWithoutUndo();
        }

        if (!questFeatureFound)
            throw new InvalidOperationException("MetaQuestFeature Android was not found in OpenXR settings.");
        Debug.Log("QUEST3_BUILD Meta Quest Support enabled; target=Quest 3");
    }

    private static void ConfigureAndroidPlayer()
    {
        EditorUserBuildSettings.buildAppBundle = false;
        EditorUserBuildSettings.exportAsGoogleAndroidProject = false;

        PlayerSettings.companyName = "CoffeeXR";
        PlayerSettings.productName = "RoomKarting";
        PlayerSettings.SetApplicationIdentifier(NamedBuildTarget.Android, "com.CoffeeXR.RoomKarting");
        PlayerSettings.SetScriptingBackend(NamedBuildTarget.Android, ScriptingImplementation.IL2CPP);
        PlayerSettings.SetIl2CppCompilerConfiguration(NamedBuildTarget.Android, Il2CppCompilerConfiguration.Release);
        PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64;
        PlayerSettings.Android.minSdkVersion = AndroidSdkVersions.AndroidApiLevel32;
        PlayerSettings.Android.targetSdkVersion = AndroidSdkVersions.AndroidApiLevelAuto;
        PlayerSettings.Android.useCustomKeystore = false;
    }

    private static void ApplySigningCredentials()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".pico-keystore/trailblazer/credentials.json");
        if (!File.Exists(path))
            throw new FileNotFoundException("RoomKarting signing credentials were not found.", path);

        var credentials = JsonUtility.FromJson<Credentials>(File.ReadAllText(path));
        if (credentials == null || string.IsNullOrEmpty(credentials.keystorePath))
            throw new InvalidOperationException("RoomKarting signing credentials are invalid.");

        PlayerSettings.Android.keystoreName = credentials.keystorePath;
        PlayerSettings.Android.keystorePass = credentials.storePassword;
        PlayerSettings.Android.keyaliasName = credentials.alias;
        PlayerSettings.Android.keyaliasPass = credentials.keyPassword;
        PlayerSettings.Android.useCustomKeystore = true;
    }

    private static void ClearTemporarySigningCredentials()
    {
        PlayerSettings.Android.useCustomKeystore = false;
        PlayerSettings.Android.keystoreName = string.Empty;
        PlayerSettings.Android.keystorePass = string.Empty;
        PlayerSettings.Android.keyaliasName = string.Empty;
        PlayerSettings.Android.keyaliasPass = string.Empty;
        AssetDatabase.SaveAssets();
    }

    private static void PatchMetaAarNamespaces()
    {
        var packageCache = Path.GetFullPath("Library/PackageCache");
        foreach (var fileName in new[] { "OVRPlugin.aar", "InteractionSdk.aar", "SDKTelemetry.aar" })
        {
            foreach (var path in Directory.GetFiles(packageCache, fileName, SearchOption.AllDirectories))
            {
                var namespaceName = "com.oculus.integration." + Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
                string manifest;
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var archive = new ZipArchive(stream, ZipArchiveMode.Read, false))
                {
                    var entry = archive.GetEntry("AndroidManifest.xml");
                    if (entry == null) continue;
                    using (var reader = new StreamReader(entry.Open(), Encoding.UTF8))
                        manifest = reader.ReadToEnd();
                }

                const string original = "package=\"com.oculus.Integration\"";
                var replacement = "package=\"" + namespaceName + "\"";
                if (!manifest.Contains(original) && !manifest.Contains(replacement)) continue;
                manifest = manifest.Replace(original, replacement);
                RewriteAarManifest(path, manifest);
                Debug.Log("QUEST3_BUILD patched AAR namespace: " + fileName + " -> " + namespaceName);
            }
        }
    }

    private static void RewriteAarManifest(string path, string manifest)
    {
        var temporaryPath = path + ".tmp";
        try
        {
            using (var inputStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var input = new ZipArchive(inputStream, ZipArchiveMode.Read, false))
            using (var outputStream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var output = new ZipArchive(outputStream, ZipArchiveMode.Create, false))
            {
                foreach (var entry in input.Entries)
                {
                    var copy = output.CreateEntry(entry.FullName, System.IO.Compression.CompressionLevel.Optimal);
                    copy.LastWriteTime = entry.LastWriteTime;
                    using (var target = copy.Open())
                    {
                        if (entry.FullName == "AndroidManifest.xml")
                        {
                            using (var writer = new StreamWriter(target, new UTF8Encoding(false)))
                                writer.Write(manifest);
                        }
                        else
                        {
                            using (var source = entry.Open())
                                source.CopyTo(target);
                        }
                    }
                }
            }
            File.Replace(temporaryPath, path, null);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }
}
