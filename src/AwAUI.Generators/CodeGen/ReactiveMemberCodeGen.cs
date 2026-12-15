// [State] / [Motion] / [Computed] 零载体分配响应式成员的共享代码生成逻辑（design/39 D86）。
// 纯 C#、零 Roslyn 依赖，同时供 src/tools/AwAUI.Generators 与 src/Markup/AwAUI.Markup.Compiler 链接使用。
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace AwAUI.CodeGen
{
    internal sealed class ReactiveStateMember : IEquatable<ReactiveStateMember>
    {
        public ReactiveStateMember(
            string propertyName,
            string backingFieldName,
            string typeName,
            string accessibility,
            bool isPartialProperty,
            string? initialValueCode,
            string? factoryMethodName,
            string? comparerExpr,
            int slotIndex)
        {
            PropertyName = propertyName;
            BackingFieldName = backingFieldName;
            TypeName = typeName;
            Accessibility = accessibility;
            IsPartialProperty = isPartialProperty;
            InitialValueCode = initialValueCode;
            FactoryMethodName = factoryMethodName;
            ComparerExpr = comparerExpr;
            SlotIndex = slotIndex;
        }

        public string PropertyName { get; }
        public string BackingFieldName { get; }
        public string TypeName { get; }
        public string Accessibility { get; }
        public bool IsPartialProperty { get; }
        public string? InitialValueCode { get; }
        public string? FactoryMethodName { get; }
        public string? ComparerExpr { get; }
        public int SlotIndex { get; }

        public bool Equals(ReactiveStateMember? other) =>
            other is not null
            && PropertyName == other.PropertyName
            && BackingFieldName == other.BackingFieldName
            && TypeName == other.TypeName
            && Accessibility == other.Accessibility
            && IsPartialProperty == other.IsPartialProperty
            && InitialValueCode == other.InitialValueCode
            && FactoryMethodName == other.FactoryMethodName
            && ComparerExpr == other.ComparerExpr
            && SlotIndex == other.SlotIndex;

        public override bool Equals(object? obj) => Equals(obj as ReactiveStateMember);

        public override int GetHashCode() => (PropertyName.GetHashCode() * 31 + TypeName.GetHashCode()) * 31 + SlotIndex;
    }

    internal sealed class ReactiveMotionMember : IEquatable<ReactiveMotionMember>
    {
        public ReactiveMotionMember(
            string propertyName,
            string backingFieldName,
            string handlePropertyName,
            string accessibility,
            bool isPartialProperty,
            float initialValue,
            int slotIndex)
        {
            PropertyName = propertyName;
            BackingFieldName = backingFieldName;
            HandlePropertyName = handlePropertyName;
            Accessibility = accessibility;
            IsPartialProperty = isPartialProperty;
            InitialValue = initialValue;
            SlotIndex = slotIndex;
        }

        public string PropertyName { get; }
        public string BackingFieldName { get; }
        public string HandlePropertyName { get; }
        public string Accessibility { get; }
        public bool IsPartialProperty { get; }
        public float InitialValue { get; }
        public int SlotIndex { get; }

        public bool Equals(ReactiveMotionMember? other) =>
            other is not null
            && PropertyName == other.PropertyName
            && BackingFieldName == other.BackingFieldName
            && HandlePropertyName == other.HandlePropertyName
            && Accessibility == other.Accessibility
            && IsPartialProperty == other.IsPartialProperty
            && InitialValue.Equals(other.InitialValue)
            && SlotIndex == other.SlotIndex;

        public override bool Equals(object? obj) => Equals(obj as ReactiveMotionMember);

        public override int GetHashCode() => (PropertyName.GetHashCode() * 31 + BackingFieldName.GetHashCode()) * 31 + SlotIndex;
    }

    internal sealed class ReactiveComputedMember : IEquatable<ReactiveComputedMember>
    {
        public ReactiveComputedMember(
            string propertyName,
            string methodName,
            string typeName,
            string accessibility,
            int slotIndex)
        {
            PropertyName = propertyName;
            MethodName = methodName;
            TypeName = typeName;
            Accessibility = accessibility;
            SlotIndex = slotIndex;
        }

        public string PropertyName { get; }
        public string MethodName { get; }
        public string TypeName { get; }
        public string Accessibility { get; }
        public int SlotIndex { get; }

        public bool Equals(ReactiveComputedMember? other) =>
            other is not null
            && PropertyName == other.PropertyName
            && MethodName == other.MethodName
            && TypeName == other.TypeName
            && Accessibility == other.Accessibility
            && SlotIndex == other.SlotIndex;

        public override bool Equals(object? obj) => Equals(obj as ReactiveComputedMember);

        public override int GetHashCode() => (PropertyName.GetHashCode() * 31 + MethodName.GetHashCode()) * 31 + SlotIndex;
    }

    internal sealed class ReactiveMembersModel : IEquatable<ReactiveMembersModel>
    {
        public ReactiveMembersModel(
            string? @namespace,
            IReadOnlyList<GlueContainingType> containingTypes,
            string className,
            string? typeParameters,
            bool isComponent,
            IReadOnlyList<ReactiveStateMember> states,
            IReadOnlyList<ReactiveMotionMember> motions,
            IReadOnlyList<ReactiveComputedMember> computeds,
            bool baseHasMotion = false,
            bool isReactiveStore = false,
            bool emitStoreSnapshot = false)
        {
            Namespace = string.IsNullOrEmpty(@namespace) ? null : @namespace;
            ContainingTypes = containingTypes;
            ClassName = className;
            TypeParameters = string.IsNullOrEmpty(typeParameters) ? null : typeParameters;
            IsComponent = isComponent;
            States = states;
            Motions = motions;
            Computeds = computeds;
            BaseHasMotion = baseHasMotion;
            IsReactiveStore = isReactiveStore;
            EmitStoreSnapshot = emitStoreSnapshot;
        }

        public string? Namespace { get; }
        public IReadOnlyList<GlueContainingType> ContainingTypes { get; }
        public string ClassName { get; }
        public string? TypeParameters { get; }
        public bool IsComponent { get; }
        public IReadOnlyList<ReactiveStateMember> States { get; }
        public IReadOnlyList<ReactiveMotionMember> Motions { get; }
        public IReadOnlyList<ReactiveComputedMember> Computeds { get; }
        public bool BaseHasMotion { get; }
        public bool IsReactiveStore { get; }
        public bool EmitStoreSnapshot { get; }

        public string SelfType => ClassName + (TypeParameters ?? "");

        public bool Equals(ReactiveMembersModel? other)
        {
            if (other is null) return false;
            if (ReferenceEquals(this, other)) return true;
            if (Namespace != other.Namespace || ClassName != other.ClassName || TypeParameters != other.TypeParameters
                || IsComponent != other.IsComponent || BaseHasMotion != other.BaseHasMotion
                || IsReactiveStore != other.IsReactiveStore || EmitStoreSnapshot != other.EmitStoreSnapshot) return false;
            if (!ListEquals(ContainingTypes, other.ContainingTypes)) return false;
            if (!ListEquals(States, other.States)) return false;
            if (!ListEquals(Motions, other.Motions)) return false;
            if (!ListEquals(Computeds, other.Computeds)) return false;
            return true;
        }

        public override bool Equals(object? obj) => Equals(obj as ReactiveMembersModel);

        public override int GetHashCode()
        {
            int h = (Namespace?.GetHashCode() ?? 0) * 31 + ClassName.GetHashCode();
            h = h * 31 + States.Count;
            h = h * 31 + Motions.Count;
            h = h * 31 + Computeds.Count;
            return h;
        }

        static bool ListEquals<T>(IReadOnlyList<T> a, IReadOnlyList<T> b) where T : IEquatable<T>
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
                if (!a[i].Equals(b[i])) return false;
            return true;
        }
    }

    internal static class ReactiveMemberEmitter
    {
        public static string DerivePropertyName(string fieldName)
        {
            string s = fieldName;
            if (s.StartsWith("m_", StringComparison.Ordinal) && s.Length > 2) s = s.Substring(2);
            else if (s.StartsWith("_", StringComparison.Ordinal) && s.Length > 1) s = s.Substring(1);
            if (s.Length == 0) return fieldName;
            if (char.IsLower(s[0])) return char.ToUpperInvariant(s[0]) + s.Substring(1);
            return s == fieldName ? s + "Value" : s;
        }

        public static string DeriveComputedPropertyName(string methodName, string? explicitName)
        {
            if (!string.IsNullOrEmpty(explicitName)) return explicitName!;
            if (methodName.StartsWith("Compute", StringComparison.Ordinal) && methodName.Length > 7)
                return methodName.Substring(7);
            if (methodName.StartsWith("Get", StringComparison.Ordinal) && methodName.Length > 3)
                return methodName.Substring(3);
            return methodName + "Value";
        }

        public static string EmitFile(ReactiveMembersModel model)
        {
            var sb = new StringBuilder(512);
            sb.AppendLine("// <auto-generated/>");
            sb.AppendLine("#pragma warning disable 1591");
            sb.AppendLine("#nullable disable");

            string indent = "";
            if (model.Namespace is not null)
            {
                sb.Append("namespace ").AppendLine(model.Namespace);
                sb.AppendLine("{");
                indent = "    ";
            }

            foreach (var c in model.ContainingTypes)
            {
                sb.Append(indent).Append("partial ").Append(c.Keyword).Append(' ').AppendLine(c.NameWithTypeParameters);
                sb.Append(indent).AppendLine("{");
                indent += "    ";
            }

            sb.Append(indent).Append("partial class ").AppendLine(model.SelfType);
            sb.Append(indent).AppendLine("{");
            EmitMembers(model, sb, indent + "    ");
            sb.Append(indent).AppendLine("}");

            for (int i = model.ContainingTypes.Count - 1; i >= 0; i--)
            {
                indent = indent.Substring(0, indent.Length - 4);
                sb.Append(indent).AppendLine("}");
            }

            if (model.Namespace is not null)
                sb.AppendLine("}");

            return sb.ToString();
        }

        public static void EmitMembers(ReactiveMembersModel model, StringBuilder sb, string indent)
        {
            int stateCount = model.States.Count;
            int motionCount = model.Motions.Count;
            int computedCount = model.Computeds.Count;

            if (!model.IsComponent)
            {
                if (stateCount > 0)
                    sb.Append(indent).AppendLine("private object[] __aw_stateSlots;");
                if (computedCount > 0)
                    sb.Append(indent).AppendLine("private object[] __aw_computedSlots;");
            }

            for (int i = 0; i < stateCount; i++)
            {
                var st = model.States[i];
                string slotStr = st.SlotIndex.ToString(CultureInfo.InvariantCulture);
                string countStr = stateCount.ToString(CultureInfo.InvariantCulture);
                string cmp = st.ComparerExpr ?? ("global::System.Collections.Generic.EqualityComparer<" + st.TypeName + ">.Default");

                if (st.IsPartialProperty)
                {
                    sb.Append(indent).Append("private ").Append(st.TypeName).Append(' ').Append(st.BackingFieldName);
                    if (st.InitialValueCode is not null)
                        sb.Append(" = ").Append(st.InitialValueCode);
                    sb.AppendLine(";");
                }
                if (st.FactoryMethodName is not null)
                {
                    sb.Append(indent).Append("private bool ").Append(st.BackingFieldName).AppendLine("_init;");
                }

                sb.Append(indent).Append(st.Accessibility).Append(st.IsPartialProperty ? " partial " : " ")
                  .Append(st.TypeName).Append(' ').AppendLine(st.PropertyName);
                sb.Append(indent).AppendLine("{");

                // getter
                sb.Append(indent).AppendLine("    get");
                sb.Append(indent).AppendLine("    {");
                if (st.FactoryMethodName is not null)
                {
                    sb.Append(indent).Append("        if (!").Append(st.BackingFieldName).Append("_init) { ")
                      .Append(st.BackingFieldName).Append("_init = true; ")
                      .Append(st.BackingFieldName).Append(" = ").Append(st.FactoryMethodName).AppendLine("(); }");
                }
                if (model.IsComponent)
                    sb.Append(indent).Append("        __TrackStateSlot(").Append(slotStr).Append(", ").Append(countStr).AppendLine(");");
                else
                    sb.Append(indent).Append("        global::AwAUI.UI.ReactiveSlotHelper.Track(ref __aw_stateSlots, ").Append(slotStr).Append(", ").Append(countStr).AppendLine(");");
                sb.Append(indent).Append("        return ").Append(st.BackingFieldName).AppendLine(";");
                sb.Append(indent).AppendLine("    }");

                // setter
                sb.Append(indent).AppendLine("    set");
                sb.Append(indent).AppendLine("    {");
                if (model.IsComponent)
                {
                    sb.Append(indent).Append("        if (__NeedsStateMarshal(out var __d)) { var __v = value; __d.Post(() => ")
                      .Append(st.PropertyName).AppendLine(" = __v); return; }");
                }
                else
                {
                    sb.Append(indent).Append("        if (global::AwAUI.UI.ReactiveSlotHelper.NeedsMarshal(out var __d)) { var __v = value; __d.Post(() => ")
                      .Append(st.PropertyName).AppendLine(" = __v); return; }");
                }
                if (st.FactoryMethodName is not null)
                    sb.Append(indent).Append("        ").Append(st.BackingFieldName).AppendLine("_init = true;");
                sb.Append(indent).Append("        if (").Append(cmp).Append(".Equals(").Append(st.BackingFieldName).AppendLine(", value)) return;");
                if (model.IsReactiveStore)
                {
                    sb.Append(indent).AppendLine("        bool __hasListeners = HasStateListeners;");
                    sb.Append(indent).Append("        object __old = __hasListeners ? (object)").Append(st.BackingFieldName).AppendLine(" : null;");
                    sb.Append(indent).Append("        ").Append(st.BackingFieldName).AppendLine(" = value;");
                    sb.Append(indent).Append("        global::AwAUI.UI.ReactiveSlotHelper.Notify(__aw_stateSlots, ").Append(slotStr).AppendLine(");");
                    sb.Append(indent).Append("        if (__hasListeners) NotifyStateChanged(\"").Append(st.PropertyName).AppendLine("\", __old, value);");
                }
                else
                {
                    sb.Append(indent).Append("        ").Append(st.BackingFieldName).AppendLine(" = value;");
                    if (model.IsComponent)
                        sb.Append(indent).Append("        __NotifyStateSlot(").Append(slotStr).AppendLine(");");
                    else
                        sb.Append(indent).Append("        global::AwAUI.UI.ReactiveSlotHelper.Notify(__aw_stateSlots, ").Append(slotStr).AppendLine(");");
                }
                sb.Append(indent).AppendLine("    }");
                sb.Append(indent).AppendLine("}");
            }

            if (model.IsComponent && motionCount > 0)
            {
                string mCountStr = motionCount.ToString(CultureInfo.InvariantCulture);
                for (int i = 0; i < motionCount; i++)
                {
                    var mt = model.Motions[i];
                    string slotStr = mt.SlotIndex.ToString(CultureInfo.InvariantCulture);

                    if (mt.IsPartialProperty)
                    {
                        sb.Append(indent).Append("private float ").Append(mt.BackingFieldName);
                        if (mt.InitialValue != 0f)
                            sb.Append(" = ").Append(mt.InitialValue.ToString("R", CultureInfo.InvariantCulture)).Append('f');
                        sb.AppendLine(";");
                    }

                    sb.Append(indent).Append(mt.Accessibility).Append(mt.IsPartialProperty ? " partial float " : " float ")
                      .AppendLine(mt.PropertyName);
                    sb.Append(indent).AppendLine("{");
                    sb.Append(indent).Append("    get { __TrackMotionSlot(").Append(slotStr).Append(", ").Append(mCountStr)
                      .Append("); return ").Append(mt.BackingFieldName).AppendLine("; }");
                    sb.Append(indent).Append("    set { if (").Append(mt.BackingFieldName).Append(".Equals(value)) return; ")
                      .Append(mt.BackingFieldName).Append(" = value; __NotifyMotionSlot(").Append(slotStr).AppendLine("); }");
                    sb.Append(indent).AppendLine("}");

                    sb.Append(indent).Append(mt.Accessibility).Append(" global::AwAUI.UI.MotionHandle ")
                      .Append(mt.HandlePropertyName).Append(" => __GetMotionHandle(").Append(slotStr).Append(", ").Append(mCountStr).AppendLine(");");
                }

                sb.Append(indent).AppendLine("protected override void __WriteMotionSlotField(int __slot, float __value)");
                sb.Append(indent).AppendLine("{");
                sb.Append(indent).AppendLine("    switch (__slot)");
                sb.Append(indent).AppendLine("    {");
                for (int i = 0; i < motionCount; i++)
                {
                    var mt = model.Motions[i];
                    sb.Append(indent).Append("        case ").Append(mt.SlotIndex.ToString(CultureInfo.InvariantCulture))
                      .Append(": ").Append(mt.BackingFieldName).AppendLine(" = __value; return;");
                }
                if (model.BaseHasMotion)
                    sb.Append(indent).AppendLine("        default: base.__WriteMotionSlotField(__slot, __value); return;");
                sb.Append(indent).AppendLine("    }");
                sb.Append(indent).AppendLine("}");

                sb.Append(indent).AppendLine("protected override float __ReadMotionSlotField(int __slot)");
                sb.Append(indent).AppendLine("{");
                sb.Append(indent).AppendLine("    switch (__slot)");
                sb.Append(indent).AppendLine("    {");
                for (int i = 0; i < motionCount; i++)
                {
                    var mt = model.Motions[i];
                    sb.Append(indent).Append("        case ").Append(mt.SlotIndex.ToString(CultureInfo.InvariantCulture))
                      .Append(": return ").Append(mt.BackingFieldName).AppendLine(";");
                }
                if (model.BaseHasMotion)
                    sb.Append(indent).AppendLine("        default: return base.__ReadMotionSlotField(__slot);");
                else
                    sb.Append(indent).AppendLine("        default: return 0f;");
                sb.Append(indent).AppendLine("    }");
                sb.Append(indent).AppendLine("}");
            }

            if (computedCount > 0)
            {
                string cCountStr = computedCount.ToString(CultureInfo.InvariantCulture);
                for (int i = 0; i < computedCount; i++)
                {
                    var cp = model.Computeds[i];
                    string slotStr = cp.SlotIndex.ToString(CultureInfo.InvariantCulture);
                    sb.Append(indent).Append(cp.Accessibility).Append(' ').Append(cp.TypeName).Append(' ').Append(cp.PropertyName).Append(" => ");
                    if (model.IsComponent)
                        sb.Append("__GetComputedSlot(").Append(slotStr).Append(", ").Append(cCountStr).Append(", ").Append(cp.MethodName).AppendLine(");");
                    else
                        sb.Append("global::AwAUI.UI.ReactiveSlotHelper.GetComputed(ref __aw_computedSlots, ").Append(slotStr).Append(", ").Append(cCountStr).Append(", ").Append(cp.MethodName).AppendLine(");");
                }
            }

            if (model.EmitStoreSnapshot && (stateCount > 0 || computedCount > 0))
            {
                sb.Append(indent).AppendLine("protected override void CollectSnapshot(global::System.Collections.Generic.IDictionary<string, object> entries)");
                sb.Append(indent).AppendLine("{");
                sb.Append(indent).AppendLine("    base.CollectSnapshot(entries);");
                for (int i = 0; i < stateCount; i++)
                {
                    var st = model.States[i];
                    sb.Append(indent).Append("    entries[\"").Append(st.PropertyName).Append("\"] = ").Append(st.PropertyName).AppendLine(";");
                }
                for (int i = 0; i < computedCount; i++)
                {
                    var cp = model.Computeds[i];
                    sb.Append(indent).Append("    entries[\"").Append(cp.PropertyName).Append("\"] = ").Append(cp.PropertyName).AppendLine(";");
                }
                sb.Append(indent).AppendLine("}");
            }
        }
    }
}
