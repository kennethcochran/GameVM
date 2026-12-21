using Antlr4.Runtime;
using GameVM.Compiler.Core.IR.Buffers;
using GameVM.Compiler.Core.IR.Hlir;
using GameVM.Compiler.Core.IR.Transformers;
using GameVM.Compiler.Pascal.ANTLR;
using GameVM.Compiler.Pascal.Ast;
using GameVM.Compiler.Pascal.Transformers;

namespace GameVM.Compiler.Pascal.Tests.Transformers
{
    /// <summary>
    /// Acceptance tests for user-defined, zero-argument Pascal procedure
    /// declarations (slice: Pascal source -> AST -> semantics -> HLIR).
    /// A declared procedure must reach HLIR as a nested FunctionDeclaration
    /// carrying its body and an implicit return; before this slice the
    /// visitor dropped declarations entirely and the body never existed
    /// downstream.
    /// </summary>
    [TestFixture]
    public class PascalProcedureDeclarationTests
    {
        private const string ProcedureProgram =
            "program Probe;\n" +
            "var x: Integer;\n" +
            "procedure Bump;\n" +
            "begin\n" +
            "  x := 42;\n" +
            "end;\n" +
            "begin\n" +
            "  x := 0;\n" +
            "  Bump;\n" +
            "end.";

        private const string FunctionProgram =
            "program Probe;\n" +
            "var x: Integer;\n" +
            "function Seven: Integer;\n" +
            "begin\n" +
            "  Seven := 42;\n" +
            "end;\n" +
            "begin\n" +
            "  x := 0;\n" +
            "end.";

        private static AstTree BuildAst(string source, StringPool pool)
        {
            var inputStream = new AntlrInputStream(source);
            var lexer = new PascalLexer(inputStream);
            var tokenStream = new CommonTokenStream(lexer);
            var parser = new PascalParser(tokenStream);
            var context = parser.program();
            var visitor = new PascalToAstVisitor(new AstBuilder(), pool);
            visitor.Visit(context);
            return visitor.BuildTree();
        }

        private static List<int> FindByKind(HlirTree hlir, HlirNodeKind kind)
        {
            var found = new List<int>();
            for (int i = 0; i < hlir.Count; i++)
            {
                if (hlir.GetKind(i) == (byte)kind)
                    found.Add(i);
            }
            return found;
        }

        private static List<int> Subtree(HlirTree hlir, int root)
        {
            var result = new List<int>();
            var stack = new Stack<int>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                int current = stack.Pop();
                result.Add(current);
                var children = hlir.Children(current);
                for (int i = children.Length - 1; i >= 0; i--)
                    stack.Push(children[i]);
            }
            return result;
        }

        [Test]
        public void Visitor_ProcedureDeclaration_EmitsMethodDeclarationNamedForProcedure()
        {
            var pool = new StringPool();
            var ast = BuildAst(ProcedureProgram, pool);

            int methodDeclIdx = -1;
            for (int i = 0; i < ast.Count; i++)
            {
                if ((PascalAstNodeKind)ast.GetKind(i) == PascalAstNodeKind.MethodDeclaration)
                    methodDeclIdx = i;
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(methodDeclIdx, Is.GreaterThanOrEqualTo(0),
                    "a declared procedure must appear in the AST as a MethodDeclaration");
                Assert.That(pool.Resolve(ast[methodDeclIdx].Payload), Is.EqualTo("bump"));
            }
        }

        [Test]
        public void ParseToHlir_ProcedureDeclaration_ProducesNestedFunctionDeclarationWithBodyAndReturn()
        {
            var frontend = new PascalFrontend();
            var result = frontend.ParseToHlir(ProcedureProgram);
            var hlir = result.Hlir;

            var functions = FindByKind(hlir, HlirNodeKind.FunctionDeclaration);
            int bumpIdx = functions.First(i =>
                frontend.StringPool!.Resolve(hlir[i].Payload) == "bump");
            var bumpSubtree = Subtree(hlir, bumpIdx).ToList();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(functions, Has.Count.EqualTo(2),
                    "HLIR must contain the program entry plus the declared procedure");
                Assert.That(bumpSubtree.Any(i => hlir.GetKind(i) == (byte)HlirNodeKind.Assign),
                    Is.True, "the procedure body (x := 42) must be inside the nested FunctionDeclaration");
                Assert.That(bumpSubtree.Any(i => hlir.GetKind(i) == (byte)HlirNodeKind.Return),
                    Is.True, "a procedure body must end in an implicit return so HLIR->MLIR flags it CalleeReturn");
            }
        }

        [Test]
        public void ParseToHlir_ProcedureDeclaration_MainBodyCallsProcedure()
        {
            var frontend = new PascalFrontend();
            var result = frontend.ParseToHlir(ProcedureProgram);
            var hlir = result.Hlir;

            var calls = FindByKind(hlir, HlirNodeKind.Call);
            Assert.That(calls.Any(i => frontend.StringPool!.Resolve(hlir[i].Payload) == "bump"),
                Is.True, "the statement call in the main body must lower to an HLIR Call naming Bump");
        }

        [Test]
        public void ParseToHlir_ProcedureBodyUsingGlobalVariable_HasNoSemanticErrors()
        {
            var frontend = new PascalFrontend();
            var result = frontend.ParseToHlir(ProcedureProgram);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Hlir.Count, Is.GreaterThan(0));
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty,
                    "assigning to a program-level variable inside a procedure body is valid Pascal");
            }
        }

        [Test]
        public void ParseToHlir_ProcedureLocalConstantShadowingGlobal_MainBodyKeepsGlobalValue()
        {
            // A procedure-local const must not leak into the enclosing scope:
            // the main body's `x := k` folds the PROGRAM-level k (1), the
            // procedure body's folds its own k (2).
            var frontend = new PascalFrontend();
            string source =
                "program Probe;\n" +
                "const k = 1;\n" +
                "var x: Integer;\n" +
                "procedure Bump;\n" +
                "const k = 2;\n" +
                "begin\n" +
                "  x := k;\n" +
                "end;\n" +
                "begin\n" +
                "  x := k;\n" +
                "  Bump;\n" +
                "end.";

            var result = frontend.ParseToHlir(source);
            var hlir = result.Hlir;
            Assert.That(hlir.Count, Is.GreaterThan(0), "program must lower");

            var functions = FindByKind(hlir, HlirNodeKind.FunctionDeclaration);
            int bumpIdx = functions.First(i =>
                frontend.StringPool!.Resolve(hlir[i].Payload) == "bump");
            var bumpNodes = Subtree(hlir, bumpIdx);

            uint FoldedAssignValue(List<int> scope)
            {
                int assignIdx = scope.First(i => hlir.GetKind(i) == (byte)HlirNodeKind.Assign);
                int valueIdx = hlir.Children(assignIdx)[1];
                Assert.That(hlir.GetKind(valueIdx), Is.EqualTo((byte)HlirNodeKind.LiteralInt),
                    "a named-constant assignment must fold to a literal");
                // A folded literal's payload is the StringPool offset of
                // its text, not the raw value: resolve it to the value the
                // backend loads.
                string text = frontend.StringPool!.Resolve(hlir[valueIdx].Payload);
                Assert.That(uint.TryParse(text, out uint value), Is.True,
                    "the folded literal must resolve to numeric text");
                return value;
            }

            Assert.That(FoldedAssignValue(bumpNodes), Is.EqualTo(2u),
                "inside Bump, k is the procedure-local constant");
            var mainNodes = Enumerable.Range(0, hlir.Count).Except(bumpNodes).ToList();
            Assert.That(FoldedAssignValue(mainNodes), Is.EqualTo(1u),
                "in the main body, k is the program-level constant — the procedure's k must not leak");
        }

        [Test]
        public void ParseToHlir_ProcedureLocalConstant_NotVisibleInMainBodySemantics()
        {
            var frontend = new PascalFrontend();
            string source =
                "program Probe;\n" +
                "var x: Integer;\n" +
                "procedure Bump;\n" +
                "const k = 2;\n" +
                "begin\n" +
                "  x := k;\n" +
                "end;\n" +
                "begin\n" +
                "  x := k;\n" +
                "end.";

            var result = frontend.ParseToHlir(source);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Hlir.Count, Is.Zero,
                    "using a procedure-local constant in the main body is a semantic error");
                Assert.That(frontend.LastParseErrors,
                    Has.Some.Contains("Undefined variable 'k'"));
            }
        }

        [Test]
        public void ParseToHlir_MixedCaseProcedureCall_ResolvesToDeclaration()
        {
            // Pascal identifiers are case-insensitive: `bump;` must resolve to
            // the procedure declared as `Bump`, i.e. the HLIR Call and the
            // FunctionDeclaration carry the same name pool offset.
            var frontend = new PascalFrontend();
            string source =
                "program Probe;\n" +
                "var x: Integer;\n" +
                "procedure Bump;\n" +
                "begin\n" +
                "  x := 42;\n" +
                "end;\n" +
                "begin\n" +
                "  bump;\n" +
                "end.";

            var result = frontend.ParseToHlir(source);
            var hlir = result.Hlir;

            var functions = FindByKind(hlir, HlirNodeKind.FunctionDeclaration);
            int bumpIdx = functions.First(i =>
                string.Equals(frontend.StringPool!.Resolve(hlir[i].Payload), "Bump",
                    StringComparison.OrdinalIgnoreCase));
            var calls = FindByKind(hlir, HlirNodeKind.Call);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(calls, Is.Not.Empty, "the call must lower");
                Assert.That(hlir[calls[0]].Payload, Is.EqualTo(hlir[bumpIdx].Payload),
                    "call site and declaration must share one pool offset, or the label never resolves");
            }
        }

        [Test]
        public void FunctionEntersSymbolTableAndLowersToCallableDeclaration()
        {
            var frontend = new PascalFrontend();
            var result = frontend.ParseToHlir(FunctionProgram);
            var hlir = result.Hlir;

            var functions = FindByKind(hlir, HlirNodeKind.FunctionDeclaration);
            int sevenIdx = functions.First(i =>
                frontend.StringPool!.Resolve(hlir[i].Payload) == "seven");
            var sevenSubtree = Subtree(hlir, sevenIdx).ToList();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty,
                    "assigning to the function's own name inside its body must be accepted: the declaration enters the name in the symbol table as the return target");
                Assert.That(functions, Has.Count.EqualTo(2),
                    "HLIR must contain the program entry plus the declared function");
                Assert.That(sevenSubtree.Any(i => hlir.GetKind(i) == (byte)HlirNodeKind.Assign),
                    Is.True, "the function body (Seven := 42) must be inside the nested FunctionDeclaration");
                Assert.That(sevenSubtree.Any(i => hlir.GetKind(i) == (byte)HlirNodeKind.Return),
                    Is.True, "a function body must end in an implicit return so HLIR->MLIR flags it CalleeReturn, like a procedure body");
            }
        }

        [Test]
        public void FunctionNameDoesNotFoldToEnclosingConstant()
        {
            // A function whose name matches an enclosing constant must not
            // fold to that constant inside its own body: the name is the
            // function result there, so both the assignment target and the
            // read must lower as identifiers, not as the constant's literal
            // value. (CodeRabbit review on PR #78: with const f = 1, the
            // body `f := 41; x := f + 1` folded the read to 1, so x became
            // 2 instead of 42.)
            var frontend = new PascalFrontend();
            string source =
                "program Probe;\n" +
                "const f = 1;\n" +
                "var x: Integer;\n" +
                "function f: Integer;\n" +
                "begin\n" +
                "  f := 41;\n" +
                "  x := f + 1;\n" +
                "end;\n" +
                "begin\n" +
                "  x := 0;\n" +
                "end.";
            var result = frontend.ParseToHlir(source);
            var hlir = result.Hlir;

            var functions = FindByKind(hlir, HlirNodeKind.FunctionDeclaration);
            int fIdx = functions.First(i =>
                frontend.StringPool!.Resolve(hlir[i].Payload) == "f");
            var fSubtree = Subtree(hlir, fIdx).ToList();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty,
                    "the program must be accepted: the function name is the result variable inside its own body");
                Assert.That(fSubtree.Count(i =>
                    hlir.GetKind(i) == (byte)HlirNodeKind.Identifier &&
                    frontend.StringPool!.Resolve(hlir[i].Payload) == "__result$f"),
                    Is.EqualTo(2),
                    "the assignment target (f := 41) and the read (f + 1) must both lower as the result slot, not fold to the enclosing constant 1");
            }
        }

        [Test]
        public void FunctionNameDoesNotFoldToEnclosingConstantRegardlessOfCase()
        {
            // Pascal identifiers are case-insensitive, but the constant
            // map is keyed by pool offset and the pool is case-sensitive:
            // the function name is interned lowercased ("seven") while an
            // enclosing constant keeps source case ("Seven"), so an
            // offset-based removal misses it and the body folds to the
            // constant. The removal must match by name, case-insensitively.
            // (CodeRabbit review on PR #78.)
            var frontend = new PascalFrontend();
            string source =
                "program Probe;\n" +
                "const Seven = 1;\n" +
                "var x: Integer;\n" +
                "function Seven: Integer;\n" +
                "begin\n" +
                "  Seven := 41;\n" +
                "  x := Seven + 1;\n" +
                "end;\n" +
                "begin\n" +
                "  x := 0;\n" +
                "end.";
            var result = frontend.ParseToHlir(source);
            var hlir = result.Hlir;

            var functions = FindByKind(hlir, HlirNodeKind.FunctionDeclaration);
            int fIdx = functions.First(i =>
                string.Equals(frontend.StringPool!.Resolve(hlir[i].Payload), "seven", StringComparison.OrdinalIgnoreCase));
            var fSubtree = Subtree(hlir, fIdx).ToList();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty,
                    "the program must be accepted: the function name is the result variable inside its own body");
                Assert.That(fSubtree.Count(i =>
                    hlir.GetKind(i) == (byte)HlirNodeKind.Identifier &&
                    string.Equals(frontend.StringPool!.Resolve(hlir[i].Payload), "__result$seven", StringComparison.OrdinalIgnoreCase)),
                    Is.EqualTo(2),
                    "the assignment target (Seven := 41) and the read (Seven + 1) must both lower as the result slot, not fold to the enclosing constant 1");
            }
        }

        [Test]
        public void FunctionNameShadowsEveryCaseVariantOfEnclosingConstant()
        {
            // Constant keys keep source case, so "Seven" (program level)
            // and "SEVEN" (inside procedure Outer) can both be in the
            // constant map when a nested function Seven is lowered. The
            // removal must drop every case variant: a remaining spelling
            // still folds reads of it to the outer constant instead of the
            // function result. (CodeRabbit review on PR #78.)
            var frontend = new PascalFrontend();
            string source =
                "program Probe;\n" +
                "const Seven = 1;\n" +
                "var x: Integer;\n" +
                "procedure Outer;\n" +
                "  const SEVEN = 2;\n" +
                "  procedure Holder;\n" +
                "    function Seven: Integer;\n" +
                "    begin\n" +
                "      Seven := SEVEN;\n" +
                "      x := Seven + 1;\n" +
                "    end;\n" +
                "  begin\n" +
                "    x := 0;\n" +
                "  end;\n" +
                "begin\n" +
                "  x := 0;\n" +
                "end;\n" +
                "begin\n" +
                "  x := 0;\n" +
                "end.";
            var result = frontend.ParseToHlir(source);
            var hlir = result.Hlir;

            var functions = FindByKind(hlir, HlirNodeKind.FunctionDeclaration);
            // Seven is declared inside Holder inside Outer, so its
            // declaration carries the scoped callable identity; the
            // result references in its body name the result slot
            // mangled with that identity.
            int fIdx = functions.First(i =>
                frontend.StringPool!.Resolve(hlir[i].Payload)
                    .EndsWith("$seven", StringComparison.OrdinalIgnoreCase) &&
                Subtree(hlir, i).Any(j => hlir.GetKind(j) == (byte)HlirNodeKind.Assign));
            var fSubtree = Subtree(hlir, fIdx).ToList();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty,
                    "the program must be accepted: the function name is the result variable inside its own body");
                Assert.That(fSubtree.Count(i =>
                    hlir.GetKind(i) == (byte)HlirNodeKind.Identifier &&
                    frontend.StringPool!.Resolve(hlir[i].Payload) ==
                        "__result$" + frontend.StringPool!.Resolve(hlir[fIdx].Payload)),
                    Is.EqualTo(3),
                    "the assignment target (Seven := SEVEN), the read of SEVEN, and the read in (Seven + 1) must all lower as the result slot, not fold to an enclosing constant");
            }
        }

        [Test]
        public void FunctionNameDoesNotFoldToEnclosingConstantRegardlessOfCaseInNestedScope()
        {
            // The removal must take out EVERY enclosing constant whose name
            // matches the function name case-insensitively, not just the
            // first: nested scopes can leave two differently cased keys in
            // the constant map (program-level "Seven" and procedure-level
            // "SEVEN"), and a leftover key still folds that spelling to
            // the constant. (CodeRabbit follow-up on PR #78.)
            var frontend = new PascalFrontend();
            string source =
                "program Probe;\n" +
                "const Seven = 1;\n" +
                "var x: Integer;\n" +
                "procedure P;\n" +
                "const SEVEN = 2;\n" +
                "function Seven: Integer;\n" +
                "begin\n" +
                "  Seven := 41;\n" +
                "  SEVEN := 42;\n" +
                "  x := Seven + SEVEN;\n" +
                "end;\n" +
                "begin\n" +
                "end;\n" +
                "begin\n" +
                "  x := 0;\n" +
                "end.";
            var result = frontend.ParseToHlir(source);
            var hlir = result.Hlir;

            var functions = FindByKind(hlir, HlirNodeKind.FunctionDeclaration);
            // Seven is declared inside P, so its declaration carries
            // the scoped callable identity; the enclosing constants
            // of the same name do not swallow that binding.
            int fIdx = functions.First(i =>
                frontend.StringPool!.Resolve(hlir[i].Payload)
                    .EndsWith("$seven", StringComparison.OrdinalIgnoreCase));
            var fSubtree = Subtree(hlir, fIdx).ToList();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty,
                    "the program must be accepted: the function name is the result variable inside its own body");
                Assert.That(fSubtree.Count(i =>
                    hlir.GetKind(i) == (byte)HlirNodeKind.Identifier &&
                    string.Equals(frontend.StringPool!.Resolve(hlir[i].Payload),
                        "__result$" + frontend.StringPool!.Resolve(hlir[fIdx].Payload),
                        StringComparison.OrdinalIgnoreCase)),
                    Is.EqualTo(4),
                    "both assignment targets (Seven := 41, SEVEN := 42) and both reads (Seven + SEVEN) must lower as the result slot, not fold to either enclosing constant");
            }
        }

        [Test]
        public void ProcedureNameDoesNotRemoveEnclosingConstant()
        {
            // A procedure whose name matches an enclosing constant must keep
            // folding reads of that name to the constant inside its body: a
            // procedure has no result variable, so removing the enclosing
            // constant leaves the read lowering to an Identifier that names
            // no variable. (CodeRabbit review on PR #78: with const p = 1,
            // the body `x := p` lowered the read to Identifier p instead
            // of folding it to 1.)
            //
            // The folded literal must carry the StringPool offset of the
            // text "1", not the raw value 1: the backend resolves a
            // LiteralInt payload as a pool offset, so a raw value can name
            // another pool entry and load a variable's address instead of
            // the constant. The body holds no other literal 1, so only the
            // folded read can satisfy the LiteralInt check below.
            var frontend = new PascalFrontend();
            string source =
                "program Probe;\n" +
                "const p = 1;\n" +
                "var x: Integer;\n" +
                "procedure p;\n" +
                "begin\n" +
                "  x := p;\n" +
                "end;\n" +
                "begin\n" +
                "  x := 0;\n" +
                "end.";
            var result = frontend.ParseToHlir(source);
            var hlir = result.Hlir;

            var functions = FindByKind(hlir, HlirNodeKind.FunctionDeclaration);
            int pIdx = functions.First(i =>
                frontend.StringPool!.Resolve(hlir[i].Payload) == "p");
            var pSubtree = Subtree(hlir, pIdx).ToList();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty,
                    "the program must be accepted: a procedure may share its name with an enclosing constant");
                Assert.That(pSubtree.Count(i =>
                    hlir.GetKind(i) == (byte)HlirNodeKind.Identifier &&
                    frontend.StringPool!.Resolve(hlir[i].Payload) == "p"),
                    Is.Zero,
                    "the read (x := p) inside a procedure body must fold to the enclosing constant 1, not lower as the identifier p");
                Assert.That(pSubtree.Any(i =>
                    hlir.GetKind(i) == (byte)HlirNodeKind.LiteralInt &&
                    frontend.StringPool!.Resolve(hlir[i].Payload) == "1"),
                    Is.True,
                    "the read must fold to a LiteralInt whose payload is the pool offset of \"1\"");
            }
        }

        [Test]
        public void ParseToHlir_ParameterShadowingGlobal_GetsItsOwnSlot()
        {
            // A parameter is a local of its callable: with a global x,
            // F(x) must not share storage with that global, or calling
            // F(2) overwrites the caller's x with the argument. Two
            // callables' same-named parameters must not share either,
            // or F calling G would clobber F's own x. The parameter
            // identifier in the declaration and every reference in the
            // body (read and assignment target, any case) name the
            // parameter's own slot; the global keeps its name.
            var frontend = new PascalFrontend();
            string source =
                "program Probe;\n" +
                "var x, result: Integer;\n" +
                "function F(x: Integer): Integer;\n" +
                "begin\n" +
                "  X := X + 1;\n" +
                "  F := X;\n" +
                "end;\n" +
                "function G(x: Integer): Integer;\n" +
                "begin\n" +
                "  G := x + 1;\n" +
                "end;\n" +
                "begin\n" +
                "  x := 9;\n" +
                "  result := F(2) + G(3);\n" +
                "end.";
            var result = frontend.ParseToHlir(source);
            var hlir = result.Hlir;
            var pool = frontend.StringPool!;
            uint globalX = pool.Intern("x");

            var functions = FindByKind(hlir, HlirNodeKind.FunctionDeclaration);
            int fIdx = functions.First(i => pool.Resolve(hlir[i].Payload) == "f");
            int gIdx = functions.First(i => pool.Resolve(hlir[i].Payload) == "g");
            uint fParam = hlir[hlir.Children(fIdx)[0]].Payload;
            uint gParam = hlir[hlir.Children(gIdx)[0]].Payload;
            var fBody = Subtree(hlir, hlir.Children(fIdx)[^1]);
            var gBody = Subtree(hlir, hlir.Children(gIdx)[^1]);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty,
                    "a parameter shadowing a global is ordinary Pascal and must be accepted");
                Assert.That(fParam, Is.Not.EqualTo(globalX),
                    "F's parameter x must not be the global x's slot");
                Assert.That(gParam, Is.Not.EqualTo(globalX),
                    "G's parameter x must not be the global x's slot");
                Assert.That(gParam, Is.Not.EqualTo(fParam),
                    "two callables' same-named parameters must not share a slot");
                Assert.That(fBody.Count(i =>
                    hlir.GetKind(i) == (byte)HlirNodeKind.Identifier &&
                    hlir[i].Payload == fParam),
                    Is.EqualTo(3),
                    "the assignment target and both reads of X in F's body name F's parameter slot");
                Assert.That(fBody.Any(i =>
                    hlir.GetKind(i) == (byte)HlirNodeKind.Identifier &&
                    hlir[i].Payload == globalX),
                    Is.False,
                    "no reference in F's body may name the global x");
                Assert.That(gBody.Any(i =>
                    hlir.GetKind(i) == (byte)HlirNodeKind.Identifier &&
                    hlir[i].Payload == gParam),
                    Is.True,
                    "the read of x in G's body names G's parameter slot");
            }
        }

        [Test]
        public void ParseToHlir_LocalsShadowingGlobalAndCalleeLocal_GetOwnSlots()
        {
            // An ordinary local is storage of its callable, exactly as
            // a parameter is: F's local x is live across the call to G,
            // so G's local x must not replace it, and neither may share
            // the global x. The declaration identifier (which lowers
            // to the initializing store) and every reference name the
            // callable's own slot. A global read inside a callable
            // still names the global: only declared locals separate.
            var frontend = new PascalFrontend();
            string source =
                "program Probe;\n" +
                "var x, bias, result: Integer;\n" +
                "function G(a: Integer): Integer;\n" +
                "var x: Integer;\n" +
                "begin\n" +
                "  x := 100;\n" +
                "  G := x + bias;\n" +
                "end;\n" +
                "function F(a: Integer): Integer;\n" +
                "var x, y: Integer;\n" +
                "begin\n" +
                "  x := 7;\n" +
                "  y := G(a);\n" +
                "  F := X + y;\n" +
                "end;\n" +
                "begin\n" +
                "  x := 9;\n" +
                "  bias := 1;\n" +
                "  result := F(0);\n" +
                "end.";
            var result = frontend.ParseToHlir(source);
            var hlir = result.Hlir;
            var pool = frontend.StringPool!;
            uint globalX = pool.Intern("x");
            uint globalBias = pool.Intern("bias");

            var functions = FindByKind(hlir, HlirNodeKind.FunctionDeclaration);
            int fIdx = functions.First(i => pool.Resolve(hlir[i].Payload) == "f");
            int gIdx = functions.First(i => pool.Resolve(hlir[i].Payload) == "g");
            var fBody = Subtree(hlir, hlir.Children(fIdx)[^1]).ToList();
            var gBody = Subtree(hlir, hlir.Children(gIdx)[^1]).ToList();

            // Each body's first variable declaration is the local
            // under test, and its identifier child names the slot
            // that declaration initializes.
            uint LocalSlot(List<int> body) => hlir[hlir.Children(
                body.First(i =>
                    hlir.GetKind(i) == (byte)HlirNodeKind.VariableDeclaration))[0]].Payload;
            uint fLocal = LocalSlot(fBody);
            uint gLocal = LocalSlot(gBody);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty,
                    "locals shadowing a global and a callee's local are ordinary Pascal and must be accepted");
                Assert.That(fLocal, Is.Not.EqualTo(globalX),
                    "F's local x must not be the global x's slot");
                Assert.That(gLocal, Is.Not.EqualTo(globalX),
                    "G's local x must not be the global x's slot");
                Assert.That(gLocal, Is.Not.EqualTo(fLocal),
                    "a caller's local x and its callee's local x must not share a slot");
                Assert.That(fBody.Count(i =>
                    hlir.GetKind(i) == (byte)HlirNodeKind.Identifier &&
                    hlir[i].Payload == fLocal),
                    Is.EqualTo(3),
                    "the declaration, the assignment target, and the read of X in F's body name F's local slot");
                Assert.That(gBody.Count(i =>
                    hlir.GetKind(i) == (byte)HlirNodeKind.Identifier &&
                    hlir[i].Payload == gLocal),
                    Is.EqualTo(3),
                    "the declaration, the assignment target, and the read of x in G's body name G's local slot");
                Assert.That(fBody.Any(i =>
                    hlir.GetKind(i) == (byte)HlirNodeKind.Identifier &&
                    hlir[i].Payload == globalX),
                    Is.False,
                    "no reference in F's body may name the global x");
                Assert.That(gBody.Any(i =>
                    hlir.GetKind(i) == (byte)HlirNodeKind.Identifier &&
                    hlir[i].Payload == globalBias),
                    Is.True,
                    "the read of the global bias in G's body still names the global");
            }
        }

        [Test]
        public void ParseToHlir_SameNamedHelpersInSeparateScopes_GetDistinctIdentities()
        {
            // Pascal admits a declaration in each lexical scope: two
            // enclosing procedures may each declare a Helper, and each
            // Helper is a distinct callable. Its label, signature,
            // parameter and local slots, and function-result slot must
            // not alias the other scope's Helper — keying any of them
            // by the bare name either rejects this program before
            // lowering or silently calls and stores into the wrong
            // callable.
            var frontend = new PascalFrontend();
            string source =
                "program Probe;\n" +
                "var a, b: Integer;\n" +
                "procedure OuterA;\n" +
                "  function Helper(x: Integer): Integer;\n" +
                "  var y: Integer;\n" +
                "  begin\n" +
                "    y := x + 1;\n" +
                "    Helper := y;\n" +
                "  end;\n" +
                "begin\n" +
                "  a := Helper(1);\n" +
                "end;\n" +
                "procedure OuterB;\n" +
                "  function Helper(x: Integer): Integer;\n" +
                "  var y: Integer;\n" +
                "  begin\n" +
                "    y := x + 2;\n" +
                "    Helper := y;\n" +
                "  end;\n" +
                "begin\n" +
                "  b := Helper(10);\n" +
                "end;\n" +
                "begin\n" +
                "  OuterA;\n" +
                "  OuterB;\n" +
                "end.";
            var result = frontend.ParseToHlir(source);
            var hlir = result.Hlir;
            var pool = frontend.StringPool!;

            var functions = FindByKind(hlir, HlirNodeKind.FunctionDeclaration);
            int outerAIdx = functions.First(i => pool.Resolve(hlir[i].Payload) == "outera");
            int outerBIdx = functions.First(i => pool.Resolve(hlir[i].Payload) == "outerb");
            int HelperIn(int outerIdx) => Subtree(hlir, outerIdx).First(i =>
                i != outerIdx &&
                hlir.GetKind(i) == (byte)HlirNodeKind.FunctionDeclaration);
            int helperAIdx = HelperIn(outerAIdx);
            int helperBIdx = HelperIn(outerBIdx);
            uint helperA = hlir[helperAIdx].Payload;
            uint helperB = hlir[helperBIdx].Payload;
            uint paramA = hlir[hlir.Children(helperAIdx)[0]].Payload;
            uint paramB = hlir[hlir.Children(helperBIdx)[0]].Payload;
            uint LocalSlot(int helperIdx) => hlir[hlir.Children(
                Subtree(hlir, helperIdx).First(i =>
                    hlir.GetKind(i) == (byte)HlirNodeKind.VariableDeclaration))[0]].Payload;
            uint CallTarget(int outerIdx) => hlir[Subtree(hlir, outerIdx).First(i =>
                hlir.GetKind(i) == (byte)HlirNodeKind.Call)].Payload;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty,
                    "same-named helpers in separate scopes are ordinary Pascal and must be accepted");
                Assert.That(helperB, Is.Not.EqualTo(helperA),
                    "each scope's Helper needs its own callable identity (label and result slot)");
                Assert.That(paramB, Is.Not.EqualTo(paramA),
                    "each Helper's parameter x needs its own slot");
                Assert.That(LocalSlot(helperBIdx), Is.Not.EqualTo(LocalSlot(helperAIdx)),
                    "each Helper's local y needs its own slot");
                Assert.That(CallTarget(outerAIdx), Is.EqualTo(helperA),
                    "OuterA's call must target OuterA's Helper");
                Assert.That(CallTarget(outerBIdx), Is.EqualTo(helperB),
                    "OuterB's call must target OuterB's Helper");
                Assert.That(
                    () => new HlirTreeToMlirTransformer(pool).Transform(hlir),
                    Throws.Nothing,
                    "lowering must accept the program instead of refusing duplicate callable names");
            }
        }

        [Test]
        public void ParseToHlir_NestedProcedureSharingEnclosingFunctionName_CallTargetsNestedCallable()
        {
            // A function may declare a nested procedure with its own
            // name: inside the body, `Q;` calls the nested procedure
            // while `Q := 9;` assigns the function's result variable.
            // The result slot and the callable binding are separate
            // declarations of one name — registering the result first
            // must not swallow the nested callable, or the call
            // silently targets the enclosing function itself.
            var frontend = new PascalFrontend();
            string source =
                "program Probe;\n" +
                "var x: Integer;\n" +
                "function Q: Integer;\n" +
                "  procedure Q;\n" +
                "  begin\n" +
                "    x := 7;\n" +
                "  end;\n" +
                "begin\n" +
                "  Q;\n" +
                "  Q := 9;\n" +
                "end;\n" +
                "begin\n" +
                "  x := 0;\n" +
                "end.";
            var result = frontend.ParseToHlir(source);
            var hlir = result.Hlir;
            var pool = frontend.StringPool!;

            var functions = FindByKind(hlir, HlirNodeKind.FunctionDeclaration);
            var identities = functions.Select(i => pool.Resolve(hlir[i].Payload)).ToList();
            var calls = FindByKind(hlir, HlirNodeKind.Call)
                .Select(i => pool.Resolve(hlir[i].Payload)).ToList();
            var identifiers = FindByKind(hlir, HlirNodeKind.Identifier)
                .Select(i => pool.Resolve(hlir[i].Payload)).ToList();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty,
                    "a nested procedure sharing its enclosing function's name is ordinary Pascal and must be accepted");
                Assert.That(identities, Does.Contain("q"),
                    "the enclosing function keeps its own identity");
                Assert.That(identities.Count(name => name != "q" && name != "main"),
                    Is.EqualTo(1),
                    "the nested procedure needs an identity distinct from the enclosing function and its result slot");
                Assert.That(identities, Does.Not.Contain("__result$q"),
                    "no callable may carry the result slot as its identity");
                Assert.That(calls, Has.Count.EqualTo(1),
                    "the one statement call is the nested procedure call");
                Assert.That(calls.Count(name => name != "q"), Is.EqualTo(1),
                    "the call inside the function must target the nested procedure, not recurse into the enclosing function");
                Assert.That(identities, Does.Contain(calls.First(name => name != "q")),
                    "the inner call target must be the nested procedure's declared identity");
                Assert.That(identifiers, Does.Contain("__result$q"),
                    "the result assignment still names the function's private result slot");
                Assert.That(
                    () => new HlirTreeToMlirTransformer(pool).Transform(hlir),
                    Throws.Nothing,
                    "lowering must accept the program");
            }
        }

        [Test]
        public void ParseToHlir_ProgramLevelProcedureNamedMain_DoesNotCollideWithProgramEntry()
        {
            // The program entry's identity is "main"; a program-level
            // procedure also named Main is ordinary Pascal and must get
            // its own callable identity, or lowering refuses the two
            // declarations of "main" as duplicates.
            var frontend = new PascalFrontend();
            string source =
                "program Probe;\n" +
                "var x: Integer;\n" +
                "procedure Main;\n" +
                "begin\n" +
                "  x := 42;\n" +
                "end;\n" +
                "begin\n" +
                "  x := 0;\n" +
                "  Main;\n" +
                "end.";
            var result = frontend.ParseToHlir(source);
            var hlir = result.Hlir;
            var pool = frontend.StringPool!;

            var functions = FindByKind(hlir, HlirNodeKind.FunctionDeclaration);
            var identities = functions.Select(i => hlir[i].Payload).ToList();
            var calls = FindByKind(hlir, HlirNodeKind.Call);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty,
                    "a program-level procedure named Main is valid Pascal");
                Assert.That(functions, Has.Count.EqualTo(2),
                    "HLIR must contain the program entry plus the declared procedure");
                Assert.That(identities.Distinct().Count(), Is.EqualTo(2),
                    "the procedure Main needs an identity distinct from the program entry's");
                Assert.That(calls, Has.Count.EqualTo(1));
                Assert.That(identities, Does.Contain(hlir[calls[0]].Payload),
                    "the call must target one of the declared callables");
                Assert.That(pool.Resolve(hlir[calls[0]].Payload), Is.Not.EqualTo("main"),
                    "the call must target the procedure, not the program entry");
                Assert.That(
                    () => new HlirTreeToMlirTransformer(pool).Transform(hlir),
                    Throws.Nothing,
                    "lowering must accept the program instead of refusing duplicate callable names");
            }
        }

        [Test]
        public void ParseToHlir_UnusedProgramLevelProcedureNamedMain_DoesNotCollideWithProgramEntry()
        {
            // The called-Main case above is not the whole finding: an
            // unused top-level parameterless procedure named Main must
            // also compile. The global signature check keys every
            // callable declaration, called or not, so if the procedure
            // shared the synthetic entry's identity the whole program
            // would be rejected before code generation even though
            // execution never reaches the unused body.
            var frontend = new PascalFrontend();
            string source =
                "program Probe;\n" +
                "var x: Integer;\n" +
                "procedure Main;\n" +
                "begin\n" +
                "  x := 42;\n" +
                "end;\n" +
                "begin\n" +
                "  x := 0;\n" +
                "end.";
            var result = frontend.ParseToHlir(source);
            var hlir = result.Hlir;
            var pool = frontend.StringPool!;

            var functions = FindByKind(hlir, HlirNodeKind.FunctionDeclaration);
            var identities = functions.Select(i => hlir[i].Payload).ToList();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty,
                    "an unused program-level procedure named Main is valid Pascal");
                Assert.That(functions, Has.Count.EqualTo(2),
                    "HLIR must contain the program entry plus the declared procedure");
                Assert.That(identities.Distinct().Count(), Is.EqualTo(2),
                    "the unused procedure Main needs an identity distinct from the program entry's");
                Assert.That(
                    () => new HlirTreeToMlirTransformer(pool).Transform(hlir),
                    Throws.Nothing,
                    "lowering must accept the program instead of refusing duplicate callable names");
            }
        }

        [Test]
        public void ParseToHlir_CallBeforeLaterSiblingDeclaration_BindsToVisibleOuterProcedure()
        {
            // Declarations take effect in order: Early is declared
            // before Bar's nested Foo, so the Foo Early calls is the
            // visible parameterless outer Foo, not the later sibling
            // Foo(v). Lowering must bind the call to the same
            // declaration semantic analysis accepted it against, or
            // the zero-argument call is checked against the sibling's
            // one-argument signature and the valid program is
            // rejected. A call after the sibling declaration binds
            // to the sibling.
            var frontend = new PascalFrontend();
            string source =
                "program Probe;\n" +
                "var x: Integer;\n" +
                "procedure Foo;\n" +
                "begin\n" +
                "  x := 1;\n" +
                "end;\n" +
                "procedure Bar;\n" +
                "  procedure Early;\n" +
                "  begin\n" +
                "    Foo;\n" +
                "  end;\n" +
                "  procedure Foo(v: Integer);\n" +
                "  begin\n" +
                "    x := v;\n" +
                "  end;\n" +
                "begin\n" +
                "  Early;\n" +
                "  Foo(2);\n" +
                "end;\n" +
                "begin\n" +
                "  x := 0;\n" +
                "  Bar;\n" +
                "end.";
            var result = frontend.ParseToHlir(source);
            var hlir = result.Hlir;
            var pool = frontend.StringPool!;

            var functions = FindByKind(hlir, HlirNodeKind.FunctionDeclaration);
            var identities = functions.Select(i => hlir[i].Payload).ToList();
            int earlyIdx = functions.First(i =>
                pool.Resolve(hlir[i].Payload).Contains("early"));
            var earlyCalls = Subtree(hlir, earlyIdx)
                .Where(i => hlir.GetKind(i) == (byte)HlirNodeKind.Call)
                .ToList();
            var argumentCalls = FindByKind(hlir, HlirNodeKind.Call)
                .Where(i => hlir.Children(i).Length == 1)
                .ToList();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty,
                    "calling the visible outer Foo before the sibling is declared is valid Pascal");
                Assert.That(earlyCalls, Has.Count.EqualTo(1));
                Assert.That(pool.Resolve(hlir[earlyCalls[0]].Payload), Is.EqualTo("foo"),
                    "Early's zero-argument call must target the outer Foo");
                Assert.That(argumentCalls, Has.Count.EqualTo(1));
                Assert.That(pool.Resolve(hlir[argumentCalls[0]].Payload), Is.Not.EqualTo("foo"),
                    "the call after the sibling declaration must target the sibling Foo(v)");
                Assert.That(identities, Does.Contain(hlir[argumentCalls[0]].Payload),
                    "the sibling call target must be a declared callable's identity");
                Assert.That(
                    () => new HlirTreeToMlirTransformer(pool).Transform(hlir),
                    Throws.Nothing,
                    "lowering must accept the zero-argument call against the outer Foo's signature");
            }
        }

        [Test]
        public void ParseToHlir_ProcedureBodyUsingUndeclaredVariable_ReportsUndefinedVariable()
        {
            var frontend = new PascalFrontend();
            string source =
                "program Probe;\n" +
                "procedure Bump;\n" +
                "begin\n" +
                "  y := 42;\n" +
                "end;\n" +
                "begin\n" +
                "  Bump;\n" +
                "end.";

            var result = frontend.ParseToHlir(source);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Hlir.Count, Is.Zero,
                    "a semantic violation inside a procedure body must still reject the program");
                Assert.That(frontend.LastParseErrors,
                    Has.Some.Contains("Undefined variable 'y'"));
            }
        }
    }
}
