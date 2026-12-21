using System;
using System.Collections.Generic;
using System.Linq;
using GameVM.Compiler.Core.Enums;
using GameVM.Compiler.Core.Exceptions;
using GameVM.Compiler.Core.IR.Buffers;
using GameVM.Compiler.Core.IR.Hlir;
using GameVM.Compiler.Core.IR.Soa;
using GameVM.Compiler.Pascal.Ast;

namespace GameVM.Compiler.Pascal.Transformers
{
    /// <summary>
    /// Transforms a Pascal AstTree to an AoS HLIR semantic tree (HlirTree) via a
    /// structural tree-to-tree morph.
    ///
    /// Content contract (visitor is authority, transformer aligns):
    ///  - VisitProgram emits Program -> MethodDeclaration(name="main", child=body Block).
    ///  - VariableDeclaration has an Identifier + TypeDefinition child (payload = pool
    ///    offset of the type-name text). A TypeDefinition with children is a type
    ///    declaration (Identifier name + underlying type); it lowers to a Nop.
    ///  - The transformer finds the Program root, lowers its MethodDeclaration body
    ///    recursively (blocks nested in blocks included), and processes function
    ///    MethodDeclaration nodes (payload = name pool offset, child = body Block).
    ///  - A nested MethodDeclaration (a user procedure declaration, emitted by
    ///    the visitor as a child of the enclosing Block) lowers through the same
    ///    ProcessFunction path with an implicit Return appended to its body:
    ///    Pascal procedures return by reaching the end of their block, and the
    ///    HLIR contract expects a callable body to end in an explicit Return.
    ///  - Errors surface directly (no rewrap): "Undefined variable 'name'".
    /// </summary>
    public sealed class PascalAstToHlirTransformer
    {
        private readonly StringPool _pool = null!;
        private readonly HlirBuilder _builder = new();
        private readonly Dictionary<uint, uint> _constantValues = new();

        // Identifier scopes, innermost callable last: source name ->
        // storage slot pool offset. A formal parameter's slot and an
        // ordinary local's slot are mangled with the declaring
        // callable's name, so neither shares storage with a
        // same-named global or another callable's parameter or local
        // (the backend allocates one slot per name, and a caller's
        // local is live across the call that would replace it).
        // Program-level variables are the globals and keep their own
        // name's slot, as do constants and program-level callables.
        // A callable declared inside another callable instead gets a
        // scoped identity (`__callable$outer$helper`): Pascal admits
        // a same-named declaration in each lexical scope, and the
        // bare name would make both scopes' helpers share one label,
        // signature, and result slot downstream. The function result
        // gets its own slot mangled with that identity
        // (`__result$helper`), never the identity itself: a top-level
        // function's identity is its bare name, and a result slot
        // reusing it would alias any same-named variable — on the
        // Atari backend, a function named like a TIA write register
        // would store its result into the hardware register and the
        // caller would read that address back. These entries also stop an
        // enclosing callable's parameter or local of the same name
        // from capturing references that belong to the inner
        // declaration.
        private readonly List<Dictionary<string, uint>> _identifierScopes = new();

        // Callable bindings, innermost callable last: source name ->
        // callable identity pool offset. Kept apart from the
        // identifier scopes because one name can declare both in a
        // single scope: a function Q that declares a nested
        // procedure Q binds `Q := 9` to its result slot and `Q;` to
        // the nested callable. One shared map lets whichever entry
        // registers first swallow the other declaration. A binding
        // registers when its declaration is reached in walk order,
        // never precollected for the whole scope: semantic analysis
        // registers declarations in that same order, so a call in an
        // earlier nested procedure to a visible outer callable binds
        // to the outer declaration even when a later sibling declares
        // the same name — precollecting the sibling would retarget
        // the call to a declaration the analyzer never selected.
        private readonly List<Dictionary<string, uint>> _callableScopes = new();

        // The callable each scope belongs to, innermost last, parallel
        // to _callableScopes: a declaration's identity is computed
        // from its enclosing callable when the declaration is reached.
        private readonly List<(bool IsProgramEntry, string CallableIdentity)> _callableScopeContexts = new();
        private readonly SymbolTableBuilder _symbolBuilder = new();
        private readonly DeclarationContextBuilder _contextBuilder = new();
        private int _currentContextId;

        public PascalAstToHlirTransformer(StringPool stringPool)
        {
            _pool = stringPool ?? throw new ArgumentNullException(nameof(stringPool));
        }

        /// <summary>Transforms a Pascal AstTree to an AoS HLIR semantic tree.</summary>
        public HlirTree Transform(AstTree astTree)
        {
            if (astTree.Count == 0)
                return HlirTree.Empty;

            _constantValues.Clear();
            _identifierScopes.Clear();
            _callableScopes.Clear();
            _callableScopeContexts.Clear();
            _currentContextId = _contextBuilder.Add(0, 0, ContextKind.Module);

            int programIdx = FindProgramRoot(astTree);
            if (programIdx < 0)
            {
                throw new InvalidOperationException("Failed to convert AST tree to HLIR tree: no program root");
            }

            ProcessFunction(astTree, programIdx, isProgramEntry: true);

            return _builder.Build();
        }

        /// <summary>
        /// Builds a <see cref="SymbolTable"/> from declarations accumulated during <see cref="Transform"/>.
        /// Must be called after Transform.
        /// </summary>
        public SymbolTable BuildSymbolTable()
        {
            return _symbolBuilder.Build();
        }

        /// <summary>
        /// Builds a <see cref="DeclarationContext"/> table from contexts accumulated during <see cref="Transform"/>.
        /// Must be called after Transform.
        /// </summary>
        public DeclarationContext BuildDeclarationContexts()
        {
            return _contextBuilder.Build();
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

        private int ProcessFunction(AstTree astTree, int fnIdx, bool isProgramEntry)
        {
            var fnChildren = astTree.Children(fnIdx);
            if (fnChildren.Length == 0) return -1;

            int bodyIdx = fnChildren[fnChildren.Length - 1]; // last child = body block

            // Constants are scoped to the function that declares them: a
            // procedure-local `const k = 2` shadows the program-level k only
            // inside the procedure. Snapshot the enclosing map and restore it
            // before returning, or the local value leaks into the enclosing
            // body and later folds resolve to the wrong constant.
            var savedConstants = new Dictionary<uint, uint>(_constantValues);

            // A nested function's own name is its result variable inside its
            // body, not the enclosing constant of the same name: remove that
            // entry so identifiers in the body resolve to the result
            // variable instead of folding to the constant's value. The
            // restore below returns the enclosing constant afterward.
            RemoveShadowedConstant(astTree, fnIdx, isProgramEntry);

            // Pre-register constants declared in the method header so body
            // expressions can reference them, and collect the formal
            // parameters: a parameter shadows an enclosing constant of the
            // same name inside the body, exactly as the function result
            // variable does, or body reads would fold to the constant
            // instead of loading the argument the caller stored.
            //
            // Each parameter gets a slot mangled with the callable's
            // name (`__param$f$x`): parameters are locals, and carrying
            // only the source name would share storage with a
            // same-named global (calling F(2) would overwrite the
            // caller's x) and with every other callable's x. The `$`
            // separators cannot appear in a Pascal identifier, so the
            // mangled name never collides with a user variable. Body
            // references resolve through the scope pushed below, so
            // reads and assignment targets name the parameter slot.
            string callableName = _pool.Resolve(astTree[fnIdx].Payload);
            // This callable's identity was registered in the enclosing
            // scope when the walk reached its declaration: the bare
            // name at program level, the scoped identity inside
            // another callable. The program entry has no enclosing
            // scope and keeps its own name.
            uint identityOffset = isProgramEntry
                ? astTree[fnIdx].Payload
                : ResolveCallableIdentity(astTree[fnIdx].Payload)
                    ?? ResolveIdentifierSlot(astTree[fnIdx].Payload);
            string callableIdentity = _pool.Resolve(identityOffset);
            var scope = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            var parameterHlir = new List<int>();
            for (int i = 0; i < fnChildren.Length - 1; i++)
            {
                int childIdx = fnChildren[i];
                PascalAstNodeKind kind = (PascalAstNodeKind)astTree.GetKind(childIdx);
                if (kind == PascalAstNodeKind.ConstantDefinition)
                    RegisterConstant(astTree, childIdx);
                else if (kind == PascalAstNodeKind.FunctionParameter)
                {
                    uint paramOffset = astTree[childIdx].Payload;
                    string paramName = _pool.Resolve(paramOffset);
                    RemoveShadowedConstantByName(paramName);
                    uint slotOffset = _pool.Intern(
                        $"__param${callableIdentity.ToLowerInvariant()}${paramName.ToLowerInvariant()}");
                    scope[paramName] = slotOffset;
                    parameterHlir.Add(_builder.Add((byte)HlirNodeKind.Identifier, 0, slotOffset, HlirPayloadKind.PoolOffset));
                }
            }
            AddResultVariableShadow(astTree, fnIdx, isProgramEntry, callableName, callableIdentity, scope);
            CollectDeclarationShadows(astTree, fnIdx, bodyIdx, isProgramEntry, callableIdentity, scope);
            var callableScope = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            _identifierScopes.Add(scope);
            _callableScopes.Add(callableScope);
            _callableScopeContexts.Add((isProgramEntry, callableIdentity));
            int bodyHlir;
            try
            {
                bodyHlir = BuildBlock(astTree, bodyIdx);
            }
            finally
            {
                _identifierScopes.RemoveAt(_identifierScopes.Count - 1);
                _callableScopes.RemoveAt(_callableScopes.Count - 1);
                _callableScopeContexts.RemoveAt(_callableScopeContexts.Count - 1);
            }

            if (!isProgramEntry)
            {
                // Pascal procedures return by reaching the end of their block.
                // Append the implicit Return the HLIR contract expects at the
                // end of a callable body: HlirTreeToMlirTransformer flags a
                // Return inside a nested function CalleeReturn, so the backend
                // emits a real RTS for the JSR caller. The program entry must
                // NOT get one — its return is the halt loop, not an RTS.
                int returnHlir = _builder.Add((byte)HlirNodeKind.Return, 0, 0, HlirPayloadKind.None);
                bodyHlir = _builder.Add((byte)HlirNodeKind.Block, 0, 0, HlirPayloadKind.None, bodyHlir, returnHlir);
            }

            uint nameOffset = astTree[fnIdx].Payload;

            // Register the function symbol under its source name. The
            // scoped identity is the name lowering uses below.
            SymbolId fnSymbolId = _symbolBuilder.Add(
                nameOffset, SymbolKind.Function, 0, (uint)_currentContextId,
                0, 0, 0, StorageClass.Global);
            int fnContextId = _contextBuilder.Add((uint)_currentContextId, (uint)fnSymbolId.Value, ContextKind.Function);

            // Register symbols for declarations in this function's header
            uint parentCtx = (uint)fnContextId;
            for (int i = 0; i < fnChildren.Length - 1; i++)
            {
                int childIdx = fnChildren[i];
                PascalAstNodeKind kind = (PascalAstNodeKind)astTree.GetKind(childIdx);
                if (kind == PascalAstNodeKind.VariableDeclaration)
                    RegisterVariableSymbol(astTree, childIdx, parentCtx);
                else if (kind == PascalAstNodeKind.FunctionParameter)
                    RegisterParameterSymbol(astTree, childIdx, parentCtx);
                else if (kind == PascalAstNodeKind.ConstantDefinition)
                    RegisterConstantSymbol(astTree, childIdx, parentCtx);
            }

            // HLIR FunctionDeclaration children: the formal parameters as
            // Identifiers, then the body last — the shape the MLIR
            // transformer reads to assign argument values to parameter
            // slots at each call site.
            parameterHlir.Add(bodyHlir);
            int functionHlir = _builder.Add((byte)HlirNodeKind.FunctionDeclaration, 0, identityOffset, HlirPayloadKind.PoolOffset, parameterHlir.ToArray());

            _constantValues.Clear();
            foreach (var pair in savedConstants)
                _constantValues[pair.Key] = pair.Value;

            return functionHlir;
        }

        private void AddResultVariableShadow(
            AstTree astTree, int fnIdx, bool isProgramEntry,
            string callableName, string callableIdentity,
            Dictionary<string, uint> scope)
        {
            if (!isProgramEntry &&
                (astTree[fnIdx].Flags & (ushort)PascalAstNodeMarkers.Function) != 0 &&
                !scope.ContainsKey(callableName))
            {
                // The result variable is its own slot, mangled with
                // this callable's identity (`__result$helper`): the
                // slot a call site reads after the call, separate
                // from the callable's label/signature identity and
                // from any same-named variable or hardware register.
                // The `$` cannot appear in a Pascal identifier, so
                // the mangled name never collides with a user
                // variable. HlirTreeToMlirTransformer derives the
                // same slot name from the call target.
                scope[callableName] = _pool.Intern($"__result${callableIdentity}");
            }
        }

        /// <summary>
        /// Adds entries to a callable's identifier scope for the
        /// variable and constant names it declares — ordinary locals
        /// with their own mangled slots, constants as identity
        /// entries — so a reference to one of those names resolves to
        /// its own slot and is never captured by an enclosing
        /// callable's parameter or local of the same name. Nested
        /// callables are not collected here: their bindings register
        /// in declaration order (RegisterCallableDeclaration), as
        /// semantic analysis registers them. Parameters already in
        /// the scope win: a same-scope redeclaration is not legal
        /// Pascal, and the parameter is the declaration the body was
        /// written against.
        /// </summary>
        private void CollectDeclarationShadows(
            AstTree astTree, int fnIdx, int bodyIdx, bool isProgramEntry,
            string callableIdentity, Dictionary<string, uint> scope)
        {
            var fnChildren = astTree.Children(fnIdx);
            for (int i = 0; i < fnChildren.Length - 1; i++)
                AddDeclarationShadow(astTree, fnChildren[i], isProgramEntry, callableIdentity, scope);

            var bodyChildren = astTree.Children(bodyIdx);
            for (int i = 0; i < bodyChildren.Length; i++)
                AddDeclarationShadow(astTree, bodyChildren[i], isProgramEntry, callableIdentity, scope);
        }

        /// <summary>
        /// Registers a callable declaration in the enclosing scope at
        /// the point the walk reaches it, before its body lowers —
        /// the order semantic analysis registers declarations in, so
        /// both passes resolve every call to the same declaration. A
        /// later sibling of the same name therefore cannot capture a
        /// call an earlier nested procedure made to a visible outer
        /// callable. The binding lives apart from the identifier
        /// scope, so a nested callable sharing its enclosing
        /// function's name registers here even though that name
        /// already names the function's result slot there; the
        /// identifier shadow registers alongside it, so identifier
        /// references after the declaration resolve to this callable
        /// and earlier ones still resolve outward.
        /// </summary>
        private void RegisterCallableDeclaration(AstTree astTree, int declIdx)
        {
            if (_callableScopes.Count == 0)
            {
                throw new InvalidOperationException(
                    "Callable declaration reached outside any callable scope; " +
                    "declarations lower only inside an enclosing callable body.");
            }

            var context = _callableScopeContexts[_callableScopeContexts.Count - 1];
            string name = _pool.Resolve(astTree[declIdx].Payload);
            if (name.Length == 0)
                return;

            uint identityOffset = CallableIdentityOffset(
                astTree, declIdx, context.IsProgramEntry, context.CallableIdentity);
            var callableScope = _callableScopes[_callableScopes.Count - 1];
            if (!callableScope.ContainsKey(name))
                callableScope[name] = identityOffset;
            var identifierScope = _identifierScopes[_identifierScopes.Count - 1];
            if (!identifierScope.ContainsKey(name))
                identifierScope[name] = identityOffset;
        }

        // A program-level callable keeps its bare name, except one
        // named Main: it shares the program entry's identity
        // ("main"), so it takes a scoped identity exactly as a
        // nested callable does — otherwise two FunctionDeclarations
        // carry one payload and lowering refuses them as duplicates.
        // A callable declared inside another callable gets a scoped
        // identity naming its enclosing callable, so a same-named
        // declaration in a sibling scope is a distinct callable
        // downstream — distinct label, signature, result slot, and
        // parameter/local slots (those mangle with this identity).
        // The `$` separators cannot appear in a Pascal identifier.
        private uint CallableIdentityOffset(
            AstTree astTree, int declIdx, bool isProgramEntry, string callableIdentity)
        {
            string name = _pool.Resolve(astTree[declIdx].Payload);
            if (isProgramEntry &&
                !string.Equals(name, callableIdentity, StringComparison.OrdinalIgnoreCase))
                return astTree[declIdx].Payload;

            return _pool.Intern(
                $"__callable${callableIdentity.ToLowerInvariant()}${name.ToLowerInvariant()}");
        }

        private void AddDeclarationShadow(
            AstTree astTree, int declIdx, bool isProgramEntry,
            string callableIdentity, Dictionary<string, uint> scope)
        {
            PascalAstNodeKind kind = (PascalAstNodeKind)astTree.GetKind(declIdx);
            if (kind != PascalAstNodeKind.VariableDeclaration &&
                kind != PascalAstNodeKind.ConstantDefinition)
                return;

            var children = astTree.Children(declIdx);
            if (children.Length == 0)
                return;

            uint nameOffset = astTree[children[0]].Payload;
            if (kind == PascalAstNodeKind.VariableDeclaration && !isProgramEntry)
            {
                // An ordinary local gets its callable's own slot
                // (`__local$f$x`), exactly as a parameter does: the
                // bare name would share storage with a same-named
                // global and with every other callable's local, so a
                // callee could replace a caller value that is still
                // live after return. The `$` separators cannot appear
                // in a Pascal identifier, so the mangled name never
                // collides with a user variable. A parameter of the
                // same name already in the scope wins, as in
                // AddShadow: a same-scope redeclaration is not legal
                // Pascal.
                string name = _pool.Resolve(nameOffset);
                if (name.Length > 0 && !scope.ContainsKey(name))
                {
                    scope[name] = _pool.Intern(
                        $"__local${callableIdentity.ToLowerInvariant()}${name.ToLowerInvariant()}");
                }
                return;
            }

            AddShadow(scope, nameOffset);
        }

        private void AddShadow(Dictionary<string, uint> scope, uint nameOffset)
        {
            string name = _pool.Resolve(nameOffset);
            if (name.Length > 0 && !scope.ContainsKey(name))
                scope[name] = nameOffset;
        }

        /// <summary>Resolves an identifier reference to its storage
        /// slot: the innermost scope declaring the name decides, so a
        /// parameter or local reference names that declaration's
        /// mangled slot and every other declared name keeps its own.
        /// A name no scope declares (an undeclared variable the
        /// analyzer reports) keeps its source offset.</summary>
        private uint ResolveIdentifierSlot(uint nameOffset)
        {
            string name = _pool.Resolve(nameOffset);
            for (int i = _identifierScopes.Count - 1; i >= 0; i--)
            {
                if (_identifierScopes[i].TryGetValue(name, out uint slotOffset))
                    return slotOffset;
            }
            return nameOffset;
        }

        /// <summary>Resolves a call target (or a nested declaration's
        /// own identity) through the callable bindings: the innermost
        /// scope declaring a callable of the name decides, so a call
        /// inside a function to a nested callable sharing the
        /// function's name targets the nested callable, never the
        /// result slot the identifier scope binds that name to. Null
        /// when no enclosing scope declares such a callable.</summary>
        private uint? ResolveCallableIdentity(uint nameOffset)
        {
            string name = _pool.Resolve(nameOffset);
            for (int i = _callableScopes.Count - 1; i >= 0; i--)
            {
                if (_callableScopes[i].TryGetValue(name, out uint identityOffset))
                    return identityOffset;
            }
            return null;
        }

        /// <summary>
        /// Removes every enclosing constant shadowed by a nested function's own
        /// name from the constant map, so identifiers in the function body
        /// resolve to the result variable instead of folding to the
        /// constant's value. A procedure has no result variable and the
        /// program entry ("main") is not one either, so neither removes
        /// anything. The match is by name, case-insensitively: the callable
        /// name is interned lowercased while an enclosing constant keeps
        /// source case, so their pool offsets differ and an offset-based
        /// removal would miss the constant. Every match must go: nested
        /// scopes can leave two differently cased keys in the map (a
        /// program-level "Seven" and a procedure-level "SEVEN"), and a
        /// leftover key still folds that spelling to the constant.
        /// </summary>
        private void RemoveShadowedConstant(AstTree astTree, int fnIdx, bool isProgramEntry)
        {
            if (isProgramEntry || (astTree[fnIdx].Flags & (ushort)PascalAstNodeMarkers.Function) == 0)
                return;

            RemoveShadowedConstantByName(_pool.Resolve(astTree[fnIdx].Payload));
        }

        /// <summary>Removes every enclosing constant with the given name
        /// (case-insensitively, every case variant) from the constant map.
        /// Shared by the function-result shadowing above and formal
        /// parameters, which shadow enclosing constants the same way.</summary>
        private void RemoveShadowedConstantByName(string name)
        {
            List<uint> shadowed = _constantValues.Keys
                .Where(key => string.Equals(_pool.Resolve(key), name, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (uint key in shadowed)
                _constantValues.Remove(key);
        }

        /// <summary>
        /// Builds a Block HLIR node from an AST Block by lowering each child statement
        /// recursively. Returns a Nop leaf for an empty block.
        /// </summary>
        private int BuildBlock(AstTree astTree, int blockIdx)
        {
            var children = astTree.Children(blockIdx);
            var lowered = new List<int>(children.Length);

            foreach (int childIdx in children)
            {
                int hlirChild = ProcessStatement(astTree, childIdx);
                if (hlirChild >= 0)
                    lowered.Add(hlirChild);
            }

            if (lowered.Count == 0)
                return _builder.Add((byte)HlirNodeKind.Nop, 0, 0, HlirPayloadKind.None);

            return _builder.Add((byte)HlirNodeKind.Block, 0, 0, HlirPayloadKind.None, lowered.ToArray());
        }

        private int ProcessStatement(AstTree astTree, int stmtIdx)
        {
            if (stmtIdx < 0 || stmtIdx >= astTree.Count) return -1;

            PascalAstNodeKind kind = (PascalAstNodeKind)astTree.GetKind(stmtIdx);

            switch (kind)
            {
                case PascalAstNodeKind.LabelDeclaration:
                    // Register label declaration in symbol table for goto resolution.
                    RegisterLabelSymbol(astTree, stmtIdx);
                    return _builder.Add((byte)HlirNodeKind.Nop, 0, 0, HlirPayloadKind.None);
                case PascalAstNodeKind.Label:
                    // Lower Label AST node to HLIR Label instruction.
                    int labelOffset = (int)astTree[stmtIdx].Payload;
                    return _builder.Add((byte)HlirNodeKind.Label, 0, (uint)labelOffset, HlirPayloadKind.PoolOffset);
                case PascalAstNodeKind.Goto:
                    // Lower Goto AST node to HLIR Jump instruction.
                    int gotoOffset = (int)astTree[stmtIdx].Payload;
                    return _builder.Add((byte)HlirNodeKind.Jump, 0, (uint)gotoOffset, HlirPayloadKind.PoolOffset);
                case PascalAstNodeKind.VariableDeclaration:
                    return ProcessVariableDeclaration(astTree, stmtIdx);
                case PascalAstNodeKind.ConstantDefinition:
                    // Constant definitions are hoisted into the body block by the
                    // visitor, so register the name and value before use.
                    RegisterConstant(astTree, stmtIdx);
                    RegisterConstantSymbol(astTree, stmtIdx, (uint)_currentContextId);
                    return _builder.Add((byte)HlirNodeKind.Nop, 0, 0, HlirPayloadKind.None);
                case PascalAstNodeKind.TypeDefinition:
                    // A type definition is a declaration only: the semantic
                    // analyzer has already resolved the name to its
                    // underlying type, and no code is emitted for it. It
                    // must not fall through to the expression-statement
                    // path, which would lower the declared name's
                    // Identifier child as a variable read.
                    return _builder.Add((byte)HlirNodeKind.Nop, 0, 0, HlirPayloadKind.None);
                case PascalAstNodeKind.Assignment:
                    return ProcessAssignment(astTree, stmtIdx);
                case PascalAstNodeKind.IfStatement:
                    return ProcessIfStatement(astTree, stmtIdx);
                case PascalAstNodeKind.WhileStatement:
                    return ProcessWhileStatement(astTree, stmtIdx);
                case PascalAstNodeKind.Repeat:
                    return ProcessRepeatStatement(astTree, stmtIdx);
                case PascalAstNodeKind.Case:
                    return ProcessCaseStatement(astTree, stmtIdx);
                case PascalAstNodeKind.ForStatement:
                    return ProcessForStatement(astTree, stmtIdx);
                case PascalAstNodeKind.Block:
                    return BuildBlock(astTree, stmtIdx);
                case PascalAstNodeKind.ReturnStatement:
                    return ProcessReturnStatement(astTree, stmtIdx);
                case PascalAstNodeKind.MethodCall:
                    return ProcessMethodCall(astTree, stmtIdx);
                case PascalAstNodeKind.MethodDeclaration:
                    // A user procedure declaration nested in a block: register
                    // it in the enclosing scope now — declaration order is
                    // visibility order — then lower it as a callable
                    // FunctionDeclaration (body + implicit return) so
                    // HLIR->MLIR branches over it on the entry path and emits
                    // its label for Call sites to target.
                    RegisterCallableDeclaration(astTree, stmtIdx);
                    return ProcessFunction(astTree, stmtIdx, isProgramEntry: false);
                case PascalAstNodeKind.Nop:
                    return _builder.Add((byte)HlirNodeKind.Nop, 0, 0, HlirPayloadKind.None);
                default:
                    return ProcessExpressionStatement(astTree, stmtIdx);
            }
        }

        private int ProcessVariableDeclaration(AstTree astTree, int stmtIdx)
        {
            var children = astTree.Children(stmtIdx);
            if (children.Length < 1) return -1;

            int nameIdx = children[0];
            int typeIdx = children.Length > 1 ? children[1] : -1;

            var nameNode = astTree[nameIdx];
            uint nameOffset = nameNode.Payload;

            uint typeOffset = 0;
            if (typeIdx >= 0)
            {
                typeOffset = astTree[typeIdx].Payload;
            }
            RegisterVariableSymbol(astTree, stmtIdx, (uint)_currentContextId);

            int idHlir = _builder.Add((byte)HlirNodeKind.Identifier, 0, ResolveIdentifierSlot(nameOffset), HlirPayloadKind.PoolOffset);
            int typeHlir = _builder.Add((byte)HlirNodeKind.TypeReference, 0, typeOffset, HlirPayloadKind.PoolOffset);

            return _builder.Add((byte)HlirNodeKind.VariableDeclaration, 0, 0, HlirPayloadKind.None, idHlir, typeHlir);
        }

        private void RegisterVariableSymbol(AstTree astTree, int varDeclIdx, uint scopeId)
        {
            var children = astTree.Children(varDeclIdx);
            if (children.Length < 1) return;

            uint nameOffset = astTree[children[0]].Payload;
            uint typeOffset = children.Length > 1 ? astTree[children[1]].Payload : 0;

            _symbolBuilder.Add(nameOffset, SymbolKind.Variable, typeOffset, scopeId, 0, 0, 0, StorageClass.Local);
        }

        private void RegisterLabelSymbol(AstTree astTree, int labelDeclIdx)
        {
            // A LabelDeclaration node carries the label's pool offset in its Payload.
            // Register it in the symbol table so the backend can resolve the goto target.
            uint nameOffset = astTree[labelDeclIdx].Payload;
            _symbolBuilder.Add(nameOffset, SymbolKind.Label, 0, (uint)_currentContextId, 0, 0, 0, StorageClass.Local);
        }

        private void RegisterParameterSymbol(AstTree astTree, int paramIdx, uint scopeId)
        {
            uint nameOffset = astTree[paramIdx].Payload;
            var children = astTree.Children(paramIdx);
            uint typeOffset = children.Length > 0 ? astTree[children[0]].Payload : 0;

            _symbolBuilder.Add(nameOffset, SymbolKind.Variable, typeOffset, scopeId, 0, 0, 0, StorageClass.Local);
        }

        private void RegisterConstantSymbol(AstTree astTree, int constIdx, uint scopeId)
        {
            var children = astTree.Children(constIdx);
            if (children.Length < 2) return;

            int nameIdx = children[0];
            var nameNode = astTree[nameIdx];
            if (nameNode.Kind != (byte)PascalAstNodeKind.Identifier) return;

            uint nameOffset = nameNode.Payload;
            _symbolBuilder.Add(nameOffset, SymbolKind.Constant, 0, scopeId, 0, 0, 0, StorageClass.Global);
        }

        /// <summary>
        /// Registers a named constant: constantDefinition: identifier EQUAL constant.
        /// The value child is a literal whose payload is the interned literal text.
        /// </summary>
        private void RegisterConstant(AstTree astTree, int constIdx)
        {
            var children = astTree.Children(constIdx);
            if (children.Length < 2) return;

            int nameIdx = children[0];
            int valueIdx = children[1];
            var nameNode = astTree[nameIdx];
            if (nameNode.Kind != (byte)PascalAstNodeKind.Identifier) return;

            uint nameOffset = nameNode.Payload;
            var valueNode = astTree[valueIdx];
            if ((PascalAstNodeKind)valueNode.Kind == PascalAstNodeKind.LiteralInt)
            {
                if (uint.TryParse(_pool.Resolve(valueNode.Payload), out uint intVal))
                    _constantValues[nameOffset] = intVal;
            }
            else if ((PascalAstNodeKind)valueNode.Kind == PascalAstNodeKind.LiteralBool)
            {
                _constantValues[nameOffset] = valueNode.Payload;
            }
        }

        private int ProcessAssignment(AstTree astTree, int stmtIdx)
        {
            var children = astTree.Children(stmtIdx);
            if (children.Length < 2) return -1;

            int targetIdx = children[0];
            int valueIdx = children[1];

            // Semantic validation (undefined variables, type mismatches) now runs in the
            // dedicated PascalSemanticAnalyzer pass before lowering; this transformer no
            // longer performs those checks.
            int targetHlir = BuildExpression(astTree, targetIdx);
            int valueHlir = BuildExpression(astTree, valueIdx);
            if (targetHlir < 0 || valueHlir < 0) return -1;
            return _builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, targetHlir, valueHlir);
        }

        private int ProcessExpressionStatement(AstTree astTree, int stmtIdx)
        {
            var children = astTree.Children(stmtIdx);
            if (children.Length < 1) return -1;

            int exprHlir = BuildExpression(astTree, children[0]);
            if (exprHlir < 0) return -1;

            return _builder.Add((byte)HlirNodeKind.ExpressionStatement, 0, 0, HlirPayloadKind.None, exprHlir);
        }

        private int ProcessIfStatement(AstTree astTree, int stmtIdx)
        {
            var children = astTree.Children(stmtIdx);
            if (children.Length < 2) return -1;

            int condHlir = BuildExpression(astTree, children[0]);
            int thenHlir = ProcessStatement(astTree, children[1]);
            if (condHlir < 0 || thenHlir < 0) return -1;

            if (children.Length > 2)
            {
                int elseHlir = ProcessStatement(astTree, children[2]);
                return _builder.Add((byte)HlirNodeKind.If, 0, 0, HlirPayloadKind.None, condHlir, thenHlir, elseHlir);
            }

            return _builder.Add((byte)HlirNodeKind.If, 0, 0, HlirPayloadKind.None, condHlir, thenHlir);
        }

        private int ProcessWhileStatement(AstTree astTree, int stmtIdx)
        {
            var children = astTree.Children(stmtIdx);
            if (children.Length < 2) return -1;

            int condHlir = BuildExpression(astTree, children[0]);
            int bodyHlir = ProcessStatement(astTree, children[1]);
            if (condHlir < 0 || bodyHlir < 0) return -1;

            return _builder.Add((byte)HlirNodeKind.While, 0, 0, HlirPayloadKind.None, condHlir, bodyHlir);
        }

        private int ProcessCaseStatement(AstTree astTree, int stmtIdx)
        {
            var children = astTree.Children(stmtIdx);
            if (children.Length < 2)
            {
                throw new GameVmException(
                    ErrorCode.UnhandledInstruction,
                    $"Case statement at AST index {stmtIdx} has no selector or branches; " +
                    "a case needs a selector and at least one label/arm pair.");
            }

            // A named-constant selector folds through BuildExpression to a
            // LiteralInt carrying the raw VALUE, but a literal label carries
            // the pool offset of its decimal text, and every downstream layer
            // treats a LiteralInt payload as that offset. Intern the value's
            // text, as BuildCaseLabel already does for named labels, so the
            // selector resolves exactly as the equivalent literal does.
            // Other selector expressions stay on the BuildExpression path.
            int selectorHlir;
            var selectorNode = astTree[children[0]];
            if ((PascalAstNodeKind)selectorNode.Kind == PascalAstNodeKind.Identifier &&
                _constantValues.TryGetValue(selectorNode.Payload, out uint constVal))
            {
                selectorHlir = _builder.Add((byte)HlirNodeKind.LiteralInt, 0, _pool.Intern(constVal.ToString()), HlirPayloadKind.Immediate);
            }
            else
            {
                selectorHlir = BuildExpression(astTree, children[0]);
            }
            if (selectorHlir < 0)
            {
                throw new GameVmException(
                    ErrorCode.UnhandledInstruction,
                    $"Case selector at AST index {children[0]} did not lower to an expression.");
            }

            // HLIR Case children are flat: [selector, label, arm, label, arm,
            // ..., (else)]. A branch with several labels repeats its arm once
            // per label, so the MLIR layer can test each label in turn.
            var caseChildren = new List<int> { selectorHlir };
            for (int i = 1; i < children.Length; i++)
            {
                if ((PascalAstNodeKind)astTree.GetKind(children[i]) == PascalAstNodeKind.CaseBranch)
                {
                    AppendCaseBranch(astTree, children[i], caseChildren);
                }
                else
                {
                    // The else arm: a Block of statements, lowered as one child.
                    int elseHlir = ProcessStatement(astTree, children[i]);
                    if (elseHlir < 0)
                    {
                        throw new GameVmException(
                            ErrorCode.UnhandledInstruction,
                            $"Case else arm at AST index {children[i]} did not lower to a statement.");
                    }
                    caseChildren.Add(elseHlir);
                }
            }

            return _builder.Add((byte)HlirNodeKind.Case, 0, 0, HlirPayloadKind.None, caseChildren.ToArray());
        }

        private void AppendCaseBranch(AstTree astTree, int branchIdx, List<int> caseChildren)
        {
            var branchChildren = astTree.Children(branchIdx);
            if (branchChildren.Length < 2)
            {
                throw new GameVmException(
                    ErrorCode.UnhandledInstruction,
                    $"Case branch at AST index {branchIdx} has no label or no statement; " +
                    "each branch needs at least one label and a statement.");
            }

            int armHlir = ProcessStatement(astTree, branchChildren[branchChildren.Length - 1]);
            if (armHlir < 0)
            {
                throw new GameVmException(
                    ErrorCode.UnhandledInstruction,
                    $"Case arm at AST index {branchChildren[branchChildren.Length - 1]} did not lower to a statement.");
            }

            for (int j = 0; j < branchChildren.Length - 1; j++)
            {
                caseChildren.Add(BuildCaseLabel(astTree, branchChildren[j]));
                caseChildren.Add(armHlir);
            }
        }

        /// <summary>
        /// Lowers a case label to its HLIR LiteralInt. Only integer constants
        /// lower: an unsigned literal, a registered named constant, or a signed
        /// constant the unary-minus folder resolves. Anything else (a string or
        /// character label, a non-constant expression) fails loudly here instead
        /// of reaching the MLIR layer as a comparison against a value the
        /// backend cannot classify.
        /// </summary>
        private int BuildCaseLabel(AstTree astTree, int labelIdx)
        {
            var labelNode = astTree[labelIdx];
            var labelKind = (PascalAstNodeKind)labelNode.Kind;
            // A UnaryOp label's payload is the operator character, not a
            // pool offset: resolving it through the pool reads unrelated
            // bytes as a string (and throws out of BitConverter when the
            // buffer is only a few bytes longer than the offset).
            string labelText = labelKind == PascalAstNodeKind.UnaryOp
                ? ((char)labelNode.Payload).ToString()
                : _pool.Resolve(labelNode.Payload);
            bool isIntegerConstant = labelKind switch
            {
                PascalAstNodeKind.LiteralInt => uint.TryParse(labelText, out _),
                PascalAstNodeKind.Identifier => _constantValues.ContainsKey(labelNode.Payload),
                PascalAstNodeKind.UnaryOp => (char)labelNode.Payload == '-' &&
                    astTree.Children(labelIdx).Length > 0 &&
                    ResolveConstantOperand(astTree[astTree.Children(labelIdx)[0]]).HasValue,
                _ => false,
            };
            if (!isIntegerConstant)
            {
                throw new GameVmException(
                    ErrorCode.UnhandledInstruction,
                    $"Case label '{labelText}' at AST index {labelIdx} is not an integer constant; " +
                    "case labels must be integer literals or named integer constants.");
            }

            if (labelKind == PascalAstNodeKind.Identifier)
            {
                // BuildExpression folds a named constant to a LiteralInt
                // carrying the raw VALUE as its payload, but a literal
                // label carries the pool offset of its decimal text, and
                // every downstream layer treats a LiteralInt payload as
                // that offset (the MLIR layer passes it through; the
                // backend resolves it through the pool). Intern the
                // value's text so a named label resolves exactly as the
                // equivalent literal label does.
                uint value = _constantValues[labelNode.Payload];
                return _builder.Add((byte)HlirNodeKind.LiteralInt, 0, _pool.Intern(value.ToString()), HlirPayloadKind.Immediate);
            }

            int labelHlir = BuildExpression(astTree, labelIdx);
            if (labelHlir < 0)
            {
                throw new GameVmException(
                    ErrorCode.UnhandledInstruction,
                    $"Case label '{labelText}' at AST index {labelIdx} did not lower to a literal.");
            }
            return labelHlir;
        }

        private int ProcessRepeatStatement(AstTree astTree, int stmtIdx)
        {
            var children = astTree.Children(stmtIdx);
            if (children.Length < 2) return -1;

            int bodyHlir = ProcessStatement(astTree, children[0]);
            int condHlir = BuildExpression(astTree, children[1]);
            if (bodyHlir < 0 || condHlir < 0) return -1;

            return _builder.Add((byte)HlirNodeKind.Repeat, 0, 0, HlirPayloadKind.None, bodyHlir, condHlir);
        }

        private int ProcessForStatement(AstTree astTree, int stmtIdx)
        {
            var children = astTree.Children(stmtIdx);
            if (children.Length < 4) return -1;

            uint direction = astTree[stmtIdx].Payload; // 0 = to, 1 = downto

            int varHlir = BuildExpression(astTree, children[0]);
            int initHlir = BuildExpression(astTree, children[1]);
            int finalHlir = BuildExpression(astTree, children[2]);
            int bodyHlir = ProcessStatement(astTree, children[3]);
            if (varHlir < 0 || initHlir < 0 || finalHlir < 0 || bodyHlir < 0) return -1;

            return _builder.Add((byte)HlirNodeKind.For, 0, direction, HlirPayloadKind.Immediate, varHlir, initHlir, finalHlir, bodyHlir);
        }

        private int ProcessReturnStatement(AstTree astTree, int stmtIdx)
        {
            var children = astTree.Children(stmtIdx);
            if (children.Length == 0)
                return _builder.Add((byte)HlirNodeKind.Return, 0, 0, HlirPayloadKind.None);

            int valueHlir = BuildExpression(astTree, children[0]);
            if (valueHlir < 0) return -1;

            return _builder.Add((byte)HlirNodeKind.Return, 0, 0, HlirPayloadKind.None, valueHlir);
        }

        private int ProcessMethodCall(AstTree astTree, int stmtIdx)
        {
            // The callee name rides in the node payload, not a child — a
            // zero-argument call (writeln;, TestProc;) legitimately has no
            // children and must still lower (Output for write/writeln, Call
            // otherwise). Discarding it here would silently drop the call.
            var children = astTree.Children(stmtIdx);

            uint nameOffset = astTree[stmtIdx].Payload;

            var argIndices = new List<int>();
            for (int i = 0; i < children.Length; i++)
            {
                int argHlir = BuildExpression(astTree, children[i]);
                if (argHlir >= 0)
                    argIndices.Add(argHlir);
            }

            // Built-in output procedures lower to a dedicated Output node
            // (payload 0 = write, 1 = writeln) so targets without a console
            // can reject them loudly instead of treating them as user calls
            // to an undeclared procedure.
            string callee = _pool.Resolve(nameOffset);
            if (string.Equals(callee, "write", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(callee, "writeln", StringComparison.OrdinalIgnoreCase))
            {
                uint outputPayload = string.Equals(callee, "writeln", StringComparison.OrdinalIgnoreCase) ? 1u : 0u;
                return _builder.Add((byte)HlirNodeKind.Output, 0, outputPayload, HlirPayloadKind.Immediate, argIndices.ToArray());
            }

            // The call targets the callable this scope binds the
            // name to: a nested callable's scoped identity, a
            // program-level callable's bare name. Callable bindings
            // are separate from identifier slots, so a call inside
            // a function to a nested callable sharing the function's
            // name reaches the nested callable while an assignment
            // to that name still names the result slot. A name no
            // scope binds as a callable (an undeclared callee the
            // analyzer reports) keeps its identifier resolution,
            // with a result-slot prefix stripped back to the
            // identity the declaration carries.
            uint targetOffset = ResolveCallableIdentity(nameOffset)
                ?? ResolveIdentifierSlot(nameOffset);
            string targetName = _pool.Resolve(targetOffset);
            const string RESULT_PREFIX = "__result$";
            if (targetName.StartsWith(RESULT_PREFIX, StringComparison.Ordinal))
                targetOffset = _pool.Intern(targetName.Substring(RESULT_PREFIX.Length));
            if (argIndices.Count == 0)
                return _builder.Add((byte)HlirNodeKind.Call, 0, targetOffset, HlirPayloadKind.PoolOffset);

            return _builder.Add((byte)HlirNodeKind.Call, 0, targetOffset, HlirPayloadKind.PoolOffset, argIndices.ToArray());
        }

        private int BuildExpression(AstTree astTree, int exprIdx)
        {
            if (exprIdx < 0 || exprIdx >= astTree.Count) return -1;

            var node = astTree[exprIdx];
            PascalAstNodeKind kind = (PascalAstNodeKind)node.Kind;

            switch (kind)
            {
                case PascalAstNodeKind.LiteralInt:
                    return _builder.Add((byte)HlirNodeKind.LiteralInt, 0, node.Payload, HlirPayloadKind.Immediate);
                case PascalAstNodeKind.LiteralString:
                    return _builder.Add((byte)HlirNodeKind.LiteralString, 0, node.Payload, HlirPayloadKind.PoolOffset);
                case PascalAstNodeKind.LiteralBool:
                    return _builder.Add((byte)HlirNodeKind.LiteralBool, 0, node.Payload, HlirPayloadKind.Immediate);
                case PascalAstNodeKind.Identifier:
                    if (_constantValues.TryGetValue(node.Payload, out uint constVal))
                    {
                        // Named constant: fold to its literal value. Intern
                        // the value as text, as the binary and unary folds do:
                        // the backend resolves a LiteralInt payload as a pool
                        // offset, so the raw value could name another pool
                        // entry and load a variable's address instead.
                        uint constOffset = _pool.Intern(constVal.ToString());
                        return _builder.Add((byte)HlirNodeKind.LiteralInt, 0, constOffset, HlirPayloadKind.Immediate);
                    }
                    // A parameter reference names the parameter's own
                    // (mangled) slot, never a same-named global's.
                    return _builder.Add((byte)HlirNodeKind.Identifier, 0,
                        ResolveIdentifierSlot(node.Payload), HlirPayloadKind.PoolOffset);
                case PascalAstNodeKind.BinaryOp:
                    return BuildBinaryOp(astTree, exprIdx);
                case PascalAstNodeKind.UnaryOp:
                    return BuildUnaryOp(astTree, exprIdx);
                case PascalAstNodeKind.MethodCall:
                    return ProcessMethodCall(astTree, exprIdx);
                default:
                    return -1;
            }
        }

        private int BuildBinaryOp(AstTree astTree, int exprIdx)
        {
            var children = astTree.Children(exprIdx);
            if (children.Length < 2) return -1;

            // Relational expressions (x <> 0, x = 0, ...) store the operator as a
            // third child node (opIdx); all other binary ops carry it in the payload.
            char op = children.Length >= 3
                ? (char)astTree[children[2]].Payload
                : (char)astTree[exprIdx].Payload;

            // Fold constant integer expressions (e.g. 1 + 2 -> 3) so the target
            // emits a single immediate load. Only the ops with an explicit
            // arm in FoldBinaryOp fold; every other op falls through to the
            // BinaryOp node below and is evaluated at run time.
            var leftNode = astTree[children[0]];
            var rightNode = astTree[children[1]];
            if ((PascalAstNodeKind)leftNode.Kind == PascalAstNodeKind.LiteralInt &&
                (PascalAstNodeKind)rightNode.Kind == PascalAstNodeKind.LiteralInt &&
                uint.TryParse(_pool.Resolve(leftNode.Payload), out uint leftVal) &&
                uint.TryParse(_pool.Resolve(rightNode.Payload), out uint rightVal) &&
                FoldBinaryOp(op, leftVal, rightVal) is uint folded)
            {
                // Intern the folded value so the MLIR/backend layers treat it as a
                // literal string (numeric) rather than a raw value or pool offset.
                uint foldedOffset = _pool.Intern(folded.ToString());
                return _builder.Add((byte)HlirNodeKind.LiteralInt, 0, foldedOffset, HlirPayloadKind.Immediate);
            }

            int leftHlir = BuildExpression(astTree, children[0]);
            int rightHlir = BuildExpression(astTree, children[1]);
            if (leftHlir < 0 || rightHlir < 0) return -1;

            return _builder.Add((byte)HlirNodeKind.BinaryOp, 0, (uint)op, HlirPayloadKind.Immediate, leftHlir, rightHlir);
        }

        /// <summary>
        /// Folds a constant integer binary operation. Returns null for any
        /// op without an explicit arm: those expressions must not fold, so
        /// they stay BinaryOp nodes and are evaluated at run time.
        /// </summary>
        private static uint? FoldBinaryOp(char op, uint leftVal, uint rightVal)
        {
            return op switch
            {
                '+' => leftVal + rightVal,
                '-' => leftVal - rightVal,
                '*' => leftVal * rightVal,
                '/' => rightVal != 0 ? leftVal / rightVal : 0,
                '%' => rightVal != 0 ? leftVal % rightVal : 0,
                '&' => leftVal & rightVal,
                '|' => leftVal | rightVal,
                '<' => leftVal < rightVal ? 1u : 0u,
#pragma warning disable S1135 // Scoped suppression: the TODO below marks a real future slice (issue #84), not a forgotten note.
                // TODO: fold arms for '>', '=', '<>', '<=', '>=' (encoded as '>', '=', '!', 'L', 'G').
                // They must fold to the correct 0/1 value; the old default arm folded them to 0
                // unconditionally, so `x := 3 > 2` assigned 0.
#pragma warning restore S1135
                _ => null,
            };
        }

        private int BuildUnaryOp(AstTree astTree, int exprIdx)
        {
            var children = astTree.Children(exprIdx);
            if (children.Length < 1) return -1;

            char op = (char)astTree[exprIdx].Payload;
            if (op != '-' && op != '!') return -1; // unary minus and `not` are the only unary ops the frontend produces

            // Constant-fold: -N becomes its 16-bit two's complement value,
            // `not N` its 8-bit complement, interned as decimal text like
            // every other integer literal in this pipeline. The minus fold
            // is 16-bit because integer values are 16-bit: -5 is 65531,
            // not 251. (`not` stays 8-bit: the variable complement is a
            // single-byte EOR and widening the literal fold alone would
            // make `not 12` disagree with `not y` for y = 12; widening
            // `not` end to end is a separate slice.)
            var operandNode = astTree[children[0]];

            // Logical `not` on a Boolean literal folds to the opposite Boolean
            // literal. The integer fold below would lower it through BitwiseNot,
            // which turns 1 into 0xFE — nonzero, so a branch condition on
            // `not true` would never fire its skip branch and the then-arm
            // would run although the condition is false.
            if (op == '!' && (PascalAstNodeKind)operandNode.Kind == PascalAstNodeKind.LiteralBool)
            {
                uint notValue = operandNode.Payload == 0 ? 1u : 0u;
                return _builder.Add((byte)HlirNodeKind.LiteralBool, 0, notValue, HlirPayloadKind.Immediate);
            }

            uint? constVal = ResolveConstantOperand(operandNode);
            if (constVal.HasValue)
            {
                uint folded = op == '-'
                    ? (65536 - (constVal.Value & 0xFFFF)) & 0xFFFF
                    : (~constVal.Value) & 0xFF;
                uint foldedOffset = _pool.Intern(folded.ToString());
                return _builder.Add((byte)HlirNodeKind.LiteralInt, 0, foldedOffset, HlirPayloadKind.Immediate);
            }

            int operandHlir = BuildExpression(astTree, children[0]);
            if (operandHlir < 0) return -1;

            return _builder.Add((byte)HlirNodeKind.UnaryOp, 0, (uint)op, HlirPayloadKind.Immediate, operandHlir);
        }

        /// <summary>
        /// Resolves an AST operand node to its constant integer value when it is a
        /// literal or a registered named constant. Returns null otherwise.
        /// </summary>
        private uint? ResolveConstantOperand(AstNode operandNode)
        {
            if ((PascalAstNodeKind)operandNode.Kind == PascalAstNodeKind.LiteralInt &&
                uint.TryParse(_pool.Resolve(operandNode.Payload), out uint literal))
                return literal;
            if ((PascalAstNodeKind)operandNode.Kind == PascalAstNodeKind.Identifier &&
                _constantValues.TryGetValue(operandNode.Payload, out uint named))
                return named;
            return null;
        }
    }
}
