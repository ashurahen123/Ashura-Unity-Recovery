using UnityEngine;
using UnityEditor;
using UnityEditor.Animations;
using UnityEditor.SceneManagement;
using System;
using System.Linq;
using System.IO;

[InitializeOnLoad]
public static class MotionCheck
{
    const string Flag = "Ashura.MotionCheck";
    static MotionCheck() { EditorApplication.playModeStateChanged += Change; }
    public static void Run()
    {
        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        SessionState.SetBool(Flag, true);
        EditorApplication.EnterPlaymode();
    }
    static void Change(PlayModeStateChange change)
    {
        if (!SessionState.GetBool(Flag, false)) return;
        if (change == PlayModeStateChange.EnteredEditMode)
        {
            SessionState.SetBool(Flag, false);
            EditorApplication.Exit(SessionState.GetInt(Flag + ".result", 1));
        }
        if (change != PlayModeStateChange.EnteredPlayMode) return;
        SessionState.SetInt(Flag + ".result", 1);
        try
        {
            int total = 0, missing = 0, clips = 0, human = 0, valid = 0;
            foreach (var guid in AssetDatabase.FindAssets("t:Avatar", new[] {"Assets"}))
            {
                var avatar = AssetDatabase.LoadAssetAtPath<Avatar>(AssetDatabase.GUIDToAssetPath(guid));
                if (!avatar) continue;
                if (avatar.isValid) valid++;
                if (avatar.isHuman) human++;
            }
            foreach (string guid in AssetDatabase.FindAssets("t:AnimationClip", new[] {"Assets"}))
            {
                var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(AssetDatabase.GUIDToAssetPath(guid));
                if (!clip) continue;
                clips++;
                var bindings = AnimationUtility.GetCurveBindings(clip);
                if (bindings.Length == 0) Debug.Log("QA_NO_CURVES " + clip.name);
            }
            foreach (var guid in AssetDatabase.FindAssets("t:AnimatorController", new[] {"Assets"}))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(path);
                if (!controller) continue;
                var all = AssetDatabase.LoadAllAssetsAtPath(path);
                int states = all.OfType<AnimatorState>().Count();
                int transitions = all.OfType<AnimatorStateTransition>().Count();
                int empty = all.OfType<AnimatorState>().Count(s => !s.motion);
                int broken = all.OfType<BlendTree>().Sum(b => b.children.Count(c => !c.motion));
                missing += broken;
                total++;
                Debug.Log($"QA_CONTROLLER {controller.name} layers={controller.layers.Length} states={states} transitions={transitions} empty={empty} missingChildren={broken}");
            }
            Debug.Log($"QA_TOTAL controllers={total} clips={clips} avatarsValid={valid} human={human} missingChildren={missing}");
            if (File.Exists("Assets/Rig.prefab")) RunRig();
            SessionState.SetInt(Flag + ".result", missing > 0 || total == 0 ? 2 : 0);
        }
        catch (Exception e) { Debug.LogException(e); }
        finally { EditorApplication.ExitPlaymode(); }
    }
    static string Option(string name)
    {
        var args = Environment.GetCommandLineArgs();
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    static void RunRig()
    {
        var prefab = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Rig.prefab");
        var root = UnityEngine.Object.Instantiate(prefab);
        root.SetActive(true);
        var a = root.GetComponentInChildren<Animator>(true);
        if (!a || !a.runtimeAnimatorController) throw new Exception("Rig needs an Animator and controller");
        a.enabled = true;
        a.cullingMode = AnimatorCullingMode.AlwaysAnimate;
        a.Rebind();
        a.Update(0);
        if (!a.isInitialized || !a.avatar || !a.avatar.isValid) throw new Exception("Rig could not bind to a valid avatar");
        Debug.Log($"QA_RIG human={a.isHuman} layers={a.layerCount} clips={a.runtimeAnimatorController.animationClips.Length}");
        var bones = a.isHuman ? Enumerable.Range(0, (int)HumanBodyBones.LastBone)
            .Select(n => a.GetBoneTransform((HumanBodyBones)n)).Where(t => t).ToArray()
            : a.GetComponentsInChildren<Transform>(true).Where(t => t != a.transform).ToArray();
        if (bones.Length == 0) throw new Exception("No animated transforms found");
        var toggle = Option("-motionBool");
        var axis = Option("-motionFloat");
        if (toggle != null && !a.parameters.Any(p => p.name == toggle && p.type == AnimatorControllerParameterType.Bool))
            throw new ArgumentException("No such bool parameter " + toggle);
        if (axis != null && !a.parameters.Any(p => p.name == axis && p.type == AnimatorControllerParameterType.Float))
            throw new ArgumentException("No such float parameter " + axis);
        var start = bones.Select(t => t.localRotation).ToArray();
        var peak = new float[bones.Length];
        int prev = 0;
        for (int frame = 0; frame < 300; frame++)
        {
            if (frame == 60 || frame == 210)
            {
                if (axis != null) a.SetFloat(axis, frame == 60 ? 1 : 0);
                if (toggle != null) a.SetBool(toggle, frame == 60);
            }
            a.Update(1f / 60);
            var state = a.GetCurrentAnimatorStateInfo(0);
            if (frame % 30 == 0 || state.fullPathHash != prev)
            {
                var clips = a.GetCurrentAnimatorClipInfo(0).Select(c => c.clip.name + "@" + c.weight);
                Debug.Log($"QA_STATE {frame} {state.fullPathHash} {state.normalizedTime} " + string.Join(",", clips));
                prev = state.fullPathHash;
            }
            if (frame < 60 || frame >= 210) continue;
            for (int j = 0; j < bones.Length; j++)
            {
                float angle = Quaternion.Angle(start[j], bones[j].localRotation);
                if (float.IsNaN(angle) || float.IsInfinity(angle)) throw new Exception("Nonfinite angle on " + bones[j].name);
                peak[j] = Mathf.Max(peak[j], angle);
            }
        }
        Debug.Log($"QA_MOTION bones={bones.Length} moved={peak.Count(p => p > 0.1f)}");
        for (int j = 0; j < bones.Length; j++) Debug.Log("QA_BONE " + bones[j].name + " " + peak[j]);
    }
}
