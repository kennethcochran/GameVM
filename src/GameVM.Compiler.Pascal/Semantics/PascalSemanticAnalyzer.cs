using System;
using System.Collections.Generic;
using GameVM.Compiler.Core.Interfaces;
using GameVM.Compiler.Core.IR.Buffers;
using GameVM.Compiler.Pascal.Ast;

namespace GameVM.Compiler.Pascal.Semantics
{
    /// <summary>
    /// Dedicated semantic-analysis pass over the Pascal <see cref="AstTree"/>.
    ///
    /// Runs after the AST is built (by <c>PascalToAstVisitor</c>) and before the
    /// AST -&gt; HLIR lowering. It enforces Pascal semantic rules and records every
    /// violation in a single pass as a <see cref="SemanticError"/> with the source
    /// position of the offending node (line/column from the per-node source-position
    /// side table populated by the visitor). The pass never mutates the tree.
    ///
    /// The three rules mirror exactly the checks that previously ran inside
    /// <c>PascalAstToHlirTransformer</c> (scope guard: move, do not add), plus
    /// the undeclared-procedure rule that closes the silent JSR $F000 hazard:
    ///  - an assignment target / expression identifier that is neither a declared
    ///    variable nor a known constant is "undefined";
    ///  - a string or boolean literal cannot be assigned to an Integer variable;
    ///  - a procedure call naming neither a declared procedure nor a built-in
    ///    output procedure (write/writeln) is "undefined".
    /// Message text is unchanged so existing grep-based tests keep passing.
    /// </summary>
    public sealed class PascalSemanticAnalyzer
    {
        private readonly StringPool _pool;
        private readonly HashSet<uint> _declaredVariables = new();
        private readonly Dictionary<uint, string> _declaredTypes = new();
        private readonly HashSet<uint> _constants = new();
        private readonly HashSet<uint> _declaredProcedures = new();
        /// <summary>Callables whose bodies are currently being walked,
        /// innermost last. A call naming one of them is recursion: with
        /// static parameter and result slots a recursive call overwrites
        /// its caller's parameters, so it must be a loud diagnostic
        /// (PAS0005), never a silent miscompile.</summary>
        private readonly List<uint> _enclosingCallables = new();
        /// <summary>Declared variables indexed by name, case-insensitively:
        /// each entry maps a declared variable's name to its canonical pool
        /// offset (the offset the declaration interned). The index is the
        /// single case-insensitive lookup — it replaces scanning
        /// <see cref="_declaredVariables"/> and resolving every candidate —
        /// and it returns the declaration's offset so type checks look
        /// <see cref="_declaredTypes"/> up under the right key. Kept in step
        /// with <see cref="_declaredVariables"/> at every mutation
        /// (Analyze's reset, RegisterDeclaration, ProcessMethodDeclaration's
        /// snapshot/restore).</summary>
        private readonly Dictionary<string, uint> _declaredVariableByName = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<SemanticError> _errors = new();
        private IReadOnlyList<(int Line, int Column)> _positions = null!;
        private const string ErrorCodeUndefinedVariable = "PAS0001";
        private const string ErrorCodeTypeMismatch = "PAS0002";
        private const string ErrorCodeUndefinedProcedure = "PAS0003";
        private const string ErrorCodeRecursiveCall = "PAS0005";

        public PascalSemanticAnalyzer(StringPool stringPool)
        {
            _pool = stringPool ?? throw new ArgumentNullException(nameof(stringPool));
        }

        /// <summary>
        /// Analyzes an <see cref="AstTree"/>, returning every semantic violation found.
        /// <paramref name="positions"/> is the visitor's per-node source-position side
        /// table (node index -&gt; line/column), used to attach line/column to errors.
        /// </summary>
        public IReadOnlyList<SemanticError> Analyze(AstTree astTree, IReadOnlyList<(int Line, int Column)> positions)
        {
            _declaredVariables.Clear();
            _declaredTypes.Clear();
            _constants.Clear();
            _declaredProcedures.Clear();
            _enclosingCallables.Clear();
            _declaredVariableByName.Clear();
            _errors.Clear();
            _positions = positions ?? throw new ArgumentNullException(nameof(positions));

            if (astTree.Count == 0)
                return _errors;

            int programIdx = FindProgramRoot(astTree);
            if (programIdx < 0)
                return _errors;

            var programChildren = astTree.Children(programIdx);
            if (programChildren.Length == 0)
                return _errors;

            // Mirror the transformer's ProcessFunction: the last Program child is the
            // body block. Declarations are registered inline by the statement walk,
            // matching the transformer's traversal order.
            int bodyIdx = programChildren[programChildren.Length - 1];
            ProcessStatement(astTree, bodyIdx);

            return _errors;
        }

        private static int FindProgramRoot(AstTree astTree)
        {
            for (int i = 0; i < astTree.Count; i++)
            {
                if ((PascalAstNodeKind)astTree.GetKind(i) == PascalAstNodeKind.Program)
                    return i;
            }
            return -1;
        }

        private void ProcessStatement(AstTree astTree, int stmtIdx)
        {
            if (stmtIdx < 0 || stmtIdx >= astTree.Count)
                return;

            var kind = (PascalAstNodeKind)astTree.GetKind(stmtIdx);
            switch (kind)
            {
                case PascalAstNodeKind.VariableDeclaration:
                    RegisterDeclaration(astTree, stmtIdx);
                    break;
                case PascalAstNodeKind.ConstantDefinition:
                    RegisterConstant(astTree, stmtIdx);
                    break;
                case PascalAstNodeKind.Assignment:
                    ProcessAssignment(astTree, stmtIdx);
                    break;
                case PascalAstNodeKind.IfStatement:
                    ProcessIfStatement(astTree, stmtIdx);
                    break;
                case PascalAstNodeKind.WhileStatement:
                    ProcessWhileStatement(astTree, stmtIdx);
                    break;
                case PascalAstNodeKind.Repeat:
                    ProcessRepeatStatement(astTree, stmtIdx);
                    break;
                case PascalAstNodeKind.Case:
                    ProcessCaseStatement(astTree, stmtIdx);
                    break;
                case PascalAstNodeKind.ForStatement:
                    ProcessForStatement(astTree, stmtIdx);
                    break;
                case PascalAstNodeKind.MethodDeclaration:
                    ProcessMethodDeclaration(astTree, stmtIdx);
                    break;
                case PascalAstNodeKind.MethodCall:
                    ProcessMethodCall(astTree, stmtIdx);
                    break;
                case PascalAstNodeKind.ReturnStatement:
                    ProcessReturnStatement(astTree, stmtIdx);
                    break;
                case PascalAstNodeKind.Block:
                    ProcessBlock(astTree, stmtIdx);
                    break;
                default:
                    // Structural artifacts (Program/Block children) — not user statements.
                    break;
            }
        }

        private void ProcessMethodDeclaration(AstTree astTree, int stmtIdx)
        {
            // The declaration makes the procedure callable from the enclosing
            // scope: register its name — the node payload is the
            // lowercased name's pool offset — before walking the body. A
            // call to it from inside its own body is recursion and is
            // reported (PAS0005), not accepted.
            _declaredProcedures.Add(astTree[stmtIdx].Payload);

            // Declarations inside a callable are scoped to it: a
            // procedure-local constant or variable must not become visible
            // to the enclosing body after the declaration is walked, or the
            // undefined-variable check silently accepts out-of-scope uses.
            // The same holds for procedures nested inside this one.
            var savedVariables = new HashSet<uint>(_declaredVariables);
            var savedTypes = new Dictionary<uint, string>(_declaredTypes);
            var savedConstants = new HashSet<uint>(_constants);
            var savedProcedures = new HashSet<uint>(_declaredProcedures);
            var savedNames = new Dictionary<string, uint>(_declaredVariableByName, StringComparer.OrdinalIgnoreCase);

            // Only a function name is assignable inside its own body: for a
            // function, `Name := value` sets the return value, so the name
            // is in scope as a variable while the body is walked. A
            // procedure has no return value, so its name stays
            // non-assignable (PAS0001); the visitor marks function
            // declarations with the Function flag on the MethodDeclaration
            // node, and the program entry's MethodDeclaration ("main")
            // carries no flag either. The name is added after the snapshot,
            // so the restore below removes it — the name is not a variable
            // in the enclosing body.
            if ((astTree[stmtIdx].Flags & (ushort)PascalAstNodeMarkers.Function) != 0)
            {
                uint callableOffset = astTree[stmtIdx].Payload;
                _declaredVariables.Add(callableOffset);
                string callableName = _pool.Resolve(callableOffset);
                if (!string.IsNullOrEmpty(callableName))
                    _declaredVariableByName[callableName] = callableOffset;
                // The result variable carries no type: the visitor does not
                // record the function's return type, so an enclosing
                // variable of the same (lowercased) name must not lend the
                // result its type — otherwise assigning a value of the
                // function's own return type reports a mismatch that is
                // not one. The snapshot restore below puts the enclosing
                // entry back.
                _declaredTypes.Remove(callableOffset);
            }

            var mChildren = astTree.Children(stmtIdx);
            for (int i = 0; i < mChildren.Length - 1; i++)
            {
                RegisterChildDeclaration(astTree, mChildren[i]);
            }
            _enclosingCallables.Add(astTree[stmtIdx].Payload);
            try
            {
                if (mChildren.Length > 0)
                    ProcessStatement(astTree, mChildren[mChildren.Length - 1]);
            }
            finally
            {
                _enclosingCallables.RemoveAt(_enclosingCallables.Count - 1);
            }

            _declaredVariables.Clear();
            _declaredVariables.UnionWith(savedVariables);
            _declaredTypes.Clear();
            foreach (var pair in savedTypes)
                _declaredTypes[pair.Key] = pair.Value;
            _constants.Clear();
            _constants.UnionWith(savedConstants);
            _declaredProcedures.Clear();
            _declaredProcedures.UnionWith(savedProcedures);
            _declaredVariableByName.Clear();
            foreach (var pair in savedNames)
                _declaredVariableByName[pair.Key] = pair.Value;
        }

        /// <summary>Reports a call to a procedure that was never declared.
        /// The callee name rides in the node payload (lowercased by the
        /// visitor, so the message reads 'bump' for a <c>Bump;</c> call).
        /// Built-in output procedures (write/writeln) lower to a dedicated
        /// Output node, not a call, so they are always defined and exempt.
        /// Argument expressions are still walked: they may reference
        /// undefined variables of their own.</summary>
        private void ProcessMethodCall(AstTree astTree, int stmtIdx)
        {
            var node = astTree[stmtIdx];
            uint calleeOffset = node.Payload;
            string callee = _pool.Resolve(calleeOffset);
            if (string.IsNullOrEmpty(callee))
                return;

            bool isBuiltInOutput = string.Equals(callee, "write", StringComparison.OrdinalIgnoreCase) ||
                                   string.Equals(callee, "writeln", StringComparison.OrdinalIgnoreCase);
            if (!isBuiltInOutput && _enclosingCallables.Contains(calleeOffset))
            {
                Report(stmtIdx,
                    $"Recursive call to '{callee}' is not supported: parameters and the " +
                    "function result live in static slots, so a recursive call would " +
                    "overwrite its caller's values. Rewrite the recursion as a loop.",
                    ErrorCodeRecursiveCall);
            }
            else if (!isBuiltInOutput && !_declaredProcedures.Contains(calleeOffset))
            {
                Report(stmtIdx, $"Undefined procedure '{callee}'", ErrorCodeUndefinedProcedure);
            }

            foreach (int childIdx in astTree.Children(stmtIdx))
                ProcessExpression(astTree, childIdx);
        }

        private void RegisterChildDeclaration(AstTree astTree, int childIdx)
        {
            PascalAstNodeKind childKind = (PascalAstNodeKind)astTree.GetKind(childIdx);
            if (childKind == PascalAstNodeKind.VariableDeclaration)
                RegisterDeclaration(astTree, childIdx);
            else if (childKind == PascalAstNodeKind.FunctionParameter)
                RegisterParameter(astTree, childIdx);
            else if (childKind == PascalAstNodeKind.ConstantDefinition)
                RegisterConstant(astTree, childIdx);
        }

        /// <summary>Registers a formal parameter as a variable in the
        /// callable's scope: the FunctionParameter payload is the name's
        /// pool offset and its single child is the type, so the body can
        /// read (and assign) the parameter like a local.</summary>
        private void RegisterParameter(AstTree astTree, int paramIdx)
        {
            uint nameOffset = astTree[paramIdx].Payload;
            _declaredVariables.Add(nameOffset);
            string name = _pool.Resolve(nameOffset);
            if (!string.IsNullOrEmpty(name))
                _declaredVariableByName[name] = nameOffset;

            var children = astTree.Children(paramIdx);
            if (children.Length > 0)
            {
                string typeName = _pool.Resolve(astTree[children[0]].Payload);
                if (!string.IsNullOrEmpty(typeName))
                    _declaredTypes[nameOffset] = typeName;
            }
        }

        private void ProcessBlock(AstTree astTree, int blockIdx)
        {
            foreach (int childIdx in astTree.Children(blockIdx))
                ProcessStatement(astTree, childIdx);
        }

        /// <summary>Registers a variable declaration's name and type, mirroring the
        /// transformer's ProcessVariableDeclaration.</summary>
        private void RegisterDeclaration(AstTree astTree, int declIdx)
        {
            var children = astTree.Children(declIdx);
            if (children.Length < 1)
                return;

            uint nameOffset = astTree[children[0]].Payload;
            _declaredVariables.Add(nameOffset);
            string name = _pool.Resolve(nameOffset);
            if (!string.IsNullOrEmpty(name))
                _declaredVariableByName[name] = nameOffset;

            if (children.Length > 1)
            {
                uint typeOffset = astTree[children[1]].Payload;
                string typeName = _pool.Resolve(typeOffset);
                if (!string.IsNullOrEmpty(typeName))
                    _declaredTypes[nameOffset] = typeName;
            }
        }

        /// <summary>Registers a named constant as a known (non-undefined) identifier,
        /// mirroring the transformer's RegisterConstant (int/bool literals only).</summary>
        private void RegisterConstant(AstTree astTree, int constIdx)
        {
            var children = astTree.Children(constIdx);
            if (children.Length < 2)
                return;

            int nameIdx = children[0];
            var nameNode = astTree[nameIdx];
            if (nameNode.Kind != (byte)PascalAstNodeKind.Identifier)
                return;

            int valueIdx = children[1];
            var valueKind = (PascalAstNodeKind)astTree[valueIdx].Kind;
            if (valueKind == PascalAstNodeKind.LiteralInt || valueKind == PascalAstNodeKind.LiteralBool || valueKind == PascalAstNodeKind.LiteralString)
                _constants.Add(nameNode.Payload);
        }

        /// <summary>Resolves an identifier to its declaration,
        /// case-insensitively, returning the declaration's own pool offset.
        /// Pascal identifiers are case-insensitive, but the string pool is
        /// not: a name interned in one case ("Seven") and the same name
        /// interned in another ("seven") are different offsets. The name
        /// index is consulted first: it always holds the current (innermost)
        /// declaration of a name, so a shadowing local wins over an outer
        /// declaration of the same name in a different case — an
        /// exact-offset shortcut first would return the outer declaration
        /// instead, and the type check would read the outer's type. The
        /// exact-offset check remains as a fallback for a declaration the
        /// index does not hold.</summary>
        private bool TryResolveDeclaredVariable(uint offset, out uint declaredOffset)
        {
            string name = _pool.Resolve(offset);
            if (!string.IsNullOrEmpty(name) && _declaredVariableByName.TryGetValue(name, out declaredOffset))
                return true;
            if (_declaredVariables.Contains(offset))
            {
                declaredOffset = offset;
                return true;
            }
            declaredOffset = 0;
            return false;
        }

        private void ProcessAssignment(AstTree astTree, int stmtIdx)
        {
            var children = astTree.Children(stmtIdx);
            if (children.Length < 2)
                return;

            int targetIdx = children[0];
            int valueIdx = children[1];
            var targetNode = astTree[targetIdx];

            // Resolve the target once and reuse the result: the undefined
            // check, the type check, and the walk-skip below all need the
            // same answer.
            bool targetDeclared = false;
            if (targetNode.Kind == (byte)PascalAstNodeKind.Identifier)
            {
                uint targetOffset = targetNode.Payload;
                targetDeclared = TryResolveDeclaredVariable(targetOffset, out uint declaredOffset);
                if (!targetDeclared)
                {
                    Report(targetIdx, $"Undefined variable '{_pool.Resolve(targetOffset)}'", ErrorCodeUndefinedVariable);
                }
                else
                {
                    ReportIntegerLiteralTypeMismatch(astTree, valueIdx, declaredOffset);
                }
            }

            // Never abort early — walk both children (skip target only when
            // it was an undefined Identifier, to avoid double-reporting).
            bool targetWasUndefined = targetNode.Kind == (byte)PascalAstNodeKind.Identifier && !targetDeclared;
            if (!targetWasUndefined)
                ProcessExpression(astTree, targetIdx);
            ProcessExpression(astTree, valueIdx);
        }

        /// <summary>Reports a type mismatch when an Integer variable is assigned
        /// a string or boolean literal. A boolean literal's payload is the value
        /// itself (1/0), so it maps back to 'true'/'false' instead of resolving
        /// as a string-pool offset.</summary>
        private void ReportIntegerLiteralTypeMismatch(AstTree astTree, int valueIdx, uint targetOffset)
        {
            if (!_declaredTypes.TryGetValue(targetOffset, out string? targetType) ||
                !string.Equals(targetType, "integer", StringComparison.OrdinalIgnoreCase))
                return;

            var valueKind = (PascalAstNodeKind)astTree[valueIdx].Kind;
            if (valueKind != PascalAstNodeKind.LiteralString && valueKind != PascalAstNodeKind.LiteralBool)
                return;

            string valueText;
            if (valueKind == PascalAstNodeKind.LiteralBool)
                valueText = astTree[valueIdx].Payload != 0 ? "true" : "false";
            else
                valueText = _pool.Resolve(astTree[valueIdx].Payload);
            Report(valueIdx, $"Type mismatch: cannot assign '{valueText}' to Integer variable '{_pool.Resolve(targetOffset)}'", ErrorCodeTypeMismatch);
        }


        private void ProcessIfStatement(AstTree astTree, int stmtIdx)
        {
            var children = astTree.Children(stmtIdx);
            if (children.Length < 2)
                return;

            ProcessExpression(astTree, children[0]);
            ProcessStatement(astTree, children[1]);
            if (children.Length > 2)
                ProcessStatement(astTree, children[2]);
        }

        private void ProcessWhileStatement(AstTree astTree, int stmtIdx)
        {
            var children = astTree.Children(stmtIdx);
            if (children.Length < 2)
                return;

            ProcessExpression(astTree, children[0]);
            ProcessStatement(astTree, children[1]);
        }

        private void ProcessCaseStatement(AstTree astTree, int stmtIdx)
        {
            // Case children: [selector, CaseBranch, CaseBranch, ..., (else Block)].
            // A CaseBranch's children are its labels then its statement; labels
            // are validated as expressions so a named-constant label must be a
            // declared constant, and every arm and the else block are walked so
            // an undeclared assignment target inside the dispatch is caught.
            var children = astTree.Children(stmtIdx);
            if (children.Length < 1)
                return;

            ProcessExpression(astTree, children[0]);
            for (int i = 1; i < children.Length; i++)
            {
                if ((PascalAstNodeKind)astTree.GetKind(children[i]) == PascalAstNodeKind.CaseBranch)
                {
                    var branchChildren = astTree.Children(children[i]);
                    for (int j = 0; j < branchChildren.Length - 1; j++)
                        ProcessExpression(astTree, branchChildren[j]);
                    if (branchChildren.Length > 0)
                        ProcessStatement(astTree, branchChildren[branchChildren.Length - 1]);
                }
                else
                {
                    ProcessStatement(astTree, children[i]);
                }
            }
        }

        private void ProcessRepeatStatement(AstTree astTree, int stmtIdx)
        {
            var children = astTree.Children(stmtIdx);
            if (children.Length < 2)
                return;

            ProcessStatement(astTree, children[0]);
            ProcessExpression(astTree, children[1]);
        }

        private void ProcessForStatement(AstTree astTree, int stmtIdx)
        {
            var children = astTree.Children(stmtIdx);
            if (children.Length < 4)
                return;

            ProcessExpression(astTree, children[0]);
            ProcessExpression(astTree, children[1]);
            ProcessExpression(astTree, children[2]);
            ProcessStatement(astTree, children[3]);
        }

        private void ProcessReturnStatement(AstTree astTree, int stmtIdx)
        {
            var children = astTree.Children(stmtIdx);
            if (children.Length == 0)
                return;
            ProcessExpression(astTree, children[0]);
        }
        // ProcessExpressionStatement removed: default case no longer routes to it.
        // Expression statements reach here only via ProcessExpression.
        private void ProcessExpression(AstTree astTree, int exprIdx)
        {
            if (exprIdx < 0 || exprIdx >= astTree.Count)
                return;

            var node = astTree[exprIdx];
            var kind = (PascalAstNodeKind)node.Kind;

            switch (kind)
            {
                case PascalAstNodeKind.Identifier:
                    uint offset = node.Payload;
                    if (!TryResolveDeclaredVariable(offset, out _) && !_constants.Contains(offset))
                        Report(exprIdx, $"Undefined variable '{_pool.Resolve(offset)}'", ErrorCodeUndefinedVariable);
                    return;
                case PascalAstNodeKind.BinaryOp:
                case PascalAstNodeKind.UnaryOp:
                    foreach (int childIdx in astTree.Children(exprIdx))
                        ProcessExpression(astTree, childIdx);
                    return;
                case PascalAstNodeKind.MethodCall:
                    // A function call in an expression takes the same
                    // checks as a procedure call statement: the callee
                    // must be declared, must not be an enclosing callable
                    // (recursion), and its arguments are walked.
                    ProcessMethodCall(astTree, exprIdx);
                    return;
                default:
                    return;
            }
        }

        private void Report(int nodeIdx, string message, string errorCode)
        {
            _errors.Add(new SemanticError(message, errorCode, _positions[nodeIdx].Line, _positions[nodeIdx].Column));
        }
    }
}