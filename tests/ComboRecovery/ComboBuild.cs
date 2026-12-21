using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
public static class ComboBuild {
    public static void Add(){
        var a=new GameObject("ComboActor");
        var b=new GameObject("Blade");
        b.transform.SetParent(a.transform,false);
        var p=a.AddComponent<ComboProbe>(); p.blade=b.transform;
        var anim=a.AddComponent<Animator>();anim.cullingMode=AnimatorCullingMode.AlwaysAnimate;
        var c=new AnimationClip { name="ComboCast", frameRate=24 };
        var k=new Keyframe[49]; var q=new Keyframe[49];
        for(int i=0;i<49;i++){
            float x=i/24f;
            k[i]=new Keyframe(x,0.4f+0.35f*Mathf.Sin(i*0.47f),0,0);
            q[i]=new Keyframe(x,0.5f+0.49f*Mathf.Cos(i*0.38f),0,0);
        }
        c.SetCurve("Blade",typeof(Transform),"localPosition.x",new AnimationCurve(k));
        c.SetCurve("",typeof(ComboProbe),"intensity",new AnimationCurve(q));
        c.SetCurve("Blade",typeof(Transform),"localScale.y",AnimationCurve.EaseInOut(0,1,2,2));
        var es=new AnimationEvent[6];
        for(int i=0;i<es.Length;i++) es[i]=new AnimationEvent{time=0.125f+i*0.3f,functionName="Strike",intParameter=i+1};
        AnimationUtility.SetAnimationEvents(c,es);
        AssetDatabase.CreateAsset(c,"Assets/ComboCast.anim");
        var ctrl=AnimatorController.CreateAnimatorControllerAtPath("Assets/ComboCast.controller");
        var machine=ctrl.layers[0].stateMachine;
        var attack=machine.AddState("Attack");
        attack.motion=c; machine.defaultState=attack;
        anim.runtimeAnimatorController=ctrl;
        AssetDatabase.SaveAssets();
    }
}
