using System;
using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

// Recover row-major rectangular accesses from the bounds table of the *same*
// array. Never mistake an arbitrary multiply for a dimension or use a guessed rank.
internal static class RectangularAccess
{
    public static void Run(MethodAnalysisContext method)
    {
        if (method.ControlFlowGraph is not { } cfg || method.AppContext.Binary.PointerSizeBytes != 8 ||
            !method.Locals.Any(l=>l.Type is ArrayTypeAnalysisContext)) return;
        var defs = new Dictionary<LocalVariable,Instruction?>();
        foreach (var block in cfg.Blocks)
        foreach (var op in block.Instructions)
            if (op.Destination is LocalVariable dest) defs[dest]=defs.ContainsKey(dest)?null:op;

        Instruction? Def(IOperand? arg) => arg is LocalVariable l && defs.TryGetValue(l,out var op)?op:null;
        IOperand Original(IOperand value)
        {
            for(int i=0;i<8 && Def(value) is {OpCode:OpCode.Move,Operands:[_,LocalVariable src]};i++) value=src;
            return value;
        }
        bool Length(IOperand value,LocalVariable owner,int dimension)
        {
            if(Def(Original(value)) is not {OpCode:OpCode.Move,Operands:[_,MemoryOperand {Base:LocalVariable bounds,Index:null} mem]} ||
                mem.Addend!=16L*dimension) return false;
            return Def(Original(bounds)) is {OpCode:OpCode.Move,Operands:[_,MemoryOperand {Base:LocalVariable array,Index:null,Addend:16}]}
                && Original(array)==Original(owner);
        }
        IOperand? Index(IOperand input)
        {
            if(input is Immediate {Value:>=0 and <=int.MaxValue} || input is LocalVariable {Type.FullName:"System.Int32"}) return input;
            // A pair load can contain two adjacent 32-bit indices. The first
            // operand may have retained the enclosing struct type.
            if(input is LocalVariable {Type:{IsValueType:true,IsEnumType:false} t} local &&
                Def(input) is {OpCode:OpCode.Move,PairTransferBytes:8,Operands:[_,FieldReference src]} &&
                src.ResultType.FullName==t.FullName &&
                MetadataResolver.ResolveStructFieldAtUnboxedOffset(t,0) is { } field &&
                (field.Path.LastOrDefault()??field.Outer).FieldType.FullName=="System.Int32")
                return new FieldReference(field.Outer,local,0,field.Path);
            return null;
        }
        bool Split(IOperand flat,LocalVariable owner,int dim,IOperand[] indices)
        {
            if(dim==0)
            {
                if(Index(flat) is not { } first) return false;
                indices[0]=first;
                return true;
            }
            IOperand product=flat, last=new Immediate(0);
            if(Def(Original(flat)) is {OpCode:OpCode.Add,Operands:[_,var a,var b]})
            {
                if(Def(Original(a))?.OpCode!=OpCode.Multiply) (a,b)=(b,a);
                if(Index(b) is not { } index) return false;
                product=a;last=index;
            }
            if(Def(Original(product)) is not {OpCode:OpCode.Multiply,Operands:[_,var x,var y]}) return false;
            if(!Length(x,owner,dim)) (x,y)=(y,x);
            if(!Length(x,owner,dim)) return false;
            indices[dim]=last;
            return Split(y,owner,dim-1,indices);
        }

        foreach(var block in cfg.Blocks)
        for(int pos=0;pos<block.Instructions.Count;pos++)
        {
            var ins=block.Instructions[pos];
            if(ins.OpCode!=OpCode.Move || (ins.MemoryBytes!=4 && ins.PairTransferBytes!=4 && ins.NativeFloatBits!=32)) continue;
            bool store=ins.Operands[0] is MemoryOperand;
            if(ins.Operands[store?0:1] is not MemoryOperand {Base:LocalVariable ptr,Index:null,Addend:>=32} access ||
                access.Addend%4!=0 || access.Addend>int.MaxValue ||
                Def(Original(ptr)) is not {OpCode:OpCode.Add,Operands:[_,LocalVariable left,LocalVariable right]}) continue;
            if(left.Type is not ArrayTypeAnalysisContext) (left,right)=(right,left);
            if(left.Type is not ArrayTypeAnalysisContext {Rank:>=2 and <=8} array ||
                array.ElementType.FullName is not ("System.Single" or "System.Int32" or "System.UInt32") ||
                Def(Original(right)) is not {OpCode:OpCode.ShiftLeft,Operands:[_,var flat,Immediate {Value:2}]}) continue;
            var coords=new IOperand[array.Rank];
            if(!Split(flat,left,array.Rank-1,coords)) continue;
            if(access.Addend!=32)
            {
                if(coords[array.Rank-1] is not Immediate {Value:0}) continue;
                coords[array.Rank-1]=new Immediate((access.Addend-32)/4);
            }
            var value=ins.Operands[store?1:0];
            if(value is LocalVariable local)
            {
                if(local.Type!=null && local.Type.FullName!=array.ElementType.FullName) continue;
                if(store && local.Type==null) continue;
                local.Type=array.ElementType;
            }
            else if(!store || value is not Immediate {Value:0}) continue;
            IOperand[] ops=[store?new Immediate(0):value,array,left,..coords];
            if(store) ops=[..ops,value];
            block.Instructions[pos]=new Instruction(ins.Index,store?OpCode.RectSet:OpCode.RectGet,ops.ToList());
        }
    }
}
