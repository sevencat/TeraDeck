using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace AwAUI.CodeGen;

internal static class StateFieldAccess
{
    internal static bool IsDirectAccess(IdentifierNameSyntax id, SemanticModel model, CancellationToken ct)
    {
        ExpressionSyntax expression = id;
        if (id.Parent is MemberAccessExpressionSyntax access && access.Name == id)
        {
            if (access.Expression is not ThisExpressionSyntax) return false;
            expression = access;
        }

        if (model.GetOperation(expression, ct) is not IFieldReferenceOperation reference ||
            reference.Instance is not IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } ||
            !reference.Field.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "AwAUI.UI.StateAttribute"))
            return false;

        for (var parent = reference.Parent; parent != null; parent = parent.Parent)
        {
            if (parent is INameOfOperation) return false;
            if (parent is IAnonymousFunctionOperation or ILocalFunctionOperation) break;
            if (parent is IConstructorBodyOperation) return false;
        }
        return true;
    }
}
