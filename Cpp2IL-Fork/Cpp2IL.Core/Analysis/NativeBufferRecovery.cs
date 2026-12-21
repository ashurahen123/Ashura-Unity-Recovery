using System;
using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;

namespace Cpp2IL.Core.Analysis;

// Recover the pointer loaded from the first word of a NativeArray field while SSA
// still distinguishes the pointer, byte displacement, and element index.
internal static class NativeBufferRecovery
{
    private static bool Container(LocalVariable l) =>
        l.Type is GenericInstanceTypeAnalysisContext { GenericArguments.Count: 1 } g &&
        g.GenericType.FullName == "Unity.Collections.NativeArray`1";

    public static void Run(MethodAnalysisContext method)
    {
        if (method.ControlFlowGraph is not { } cfg || method.AppContext.Binary.PointerSizeBytes != 8 ||
            !method.Locals.Any(Container)) return;
        var definitions = new Dictionary<LocalVariable,Instruction?>();
        foreach (var block in cfg.Blocks)
        foreach (var ins in block.Instructions)
            if (ins.Destination is LocalVariable dst)
                definitions[dst] = definitions.ContainsKey(dst) ? null : ins;

        Instruction? Def(LocalVariable l) => definitions.TryGetValue(l,out var i) ? i : null;
        LocalVariable Source(LocalVariable l)
        {
            for (int i=0;i<6 && Def(l) is { OpCode: OpCode.Move, Operands: [_,LocalVariable src] };i++)
                l=src;
            return l;
        }
        // Clang expands i * 12 into ((i << 1) + i) << 2 for float3.
        LocalVariable? Triple(LocalVariable value)
        {
            if (Def(Source(value)) is not { OpCode: OpCode.Add, Operands: [_,LocalVariable a, LocalVariable b] }) return null;
            bool Twice(LocalVariable x,LocalVariable y)
            {
                if (Def(Source(x)) is not { OpCode: OpCode.ShiftLeft, Operands: [_,var factor,Immediate { Value: 1 }] }) return false;
                if (factor is LocalVariable tmp && Def(tmp) is { OpCode: OpCode.Move, Operands: [_, FieldReference inner] })
                    factor=inner;
                if (factor is LocalVariable masked && Def(masked) is
                    { OpCode: OpCode.And, Operands: [_,LocalVariable original,Immediate { Value: 4294967295 }] } &&
                    original.Type?.FullName=="System.Int32") factor=original;
                return factor switch
                {
                    FieldReference { Field.Name: "m_value", Local: var arg } => Source(arg)==Source(y),
                    LocalVariable v => Source(v)==Source(y),
                    _ => false
                };
            }
            return Twice(a,b) ? b : Twice(b,a) ? a : null;
        }
        // Prove a 32-bit index through integer arithmetic before lifting loads.
        // This also unlocks dependent reads (indices[3*i+j] -> positions[index]).
        bool ProveIndex(IOperand input,int depth=0)
        {
            if (depth>10) return false;
            if (input is Immediate c) return c.Value>=int.MinValue && c.Value<=int.MaxValue;
            if (input is not LocalVariable v) return false;
            if (v.Type!=null) return v.Type.FullName=="System.Int32";
            return Def(v) switch
            {
                {OpCode:OpCode.Move,Operands:[_,LocalVariable copy]} => ProveIndex(copy,depth+1),
                {OpCode:OpCode.ShiftLeft,Operands:[_,LocalVariable x,Immediate {Value:>=0 and <32}]} => ProveIndex(x,depth+1),
                {OpCode:OpCode.Add or OpCode.Subtract or OpCode.Multiply,NativeFloatBits:0,Operands:[_,var x,var y]}
                    => ProveIndex(x,depth+1) && ProveIndex(y,depth+1),
                _ => false
            };
        }
        // Fold register constants and strength-reduced forms such as (i * 5) << 4.
        // Stop at the element boundary: the index itself can be a compound expression.
        long Constant(IOperand op) => op switch
        {
            Immediate n => n.Value,
            LocalVariable r when Def(Source(r)) is {OpCode: OpCode.Move, Operands: [_,Immediate n]} => n.Value,
            _ => 0
        };
        LocalVariable? Scaled(LocalVariable value,long factor,int depth=0)
        {
            if (factor<=0 || depth>8) return null;
            if (factor==1 && ProveIndex(value))
            {
                value.Type??=method.AppContext.SystemTypes.SystemInt32Type;
                return value;
            }
            var op=Def(Source(value));
            if (op is {OpCode: OpCode.And, Operands: [_,LocalVariable masked,Immediate {Value:4294967295}]})
                return Scaled(masked,factor,depth+1);
            if (op is {OpCode: OpCode.ShiftLeft, Operands: [_,LocalVariable shifted,Immediate {Value:>=1 and <=10} shift]})
            {
                int scale=1<<(int)shift.Value;
                return factor%scale==0 ? Scaled(shifted,factor/scale,depth+1) : null;
            }
            if (op is {OpCode: OpCode.Multiply, Operands: [_,var lhs,var rhs]})
            {
                if (Constant(rhs)==0) (lhs,rhs)=(rhs,lhs);
                long scale=Constant(rhs);
                if (scale>0 && factor%scale==0 && lhs is LocalVariable term)
                    return Scaled(term,factor/scale,depth+1);
            }
            if (factor==3 && Triple(value) is { } triple && triple.Type?.FullName=="System.Int32") return triple;
            if (op is {OpCode: OpCode.Add, Operands: [_,LocalVariable a,LocalVariable b]})
            {
                if (Def(Source(a))?.OpCode!=OpCode.ShiftLeft) (a,b)=(b,a);
                if (Def(Source(a)) is {OpCode: OpCode.ShiftLeft,Operands:[_,LocalVariable x,Immediate {Value:>=1 and <=10} n]} &&
                    Source(x)==Source(b))
                {
                    int scale=1+(1<<(int)n.Value);
                    if (factor%scale==0) return Scaled(b,factor/scale,depth+1);
                }
            }
            return null;
        }
        int id=0;
        foreach (var block in cfg.Blocks)
        {
            for (int pos=0;pos<block.Instructions.Count;pos++)
            {
                var ins=block.Instructions[pos];
                if (ins.OpCode!=OpCode.Move || ins.Operands.Count!=2 ||
                    !(ins.MemoryBytes is 1 or 4 || ins.PairTransferBytes==4 || ins.NativeFloatBits==32)) continue;
                bool store=ins.Operands[0] is MemoryOperand;
                if (ins.Operands[store?0:1] is not MemoryOperand { Base: LocalVariable ptr } mem ||
                    mem.Addend<0 || (ins.MemoryBytes!=1 && mem.Addend%4!=0)) continue;
                var root=Source(ptr);
                IOperand? index=mem.Index;
                long scale=Math.Max(mem.Scale,1);
                if (index==null && Def(root) is { OpCode: OpCode.Add, Operands: [_,LocalVariable a,LocalVariable b] })
                {
                    if (!Container(Source(a))) (a,b)=(b,a);
                    root=Source(a);
                    index=b;
                }
                if (!Container(root) || Def(root) is not { OpCode: OpCode.Move, Operands: [_,FieldReference field] } from ||
                    (from.MemoryBytes!=8 && from.PairTransferBytes!=8) || field.ResultType.FullName!=root.Type!.FullName) continue;
                var array=(GenericInstanceTypeAnalysisContext)root.Type;
                var element=array.GenericArguments[0];
                bool small=element.FullName is "System.Boolean" or "System.Byte";
                if (small!=(ins.MemoryBytes==1)) continue;
                bool scalar=small || element.FullName is "System.Single" or "System.Int32" or "System.UInt32";
                if (!scalar && (!element.IsValueType || element.IsEnumType || element is GenericInstanceTypeAnalysisContext)) continue;
                long stride=small ? 1 : scalar ? 4 : TypeSizes.UnboxedSize(element,8);
                if (!small && (stride<4 || stride>1024 || stride%4!=0)) continue;
                long offset=mem.Addend;
                if (index==null)
                {
                    if (offset/stride>int.MaxValue) continue;
                    index=new Immediate(offset/stride);
                    offset%=stride;
                }
                else
                {
                    if (offset>=stride || index is not LocalVariable lv) continue;
                    if (stride%scale!=0 || Scaled(lv,stride/scale) is not { } resolved) continue;
                    index=resolved;
                }

                var member=scalar ? null : MetadataResolver.ResolveStructFieldAtUnboxedOffset(element,offset);
                if (!scalar && member==null) continue;
                // An exact offset can denote both an aggregate and its first component.
                for(int depth=0;depth<8 && member is { } cur;depth++)
                {
                    var leaf=(cur.Path.LastOrDefault()??cur.Outer).FieldType;
                    if(!leaf.IsValueType || leaf.IsEnumType || leaf.Namespace=="System" ||
                        MetadataResolver.ResolveStructFieldAtUnboxedOffset(leaf,0) is not { } inner) break;
                    member=(cur.Outer,[..cur.Path,inner.Outer,..inner.Path]);
                }
                var type=member is { } f ? (f.Path.LastOrDefault()??f.Outer).FieldType : element;
                if (!small && type.FullName is not ("System.Single" or "System.Int32" or "System.UInt32")) continue;
                var value=ins.Operands[store?1:0];
                if (value is LocalVariable local)
                {
                    if (local.Type!=null && local.Type.FullName!=type.FullName) continue;
                    if (store && local.Type==null) continue;
                }
                else if (!store || !(value is Immediate { Value: 0 } || (small && value is Immediate { Value: 1 }))) continue;

                var getter=array.GenericType.Methods.FirstOrDefault(m=>m.Name=="get_Item" && m.Parameters.Count==1 && !m.IsStatic);
                var setter=array.GenericType.Methods.FirstOrDefault(m=>m.Name=="set_Item" && m.Parameters.Count==2 && !m.IsStatic);
                if (getter==null || (store && setter==null)) continue;
                var tmp=scalar ? value : new LocalVariable($"bufferElement_{id}",new Register(null,$"BUFFER_{id++}"),element);
                var ops=new List<Instruction>();
                if (!scalar || !store)
                {
                    var get=new ConcreteGenericMethodAnalysisContext(getter,array.GenericArguments,[]);
                    ops.Add(new Instruction(ins.Index,OpCode.Call,get,tmp,new AddressOf(root),index));
                }
                if (member is { } info)
                {
                    var item=(LocalVariable)tmp;
                    method.Locals.Add(item);
                    var component=new FieldReference(info.Outer,item,(int)offset,info.Path);
                    ops.Add(store ? new Instruction(ins.Index,OpCode.Move,component,value) :
                        new Instruction(ins.Index,OpCode.Move,value,component));
                }
                if(store)
                {
                    var set=new ConcreteGenericMethodAnalysisContext(setter!,array.GenericArguments,[]);
                    ops.Add(new Instruction(ins.Index,OpCode.CallVoid,set,new AddressOf(root),index,tmp));
                }
                else ((LocalVariable)value).Type=type;
                block.Instructions.RemoveAt(pos);
                block.Instructions.InsertRange(pos,ops);
                pos+=ops.Count-1;
            }
        }
    }
}
