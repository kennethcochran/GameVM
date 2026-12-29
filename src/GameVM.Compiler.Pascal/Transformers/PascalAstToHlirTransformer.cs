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
    ///    MethodDeclaration nodes (payload = name pool offset, child = body Block;
    ///    a function also carries a marked TypeDefinition leaf naming its declared
    ///    result type, which the element-write range proof reads).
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

        // The subrange separator shared by dimension and element bound
        // parsing; Split never mutates it, so a static readonly field
        // avoids allocating a fresh array per call (CA1861).
        private static readonly string[] SubrangeSeparator = { ".." };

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

        // Declared result type by declaring scope, innermost last,
        // parallel to _callableScopes: callable name -> resolved
        // result type, or null for a procedure. A call result is as
        // wide as its declared result type, so the element-write
        // range proof reads it exactly as it reads a variable's
        // declared type; the arguments never set that width.
        private readonly List<Dictionary<string, string?>> _callableResultTypeScopes = new();

        // Declared parameter types by declaring scope, innermost
        // last, parallel to _callableResultTypeScopes: callable
        // name -> its formal parameter types in declaration order.
        // A narrow parameter is trusted as byte-fitting inside the
        // body, so the argument entering it is checked at the call
        // exactly as an assignment to a narrow variable is.
        private readonly List<Dictionary<string, List<string?>>> _callableParameterTypeScopes = new();

        // Array shapes by declaring scope, innermost last, parallel to
        // _identifierScopes: source name -> shape, or null for a name
        // this scope declares as something other than an array (a
        // scalar local shadowing an outer array must not let an
        // indexed access resolve to the outer array's shape). A shape
        // registers when its declaration is reached in walk order,
        // like callable bindings, so visibility matches the analyzer.
        private readonly List<Dictionary<string, ArrayShape?>> _arrayScopes = new();

        // Declared type text by declaring scope, innermost last,
        // parallel to _arrayScopes: source name -> resolved type,
        // or null for a name this scope declares without a known
        // scalar type (a constant, a callable result, an array).
        // The element-write range proof reads it: a value whose
        // declared type may leave the one byte an element reserves
        // stores through a checked conversion, never its low byte.
        private readonly List<Dictionary<string, string?>> _variableTypeScopes = new();

        // Type aliases by declaring scope, innermost last, parallel
        // to _variableTypeScopes: alias name -> the underlying type
        // text it resolved to at its definition, or null for a
        // definition with no scalar underlying type (an enumerated
        // or structured type). An alias captures its target's
        // binding where it is defined, as the semantic analyzer
        // resolves it, so a later local type shadowing the target
        // name cannot retroactively change what the alias means —
        // and a variable or parameter declared through the alias
        // records the underlying width, never the alias name.
        private readonly List<Dictionary<string, string?>> _typeAliasScopes = new();

        /// <summary>The layout of a declared array: each dimension's
        /// bounds in source order, the element size in bytes, and the
        /// total storage the declaration reserves.</summary>
        private sealed class ArrayShape
        {
            public ArrayShape(
                (long Lower, long Upper)[] dimensions, int elementSize, int totalBytes, string elementType)
            {
                Dimensions = dimensions;
                ElementSize = elementSize;
                TotalBytes = totalBytes;
                ElementType = elementType;
            }

            public (long Lower, long Upper)[] Dimensions { get; }
            public int ElementSize { get; }
            public int TotalBytes { get; }
            public string ElementType { get; }
        }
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
            _callableResultTypeScopes.Clear();
            _callableParameterTypeScopes.Clear();
            _arrayScopes.Clear();
            _variableTypeScopes.Clear();
            _typeAliasScopes.Clear();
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
            var parameterTypes = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var parameterHlir = new List<int>();
            CollectHeaderDeclarations(
                astTree, fnChildren, callableIdentity, scope, parameterTypes, parameterHlir);
            // The result variable carries the declared result type
            // in the body's variable-type scope, exactly as a
            // parameter carries its type, so assigning the result
            // is checked like assigning any variable of that type.
            // A parameter of the same name wins the scope instead
            // (AddResultVariableShadow), and then no result type is
            // seeded over the parameter's.
            bool hasResultVariable = !isProgramEntry &&
                (astTree[fnIdx].Flags & (ushort)PascalAstNodeMarkers.Function) != 0 &&
                !scope.ContainsKey(callableName);
            AddResultVariableShadow(astTree, fnIdx, isProgramEntry, callableName, callableIdentity, scope);
            CollectDeclarationShadows(astTree, fnIdx, bodyIdx, isProgramEntry, callableIdentity, scope);
            int bodyHlir = BuildCallableBody(
                astTree, bodyIdx, isProgramEntry, callableIdentity, scope, parameterTypes,
                hasResultVariable
                    ? new ResultVariable(callableName, DeclaredResultType(astTree, fnIdx))
                    : null);

            uint nameOffset = astTree[fnIdx].Payload;

            // Register the function symbol under its source name. The
            // scoped identity is the name lowering uses below.
            SymbolId fnSymbolId = _symbolBuilder.Add(
                nameOffset, SymbolKind.Function, 0, (uint)_currentContextId,
                0, 0, 0, StorageClass.Global);
            int fnContextId = _contextBuilder.Add((uint)_currentContextId, (uint)fnSymbolId.Value, ContextKind.Function);

            RegisterHeaderSymbols(astTree, fnChildren, (uint)fnContextId);

            // HLIR FunctionDeclaration children: the formal parameters as
            // Identifiers, then the body last — the shape the MLIR
            // transformer reads to assign argument values to parameter
            // slots at each call site.
            parameterHlir.Add(bodyHlir);
            int functionHlir = _builder.Add((byte)HlirNodeKind.FunctionDeclaration, 0, identityOffset, HlirPayloadKind.PoolOffset, parameterHlir.ToArray());

            RestoreConstants(savedConstants);

            return functionHlir;
        }

        private void CollectHeaderDeclarations(
            AstTree astTree, ReadOnlySpan<int> fnChildren, string callableIdentity,
            Dictionary<string, uint> scope,
            Dictionary<string, string?> parameterTypes,
            List<int> parameterHlir)
        {
            for (int i = 0; i < fnChildren.Length - 1; i++)
            {
                int childIdx = fnChildren[i];
                PascalAstNodeKind kind = (PascalAstNodeKind)astTree.GetKind(childIdx);
                if (kind == PascalAstNodeKind.ConstantDefinition)
                    RegisterConstant(astTree, childIdx);
                else if (kind == PascalAstNodeKind.FunctionParameter)
                    CollectParameter(
                        astTree, childIdx, callableIdentity, scope, parameterTypes, parameterHlir);
            }
        }

        private void CollectParameter(
            AstTree astTree, int childIdx, string callableIdentity,
            Dictionary<string, uint> scope,
            Dictionary<string, string?> parameterTypes,
            List<int> parameterHlir)
        {
            string paramName = _pool.Resolve(astTree[childIdx].Payload);
            RemoveShadowedConstantByName(paramName);
            uint slotOffset = _pool.Intern(
                $"__param${callableIdentity.ToLowerInvariant()}${paramName.ToLowerInvariant()}");
            scope[paramName] = slotOffset;
            var paramChildren = astTree.Children(childIdx);
            parameterTypes[paramName] = paramChildren.Length > 0
                ? ResolveDeclaredTypeText(
                    _pool.Resolve(astTree[paramChildren[0]].Payload))
                : null;
            parameterHlir.Add(_builder.Add(
                (byte)HlirNodeKind.Identifier, 0, slotOffset, HlirPayloadKind.PoolOffset));
        }

        // A function's result variable: the name its body assigns to
        // and that name's declared type, present or absent together.
        private readonly record struct ResultVariable(string Name, string? DeclaredType);

        private int BuildCallableBody(
            AstTree astTree, int bodyIdx, bool isProgramEntry, string callableIdentity,
            Dictionary<string, uint> scope, Dictionary<string, string?> parameterTypes,
            ResultVariable? resultVariable)
        {
            var callableScope = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            // Every name this callable declares shadows an outer array
            // of the same name until its own declaration registers a
            // shape (or confirms the shadow) in walk order.
            var arrayScope = new Dictionary<string, ArrayShape?>(StringComparer.OrdinalIgnoreCase);
            var variableTypeScope = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (string declaredName in scope.Keys)
            {
                arrayScope[declaredName] = null;
                variableTypeScope[declaredName] =
                    parameterTypes.TryGetValue(declaredName, out string? paramType)
                        ? paramType
                        : null;
            }
            if (resultVariable is { } result)
                variableTypeScope[result.Name] = result.DeclaredType;
            _arrayScopes.Add(arrayScope);
            _variableTypeScopes.Add(variableTypeScope);
            _typeAliasScopes.Add(
                new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase));
            _identifierScopes.Add(scope);
            _callableScopes.Add(callableScope);
            _callableScopeContexts.Add((isProgramEntry, callableIdentity));
            _callableResultTypeScopes.Add(
                new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase));
            _callableParameterTypeScopes.Add(
                new Dictionary<string, List<string?>>(StringComparer.OrdinalIgnoreCase));
            int bodyHlir;
            try
            {
                bodyHlir = BuildBlock(astTree, bodyIdx);
            }
            finally
            {
                _arrayScopes.RemoveAt(_arrayScopes.Count - 1);
                _variableTypeScopes.RemoveAt(_variableTypeScopes.Count - 1);
                _typeAliasScopes.RemoveAt(_typeAliasScopes.Count - 1);
                _identifierScopes.RemoveAt(_identifierScopes.Count - 1);
                _callableScopes.RemoveAt(_callableScopes.Count - 1);
                _callableScopeContexts.RemoveAt(_callableScopeContexts.Count - 1);
                _callableResultTypeScopes.RemoveAt(_callableResultTypeScopes.Count - 1);
                _callableParameterTypeScopes.RemoveAt(_callableParameterTypeScopes.Count - 1);
            }

            if (isProgramEntry)
                return bodyHlir;

            // Pascal procedures return by reaching the end of their block.
            // Append the implicit Return the HLIR contract expects at the
            // end of a callable body: HlirTreeToMlirTransformer flags a
            // Return inside a nested function CalleeReturn, so the backend
            // emits a real RTS for the JSR caller. The program entry must
            // NOT get one — its return is the halt loop, not an RTS.
            int returnHlir = _builder.Add((byte)HlirNodeKind.Return, 0, 0, HlirPayloadKind.None);
            return _builder.Add(
                (byte)HlirNodeKind.Block, 0, 0, HlirPayloadKind.None, bodyHlir, returnHlir);
        }

        private void RegisterHeaderSymbols(AstTree astTree, ReadOnlySpan<int> fnChildren, uint parentCtx)
        {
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
        }

        private void RestoreConstants(Dictionary<uint, uint> savedConstants)
        {
            _constantValues.Clear();
            foreach (var pair in savedConstants)
                _constantValues[pair.Key] = pair.Value;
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
            {
                callableScope[name] = identityOffset;
                _callableResultTypeScopes[_callableResultTypeScopes.Count - 1][name] =
                    DeclaredResultType(astTree, declIdx);
                _callableParameterTypeScopes[_callableParameterTypeScopes.Count - 1][name] =
                    DeclaredParameterTypes(astTree, declIdx);
            }
            var identifierScope = _identifierScopes[_identifierScopes.Count - 1];
            if (!identifierScope.ContainsKey(name))
                identifierScope[name] = identityOffset;
            var arrayScope = _arrayScopes[_arrayScopes.Count - 1];
            if (!arrayScope.ContainsKey(name))
                arrayScope[name] = null;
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

        /// <summary>The declared result type a function declaration carries
        /// as its marked TypeDefinition leaf, resolved through the
        /// type aliases visible at the declaration. Null for a
        /// procedure, which has no result to store.</summary>
        private string? DeclaredResultType(AstTree astTree, int declIdx)
        {
            foreach (int childIdx in astTree.Children(declIdx))
            {
                if ((PascalAstNodeKind)astTree.GetKind(childIdx) ==
                        PascalAstNodeKind.TypeDefinition &&
                    (astTree[childIdx].Flags &
                     (ushort)PascalAstNodeMarkers.FunctionResult) != 0)
                {
                    return ResolveDeclaredTypeText(
                        _pool.Resolve(astTree[childIdx].Payload));
                }
            }
            return null;
        }

        /// <summary>The declared parameter types a callable
        /// declaration carries, in declaration order, each resolved
        /// through the type aliases visible at the declaration —
        /// the types call arguments are checked against.</summary>
        private List<string?> DeclaredParameterTypes(AstTree astTree, int declIdx)
        {
            var types = new List<string?>();
            foreach (int childIdx in astTree.Children(declIdx))
            {
                if ((PascalAstNodeKind)astTree.GetKind(childIdx) !=
                        PascalAstNodeKind.FunctionParameter)
                    continue;
                var paramChildren = astTree.Children(childIdx);
                types.Add(paramChildren.Length > 0
                    ? ResolveDeclaredTypeText(
                        _pool.Resolve(astTree[paramChildren[0]].Payload))
                    : null);
            }
            return types;
        }

        /// <summary>The declared parameter types of the innermost
        /// visible callable of the name, mirroring how a call
        /// resolves to its declaration. Null when no visible scope
        /// declares a callable of that name.</summary>
        private List<string?>? LookupCallableParameterTypes(string name)
        {
            for (int i = _callableParameterTypeScopes.Count - 1; i >= 0; i--)
            {
                if (_callableParameterTypeScopes[i].TryGetValue(name, out List<string?>? types))
                    return types;
            }
            return null;
        }

        /// <summary>The declared result type of the innermost visible
        /// callable of the name, mirroring how a call resolves to
        /// its declaration. Null when no visible callable is a
        /// function of that name.</summary>
        private string? LookupCallableResultType(string name)
        {
            for (int i = _callableResultTypeScopes.Count - 1; i >= 0; i--)
            {
                if (_callableResultTypeScopes[i].TryGetValue(name, out string? typeText))
                    return typeText;
            }
            return null;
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
                case PascalAstNodeKind.VariableDeclaration:
                    return ProcessVariableDeclaration(astTree, stmtIdx);
                case PascalAstNodeKind.ConstantDefinition:
                    // Constant definitions are hoisted into the body block by the
                    // visitor, so register the name and value before use.
                    RegisterConstant(astTree, stmtIdx);
                    ShadowArrayShape(astTree, stmtIdx);
                    RegisterConstantSymbol(astTree, stmtIdx, (uint)_currentContextId);
                    return _builder.Add((byte)HlirNodeKind.Nop, 0, 0, HlirPayloadKind.None);
                case PascalAstNodeKind.TypeDefinition:
                    // A type definition is a declaration only and no
                    // code is emitted for it, but its alias binding
                    // registers here, in walk order: a variable or
                    // parameter declared through the alias records
                    // the underlying type's width. It must not fall
                    // through to the expression-statement path, which
                    // would lower the declared name's Identifier
                    // child as a variable read.
                    RegisterTypeAlias(astTree, stmtIdx);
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

            // An array declaration reserves its whole extent: the HLIR
            // payload carries the byte count so MLIR can reserve the
            // storage at the declaration point. A scalar carries 0 and
            // keeps the width-inferred single declaration assign.
            string varName = _pool.Resolve(nameOffset);
            string typeText = typeOffset != 0 ? _pool.Resolve(typeOffset) : string.Empty;
            ArrayShape? shape = ParseArrayShape(typeText, varName);
            if (_arrayScopes.Count > 0)
                _arrayScopes[_arrayScopes.Count - 1][varName] = shape;
            if (_variableTypeScopes.Count > 0)
                _variableTypeScopes[_variableTypeScopes.Count - 1][varName] =
                    shape == null && typeText.Length > 0
                        ? ResolveDeclaredTypeText(typeText)
                        : null;

            int idHlir = _builder.Add((byte)HlirNodeKind.Identifier, 0, ResolveIdentifierSlot(nameOffset), HlirPayloadKind.PoolOffset);
            int typeHlir = _builder.Add((byte)HlirNodeKind.TypeReference, 0, typeOffset, HlirPayloadKind.PoolOffset);

            return _builder.Add((byte)HlirNodeKind.VariableDeclaration, 0,
                shape != null ? (uint)shape.TotalBytes : 0,
                shape != null ? HlirPayloadKind.Immediate : HlirPayloadKind.None,
                idHlir, typeHlir);
        }

        private void RegisterVariableSymbol(AstTree astTree, int varDeclIdx, uint scopeId)
        {
            var children = astTree.Children(varDeclIdx);
            if (children.Length < 1) return;

            uint nameOffset = astTree[children[0]].Payload;
            uint typeOffset = children.Length > 1 ? astTree[children[1]].Payload : 0;

            _symbolBuilder.Add(nameOffset, SymbolKind.Variable, typeOffset, scopeId, 0, 0, 0, StorageClass.Local);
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

            // The innermost declaration wins, case-insensitively:
            // a procedure-local `n` shadows a program-level `N`,
            // whose differently cased key would otherwise stay in
            // the map and could be selected first by a
            // case-insensitive lookup (an array bound reserving
            // the outer extent). The enclosing binding returns
            // when ProcessFunction restores its snapshot.
            RemoveShadowedConstantByName(_pool.Resolve(nameOffset));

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
            RejectTooWideElementConstant(astTree, targetIdx, valueIdx);
            int targetHlir = BuildExpression(astTree, targetIdx);
            int? charValueHlir = BuildCharElementValue(astTree, targetIdx, valueIdx);
            int valueHlir = charValueHlir ?? BuildExpression(astTree, valueIdx);
            if (targetHlir < 0 || valueHlir < 0) return -1;
            if (charValueHlir == null &&
                NeedsCheckedElementConversion(astTree, targetIdx, valueIdx))
            {
                valueHlir = WrapCheckedConversion(valueHlir, 0, 255);
            }
            else if (charValueHlir == null)
            {
                valueHlir = WrapScalarDestinationConversion(
                    astTree, targetIdx, valueIdx, valueHlir);
            }
            return _builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, targetHlir, valueHlir);
        }

        /// <summary>An element reserves one byte, so a constant value
        /// outside one byte assigned to an element fails loudly
        /// instead of silently truncating to its low byte. The value
        /// is what matters, not its spelling: a folded sum or a named
        /// constant is as constant as a literal, and a unary minus
        /// whose result fits is not too wide. Wider-than-byte element
        /// storage needs its own slice.</summary>
        private void RejectTooWideElementConstant(AstTree astTree, int targetIdx, int valueIdx)
        {
            if ((PascalAstNodeKind)astTree.GetKind(targetIdx) != PascalAstNodeKind.IndexedAccess)
                return;
            if (TryEvaluateConstant(astTree, valueIdx, out long value) &&
                (value < 0 || value > 255))
            {
                throw new GameVmException(
                    ErrorCode.UnhandledInstruction,
                    "A constant outside 0..255 cannot be stored in a one-byte array " +
                    "element; wider-than-byte element storage is not supported yet, " +
                    "and storing the low byte would silently change the value.");
            }
        }

        /// <summary>An element reserves one byte, so a value that
        /// may leave 0..255 — drawn from a variable, parameter, or
        /// function result whose declared type (resolved through
        /// any type alias) is wider than one byte, or computed by
        /// arithmetic whose provable range can leave the interval
        /// (<c>a[0] := a[1] + a[2]</c> with 200 and 100 stored) —
        /// is stored through a checked conversion: it stores whole
        /// when the runtime value fits and fails loudly when it
        /// does not, instead of silently keeping its low byte or
        /// being rejected for a value it may never hold. A value
        /// provably inside the interval — a Byte, Char, or Boolean
        /// source, a 0..255 subrange, an element read, a comparison
        /// result, a masked or halved computed result — needs no
        /// check: proof eliminates it. That proof is enforced, not
        /// assumed: every write into such a destination (scalar
        /// assignment, a call argument entering a parameter, a
        /// function-result assignment, a for-loop bound) stores
        /// through its own checked conversion when the value may
        /// leave the declared interval, so a narrow variable can
        /// never be holding a wide value for this write to trust.
        /// An unknown range proves nothing, so it is checked.
        /// Wider-than-byte element storage needs its own slice.</summary>
        private bool NeedsCheckedElementConversion(
            AstTree astTree, int targetIdx, int valueIdx)
        {
            if ((PascalAstNodeKind)astTree.GetKind(targetIdx) != PascalAstNodeKind.IndexedAccess)
                return false;
            return !TryProvableRange(astTree, valueIdx, out long lower, out long upper)
                || lower < 0 || upper > 255;
        }

        /// <summary>Wraps a value in an HLIR checked conversion to
        /// the destination interval [lower, upper]: the IR carries
        /// the conversion as language-agnostic data (value plus
        /// interval), and lowering implements the runtime check.
        /// The bounds travel as literal children so the interval is
        /// explicit data, never a width a backend guesses.</summary>
        private int WrapCheckedConversion(int valueHlir, long lower, long upper)
        {
            int lowerHlir = _builder.Add(
                (byte)HlirNodeKind.LiteralInt, 0,
                _pool.Intern(lower.ToString()), HlirPayloadKind.Immediate);
            int upperHlir = _builder.Add(
                (byte)HlirNodeKind.LiteralInt, 0,
                _pool.Intern(upper.ToString()), HlirPayloadKind.Immediate);
            return _builder.Add(
                (byte)HlirNodeKind.CheckedConvert, 0, 0, HlirPayloadKind.None,
                valueHlir, lowerHlir, upperHlir);
        }

        /// <summary>A scalar destination whose declared interval
        /// lies inside one byte — Byte, Char, Boolean, a subrange
        /// of 0..255, through any alias — holds only that interval:
        /// a value that may leave it stores through a checked
        /// conversion to the interval, exactly as an element store
        /// does. This is what makes the declared type proof the
        /// element write relies on: without it, <c>b := x</c> with
        /// x = 300 leaves 300 in b's wider storage and the later
        /// <c>a[0] := b</c> silently keeps only its low byte. The
        /// destination is a variable or parameter of the name, or
        /// an enclosing function's result variable. A wider
        /// declared interval has no checked lowering yet and is
        /// never trusted as byte-fitting proof, so it is left
        /// unchecked here and checked where it narrows.</summary>
        private int WrapScalarDestinationConversion(
            AstTree astTree, int targetIdx, int valueIdx, int valueHlir)
        {
            if ((PascalAstNodeKind)astTree.GetKind(targetIdx) != PascalAstNodeKind.Identifier)
                return valueHlir;
            string name = _pool.Resolve(astTree[targetIdx].Payload);
            return WrapDestinationConversion(
                astTree, valueIdx, valueHlir, LookupVariableType(name));
        }

        /// <summary>Wraps a value entering a destination of the
        /// given declared type in a checked conversion to its
        /// interval, unless the value provably stays inside it.
        /// Shared by scalar assignment, call arguments entering a
        /// parameter, and for-loop bounds entering the control
        /// variable — every write that could break the proof a
        /// narrow declared type is later trusted for.</summary>
        private int WrapDestinationConversion(
            AstTree astTree, int valueIdx, int valueHlir, string? typeText)
        {
            if (!TryDeclaredRange(typeText, out long lower, out long upper) ||
                lower < 0 || upper > 255)
                return valueHlir;
            if ((PascalAstNodeKind)astTree.GetKind(valueIdx) ==
                    PascalAstNodeKind.LiteralString)
            {
                // A string literal is not exempt from the
                // destination check: '300' stored into a Byte
                // would leave a wide value in narrow storage for
                // a later element write to truncate silently, and
                // any other literal reaches lowering as a slot
                // named after its text. The one shape a narrow
                // destination legitimately holds is a single
                // character in a Char.
                string text = _pool.Resolve(astTree[valueIdx].Payload)
                    .Replace("''", "'");
                bool isChar = string.Equals(
                    PascalTypeText.StripComments(typeText!).Trim(),
                    "char", StringComparison.OrdinalIgnoreCase);
                if (isChar && text.Length == 1 && text[0] <= 255)
                    return valueHlir;
                throw new GameVmException(
                    ErrorCode.UnhandledInstruction,
                    $"A string literal '{text}' cannot be stored in a " +
                    $"destination declared {lower}..{upper}; only a " +
                    "single character fits a Char destination.");
            }
            if (TryProvableRange(astTree, valueIdx, out long valueLower, out long valueUpper) &&
                valueLower >= lower && valueUpper <= upper)
                return valueHlir;
            // A constant provably outside the interval can never
            // fit, so it is a compile-time diagnostic, as at an
            // element write — there is no runtime value for a
            // checked conversion to decide on.
            if (TryEvaluateConstant(astTree, valueIdx, out long constant) &&
                (constant < lower || constant > upper))
            {
                throw new GameVmException(
                    ErrorCode.UnhandledInstruction,
                    $"A constant outside {lower}..{upper} cannot be stored in a " +
                    "destination declared with that interval; storing it would " +
                    "silently change the value.");
            }
            return WrapCheckedConversion(valueHlir, lower, upper);
        }

        /// <summary>The range an expression's value provably stays
        /// inside, from declared types, element reads, comparison
        /// results, constants, and a call's declared result type.
        /// False when any part is unknown (an unresolvable name):
        /// an unknown range proves nothing either way.</summary>
        private bool TryProvableRange(
            AstTree astTree, int exprIdx, out long lower, out long upper)
        {
            lower = 0;
            upper = 0;
            if (TryEvaluateConstant(astTree, exprIdx, out long constant))
            {
                lower = constant;
                upper = constant;
                return true;
            }
            PascalAstNodeKind kind = (PascalAstNodeKind)astTree.GetKind(exprIdx);
            if (kind == PascalAstNodeKind.IndexedAccess)
            {
                upper = 255;
                return true;
            }
            if (IsComparison(astTree, exprIdx) ||
                kind == PascalAstNodeKind.LiteralBool)
            {
                upper = 1;
                return true;
            }
            return kind switch
            {
                PascalAstNodeKind.Identifier =>
                    TryDeclaredRange(
                        LookupVariableType(_pool.Resolve(astTree[exprIdx].Payload)) ??
                        LookupCallableResultType(_pool.Resolve(astTree[exprIdx].Payload)),
                        out lower, out upper),
                PascalAstNodeKind.MethodCall =>
                    TryDeclaredRange(
                        LookupCallableResultType(_pool.Resolve(astTree[exprIdx].Payload)),
                        out lower, out upper),
                PascalAstNodeKind.UnaryOp =>
                    TryUnaryRange(astTree, exprIdx, out lower, out upper),
                PascalAstNodeKind.BinaryOp =>
                    TryBinaryRange(astTree, exprIdx, out lower, out upper),
                _ => false,
            };
        }

        private static bool TryDeclaredRange(
            string? typeText, out long lower, out long upper)
        {
            lower = 0;
            upper = 255;
            if (typeText == null)
                return false;
            string type = PascalTypeText.StripComments(typeText)
                .Trim().ToLowerInvariant();
            if (type is "byte" or "char")
                return true;
            if (type == "boolean")
            {
                upper = 1;
                return true;
            }
            string[] bounds = type.Split(SubrangeSeparator, StringSplitOptions.None);
            return bounds.Length == 2 &&
                   long.TryParse(bounds[0].Trim(), out lower) &&
                   long.TryParse(bounds[1].Trim(), out upper);
        }

        private bool TryUnaryRange(
            AstTree astTree, int exprIdx, out long lower, out long upper)
        {
            lower = 0;
            upper = 0;
            var children = astTree.Children(exprIdx);
            if (children.Length < 1 ||
                !TryProvableRange(astTree, children[0], out long lo, out long hi))
                return false;
            char op = (char)astTree[exprIdx].Payload;
            if (op == '-')
            {
                lower = SaturatingNegate(hi);
                upper = SaturatingNegate(lo);
                return true;
            }
            if (op == '!')
            {
                // `not` complements in value position: the result
                // is the 16-bit complement of the operand, not a
                // logical negation confined to the operand's
                // range — `not (x = 0)` is 65534 or 65535, not
                // 0 or 1. An operand range outside the 16-bit
                // value space complements to somewhere in it.
                if (lo >= 0 && hi <= 65535)
                {
                    lower = 65535 - hi;
                    upper = 65535 - lo;
                }
                else
                {
                    upper = 65535;
                }
                return true;
            }
            return false;
        }

        private bool TryBinaryRange(
            AstTree astTree, int exprIdx, out long lower, out long upper)
        {
            lower = 0;
            upper = 0;
            var children = astTree.Children(exprIdx);
            if (children.Length < 2 ||
                !TryProvableRange(astTree, children[0], out long loL, out long hiL) ||
                !TryProvableRange(astTree, children[1], out long loR, out long hiR))
                return false;
            char op = children.Length >= 3
                ? (char)astTree[children[2]].Payload
                : (char)astTree[exprIdx].Payload;
            switch (op)
            {
                case '+':
                    lower = SaturatingAdd(loL, loR);
                    upper = SaturatingAdd(hiL, hiR);
                    return true;
                case '-':
                    lower = SaturatingAdd(loL, SaturatingNegate(hiR));
                    upper = SaturatingAdd(hiL, SaturatingNegate(loR));
                    return true;
                case '*':
                    long[] products =
                    {
                        SaturatingMultiply(loL, loR), SaturatingMultiply(loL, hiR),
                        SaturatingMultiply(hiL, loR), SaturatingMultiply(hiL, hiR),
                    };
                    lower = products.Min();
                    upper = products.Max();
                    return true;
                case '/' when loL >= 0 && loR > 0:
                    lower = loL / hiR;
                    upper = hiL / loR;
                    return true;
                case '%' when loL >= 0 && loR > 0:
                    upper = Math.Min(hiL, hiR - 1);
                    return true;
                case '&' when loL >= 0 && loR >= 0:
                    upper = Math.Min(hiL, hiR);
                    return true;
                case '|' when loL >= 0 && loR >= 0:
                    upper = BitMaskBound(Math.Max(hiL, hiR));
                    return true;
                default:
                    return false;
            }
        }

        // Range arithmetic saturates instead of wrapping: a wrapped
        // bound could claim a wide result fits one byte and skip
        // the checked conversion that guards the store.
        private static long SaturatingNegate(long value) =>
            value == long.MinValue ? long.MaxValue : -value;

        private static long SaturatingAdd(long left, long right)
        {
            try
            {
                return checked(left + right);
            }
            catch (OverflowException)
            {
                return left > 0 ? long.MaxValue : long.MinValue;
            }
        }

        private static long SaturatingMultiply(long left, long right)
        {
            try
            {
                return checked(left * right);
            }
            catch (OverflowException)
            {
                return (left > 0) == (right > 0) ? long.MaxValue : long.MinValue;
            }
        }

        private static long BitMaskBound(long value)
        {
            // At or above 2^62 the mask bound is every bit set.
            // Doubling past there saturates at the maximum long,
            // and a saturated value would keep the loop below
            // running forever, so saturation is handled here.
            if (value >= 1L << 62)
                return long.MaxValue;
            long bound = 1;
            while (bound <= value)
                bound = SaturatingAdd(bound, bound);
            return bound - 1;
        }

        private static bool IsComparison(AstTree astTree, int exprIdx)
        {
            if ((PascalAstNodeKind)astTree.GetKind(exprIdx) != PascalAstNodeKind.BinaryOp)
                return false;
            var children = astTree.Children(exprIdx);
            // A relational expression carries its operator in a
            // third child; every other binary op carries it in the
            // payload. '<=' and '>=' arrive encoded as 'L' and 'G',
            // '<>' as '!'.
            return children.Length >= 3 &&
                (char)astTree[children[2]].Payload is
                    '=' or '!' or '<' or '>' or 'L' or 'G';
        }

        /// <summary>The declared type text a name resolves to: the
        /// innermost scope declaring the name decides, exactly as
        /// array shapes resolve. Null when that declaration carries
        /// no known scalar type.</summary>
        private string? LookupVariableType(string name) =>
            TryLookupVariableType(name, out string? typeText) ? typeText : null;

        /// <summary>As <see cref="LookupVariableType"/>, but reports
        /// whether any scope declares the name at all, so a caller
        /// can tell an undeclared name from a declared one with no
        /// known scalar type (an array, a constant).</summary>
        private bool TryLookupVariableType(string name, out string? typeText)
        {
            for (int i = _variableTypeScopes.Count - 1; i >= 0; i--)
            {
                if (_variableTypeScopes[i].TryGetValue(name, out typeText))
                    return true;
            }
            typeText = null;
            return false;
        }

        /// <summary>Registers a type definition's alias binding in
        /// the innermost scope: the first child is the declared
        /// name, the rest carry the underlying type in the shape
        /// the visitor emits — a bare TypeDefinition leaf naming
        /// the underlying type for an alias, two bound constants
        /// for a subrange, member identifiers for an enumerated
        /// type, nothing for a structured type. An alias resolves
        /// through the bindings visible here, at its definition,
        /// so an alias of an alias records the terminal type and
        /// a subrange records its bounds; anything else records
        /// no scalar type, so it is never known-wide.</summary>
        private void RegisterTypeAlias(AstTree astTree, int defIdx)
        {
            var children = astTree.Children(defIdx);
            if (children.Length < 1 || _typeAliasScopes.Count == 0)
                return;
            string name = _pool.Resolve(astTree[children[0]].Payload);
            if (name.Length == 0)
                return;
            _typeAliasScopes[_typeAliasScopes.Count - 1][name] =
                UnderlyingTypeText(astTree, children);
        }

        private string? UnderlyingTypeText(
            AstTree astTree, ReadOnlySpan<int> children)
        {
            for (int i = 1; i < children.Length; i++)
            {
                if ((PascalAstNodeKind)astTree.GetKind(children[i]) ==
                    PascalAstNodeKind.TypeDefinition)
                {
                    return ResolveDeclaredTypeText(
                        _pool.Resolve(astTree[children[i]].Payload));
                }
            }
            if (children.Length == 3 &&
                TrySubrangeBoundValue(astTree, children[1], out long lower) &&
                TrySubrangeBoundValue(astTree, children[2], out long upper))
            {
                return $"{lower}..{upper}";
            }
            return null;
        }

        /// <summary>The value of a subrange bound as the visitor
        /// emits it: an integer bound carries its value as the
        /// LiteralInt payload itself (not a pool offset), a signed
        /// bound wraps it in a UnaryOp, and a named bound is an
        /// Identifier naming a constant. False for anything else —
        /// an enumerated member, a character bound — which carries
        /// no integer width.</summary>
        private bool TrySubrangeBoundValue(
            AstTree astTree, int boundIdx, out long value)
        {
            var node = astTree[boundIdx];
            value = node.Payload;
            switch ((PascalAstNodeKind)node.Kind)
            {
                case PascalAstNodeKind.LiteralInt:
                    return true;
                case PascalAstNodeKind.Identifier:
                    return TryNamedConstantValue(
                        _pool.Resolve(node.Payload), out value);
                case PascalAstNodeKind.UnaryOp:
                    return TrySignedBoundValue(astTree, boundIdx, out value);
                default:
                    return false;
            }
        }

        private bool TrySignedBoundValue(
            AstTree astTree, int boundIdx, out long value)
        {
            value = 0;
            var children = astTree.Children(boundIdx);
            if (children.Length < 1 ||
                !TrySubrangeBoundValue(astTree, children[0], out long operand))
                return false;
            char op = (char)astTree[boundIdx].Payload;
            if (op == '-')
                value = -operand;
            else if (op == '+')
                value = operand;
            else
                return false;
            return true;
        }

        private bool TryNamedConstantValue(string name, out long value)
        {
            uint? found = _constantValues
                .Where(pair => string.Equals(
                    _pool.Resolve(pair.Key), name,
                    StringComparison.OrdinalIgnoreCase))
                .Select(pair => (uint?)pair.Value)
                .FirstOrDefault();
            value = found ?? 0;
            return found.HasValue;
        }

        /// <summary>The type text a declaration records: a plain
        /// name that a visible type definition binds resolves to
        /// that definition's underlying type; anything else — a
        /// built-in name, an inline type form — records as
        /// written.</summary>
        private string? ResolveDeclaredTypeText(string typeText)
        {
            string name = PascalTypeText.StripComments(typeText).Trim();
            if (!IsTypeNameReference(name))
                return typeText;
            for (int i = _typeAliasScopes.Count - 1; i >= 0; i--)
            {
                if (_typeAliasScopes[i].TryGetValue(name, out string? underlying))
                    return underlying;
            }
            return typeText;
        }

        private static bool IsTypeNameReference(string typeText)
        {
            return typeText.Length > 0 && !char.IsDigit(typeText[0]) &&
                   typeText.All(c => char.IsLetterOrDigit(c) || c == '_');
        }

        // The constant operators the range check evaluates, in source
        // arithmetic — never wrapped to the target width, so a value
        // that would truncate stays visibly out of range. `not` is
        // the exception that proves the rule: it complements in
        // 16 bits, exactly as BuildUnaryOp folds it, so not 65535
        // evaluates to the 0 the lowering produces, not -65536. The
        // same operator set FoldBinaryOp and BuildUnaryOp fold.
        private static readonly Dictionary<char, Func<long, long>> UnaryConstantOps = new()
        {
            ['-'] = operand => checked(-operand),
            ['!'] = operand => (long)(ushort)(~((ushort)operand)),
        };

        private static readonly Dictionary<char, Func<long, long, long>> BinaryConstantOps = new()
        {
            ['+'] = (left, right) => checked(left + right),
            ['-'] = (left, right) => checked(left - right),
            ['*'] = (left, right) => checked(left * right),
            ['/'] = (left, right) => left / right,
            ['%'] = (left, right) => left % right,
            ['&'] = (left, right) => left & right,
            ['|'] = (left, right) => left | right,
            ['<'] = (left, right) => left < right ? 1 : 0,
        };

        /// <summary>The constant value of an expression built only
        /// from literals, named constants, and operators. False when
        /// any part is not constant.</summary>
        private bool TryEvaluateConstant(AstTree astTree, int exprIdx, out long value)
        {
            return TryEvaluateConstantLeaf(astTree, exprIdx, out value) ||
                   TryEvaluateConstantOperation(astTree, exprIdx, out value);
        }

        private bool TryEvaluateConstantLeaf(AstTree astTree, int exprIdx, out long value)
        {
            var node = astTree[exprIdx];
            value = node.Payload;
            if ((PascalAstNodeKind)node.Kind == PascalAstNodeKind.LiteralInt)
                return long.TryParse(_pool.Resolve(node.Payload), out value);
            if ((PascalAstNodeKind)node.Kind == PascalAstNodeKind.LiteralBool)
                return true;
            if ((PascalAstNodeKind)node.Kind != PascalAstNodeKind.Identifier ||
                !_constantValues.TryGetValue(node.Payload, out uint named))
                return false;
            value = named;
            return true;
        }

        private bool TryEvaluateConstantOperation(AstTree astTree, int exprIdx, out long value)
        {
            value = 0;
            var children = astTree.Children(exprIdx);
            if (children.Length < 1 ||
                !TryEvaluateConstant(astTree, children[0], out long left))
                return false;
            return (PascalAstNodeKind)astTree[exprIdx].Kind switch
            {
                PascalAstNodeKind.UnaryOp =>
                    TryApplyUnaryConstant(astTree, exprIdx, children[0], left, out value),
                PascalAstNodeKind.BinaryOp =>
                    TryApplyBinaryConstant(astTree, exprIdx, children, left, out value),
                _ => false,
            };
        }

        private static bool TryApplyUnaryConstant(
            AstTree astTree, int exprIdx, int operandIdx, long operand, out long value)
        {
            char op = (char)astTree[exprIdx].Payload;
            // Logical not on a Boolean literal is the opposite
            // Boolean, as BuildUnaryOp folds it — not the integer
            // complement.
            if (op == '!' &&
                (PascalAstNodeKind)astTree[operandIdx].Kind == PascalAstNodeKind.LiteralBool)
            {
                value = operand == 0 ? 1 : 0;
                return true;
            }
            if (!UnaryConstantOps.TryGetValue(op, out var apply))
            {
                value = 0;
                return false;
            }
            value = ApplyConstant(() => apply(operand));
            return true;
        }

        private bool TryApplyBinaryConstant(
            AstTree astTree, int exprIdx, ReadOnlySpan<int> children, long left, out long value)
        {
            value = 0;
            if (children.Length < 2 ||
                !TryEvaluateConstant(astTree, children[1], out long right))
                return false;
            char op = children.Length >= 3
                ? (char)astTree[children[2]].Payload
                : (char)astTree[exprIdx].Payload;
            // Division and remainder by zero have no constant value to
            // range-check; the runtime lowering owns that failure.
            if ((op is '/' or '%') && right == 0)
                return false;
            if (!BinaryConstantOps.TryGetValue(op, out var apply))
                return false;
            value = ApplyConstant(() => apply(left, right));
            return true;
        }

        private static long ApplyConstant(Func<long> apply)
        {
            try
            {
                return apply();
            }
            catch (OverflowException)
            {
                // Out of range by construction; wrapping it back into
                // one byte would hide the value the check must catch.
                return long.MaxValue;
            }
        }

        /// <summary>A character literal assigned to a Char element
        /// lowers to its code: the literal's text as a slot name would
        /// silently store that slot's address in the element instead.
        /// Null when the assignment is not that shape.</summary>
        private int? BuildCharElementValue(AstTree astTree, int targetIdx, int valueIdx)
        {
            if ((PascalAstNodeKind)astTree.GetKind(targetIdx) != PascalAstNodeKind.IndexedAccess ||
                (PascalAstNodeKind)astTree.GetKind(valueIdx) != PascalAstNodeKind.LiteralString)
                return null;
            var targetChildren = astTree.Children(targetIdx);
            if (targetChildren.Length < 1)
                return null;
            string baseName = _pool.Resolve(astTree[targetChildren[0]].Payload);
            if (LookupArrayShape(baseName)?.ElementType != "char")
                return null;
            // The literal text still carries Pascal's doubled-quote
            // escape: '''' arrives as two quotes for one apostrophe.
            string text = _pool.Resolve(astTree[valueIdx].Payload)
                .Replace("''", "'");
            if (text.Length != 1 || text[0] > 255)
            {
                // Falling through to ordinary expression lowering
                // would silently store a value derived from the
                // literal's text ('12' becoming the number 12)
                // instead of a character.
                throw new GameVmException(
                    ErrorCode.UnhandledInstruction,
                    $"Character literal '{text}' does not fit one byte; " +
                    "a Char array element holds a single character.");
            }
            return BuildLiteralHlir(text[0]);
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
            // The loop writes its control variable, so bounds
            // entering a narrow one are checked against its
            // declared interval: a wide final value would count
            // the variable past its interval into wider storage.
            if ((PascalAstNodeKind)astTree.GetKind(children[0]) ==
                    PascalAstNodeKind.Identifier &&
                TryLookupVariableType(
                    _pool.Resolve(astTree[children[0]].Payload),
                    out string? controlType))
            {
                if (initHlir >= 0)
                {
                    initHlir = WrapDestinationConversion(
                        astTree, children[1], initHlir, controlType);
                }
                if (finalHlir >= 0)
                {
                    finalHlir = WrapDestinationConversion(
                        astTree, children[2], finalHlir, controlType);
                }
            }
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

            // An argument entering a narrow parameter is checked
            // against the parameter's declared interval, as an
            // assignment to it would be: the body trusts the
            // parameter's declared type as proof, so the call must
            // not hand it a value outside that interval.
            List<string?>? parameterTypes =
                LookupCallableParameterTypes(_pool.Resolve(nameOffset));
            var argIndices = new List<int>();
            for (int i = 0; i < children.Length; i++)
            {
                int argHlir = BuildExpression(astTree, children[i]);
                if (argHlir >= 0)
                {
                    if (parameterTypes != null && i < parameterTypes.Count)
                    {
                        argHlir = WrapDestinationConversion(
                            astTree, children[i], argHlir, parameterTypes[i]);
                    }
                    argIndices.Add(argHlir);
                }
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
                    if (LookupArrayShape(_pool.Resolve(node.Payload)) != null &&
                        !_constantValues.ContainsKey(node.Payload))
                    {
                        // A whole array has no value lowering: copying
                        // its base slot would silently move one element
                        // (or an address) instead of the array.
                        throw new GameVmException(
                            ErrorCode.UnhandledInstruction,
                            $"Array '{_pool.Resolve(node.Payload)}' used as a whole value; " +
                            "only indexed element access is supported, and copying the " +
                            "array's base slot would silently move the wrong data.");
                    }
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
                case PascalAstNodeKind.IndexedAccess:
                    return BuildIndexedAccess(astTree, exprIdx);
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

        /// <summary>Records that a constant definition's name is not an
        /// array in the current scope, shadowing any outer array of the
        /// same name.</summary>
        private void ShadowArrayShape(AstTree astTree, int constIdx)
        {
            var children = astTree.Children(constIdx);
            if (children.Length < 1 || _arrayScopes.Count == 0)
                return;
            string name = _pool.Resolve(astTree[children[0]].Payload);
            if (name.Length > 0)
            {
                _arrayScopes[_arrayScopes.Count - 1][name] = null;
                if (_variableTypeScopes.Count > 0)
                    _variableTypeScopes[_variableTypeScopes.Count - 1][name] = null;
            }
        }

        /// <summary>The array shape a name resolves to: the innermost
        /// scope declaring the name decides, exactly as identifier
        /// slots resolve. Null when that declaration is not an array
        /// (or no scope declares the name).</summary>
        private ArrayShape? LookupArrayShape(string name)
        {
            for (int i = _arrayScopes.Count - 1; i >= 0; i--)
            {
                if (_arrayScopes[i].TryGetValue(name, out ArrayShape? shape))
                    return shape;
            }
            return null;
        }

        /// <summary>
        /// Lowers an indexed access to an HLIR IndexedAccess whose
        /// offset expression is base-relative byte addressing defined
        /// once here: sum over dimensions of (index - lower bound)
        /// times the dimension's stride in elements, times the element
        /// size. Every index contributes in source order, so a[2, 3]
        /// and a[3, 2] address different elements, and a lower bound
        /// other than 1 shifts the first element to offset zero.
        /// </summary>
        private int BuildIndexedAccess(AstTree astTree, int exprIdx)
        {
            var children = astTree.Children(exprIdx);
            if (children.Length < 2 ||
                (PascalAstNodeKind)astTree.GetKind(children[0]) != PascalAstNodeKind.Identifier)
            {
                throw new GameVmException(
                    ErrorCode.UnhandledInstruction,
                    $"Indexed access at AST index {exprIdx} has no array identifier; " +
                    "only an array variable can be indexed.");
            }

            uint baseOffset = astTree[children[0]].Payload;
            string baseName = _pool.Resolve(baseOffset);
            ArrayShape? shape = LookupArrayShape(baseName);
            if (shape == null)
            {
                throw new GameVmException(
                    ErrorCode.UnhandledInstruction,
                    $"Indexed access on '{baseName}', which is not declared as an array " +
                    "with a known shape in scope; indexing it would silently compute " +
                    "an address from the wrong layout. Declare it with an inline " +
                    "array type (for example 'array[1..10] of integer').");
            }

            int indexCount = children.Length - 1;
            if (indexCount != shape.Dimensions.Length)
            {
                throw new GameVmException(
                    ErrorCode.UnhandledInstruction,
                    $"Indexed access on '{baseName}' supplies {indexCount} index(es) " +
                    $"for a {shape.Dimensions.Length}-dimensional array; every " +
                    "dimension needs exactly one index, or the element addressed " +
                    "would not be the element written.");
            }

            int offsetHlir = -1;
            for (int dim = 0; dim < shape.Dimensions.Length; dim++)
            {
                int termHlir = BuildExpression(astTree, children[dim + 1]);
                if (termHlir < 0)
                {
                    throw new GameVmException(
                        ErrorCode.UnhandledInstruction,
                        $"Index {dim + 1} of the access on '{baseName}' did not lower " +
                        "to an expression; the element address cannot be computed.");
                }

                long lower = shape.Dimensions[dim].Lower;
                if (lower > 0)
                    termHlir = BuildBinaryHlir('-', termHlir, BuildLiteralHlir(lower));
                else if (lower < 0)
                    termHlir = BuildBinaryHlir('+', termHlir, BuildLiteralHlir(-lower));

                long strideBytes = DimensionStrideElements(shape, dim) * shape.ElementSize;
                if (strideBytes != 1)
                    termHlir = BuildBinaryHlir('*', termHlir, BuildLiteralHlir(strideBytes));

                offsetHlir = offsetHlir < 0 ? termHlir : BuildBinaryHlir('+', offsetHlir, termHlir);
            }

            int baseHlir = _builder.Add((byte)HlirNodeKind.Identifier, 0,
                ResolveIdentifierSlot(baseOffset), HlirPayloadKind.PoolOffset);
            return _builder.Add((byte)HlirNodeKind.IndexedAccess, 0,
                (uint)shape.ElementSize, HlirPayloadKind.Immediate, baseHlir, offsetHlir);
        }

        /// <summary>Elements one step in dimension <paramref name="dim"/>
        /// skips: the product of the counts of every later dimension.</summary>
        private static long DimensionStrideElements(ArrayShape shape, int dim)
        {
            long stride = 1;
            for (int later = dim + 1; later < shape.Dimensions.Length; later++)
                stride *= shape.Dimensions[later].Upper - shape.Dimensions[later].Lower + 1;
            return stride;
        }

        private int BuildLiteralHlir(long value)
        {
            return _builder.Add((byte)HlirNodeKind.LiteralInt, 0,
                _pool.Intern(value.ToString()), HlirPayloadKind.Immediate);
        }

        private int BuildBinaryHlir(char op, int leftHlir, int rightHlir)
        {
            return _builder.Add((byte)HlirNodeKind.BinaryOp, 0, (uint)op,
                HlirPayloadKind.Immediate, leftHlir, rightHlir);
        }

        /// <summary>
        /// Parses an inline array type text ('array[5..10] of integer',
        /// 'array[1..3, 1..3] of integer', a nested array element type)
        /// into its shape, or returns null when the type is not an
        /// array type. An array type this lowering cannot lay out —
        /// dynamic arrays, a non-integer index type, an element type
        /// with no known size — fails loudly at the declaration:
        /// reserving one slot for it, as a scalar declaration would,
        /// silently overlaps every element with its neighbours.
        /// </summary>
        private ArrayShape? ParseArrayShape(string typeText, string varName)
        {
            string text = PascalTypeText.StripComments(typeText).Trim();
            string rest = StripPackedPrefix(text);
            if (!StartsWithWord(rest, "array"))
                return null;
            return ParseArrayType(rest, varName, typeText);
        }

        private ArrayShape ParseArrayType(string text, string varName, string wholeTypeText)
        {
            string rest = StripPackedPrefix(text.Trim());
            rest = rest.Substring("array".Length).TrimStart();
            if (rest.Length == 0 || (rest[0] != '[' && !rest.StartsWith("(.", StringComparison.Ordinal)))
            {
                throw UnsupportedArrayType(varName, wholeTypeText,
                    "a dynamic array has no fixed extent to reserve");
            }

            int bracketLength = rest[0] == '[' ? 1 : 2;
            int closeIndex = FindDimensionListEnd(rest, bracketLength);
            if (closeIndex < 0)
                throw UnsupportedArrayType(varName, wholeTypeText, "the dimension list is not closed");

            string dimensionList = rest.Substring(bracketLength, closeIndex - bracketLength);
            string afterDimensions = rest.Substring(closeIndex + bracketLength).TrimStart();
            if (!StartsWithWord(afterDimensions, "of"))
                throw UnsupportedArrayType(varName, wholeTypeText, "the element type is missing");
            string elementText = afterDimensions.Substring("of".Length).Trim();

            var dimensions = new List<(long Lower, long Upper)>();
            foreach (string dimensionText in SplitTopLevel(dimensionList))
                dimensions.Add(ParseDimensionBounds(dimensionText, varName, wholeTypeText));

            int elementSize;
            string elementType;
            string elementRest = StripPackedPrefix(elementText);
            if (StartsWithWord(elementRest, "array"))
            {
                ArrayShape nested = ParseArrayType(elementRest, varName, wholeTypeText);
                dimensions.AddRange(nested.Dimensions);
                elementSize = nested.ElementSize;
                elementType = nested.ElementType;
            }
            else
            {
                elementSize = ElementSizeOf(elementText, varName, wholeTypeText);
                elementType = elementText.Trim().ToLowerInvariant();
            }

            long totalBytes;
            try
            {
                long elementCount = 1;
                foreach ((long lower, long upper) in dimensions)
                {
                    if (upper < lower)
                    {
                        throw UnsupportedArrayType(varName, wholeTypeText,
                            $"dimension {lower}..{upper} is empty");
                    }
                    elementCount = checked(elementCount * (upper - lower + 1));
                }
                totalBytes = checked(elementCount * elementSize);
            }
            catch (OverflowException)
            {
                throw UnsupportedArrayType(varName, wholeTypeText, "the array is too large to reserve");
            }
            if (totalBytes > int.MaxValue)
                throw UnsupportedArrayType(varName, wholeTypeText, "the array is too large to reserve");
            return new ArrayShape(dimensions.ToArray(), elementSize, (int)totalBytes, elementType);
        }

        /// <summary>Index of the bracket closing the dimension list that
        /// opens at <paramref name="bracketLength"/>, or -1. Dimension
        /// bounds contain no brackets, but a bound written with the
        /// alternative bracket spelling still closes the list.</summary>
        private static int FindDimensionListEnd(string text, int bracketLength)
        {
            for (int i = bracketLength; i < text.Length; i++)
            {
                if (text[i] == ']')
                    return i;
                if (text[i] == '.' && i + 1 < text.Length && text[i + 1] == ')')
                    return i;
            }
            return -1;
        }

        /// <summary>Splits on commas that are not nested in brackets or
        /// parentheses, so an enumerated element type or a nested array
        /// dimension list stays one piece.</summary>
        private static List<string> SplitTopLevel(string text)
        {
            var parts = new List<string>();
            int depth = 0;
            int start = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '[' || text[i] == '(')
                    depth++;
                else if (text[i] == ']' || text[i] == ')')
                    depth--;
                else if (text[i] == ',' && depth == 0)
                {
                    parts.Add(text.Substring(start, i - start));
                    start = i + 1;
                }
            }
            parts.Add(text.Substring(start));
            return parts;
        }

        private (long Lower, long Upper) ParseDimensionBounds(
            string dimensionText, string varName, string wholeTypeText)
        {
            string[] bounds = dimensionText.Split(SubrangeSeparator, StringSplitOptions.None);
            if (bounds.Length != 2)
            {
                throw UnsupportedArrayType(varName, wholeTypeText,
                    $"index type '{dimensionText.Trim()}' is not an integer subrange; " +
                    "only integer-bounded dimensions have a known layout");
            }
            return (ParseBound(bounds[0], varName, wholeTypeText),
                    ParseBound(bounds[1], varName, wholeTypeText));
        }

        /// <summary>An integer bound: a signed literal, or a named
        /// integer constant declared before the array.</summary>
        private long ParseBound(string boundText, string varName, string wholeTypeText)
        {
            string bound = boundText.Trim();
            // The type text preserves whitespace the lexer skipped, so
            // "- 1" is the same bound as "-1".
            if (bound.Length > 1 && (bound[0] == '-' || bound[0] == '+'))
                bound = bound[0] + bound.Substring(1).TrimStart();
            if (long.TryParse(bound, out long literal))
                return literal;
            uint? namedConstant = _constantValues
                .Where(constant => string.Equals(
                    _pool.Resolve(constant.Key), bound, StringComparison.OrdinalIgnoreCase))
                .Select(constant => (uint?)constant.Value)
                .FirstOrDefault();
            if (namedConstant.HasValue)
                return namedConstant.Value;
            throw UnsupportedArrayType(varName, wholeTypeText,
                $"bound '{bound}' is not an integer literal or a declared integer constant");
        }

        /// <summary>
        /// Storage size of one element: one byte, the allocation an
        /// Integer variable holding byte-fitting values takes today.
        /// Wider-than-byte element storage is not claimed by this
        /// slice, so an element type whose values need more — a
        /// signed or wide subrange, ShortInt, Real, String, LongInt,
        /// a named or structured type — fails loudly at the
        /// declaration instead of reserving a size that would
        /// silently truncate or sign-flip its values. A constant that
        /// provably exceeds one byte assigned to an element likewise
        /// fails loudly (see ProcessAssignment).
        /// </summary>
        private static int ElementSizeOf(string elementText, string varName, string wholeTypeText)
        {
            string element = elementText.Trim();
            switch (element.ToLowerInvariant())
            {
                case "integer":
                case "word":
                case "byte":
                case "char":
                case "boolean":
                    return 1;
            }

            string[] bounds = element.Split(SubrangeSeparator, StringSplitOptions.None);
            if (bounds.Length == 2 &&
                long.TryParse(bounds[0].Trim(), out long lower) &&
                long.TryParse(bounds[1].Trim(), out long upper))
            {
                if (lower >= 0 && upper <= 255)
                    return 1;
                throw UnsupportedArrayType(varName, wholeTypeText,
                    $"element subrange {lower}..{upper} needs wider-than-byte element storage");
            }

            throw UnsupportedArrayType(varName, wholeTypeText,
                $"element type '{element}' has no known element size");
        }

        private static string StripPackedPrefix(string text)
        {
            string trimmed = text.TrimStart();
            return StartsWithWord(trimmed, "packed")
                ? trimmed.Substring("packed".Length).TrimStart()
                : trimmed;
        }

        private static bool StartsWithWord(string text, string word)
        {
            // An underscore continues an identifier, so Array_Size is
            // one name, not the array keyword followed by _Size.
            return text.StartsWith(word, StringComparison.OrdinalIgnoreCase) &&
                   (text.Length == word.Length ||
                    !(char.IsLetterOrDigit(text[word.Length]) || text[word.Length] == '_'));
        }

        private static GameVmException UnsupportedArrayType(string varName, string typeText, string reason)
        {
            return new GameVmException(
                ErrorCode.UnhandledInstruction,
                $"Array '{varName}' of type '{typeText.Trim()}' cannot be laid out: {reason}. " +
                "Reserving scalar storage for it would silently overlap its elements.");
        }

        private int BuildUnaryOp(AstTree astTree, int exprIdx)
        {
            var children = astTree.Children(exprIdx);
            if (children.Length < 1) return -1;

            char op = (char)astTree[exprIdx].Payload;
            if (op != '-' && op != '!') return -1; // unary minus and `not` are the only unary ops the frontend produces

            // Constant-fold: -N becomes its 16-bit two's complement value
            // and `not N` its 16-bit complement, interned as decimal text
            // like every other integer literal in this pipeline. Both are
            // 16-bit because integer values are 16-bit: -5 is 65531, not
            // 251, and not 12 is 65523, not 243 — matching the runtime
            // lowering, which complements both bytes.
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
                    : (~constVal.Value) & 0xFFFF;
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
