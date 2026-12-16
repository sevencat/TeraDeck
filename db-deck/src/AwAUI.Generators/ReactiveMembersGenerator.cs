using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using AwAUI.CodeGen;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace AwAUI.Generators;

/// <summary>
/// 响应式特性源生成器（design/39 D86）：为标记了 <c>[State]</c>、<c>[Motion]</c>、<c>[Computed]</c> 的 partial 类
/// （支持 <c>Component</c> 子类与普通 Store 类；同时支持 C# 13/14 <c>partial</c> 属性与传统字段写法）生成零载体分配的响应式访问器。
/// <para>
/// 诊断：
/// AW1010 直接读写 [State] 后备字段；
/// AW1011 在 Build() 结构逻辑中直接读取 [Motion] 成员（应在 BindVisual 内读取）；
/// AW1013 声明了 [State]/[Motion]/[Computed] 的类未标记 partial；
/// AW1014 [Motion] 标记在非 float 成员或非 Component 类上。
/// </para>
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class ReactiveMembersGenerator : IIncrementalGenerator
{
    const string Category = "AwAUI.Reactive";

    internal static readonly DiagnosticDescriptor DirectStateFieldReadInBuild = new(
        "AW1010",
        "不应直接读写 [State] 后备字段",
        "组件 '{0}' 直接读写 [State] 后备字段 '{1}' 会绕过依赖跟踪或变更通知，请改用生成的属性 '{2}'",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    internal static readonly DiagnosticDescriptor MotionReadInBuildOutsideVisual = new(
        "AW1011",
        "Build() 结构路径中不应直接读取 [Motion] 高频状态",
        "组件 '{0}' 在 Build() 的常规结构路径中读取了 [Motion] 属性 '{1}'，会触发高频 VDOM 重建。请将其移入 BindVisual 回调中读取",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    internal static readonly DiagnosticDescriptor ReactiveTypeNotPartial = new(
        "AW1013",
        "包含响应式特性的类应声明为 partial",
        "类型 '{0}' 使用了 [State]/[Motion]/[Computed] 特性但未声明为 partial，无法生成响应式访问器。请声明为 'partial class {0}'",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    internal static readonly DiagnosticDescriptor InvalidMotionTarget = new(
        "AW1014",
        "[Motion] 特性目标不受支持",
        "成员 '{0}.{1}' 上的 [Motion] 特性不受支持：{2}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    static readonly SymbolDisplayFormat TypeFormat = IComponentSymbolContract.PropTypeFormat;

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var results = context.SyntaxProvider
            .CreateSyntaxProvider(
                static (node, _) => node is ClassDeclarationSyntax c && HasAnyAttributedMember(c),
                static (ctx, ct) => Analyze((ClassDeclarationSyntax)ctx.Node, ctx.SemanticModel, ct))
            .Where(static r => r.HasValue);

        context.RegisterSourceOutput(results, static (spc, r) => Produce(spc, r));
    }

    static bool HasAnyAttributedMember(ClassDeclarationSyntax cls)
    {
        foreach (var m in cls.Members)
        {
            if (m.AttributeLists.Count > 0) return true;
        }
        return false;
    }

    static void Produce(SourceProductionContext spc, ReactiveOutcome outcome)
    {
        foreach (var d in outcome.Diagnostics) spc.ReportDiagnostic(d.ToDiagnostic());
        if (outcome.Model is not null && outcome.HintName is not null)
        {
            spc.AddSource(outcome.HintName, SourceText.From(ReactiveMemberEmitter.EmitFile(outcome.Model), Encoding.UTF8));
        }
    }

    static ReactiveOutcome Analyze(ClassDeclarationSyntax decl, SemanticModel model, CancellationToken ct)
    {
        if (model.GetDeclaredSymbol(decl, ct) is not INamedTypeSymbol symbol) return default;

        // partial 类的多个声明只在第一个含特性的声明处处理（避免重复输出）
        var refs = symbol.DeclaringSyntaxReferences;
        SyntaxReference? firstOwner = null;
        foreach (var r in refs)
        {
            if (r.GetSyntax(ct) is ClassDeclarationSyntax part && HasAnyAttributedMember(part))
            {
                firstOwner = r;
                break;
            }
        }
        if (firstOwner is not null && (firstOwner.SyntaxTree != decl.SyntaxTree || firstOwner.Span != decl.Span))
            return default;

        bool isComponent = DerivesFromComponent(symbol);
        bool isReactiveStore = !isComponent && DerivesFromReactiveStore(symbol);
        var states = new List<ReactiveStateMember>();
        var motions = new List<ReactiveMotionMember>();
        var computeds = new List<ReactiveComputedMember>();
        var diagnostics = new List<DiagnosticInfo>();
        var stateFieldToProp = new Dictionary<string, string>(StringComparer.Ordinal);
        var motionNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var member in symbol.GetMembers())
        {
            if (member.IsStatic || member.IsImplicitlyDeclared) continue;

            if (TryFindAttribute(member, "StateAttribute") is { } stateAttr)
            {
                if (member is IFieldSymbol field)
                {
                    string propName = ReactiveMemberEmitter.DerivePropertyName(field.Name);
                    string acc = AccessibilityText(field.DeclaredAccessibility);
                    string? factory = GetNamedString(stateAttr, "Factory");
                    string? comparer = GetNamedString(stateAttr, "Comparer");
                    states.Add(new ReactiveStateMember(
                        propName, field.Name, field.Type.ToDisplayString(TypeFormat), acc,
                        isPartialProperty: false, initialValueCode: null, factory, comparer, states.Count));
                    stateFieldToProp[field.Name] = propName;
                }
                else if (member is IPropertySymbol prop && IsPartialPropertyDefinition(prop, ct))
                {
                    string backing = "__aw_s_" + prop.Name;
                    string acc = AccessibilityText(prop.DeclaredAccessibility);
                    string? initCode = GetInitialValueLiteral(stateAttr, prop.Type);
                    string? factory = GetNamedString(stateAttr, "Factory");
                    string? comparer = GetNamedString(stateAttr, "Comparer");
                    states.Add(new ReactiveStateMember(
                        prop.Name, backing, prop.Type.ToDisplayString(TypeFormat), acc,
                        isPartialProperty: true, initCode, factory, comparer, states.Count));
                }
            }
            else if (TryFindAttribute(member, "MotionAttribute") is { } motionAttr)
            {
                if (!isComponent)
                {
                    diagnostics.Add(DiagnosticInfo.Create(InvalidMotionTarget, member.Locations.FirstOrDefault() ?? decl.Identifier.GetLocation(),
                        symbol.Name, member.Name, "[Motion] 只能声明在派生自 AwAUI.UI.Component 的类中"));
                    continue;
                }
                if (member is IFieldSymbol field)
                {
                    if (field.Type.SpecialType != SpecialType.System_Single)
                    {
                        diagnostics.Add(DiagnosticInfo.Create(InvalidMotionTarget, member.Locations.FirstOrDefault() ?? decl.Identifier.GetLocation(),
                            symbol.Name, field.Name, "[Motion] 当前仅支持 float 类型"));
                        continue;
                    }
                    string propName = ReactiveMemberEmitter.DerivePropertyName(field.Name);
                    string acc = AccessibilityText(field.DeclaredAccessibility);
                    motions.Add(new ReactiveMotionMember(
                        propName, field.Name, propName + "Motion", acc,
                        isPartialProperty: false, initialValue: 0f, motions.Count));
                    motionNames.Add(propName);
                    motionNames.Add(field.Name);
                }
                else if (member is IPropertySymbol prop && IsPartialPropertyDefinition(prop, ct))
                {
                    if (prop.Type.SpecialType != SpecialType.System_Single)
                    {
                        diagnostics.Add(DiagnosticInfo.Create(InvalidMotionTarget, member.Locations.FirstOrDefault() ?? decl.Identifier.GetLocation(),
                            symbol.Name, prop.Name, "[Motion] 当前仅支持 float 类型"));
                        continue;
                    }
                    string backing = "__aw_m_" + prop.Name;
                    string acc = AccessibilityText(prop.DeclaredAccessibility);
                    float initVal = GetMotionInitialValue(motionAttr);
                    motions.Add(new ReactiveMotionMember(
                        prop.Name, backing, prop.Name + "Motion", acc,
                        isPartialProperty: true, initialValue: initVal, motions.Count));
                    motionNames.Add(prop.Name);
                }
            }
            else if (TryFindAttribute(member, "ComputedAttribute") is { } compAttr)
            {
                if (member is IMethodSymbol method && method.Parameters.Length == 0 && !method.ReturnsVoid)
                {
                    string? explicitName = GetNamedString(compAttr, "Name");
                    string propName = ReactiveMemberEmitter.DeriveComputedPropertyName(method.Name, explicitName);
                    string acc = AccessibilityText(method.DeclaredAccessibility);
                    computeds.Add(new ReactiveComputedMember(
                        propName, method.Name, method.ReturnType.ToDisplayString(TypeFormat), acc, computeds.Count));
                }
            }
        }

        if (states.Count == 0 && motions.Count == 0 && computeds.Count == 0)
        {
            if (diagnostics.Count == 0) return default;
            return new ReactiveOutcome(null, null, diagnostics.ToImmutableArray());
        }

        if (!decl.Modifiers.Any(SyntaxKind.PartialKeyword))
        {
            diagnostics.Add(DiagnosticInfo.Create(ReactiveTypeNotPartial, decl.Identifier.GetLocation(), symbol.Name));
            return new ReactiveOutcome(null, null, diagnostics.ToImmutableArray());
        }

        var containers = new List<GlueContainingType>();
        for (var outer = symbol.ContainingType; outer is not null; outer = outer.ContainingType)
        {
            var outerDecl = outer.DeclaringSyntaxReferences.Length > 0 ? outer.DeclaringSyntaxReferences[0].GetSyntax(ct) as TypeDeclarationSyntax : null;
            if (outerDecl is null || !outerDecl.Modifiers.Any(SyntaxKind.PartialKeyword))
            {
                diagnostics.Add(DiagnosticInfo.Create(ReactiveTypeNotPartial, decl.Identifier.GetLocation(), outer.Name));
                return new ReactiveOutcome(null, null, diagnostics.ToImmutableArray());
            }
            containers.Insert(0, new GlueContainingType(KeywordOf(outerDecl), outer.Name + TypeParameterList(outer)));
        }

        // State 访问也可能出现在计算属性、Store Action 和事件处理器中。
        if ((isComponent || isReactiveStore) && (stateFieldToProp.Count > 0 || motionNames.Count > 0))
        {
            foreach (var r in refs)
            {
                if (r.GetSyntax(ct) is ClassDeclarationSyntax part)
                    AnalyzeMembers(part, model.Compilation.GetSemanticModel(part.SyntaxTree), ct,
                        symbol.Name, stateFieldToProp, motionNames, diagnostics);
            }
        }

        bool baseHasMotion = false;
        for (var b = symbol.BaseType; b is not null && !IsComponent(b); b = b.BaseType)
        {
            foreach (var bm in b.GetMembers())
            {
                if (TryFindAttribute(bm, "MotionAttribute") is not null) { baseHasMotion = true; break; }
            }
            if (baseHasMotion) break;
        }

        bool emitStoreSnapshot = isReactiveStore && (states.Count > 0 || computeds.Count > 0) && !HasManualCollectSnapshot(symbol);

        string? ns = symbol.ContainingNamespace is { IsGlobalNamespace: false } n ? n.ToDisplayString() : null;
        var outModel = new ReactiveMembersModel(ns, containers, symbol.Name, TypeParameterList(symbol), isComponent, states, motions, computeds, baseHasMotion, isReactiveStore, emitStoreSnapshot);
        return new ReactiveOutcome(outModel, HintName(symbol), diagnostics.ToImmutableArray());
    }

    static void AnalyzeMembers(
        ClassDeclarationSyntax part,
        SemanticModel model,
        CancellationToken ct,
        string typeName,
        Dictionary<string, string> stateFieldToProp,
        HashSet<string> motionNames,
        List<DiagnosticInfo> diagnostics)
    {
        foreach (var member in part.Members)
        {
            if (stateFieldToProp.Count != 0 && member is not BaseTypeDeclarationSyntax)
            {
                foreach (var id in member.DescendantNodes().OfType<IdentifierNameSyntax>())
                {
                    string field = id.Identifier.ValueText;
                    if (stateFieldToProp.TryGetValue(field, out var property) && StateFieldAccess.IsDirectAccess(id, model, ct))
                        diagnostics.Add(DiagnosticInfo.Create(DirectStateFieldReadInBuild, id.GetLocation(), typeName, field, property));
                }
            }

            if (member is not MethodDeclarationSyntax method || method.Identifier.ValueText != "Build" || method.ParameterList.Parameters.Count != 0)
                continue;
            SyntaxNode? body = (SyntaxNode?)method.Body ?? method.ExpressionBody;
            if (body is null) continue;

            foreach (var node in body.DescendantNodes())
            {
                if (node is not IdentifierNameSyntax id) continue;
                // 跳过成员访问右侧（非 this.X）与对象初始化器左侧（Prop = ...）
                if (id.Parent is MemberAccessExpressionSyntax ma && ReferenceEquals(ma.Name, id) && ma.Expression is not ThisExpressionSyntax)
                    continue;
                if (id.Parent is AssignmentExpressionSyntax assign && ReferenceEquals(assign.Left, id)
                    && assign.Parent is InitializerExpressionSyntax)
                    continue;

                string name = id.Identifier.ValueText;
                if (motionNames.Contains(name))
                {
                    // 在 BindVisual / 事件处理器 lambda 内读取 [Motion] 是合法且推荐的；直接在 Build() 结构路径中读取报 AW1011
                    if (!IsInsideLambdaOrLocalFunction(id, body))
                        diagnostics.Add(DiagnosticInfo.Create(MotionReadInBuildOutsideVisual, id.GetLocation(), typeName, name));
                }
            }
        }
    }

    static bool IsInsideLambdaOrLocalFunction(SyntaxNode node, SyntaxNode root)
    {
        for (var p = node.Parent; p is not null && !ReferenceEquals(p, root); p = p.Parent)
        {
            if (p is LambdaExpressionSyntax or AnonymousMethodExpressionSyntax or LocalFunctionStatementSyntax)
                return true;
        }
        return false;
    }

    static AttributeData? TryFindAttribute(ISymbol member, string shortName)
    {
        foreach (var attr in member.GetAttributes())
        {
            var cls = attr.AttributeClass;
            if (cls is null || cls.Name != shortName) continue;
            string? ns = cls.ContainingNamespace is { IsGlobalNamespace: false } n ? n.ToDisplayString() : null;
            if (ns == "AwAUI.UI") return attr;
        }
        return null;
    }

    static bool IsPartialPropertyDefinition(IPropertySymbol prop, CancellationToken ct)
    {
        foreach (var r in prop.DeclaringSyntaxReferences)
        {
            if (r.GetSyntax(ct) is PropertyDeclarationSyntax p && p.Modifiers.Any(SyntaxKind.PartialKeyword))
                return true;
        }
        return false;
    }

    static string? GetNamedString(AttributeData attr, string name)
    {
        foreach (var kv in attr.NamedArguments)
            if (kv.Key == name && kv.Value.Value is string s && !string.IsNullOrWhiteSpace(s))
                return s;
        return null;
    }

    static float GetMotionInitialValue(AttributeData attr)
    {
        if (attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is float cf) return cf;
        foreach (var kv in attr.NamedArguments)
            if (kv.Key == "InitialValue" && kv.Value.Value is float nf) return nf;
        return 0f;
    }

    static string? GetInitialValueLiteral(AttributeData attr, ITypeSymbol targetType)
    {
        TypedConstant tc = default;
        bool found = false;
        if (attr.ConstructorArguments.Length > 0)
        {
            tc = attr.ConstructorArguments[0];
            found = true;
        }
        else
        {
            foreach (var kv in attr.NamedArguments)
            {
                if (kv.Key == "InitialValue") { tc = kv.Value; found = true; break; }
            }
        }
        if (!found || tc.IsNull) return null;
        return FormatConstant(tc, targetType);
    }

    static string? FormatConstant(TypedConstant tc, ITypeSymbol targetType)
    {
        if (tc.Value is null) return "null";
        if (tc.Type?.TypeKind == TypeKind.Enum)
            return "(" + targetType.ToDisplayString(TypeFormat) + ")" + Convert.ToString(tc.Value, CultureInfo.InvariantCulture);
        return tc.Value switch
        {
            bool b => b ? "true" : "false",
            string s => SymbolDisplay.FormatLiteral(s, quote: true),
            char c => SymbolDisplay.FormatLiteral(c, quote: true),
            float f => f.ToString("R", CultureInfo.InvariantCulture) + "f",
            double d => d.ToString("R", CultureInfo.InvariantCulture) + "d",
            decimal m => m.ToString(CultureInfo.InvariantCulture) + "m",
            long l => l.ToString(CultureInfo.InvariantCulture) + "L",
            ulong ul => ul.ToString(CultureInfo.InvariantCulture) + "UL",
            uint ui => ui.ToString(CultureInfo.InvariantCulture) + "U",
            int i => i.ToString(CultureInfo.InvariantCulture),
            short sh => "(short)" + sh.ToString(CultureInfo.InvariantCulture),
            ushort us => "(ushort)" + us.ToString(CultureInfo.InvariantCulture),
            byte by => "(byte)" + by.ToString(CultureInfo.InvariantCulture),
            sbyte sb => "(sbyte)" + sb.ToString(CultureInfo.InvariantCulture),
            _ => null,
        };
    }

    static string AccessibilityText(Accessibility a) => a switch
    {
        Accessibility.Public => "public",
        Accessibility.Protected => "protected",
        Accessibility.Internal => "internal",
        Accessibility.ProtectedOrInternal => "protected internal",
        Accessibility.ProtectedAndInternal => "private protected",
        _ => "private",
    };

    static bool IsComponent(INamedTypeSymbol t) =>
        t.Name == "Component" && t.ContainingNamespace is { } ns && ns.ToDisplayString() == "AwAUI.UI" && t.TypeArguments.Length == 0;

    static bool DerivesFromComponent(INamedTypeSymbol symbol)
    {
        for (var b = symbol.BaseType; b is not null; b = b.BaseType)
            if (IsComponent(b)) return true;
        return false;
    }

    static bool IsReactiveStoreType(INamedTypeSymbol t) =>
        t.Name == "ReactiveStore" && t.ContainingNamespace is { } ns && ns.ToDisplayString() == "AwAUI.UI" && t.TypeArguments.Length == 0;

    static bool DerivesFromReactiveStore(INamedTypeSymbol symbol)
    {
        for (var b = symbol.BaseType; b is not null; b = b.BaseType)
            if (IsReactiveStoreType(b)) return true;
        return false;
    }

    static bool HasManualCollectSnapshot(INamedTypeSymbol symbol)
    {
        foreach (var member in symbol.GetMembers("CollectSnapshot"))
        {
            if (member is IMethodSymbol m && !m.IsImplicitlyDeclared && m.Parameters.Length == 1)
                return true;
        }
        return false;
    }

    static string KeywordOf(TypeDeclarationSyntax t) => t switch
    {
        RecordDeclarationSyntax r => r.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) ? "record struct" : "record",
        StructDeclarationSyntax => "struct",
        InterfaceDeclarationSyntax => "interface",
        _ => "class",
    };

    static string? TypeParameterList(INamedTypeSymbol t) =>
        t.TypeParameters.Length == 0 ? null : "<" + string.Join(", ", t.TypeParameters.Select(p => p.Name)) + ">";

    static string HintName(INamedTypeSymbol symbol)
    {
        var sb = new StringBuilder();
        var stack = new Stack<INamedTypeSymbol>();
        for (var t = symbol; t is not null; t = t.ContainingType) stack.Push(t);
        if (symbol.ContainingNamespace is { IsGlobalNamespace: false } ns)
            sb.Append(ns.ToDisplayString()).Append('.');
        while (stack.Count > 0)
        {
            var t = stack.Pop();
            sb.Append(t.Name);
            if (t.Arity > 0) sb.Append('_').Append(t.Arity);
            if (stack.Count > 0) sb.Append('.');
        }
        sb.Append(".AwAUIReactive.g.cs");
        return sb.ToString();
    }

    readonly struct ReactiveOutcome : IEquatable<ReactiveOutcome>
    {
        public ReactiveOutcome(ReactiveMembersModel? model, string? hintName, ImmutableArray<DiagnosticInfo> diagnostics)
        {
            Model = model;
            HintName = hintName;
            Diagnostics = diagnostics;
            HasValue = true;
        }

        public bool HasValue { get; }
        public ReactiveMembersModel? Model { get; }
        public string? HintName { get; }
        public ImmutableArray<DiagnosticInfo> Diagnostics { get; }

        public bool Equals(ReactiveOutcome other)
        {
            if (HasValue != other.HasValue) return false;
            if (!HasValue) return true;
            if (HintName != other.HintName || !Equals(Model, other.Model)) return false;
            if (Diagnostics.Length != other.Diagnostics.Length) return false;
            for (int i = 0; i < Diagnostics.Length; i++)
                if (!Diagnostics[i].Equals(other.Diagnostics[i])) return false;
            return true;
        }

        public override bool Equals(object? obj) => obj is ReactiveOutcome o && Equals(o);
        public override int GetHashCode() => (HintName?.GetHashCode() ?? 0) * 31 + (Model?.GetHashCode() ?? 0);
    }
}
