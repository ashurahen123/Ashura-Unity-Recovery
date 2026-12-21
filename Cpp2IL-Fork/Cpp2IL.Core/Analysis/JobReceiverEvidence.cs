using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

// Do not infer a receiver from a matching type alone. Follow only unique SSA copies of this.
public sealed class JobReceiverEvidence
{
    private readonly ConcurrentDictionary<(string Type,string Method,int Arity,string Target,int Count),bool> receivers=new();

    public T Capture<T>(System.Func<T> load)
    {
        MethodAnalysisContext.JobCalls += Observe;
        try { return load(); }
        finally { MethodAnalysisContext.JobCalls -= Observe; }
    }

    public bool Confirmed(string type,string method,int arity,string target,int count) =>
        receivers.TryGetValue((type,method,arity,target,count),out var ok) && ok;

    public void Observe(MethodAnalysisContext method)
    {
        if (method.DeclaringType is not { IsValueType:true } owner || !owner.Name.EndsWith("Job",System.StringComparison.Ordinal) ||
            method.IsStatic || method.ControlFlowGraph is not { } graph || owner.DeclaringAssembly.CleanAssemblyName!="Assembly-CSharp")
            return;
        var defs=new Dictionary<LocalVariable,Instruction?>();
        foreach (var block in graph.Blocks)
        foreach (var ins in block.Instructions)
            if(ins.Destination is LocalVariable l) defs[l]=defs.ContainsKey(l)?null:ins;

        bool Original(IOperand? value)
        {
            for(int n=0;n<12 && value is LocalVariable local;n++)
            {
                if(!defs.TryGetValue(local,out var def)) return local.IsThis;
                if(def is not {OpCode:OpCode.Move,Operands:[_,LocalVariable src]}) return false;
                value=src;
            }
            return false;
        }
        foreach (var block in graph.Blocks)
        foreach (var ins in block.Instructions)
        {
            if (!ins.IsCall || ins.Operands.Count==0 || ins.Operands[0] is not MethodAnalysisContext callee ||
                callee.DeclaringType!=owner || callee.IsStatic || callee.Name==".ctor") continue;
            int i=ins.OpCode==OpCode.Call?2:1;
            bool ok=ins.Operands.Count>i && Original(ins.Operands[i]);
            var key=(owner.FullName,method.Name,method.Parameters.Count,callee.Name,callee.Parameters.Count);
            receivers.AddOrUpdate(key,ok,(_,prior)=>prior && ok);
        }
    }
}
