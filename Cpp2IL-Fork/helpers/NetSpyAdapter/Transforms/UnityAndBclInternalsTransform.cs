using System;
using System.Collections.Generic;
using System.Linq;
using dnlib.DotNet;
using ICSharpCode.Decompiler.Ast;
using ICSharpCode.NRefactory.CSharp;

namespace NetSpyAdapter.Transforms
{
    /// <summary>
    /// Rewrites IL2CPP-inlined Unity and BCL private fields and internal helpers back to
    /// their exact semantically equivalent public C# APIs (inspired by Cpp2CS LibraryInternals).
    /// All rewrites are gated by exact declaring-type verification via dnlib annotations or
    /// fully-qualified type targets so unrelated user types are never touched.
    /// </summary>
    internal sealed class UnityAndBclInternalsTransform : DepthFirstAstVisitor
    {
        private readonly ModuleDef _module;
        private readonly TypeDef _currentType;
        private Dictionary<string, TypeSig> _scopeTypes;

        private static readonly Dictionary<(string Type, string Field), (string Prop, bool Writable)> MemberMap =
            new Dictionary<(string, string), (string, bool)>
            {
                // UnityEngine.Vector3 static private constant fields
                { ("UnityEngine.Vector3", "zeroVector"), ("zero", false) },
                { ("UnityEngine.Vector3", "oneVector"), ("one", false) },
                { ("UnityEngine.Vector3", "upVector"), ("up", false) },
                { ("UnityEngine.Vector3", "downVector"), ("down", false) },
                { ("UnityEngine.Vector3", "leftVector"), ("left", false) },
                { ("UnityEngine.Vector3", "rightVector"), ("right", false) },
                { ("UnityEngine.Vector3", "forwardVector"), ("forward", false) },
                { ("UnityEngine.Vector3", "backVector"), ("back", false) },
                { ("UnityEngine.Vector3", "positiveInfinityVector"), ("positiveInfinity", false) },
                { ("UnityEngine.Vector3", "negativeInfinityVector"), ("negativeInfinity", false) },

                // UnityEngine.Vector2 static private constant fields
                { ("UnityEngine.Vector2", "zeroVector"), ("zero", false) },
                { ("UnityEngine.Vector2", "oneVector"), ("one", false) },
                { ("UnityEngine.Vector2", "upVector"), ("up", false) },
                { ("UnityEngine.Vector2", "downVector"), ("down", false) },
                { ("UnityEngine.Vector2", "leftVector"), ("left", false) },
                { ("UnityEngine.Vector2", "rightVector"), ("right", false) },
                { ("UnityEngine.Vector2", "positiveInfinityVector"), ("positiveInfinity", false) },
                { ("UnityEngine.Vector2", "negativeInfinityVector"), ("negativeInfinity", false) },

                // UnityEngine.Vector4 static private constant fields
                { ("UnityEngine.Vector4", "zeroVector"), ("zero", false) },
                { ("UnityEngine.Vector4", "oneVector"), ("one", false) },
                { ("UnityEngine.Vector4", "positiveInfinityVector"), ("positiveInfinity", false) },
                { ("UnityEngine.Vector4", "negativeInfinityVector"), ("negativeInfinity", false) },

                // UnityEngine.Quaternion / Matrix4x4 static private constant fields
                { ("UnityEngine.Quaternion", "identityQuaternion"), ("identity", false) },
                { ("UnityEngine.Matrix4x4", "zeroMatrix"), ("zero", false) },
                { ("UnityEngine.Matrix4x4", "identityMatrix"), ("identity", false) },

                // UnityEngine.Ray private struct fields
                { ("UnityEngine.Ray", "m_Origin"), ("origin", true) },
                { ("UnityEngine.Ray", "m_Direction"), ("direction", true) },

                // UnityEngine.RaycastHit private struct fields
                { ("UnityEngine.RaycastHit", "m_Point"), ("point", true) },
                { ("UnityEngine.RaycastHit", "m_Normal"), ("normal", true) },
                { ("UnityEngine.RaycastHit", "m_FaceID"), ("triangleIndex", false) },
                { ("UnityEngine.RaycastHit", "m_Distance"), ("distance", true) },
                { ("UnityEngine.RaycastHit", "m_UV"), ("textureCoord", false) },

                // UnityEngine.RaycastHit2D private struct fields
                { ("UnityEngine.RaycastHit2D", "m_Centroid"), ("centroid", true) },
                { ("UnityEngine.RaycastHit2D", "m_Point"), ("point", true) },
                { ("UnityEngine.RaycastHit2D", "m_Normal"), ("normal", true) },
                { ("UnityEngine.RaycastHit2D", "m_Distance"), ("distance", true) },
                { ("UnityEngine.RaycastHit2D", "m_Fraction"), ("fraction", true) },
                { ("UnityEngine.RaycastHit2D", "m_Collider"), ("collider", false) },

                // UnityEngine.ContactPoint private struct fields
                { ("UnityEngine.ContactPoint", "m_Point"), ("point", false) },
                { ("UnityEngine.ContactPoint", "m_Normal"), ("normal", false) },
                { ("UnityEngine.ContactPoint", "m_Separation"), ("separation", false) },

                // UnityEngine.Bounds private struct fields
                { ("UnityEngine.Bounds", "m_Center"), ("center", true) },
                { ("UnityEngine.Bounds", "m_Extents"), ("extents", true) },

                // UnityEngine.Rect private struct fields
                { ("UnityEngine.Rect", "m_XMin"), ("x", true) },
                { ("UnityEngine.Rect", "m_YMin"), ("y", true) },
                { ("UnityEngine.Rect", "m_Width"), ("width", true) },
                { ("UnityEngine.Rect", "m_Height"), ("height", true) },

                // UnityEngine.Plane private struct fields
                { ("UnityEngine.Plane", "m_Normal"), ("normal", true) },
                { ("UnityEngine.Plane", "m_Distance"), ("distance", true) },

                // UnityEngine.SceneManagement.Scene private handle
                { ("UnityEngine.SceneManagement.Scene", "m_Handle"), ("handle", false) },

                // UnityEngine.AI.NavMeshHit private struct fields
                { ("UnityEngine.AI.NavMeshHit", "m_Position"), ("position", true) },
                { ("UnityEngine.AI.NavMeshHit", "m_Normal"), ("normal", true) },
                { ("UnityEngine.AI.NavMeshHit", "m_Distance"), ("distance", true) },
                { ("UnityEngine.AI.NavMeshHit", "m_Mask"), ("mask", true) },
                { ("UnityEngine.AI.NavMeshHit", "m_Hit"), ("hit", true) },

                // UnityEngine.EventSystems.RaycastResult private struct field
                { ("UnityEngine.EventSystems.RaycastResult", "m_GameObject"), ("gameObject", true) },

                // UnityEngine.JointAngleLimits2D private struct fields
                { ("UnityEngine.JointAngleLimits2D", "m_LowerAngle"), ("min", true) },
                { ("UnityEngine.JointAngleLimits2D", "m_UpperAngle"), ("max", true) },

                // UnityEngine.Keyframe private struct fields
                { ("UnityEngine.Keyframe", "m_Time"), ("time", true) },
                { ("UnityEngine.Keyframe", "m_Value"), ("value", true) },
                { ("UnityEngine.Keyframe", "m_InTangent"), ("inTangent", true) },
                { ("UnityEngine.Keyframe", "m_OutTangent"), ("outTangent", true) },
                { ("UnityEngine.Keyframe", "m_WeightedMode"), ("weightedMode", true) },
                { ("UnityEngine.Keyframe", "m_InWeight"), ("inWeight", true) },
                { ("UnityEngine.Keyframe", "m_OutWeight"), ("outWeight", true) },

                // UnityEngine.Touch private struct fields
                { ("UnityEngine.Touch", "m_FingerId"), ("fingerId", true) },
                { ("UnityEngine.Touch", "m_Position"), ("position", true) },
                { ("UnityEngine.Touch", "m_RawPosition"), ("rawPosition", true) },
                { ("UnityEngine.Touch", "m_PositionDelta"), ("deltaPosition", true) },
                { ("UnityEngine.Touch", "m_TimeDelta"), ("deltaTime", true) },
                { ("UnityEngine.Touch", "m_TapCount"), ("tapCount", true) },
                { ("UnityEngine.Touch", "m_Phase"), ("phase", true) },
                { ("UnityEngine.Touch", "m_Type"), ("type", true) },
                { ("UnityEngine.Touch", "m_Pressure"), ("pressure", true) },
                { ("UnityEngine.Touch", "m_MaximumPossiblePressure"), ("maximumPossiblePressure", true) },
                { ("UnityEngine.Touch", "m_Radius"), ("radius", true) },
                { ("UnityEngine.Touch", "m_RadiusVariance"), ("radiusVariance", true) },
                { ("UnityEngine.Touch", "m_AltitudeAngle"), ("altitudeAngle", true) },
                { ("UnityEngine.Touch", "m_AzimuthAngle"), ("azimuthAngle", true) },

                // UnityEngine.UI / EventSystems private backing fields -> public properties
                { ("UnityEngine.UI.Button", "m_OnClick"), ("onClick", true) },
                { ("UnityEngine.EventSystems.BaseInputModule", "m_EventSystem"), ("eventSystem", false) },
                { ("UnityEngine.EventSystems.EventSystem", "m_CurrentSelected"), ("currentSelectedGameObject", false) },
                { ("UnityEngine.EventSystems.EventSystem", "m_HasFocus"), ("isFocused", false) },
                { ("UnityEngine.EventSystems.ExecuteEvents", "s_PointerEnterHandler"), ("pointerEnterHandler", false) },
                { ("UnityEngine.EventSystems.ExecuteEvents", "s_PointerExitHandler"), ("pointerExitHandler", false) },
                { ("UnityEngine.EventSystems.ExecuteEvents", "s_PointerDownHandler"), ("pointerDownHandler", false) },
                { ("UnityEngine.EventSystems.ExecuteEvents", "s_PointerUpHandler"), ("pointerUpHandler", false) },
                { ("UnityEngine.EventSystems.ExecuteEvents", "s_PointerClickHandler"), ("pointerClickHandler", false) },
                { ("UnityEngine.EventSystems.ExecuteEvents", "s_InitializePotentialDragHandler"), ("initializePotentialDrag", false) },
                { ("UnityEngine.EventSystems.ExecuteEvents", "s_BeginDragHandler"), ("beginDragHandler", false) },
                { ("UnityEngine.EventSystems.ExecuteEvents", "s_DragHandler"), ("dragHandler", false) },
                { ("UnityEngine.EventSystems.ExecuteEvents", "s_EndDragHandler"), ("endDragHandler", false) },
                { ("UnityEngine.EventSystems.ExecuteEvents", "s_DropHandler"), ("dropHandler", false) },
                { ("UnityEngine.EventSystems.ExecuteEvents", "s_ScrollHandler"), ("scrollHandler", false) },
                { ("UnityEngine.EventSystems.ExecuteEvents", "s_UpdateSelectedHandler"), ("updateSelectedHandler", false) },
                { ("UnityEngine.EventSystems.ExecuteEvents", "s_SelectHandler"), ("selectHandler", false) },
                { ("UnityEngine.EventSystems.ExecuteEvents", "s_DeselectHandler"), ("deselectHandler", false) },
                { ("UnityEngine.EventSystems.ExecuteEvents", "s_MoveHandler"), ("moveHandler", false) },
                { ("UnityEngine.EventSystems.ExecuteEvents", "s_SubmitHandler"), ("submitHandler", false) },
                { ("UnityEngine.EventSystems.ExecuteEvents", "s_CancelHandler"), ("cancelHandler", false) },
                { ("UnityEngine.Debug", "s_Logger"), ("unityLogger", false) },
                { ("UnityEngine.LayerMask", "m_Mask"), ("value", true) },
                { ("Unity.Profiling.ProfilerMarker", "m_Ptr"), ("Handle", false) },
                { ("UnityEngine.ResourceManagement.AsyncOperations.AsyncOperationHandle`1", "m_LocationName"), ("DebugName", false) },
                { ("UnityEngine.InputSystem.InputControlScheme", "m_Name"), ("name", false) },
                { ("UnityEngine.InputSystem.InputControlScheme", "m_DeviceRequirements"), ("deviceRequirements", false) },
                { ("UnityEngine.Splines.SplineAnimate", "m_Duration"), ("Duration", true) },
                { ("UnityEngine.Splines.SplineAnimate", "m_Playing"), ("IsPlaying", false) },
                { ("UnityEngine.Splines.SplineAnimate", "m_ElapsedTime"), ("ElapsedTime", true) },
                { ("UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset", "m_MainLightShadowmapResolution"), ("mainLightShadowmapResolution", false) },
                { ("UnityEngine.Vector2Int", "s_Up"), ("up", false) },
                { ("UnityEngine.Vector2Int", "s_Down"), ("down", false) },
                { ("UnityEngine.Vector2Int", "s_Left"), ("left", false) },
                { ("UnityEngine.Vector2Int", "s_Right"), ("right", false) },
                { ("UnityEngine.Vector2Int", "s_Zero"), ("zero", false) },
                { ("UnityEngine.Vector2Int", "s_One"), ("one", false) },
                { ("UnityEngine.Vector3Int", "s_Up"), ("up", false) },
                { ("UnityEngine.Vector3Int", "s_Down"), ("down", false) },
                { ("UnityEngine.Vector3Int", "s_Left"), ("left", false) },
                { ("UnityEngine.Vector3Int", "s_Right"), ("right", false) },
                { ("UnityEngine.Vector3Int", "s_Forward"), ("forward", false) },
                { ("UnityEngine.Vector3Int", "s_Back"), ("back", false) },
                { ("UnityEngine.Vector3Int", "s_Zero"), ("zero", false) },
                { ("UnityEngine.Vector3Int", "s_One"), ("one", false) },
                { ("UnityEngine.Playables.FrameData", "m_FrameID"), ("frameId", false) },
                { ("UnityEngine.Playables.FrameData", "m_DeltaTime"), ("deltaTime", false) },
                { ("UnityEngine.Playables.FrameData", "m_Weight"), ("weight", false) },
                { ("UnityEngine.Playables.FrameData", "m_EffectiveWeight"), ("effectiveWeight", false) },
                { ("UnityEngine.Playables.FrameData", "m_EffectiveParentDelay"), ("effectiveParentDelay", false) },
                { ("UnityEngine.Playables.FrameData", "m_EffectiveParentSpeed"), ("effectiveParentSpeed", false) },
                { ("UnityEngine.Playables.FrameData", "m_EffectiveSpeed"), ("effectiveSpeed", false) },
                { ("UnityEngine.Playables.FrameData", "m_EvaluationType"), ("evaluationType", false) },
                { ("UnityEngine.Playables.FrameData", "m_Output"), ("output", false) },
                { ("UnityEngine.UI.Selectable", "m_Interactable"), ("interactable", true) },
                { ("UnityEngine.UI.Graphic", "m_Color"), ("color", true) },
                { ("UnityEngine.UI.Image", "m_Sprite"), ("sprite", true) },
                { ("UnityEngine.UI.Text", "m_Text"), ("text", true) },
                { ("UnityEngine.UI.Toggle", "m_IsOn"), ("isOn", true) },
                { ("UnityEngine.UI.Slider", "m_Value"), ("value", true) },

                // BCL private fields -> public properties
                { ("System.RuntimeTypeHandle", "value"), ("Value", false) },
                { ("System.TimeSpan", "_ticks"), ("Ticks", false) },
                { ("System.Nullable`1", "hasValue"), ("HasValue", false) },
                { ("System.Nullable`1", "has_value"), ("HasValue", false) },
                { ("System.Nullable`1", "value"), ("Value", false) },
                { ("System.Collections.Generic.KeyValuePair`2", "key"), ("Key", false) },
                { ("System.Collections.Generic.KeyValuePair`2", "value"), ("Value", false) },
                { ("System.Collections.Generic.List`1/Enumerator", "_current"), ("Current", false) },
                { ("System.Collections.Generic.List`1/Enumerator", "current"), ("Current", false) },
                { ("System.Collections.Generic.Dictionary`2/Enumerator", "_current"), ("Current", false) },
                { ("System.Collections.Generic.Dictionary`2/Enumerator", "current"), ("Current", false) },
                { ("System.Collections.Generic.Dictionary`2/ValueCollection/Enumerator", "_currentValue"), ("Current", false) },
                { ("System.Collections.Generic.Dictionary`2/KeyCollection/Enumerator", "_currentKey"), ("Current", false) },
                { ("System.Collections.Generic.HashSet`1/Enumerator", "_current"), ("Current", false) },
                { ("System.Collections.Generic.HashSet`1/Enumerator", "current"), ("Current", false) },
                { ("System.Collections.Generic.List`1", "_size"), ("Count", false) },
                { ("System.Collections.Generic.Queue`1", "_size"), ("Count", false) },
                { ("System.Collections.Generic.Stack`1", "_size"), ("Count", false) },
                { ("System.Collections.Generic.SortedList`2", "_size"), ("Count", false) },
                { ("System.Collections.Generic.HashSet`1", "_count"), ("Count", false) },
                { ("System.Collections.Generic.LinkedList`1", "head"), ("First", false) },
                { ("System.ArraySegment`1", "_array"), ("Array", false) },
                { ("System.ArraySegment`1", "_offset"), ("Offset", false) },
                { ("System.ArraySegment`1", "_count"), ("Count", false) },
                { ("System.DateTimeOffset", "_dateTime"), ("DateTime", false) },
                { ("System.String", "_stringLength"), ("Length", false) },
                { ("System.String", "m_stringLength"), ("Length", false) },
            };

        private static readonly HashSet<string> PrimitiveWrapperTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "System.Boolean", "System.Byte", "System.SByte", "System.Char",
            "System.Int16", "System.UInt16", "System.Int32", "System.UInt32",
            "System.Int64", "System.UInt64", "System.Single", "System.Double",
            "System.IntPtr", "System.UIntPtr"
        };

        public UnityAndBclInternalsTransform(ModuleDef module, TypeDef currentType)
        {
            _module = module;
            _currentType = currentType;
        }

        public override void VisitMethodDeclaration(MethodDeclaration methodDeclaration)
        {
            var prev = _scopeTypes;
            _scopeTypes = AstTypeHelper.CollectMethodScopeTypes(methodDeclaration);
            base.VisitMethodDeclaration(methodDeclaration);
            _scopeTypes = prev;
        }

        public override void VisitConstructorDeclaration(ConstructorDeclaration constructorDeclaration)
        {
            var prev = _scopeTypes;
            _scopeTypes = AstTypeHelper.CollectMethodScopeTypes(constructorDeclaration);
            base.VisitConstructorDeclaration(constructorDeclaration);
            _scopeTypes = prev;
        }

        public override void VisitAccessor(Accessor accessor)
        {
            var prev = _scopeTypes;
            _scopeTypes = AstTypeHelper.CollectMethodScopeTypes(accessor);
            base.VisitAccessor(accessor);
            _scopeTypes = prev;
        }

        public override void VisitObjectCreateExpression(ObjectCreateExpression oce)
        {
            base.VisitObjectCreateExpression(oce);
            if (oce.Parent == null)
                return;

            // `new Color32 { rgba = expr }` -> `new Color32((byte)(expr), (byte)((expr) >> 8), (byte)((expr) >> 16), (byte)((expr) >> 24))`
            // (Color32.rgba is a private explicit-layout int union overlaying r, g, b, a bytes at offset 0 — 100% bit-exact!)
            if (oce.Arguments.Count == 0
                && !oce.Initializer.IsNull
                && oce.Initializer.Elements.Count == 1
                && oce.Initializer.Elements.FirstOrNullObject() is NamedExpression ne
                && ne.Name == "rgba"
                && IsColor32Type(oce.Type))
            {
                Expression val = ne.Expression.Detach();
                ReplaceWithColor32FromRgbaInt(oce, oce.Type.Clone(), val);
                return;
            }

            // Rewrite mapped private fields inside object initializers:
            // e.g. `new Plane { m_Normal = n, m_Distance = d }` -> `new Plane { normal = n, distance = d }`
            //      `new JointAngleLimits2D { m_LowerAngle = a, m_UpperAngle = b }` -> `new JointAngleLimits2D { min = a, max = b }`
            if (!oce.Initializer.IsNull && oce.Initializer.Elements.Count > 0)
            {
                string createdType = ResolveAstTypeFullName(oce.Type);
                if (!string.IsNullOrEmpty(createdType))
                {
                    foreach (Expression elem in oce.Initializer.Elements)
                    {
                        if (elem is NamedExpression named
                            && MemberMap.TryGetValue((createdType, named.Name), out var mapped)
                            && mapped.Writable)
                        {
                            named.Name = mapped.Prop;
                        }
                    }
                }
            }
        }

        public override void VisitBlockStatement(BlockStatement blockStatement)
        {
            base.VisitBlockStatement(blockStatement);
            if (blockStatement == null || blockStatement.IsNull)
                return;

            var stmts = blockStatement.Statements.ToList();
            for (int i = 0; i < stmts.Count; i++)
            {
                Statement s = stmts[i];
                if (s.Parent == null)
                    continue;

                // 1) Collapse `JointAngleLimits2D` partial-copy object initializers whose stripped getter kept `src.m_LowerAngle` / `src.m_UpperAngle`:
                //    `JointAngleLimits2D j2 = new JointAngleLimits2D { min = j1.m_LowerAngle, max = expr };` -> `JointAngleLimits2D j2 = j1; j2.max = expr;`
                //    `j2 = new JointAngleLimits2D { min = j1.m_LowerAngle, max = expr };` -> `j2 = j1; j2.max = expr;`
                if (TryRewriteJointAngleLimitsInitializerStmt(blockStatement, s))
                    continue;

                // 2) Collapse sequential `j2.min = j1.m_LowerAngle; j2.max = expr;` (or `j2.max = j1.m_UpperAngle; j2.min = expr;`)
                //    into `j2 = j1; j2.max = expr;` (100% semantically exact without reading stripped getter!)
                if (i + 1 < stmts.Count && TryCollapseJointAngleLimitsCopyPair(s, stmts[i + 1]))
                    continue;

                // 3) Remove no-op private struct self-copy `x.privateField = x.privateField;` (e.g. Decimal `value.lo = value.lo;`)
                if (s is ExpressionStatement selfEs
                    && selfEs.Expression is AssignmentExpression selfAssign
                    && selfAssign.Operator == AssignmentOperatorType.Assign
                    && selfAssign.Left is MemberReferenceExpression selfL
                    && selfAssign.Right is MemberReferenceExpression selfR
                    && selfL.MemberName == selfR.MemberName
                    && string.Equals(selfL.ToString(), selfR.ToString(), StringComparison.Ordinal)
                    && IsKnownPrivateBclOrUnityField(selfL))
                {
                    s.Remove();
                    continue;
                }

                // 4) Collapse inlined Nullable<T> construction pairs:
                //    `n.value = v; n.hasValue = true;` -> `n = v;`
                //    `n.value = v; n.hasValue = flag;` -> `n = flag ? v : null;` (and reversed order)
                if (i + 1 < stmts.Count && TryCollapseNullableFieldInitPair(s, stmts[i + 1]))
                {
                    i++;
                    continue;
                }

                // 5) Collapse inlined DateTimeOffset construction pairs:
                //    `dto._dateTime = d; dto._offsetMinutes = m;` (or reversed) -> `dto = new DateTimeOffset(d, TimeSpan.FromMinutes(m));`
                if (i + 1 < stmts.Count && TryCollapseDateTimeOffsetInitPair(s, stmts[i + 1]))
                {
                    i++;
                    continue;
                }

                // 6) Drop redundant zeroing of private BCL struct fields immediately following `x = null;` or `x = default(...)`
                //    (e.g. `num = null; num.Value.lo = 0; num.Value.flags = 0;`, `dto = default(DateTimeOffset); dto._offsetMinutes = 0;`)
                if (TryExtractZeroedOrNullTarget(s, out string zeroedTarget))
                {
                    int j = i + 1;
                    while (j < stmts.Count && IsRedundantPrivateZeroWriteOnTarget(stmts[j], zeroedTarget))
                    {
                        stmts[j].Remove();
                        j++;
                    }
                    if (j > i + 1)
                        i = j - 1;
                }
            }
        }

        private bool TryCollapseNullableFieldInitPair(Statement s0, Statement s1)
        {
            if (!(s0 is ExpressionStatement es0) || !(es0.Expression is AssignmentExpression a0) || a0.Operator != AssignmentOperatorType.Assign)
                return false;
            if (!(s1 is ExpressionStatement es1) || !(es1.Expression is AssignmentExpression a1) || a1.Operator != AssignmentOperatorType.Assign)
                return false;
            if (!(a0.Left is MemberReferenceExpression l0) || !(a1.Left is MemberReferenceExpression l1))
                return false;
            if (!string.Equals(l0.Target.ToString(), l1.Target.ToString(), StringComparison.Ordinal))
                return false;
            if (ResolveMemberDeclaringType(l0) != "System.Nullable`1")
                return false;

            Expression valExpr = null;
            Expression flagExpr = null;
            if ((l0.MemberName == "value" || l0.MemberName == "Value")
                && (l1.MemberName == "hasValue" || l1.MemberName == "has_value" || l1.MemberName == "HasValue"))
            {
                valExpr = a0.Right;
                flagExpr = a1.Right;
            }
            else if ((l1.MemberName == "value" || l1.MemberName == "Value")
                && (l0.MemberName == "hasValue" || l0.MemberName == "has_value" || l0.MemberName == "HasValue"))
            {
                valExpr = a1.Right;
                flagExpr = a0.Right;
            }
            else
            {
                return false;
            }

            Expression target = l0.Target.Detach();
            Expression flagUnwrapped = AstTypeHelper.UnwrapParentheses(flagExpr);
            Expression replacementRhs;
            if (flagUnwrapped is PrimitiveExpression pe && ((pe.Value is bool bv && bv) || (pe.Value is int iv && iv != 0)))
            {
                replacementRhs = valExpr.Detach();
            }
            else if (flagUnwrapped is PrimitiveExpression peF && ((peF.Value is bool bvf && !bvf) || (peF.Value is int ivf && ivf == 0)))
            {
                replacementRhs = new NullReferenceExpression();
            }
            else
            {
                replacementRhs = new ConditionalExpression(flagExpr.Detach(), valExpr.Detach(), new NullReferenceExpression());
            }

            s0.ReplaceWith(new ExpressionStatement(new AssignmentExpression(target, AssignmentOperatorType.Assign, replacementRhs)));
            s1.Remove();
            return true;
        }

        private bool TryCollapseDateTimeOffsetInitPair(Statement s0, Statement s1)
        {
            if (!(s0 is ExpressionStatement es0) || !(es0.Expression is AssignmentExpression a0) || a0.Operator != AssignmentOperatorType.Assign)
                return false;
            if (!(s1 is ExpressionStatement es1) || !(es1.Expression is AssignmentExpression a1) || a1.Operator != AssignmentOperatorType.Assign)
                return false;
            if (!(a0.Left is MemberReferenceExpression l0) || !(a1.Left is MemberReferenceExpression l1))
                return false;
            if (!string.Equals(l0.Target.ToString(), l1.Target.ToString(), StringComparison.Ordinal))
                return false;
            if (ResolveMemberDeclaringType(l0) != "System.DateTimeOffset")
                return false;

            Expression dtExpr = null;
            Expression offExpr = null;
            if ((l0.MemberName == "_dateTime" || l0.MemberName == "DateTime") && l1.MemberName == "_offsetMinutes")
            {
                dtExpr = a0.Right;
                offExpr = a1.Right;
            }
            else if ((l1.MemberName == "_dateTime" || l1.MemberName == "DateTime") && l0.MemberName == "_offsetMinutes")
            {
                dtExpr = a1.Right;
                offExpr = a0.Right;
            }
            else
            {
                return false;
            }

            Expression target = l0.Target.Detach();
            AstType dtoType = AstTypeHelper.CreateSimpleOrMemberType("System.DateTimeOffset", true) ?? new SimpleType("DateTimeOffset");
            AstType tsType = AstTypeHelper.CreateSimpleOrMemberType("System.TimeSpan", true) ?? new SimpleType("TimeSpan");
            Expression offsetArg = IsZeroLiteral(AstTypeHelper.UnwrapParentheses(offExpr))
                ? (Expression)new MemberReferenceExpression(new TypeReferenceExpression(tsType), "Zero")
                : new InvocationExpression(
                    new MemberReferenceExpression(new TypeReferenceExpression(tsType), "FromMinutes"),
                    new CastExpression(new PrimitiveType("double"), WrapIfNeeded(offExpr.Detach())));

            var ctor = new ObjectCreateExpression(dtoType, dtExpr.Detach(), offsetArg);
            s0.ReplaceWith(new ExpressionStatement(new AssignmentExpression(target, AssignmentOperatorType.Assign, ctor)));
            s1.Remove();
            return true;
        }

        private static bool TryExtractZeroedOrNullTarget(Statement stmt, out string targetKey)
        {
            targetKey = null;
            if (stmt is VariableDeclarationStatement vds && vds.Variables.Count == 1)
            {
                var vi = vds.Variables.FirstOrNullObject();
                if (vi != null && !vi.Initializer.IsNull && (vi.Initializer is NullReferenceExpression || vi.Initializer is DefaultValueExpression))
                {
                    targetKey = vi.Name;
                    return !string.IsNullOrEmpty(targetKey);
                }
            }
            else if (stmt is ExpressionStatement es && es.Expression is AssignmentExpression a
                && a.Operator == AssignmentOperatorType.Assign
                && (a.Right is NullReferenceExpression || a.Right is DefaultValueExpression))
            {
                targetKey = a.Left.ToString().Trim();
                return !string.IsNullOrEmpty(targetKey);
            }
            return false;
        }

        private static bool IsRedundantPrivateZeroWriteOnTarget(Statement stmt, string targetKey)
        {
            if (!(stmt is ExpressionStatement es) || !(es.Expression is AssignmentExpression a)
                || a.Operator != AssignmentOperatorType.Assign
                || !(a.Left is MemberReferenceExpression mre))
                return false;
            Expression rhsUnwrapped = AstTypeHelper.UnwrapParentheses(a.Right);
            bool isZeroOrFalse = IsZeroLiteral(rhsUnwrapped)
                || (rhsUnwrapped is PrimitiveExpression peBool && peBool.Value is bool bv && !bv)
                || rhsUnwrapped is DefaultValueExpression
                || rhsUnwrapped is NullReferenceExpression;
            if (!isZeroOrFalse)
                return false;

            string fn = mre.MemberName;
            if (fn != "lo" && fn != "mid" && fn != "hi" && fn != "flags"
                && fn != "_offsetMinutes" && fn != "_dateData"
                && fn != "m_continueOnCapturedContext" && fn != "m_task"
                && fn != "_a" && fn != "_b" && fn != "_c" && fn != "_d" && fn != "_e" && fn != "_f" && fn != "_g" && fn != "_h" && fn != "_i" && fn != "_j" && fn != "_k")
                return false;

            string lhsTarget = mre.Target.ToString().Trim();
            return lhsTarget == targetKey
                || lhsTarget == targetKey + ".Value"
                || lhsTarget == targetKey + ".value"
                || lhsTarget == targetKey + "._dateTime"
                || lhsTarget == targetKey + ".Value._dateTime";
        }

        private bool TryRewriteJointAngleLimitsInitializerStmt(BlockStatement block, Statement stmt)
        {
            Expression lhsTarget = null;
            ObjectCreateExpression oce = null;
            VariableInitializer varInit = null;

            if (stmt is VariableDeclarationStatement vds && vds.Variables.Count == 1)
            {
                varInit = vds.Variables.FirstOrNullObject();
                oce = varInit?.Initializer as ObjectCreateExpression;
                if (varInit != null)
                    lhsTarget = new IdentifierExpression(varInit.Name);
            }
            else if (stmt is ExpressionStatement es && es.Expression is AssignmentExpression asgn
                && asgn.Operator == AssignmentOperatorType.Assign
                && asgn.Right is ObjectCreateExpression asgnOce)
            {
                lhsTarget = asgn.Left;
                oce = asgnOce;
            }

            if (oce == null || lhsTarget == null || oce.Arguments.Count != 0 || oce.Initializer.IsNull
                || oce.Initializer.Elements.Count != 2
                || ResolveAstTypeFullName(oce.Type) != "UnityEngine.JointAngleLimits2D")
                return false;

            NamedExpression e0 = oce.Initializer.Elements.ElementAt(0) as NamedExpression;
            NamedExpression e1 = oce.Initializer.Elements.ElementAt(1) as NamedExpression;
            if (e0 == null || e1 == null)
                return false;

            NamedExpression preserved = null;
            NamedExpression updated = null;
            Expression srcLimit = null;

            if ((e0.Name == "min" || e0.Name == "m_LowerAngle") && IsJointAngleFieldRead(e0.Expression, "m_LowerAngle", out Expression s0))
            {
                preserved = e0; updated = e1; srcLimit = s0;
            }
            else if ((e0.Name == "max" || e0.Name == "m_UpperAngle") && IsJointAngleFieldRead(e0.Expression, "m_UpperAngle", out Expression s0b))
            {
                preserved = e0; updated = e1; srcLimit = s0b;
            }
            else if ((e1.Name == "min" || e1.Name == "m_LowerAngle") && IsJointAngleFieldRead(e1.Expression, "m_LowerAngle", out Expression s1))
            {
                preserved = e1; updated = e0; srcLimit = s1;
            }
            else if ((e1.Name == "max" || e1.Name == "m_UpperAngle") && IsJointAngleFieldRead(e1.Expression, "m_UpperAngle", out Expression s1b))
            {
                preserved = e1; updated = e0; srcLimit = s1b;
            }

            if (preserved == null || updated == null || srcLimit == null)
                return false;

            string updatedProp = updated.Name == "m_LowerAngle" ? "min"
                : updated.Name == "m_UpperAngle" ? "max"
                : updated.Name;
            if (updatedProp != "min" && updatedProp != "max")
                return false;

            Expression updatedRhs = updated.Expression.Detach();
            if (varInit != null)
            {
                varInit.Initializer = srcLimit.Clone();
            }
            else if (stmt is ExpressionStatement es2 && es2.Expression is AssignmentExpression asgn2)
            {
                asgn2.Right = srcLimit.Clone();
            }

            var updateStmt = new ExpressionStatement(
                new AssignmentExpression(
                    new MemberReferenceExpression(WrapIfNeeded(lhsTarget.Clone()), updatedProp),
                    AssignmentOperatorType.Assign,
                    updatedRhs));
            block.InsertChildAfter(stmt, updateStmt, BlockStatement.StatementRole);
            return true;
        }

        private bool TryCollapseJointAngleLimitsCopyPair(Statement s0, Statement s1)
        {
            if (!(s0 is ExpressionStatement es0) || !(es0.Expression is AssignmentExpression a0) || a0.Operator != AssignmentOperatorType.Assign)
                return false;
            if (!(s1 is ExpressionStatement es1) || !(es1.Expression is AssignmentExpression a1) || a1.Operator != AssignmentOperatorType.Assign)
                return false;
            if (!(a0.Left is MemberReferenceExpression l0) || !(a1.Left is MemberReferenceExpression l1))
                return false;
            if (!string.Equals(l0.Target.ToString(), l1.Target.ToString(), StringComparison.Ordinal))
                return false;
            if (ResolveMemberDeclaringType(l0) != "UnityEngine.JointAngleLimits2D")
                return false;

            // Pattern A: `j2.min = j1.m_LowerAngle; j2.max = newMax;` -> `j2 = j1; j2.max = newMax;`
            if ((l0.MemberName == "min" || l0.MemberName == "m_LowerAngle")
                && (l1.MemberName == "max" || l1.MemberName == "m_UpperAngle")
                && IsJointAngleFieldRead(a0.Right, "m_LowerAngle", out Expression src1))
            {
                a0.Left.ReplaceWith(l0.Target.Detach());
                a0.Right.ReplaceWith(src1.Clone());
                l1.MemberName = "max";
                return true;
            }
            if ((l0.MemberName == "max" || l0.MemberName == "m_UpperAngle")
                && (l1.MemberName == "min" || l1.MemberName == "m_LowerAngle")
                && IsJointAngleFieldRead(a0.Right, "m_UpperAngle", out Expression src2))
            {
                a0.Left.ReplaceWith(l0.Target.Detach());
                a0.Right.ReplaceWith(src2.Clone());
                l1.MemberName = "min";
                return true;
            }
            // Pattern B (reversed order): `j2.max = newMax; j2.min = j1.m_LowerAngle;` -> `j2 = j1; j2.max = newMax;`
            if ((l1.MemberName == "min" || l1.MemberName == "m_LowerAngle")
                && (l0.MemberName == "max" || l0.MemberName == "m_UpperAngle")
                && IsJointAngleFieldRead(a1.Right, "m_LowerAngle", out Expression src3))
            {
                Expression newMax = a0.Right.Detach();
                Expression target = l0.Target.Detach();
                a0.Left.ReplaceWith(target.Clone());
                a0.Right.ReplaceWith(src3.Clone());
                a1.Left.ReplaceWith(new MemberReferenceExpression(WrapIfNeeded(target), "max"));
                a1.Right.ReplaceWith(newMax);
                return true;
            }
            if ((l1.MemberName == "max" || l1.MemberName == "m_UpperAngle")
                && (l0.MemberName == "min" || l0.MemberName == "m_LowerAngle")
                && IsJointAngleFieldRead(a1.Right, "m_UpperAngle", out Expression src4))
            {
                Expression newMin = a0.Right.Detach();
                Expression target = l0.Target.Detach();
                a0.Left.ReplaceWith(target.Clone());
                a0.Right.ReplaceWith(src4.Clone());
                a1.Left.ReplaceWith(new MemberReferenceExpression(WrapIfNeeded(target), "min"));
                a1.Right.ReplaceWith(newMin);
                return true;
            }
            return false;
        }

        private bool IsJointAngleFieldRead(Expression expr, string fieldName, out Expression sourceStruct)
        {
            sourceStruct = null;
            expr = AstTypeHelper.UnwrapParentheses(expr);
            if (expr is MemberReferenceExpression mre && mre.MemberName == fieldName
                && ResolveMemberDeclaringType(mre) == "UnityEngine.JointAngleLimits2D")
            {
                sourceStruct = mre.Target;
                return true;
            }
            return false;
        }

        private bool IsKnownPrivateBclOrUnityField(MemberReferenceExpression mre)
        {
            string decl = ResolveMemberDeclaringType(mre);
            if (string.IsNullOrEmpty(decl))
                return false;
            return decl == "System.Decimal" || decl == "System.DateTime" || decl == "System.DateTimeOffset"
                || decl == "System.Nullable`1" || decl == "UnityEngine.JointAngleLimits2D";
        }

        private string ResolveAstTypeFullName(AstType astType)
        {
            if (astType == null || astType.IsNull)
                return null;
            var td = astType.Annotation<ITypeDefOrRef>();
            if (td != null)
                return StripGenericArgs(td.FullName);
            return NormalizeTypeText(astType.ToString());
        }

        public override void VisitAssignmentExpression(AssignmentExpression assign)
        {
            base.VisitAssignmentExpression(assign);
            if (assign.Parent == null)
                return;

            // `c.rgba = expr` -> `c = new Color32((byte)(expr), (byte)((expr) >> 8), (byte)((expr) >> 16), (byte)((expr) >> 24))`
            if (assign.Operator == AssignmentOperatorType.Assign
                && assign.Left is MemberReferenceExpression lmre
                && lmre.MemberName == "rgba"
                && ResolveMemberDeclaringType(lmre) == "UnityEngine.Color32")
            {
                Expression target = lmre.Target.Detach();
                Expression rhs = assign.Right.Detach();
                AstType color32Type = AstTypeHelper.CreateSimpleOrMemberType("UnityEngine.Color32", true) ?? new SimpleType("Color32");
                var ctor = BuildColor32FromRgbaCtor(color32Type, rhs);
                assign.ReplaceWith(new AssignmentExpression(target, AssignmentOperatorType.Assign, ctor));
                return;
            }

            // `enumVal.value__ = rhs` -> `enumVal = (<EnumType>)(rhs)` (CS1061: C# hides CLR's `value__` field on enums)
            if (assign.Operator == AssignmentOperatorType.Assign
                && assign.Left is MemberReferenceExpression enumWriteMre
                && enumWriteMre.MemberName == "value__")
            {
                TypeDef enumTd = enumWriteMre.Annotation<IField>()?.DeclaringType?.ResolveTypeDef()
                    ?? enumWriteMre.Annotation<IMemberRef>()?.DeclaringType?.ResolveTypeDef();
                if (enumTd == null && _scopeTypes != null)
                {
                    TypeSig ts = AstTypeHelper.TryInferExpressionType(enumWriteMre.Target, _scopeTypes, _currentType, _module);
                    enumTd = ts?.TryGetTypeDef();
                }
                if (enumTd != null && enumTd.IsEnum)
                {
                    AstType enumAst = AstTypeHelper.CreateAstTypeFromTypeSig(enumTd.ToTypeSig(), true);
                    if (enumAst != null)
                    {
                        Expression target = enumWriteMre.Target.Detach();
                        Expression rhs = assign.Right.Detach();
                        assign.ReplaceWith(new AssignmentExpression(target, AssignmentOperatorType.Assign, new CastExpression(enumAst, WrapIfNeeded(rhs))));
                        return;
                    }
                }
            }

            // BCL private struct zero-init from ARM64 inlined `default`/`null` stores:
            // `nullable.hasValue = false` -> `nullable = null`
            // `dateTime._dateData = 0UL` -> `dateTime = default`
            // `dateTimeOffset._dateTime._dateData = 0UL` -> `dateTimeOffset = default`
            if (assign.Operator == AssignmentOperatorType.Assign && assign.Left is MemberReferenceExpression zMre)
            {
                string decl = ResolveMemberDeclaringType(zMre);
                Expression rhsUnwrapped = AstTypeHelper.UnwrapParentheses(assign.Right);

                if (decl == "System.Nullable`1"
                    && (zMre.MemberName == "hasValue" || zMre.MemberName == "has_value")
                    && rhsUnwrapped is PrimitiveExpression peBool
                    && ((peBool.Value is bool b && !b) || (peBool.Value is int iv && iv == 0)))
                {
                    Expression target = zMre.Target.Detach();
                    assign.ReplaceWith(new AssignmentExpression(target, AssignmentOperatorType.Assign, new NullReferenceExpression()));
                    return;
                }

                if (decl == "System.DateTime" && zMre.MemberName == "_dateData" && IsZeroLiteral(rhsUnwrapped))
                {
                    // If `dto._dateTime._dateData = 0UL`, zero the enclosing DateTimeOffset `dto = default(global::System.DateTimeOffset)`
                    if (zMre.Target is MemberReferenceExpression outerDto && outerDto.MemberName == "_dateTime"
                        && ResolveMemberDeclaringType(outerDto) == "System.DateTimeOffset")
                    {
                        Expression dtoTarget = outerDto.Target.Detach();
                        AstType dtoType = AstTypeHelper.CreateSimpleOrMemberType("System.DateTimeOffset", true) ?? new SimpleType("DateTimeOffset");
                        assign.ReplaceWith(new AssignmentExpression(dtoTarget, AssignmentOperatorType.Assign, new DefaultValueExpression(dtoType)));
                        return;
                    }
                    Expression dtTarget = zMre.Target.Detach();
                    AstType dtType = AstTypeHelper.CreateSimpleOrMemberType("System.DateTime", true) ?? new SimpleType("DateTime");
                    assign.ReplaceWith(new AssignmentExpression(dtTarget, AssignmentOperatorType.Assign, new DefaultValueExpression(dtType)));
                    return;
                }
            }
        }

        private static string GetEnumUnderlyingKeyword(TypeDef enumTd)
        {
            TypeSig underlying = enumTd?.GetEnumUnderlyingType();
            if (underlying != null)
            {
                switch (underlying.ElementType)
                {
                    case ElementType.I1: return "sbyte";
                    case ElementType.U1: return "byte";
                    case ElementType.I2: return "short";
                    case ElementType.U2: return "ushort";
                    case ElementType.I4: return "int";
                    case ElementType.U4: return "uint";
                    case ElementType.I8: return "long";
                    case ElementType.U8: return "ulong";
                }
            }
            return "int";
        }

        private static bool IsZeroLiteral(Expression expr)
        {
            while (expr is CastExpression ce)
                expr = AstTypeHelper.UnwrapParentheses(ce.Expression);
            if (expr is PrimitiveExpression pe)
            {
                if (pe.Value is int i) return i == 0;
                if (pe.Value is uint ui) return ui == 0;
                if (pe.Value is long l) return l == 0;
                if (pe.Value is ulong ul) return ul == 0;
                if (pe.Value is short s) return s == 0;
            }
            return false;
        }

        private static bool IsColor32Type(AstType astType)
        {
            if (astType == null || astType.IsNull)
                return false;
            var td = astType.Annotation<ITypeDefOrRef>();
            if (td != null)
                return td.FullName == "UnityEngine.Color32";
            string s = astType.ToString().Trim();
            return s == "Color32" || s == "UnityEngine.Color32" || s == "global::UnityEngine.Color32";
        }

        private static void ReplaceWithColor32FromRgbaInt(Expression node, AstType color32Type, Expression rgbaExpr)
        {
            node.ReplaceWith(BuildColor32FromRgbaCtor(color32Type, rgbaExpr));
        }

        private static Expression BuildColor32FromRgbaCtor(AstType color32Type, Expression rgbaExpr)
        {
            Expression ByteCast(Expression inner) => new CastExpression(new PrimitiveType("byte"), new ParenthesizedExpression(inner));
            Expression Shift(Expression v, int bits) => new BinaryOperatorExpression(WrapIfNeeded(v), BinaryOperatorType.ShiftRight, new PrimitiveExpression(bits));

            return new ObjectCreateExpression(
                color32Type,
                ByteCast(rgbaExpr.Clone()),
                ByteCast(Shift(rgbaExpr.Clone(), 8)),
                ByteCast(Shift(rgbaExpr.Clone(), 16)),
                ByteCast(Shift(rgbaExpr.Clone(), 24)));
        }

        public override void VisitMemberReferenceExpression(MemberReferenceExpression mre)
        {
            base.VisitMemberReferenceExpression(mre);
            if (mre.Parent == null)
                return;

            // `enumVal.value__` (read) -> `((<underlyingPrimitive>)enumVal)` (CS1061: C# hides CLR's `value__` field on enums)
            if (mre.MemberName == "value__"
                && !AstTypeHelper.IsAssignmentTarget(mre)
                && !(mre.Parent is DirectionExpression))
            {
                TypeDef enumTd = mre.Annotation<IField>()?.DeclaringType?.ResolveTypeDef();
                if (enumTd == null)
                    enumTd = mre.Annotation<IMemberRef>()?.DeclaringType?.ResolveTypeDef();
                if (enumTd == null && _scopeTypes != null)
                {
                    TypeSig ts = AstTypeHelper.TryInferExpressionType(mre.Target, _scopeTypes, _currentType, _module);
                    enumTd = ts?.TryGetTypeDef();
                }
                if (enumTd != null && enumTd.IsEnum)
                {
                    string kw = GetEnumUnderlyingKeyword(enumTd);
                    Expression targetExpr = mre.Target.Detach();
                    mre.ReplaceWith(new ParenthesizedExpression(new CastExpression(new PrimitiveType(kw), WrapIfNeeded(targetExpr))));
                    return;
                }
            }

            string declaringType = ResolveMemberDeclaringType(mre);
            if (string.IsNullOrEmpty(declaringType))
                return;

            // `c.rgba` (read) -> `(int)(c.r | (c.g << 8) | (c.b << 16) | (c.a << 24))` (100% bit-exact Color32 explicit layout)
            if (declaringType == "UnityEngine.Color32"
                && mre.MemberName == "rgba"
                && !AstTypeHelper.IsAssignmentTarget(mre)
                && !(mre.Parent is DirectionExpression))
            {
                Expression t = mre.Target.Detach();
                Expression r = new MemberReferenceExpression(WrapIfNeeded(t.Clone()), "r");
                Expression g = new BinaryOperatorExpression(new MemberReferenceExpression(WrapIfNeeded(t.Clone()), "g"), BinaryOperatorType.ShiftLeft, new PrimitiveExpression(8));
                Expression b = new BinaryOperatorExpression(new MemberReferenceExpression(WrapIfNeeded(t.Clone()), "b"), BinaryOperatorType.ShiftLeft, new PrimitiveExpression(16));
                Expression a = new BinaryOperatorExpression(new MemberReferenceExpression(WrapIfNeeded(t.Clone()), "a"), BinaryOperatorType.ShiftLeft, new PrimitiveExpression(24));
                Expression packed = new ParenthesizedExpression(
                    new BinaryOperatorExpression(
                        new BinaryOperatorExpression(
                            new BinaryOperatorExpression(r, BinaryOperatorType.BitwiseOr, new ParenthesizedExpression(g)),
                            BinaryOperatorType.BitwiseOr,
                            new ParenthesizedExpression(b)),
                        BinaryOperatorType.BitwiseOr,
                        new ParenthesizedExpression(a)));
                mre.ReplaceWith(packed);
                return;
            }

            // Unwrap primitive backing field `x.m_value` -> `x`
            if (mre.MemberName == "m_value" && PrimitiveWrapperTypes.Contains(declaringType))
            {
                var target = mre.Target.Detach();
                mre.ReplaceWith(target);
                return;
            }

            if (MemberMap.TryGetValue((declaringType, mre.MemberName), out var mapped))
            {
                // CS0206: A non-ref-returning property cannot be passed as `ref` or `out`.
                if (mre.Parent is DirectionExpression)
                    return;

                // CS1612: Cannot mutate a sub-member of a value-type property return value (e.g. `hit.point.x = ...`).
                if (IsMutatedValueTypePropertyChain(mre))
                    return;

                bool isWrite = AstTypeHelper.IsAssignmentTarget(mre);
                if (!mapped.Writable && isWrite)
                    return;

                // 若在当前裁剪程序集元数据中能解析出声明类型，核实目标属性及其所需访问器（get/set）确实存在，
                // 避免在 Unity 剥离了 get_max 等访问器时把字段改写成报 CS0154 的属性读取。
                if (!IsMappedPropertyAccessorPresent(mre, mapped.Prop, isWrite))
                    return;

                mre.MemberName = mapped.Prop;
            }
        }

        private static bool IsMutatedValueTypePropertyChain(MemberReferenceExpression mre)
        {
            AstNode cur = mre;
            bool sawEnclosingMember = false;
            while (cur.Parent is MemberReferenceExpression parentMre && parentMre.Target == cur)
            {
                sawEnclosingMember = true;
                cur = parentMre;
            }

            if (!sawEnclosingMember)
                return false;

            return AstTypeHelper.IsAssignmentTarget((Expression)cur);
        }

        public override void VisitInvocationExpression(InvocationExpression inv)
        {
            base.VisitInvocationExpression(inv);
            if (inv.Parent == null)
                return;

            if (!(inv.Target is MemberReferenceExpression mre))
                return;

            string declaringType = ResolveInvocationDeclaringType(inv, mre);
            if (string.IsNullOrEmpty(declaringType))
                return;

            // 1) UnityEngine.Quaternion.Internal_FromEulerRad(v) -> Quaternion.Euler(v * 57.29578f)
            if (declaringType == "UnityEngine.Quaternion"
                && (mre.MemberName == "Internal_FromEulerRad" || mre.MemberName == "Internal_FromEulerRad_Injected")
                && inv.Arguments.Count == 1)
            {
                var arg = inv.Arguments.FirstOrNullObject().Detach();
                if (arg is DirectionExpression dirArg)
                    arg = dirArg.Expression.Detach();
                if (IsBareDefault(arg))
                {
                    var vec3Type = AstTypeHelper.CreateSimpleOrMemberType("UnityEngine.Vector3", mre.Target.ToString().Contains("global::"));
                    arg = vec3Type != null ? (Expression)new DefaultValueExpression(vec3Type) : arg;
                }
                arg = TryStripDegToRadFactor(arg) ?? new BinaryOperatorExpression(
                    WrapIfNeeded(arg), BinaryOperatorType.Multiply, new PrimitiveExpression(57.29578f));

                mre.MemberName = "Euler";
                inv.Arguments.Clear();
                inv.Arguments.Add(arg);
                return;
            }

            // 1b) UnityEngine.Quaternion / Matrix4x4 / GeometryUtility Internal_* -> public API
            if ((declaringType == "UnityEngine.Quaternion"
                 || declaringType == "UnityEngine.Matrix4x4"
                 || declaringType == "UnityEngine.GeometryUtility")
                && TryRewriteUnityInternalStaticCall(declaringType, inv, mre))
                return;

            // 2) UnityEngine.Quaternion.Internal_ToEulerRad(q) -> q.eulerAngles * 0.017453292f
            if (declaringType == "UnityEngine.Quaternion"
                && (mre.MemberName == "Internal_ToEulerRad" || mre.MemberName == "Internal_ToEulerRad_Injected")
                && inv.Arguments.Count == 1)
            {
                var qExpr = inv.Arguments.FirstOrNullObject().Detach();
                if (qExpr is DirectionExpression dirQ)
                    qExpr = dirQ.Expression.Detach();
                if (IsBareDefault(qExpr))
                {
                    var quatType = AstTypeHelper.CreateSimpleOrMemberType("UnityEngine.Quaternion", mre.Target.ToString().Contains("global::"));
                    qExpr = quatType != null ? (Expression)new DefaultValueExpression(quatType) : qExpr;
                }
                var eulerAngles = new MemberReferenceExpression(WrapIfNeeded(qExpr), "eulerAngles");

                // Simplify `Internal_ToEulerRad(q) * 57.29578f` -> `q.eulerAngles`
                if (TrySimplifyParentRadToDeg(inv, eulerAngles))
                    return;

                var radExpr = new ParenthesizedExpression(
                    new BinaryOperatorExpression(eulerAngles, BinaryOperatorType.Multiply, new PrimitiveExpression(0.017453292f)));
                inv.ReplaceWith(radExpr);
                return;
            }

            // 3) UnityEngine.Quaternion.Internal_MakePositive(v) -> v
            if (declaringType == "UnityEngine.Quaternion"
                && mre.MemberName == "Internal_MakePositive"
                && inv.Arguments.Count == 1)
            {
                var arg = inv.Arguments.FirstOrNullObject().Detach();
                inv.ReplaceWith(arg);
                return;
            }

            // 3b) UnityEngine.Quaternion.Internal_ToAxisAngleRad(q, out axis, out angle) ->
            //     q.ToAngleAxis(out angle, out axis); angle *= 0.017453292f;
            if (declaringType == "UnityEngine.Quaternion"
                && (mre.MemberName == "Internal_ToAxisAngleRad" || mre.MemberName == "Internal_ToAxisAngleRad_Injected")
                && inv.Arguments.Count == 3
                && inv.Parent is ExpressionStatement parentStmt
                && parentStmt.Parent is BlockStatement parentBlock)
            {
                var argsList = new List<Expression>(inv.Arguments);
                var qExpr = argsList[0].Detach();
                var axisArg = argsList[1].Detach();
                var angleArg = argsList[2].Detach();

                var toAngleAxisCall = new InvocationExpression(
                    new MemberReferenceExpression(WrapIfNeeded(qExpr), "ToAngleAxis"),
                    angleArg,
                    axisArg);
                inv.ReplaceWith(toAngleAxisCall);

                // angleArg 通常是 `out angle` 或 `ref angle`，取内部变量乘以 Deg2Rad 保持弧度语义等价
                Expression angleVar = angleArg is DirectionExpression dirExpr ? dirExpr.Expression : angleArg;
                if (angleVar is IdentifierExpression || angleVar is MemberReferenceExpression)
                {
                    var scaleStmt = new ExpressionStatement(
                        new AssignmentExpression(angleVar.Clone(), AssignmentOperatorType.Multiply, new PrimitiveExpression(0.017453292f)));
                    parentBlock.InsertChildAfter(parentStmt, scaleStmt, BlockStatement.StatementRole);
                }
                return;
            }

            // 4) System.String.CreateString(...) -> new string(...)
            if (declaringType == "System.String" && mre.MemberName == "CreateString" && inv.Arguments.Count >= 1)
            {
                var ctor = new ObjectCreateExpression(new PrimitiveType("string"));
                foreach (var a in inv.Arguments)
                    ctor.Arguments.Add(a.Clone());
                inv.ReplaceWith(ctor);
                return;
            }

            // 5) System.Collections.Generic.List<T>.AddWithResize(item) -> Add(item)
            if (declaringType == "System.Collections.Generic.List`1"
                && mre.MemberName == "AddWithResize"
                && inv.Arguments.Count == 1)
            {
                mre.MemberName = "Add";
                return;
            }
        }

        private static readonly Dictionary<(string Type, string InternalName), string> UnityInternalStaticCalls =
            new Dictionary<(string, string), string>
            {
                { ("UnityEngine.Quaternion", "Internal_LookRotation"), "LookRotation" },
                { ("UnityEngine.Quaternion", "Internal_Slerp"), "Slerp" },
                { ("UnityEngine.Quaternion", "Internal_SlerpUnclamped"), "SlerpUnclamped" },
                { ("UnityEngine.Quaternion", "Internal_Lerp"), "Lerp" },
                { ("UnityEngine.Quaternion", "Internal_LerpUnclamped"), "LerpUnclamped" },
                { ("UnityEngine.Quaternion", "Internal_AngleAxis"), "AngleAxis" },
                { ("UnityEngine.Quaternion", "Internal_FromToRotation"), "FromToRotation" },
                { ("UnityEngine.Quaternion", "Internal_Inverse"), "Inverse" },
                { ("UnityEngine.Matrix4x4", "Internal_Inverse"), "Inverse" },
                { ("UnityEngine.Matrix4x4", "Internal_Transpose"), "Transpose" },
                { ("UnityEngine.Matrix4x4", "Internal_TRS"), "TRS" },
                { ("UnityEngine.Matrix4x4", "Internal_TRS_Injected"), "TRS" },
                { ("UnityEngine.GeometryUtility", "Internal_TestPlanesAABB"), "TestPlanesAABB" },
            };

        private static bool HasPublicInstanceGetter(TypeDef targetDef, string propName)
        {
            string getterName = "get_" + propName;
            foreach (var m in targetDef.Methods)
            {
                if (m.IsPublic && !m.IsStatic && m.Name == getterName && (m.MethodSig?.Params?.Count ?? 0) == 0)
                    return true;
            }
            return false;
        }

        private static bool IsBareDefault(Expression expr)
        {
            expr = AstTypeHelper.UnwrapParentheses(expr);
            if (expr is IdentifierExpression id && id.Identifier == "default")
                return true;
            if (expr is DefaultValueExpression dve && (dve.Type == null || dve.Type.IsNull))
                return true;
            return false;
        }

        private bool TryRewriteUnityInternalStaticCall(string declaringType, InvocationExpression inv, MemberReferenceExpression mre)
        {
            if (!UnityInternalStaticCalls.TryGetValue((declaringType, mre.MemberName), out string publicName))
                return false;

            // Resolve target Unity type in the assembly's referenced metadata to check exact public overloads
            // across Unity 2021 / 2022 / 6000 (e.g. LookRotation(Vector3, Vector3) vs stripped SlerpUnclamped(ref Quaternion, ...)).
            TypeDef targetDef = null;
            var methodRef = inv.Annotation<IMethod>() ?? mre.Annotation<IMethod>();
            if (methodRef?.DeclaringType != null)
                targetDef = methodRef.DeclaringType.ResolveTypeDef();
            if (targetDef == null && _module != null)
            {
                foreach (var tr in _module.GetTypeRefs())
                {
                    if (tr.FullName == declaringType)
                    {
                        targetDef = tr.ResolveTypeDef();
                        if (targetDef != null)
                            break;
                    }
                }
            }

            int argCount = inv.Arguments.Count;
            MethodDef chosenOverload = null;
            if (targetDef != null)
            {
                MethodDef byRefFallback = null;
                foreach (var m in targetDef.Methods)
                {
                    if (!m.IsPublic || !m.IsStatic || m.Name != publicName)
                        continue;
                    var ps = m.MethodSig?.Params;
                    if (ps == null || ps.Count != argCount)
                        continue;

                    bool anyByRef = false;
                    for (int i = 0; i < ps.Count; i++)
                    {
                        if (ps[i] is ByRefSig)
                        {
                            anyByRef = true;
                            break;
                        }
                    }

                    if (!anyByRef)
                    {
                        chosenOverload = m;
                        break;
                    }
                    byRefFallback = byRefFallback ?? m;
                }

                chosenOverload = chosenOverload ?? byRefFallback;
                if (chosenOverload == null)
                {
                    // In Unity 2021/2022/6000 IL2CPP builds, `Matrix4x4.Inverse(m)` / `Matrix4x4.Transpose(m)`
                    // static methods are often stripped when callers only invoked the equivalent public
                    // instance property `m.inverse` / `m.transpose`.
                    if (declaringType == "UnityEngine.Matrix4x4" && argCount == 1)
                    {
                        string instanceProp = mre.MemberName == "Internal_Inverse" ? "inverse"
                            : mre.MemberName == "Internal_Transpose" ? "transpose"
                            : null;
                        if (instanceProp != null && HasPublicInstanceGetter(targetDef, instanceProp))
                        {
                            var matArg = inv.Arguments.FirstOrNullObject().Detach();
                            if (matArg is DirectionExpression matDir)
                                matArg = matDir.Expression.Detach();
                            inv.ReplaceWith(new MemberReferenceExpression(WrapIfNeeded(matArg), instanceProp));
                            return true;
                        }
                    }
                    return false;
                }
            }

            mre.MemberName = publicName;

            var chosenParams = chosenOverload?.MethodSig?.Params;
            var argsList = new List<Expression>(inv.Arguments);
            for (int i = 0; i < argsList.Count; i++)
            {
                bool expectsByRef = chosenParams != null && i < chosenParams.Count && chosenParams[i] is ByRefSig;
                if (!expectsByRef && argsList[i] is DirectionExpression dir)
                {
                    var inner = dir.Expression.Detach();
                    argsList[i].ReplaceWith(inner);
                }
            }

            return true;
        }

        private bool IsMappedPropertyAccessorPresent(MemberReferenceExpression mre, string propName, bool isWrite)
        {
            TypeDef declType = null;
            var field = mre.Annotation<IField>();
            if (field?.DeclaringType != null)
                declType = field.DeclaringType.ResolveTypeDef();
            if (declType == null)
            {
                var targetSig = AstTypeHelper.TryInferExpressionType(mre.Target, _scopeTypes, _currentType, _module);
                declType = targetSig?.TryGetTypeDef();
            }
            if (declType == null)
                return true; // 外部元数据未加载时保持原映射行为

            for (TypeDef cur = declType; cur != null; cur = cur.BaseType?.ResolveTypeDef())
            {
                foreach (PropertyDef p in cur.Properties)
                {
                    if (p.Name.String != propName)
                        continue;
                    if (isWrite)
                        return p.SetMethod != null && BackingFieldPropertyResolver.IsMethodAccessibleFrom(p.SetMethod, _currentType);
                    return p.GetMethod != null && BackingFieldPropertyResolver.IsMethodAccessibleFrom(p.GetMethod, _currentType);
                }
            }
            // 未找到该属性定义说明该属性在裁剪构建中已被移除；保留原样（仅当类型确实有完整属性列表时拒绝对缺访问器的改写）
            return declType.Properties.Count == 0;
        }

        private string ResolveMemberDeclaringType(MemberReferenceExpression mre)
        {
            var field = mre.Annotation<IField>();
            if (field?.DeclaringType != null)
                return StripGenericArgs(field.DeclaringType.FullName);

            var memberRef = mre.Annotation<IMemberRef>();
            if (memberRef?.DeclaringType != null)
                return StripGenericArgs(memberRef.DeclaringType.FullName);

            var prop = mre.Annotation<PropertyDef>();
            if (prop?.DeclaringType != null)
                return StripGenericArgs(prop.DeclaringType.FullName);

            if (mre.Target is TypeReferenceExpression tre)
            {
                var td = tre.Type.Annotation<ITypeDefOrRef>();
                if (td != null)
                    return StripGenericArgs(td.FullName);
                string text = NormalizeTypeText(tre.Type.ToString());
                if (!string.IsNullOrEmpty(text))
                    return text;
            }

            var targetSig = AstTypeHelper.TryInferExpressionType(mre.Target, _scopeTypes, _currentType, _module);
            if (targetSig != null)
                return StripGenericArgs(AstTypeHelper.GetFullName(targetSig));

            return null;
        }

        private string ResolveInvocationDeclaringType(InvocationExpression inv, MemberReferenceExpression mre)
        {
            var method = inv.Annotation<IMethod>() ?? mre.Annotation<IMethod>();
            if (method?.DeclaringType != null)
                return StripGenericArgs(method.DeclaringType.FullName);

            return ResolveMemberDeclaringType(mre);
        }

        private static string StripGenericArgs(string fullName)
        {
            if (string.IsNullOrEmpty(fullName))
                return fullName;
            int lt = fullName.IndexOf('<');
            if (lt >= 0)
                return fullName.Substring(0, lt);
            return fullName;
        }

        private static string NormalizeTypeText(string text)
        {
            if (string.IsNullOrEmpty(text))
                return null;
            text = text.Trim();
            if (text.StartsWith("global::", StringComparison.Ordinal))
                text = text.Substring("global::".Length);
            if (text == "string")
                return "System.String";
            return StripGenericArgs(text);
        }

        private static Expression TryStripDegToRadFactor(Expression arg)
        {
            var unwrapped = AstTypeHelper.UnwrapParentheses(arg);
            if (unwrapped is BinaryOperatorExpression bin && bin.Operator == BinaryOperatorType.Multiply)
            {
                if (AstTypeHelper.TryGetFloatValue(bin.Right, out var r) && IsApproxDegToRad(r))
                    return bin.Left.Detach();
                if (AstTypeHelper.TryGetFloatValue(bin.Left, out var l) && IsApproxDegToRad(l))
                    return bin.Right.Detach();
            }
            return null;
        }

        private static bool TrySimplifyParentRadToDeg(InvocationExpression inv, Expression eulerAngles)
        {
            AstNode node = inv;
            while (node.Parent is ParenthesizedExpression)
                node = node.Parent;

            if (node.Parent is BinaryOperatorExpression parentBin && parentBin.Operator == BinaryOperatorType.Multiply)
            {
                Expression other = parentBin.Left == node ? parentBin.Right : parentBin.Left;
                if (AstTypeHelper.TryGetFloatValue(other, out var factor) && IsApproxRadToDeg(factor))
                {
                    parentBin.ReplaceWith(eulerAngles);
                    return true;
                }
            }
            return false;
        }

        private static bool IsApproxDegToRad(double v) => Math.Abs(v - 0.017453292519943295) < 1e-4;
        private static bool IsApproxRadToDeg(double v) => Math.Abs(v - 57.29577951308232) < 1e-2;

        private static Expression WrapIfNeeded(Expression expr)
        {
            if (expr is IdentifierExpression || expr is MemberReferenceExpression || expr is ThisReferenceExpression || expr is InvocationExpression)
                return expr;
            return new ParenthesizedExpression(expr);
        }
    }
}
