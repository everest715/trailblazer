using System.Linq;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

// VibeLab 导出入口（常驻）。
// 约定：
//   1. 只在 Editor 程序集编译（本文件位于 Assets/Editor/）。
//   2. 只用 MenuItem 与静态 Run()，不要加 [InitializeOnLoad]，否则每次编译都会自动跑。
//   3. 导出目录由环境变量 VIBELAB_EXPORT_DIR 传入，不硬编码。
//   4. 本文件应随工程提交，不要放进 .gitignore。
public static class VibeLabExport
{
    [MenuItem("Tools/VibeLab/Export Android Gradle Project")]
    public static void ExportFromMenu()
    {
        string dir = EditorUtility.SaveFolderPanel("VibeLab 导出目录（必须为空）", "", "");
        if (string.IsNullOrEmpty(dir)) return;
        int code = Export(dir);
        Debug.Log("VibeLabExport menu result=" + (code == 0 ? "Succeeded" : "Failed") + " out=" + dir);
    }

    // batchmode 入口：Unity.exe -batchmode -nographics -quit -executeMethod VibeLabExport.Run
    public static void Run()
    {
        string outDir = System.Environment.GetEnvironmentVariable("VIBELAB_EXPORT_DIR");
        if (string.IsNullOrEmpty(outDir))
        {
            Debug.LogError("VIBELAB_EXPORT_DIR 未设置");
            EditorApplication.Exit(2);
            return;
        }
        int code = Export(outDir);
        EditorApplication.Exit(code);
    }

    private static int Export(string outDir)
    {
        var scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray();
        if (scenes.Length == 0)
        {
            Debug.LogError("没有启用的场景");
            return 2;
        }

        EditorUserBuildSettings.exportAsGoogleAndroidProject = true;
        EditorUserBuildSettings.buildAppBundle = false;
        EditorUserBuildSettings.androidBuildSystem = AndroidBuildSystem.Gradle;

        var opts = new BuildPlayerOptions
        {
            scenes = scenes,
            locationPathName = outDir,
            target = BuildTarget.Android,
            options = BuildOptions.None
        };

        BuildReport report = BuildPipeline.BuildPlayer(opts);
        Debug.Log("VibeLabExport result=" + report.summary.result + " errors=" + report.summary.totalErrors);
        return report.summary.result == BuildResult.Succeeded ? 0 : 1;
    }
}
