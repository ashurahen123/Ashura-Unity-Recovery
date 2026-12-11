using System;
using System.Runtime.CompilerServices;
using UnityEngine;

public static class RootProbe
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static float Arc(float x)
    {
        float scaled = 2f * x;
        if (x < 0.5f) return (1f - Mathf.Sqrt(1f - scaled * scaled)) * .5f;
        float tail = 2f - scaled;
        return (Mathf.Sqrt(1f - tail * tail) + 1f) * .5f;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static double Root(double x) => Math.Sqrt(x);
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static float Threshold(float x) => (double)x < 0.9090909090909091 ? x + .25f : x - .5f;

    [RuntimeInitializeOnLoadMethod]
    static void Start() => Debug.Log(Root(Threshold(Arc(Time.fixedDeltaTime))));
}
