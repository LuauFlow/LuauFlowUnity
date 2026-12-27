// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using System;
using System.IO;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;

public static class LuauFlowBuild
{
    private static string CreateScene(Type controller, string path)
    {
        if (File.Exists(path)) return path;
        var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
        new GameObject("LuauFlow verification").AddComponent(controller);
        if (!EditorSceneManager.SaveScene(scene, path)) throw new IOException(path);
        return path;
    }

    public static void PrepareScenes()
    {
        if (!Application.isBatchMode) throw new InvalidOperationException("Run PrepareScenes in batch mode");
        var scenes = new List<EditorBuildSettingsScene>(EditorBuildSettings.scenes);
        string patrol = CreateScene(typeof(ValidationController), "Assets/Patrol.unity");
        if (!scenes.Exists(s => s.path == patrol)) scenes.Add(new EditorBuildSettingsScene(patrol, true));
        var mixedType = Type.GetType("MixedValidation, Assembly-CSharp", false);
        if (mixedType != null)
        {
            string mixed = CreateScene(mixedType, "Assets/Mixed.unity");
            if (!scenes.Exists(s => s.path == mixed)) scenes.Add(new EditorBuildSettingsScene(mixed, true));
        }
        EditorBuildSettings.scenes = scenes.ToArray();
        EditorSceneManager.OpenScene(patrol);
        Debug.Log("LF_SCENES_READY " + (mixedType == null ? "Patrol" : "Patrol Mixed"));
    }

    public static void Build()
    {
        var args = Environment.GetCommandLineArgs();
        int version = Array.IndexOf(args, "-lfVersion");
        if (version < 0 || version + 1 >= args.Length || Application.unityVersion != args[version + 1])
            throw new InvalidOperationException("Missing or mismatched Unity editor " + Application.unityVersion);
        int outputIndex = Array.IndexOf(args, "-lfOutput");
        if (outputIndex < 0 || outputIndex + 1 >= args.Length || string.IsNullOrWhiteSpace(args[outputIndex + 1]))
            throw new ArgumentException("Missing -lfOutput");
        var il2cpp = Array.IndexOf(args, "-lfIl2cpp") >= 0;
        var output = Path.GetFullPath(args[outputIndex + 1]);
        var project = Directory.GetParent(Application.dataPath);
        var marker = Path.Combine(project.FullName, ".luauflow-validation");
        if (!Application.isBatchMode || project.Parent?.Name != "UnityValidation" ||
            !File.Exists(marker) || File.ReadAllText(marker) != project.Name ||
            output != Path.Combine(project.Parent.Parent.FullName, "Players", project.Name,
                                   il2cpp ? "il2cpp" : "mono", "LuauFlow.exe"))
            throw new InvalidOperationException("Use RunUnityValidation.py with an isolated build project");
        Debug.Log("LF_VERSION " + Application.unityVersion);
        var target = NamedBuildTarget.Standalone;
        PlayerSettings.SetScriptingBackend(target, il2cpp ? ScriptingImplementation.IL2CPP : ScriptingImplementation.Mono2x);
        PlayerSettings.SetManagedStrippingLevel(target, il2cpp ? ManagedStrippingLevel.High : ManagedStrippingLevel.Disabled);
        PlayerSettings.runInBackground = true;
        string path = Array.IndexOf(args, "-lfMixed") >= 0
            ? CreateScene(Type.GetType("MixedValidation, Assembly-CSharp", true), "Assets/Mixed.unity")
            : CreateScene(typeof(ValidationController), "Assets/Patrol.unity");
        var development = Array.IndexOf(args, "-lfDevelopment") >= 0;
        var result = BuildPipeline.BuildPlayer(new BuildPlayerOptions
        {
            scenes = new[] {path}, locationPathName = output, target = BuildTarget.StandaloneWindows64, options = development ? BuildOptions.Development : BuildOptions.None
        });
        Debug.Log("LF_BUILD_MODE " + (((result.summary.options & BuildOptions.Development) != 0) ? "Development" : "Release"));
        Debug.Log("LF_BUILD " + result.summary.result + " backend=" + PlayerSettings.GetScriptingBackend(target) +
            " stripping=" + PlayerSettings.GetManagedStrippingLevel(target));
        if (result.summary.result != BuildResult.Succeeded) throw new Exception("Player build failed");
    }
}
