using UnityEngine;
using System.Runtime.CompilerServices;

public sealed class ComboProbe : MonoBehaviour {
    public int energy=23;
    public int score;
    public float intensity;
    public Transform blade;
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Award(int chain, int energy, int category) {
        int baseValue;
        switch(category) {
            case 1: baseValue=7; break;
            case 2: baseValue=13; break;
            case 3: baseValue=17; break;
            case 4: baseValue=23; break;
            case 5: baseValue=31; break;
            default: baseValue=3; break;
        }
        int scale=energy>=20?3:energy>=10?2:1;
        return (baseValue+chain)*scale;
    }
    int hits;
    [UnityEngine.Scripting.Preserve]
    public void Strike(int id) {
        if (energy < 3) return;
        int amount=Award(hits,energy,id);
        if (blade.localPosition.x >= 0.4f) amount+=5;
        if (intensity >= .5f) amount+=10;
        score+=amount;
        energy-=id;
        hits++;
        Debug.Log("COMBO " + id + " " + hits + " " + score + " " + energy);
    }
    void Start(){
        int sum=0;
        for(int i=0;i<9;i++) for(int j=0;j<32;j++) sum+=Award(j%4,j,i);
        Debug.Log("RULES " + sum);
    }
}
