using System.Runtime.CompilerServices;
using UnityEngine;

public static class VectorReturnProbe
{
    public interface ISample { Vector2 Read(float time); }
    public sealed class Forward : ISample
    {
        public Vector2 Read(float time) => new Vector2(time + 3, time * -2);
    }
    public sealed class Reverse : ISample
    {
        public Vector2 Read(float time) => new Vector2(-time, time + 9);
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static float Apply(float time, ISample input)
    {
        Vector2 sample = input.Read(time);
        return Combine(time, sample);
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static float Combine(float time, Vector2 sample) => (time + sample.x * 3) - sample.y * 7;

    [RuntimeInitializeOnLoadMethod]
    static void Start()
    {
        Debug.Log(Apply(Time.fixedDeltaTime, new Forward()));
        Debug.Log(Apply(Time.fixedDeltaTime, new Reverse()));
    }
}
