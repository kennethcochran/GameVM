using System;
using System.Collections.Generic;
using System.Linq;
using GameVM.Compiler.Pascal.Ast;
using GameVM.Compiler.Core.Enums;
using GameVM.Compiler.Core.Exceptions;
using GameVM.Compiler.Core.IR.Soa;
using GameVM.Compiler.Pascal.ANTLR;
using GameVM.Compiler.Core.IR.Buffers;
using Antlr4.Runtime;
using Antlr4.Runtime.Misc;
namespace GameVM.Compiler.Pascal.Transformers
{
    public class PascalToAstVisitor : PascalBaseVisitor<object>
    {
        private readonly AstBuilder _builder;
        private readonly StringPool _strings;
        private readonly List<(int Line, int Column)> _positions = new();

        /// <summary>
        /// Per-node source-position side table, parallel to the built AstTree's node
        /// indices (one line/column per node, added in node-allocation order). Consumed
        /// by the semantic-analysis pass so it can report where a violation occurs,
        /// without changing the fixed-size AstNode layout.
        /// </summary>
        public IReadOnlyList<(int Line, int Column)>? Positions => _positions.Count > 0 ? _positions : null;

        /// <summary>
        /// Adds a node to the tree and records a source position for it. The position is
        /// taken from the given ANTLR token's start location (line is 1-based, column is
        /// converted to 1-based). Must be called exactly once per node, in the same order
        /// as <see cref="AstBuilder.Add"/> so the positions list stays index-parallel.
        /// </summary>
        private int Add(byte kind, ushort flags, uint payload, IToken token, params int[] childIndices)
        {
            int idx = _builder.Add(kind, flags, payload, childIndices);
            _positions.Add((token?.Line ?? 0, (token?.Column ?? 0) + 1));
            return idx;
        }
        public PascalToAstVisitor()
        {
            _builder = new AstBuilder();
            _strings = new StringPool();
        }

        public PascalToAstVisitor(AstBuilder builder, StringPool strings)
        {
            _builder = builder ?? new AstBuilder();
            _strings = strings ?? new StringPool();
        }

        public PascalToAstVisitor(StringPool strings)
        {
            _builder = new AstBuilder();
            _strings = strings ?? new StringPool();
        }

        public StringPool StringPool => _strings;

        /// <summary>
        /// Interns an identifier under its canonical (lowercase) spelling.
        /// Pascal identifiers are case-insensitive, so a declaration site and
        /// a call site that spell the same name with different casing must
        /// intern the SAME pool offset — otherwise the call's label never
        /// resolves downstream and the backend falls back to JSR $F000.
        /// Only identifiers go through here; string literals keep their case.
        /// </summary>
        private uint InternIdentifier(string identifierText)
        {
            return _strings.Intern(identifierText.ToLowerInvariant());
        }

        public StringPool? ExternalPool { get; set; }
        public AstTree GetTree() => _builder.Build();



        public AstTree BuildTree() => _builder.Build();

        public AstTree BuildTree(uint minCapacity) => _builder.Build(minCapacity);

        public override object VisitProgram(PascalParser.ProgramContext context)
        {
            var block = context.block();
            if (block != null)
            {
                var blockResult = VisitBlock(block);
                if (blockResult is int bi)
                {
                    uint mainOffset = _strings.Intern("main");
            return Add((byte)PascalAstNodeKind.Program, 0, mainOffset, context.Start, 0, bi);
                }
            }
            return Add((byte)PascalAstNodeKind.Program, 0, 0, context.Start, 0, 0);
        }

        public override object VisitBlock(PascalParser.BlockContext context)
        {
            var childIndices = new List<int>();

            foreach (var cdp in context.constantDefinitionPart().Where(c => c != null))
            {
                foreach (var cd in cdp.constantDefinition())
                {
                    var cstResult = Visit(cd);
                    if (cstResult is int ci)
                        childIndices.Add(ci);
                    else if (cstResult is List<int> cis)
                        childIndices.AddRange(cis);
                }
            }

            // Type definitions precede variable declarations in the block
            // regardless of source order, so the semantic analyzer has every
            // declared type registered before it resolves a variable's type
            // name. Before this loop existed the type section was never
            // visited and a declared type name bound to nothing.
            foreach (var tdp in context.typeDefinitionPart().Where(t => t != null))
            {
                foreach (var td in tdp.typeDefinition().Where(d => d != null))
                {
                    if (VisitTypeDefinition(td) is int tidx)
                        childIndices.Add(tidx);
                }
            }

            foreach (var vdp in context.variableDeclarationPart().Where(v => v != null))
            {
                foreach (var vd in vdp.variableDeclaration().Where(d => d != null))
                {
                    var vdResult = VisitVariableDeclaration(vd);
                    if (vdResult is int idx)
                        childIndices.Add(idx);
                    else if (vdResult is List<int> indices)
                        childIndices.AddRange(indices);
                }
            }

            foreach (var pdp in context.procedureAndFunctionDeclarationPart().Where(p => p != null))
            {
                var decl = pdp.procedureOrFunctionDeclaration();
                if (decl == null)
                    continue;
                // Procedure and function declarations become
                // MethodDeclarations — payload = name pool offset,
                // children = one FunctionParameter per formal parameter
                // followed by the declaration's Block — with the function
                // name as the return target inside its body (see
                // PascalSemanticAnalyzer). Dropping a parameterized
                // declaration here (the old behavior) left its call sites
                // jumping to the reset entry.
                var proc = decl.procedureDeclaration();
                if (proc != null)
                {
                    var procResult = VisitProcedureDeclaration(proc);
                    if (procResult is int pidx)
                        childIndices.Add(pidx);
                    continue;
                }
                var func = decl.functionDeclaration();
                if (func == null)
                    continue;
                var funcResult = VisitFunctionDeclaration(func);
                if (funcResult is int fidx)
                    childIndices.Add(fidx);
            }

            if (context.compoundStatement() != null)
            {
                var csResult = VisitCompoundStatement(context.compoundStatement());
                if (csResult is int csi) childIndices.Add(csi);
            }

            return Add((byte)PascalAstNodeKind.Block, 0, 0, context.Start, childIndices.ToArray());
        }

        public override object VisitProcedureDeclaration(PascalParser.ProcedureDeclarationContext context)
        {
            // procedureDeclaration: PROCEDURE identifier
            // (formalParameterList)? SEMI block. Emit
            // MethodDeclaration(payload = name pool offset, children =
            // FunctionParameters then the declaration's Block) — the
            // shape PascalAstToHlirTransformer.ProcessFunction consumes
            // for a callable: the Block carries the body's own const/var
            // declarations plus its compound statement. No flags: a
            // procedure has no return value, so the analyzer must not
            // register its name as an assignable variable.
            uint nameOffset = InternIdentifier(context.identifier().GetText());
            var children = FormalParameters(context.formalParameterList(), context.identifier().GetText());
            var blockResult = VisitBlock(context.block());
            int blockIdx = blockResult is int b ? b : Add((byte)PascalAstNodeKind.Nop, 0, 0, context.block()?.Start ?? context.Start);
            children.Add(blockIdx);
            return Add((byte)PascalAstNodeKind.MethodDeclaration, 0, nameOffset, context.Start, children.ToArray());
        }

        public override object VisitFunctionDeclaration(PascalParser.FunctionDeclarationContext context)
        {
            // functionDeclaration: FUNCTION identifier (formalParameterList)?
            // COLON resultType SEMI block. Same MethodDeclaration shape as a
            // procedure — payload = name pool offset, children =
            // FunctionParameters then the declaration's Block — so the HLIR
            // transformer lowers it through the same ProcessFunction path
            // with an implicit Return. The declared result type rides as a
            // marked TypeDefinition leaf before the Block: the return
            // value lives in the function's own result slot, which the
            // caller reads after the call, and that slot is as wide as
            // the declared type — dropping the type let an Integer
            // result store its low byte into a one-byte array element
            // with no diagnostic. The node carries the Function
            // flag so the analyzer can tell it from a procedure: only a
            // function name is assignable inside its own body.
            uint nameOffset = InternIdentifier(context.identifier().GetText());
            var children = FormalParameters(context.formalParameterList(), context.identifier().GetText());
            string resultType = context.resultType().typeIdentifier().GetText().ToLowerInvariant();
            children.Add(Add((byte)PascalAstNodeKind.TypeDefinition,
                (ushort)PascalAstNodeMarkers.FunctionResult,
                _strings.Intern(resultType), context.resultType().Start));
            var blockResult = VisitBlock(context.block());
            int blockIdx = blockResult is int b ? b : Add((byte)PascalAstNodeKind.Nop, 0, 0, context.block()?.Start ?? context.Start);
            children.Add(blockIdx);
            return Add((byte)PascalAstNodeKind.MethodDeclaration, (ushort)PascalAstNodeMarkers.Function, nameOffset, context.Start, children.ToArray());
        }

        /// <summary>
        /// Lowers a formal parameter list to one FunctionParameter node per
        /// parameter, in declaration order: payload = the parameter name's
        /// pool offset, single child = a TypeDefinition carrying the type
        /// name — the same name/type pairing a VariableDeclaration uses, so
        /// the analyzer and transformer register parameters exactly like
        /// local variables. Value parameters only: a VAR (by-reference) or
        /// procedural parameter has no lowering yet, and silently treating
        /// it as a value parameter would miscompile every call, so it
        /// fails loudly here.
        /// </summary>
        private List<int> FormalParameters(PascalParser.FormalParameterListContext? parameterList, string callableName)
        {
            var parameters = new List<int>();
            if (parameterList == null)
                return parameters;

            foreach (var section in parameterList.formalParameterSection())
            {
                if (section.VAR() != null || section.FUNCTION() != null || section.PROCEDURE() != null)
                {
                    throw new GameVmException(
                        ErrorCode.UnhandledInstruction,
                        $"PascalToAstVisitor has no lowering for a VAR or procedural " +
                        $"parameter of '{callableName}'; only value parameters are supported, " +
                        "and treating a by-reference parameter as a value parameter would " +
                        "silently discard writes through it.",
                        ErrorSeverity.Error);
                }

                var group = section.parameterGroup();
                string typeText = group.typeIdentifier()?.GetText().ToLowerInvariant() ?? "integer";
                foreach (var id in group.identifierList().identifier())
                {
                    uint nameOffset = _strings.Intern(id.GetText());
                    int typeIdx = Add((byte)PascalAstNodeKind.TypeDefinition, 0, _strings.Intern(typeText), id.Start);
                    parameters.Add(Add((byte)PascalAstNodeKind.FunctionParameter, 0, nameOffset, id.Start, typeIdx));
                }
            }
            return parameters;
        }

        public override object VisitTypeDefinition(PascalParser.TypeDefinitionContext context)
        {
            // typeDefinition: identifier EQUAL (type_ | functionType |
            // procedureType). Emit TypeDefinition with an Identifier child
            // carrying the declared name (interned lowercase, like a
            // callable name, so the binding is case-canonical), followed by
            // the underlying type in the shape the semantic analyzer
            // resolves:
            //  - a simple alias carries a bare TypeDefinition leaf naming
            //    the underlying type — the same shape a variable
            //    declaration emits for its type reference
            //  - an enumerated type carries its members as Identifier
            //    children (interned as written, like an expression
            //    reference to the member)
            //  - a subrange carries its two bound constants
            //  - a sized string type resolves to the built-in 'string'.
            // A structured, pointer, function, or procedure type carries
            // no underlying name: the definition still registers the name
            // as a defined type, and lowering those shapes is a separate
            // slice. A bare TypeDefinition leaf (no children) remains a
            // type reference, and only a definition has children.
            var childIndices = new List<int>
            {
                Add((byte)PascalAstNodeKind.Identifier, 0,
                    InternIdentifier(context.identifier().GetText()), context.identifier().Start)
            };

            var simpleType = context.type_()?.simpleType();
            if (simpleType?.typeIdentifier() != null)
            {
                childIndices.Add(Add((byte)PascalAstNodeKind.TypeDefinition, 0,
                    _strings.Intern(simpleType.typeIdentifier().GetText().ToLowerInvariant()),
                    simpleType.typeIdentifier().Start));
            }
            else if (simpleType?.scalarType() != null)
            {
                foreach (var member in simpleType.scalarType().identifierList().identifier())
                {
                    childIndices.Add(Add((byte)PascalAstNodeKind.Identifier, 0,
                        _strings.Intern(member.GetText()), member.Start));
                }
            }
            else if (simpleType?.subrangeType() != null)
            {
                foreach (var bound in simpleType.subrangeType().constant())
                    childIndices.Add(VisitSubrangeBound(bound));
            }
            else if (simpleType?.stringtype() != null)
            {
                childIndices.Add(Add((byte)PascalAstNodeKind.TypeDefinition, 0,
                    _strings.Intern("string"), simpleType.stringtype().Start));
            }

            return Add((byte)PascalAstNodeKind.TypeDefinition, 0, 0, context.Start, childIndices.ToArray());
        }

        private int VisitSubrangeBound(PascalParser.ConstantContext context)
        {
            // An integer bound carries its value as the LiteralInt payload
            // (not a pool offset): the bound is part of the type, never an
            // expression the backend loads, and the analyzer reads the
            // LiteralInt kind to resolve the subrange to Integer. A signed
            // bound keeps its sign as a UnaryOp, the shape VisitCaseLabel
            // emits for a signed constant. A named bound is an Identifier
            // a character bound lowers through the constant visitor to a
            // LiteralString, so a character subrange does not resolve to
            // Integer.
            int boundIdx;
            var unsignedInteger = context.unsignedNumber()?.unsignedInteger();
            if (context.identifier() != null)
            {
                boundIdx = Add((byte)PascalAstNodeKind.Identifier, 0,
                    _strings.Intern(context.identifier().GetText()), context.identifier().Start);
            }
            else if (unsignedInteger != null && uint.TryParse(unsignedInteger.GetText(), out uint boundValue))
            {
                boundIdx = Add((byte)PascalAstNodeKind.LiteralInt, 0, boundValue, unsignedInteger.Start);
            }
            else if (Visit(context) is int visited)
            {
                boundIdx = visited;
            }
            else
            {
                boundIdx = Add((byte)PascalAstNodeKind.Nop, 0, 0, context.Start);
            }

            if (context.sign()?.MINUS() != null)
                return Add((byte)PascalAstNodeKind.UnaryOp, 0, (uint)'-', context.Start, boundIdx);

            return boundIdx;
        }

        public override object VisitVariableDeclaration(PascalParser.VariableDeclarationContext context)
        {
            var typeText = TypeReferenceText(context.type_());

            var indices = new List<int>();
            if (context.identifierList()?.identifier() != null)
            {
                foreach (var id in context.identifierList().identifier())
                {
                    string varName = id.GetText();
                    uint nameOffset = _strings.Intern(varName);

                    int nameIdx = Add((byte)PascalAstNodeKind.Identifier, 0, nameOffset, id.Start);
                    int typeIdx = Add((byte)PascalAstNodeKind.TypeDefinition, 0, _strings.Intern(typeText), context.type_()?.Start ?? context.Start);
                    indices.Add(Add((byte)PascalAstNodeKind.VariableDeclaration, 0, 0, context.Start, nameIdx, typeIdx));
                }
            }

            return indices.Count == 1 ? indices[0] : indices;
        }

        private static string TypeReferenceText(PascalParser.Type_Context? context)
        {
            if (context == null)
                return "integer";

            // A named type reference carries just the name, lowercased, so
            // the analyzer can resolve it against the type definitions.
            var typeIdentifier = context.simpleType()?.typeIdentifier();
            if (typeIdentifier != null)
                return typeIdentifier.GetText().ToLowerInvariant();

            // Any other type form (array, set, record, subrange, ...) is
            // not a name reference. Carry its source text as written,
            // whitespace included: GetText() strips whitespace and would
            // squash 'set of Integer' into the identifier-looking
            // 'setofinteger', which the analyzer would then report as an
            // undefined type name.
            return context.Start.InputStream
                .GetText(new Interval(context.Start.StartIndex, context.Stop.StopIndex))
                .ToLowerInvariant();
        }

        public override object VisitStatement(PascalParser.StatementContext context)
        {
            if (context.unlabelledStatement() != null)
            {
                var unlabelled = context.unlabelledStatement();
                if (unlabelled.simpleStatement()?.assignmentStatement() != null)
                    return VisitAssignmentStatement(unlabelled.simpleStatement().assignmentStatement());

                if (unlabelled.simpleStatement()?.procedureStatement() != null)
                    return VisitProcedureStatement(unlabelled.simpleStatement().procedureStatement());

                if (unlabelled.structuredStatement() != null)
                {
                    var structured = unlabelled.structuredStatement();
                    if (structured.compoundStatement() != null)
                        return VisitCompoundStatement(structured.compoundStatement());

                    if (structured.conditionalStatement() != null)
                    {
                        var conditional = structured.conditionalStatement();
                        if (conditional.ifStatement() != null)
                            return VisitIfStatement(conditional.ifStatement());
                        if (conditional.caseStatement() != null)
                            return VisitCaseStatement(conditional.caseStatement());
                    }

                    if (structured.repetetiveStatement() != null)
                    {
                        var repetitive = structured.repetetiveStatement();
                        if (repetitive.whileStatement() != null)
                            return VisitWhileStatement(repetitive.whileStatement());
                        if (repetitive.repeatStatement() != null)
                            return VisitRepeatStatement(repetitive.repeatStatement());
                        if (repetitive.forStatement() != null)
                            return VisitForStatement(repetitive.forStatement());
                    }
                }
            }

            return Add((byte)PascalAstNodeKind.Nop, 0, 0, context.Start);
        }

        public override object VisitAssignmentStatement(PascalParser.AssignmentStatementContext context)
        {
            int targetIdx = Visit(context.variable()) is int t ? t : Add((byte)PascalAstNodeKind.Identifier, 0, 0, context.variable()?.Start ?? context.Start);
            int valueIdx = Visit(context.expression()) is int v ? v : Add((byte)PascalAstNodeKind.Nop, 0, 0, context.expression()?.Start ?? context.Start);

            return Add((byte)PascalAstNodeKind.Assignment, 0, 0, context.Start, targetIdx, valueIdx);
        }

        public override object VisitProcedureStatement(PascalParser.ProcedureStatementContext context)
        {
            // A procedure call used as a statement. The MethodCall node
            // carries the callee name as its payload (StringPool offset) and
            // the argument expressions as children — the shape
            // PascalAstToHlirTransformer.ProcessMethodCall consumes. Before
            // this override existed, VisitStatement dropped every procedure
            // call into a Nop and the call vanished silently.
            uint nameOffset = InternIdentifier(context.identifier().GetText());
            var argIndices = new List<int>();
            var paramList = context.parameterList();
            if (paramList != null)
            {
                foreach (var ap in paramList.actualParameter())
                {
                    if (Visit(ap.expression()) is int ei)
                        argIndices.Add(ei);
                }
            }

            return Add((byte)PascalAstNodeKind.MethodCall, 0, nameOffset, context.Start, argIndices.ToArray());
        }

        public override object VisitIfStatement(PascalParser.IfStatementContext context)
        {
            int conditionIdx = Visit(context.expression()) is int c ? c : Add((byte)PascalAstNodeKind.Nop, 0, 0, context.expression()?.Start ?? context.Start);
            int thenIdx = Visit(context.statement(0)) is int t ? t : Add((byte)PascalAstNodeKind.Nop, 0, 0, context.statement(0)?.Start ?? context.Start);

            if (context.statement().Length > 1)
            {
                int elseIdx = Visit(context.statement(1)) is int e ? e : Add((byte)PascalAstNodeKind.Nop, 0, 0, context.statement(1)?.Start ?? context.Start);
                return Add((byte)PascalAstNodeKind.IfStatement, 0, 0, context.Start, conditionIdx, thenIdx, elseIdx);
            }

            return Add((byte)PascalAstNodeKind.IfStatement, 0, 0, context.Start, conditionIdx, thenIdx);
        }

        public override object VisitWhileStatement(PascalParser.WhileStatementContext context)
        {
            int conditionIdx = Visit(context.expression()) is int c ? c : Add((byte)PascalAstNodeKind.Nop, 0, 0, context.expression()?.Start ?? context.Start);
            int bodyIdx = Visit(context.statement()) is int b ? b : Add((byte)PascalAstNodeKind.Nop, 0, 0, context.statement()?.Start ?? context.Start);

            return Add((byte)PascalAstNodeKind.WhileStatement, 0, 0, context.Start, conditionIdx, bodyIdx);
        }

        public override object VisitCaseStatement(PascalParser.CaseStatementContext context)
        {
            // Case node children: [selector, CaseBranch, CaseBranch, ..., (else Block)].
            // Each CaseBranch carries its constant labels then its statement; the
            // else part (when present) is a Block of its statements.
            int selectorIdx = Visit(context.expression()) is int s ? s : Add((byte)PascalAstNodeKind.Nop, 0, 0, context.expression()?.Start ?? context.Start);

            var childIndices = new List<int> { selectorIdx };
            foreach (var element in context.caseListElement())
            {
                var branchIndices = new List<int>();
                foreach (var constant in element.constList().constant())
                    branchIndices.Add(VisitCaseLabel(constant));
                int armIdx = Visit(element.statement()) is int a ? a : Add((byte)PascalAstNodeKind.Nop, 0, 0, element.statement()?.Start ?? context.Start);
                branchIndices.Add(armIdx);
                childIndices.Add(Add((byte)PascalAstNodeKind.CaseBranch, 0, 0, element.Start, branchIndices.ToArray()));
            }

            var elseStatements = context.statements();
            if (elseStatements != null)
            {
                var elseIndices = new List<int>();
                foreach (var stmt in elseStatements.statement().Where(s => s != null))
                {
                    if (Visit(stmt) is int si) elseIndices.Add(si);
                }
                childIndices.Add(Add((byte)PascalAstNodeKind.Block, 0, 0, elseStatements.Start, elseIndices.ToArray()));
            }

            return Add((byte)PascalAstNodeKind.Case, 0, 0, context.Start, childIndices.ToArray());
        }

        private int VisitCaseLabel(PascalParser.ConstantContext context)
        {
            // A label constant lowers to the same node the expression visitor
            // would produce for it: an unsigned number becomes a LiteralInt,
            // a string or chr() a LiteralString. Two forms need handling the
            // generic constant visit cannot supply: a named constant becomes
            // an Identifier node (the base visitor has no VisitIdentifier
            // override, so the name would vanish), and a signed constant
            // keeps its sign as a UnaryOp, the shape the expression visitor
            // emits for unary minus.
            int innerIdx;
            if (context.identifier() != null)
            {
                // Intern the name as written, exactly as
                // VisitConstantDefinition interns the declaration and
                // VisitVariable interns an expression reference: the
                // label's pool offset must equal the declaration's, or
                // the label can never resolve to the constant (the
                // lowercasing InternIdentifier is for procedure names,
                // whose declaration and call sites both use it).
                innerIdx = Add((byte)PascalAstNodeKind.Identifier, 0, _strings.Intern(context.identifier().GetText()), context.identifier().Start);
            }
            else if (Visit(context) is int visited)
            {
                innerIdx = visited;
            }
            else
            {
                innerIdx = Add((byte)PascalAstNodeKind.Nop, 0, 0, context.Start);
            }

            if (context.sign()?.MINUS() != null)
                return Add((byte)PascalAstNodeKind.UnaryOp, 0, (uint)'-', context.Start, innerIdx);

            return innerIdx;
        }

        public override object VisitForStatement(PascalParser.ForStatementContext context)
        {
            string varName = context.identifier().GetText();
            uint varNameOffset = _strings.Intern(varName);

            var forList = context.forList();
            int initialValueIdx = Visit(forList.initialValue().expression()) is int ivi ? ivi : Add((byte)PascalAstNodeKind.Nop, 0, 0, forList.initialValue()?.Start ?? context.Start);
            int finalValueIdx = Visit(forList.finalValue().expression()) is int fvi ? fvi : Add((byte)PascalAstNodeKind.Nop, 0, 0, forList.finalValue()?.Start ?? context.Start);

            uint direction = forList.TO() != null ? 0u : 1u;
            int varNameIdx = Add((byte)PascalAstNodeKind.Identifier, 0, varNameOffset, context.identifier().Start);
            int statementIdx = Visit(context.statement()) is int si ? si : Add((byte)PascalAstNodeKind.Nop, 0, 0, context.statement()?.Start ?? context.Start);

            return Add((byte)PascalAstNodeKind.ForStatement, 0, direction, context.Start, varNameIdx, initialValueIdx, finalValueIdx, statementIdx);
        }

        public override object VisitRepeatStatement(PascalParser.RepeatStatementContext context)
        {
            var statementsContext = context.statements();
            var statementIndices = new List<int>();
            if (statementsContext != null)
            {
                foreach (var stmt in statementsContext.statement().Where(s => s != null))
                {
                    var stmtResult = Visit(stmt);
                    if (stmtResult is int si) statementIndices.Add(si);
                }
            }

            int bodyIdx = statementIndices.Count == 0
                ? Add((byte)PascalAstNodeKind.Nop, 0, 0, context.Start)
                : Add((byte)PascalAstNodeKind.Block, 0, 0, context.Start, statementIndices.ToArray());
            int conditionIdx = Visit(context.expression()) is int c ? c : Add((byte)PascalAstNodeKind.Nop, 0, 0, context.expression()?.Start ?? context.Start);

            return Add((byte)PascalAstNodeKind.Repeat, 0, 0, context.Start, bodyIdx, conditionIdx);
        }

        public override object VisitCompoundStatement(PascalParser.CompoundStatementContext context)
        {
            var statementsContext = context.statements();
            var statementIndices = new List<int>();

            if (statementsContext != null)
            {
                foreach (var stmt in statementsContext.statement().Where(s => s != null))
                {
                    var stmtResult = Visit(stmt);
                    if (stmtResult is int si) statementIndices.Add(si);
                }
            }

            return Add((byte)PascalAstNodeKind.Block, 0, 0, context.Start, statementIndices.ToArray());
        }

        public override object VisitExpression(PascalParser.ExpressionContext context)
        {
            if (context.simpleExpression() != null)
            {
                var left = VisitSimpleExpression(context.simpleExpression());
                if (context.expression() != null && context.relationaloperator() != null)
                {
                    char op = context.relationaloperator().GetText() switch
                    {
                        "=" => '=',
                        "<>" => '!',
                        "<" => '<',
                        ">" => '>',
                        "<=" => 'L',
                        ">=" => 'G',
                        _ => '?'
                    };
                    var right = VisitExpression(context.expression());
                    int leftIdx = left is int l ? l : Add((byte)PascalAstNodeKind.Nop, 0, 0, context.simpleExpression()?.Start ?? context.Start);
                    int rightIdx = right is int r ? r : Add((byte)PascalAstNodeKind.Nop, 0, 0, context.expression()?.Start ?? context.Start);
                    int opIdx = Add((byte)PascalAstNodeKind.BinaryOp, 0, (uint)op, context.relationaloperator()?.Start ?? context.Start);
                    return Add((byte)PascalAstNodeKind.BinaryOp, 0, 0, context.Start, leftIdx, rightIdx, opIdx);
                }
                return left;
            }
            return _builder.Add((byte)PascalAstNodeKind.Nop, 0, 0);
        }

        public override object VisitSimpleExpression(PascalParser.SimpleExpressionContext context)
        {
            var left = VisitTerm(context.term());

            if (context.simpleExpression() != null && context.additiveoperator() != null)
            {
                var right = VisitSimpleExpression(context.simpleExpression());
                char op = context.additiveoperator().GetText().ToUpperInvariant() switch
                {
                    "+" => '+',
                    "-" => '-',
                    "OR" => '|',
                    _ => '+'
                };
                int leftIdx = left is int l ? l : Add((byte)PascalAstNodeKind.Nop, 0, 0, context.term()?.Start ?? context.Start);
                int rightIdx = right is int r ? r : Add((byte)PascalAstNodeKind.Nop, 0, 0, context.simpleExpression()?.Start ?? context.Start);
                return Add((byte)PascalAstNodeKind.BinaryOp, 0, (uint)op, context.additiveoperator()?.Start ?? context.Start, leftIdx, rightIdx);
            }
            return left;
        }

        public override object VisitTerm(PascalParser.TermContext context)
        {
            var left = VisitSignedFactor(context.signedFactor());

            if (context.term() != null && context.multiplicativeoperator() != null)
            {
                var right = VisitTerm(context.term());
                char op = context.multiplicativeoperator().GetText().ToUpperInvariant() switch
                {
                    "*" => '*',
                    "/" => '/',
                    "DIV" => '/',
                    "MOD" => '%',
                    "AND" => '&',
                    _ => '*'
                };
                int leftIdx = left is int l ? l : Add((byte)PascalAstNodeKind.Nop, 0, 0, context.signedFactor()?.Start ?? context.Start);
                int rightIdx = right is int r ? r : Add((byte)PascalAstNodeKind.Nop, 0, 0, context.term()?.Start ?? context.Start);
                return Add((byte)PascalAstNodeKind.BinaryOp, 0, (uint)op, context.multiplicativeoperator()?.Start ?? context.Start, leftIdx, rightIdx);
            }
            return left;
        }

        public override object VisitSignedFactor(PascalParser.SignedFactorContext context)
        {
            var factor = VisitFactor(context.factor());
            if (context.MINUS() != null)
            {
                // Unary minus: single visit of the factor, wrapped in a UnaryOp node
                // (payload = '-' op char). The HLIR transformer folds literal
                // operands and lowers the rest through MLIR -> LLIR -> 6502.
                int factorIdx = factor is int o ? o : Add((byte)PascalAstNodeKind.Nop, 0, 0, context.factor()?.Start ?? context.Start);
                return Add((byte)PascalAstNodeKind.UnaryOp, 0, (uint)'-', context.factor()?.Start ?? context.Start, factorIdx);
            }
            return factor;
        }

        public override object VisitFactor(PascalParser.FactorContext context)
        {
            if (context.unsignedConstant() != null)
                return VisitUnsignedConstant(context.unsignedConstant());
            if (context.variable() != null)
                return VisitVariable(context.variable());
            if (context.functionDesignator() != null)
            {
                // A function call used as an expression. The MethodCall node
                // carries the callee name as its payload and the argument
                // expressions as children — the shape
                // PascalAstToHlirTransformer.ProcessMethodCall consumes, and
                // the same shape a statement call already uses. Before this
                // fix the name rode in a child Identifier and the arguments
                // in a Block, so the middle end read an empty name and
                // treated the callee's name as an extra argument while the
                // real argument vanished.
                var fd = context.functionDesignator();
                uint nameOffset = InternIdentifier(fd.identifier().GetText());
                var paramList = fd.parameterList();
                var argIndices = new List<int>();
                if (paramList != null)
                {
                    foreach (var ap in paramList.actualParameter())
                    {
                        var exprResult = Visit(ap.expression());
                        if (exprResult is int ei) argIndices.Add(ei);
                    }
                }
                return Add((byte)PascalAstNodeKind.MethodCall, 0, nameOffset, fd.Start, argIndices.ToArray());
            }
            if (context.LPAREN() != null && context.expression() != null)
                return VisitExpression(context.expression());
            if (context.NOT() != null && context.factor() != null)
            {
                // `not` is a unary op: single visit of the factor, wrapped in
                // a UnaryOp node (payload = '!' op char), the same shape as
                // unary minus. Emitting it as a BinaryOp left a single-child
                // node the middle end rejects, so the whole enclosing
                // statement was silently dropped.
                int operandIdx = VisitFactor(context.factor()) is int o ? o : Add((byte)PascalAstNodeKind.Nop, 0, 0, context.factor()?.Start ?? context.Start);
                return Add((byte)PascalAstNodeKind.UnaryOp, 0, (uint)'!', context.NOT().Symbol, operandIdx);
            }
            if (context.bool_() != null)
                return VisitBool_(context.bool_());
            return Add((byte)PascalAstNodeKind.Nop, 0, 0, context.Start);
        }

        public override object VisitConstantDefinition(PascalParser.ConstantDefinitionContext context)
        {
            // constantDefinition: identifier EQUAL constant
            // Emit ConstantDefinition(name=Identifier, value=literal) so the HLIR
            // transformer can register the name and inline the value.
            // A value naming an earlier constant (const B = A;) emits an
            // Identifier for that name, interned as written exactly as
            // the declaration interns it, with a minus sign kept as a
            // UnaryOp — the shape VisitCaseLabel emits for a named
            // label. The generic constant visit has no VisitIdentifier
            // override, so the name would vanish into a Nop and the
            // analyzer could never record B's kind, leaving a subrange
            // bound naming B unclassified.
            string name = context.identifier().GetText();
            int nameIdx = Add((byte)PascalAstNodeKind.Identifier, 0, _strings.Intern(name), context.identifier().Start);
            var constant = context.constant();
            int valueIdx;
            if (constant.identifier() != null)
            {
                valueIdx = Add((byte)PascalAstNodeKind.Identifier, 0,
                    _strings.Intern(constant.identifier().GetText()), constant.identifier().Start);
                if (constant.sign()?.MINUS() != null)
                    valueIdx = Add((byte)PascalAstNodeKind.UnaryOp, 0, (uint)'-', constant.Start, valueIdx);
            }
            else
            {
                valueIdx = Visit(constant) is int v ? v : Add((byte)PascalAstNodeKind.Nop, 0, 0, constant.Start);
            }
            return Add((byte)PascalAstNodeKind.ConstantDefinition, 0, 0, context.Start, nameIdx, valueIdx);
        }


        public override object VisitUnsignedInteger(PascalParser.UnsignedIntegerContext context)
        {
            uint offset = _strings.Intern(context.GetText());
            return Add((byte)PascalAstNodeKind.LiteralInt, 0, offset, context.Start);
        }

        public override object VisitUnsignedReal(PascalParser.UnsignedRealContext context)
        {
            uint offset = _strings.Intern(context.GetText());
            return Add((byte)PascalAstNodeKind.LiteralInt, 0, offset, context.Start);
        }

        public override object VisitString(PascalParser.StringContext context)
        {
            string text = context.GetText();
            if (text.Length >= 2 && text.StartsWith('\'') && text.EndsWith('\''))
                text = text.Substring(1, text.Length - 2);

            uint offset = _strings.Intern(text);
            return Add((byte)PascalAstNodeKind.LiteralString, 0, offset, context.Start);
        }

        public override object VisitBool_(PascalParser.Bool_Context context)
        {
            bool value = context.GetText().ToLower() == "true";
            return Add((byte)PascalAstNodeKind.LiteralBool, 0, value ? 1u : 0u, context.Start);
        }

        public override object VisitConstantChr(PascalParser.ConstantChrContext context)
        {
            int val = 32;
            if (context.unsignedInteger() != null && int.TryParse(context.unsignedInteger().GetText(), out int parsed))
                val = parsed;

            char ch = (char)val;
            uint offset = _strings.Intern(ch.ToString());
            return Add((byte)PascalAstNodeKind.LiteralString, 0, offset, context.Start);
        }

        public override object VisitVariable(PascalParser.VariableContext context)
        {
            // A field access, pointer dereference, or address-of has no
            // lowering yet: dropping the selector and treating the base
            // name as the whole variable would silently read or write
            // the wrong storage, so it fails loudly here.
            if (context.DOT().Length > 0 || context.POINTER().Length > 0 || context.AT() != null)
            {
                throw new GameVmException(
                    ErrorCode.UnhandledInstruction,
                    $"PascalToAstVisitor has no lowering for the variable '{context.GetText()}': " +
                    "field access, pointer dereference, and address-of are not supported, " +
                    "and treating the base name as the whole variable would silently " +
                    "access the wrong storage.",
                    ErrorSeverity.Error);
            }

            string varName = context.identifier(0)?.GetText() ?? string.Empty;
            if (string.IsNullOrEmpty(varName))
                return Add((byte)PascalAstNodeKind.Nop, 0, 0, context.Start);

            uint nameOffset = _strings.Intern(varName);
            int nameIdx = Add((byte)PascalAstNodeKind.Identifier, 0, nameOffset, context.Start);

            var expressions = context.expression();
            if (expressions != null && expressions.Length > 0)
            {
                // Every index contributes, in source order: a[i, j] and
                // a[i][j] both carry two index expressions. Visiting
                // only the first would silently address the wrong
                // element of a multi-dimensional array.
                var children = new List<int> { nameIdx };
                foreach (var expression in expressions)
                {
                    var exprResult = Visit(expression);
                    children.Add(exprResult is int ei
                        ? ei
                        : Add((byte)PascalAstNodeKind.Nop, 0, 0, expression.Start));
                }
                return Add((byte)PascalAstNodeKind.IndexedAccess, 0, 0, context.Start, children.ToArray());
            }

            return nameIdx;
        }


    }
}