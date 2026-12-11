using Ashura.NativeRecovery;
using System.Reflection;
using System.Globalization;
var rows = File.ReadAllLines("methods.tsv").Select(s => s.Split('\t')).ToArray();
if (args.Length == 0) {
    var methods = rows.Select(r => Arm64Leaf.Lift(Convert.FromHexString(r[3]), r[1], r[2]=="" ? 2 : 0).Replace(" Invoke(", " "+r[0]+"("));
    File.WriteAllText("Recovered.cs","public static class Recovered {\n"+string.Join("\n",methods)+"\n}");
    return;
}
var recovered = Assembly.GetExecutingAssembly().GetType("Recovered")!;
int count=0;
foreach(var r in rows) {
    var method=recovered.GetMethod(r[0])!;
    bool single=r[1]=="float";
    object Cast(double x) => single ? (object)(float)x : x;
    long Bits(object x) => x is float f ? BitConverter.SingleToInt32Bits(f) : BitConverter.DoubleToInt64Bits((double)x);
    void Test(object expected, params object[] values) {
        var actual=method.Invoke(null,values)!;
        if (!(double.IsNaN(Convert.ToDouble(actual)) && double.IsNaN(Convert.ToDouble(expected))) && Bits(actual) != Bits(expected)) throw new Exception($"{r[0]} {string.Join(" ",values)} {Bits(expected):x} {Bits(method.Invoke(null,values)!):x}");
        count++;
    }
    if(r[2]!="") Test(Cast(double.Parse(r[2], CultureInfo.InvariantCulture)));
    else {
        double[] inputs = [-0.0,0,1,-1,1.49,1.5,1.51,-30,double.NaN,double.PositiveInfinity,double.NegativeInfinity,double.Epsilon,float.Epsilon];
        foreach(var x in inputs) foreach(var y in inputs) {
            double distance=single ? Math.Abs((float)x) : Math.Abs(x);
            Test(Cast(single ? (float)distance * -0.75f + (float)y * 1.5f : distance * -0.75 + y * 1.5),Cast(x),Cast(y));
        }
    }
}
Console.WriteLine($"{rows.Length} independently compiled ARM64 methods, {count} outputs matched (bitwise for non-NaNs, classification for NaNs)");



