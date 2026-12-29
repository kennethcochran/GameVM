using System;
using System.Collections.Generic;
using System.Linq;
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
    /// The rules mirror the checks that previously ran inside
    /// <c>PascalAstToHlirTransformer</c> (scope guard: move, do not add), plus
    /// the undeclared-procedure rule that closes the silent JSR $F000 hazard
    /// and the named-type rules:
    ///  - an assignment target / expression identifier that is neither a declared
    ///    variable nor a known constant is "undefined";
    ///  - a string or boolean literal cannot be assigned to an Integer variable,
    ///    where a variable declared with a named type resolves transitively
    ///    through its alias chain (an integer subrange resolves to Integer);
    ///  - a procedure call naming neither a declared procedure nor a built-in
    ///    output procedure (write/writeln) is "undefined", and a string or
    ///    boolean literal passed to an Integer value parameter is a type
    ///    mismatch, exactly as assigning one to an Integer variable is;
    ///  - a type name that is neither built in nor declared in a type section
    ///    is "undefined", including an alias chain ending at such a name.
    /// Message text is unchanged so existing grep-based tests keep passing.
    /// </summary>
    public sealed class PascalSemanticAnalyzer
    {
        private readonly StringPool _pool;
        private readonly HashSet<uint> _declaredVariables = new();
        private readonly Dictionary<uint, string> _declaredTypes = new();
        private readonly HashSet<uint> _constants = new();
        /// <summary>Named constants by name (case-insensitive) with the
        /// kind of their literal value, so a subrange bound written as a
        /// constant name can be classified by the constant it names.
        /// Scoped like <see cref="_constants"/>.</summary>
        private readonly Dictionary<string, PascalAstNodeKind> _constantKinds = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<uint> _declaredProcedures = new();
        /// <summary>Value parameters for each declared procedure/function,
        /// keyed by the callable name's pool offset: each entry lists the
        /// parameters in declaration order with their resolved type names
        /// (a named type already resolved through its alias chain, as in
        /// <see cref="_declaredTypes"/>; null when the declaration recorded
        /// no type). Scoped like <see cref="_declaredProcedures"/>:
        /// snapshot/restored around a callable body in
        /// ProcessMethodDeclaration, with the callable's own entry kept, so
        /// call sites validate arguments against the declaration in scope.</summary>
        private readonly Dictionary<uint, List<(string Name, string? Type)>> _procedureParameterTypes = new();
        /// <summary>Callables whose bodies are currently being walked,
        /// innermost last, each with the scope depth at which it was
        /// declared. A call whose innermost visible declaration is one
        /// of them is recursion: with static parameter and result slots
        /// a recursive call overwrites its caller's parameters, so it
        /// must be a loud diagnostic (PAS0005), never a silent
        /// miscompile. The depth is what tells declarations apart when
        /// a nested callable shares its enclosing callable's name —
        /// both carry the same payload, so the name alone cannot say
        /// which declaration a call binds to.</summary>
        private readonly List<(uint Payload, int Depth)> _enclosingCallables = new();
        /// <summary>Callable declarations currently in scope, each with
        /// the scope depth at which it was declared. The innermost
        /// visible declaration of a name is the one with the greatest
        /// depth, and a call binds to it. Scoped like
        /// <see cref="_declaredProcedures"/>: snapshot/restored around a
        /// callable body in ProcessMethodDeclaration, with the
        /// callable's own entry kept.</summary>
        private readonly List<(uint Payload, int Depth)> _visibleCallables = new();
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
        /// <summary>Type definitions in scope, by declared name
        /// (case-insensitive): each entry maps the name to the type it
        /// was bound to where it was declared — the resolved underlying
        /// type for an alias (captured at registration, so a later local
        /// declaration shadowing the alias's target name cannot rebind
        /// it), "integer" for an integer subrange, a unique opaque
        /// marker for a definition with no underlying name (enumerated,
        /// character-subrange, structured), or the undeclared terminal
        /// name for an alias chain ending at one. Scoped like the
        /// variable declarations: snapshot/restored around a callable
        /// body in ProcessMethodDeclaration.</summary>
        private readonly Dictionary<string, string?> _typeDefinitions = new(StringComparer.OrdinalIgnoreCase);
        private int _typeDefinitionSerial;
        /// <summary>Undefined type names already reported, so an alias
        /// chain ending at an undeclared name is reported once — at the
        /// definition that names it — not once per link and again at
        /// every variable declared with a type in the chain.</summary>
        private readonly HashSet<string> _reportedUndefinedTypes = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<SemanticError> _errors = new();
        private IReadOnlyList<(int Line, int Column)> _positions = null!;
        private const string ERROR_CODE_UNDEFINED_VARIABLE = "PAS0001";
        private const string ERROR_CODE_TYPE_MISMATCH = "PAS0002";
        private const string ERROR_CODE_UNDEFINED_PROCEDURE = "PAS0003";
        private const string ERROR_CODE_UNDEFINED_TYPE = "PAS0004";
        private const string ERROR_CODE_RECURSIVE_CALL = "PAS0005";
        private const string INTEGER_TYPE_NAME = "integer";
        private static readonly string[] SubrangeSeparator = { ".." };

        /// <summary>Type names the language predeclares: the grammar's
        /// type keywords plus the standard integer-family aliases. A
        /// variable declared with one of these needs no type section.
        /// "file" is the bare inline file type: FILE is a reserved
        /// keyword, never a typeIdentifier, so the text can only be
        /// that inline form, not a reference to a declared type.</summary>
        private static readonly HashSet<string> BuiltInTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            INTEGER_TYPE_NAME, "boolean", "char", "real", "string", "file",
            "byte", "word", "shortint", "longint",
        };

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
            _constantKinds.Clear();
            _declaredProcedures.Clear();
            _procedureParameterTypes.Clear();
            _enclosingCallables.Clear();
            _visibleCallables.Clear();
            _declaredVariableByName.Clear();
            _typeDefinitions.Clear();
            _reportedUndefinedTypes.Clear();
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
                case PascalAstNodeKind.TypeDefinition:
                    RegisterTypeDefinition(astTree, stmtIdx);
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
            // The declaration's scope depth is the number of callables
            // enclosing the declaration itself: a callable declared
            // inside another is one level deeper than its enclosing
            // callable, so a same-named inner declaration is the
            // innermost visible one in the enclosing body.
            int declarationDepth = _enclosingCallables.Count;
            _visibleCallables.Add((astTree[stmtIdx].Payload, declarationDepth));

            // Declarations inside a callable are scoped to it: a
            // procedure-local constant or variable must not become visible
            // to the enclosing body after the declaration is walked, or the
            // undefined-variable check silently accepts out-of-scope uses.
            // The same holds for procedures nested inside this one.
            var savedVariables = new HashSet<uint>(_declaredVariables);
            var savedTypes = new Dictionary<uint, string>(_declaredTypes);
            var savedConstants = new HashSet<uint>(_constants);
            var savedConstantKinds = new Dictionary<string, PascalAstNodeKind>(_constantKinds, StringComparer.OrdinalIgnoreCase);
            var savedProcedures = new HashSet<uint>(_declaredProcedures);
            var savedVisibleCallables = new List<(uint Payload, int Depth)>(_visibleCallables);
            var savedNames = new Dictionary<string, uint>(_declaredVariableByName, StringComparer.OrdinalIgnoreCase);
            var savedTypeDefinitions = new Dictionary<string, string?>(_typeDefinitions, StringComparer.OrdinalIgnoreCase);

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
                // The result variable carries no type here: this pass does
                // not register the declared result type for it, so an enclosing
                // variable of the same (lowercased) name must not lend the
                // result its type — otherwise assigning a value of the
                // function's own return type reports a mismatch that is
                // not one. The snapshot restore below puts the enclosing
                // entry back.
                _declaredTypes.Remove(callableOffset);
            }

            var mChildren = astTree.Children(stmtIdx);
            var parameters = new List<(string Name, string? Type)>();
            for (int i = 0; i < mChildren.Length - 1; i++)
            {
                var parameter = RegisterChildDeclaration(astTree, mChildren[i]);
                if (parameter.HasValue)
                    parameters.Add(parameter.Value);
            }
            _procedureParameterTypes[astTree[stmtIdx].Payload] = parameters;
            // Snapshot after recording this callable, so the restore below
            // keeps its entry for calls in the enclosing body while dropping
            // any nested callable declared inside this one — the same shape
            // as savedProcedures, which is taken after this callable's name
            // is registered.
            var savedParameterTypes = new Dictionary<uint, List<(string Name, string? Type)>>(_procedureParameterTypes);
            _enclosingCallables.Add((astTree[stmtIdx].Payload, declarationDepth));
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
            _constantKinds.Clear();
            foreach (var pair in savedConstantKinds)
                _constantKinds[pair.Key] = pair.Value;
            _declaredProcedures.Clear();
            _declaredProcedures.UnionWith(savedProcedures);
            _visibleCallables.Clear();
            _visibleCallables.AddRange(savedVisibleCallables);
            _procedureParameterTypes.Clear();
            foreach (var pair in savedParameterTypes)
                _procedureParameterTypes[pair.Key] = pair.Value;
            _declaredVariableByName.Clear();
            foreach (var pair in savedNames)
                _declaredVariableByName[pair.Key] = pair.Value;
            _typeDefinitions.Clear();
            foreach (var pair in savedTypeDefinitions)
                _typeDefinitions[pair.Key] = pair.Value;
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
            // A call binds to the innermost visible declaration of the
            // name — the visible declaration at the greatest scope
            // depth — and is recursive only when that declaration is
            // an enclosing callable. A nested callable sharing its
            // enclosing callable's name shadows it in the enclosing
            // body, so a call there targets the inner declaration and
            // is not recursion; inside the inner body the same name
            // binds to the inner declaration itself, which is.
            bool isRecursive = false;
            if (!isBuiltInOutput)
            {
                int innermostDepth = -1;
                foreach (var visible in _visibleCallables)
                {
                    if (visible.Payload == calleeOffset && visible.Depth > innermostDepth)
                        innermostDepth = visible.Depth;
                }
                isRecursive = innermostDepth >= 0 &&
                    _enclosingCallables.Contains((calleeOffset, innermostDepth));
            }
            bool isUndefined = !isBuiltInOutput && !_declaredProcedures.Contains(calleeOffset);
            if (isRecursive)
            {
                Report(stmtIdx,
                    $"Recursive call to '{callee}' is not supported: parameters and the " +
                    "function result live in static slots, so a recursive call would " +
                    "overwrite its caller's values. Rewrite the recursion as a loop.",
                    ERROR_CODE_RECURSIVE_CALL);
            }
            else if (isUndefined)
            {
                Report(stmtIdx, $"Undefined procedure '{callee}'", ERROR_CODE_UNDEFINED_PROCEDURE);
            }
            else if (!isBuiltInOutput)
            {
                ReportCallArgumentTypeMismatches(astTree, stmtIdx, calleeOffset);
            }

            foreach (int childIdx in astTree.Children(stmtIdx))
                ProcessExpression(astTree, childIdx);
        }

        /// <summary>Registers one declaration child of a callable, returning
        /// the parameter it registered (name and resolved type) when the
        /// child is a formal parameter, so the caller can record the
        /// callable's parameter list for call-site checks.</summary>
        private (string Name, string? Type)? RegisterChildDeclaration(AstTree astTree, int childIdx)
        {
            PascalAstNodeKind childKind = (PascalAstNodeKind)astTree.GetKind(childIdx);
            if (childKind == PascalAstNodeKind.VariableDeclaration)
                RegisterDeclaration(astTree, childIdx);
            else if (childKind == PascalAstNodeKind.FunctionParameter)
                return RegisterParameter(astTree, childIdx);
            else if (childKind == PascalAstNodeKind.ConstantDefinition)
                RegisterConstant(astTree, childIdx);
            else if (childKind == PascalAstNodeKind.TypeDefinition &&
                     (astTree[childIdx].Flags &
                      (ushort)PascalAstNodeMarkers.FunctionResult) == 0)
                // A marked leaf names the function's result type; it
                // defines no alias and must not register as one.
                RegisterTypeDefinition(astTree, childIdx);
            return null;
        }

        /// <summary>Registers a formal parameter as a variable in the
        /// callable's scope: the FunctionParameter payload is the name's
        /// pool offset and its single child is the type, so the body can
        /// read (and assign) the parameter like a local.</summary>
        private (string Name, string? Type) RegisterParameter(AstTree astTree, int paramIdx)
        {
            uint nameOffset = astTree[paramIdx].Payload;
            _declaredVariables.Add(nameOffset);
            string name = _pool.Resolve(nameOffset);
            if (!string.IsNullOrEmpty(name))
                _declaredVariableByName[name] = nameOffset;

            string? resolvedType = null;
            var children = astTree.Children(paramIdx);
            if (children.Length > 0)
            {
                int typeIdx = children[0];
                string typeName = _pool.Resolve(astTree[typeIdx].Payload);
                if (!string.IsNullOrEmpty(typeName))
                {
                    resolvedType = ResolveDeclaredType(typeIdx, typeName);
                    _declaredTypes[nameOffset] = resolvedType;
                }
            }
            return (name, resolvedType);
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
                    _declaredTypes[nameOffset] = ResolveDeclaredType(children[1], typeName);
            }
        }

        /// <summary>Registers a type definition: the first child is the
        /// declared name, the rest carry the underlying type in the shape
        /// the visitor emits (a bare TypeDefinition leaf naming the
        /// underlying type for an alias, bound constants for a subrange,
        /// member identifiers for an enumerated type, nothing for a
        /// structured type). An alias whose underlying name is neither
        /// built in nor declared is reported here, once, so the defect is
        /// loud even if no variable uses the alias; Pascal requires a
        /// type name to be declared before use, so a forward reference
        /// to a type declared later in the section is likewise undefined
        /// at this point.</summary>
        private void RegisterTypeDefinition(AstTree astTree, int defIdx)
        {
            var children = astTree.Children(defIdx);
            if (children.Length < 1)
                return;

            string name = _pool.Resolve(astTree[children[0]].Payload);
            if (string.IsNullOrEmpty(name))
                return;

            string? underlying = null;
            int underlyingIdx = -1;
            for (int i = 1; i < children.Length; i++)
            {
                var childKind = (PascalAstNodeKind)astTree.GetKind(children[i]);
                if (childKind == PascalAstNodeKind.TypeDefinition)
                {
                    underlying = _pool.Resolve(astTree[children[i]].Payload);
                    underlyingIdx = children[i];
                    break;
                }
                if (childKind == PascalAstNodeKind.LiteralInt || childKind == PascalAstNodeKind.UnaryOp ||
                    IsIntegerConstantBound(astTree, children[i]))
                {
                    // An integer subrange bound: the subrange is an
                    // integer type. (A character bound is a LiteralString
                    // and an enumerated member an Identifier naming no
                    // constant; neither resolves to a named type.)
                    underlying = INTEGER_TYPE_NAME;
                    break;
                }
            }

            if (underlyingIdx < 0)
            {
                // Not an alias: an integer subrange binds to "integer",
                // anything else to a marker unique to this definition,
                // so an alias to it keeps this binding even if a local
                // declaration later shadows this name.
                _typeDefinitions[name] = underlying ?? $"\u0001{name}#{++_typeDefinitionSerial}";
                return;
            }

            // An alias captures the binding its target has here, in the
            // declaration scope: storing only the target name would let
            // a procedure-local type shadowing that name retroactively
            // change what this alias means. An unresolved target stores
            // the terminal undeclared name, so the diagnostic names it.
            string? resolved = ResolveTypeName(underlying!);
            _typeDefinitions[name] = resolved ?? TerminalTypeName(underlying!);
            if (resolved == null)
                ReportUndefinedType(underlyingIdx, TerminalTypeName(underlying!));
        }

        /// <summary>A subrange bound written as the name of an integer
        /// constant classifies the subrange as an integer type, exactly
        /// as the literal bound does. A bound naming a character or
        /// boolean constant, or an enumerated member (which names no
        /// constant), does not.</summary>
        private bool IsIntegerConstantBound(AstTree astTree, int boundIdx)
        {
            if ((PascalAstNodeKind)astTree.GetKind(boundIdx) != PascalAstNodeKind.Identifier)
                return false;
            string boundName = _pool.Resolve(astTree[boundIdx].Payload);
            return _constantKinds.TryGetValue(boundName, out var kind) &&
                   kind == PascalAstNodeKind.LiteralInt;
        }

        /// <summary>Resolves a variable's declared type name to the type
        /// the checks apply: a named type resolves transitively through
        /// its alias chain to the underlying type, so the Integer check
        /// applies to a variable of a named Integer type exactly as to a
        /// plain Integer variable. A name that is neither built in nor
        /// declared — directly, or at the end of an alias chain — is
        /// reported once as an undefined type. A type form that is not a
        /// name reference (an array, set, or subrange written inline in
        /// the declaration) is stored as written and never reported.</summary>
        private string ResolveDeclaredType(int typeIdx, string typeName)
        {
            if (!IsTypeNameReference(typeName))
                return typeName;

            string? resolved = ResolveTypeName(typeName);
            if (resolved != null)
                return resolved;

            ReportUndefinedType(typeIdx, TerminalTypeName(typeName));
            return typeName;
        }

        /// <summary>Follows an alias chain to its end. Returns the
        /// resolved type name — the built-in name, "integer" for an
        /// integer subrange, or the definition's opaque marker for a
        /// definition with no underlying name — or null when the chain
        /// ends at a name that is neither built in nor declared, or
        /// cycles. Aliases store their captured binding, so the chain
        /// is at most one hop; the loop is the cycle guard. A declared
        /// definition wins over a built-in of the same name: byte,
        /// word, shortint, and longint are not reserved words, so a
        /// type section may redeclare them, and the declaration in
        /// scope is what the name means. A captured binding that is a
        /// built-in name is terminal — it is returned as captured,
        /// never re-resolved against a later declaration shadowing
        /// that built-in (which also keeps <c>type byte = byte</c>,
        /// whose right-hand side binds to the predeclared byte, from
        /// cycling through its own definition).</summary>
        private string? ResolveTypeName(string typeName)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string current = typeName;
            while (visited.Add(current))
            {
                if (!_typeDefinitions.TryGetValue(current, out string? underlying))
                    return BuiltInTypes.Contains(current) ? current : null;
                if (underlying == null || underlying.StartsWith('\u0001') ||
                    BuiltInTypes.Contains(underlying))
                    return underlying ?? current;
                current = underlying;
            }
            return null;
        }

        /// <summary>The name at the end of an alias chain: the undeclared
        /// name a diagnostic must name, not the alias the variable was
        /// declared with. A cycle ends at the first repeated name.</summary>
        private string TerminalTypeName(string typeName)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string current = typeName;
            while (visited.Add(current) &&
                   _typeDefinitions.TryGetValue(current, out string? underlying) &&
                   underlying != null)
            {
                current = underlying;
            }
            return current;
        }

        private void ReportUndefinedType(int nodeIdx, string typeName)
        {
            if (_reportedUndefinedTypes.Add(typeName))
                Report(nodeIdx, $"Undefined type '{typeName}'", ERROR_CODE_UNDEFINED_TYPE);
        }

        /// <summary>A type reference is a plain identifier. Anything else
        /// the visitor stored — 'array[1..10] of integer', 'set of
        /// integer', '0..9' — is an inline type form, not a name that
        /// must be declared.</summary>
        private static bool IsTypeNameReference(string typeName)
        {
            return typeName.Length > 0 && !char.IsDigit(typeName[0]) &&
                   typeName.All(c => char.IsLetterOrDigit(c) || c == '_');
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

            // The kind is recorded even for a signed or aliased constant
            // (const Lo = -5; const Hi = Lo;) so a subrange bound naming
            // it still classifies; membership in _constants above is
            // unchanged.
            string constantName = _pool.Resolve(nameNode.Payload);
            if (!string.IsNullOrEmpty(constantName) &&
                TryConstantValueKind(astTree, valueIdx, out var constantKind))
                _constantKinds[constantName] = constantKind;
        }

        /// <summary>The literal kind a constant definition's value
        /// carries, unwrapping a sign and following a reference to an
        /// earlier constant.</summary>
        private bool TryConstantValueKind(AstTree astTree, int valueIdx, out PascalAstNodeKind kind)
        {
            kind = (PascalAstNodeKind)astTree[valueIdx].Kind;
            if (kind == PascalAstNodeKind.LiteralInt || kind == PascalAstNodeKind.LiteralBool ||
                kind == PascalAstNodeKind.LiteralString)
                return true;
            if (kind == PascalAstNodeKind.UnaryOp)
            {
                var valueChildren = astTree.Children(valueIdx);
                return valueChildren.Length > 0 &&
                       TryConstantValueKind(astTree, valueChildren[0], out kind);
            }
            if (kind == PascalAstNodeKind.Identifier)
                return _constantKinds.TryGetValue(_pool.Resolve(astTree[valueIdx].Payload), out kind);
            return false;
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
                    Report(targetIdx, $"Undefined variable '{_pool.Resolve(targetOffset)}'", ERROR_CODE_UNDEFINED_VARIABLE);
                }
                else
                {
                    ReportIntegerLiteralTypeMismatch(astTree, valueIdx, declaredOffset);
                }
            }
            else if (targetNode.Kind == (byte)PascalAstNodeKind.IndexedAccess)
            {
                // An element of an integer array is an integer target:
                // the same literal check applies, or a string literal
                // would reach lowering as a slot named after its text
                // and the element would silently receive that slot's
                // address instead of a value.
                var targetChildren = astTree.Children(targetIdx);
                if (targetChildren.Length > 0 &&
                    TryResolveDeclaredVariable(astTree[targetChildren[0]].Payload, out uint baseOffset) &&
                    _declaredTypes.TryGetValue(baseOffset, out string? baseType) &&
                    IsNumericElementArrayType(baseType))
                {
                    ReportIntegerLiteralTypeMismatch(astTree, valueIdx, baseOffset, elementOfArray: true);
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
        /// <summary>Whether a declared type text is an array whose
        /// element type is numeric (Integer, Word, Byte, ShortInt, or an
        /// integer subrange such as 0..255): the visitor
        /// stores an inline array type as written, lowercased, so the
        /// element type is the text after the last standalone "of",
        /// whatever whitespace surrounds it. Comments are stripped
        /// first, exactly as layout parsing strips them: a comment in
        /// the declaration is not part of the type, so it cannot hide
        /// the element type from this check.</summary>
        private static bool IsNumericElementArrayType(string typeText)
        {
            string trimmed = PascalTypeText.StripComments(typeText).Trim();
            if (!StartsWithArrayType(trimmed))
                return false;
            int ofIndex = FindLastOfKeywordIndex(trimmed);
            if (ofIndex < 0)
                return false;
            string element = trimmed.Substring(ofIndex + 2).Trim();
            return string.Equals(element, INTEGER_TYPE_NAME, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(element, "word", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(element, "byte", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(element, "shortint", StringComparison.OrdinalIgnoreCase) ||
                   IsIntegerSubrange(element);
        }

        /// <summary>Whether an element type text is an integer subrange
        /// (signed integer literal bounds, as in 0..255): such elements
        /// are numeric, so a string or boolean literal assigned to one
        /// is the same mismatch as for an Integer element. A character
        /// subrange ('a'..'z') is not numeric and does not match.</summary>
        private static bool IsIntegerSubrange(string element)
        {
            string[] bounds = element.Split(SubrangeSeparator, StringSplitOptions.None);
            return bounds.Length == 2 &&
                   long.TryParse(bounds[0].Trim(), out _) &&
                   long.TryParse(bounds[1].Trim(), out _);
        }

        /// <summary>Finds the index of the last standalone "of" word,
        /// ignoring the whitespace that may surround it: "array[1..2]
        /// of integer" and "array[1..2] of\ninteger" both resolve.</summary>
        private static int FindLastOfKeywordIndex(string text)
        {
            for (int i = text.Length - 2; i >= 0; i--)
            {
                if (!text.Substring(i, 2).Equals("of", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (i > 0 && char.IsLetterOrDigit(text[i - 1]))
                    continue;
                if (i + 2 < text.Length && char.IsLetterOrDigit(text[i + 2]))
                    continue;
                return i;
            }
            return -1;
        }

        /// <summary>Whether the trimmed type text starts with the array
        /// keyword: a bare "array" or a "packed" followed by whitespace
        /// and then "array" ("packed array", "packed\narray").</summary>
        private static bool StartsWithArrayType(string trimmed)
        {
            if (StartsWithWord(trimmed, "array"))
                return true;
            if (!StartsWithWord(trimmed, "packed"))
                return false;
            int rest = "packed".Length;
            while (rest < trimmed.Length && char.IsWhiteSpace(trimmed[rest]))
                rest++;
            return StartsWithWord(trimmed.Substring(rest), "array");
        }

        private static bool StartsWithWord(string text, string word)
        {
            return text.StartsWith(word, StringComparison.OrdinalIgnoreCase) &&
                   (text.Length == word.Length || !char.IsLetterOrDigit(text[word.Length]));
        }

        private void ReportIntegerLiteralTypeMismatch(AstTree astTree, int valueIdx, uint targetOffset, bool elementOfArray = false)
        {
            if (!elementOfArray &&
                (!_declaredTypes.TryGetValue(targetOffset, out string? targetType) ||
                 !string.Equals(targetType, INTEGER_TYPE_NAME, StringComparison.OrdinalIgnoreCase)))
                return;

            string? valueText = StringOrBooleanLiteralText(astTree, valueIdx);
            if (valueText == null)
                return;

            Report(valueIdx, $"Type mismatch: cannot assign '{valueText}' to Integer variable '{_pool.Resolve(targetOffset)}'", ERROR_CODE_TYPE_MISMATCH);
        }

        /// <summary>Reports a type mismatch when a string or boolean literal
        /// is passed to an Integer value parameter — the call-site form of
        /// the assignment check: without it the literal reaches lowering as
        /// a slot named after its text (or as 1/0 for a boolean), so the
        /// parameter silently receives the wrong value. Arguments pair with
        /// parameters by position; a wrong argument count is reported
        /// elsewhere, so pairing stops at the shorter list rather than
        /// crashing or inventing a parameter.</summary>
        private void ReportCallArgumentTypeMismatches(AstTree astTree, int stmtIdx, uint calleeOffset)
        {
            if (!_procedureParameterTypes.TryGetValue(calleeOffset, out var parameters))
                return;

            var arguments = astTree.Children(stmtIdx);
            int paired = Math.Min(arguments.Length, parameters.Count);
            for (int i = 0; i < paired; i++)
            {
                if (!string.Equals(parameters[i].Type, INTEGER_TYPE_NAME, StringComparison.OrdinalIgnoreCase))
                    continue;
                string? valueText = StringOrBooleanLiteralText(astTree, arguments[i]);
                if (valueText == null)
                    continue;
                Report(arguments[i],
                    $"Type mismatch: cannot pass '{valueText}' to Integer parameter '{parameters[i].Name}'",
                    ERROR_CODE_TYPE_MISMATCH);
            }
        }

        /// <summary>The text of a string or boolean literal node, or null
        /// when the node is neither. A boolean literal's payload is the
        /// value itself (1/0), so it maps back to 'true'/'false' instead of
        /// resolving as a string-pool offset.</summary>
        private string? StringOrBooleanLiteralText(AstTree astTree, int valueIdx)
        {
            var valueKind = (PascalAstNodeKind)astTree[valueIdx].Kind;
            if (valueKind == PascalAstNodeKind.LiteralBool)
                return astTree[valueIdx].Payload != 0 ? "true" : "false";
            if (valueKind == PascalAstNodeKind.LiteralString)
                return _pool.Resolve(astTree[valueIdx].Payload);
            return null;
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
                        Report(exprIdx, $"Undefined variable '{_pool.Resolve(offset)}'", ERROR_CODE_UNDEFINED_VARIABLE);
                    return;
                case PascalAstNodeKind.BinaryOp:
                case PascalAstNodeKind.UnaryOp:
                case PascalAstNodeKind.IndexedAccess:
                    // The base identifier and every index expression are
                    // checked like any other expression: an undeclared
                    // array or index must be reported, not silently
                    // lowered to a fresh slot.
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