using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.ISIL;

public class LocalVariable(string name, Register register, TypeAnalysisContext? type = null) : IOperand
{
    public string Name = name;
    public Register Register = register;

    /// <summary>
    /// null if typeprop has not been done yet, or if the type could not be determined.
    /// </summary>
    public TypeAnalysisContext? Type = type;

    public bool IsThis = false;
    public bool IsReturn = false;
    public bool IsMethodInfo = false;

    /// <summary>
    /// 若该局部变量对应托管方法参数，则记录其 0-based 托管参数下标（不含 this）；否则为 -1。
    /// 用于避免混淆包中参数名为空或重名时按名称查参数全部撞到第 0 个参数的问题。
    /// </summary>
    public int ParameterIndex = -1;

    public override string ToString() => Type == null ? $"{Name} @ {Register}" : $"{Name} @ {Register} ({Type.FullName})";
}
