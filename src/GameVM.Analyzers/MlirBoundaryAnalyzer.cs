using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace GameVM.Analyzers
{
    /// <summary>
    /// Guards the MLIR/LLIR boundary (issue #86): MLIR represents only
    /// source-level operations and data, so MLIR code must not borrow
    /// LLIR vocabulary. Identification is by fully qualified name
    /// because this project cannot reference GameVM.Compiler.Core
    /// (Core loads the analyzers).
    ///
    /// MLIR code is a type in GameVM.Compiler.Optimizers.MidLevel (or a
    /// sub-namespace), or a type whose name contains "Mlir" or
    /// "MidLevel". The lowering boundary — a *MidToLowLevelTransformer
    /// in a GameVM.Compiler.Backend.* namespace — is the one place both
    /// vocabularies may meet. LLIR types are types named Llir* in
    /// GameVM.Compiler.Core.IR.
    ///
    /// Rules, all GVM007: MLIR code may not reference LLIR types; may
    /// not cast between the MLIR and LLIR kind enums, directly or
    /// through byte (encoding MLIR's own kind to its storage byte and
    /// decoding it back remain allowed); and MlirInstructionKind
    /// member names may not use low-level vocabulary words.
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class MlirBoundaryAnalyzer : DiagnosticAnalyzer
    {
        private const string DIAGNOSTIC_ID = "GVM007";
        private const string IR_NAMESPACE = "GameVM.Compiler.Core.IR";
        private const string MID_LEVEL_NAMESPACE = "GameVM.Compiler.Optimizers.MidLevel";
        private const string BACKEND_NAMESPACE_PREFIX = "GameVM.Compiler.Backend.";

        private static readonly HashSet<string> ForbiddenKindWords = new HashSet<string>(StringComparer.Ordinal)
        {
            "Register", "Flag", "Carry", "Opcode", "Accumulator",
            "Transition", "Bcs", "Cmp", "Sub", "Load",
        };

        private static readonly DiagnosticDescriptor Rule = new DiagnosticDescriptor(
            id: DIAGNOSTIC_ID,
            title: "MLIR code must not borrow LLIR vocabulary",
            messageFormat: "MLIR boundary violated: {0}",
            category: "Design",
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true,
            description: "MLIR represents only source-level operations and data. MLIR code may not reference LLIR types, cast between the MLIR and LLIR kind enums, or name MLIR kinds with low-level vocabulary. The MidToLowLevelTransformer lowering boundary is exempt.");

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(Rule);

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterSyntaxNodeAction(AnalyzeIdentifier, SyntaxKind.IdentifierName);
            context.RegisterSyntaxNodeAction(AnalyzeCast, SyntaxKind.CastExpression);
            context.RegisterSyntaxNodeAction(AnalyzeEnumDeclaration, SyntaxKind.EnumDeclaration);
        }

        private static void AnalyzeIdentifier(SyntaxNodeAnalysisContext context)
        {
            var identifier = (IdentifierNameSyntax)context.Node;

            // Resolve the symbol before judging the name: an alias
            // (using Kind = ...LlirInstructionKind;) resolves to the
            // LLIR type itself, and a bare member from a static import
            // (using static ...LlirInstructionKind; Add) resolves to a
            // field whose containing type is the LLIR type. Neither
            // spelling contains "Llir", so a name test would let both
            // borrow LLIR vocabulary unflagged.
            ISymbol? symbol = context.SemanticModel
                .GetSymbolInfo(identifier, context.CancellationToken).Symbol;
            INamedTypeSymbol? type = symbol switch
            {
                INamedTypeSymbol named => named,
                // A member reached through a qualifier (Kind.Add) is
                // reported at the qualifier; only a bare member — the
                // static-import form — is reported here.
                _ when identifier.Parent is not MemberAccessExpressionSyntax
                    => symbol?.ContainingType,
                _ => null,
            };
            if (type == null || !IsLlirType(type))
                return;
            if (!IsInMlirCode(context, identifier))
                return;

            context.ReportDiagnostic(Diagnostic.Create(
                Rule,
                identifier.GetLocation(),
                $"MLIR code references the LLIR type '{type.Name}'; MLIR must use its own semantic kinds, not LLIR vocabulary"));
        }

        private static void AnalyzeCast(SyntaxNodeAnalysisContext context)
        {
            var cast = (CastExpressionSyntax)context.Node;
            var targetType = context.SemanticModel.GetTypeInfo(cast.Type, context.CancellationToken).Type as INamedTypeSymbol;
            if (!IsKindEnum(targetType))
                return;

            // Unwrap byte casts: (LlirKind)(byte)MlirKind.Add converts
            // between the vocabularies exactly as a direct cast does.
            // Parentheses and checked/unchecked wrappers are stripped
            // at every step: (MlirKind)((byte)Factory.GetKind()) and
            // (MlirKind)checked((byte)Factory.GetKind()) are the same
            // conversion with the byte cast wrapped, and the qualified
            // factory call names no LLIR type for the identifier check
            // to catch.
            ExpressionSyntax source = UnwrapWrappers(cast.Expression);
            while (source is CastExpressionSyntax inner
                   && context.SemanticModel.GetTypeInfo(inner.Type, context.CancellationToken).Type?.SpecialType == SpecialType.System_Byte)
            {
                source = UnwrapWrappers(inner.Expression);
            }

            var sourceType = context.SemanticModel.GetTypeInfo(source, context.CancellationToken).Type as INamedTypeSymbol;
            if (!IsKindEnum(sourceType) || SymbolEqualityComparer.Default.Equals(sourceType, targetType))
                return;
            if (!IsInMlirCode(context, cast))
                return;

            context.ReportDiagnostic(Diagnostic.Create(
                Rule,
                cast.GetLocation(),
                $"MLIR code casts between the kind enums ('{sourceType!.Name}' to '{targetType!.Name}'); converting between MLIR and LLIR kinds belongs only at the lowering boundary"));
        }

        private static ExpressionSyntax UnwrapWrappers(ExpressionSyntax expression)
        {
            while (true)
            {
                expression = expression switch
                {
                    ParenthesizedExpressionSyntax parenthesized => parenthesized.Expression,
                    CheckedExpressionSyntax checkedExpression => checkedExpression.Expression,
                    _ => expression,
                };
                if (expression is not (ParenthesizedExpressionSyntax or CheckedExpressionSyntax))
                    return expression;
            }
        }

        private static void AnalyzeEnumDeclaration(SyntaxNodeAnalysisContext context)
        {
            var declaration = (EnumDeclarationSyntax)context.Node;
            // Identification is by fully qualified name: a same-named
            // enum outside the IR namespace is not the MLIR kind enum.
            if (declaration.Identifier.ValueText != "MlirInstructionKind"
                || context.SemanticModel.GetDeclaredSymbol(declaration, context.CancellationToken) is not INamedTypeSymbol symbol
                || !IsKindEnum(symbol))
                return;

            foreach (EnumMemberDeclarationSyntax member in declaration.Members)
            {
                string memberName = member.Identifier.ValueText;
                foreach (string word in PascalCaseWords(memberName))
                {
                    if (!ForbiddenKindWords.Contains(word))
                        continue;
                    context.ReportDiagnostic(Diagnostic.Create(
                        Rule,
                        member.GetLocation(),
                        $"MLIR kind name '{memberName}' uses the low-level vocabulary word '{word}'; MLIR kinds name source-program operations"));
                    break;
                }
            }
        }

        private static bool IsLlirType(INamedTypeSymbol type)
        {
            return type.Name.StartsWith("Llir", StringComparison.Ordinal)
                   && NamespaceOf(type) == IR_NAMESPACE;
        }

        private static bool IsKindEnum(INamedTypeSymbol? type)
        {
            return type != null
                   && NamespaceOf(type) == IR_NAMESPACE
                   && (type.Name == "MlirInstructionKind" || type.Name == "LlirInstructionKind");
        }

        /// <summary>
        /// Whether the node sits inside MLIR code: a type in the
        /// mid-level optimizer namespace, or a type whose name contains
        /// "Mlir" or "MidLevel" — and not inside the lowering boundary,
        /// the one place both vocabularies may meet.
        /// </summary>
        private static bool IsInMlirCode(SyntaxNodeAnalysisContext context, SyntaxNode node)
        {
            bool inMlir = false;
            for (SyntaxNode? current = node.Parent; current != null; current = current.Parent)
            {
                if (current is not BaseTypeDeclarationSyntax typeDeclaration)
                    continue;
                if (context.SemanticModel.GetDeclaredSymbol(typeDeclaration, context.CancellationToken)
                    is not INamedTypeSymbol type)
                    return false;

                string ns = NamespaceOf(type);
                if (type.Name.EndsWith("MidToLowLevelTransformer", StringComparison.Ordinal)
                    && ns.StartsWith(BACKEND_NAMESPACE_PREFIX, StringComparison.Ordinal))
                    return false;

                inMlir |= ns == MID_LEVEL_NAMESPACE
                          || ns.StartsWith(MID_LEVEL_NAMESPACE + ".", StringComparison.Ordinal)
                          || type.Name.Contains("Mlir")
                          || type.Name.Contains("MidLevel");
            }
            return inMlir;
        }

        private static string NamespaceOf(INamedTypeSymbol type)
        {
            return type.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        }

        /// <summary>
        /// Splits a PascalCase member name into words, so Subtract is
        /// one word (legal) while Sub, CarryBranch, and RegisterMove
        /// expose their forbidden words.
        /// </summary>
        internal static IEnumerable<string> PascalCaseWords(string name)
        {
            int start = 0;
            for (int i = 1; i < name.Length; i++)
            {
                if (!IsWordBoundary(name, i))
                    continue;
                yield return name.Substring(start, i - start);
                start = i;
            }
            yield return name.Substring(start);
        }

        private static bool IsWordBoundary(string name, int i)
        {
            return char.IsUpper(name[i])
                   && (!char.IsUpper(name[i - 1])
                       || (i + 1 < name.Length && char.IsLower(name[i + 1])));
        }
    }
}
