using System.Buffers.Binary;
using System.Globalization;

namespace Ashura.NativeRecovery;

// AAPCS64 instance leaves: X0 remains the receiver, S0..S7 hold float arguments.
// Only accept forward, bounded control flow. Flags and register versions are path-local.
internal static class Arm64InstanceFloat
{
    internal static string Lift(byte[] code,IReadOnlyList<string> args,ulong start,
        IReadOnlyDictionary<int,InstanceField> fields,Arm64Image image)
    {
        if (args.Count>8 || code.Length>1024) throw new NotSupportedException();
        var lines=new List<string>{"{"};
        var names=args.Select(x=>x.TrimStart('@')).ToHashSet();
        int serial=0, budget=512;
        var init=new string?[32];
        for(int i=0;i<args.Count;i++) init[i]=args[i];
        Emit(0,init,new string?[32],new ulong?[32],null,"    ",0);
        lines.Add("}");
        return string.Join("\n",lines);

        void Emit(int ip,string?[] s,string?[] w,ulong?[] pages,string? flags,string indent,int depth)
        {
            if(depth>8) throw new NotSupportedException();
            string Var(string type,string expression)
            {
                string n;
                do { n="reg"+serial++; } while(!names.Add(n));
                // Force a binary32 round after each ARM S-register operation, including on Unity Mono.
                if (type=="float") expression="(float)("+expression+")";
                lines.Add($"{indent}{type} {n} = {expression};");
                return n;
            }
            string S(int i)=>s[i]??throw new NotSupportedException();
            string W(int i)=>i==31?"0u":w[i]??throw new NotSupportedException();
            void Word(int i,string value)
            {
                if(i is 0 or 31) throw new NotSupportedException();
                pages[i]=null;
                w[i]=Var("uint",value);
            }
            string Member(int off,bool write=false)
            {
                if(!fields.TryGetValue(off,out var f)||f.Type!="float"||write&&!f.Writable) throw new NotSupportedException();
                return "this.@"+f.Name;
            }
            // ARM FCMP flags for less, equal, greater and unordered respectively.
            string Compare(string a,string b)=>$"({a} < {b} ? 8 : {a} == {b} ? 6 : {a} > {b} ? 2 : 3)";
            string Test(int cc)
            {
                var f=flags??throw new NotSupportedException();
                string Bit(int bit)=>$"(({f} & {bit}) != 0)";
                var n=Bit(8); var z=Bit(4); var c=Bit(2); var v=Bit(1);
                return cc switch
                {
                    0=>z,1=>"!"+z,2=>c,3=>"!"+c,4=>n,5=>"!"+n,6=>v,7=>"!"+v,
                    8=>$"({c} && !{z})",9=>$"(!{c} || {z})",10=>$"({n} == {v})",11=>$"({n} != {v})",
                    12=>$"(!{z} && {n} == {v})",13=>$"({z} || {n} != {v})",_=>throw new NotSupportedException()
                };
            }

            for(;ip<=code.Length-4;ip+=4)
            {
                if(--budget<0) throw new NotSupportedException();
                uint op=BinaryPrimitives.ReadUInt32LittleEndian(code.AsSpan(ip));
                int d=(int)(op&31),a=(int)(op>>5&31),b=(int)(op>>16&31),cc=(int)(op>>12&15);
                if(op==0xd65f03c0)
                {
                    lines.Add(indent+"return "+S(0)+";");
                    return;
                }
                if((op&0xff000010)==0x54000000 || (op&0xfc000000)==0x14000000)
                {
                    bool cond=(op&0xff000010)==0x54000000;
                    int delta=cond?((int)(op<<8)>>13):((int)(op<<6)>>6);
                    if(delta<=0 || delta>(code.Length-ip-4)/4) throw new NotSupportedException();
                    if(!cond){ip+=delta*4-4;continue;}
                    lines.Add(indent+"if ("+Test(d)+")");
                    lines.Add(indent+"{");
                    Emit(ip+delta*4,(string?[])s.Clone(),(string?[])w.Clone(),(ulong?[])pages.Clone(),flags,indent+"    ",depth+1);
                    lines.Add(indent+"}");
                    continue;
                }
                if((op&0x9f000000)==0x90000000 && d is >0 and <31)
                {
                    long imm=((long)(op>>5&0x7ffff)<<2)|(op>>29&3);
                    if(imm>=0x100000)imm-=0x200000;
                    pages[d]=checked((ulong)((long)((start+(ulong)ip)&~4095UL)+imm*4096));
                    w[d]=null;
                    continue;
                }
                if((op&0xffc00000)==0xbd400000)
                {
                    int off=(int)(op>>10&4095)*4;
                    if(a==0)s[d]=Var("float",Member(off));
                    else
                    {
                        ulong addr=checked((pages[a]??throw new NotSupportedException())+(ulong)off);
                        uint bits=image.ReadConstants(addr,1)[0];
                        s[d]=Var("float",$"global::System.BitConverter.Int32BitsToSingle(unchecked((int)0x{bits:x8}u))");
                    }
                    continue;
                }
                if((op&0xffc003e0)==0xbd000000)
                {
                    lines.Add($"{indent}{Member((int)(op>>10&4095)*4,true)} = {S(d)};");
                    continue;
                }
                if((op&0xffc003e0)==0x2d400000)
                {
                    int off=((int)(op<<10)>>25)*4;
                    s[d]=Var("float",Member(off));
                    s[(op>>10)&31]=Var("float",Member(off+4));
                    continue;
                }
                if((op&0xffc00000) is 0x52800000 or 0x52c00000)
                {
                    Word(d,((op>>5&65535)<<((op&0x200000)!=0?16:0))+"u");continue;
                }
                if((op&0xffe00c00)==0x1a800400 && a==31 && b==31)
                {
                    Word(d,Test(cc)+" ? 0u : 1u");continue;
                }
                if((op&0xffe00c00)==0x5a800000)
                {
                    Word(d,$"{Test(cc)} ? {W(a)} : ~{W(b)}");continue;
                }
                if((op&0xffe0fc00)==0x0a000000){Word(d,$"{W(a)} & {W(b)}");continue;}
                if((op&0xffe0fc1f)==0x6a00001f)
                {
                    string value=Var("uint",$"{W(a)} & {W(b)}");
                    flags=Var("int",$"{value} == 0u ? 4 : (int)({value} >> 31) * 8");
                    continue;
                }
                if((op&0xffe0fc1f)==0x1e202000 || (op&0xfffffc1f)==0x1e202008)
                {
                    flags=Var("int",Compare(S(a),d==8?"0f":S(b)));continue;
                }
                if((op&0xffe00c10)==0x1e200400)
                {
                    flags=Var("int",$"{Test(cc)} ? {Compare(S(a),S(b))} : {d}");continue;
                }
                string exp;
                if((op&0xfffffc00)==0x1e270000)
                    exp=a==31?"0f":$"global::System.BitConverter.Int32BitsToSingle(unchecked((int){W(a)}))";
                else if((op&0xffe01fe0)==0x1e201000)
                {
                    int imm=(int)(op>>13&255);
                    double val=Math.ScaleB(16+(imm&15),((imm&64)==0?1:-3)+((imm>>4)&3)-4);
                    exp=((imm&128)==0?val:-val).ToString("R",CultureInfo.InvariantCulture)+"f";
                }
                else if((op&0xffe00c00)==0x1e200c00) exp=$"{Test(cc)} ? {S(a)} : {S(b)}";
                else if((op&0xfffffc00)==0x1e214000) exp="-"+S(a);
                else if((op&0xfffffc00)==0x1e20c000) exp=$"global::System.Math.Abs({S(a)})";
                else if((op&0xfffffc00)==0x1e204000 || ((op&0xffe0fc00)==0x4ea01c00 && a==b))exp=S(a);
                else if((op&0xffe0fc00)==0x1e206800)
                    exp=$"float.IsNaN({S(a)}) ? {S(b)} : float.IsNaN({S(b)}) ? {S(a)} : ({S(a)} == 0f && {S(b)} == 0f ? {S(a)} + {S(b)} : global::System.Math.Max({S(a)}, {S(b)}))";
                else
                {
                    string symbol=(op&0xffe0fc00) switch
                    {
                        0x1e200800=>"*",0x1e201800=>"/",0x1e202800=>"+",0x1e203800=>"-",
                        _=>throw new NotSupportedException()
                    };
                    exp=$"{S(a)} {symbol} {S(b)}";
                }
                s[d]=Var("float",exp);
            }
            throw new NotSupportedException();
        }
    }
}
