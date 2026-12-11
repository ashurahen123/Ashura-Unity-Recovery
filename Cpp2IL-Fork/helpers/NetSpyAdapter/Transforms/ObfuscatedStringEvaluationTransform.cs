using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using ICSharpCode.NRefactory.CSharp;

namespace NetSpyAdapter.Transforms
{
    /// <summary>
    /// 模块级通用无副作用混淆器字符串解密求值缓存（跨同模块全部类型共享，避免重复执行 .cctor）。
    /// 完全基于 IL 结构特征（含 FieldRVA 初始数据 + .cctor + 返回 string 的静态解密方法）自动发现，
    /// 不硬编码任何游戏名、混淆器类型名或方法名。
    /// </summary>
    public sealed class ObfuscatedStringEvaluator
    {
        private const int MaxCctorSteps = 100_000_000;
        private const int MaxCallSteps = 200_000;
        private const int MaxArrayLength = 16 * 1024 * 1024;
        private const int MaxRecursionDepth = 8;
        private const int MaxDecodedStringLength = 65_536;

        private sealed class DecrypterTypeState
        {
            public bool Initialized;
            public bool Valid;
            public readonly Dictionary<FieldDef, object> StaticFields = new Dictionary<FieldDef, object>();
            public readonly Dictionary<MethodDef, string> ZeroArgCache = new Dictionary<MethodDef, string>();
        }

        private readonly Dictionary<TypeDef, DecrypterTypeState> _typeStates = new Dictionary<TypeDef, DecrypterTypeState>();

        /// <summary>
        /// 判断类型是否具备静态字符串解密容器的结构特征：
        /// 1) 存在带方法体的 .cctor；
        /// 2) 含有至少一个带 FieldRVA 初始字节的静态字段；
        /// 3) 含有至少一个返回 System.String 的静态方法。
        /// </summary>
        private static bool IsCandidateDecrypterType(TypeDef type)
        {
            if (type == null || type.IsInterface || type.IsEnum || type.HasGenericParameters)
                return false;

            MethodDef cctor = type.FindStaticConstructor();
            if (cctor == null || !cctor.HasBody || cctor.Body.Instructions.Count == 0)
                return false;

            bool hasRvaField = false;
            foreach (FieldDef f in type.Fields)
            {
                if (f.IsStatic && f.HasFieldRVA && f.InitialValue != null && f.InitialValue.Length > 0)
                {
                    hasRvaField = true;
                    break;
                }
            }
            if (!hasRvaField)
            {
                foreach (Instruction ins in cctor.Body.Instructions)
                {
                    if (ins.OpCode.Code == Code.Ldtoken && ins.Operand is IField tokField)
                    {
                        FieldDef resolved = tokField.ResolveFieldDef();
                        if (resolved != null && resolved.HasFieldRVA && resolved.InitialValue != null && resolved.InitialValue.Length > 0)
                        {
                            hasRvaField = true;
                            break;
                        }
                    }
                }
            }
            if (!hasRvaField)
                return false;

            foreach (MethodDef m in type.Methods)
            {
                if (m.IsStatic && !m.IsConstructor && m.HasBody && m.ReturnType?.FullName == "System.String")
                    return true;
            }

            return false;
        }

        /// <summary>
        /// 在严格受限的纯沙箱内尝试对静态字符串解密方法调用进行静态求值。
        /// 仅在完全无副作用且成功解出合法 UTF-16 字符串时返回 true。
        /// </summary>
        public bool TryEvaluateStringCall(MethodDef method, object[] args, out string decoded)
        {
            decoded = null;
            if (method == null || !method.IsStatic || method.IsConstructor || !method.HasBody)
                return false;
            if (method.ReturnType?.FullName != "System.String")
                return false;
            if (method.HasGenericParameters || method.DeclaringType == null)
                return false;

            int expectedParams = method.MethodSig?.Params?.Count ?? 0;
            if ((args?.Length ?? 0) != expectedParams)
                return false;

            TypeDef ownerType = method.DeclaringType;
            DecrypterTypeState state = GetOrInitializeType(ownerType);
            if (!state.Valid)
                return false;

            if (expectedParams == 0 && state.ZeroArgCache.TryGetValue(method, out string cached))
            {
                decoded = cached;
                return cached != null;
            }

            int steps = 0;
            if (!TryExecuteMethod(ownerType, state, method, args ?? Array.Empty<object>(), MaxCallSteps, ref steps, 0, out object retVal))
            {
                if (expectedParams == 0)
                    state.ZeroArgCache[method] = null;
                return false;
            }

            if (!(retVal is string s) || !IsValidDecodedString(s))
            {
                if (expectedParams == 0)
                    state.ZeroArgCache[method] = null;
                return false;
            }

            if (expectedParams == 0)
                state.ZeroArgCache[method] = s;

            decoded = s;
            return true;
        }

        private DecrypterTypeState GetOrInitializeType(TypeDef type)
        {
            if (_typeStates.TryGetValue(type, out DecrypterTypeState existing))
                return existing;

            var state = new DecrypterTypeState { Initialized = true, Valid = false };
            _typeStates[type] = state;

            if (!IsCandidateDecrypterType(type))
                return state;

            MethodDef cctor = type.FindStaticConstructor();
            if (cctor == null || !cctor.HasBody)
                return state;

            // 在安全沙箱内执行 .cctor，初始化静态字节表和缓存数组
            int steps = 0;
            if (TryExecuteMethod(type, state, cctor, Array.Empty<object>(), MaxCctorSteps, ref steps, 0, out _))
            {
                state.Valid = true;
            }

            return state;
        }

        private static bool IsValidDecodedString(string s)
        {
            if (s == null || s.Length > MaxDecodedStringLength)
                return false;

            // 校验代理项配对合法，防止生成不可编译的孤立代理字符字面量
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (char.IsHighSurrogate(c))
                {
                    if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1]))
                        return false;
                    i++;
                }
                else if (char.IsLowSurrogate(c))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool TryExecuteMethod(
            TypeDef ownerType,
            DecrypterTypeState state,
            MethodDef method,
            object[] args,
            int maxSteps,
            ref int steps,
            int depth,
            out object returnValue)
        {
            returnValue = null;
            if (depth > MaxRecursionDepth || method == null || !method.HasBody)
                return false;

            CilBody body = method.Body;
            var instrs = body.Instructions;
            if (instrs == null || instrs.Count == 0)
                return false;

            // 构建指令 -> 索引映射表以支持 O(1) 跳转
            var indexMap = new Dictionary<Instruction, int>(instrs.Count);
            for (int i = 0; i < instrs.Count; i++)
                indexMap[instrs[i]] = i;

            object[] locals = new object[body.Variables.Count];
            for (int i = 0; i < body.Variables.Count; i++)
                locals[i] = DefaultValueFor(body.Variables[i].Type);

            var stack = new Stack<object>(16);
            int ip = 0;

            while (ip >= 0 && ip < instrs.Count)
            {
                if (++steps > maxSteps)
                    return false;

                Instruction ins = instrs[ip];
                Code code = ins.OpCode.Code;
                ip++;

                switch (code)
                {
                    case Code.Nop:
                        break;

                    case Code.Dup:
                        if (stack.Count < 1) return false;
                        stack.Push(stack.Peek());
                        break;

                    case Code.Pop:
                        if (stack.Count < 1) return false;
                        stack.Pop();
                        break;

                    case Code.Ret:
                        if (method.ReturnType?.ElementType == ElementType.Void)
                        {
                            returnValue = null;
                            return true;
                        }
                        if (stack.Count < 1) return false;
                        returnValue = stack.Pop();
                        return true;

                    case Code.Throw:
                        return false;

                    // --- 常量 ---
                    case Code.Ldnull: stack.Push(null); break;
                    case Code.Ldc_I4_M1: stack.Push(-1); break;
                    case Code.Ldc_I4_0: stack.Push(0); break;
                    case Code.Ldc_I4_1: stack.Push(1); break;
                    case Code.Ldc_I4_2: stack.Push(2); break;
                    case Code.Ldc_I4_3: stack.Push(3); break;
                    case Code.Ldc_I4_4: stack.Push(4); break;
                    case Code.Ldc_I4_5: stack.Push(5); break;
                    case Code.Ldc_I4_6: stack.Push(6); break;
                    case Code.Ldc_I4_7: stack.Push(7); break;
                    case Code.Ldc_I4_8: stack.Push(8); break;
                    case Code.Ldc_I4_S: stack.Push((int)(sbyte)ins.Operand); break;
                    case Code.Ldc_I4: stack.Push((int)ins.Operand); break;
                    case Code.Ldc_I8: stack.Push((long)ins.Operand); break;
                    case Code.Ldstr: stack.Push((string)ins.Operand); break;

                    case Code.Ldtoken:
                        if (ins.Operand is IField tokenField)
                            stack.Push(tokenField.ResolveFieldDef());
                        else
                            return false;
                        break;

                    // --- 参数 ---
                    case Code.Ldarg_0: if (!PushArg(stack, args, 0)) return false; break;
                    case Code.Ldarg_1: if (!PushArg(stack, args, 1)) return false; break;
                    case Code.Ldarg_2: if (!PushArg(stack, args, 2)) return false; break;
                    case Code.Ldarg_3: if (!PushArg(stack, args, 3)) return false; break;
                    case Code.Ldarg_S:
                    case Code.Ldarg:
                        if (!TryGetArgIndex(ins.Operand, out int argIdx) || !PushArg(stack, args, argIdx))
                            return false;
                        break;
                    case Code.Starg_S:
                    case Code.Starg:
                        if (stack.Count < 1 || !TryGetArgIndex(ins.Operand, out int stArgIdx) || stArgIdx < 0 || stArgIdx >= args.Length)
                            return false;
                        args[stArgIdx] = stack.Pop();
                        break;

                    // --- 局部变量 ---
                    case Code.Ldloc_0: if (!PushLoc(stack, locals, 0)) return false; break;
                    case Code.Ldloc_1: if (!PushLoc(stack, locals, 1)) return false; break;
                    case Code.Ldloc_2: if (!PushLoc(stack, locals, 2)) return false; break;
                    case Code.Ldloc_3: if (!PushLoc(stack, locals, 3)) return false; break;
                    case Code.Ldloc_S:
                    case Code.Ldloc:
                        if (!TryGetLocIndex(ins.Operand, out int ldLocIdx) || !PushLoc(stack, locals, ldLocIdx))
                            return false;
                        break;
                    case Code.Stloc_0: if (!PopLoc(stack, locals, 0)) return false; break;
                    case Code.Stloc_1: if (!PopLoc(stack, locals, 1)) return false; break;
                    case Code.Stloc_2: if (!PopLoc(stack, locals, 2)) return false; break;
                    case Code.Stloc_3: if (!PopLoc(stack, locals, 3)) return false; break;
                    case Code.Stloc_S:
                    case Code.Stloc:
                        if (!TryGetLocIndex(ins.Operand, out int stLocIdx) || !PopLoc(stack, locals, stLocIdx))
                            return false;
                        break;

                    // --- 同类静态字段读写（严格限制在 ownerType 内部，防止外部副作用） ---
                    case Code.Ldsfld:
                        {
                            FieldDef fd = (ins.Operand as IField)?.ResolveFieldDef();
                            if (fd == null || !fd.IsStatic || fd.DeclaringType != ownerType)
                                return false;
                            stack.Push(state.StaticFields.TryGetValue(fd, out object val) ? val : DefaultValueFor(fd.FieldType));
                            break;
                        }
                    case Code.Stsfld:
                        {
                            if (stack.Count < 1) return false;
                            FieldDef fd = (ins.Operand as IField)?.ResolveFieldDef();
                            if (fd == null || !fd.IsStatic || fd.DeclaringType != ownerType)
                                return false;
                            state.StaticFields[fd] = stack.Pop();
                            break;
                        }

                    // --- 数组分配、长度与读写 ---
                    case Code.Newarr:
                        {
                            if (stack.Count < 1 || !TryToInt32(stack.Pop(), out int len) || len < 0 || len > MaxArrayLength)
                                return false;
                            string elemName = (ins.Operand as ITypeDefOrRef)?.FullName;
                            switch (elemName)
                            {
                                case "System.Byte": stack.Push(new byte[len]); break;
                                case "System.SByte": stack.Push(new sbyte[len]); break;
                                case "System.Char": stack.Push(new char[len]); break;
                                case "System.Int16": stack.Push(new short[len]); break;
                                case "System.UInt16": stack.Push(new ushort[len]); break;
                                case "System.Int32": stack.Push(new int[len]); break;
                                case "System.UInt32": stack.Push(new uint[len]); break;
                                case "System.Int64": stack.Push(new long[len]); break;
                                case "System.String": stack.Push(new string[len]); break;
                                case "System.Object": stack.Push(new object[len]); break;
                                default: return false;
                            }
                            break;
                        }
                    case Code.Ldlen:
                        {
                            if (stack.Count < 1 || !(stack.Pop() is Array arr))
                                return false;
                            stack.Push(arr.Length);
                            break;
                        }
                    case Code.Ldelem_U1:
                    case Code.Ldelem_I1:
                    case Code.Ldelem_U2:
                    case Code.Ldelem_I2:
                    case Code.Ldelem_I4:
                    case Code.Ldelem_U4:
                    case Code.Ldelem_I8:
                    case Code.Ldelem_Ref:
                    case Code.Ldelem:
                        {
                            if (stack.Count < 2) return false;
                            if (!TryToInt32(stack.Pop(), out int idx)) return false;
                            if (!(stack.Pop() is Array arr) || idx < 0 || idx >= arr.Length) return false;
                            object elem = arr.GetValue(idx);
                            if (elem is byte b) stack.Push((int)b);
                            else if (elem is sbyte sb) stack.Push((int)sb);
                            else if (elem is ushort us) stack.Push((int)us);
                            else if (elem is short sh) stack.Push((int)sh);
                            else if (elem is char ch) stack.Push((int)ch);
                            else if (elem is uint ui) stack.Push(unchecked((int)ui));
                            else stack.Push(elem);
                            break;
                        }
                    case Code.Stelem_I1:
                    case Code.Stelem_I2:
                    case Code.Stelem_I4:
                    case Code.Stelem_I8:
                    case Code.Stelem_Ref:
                    case Code.Stelem:
                        {
                            if (stack.Count < 3) return false;
                            object val = stack.Pop();
                            if (!TryToInt32(stack.Pop(), out int idx)) return false;
                            if (!(stack.Pop() is Array arr) || idx < 0 || idx >= arr.Length) return false;
                            if (!TryStoreArrayElement(arr, idx, val)) return false;
                            break;
                        }

                    // --- 算术与位运算 ---
                    case Code.Add:
                    case Code.Sub:
                    case Code.Mul:
                    case Code.Div:
                    case Code.Div_Un:
                    case Code.Rem:
                    case Code.Rem_Un:
                    case Code.And:
                    case Code.Or:
                    case Code.Xor:
                    case Code.Shl:
                    case Code.Shr:
                    case Code.Shr_Un:
                        {
                            if (stack.Count < 2) return false;
                            object b = stack.Pop();
                            object a = stack.Pop();
                            if (!TryEvalBinaryInt(code, a, b, out object res))
                                return false;
                            stack.Push(res);
                            break;
                        }
                    case Code.Neg:
                        {
                            if (stack.Count < 1) return false;
                            object v = stack.Pop();
                            if (v is long l) stack.Push(unchecked(-l));
                            else if (TryToInt32(v, out int iv)) stack.Push(unchecked(-iv));
                            else return false;
                            break;
                        }
                    case Code.Not:
                        {
                            if (stack.Count < 1) return false;
                            object v = stack.Pop();
                            if (v is long l) stack.Push(~l);
                            else if (TryToInt32(v, out int iv)) stack.Push(~iv);
                            else return false;
                            break;
                        }

                    // --- 类型转换 ---
                    case Code.Conv_I1:
                        if (stack.Count < 1 || !TryToInt64(stack.Pop(), out long c1)) return false;
                        stack.Push((int)unchecked((sbyte)c1));
                        break;
                    case Code.Conv_U1:
                        if (stack.Count < 1 || !TryToInt64(stack.Pop(), out long cu1)) return false;
                        stack.Push((int)unchecked((byte)cu1));
                        break;
                    case Code.Conv_I2:
                        if (stack.Count < 1 || !TryToInt64(stack.Pop(), out long c2)) return false;
                        stack.Push((int)unchecked((short)c2));
                        break;
                    case Code.Conv_U2:
                        if (stack.Count < 1 || !TryToInt64(stack.Pop(), out long cu2)) return false;
                        stack.Push((int)unchecked((ushort)cu2));
                        break;
                    case Code.Conv_I4:
                    case Code.Conv_U4:
                    case Code.Conv_I:
                    case Code.Conv_U:
                        if (stack.Count < 1 || !TryToInt64(stack.Pop(), out long c4)) return false;
                        stack.Push(unchecked((int)c4));
                        break;
                    case Code.Conv_I8:
                        if (stack.Count < 1 || !TryToInt64(stack.Pop(), out long c8)) return false;
                        stack.Push(c8);
                        break;
                    case Code.Conv_U8:
                        if (stack.Count < 1 || !TryToInt64(stack.Pop(), out long cu8)) return false;
                        stack.Push(unchecked((long)(ulong)(uint)cu8));
                        break;

                    // --- 比较 ---
                    case Code.Ceq:
                        {
                            if (stack.Count < 2) return false;
                            object b = stack.Pop();
                            object a = stack.Pop();
                            stack.Push(EvalEqual(a, b) ? 1 : 0);
                            break;
                        }
                    case Code.Clt:
                    case Code.Clt_Un:
                    case Code.Cgt:
                    case Code.Cgt_Un:
                        {
                            if (stack.Count < 2) return false;
                            object b = stack.Pop();
                            object a = stack.Pop();
                            if (!TryEvalCompare(code, a, b, out bool cmp))
                                return false;
                            stack.Push(cmp ? 1 : 0);
                            break;
                        }

                    // --- 分支 ---
                    case Code.Br:
                    case Code.Br_S:
                        if (!TryBranch(ins.Operand, indexMap, out ip)) return false;
                        break;
                    case Code.Brtrue:
                    case Code.Brtrue_S:
                        if (stack.Count < 1) return false;
                        if (IsTruthy(stack.Pop()) && !TryBranch(ins.Operand, indexMap, out ip)) return false;
                        break;
                    case Code.Brfalse:
                    case Code.Brfalse_S:
                        if (stack.Count < 1) return false;
                        if (!IsTruthy(stack.Pop()) && !TryBranch(ins.Operand, indexMap, out ip)) return false;
                        break;
                    case Code.Beq:
                    case Code.Beq_S:
                    case Code.Bne_Un:
                    case Code.Bne_Un_S:
                    case Code.Blt:
                    case Code.Blt_S:
                    case Code.Blt_Un:
                    case Code.Blt_Un_S:
                    case Code.Ble:
                    case Code.Ble_S:
                    case Code.Ble_Un:
                    case Code.Ble_Un_S:
                    case Code.Bgt:
                    case Code.Bgt_S:
                    case Code.Bgt_Un:
                    case Code.Bgt_Un_S:
                    case Code.Bge:
                    case Code.Bge_S:
                    case Code.Bge_Un:
                    case Code.Bge_Un_S:
                        {
                            if (stack.Count < 2) return false;
                            object b = stack.Pop();
                            object a = stack.Pop();
                            if (!TryEvalBranchCompare(code, a, b, out bool take)) return false;
                            if (take && !TryBranch(ins.Operand, indexMap, out ip)) return false;
                            break;
                        }
                    case Code.Switch:
                        {
                            if (stack.Count < 1 || !TryToInt32(stack.Pop(), out int swIdx)) return false;
                            if (ins.Operand is Instruction[] targets && swIdx >= 0 && swIdx < targets.Length)
                            {
                                if (!indexMap.TryGetValue(targets[swIdx], out ip))
                                    return false;
                            }
                            break;
                        }

                    // --- 白名单无副作用调用 ---
                    case Code.Call:
                    case Code.Callvirt:
                        {
                            if (!(ins.Operand is IMethod callee)) return false;
                            if (!TryExecuteWhitelistedCall(ownerType, state, callee, stack, maxSteps, ref steps, depth))
                                return false;
                            break;
                        }

                    default:
                        return false;
                }
            }

            return false;
        }

        private static bool TryExecuteWhitelistedCall(
            TypeDef ownerType,
            DecrypterTypeState state,
            IMethod callee,
            Stack<object> stack,
            int maxSteps,
            ref int steps,
            int depth)
        {
            string declType = callee.DeclaringType?.FullName ?? string.Empty;
            string name = callee.Name?.String ?? string.Empty;
            int paramCount = callee.MethodSig?.Params?.Count ?? 0;
            bool hasThis = callee.MethodSig?.HasThis ?? false;
            int popCount = paramCount + (hasThis ? 1 : 0);
            if (stack.Count < popCount)
                return false;

            object[] callArgs = new object[paramCount];
            for (int i = paramCount - 1; i >= 0; i--)
                callArgs[i] = stack.Pop();
            object thisObj = hasThis ? stack.Pop() : null;

            // 1) RuntimeHelpers.InitializeArray(Array, RuntimeFieldHandle)
            if (declType == "System.Runtime.CompilerServices.RuntimeHelpers" && name == "InitializeArray" && paramCount == 2)
            {
                if (!(callArgs[0] is Array targetArr) || !(callArgs[1] is FieldDef rvaField) || rvaField.InitialValue == null)
                    return false;
                byte[] src = rvaField.InitialValue;
                int targetBytes = Buffer.ByteLength(targetArr);
                int copyLen = Math.Min(src.Length, targetBytes);
                Buffer.BlockCopy(src, 0, targetArr, 0, copyLen);
                return true;
            }

            // 2) System.Text.Encoding 静态编码属性
            if (declType == "System.Text.Encoding" && !hasThis && paramCount == 0)
            {
                switch (name)
                {
                    case "get_UTF8": stack.Push(Encoding.UTF8); return true;
                    case "get_Unicode": stack.Push(Encoding.Unicode); return true;
                    case "get_ASCII": stack.Push(Encoding.ASCII); return true;
                    case "get_BigEndianUnicode": stack.Push(Encoding.BigEndianUnicode); return true;
                    case "get_UTF32": stack.Push(Encoding.UTF32); return true;
                }
            }

            // 3) System.Text.Encoding.GetString(byte[]) / GetString(byte[], int, int)
            if (declType == "System.Text.Encoding" && hasThis && name == "GetString" && thisObj is Encoding enc)
            {
                if (paramCount == 1 && callArgs[0] is byte[] bytes1)
                {
                    if (bytes1.Length > MaxDecodedStringLength * 4) return false;
                    stack.Push(enc.GetString(bytes1));
                    return true;
                }
                if (paramCount == 3 && callArgs[0] is byte[] bytes3
                    && TryToInt32(callArgs[1], out int offset)
                    && TryToInt32(callArgs[2], out int count))
                {
                    if (offset < 0 || count < 0 || offset + count > bytes3.Length || count > MaxDecodedStringLength * 4)
                        return false;
                    stack.Push(enc.GetString(bytes3, offset, count));
                    return true;
                }
                return false;
            }

            // 4) System.Convert.FromBase64String(string)
            if (declType == "System.Convert" && !hasThis && name == "FromBase64String" && paramCount == 1 && callArgs[0] is string b64)
            {
                try
                {
                    stack.Push(Convert.FromBase64String(b64));
                    return true;
                }
                catch
                {
                    return false;
                }
            }

            // 5) System.String 无副作用辅助
            if (declType == "System.String")
            {
                if (!hasThis && name == "Intern" && paramCount == 1 && callArgs[0] is string sIntern)
                {
                    stack.Push(sIntern);
                    return true;
                }
                if (!hasThis && name == "IsNullOrEmpty" && paramCount == 1)
                {
                    stack.Push(string.IsNullOrEmpty(callArgs[0] as string) ? 1 : 0);
                    return true;
                }
                if (hasThis && name == "get_Length" && paramCount == 0 && thisObj is string sLen)
                {
                    stack.Push(sLen.Length);
                    return true;
                }
                if (hasThis && name == "get_Chars" && paramCount == 1 && thisObj is string sCh && TryToInt32(callArgs[0], out int chIdx))
                {
                    if (chIdx < 0 || chIdx >= sCh.Length) return false;
                    stack.Push((int)sCh[chIdx]);
                    return true;
                }
                if (hasThis && name == "Substring" && thisObj is string sSub)
                {
                    if (paramCount == 1 && TryToInt32(callArgs[0], out int start) && start >= 0 && start <= sSub.Length)
                    {
                        stack.Push(sSub.Substring(start));
                        return true;
                    }
                    if (paramCount == 2 && TryToInt32(callArgs[0], out int start2) && TryToInt32(callArgs[1], out int len2)
                        && start2 >= 0 && len2 >= 0 && start2 + len2 <= sSub.Length)
                    {
                        stack.Push(sSub.Substring(start2, len2));
                        return true;
                    }
                    return false;
                }
            }

            // 6) Buffer.BlockCopy / Array.Copy
            if (declType == "System.Buffer" && !hasThis && name == "BlockCopy" && paramCount == 5
                && callArgs[0] is Array srcB && TryToInt32(callArgs[1], out int srcOff)
                && callArgs[2] is Array dstB && TryToInt32(callArgs[3], out int dstOff)
                && TryToInt32(callArgs[4], out int cntB))
            {
                try
                {
                    Buffer.BlockCopy(srcB, srcOff, dstB, dstOff, cntB);
                    return true;
                }
                catch { return false; }
            }

            // 7) 同解密类型内部的静态辅助方法（例如 getter 调用 a_(cacheIdx, offset, len)）
            MethodDef targetDef = callee.ResolveMethodDef();
            if (targetDef != null && targetDef.IsStatic && targetDef.DeclaringType == ownerType && targetDef.HasBody)
            {
                if (!TryExecuteMethod(ownerType, state, targetDef, callArgs, maxSteps, ref steps, depth + 1, out object nestedRet))
                    return false;
                if (targetDef.ReturnType?.ElementType != ElementType.Void)
                    stack.Push(nestedRet);
                return true;
            }

            return false;
        }

        private static bool PushArg(Stack<object> stack, object[] args, int index)
        {
            if (index < 0 || index >= args.Length) return false;
            stack.Push(args[index]);
            return true;
        }

        private static bool PushLoc(Stack<object> stack, object[] locals, int index)
        {
            if (index < 0 || index >= locals.Length) return false;
            stack.Push(locals[index]);
            return true;
        }

        private static bool PopLoc(Stack<object> stack, object[] locals, int index)
        {
            if (stack.Count < 1 || index < 0 || index >= locals.Length) return false;
            locals[index] = stack.Pop();
            return true;
        }

        private static bool TryGetArgIndex(object operand, out int index)
        {
            if (operand is Parameter p)
            {
                index = p.MethodSigIndex >= 0 ? p.MethodSigIndex : p.Index;
                return true;
            }
            if (operand is int i) { index = i; return true; }
            if (operand is ushort us) { index = us; return true; }
            if (operand is byte b) { index = b; return true; }
            index = -1;
            return false;
        }

        private static bool TryGetLocIndex(object operand, out int index)
        {
            if (operand is Local l) { index = l.Index; return true; }
            if (operand is int i) { index = i; return true; }
            if (operand is ushort us) { index = us; return true; }
            if (operand is byte b) { index = b; return true; }
            index = -1;
            return false;
        }

        private static bool TryBranch(object operand, Dictionary<Instruction, int> indexMap, out int nextIp)
        {
            if (operand is Instruction target && indexMap.TryGetValue(target, out nextIp))
                return true;
            nextIp = -1;
            return false;
        }

        private static object DefaultValueFor(TypeSig type)
        {
            if (type == null) return null;
            switch (type.ElementType)
            {
                case ElementType.Boolean:
                case ElementType.I1:
                case ElementType.U1:
                case ElementType.I2:
                case ElementType.U2:
                case ElementType.Char:
                case ElementType.I4:
                case ElementType.U4:
                case ElementType.I:
                case ElementType.U:
                    return 0;
                case ElementType.I8:
                case ElementType.U8:
                    return 0L;
                default:
                    return null;
            }
        }

        private static bool TryToInt32(object v, out int result)
        {
            switch (v)
            {
                case int i: result = i; return true;
                case uint ui: result = unchecked((int)ui); return true;
                case long l: result = unchecked((int)l); return true;
                case ulong ul: result = unchecked((int)ul); return true;
                case short s: result = s; return true;
                case ushort us: result = us; return true;
                case byte b: result = b; return true;
                case sbyte sb: result = sb; return true;
                case char c: result = c; return true;
                case bool bo: result = bo ? 1 : 0; return true;
                default: result = 0; return false;
            }
        }

        private static bool TryToInt64(object v, out long result)
        {
            switch (v)
            {
                case long l: result = l; return true;
                case ulong ul: result = unchecked((long)ul); return true;
                case int i: result = i; return true;
                case uint ui: result = ui; return true;
                case short s: result = s; return true;
                case ushort us: result = us; return true;
                case byte b: result = b; return true;
                case sbyte sb: result = sb; return true;
                case char c: result = c; return true;
                case bool bo: result = bo ? 1L : 0L; return true;
                default: result = 0; return false;
            }
        }

        private static bool TryStoreArrayElement(Array arr, int idx, object val)
        {
            switch (arr)
            {
                case byte[] ba:
                    if (!TryToInt32(val, out int bv)) return false;
                    ba[idx] = unchecked((byte)bv);
                    return true;
                case sbyte[] sba:
                    if (!TryToInt32(val, out int sbv)) return false;
                    sba[idx] = unchecked((sbyte)sbv);
                    return true;
                case char[] ca:
                    if (!TryToInt32(val, out int cv)) return false;
                    ca[idx] = unchecked((char)cv);
                    return true;
                case short[] sha:
                    if (!TryToInt32(val, out int shv)) return false;
                    sha[idx] = unchecked((short)shv);
                    return true;
                case ushort[] usha:
                    if (!TryToInt32(val, out int ushv)) return false;
                    usha[idx] = unchecked((ushort)ushv);
                    return true;
                case int[] ia:
                    if (!TryToInt32(val, out int iv)) return false;
                    ia[idx] = iv;
                    return true;
                case uint[] uia:
                    if (!TryToInt32(val, out int uiv)) return false;
                    uia[idx] = unchecked((uint)uiv);
                    return true;
                case long[] la:
                    if (!TryToInt64(val, out long lv)) return false;
                    la[idx] = lv;
                    return true;
                case string[] sa:
                    if (val != null && !(val is string)) return false;
                    sa[idx] = (string)val;
                    return true;
                case object[] oa:
                    oa[idx] = val;
                    return true;
                default:
                    return false;
            }
        }

        private static bool TryEvalBinaryInt(Code code, object a, object b, out object result)
        {
            result = null;
            bool isLong = a is long || b is long;
            if (isLong)
            {
                if (!TryToInt64(a, out long la) || !TryToInt64(b, out long lb))
                    return false;
                switch (code)
                {
                    case Code.Add: result = unchecked(la + lb); return true;
                    case Code.Sub: result = unchecked(la - lb); return true;
                    case Code.Mul: result = unchecked(la * lb); return true;
                    case Code.Div: if (lb == 0) return false; result = unchecked(la / lb); return true;
                    case Code.Div_Un: if (lb == 0) return false; result = unchecked((long)((ulong)la / (ulong)lb)); return true;
                    case Code.Rem: if (lb == 0) return false; result = unchecked(la % lb); return true;
                    case Code.Rem_Un: if (lb == 0) return false; result = unchecked((long)((ulong)la % (ulong)lb)); return true;
                    case Code.And: result = la & lb; return true;
                    case Code.Or: result = la | lb; return true;
                    case Code.Xor: result = la ^ lb; return true;
                    case Code.Shl: result = la << (int)(lb & 63); return true;
                    case Code.Shr: result = la >> (int)(lb & 63); return true;
                    case Code.Shr_Un: result = unchecked((long)((ulong)la >> (int)(lb & 63))); return true;
                    default: return false;
                }
            }
            else
            {
                if (!TryToInt32(a, out int ia) || !TryToInt32(b, out int ib))
                    return false;
                switch (code)
                {
                    case Code.Add: result = unchecked(ia + ib); return true;
                    case Code.Sub: result = unchecked(ia - ib); return true;
                    case Code.Mul: result = unchecked(ia * ib); return true;
                    case Code.Div: if (ib == 0) return false; result = unchecked(ia / ib); return true;
                    case Code.Div_Un: if (ib == 0) return false; result = unchecked((int)((uint)ia / (uint)ib)); return true;
                    case Code.Rem: if (ib == 0) return false; result = unchecked(ia % ib); return true;
                    case Code.Rem_Un: if (ib == 0) return false; result = unchecked((int)((uint)ia % (uint)ib)); return true;
                    case Code.And: result = ia & ib; return true;
                    case Code.Or: result = ia | ib; return true;
                    case Code.Xor: result = ia ^ ib; return true;
                    case Code.Shl: result = ia << (ib & 31); return true;
                    case Code.Shr: result = ia >> (ib & 31); return true;
                    case Code.Shr_Un: result = unchecked((int)((uint)ia >> (ib & 31))); return true;
                    default: return false;
                }
            }
        }

        private static bool IsTruthy(object v)
        {
            if (v == null) return false;
            if (v is int i) return i != 0;
            if (v is long l) return l != 0;
            if (v is bool b) return b;
            return true;
        }

        private static bool EvalEqual(object a, object b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null && TryToInt64(b, out long lb0) && lb0 == 0) return true;
            if (b == null && TryToInt64(a, out long la0) && la0 == 0) return true;
            if (a == null || b == null) return false;
            if (TryToInt64(a, out long la) && TryToInt64(b, out long lb))
                return la == lb;
            return Equals(a, b);
        }

        private static bool TryEvalCompare(Code code, object a, object b, out bool result)
        {
            result = false;
            if (!TryToInt64(a, out long la) || !TryToInt64(b, out long lb))
            {
                // 引用非空比较：cgt.un(ref, null)
                if (code == Code.Cgt_Un && (b == null || (TryToInt64(b, out long z) && z == 0)))
                {
                    result = a != null;
                    return true;
                }
                return false;
            }
            switch (code)
            {
                case Code.Clt: result = la < lb; return true;
                case Code.Clt_Un: result = (ulong)la < (ulong)lb; return true;
                case Code.Cgt: result = la > lb; return true;
                case Code.Cgt_Un: result = (ulong)la > (ulong)lb; return true;
                default: return false;
            }
        }

        private static bool TryEvalBranchCompare(Code code, object a, object b, out bool take)
        {
            take = false;
            switch (code)
            {
                case Code.Beq:
                case Code.Beq_S:
                    take = EvalEqual(a, b);
                    return true;
                case Code.Bne_Un:
                case Code.Bne_Un_S:
                    take = !EvalEqual(a, b);
                    return true;
            }
            if (!TryToInt64(a, out long la) || !TryToInt64(b, out long lb))
                return false;

            switch (code)
            {
                case Code.Blt:
                case Code.Blt_S: take = la < lb; return true;
                case Code.Blt_Un:
                case Code.Blt_Un_S: take = (ulong)la < (ulong)lb; return true;
                case Code.Ble:
                case Code.Ble_S: take = la <= lb; return true;
                case Code.Ble_Un:
                case Code.Ble_Un_S: take = (ulong)la <= (ulong)lb; return true;
                case Code.Bgt:
                case Code.Bgt_S: take = la > lb; return true;
                case Code.Bgt_Un:
                case Code.Bgt_Un_S: take = (ulong)la > (ulong)lb; return true;
                case Code.Bge:
                case Code.Bge_S: take = la >= lb; return true;
                case Code.Bge_Un:
                case Code.Bge_Un_S: take = (ulong)la >= (ulong)lb; return true;
                default: return false;
            }
        }
    }

    /// <summary>
    /// 在 C# AST 中将对无副作用混淆器字符串解密静态方法的调用直接反写为明文 C# 字符串字面量。
    /// 同步消除了跨分批/混淆器辅助类命名导致的 CS0400/可读性障碍。
    /// </summary>
    internal sealed class ObfuscatedStringEvaluationTransform : DepthFirstAstVisitor
    {
        private readonly ObfuscatedStringEvaluator _evaluator;
        private readonly TypeDef _currentType;

        public ObfuscatedStringEvaluationTransform(ObfuscatedStringEvaluator evaluator, TypeDef currentType)
        {
            _evaluator = evaluator;
            _currentType = currentType;
        }

        public override void VisitInvocationExpression(InvocationExpression inv)
        {
            base.VisitInvocationExpression(inv);
            if (_evaluator == null || inv.Parent == null)
                return;

            IMethod methodRef = inv.Annotation<IMethod>() ?? (inv.Target as MemberReferenceExpression)?.Annotation<IMethod>();
            if (methodRef == null)
                return;

            // 快速过滤：必须是静态且返回 string 的方法
            if (methodRef.MethodSig == null || methodRef.MethodSig.HasThis)
                return;
            if (methodRef.MethodSig.RetType?.FullName != "System.String")
                return;

            // 提取全常量实参
            object[] args = new object[inv.Arguments.Count];
            int idx = 0;
            foreach (Expression arg in inv.Arguments)
            {
                if (!TryExtractConstantArg(arg, out object val))
                    return;
                args[idx++] = val;
            }

            MethodDef md = methodRef.ResolveMethodDef();
            if (md == null)
                return;

            // 不在解密类型自己的实现体内部（如 a_ 自身或同类递归包装体）胡乱自替换；
            // 但如果在业务类或其他类中调用该解密方法，全部直接求值替换为真实明文字符串字面量！
            if (_currentType != null && md.DeclaringType == _currentType)
                return;

            if (_evaluator.TryEvaluateStringCall(md, args, out string decoded))
            {
                inv.ReplaceWith(new PrimitiveExpression(decoded));
            }
        }

        private static bool TryExtractConstantArg(Expression expr, out object value)
        {
            value = null;
            expr = AstTypeHelper.UnwrapParentheses(expr);
            if (expr is PrimitiveExpression prim && prim.Value != null)
            {
                switch (prim.Value)
                {
                    case int _:
                    case uint _:
                    case long _:
                    case ulong _:
                    case short _:
                    case ushort _:
                    case byte _:
                    case sbyte _:
                    case string _:
                    case bool _:
                        value = prim.Value;
                        return true;
                }
            }
            if (expr is UnaryOperatorExpression unary && unary.Operator == UnaryOperatorType.Minus
                && TryExtractConstantArg(unary.Expression, out object inner))
            {
                if (inner is int i) { value = unchecked(-i); return true; }
                if (inner is long l) { value = unchecked(-l); return true; }
            }
            if (expr is CastExpression cast && TryExtractConstantArg(cast.Expression, out object castInner))
            {
                value = castInner;
                return true;
            }
            return false;
        }
    }
}
