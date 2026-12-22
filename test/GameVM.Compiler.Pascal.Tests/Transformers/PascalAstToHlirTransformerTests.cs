using GameVM.Compiler.Pascal.Ast;
using GameVM.Compiler.Core.IR.Buffers;
using GameVM.Compiler.Core.IR.Hlir;

using GameVM.Compiler.Pascal.ANTLR;
using GameVM.Compiler.Pascal.Transformers;
using Antlr4.Runtime;

namespace GameVM.Compiler.Pascal.Tests.Transformers
{
    /// <summary>
    /// AST -> HLIR seam tests. The SUT is PascalAstToHlirTransformer alone: its
    /// input AstTree is hand-built with AstBuilder (no parser involved), so only
    /// the transformer under test is exercised.
    /// </summary>
    [TestFixture]
    public class PascalAstToHlirTransformerTests
    {
        /// <summary>Builds the AST for `var x: integer; begin x := 5; end.` with children
        /// before parents (AstBuilder post-order contract).</summary>
        private static AstTree BuildAssignmentAst(StringPool pool)
        {
            var builder = new AstBuilder();
            uint xOffset = pool.Intern("x");
            uint intOffset = pool.Intern("integer");

            // Assignment target and value (leaves first)
            int target = builder.Add((byte)PascalAstNodeKind.Identifier, 0, xOffset);
            int value = builder.Add((byte)PascalAstNodeKind.LiteralInt, 0, pool.Intern("5"));
            int assign = builder.Add((byte)PascalAstNodeKind.Assignment, 0, 0, target, value);

            // Variable declaration: Identifier x, TypeDefinition integer
            int varId = builder.Add((byte)PascalAstNodeKind.Identifier, 0, xOffset);
            int typeDef = builder.Add((byte)PascalAstNodeKind.TypeDefinition, 0, intOffset);
            int varDecl = builder.Add((byte)PascalAstNodeKind.VariableDeclaration, 0, 0, varId, typeDef);

            // Body block -> method -> program
            int block = builder.Add((byte)PascalAstNodeKind.Block, 0, 0, assign);
            int method = builder.Add((byte)PascalAstNodeKind.MethodDeclaration, 0, pool.Intern("main"), varDecl, block);
            builder.Add((byte)PascalAstNodeKind.Program, 0, 0, method);
            return builder.Build();
        }

        [Test]
        public void Transform_ConstantAssignment_ProducesAssignWithLiteralChild()
        {
            var pool = new StringPool();
            var ast = BuildAssignmentAst(pool);
            var transformer = new PascalAstToHlirTransformer(pool);

            var hlir = transformer.Transform(ast);

            int assignIdx = -1;
            for (int i = 0; i < hlir.Count; i++)
            {
                if (hlir.GetKind(i) == (byte)HlirNodeKind.Assign)
                {
                    assignIdx = i;
                    break;
                }
            }

            Assert.That(assignIdx, Is.GreaterThanOrEqualTo(0), "Assign node should be present in HLIR");
            var children = hlir.Children(assignIdx);
            Assert.That(children.Length, Is.EqualTo(2), "Assign should have target and value children");
            Assert.That(hlir.GetKind(children[0]), Is.EqualTo((byte)HlirNodeKind.Identifier),
                "Assign target should be an Identifier");
            Assert.That(hlir.GetKind(children[1]), Is.EqualTo((byte)HlirNodeKind.LiteralInt),
                "Assign value should be a LiteralInt");
        }
        [Test]
        public void Transform_UnaryMinusVariable_ProducesUnaryOpNode()
        {
            // x := -y  ->  Assign(Identifier x, UnaryOp('-', Identifier y))
            var pool = new StringPool();
            var builder = new AstBuilder();
            uint xOffset = pool.Intern("x");
            uint yOffset = pool.Intern("y");
            uint intOffset = pool.Intern("integer");

            int target = builder.Add((byte)PascalAstNodeKind.Identifier, 0, xOffset);
            int operand = builder.Add((byte)PascalAstNodeKind.Identifier, 0, yOffset);
            int unary = builder.Add((byte)PascalAstNodeKind.UnaryOp, 0, (uint)'-', operand);
            int assign = builder.Add((byte)PascalAstNodeKind.Assignment, 0, 0, target, unary);

            int xId = builder.Add((byte)PascalAstNodeKind.Identifier, 0, xOffset);
            int xType = builder.Add((byte)PascalAstNodeKind.TypeDefinition, 0, intOffset);
            int xDecl = builder.Add((byte)PascalAstNodeKind.VariableDeclaration, 0, 0, xId, xType);
            int yId = builder.Add((byte)PascalAstNodeKind.Identifier, 0, yOffset);
            int yType = builder.Add((byte)PascalAstNodeKind.TypeDefinition, 0, intOffset);
            int yDecl = builder.Add((byte)PascalAstNodeKind.VariableDeclaration, 0, 0, yId, yType);

            int block = builder.Add((byte)PascalAstNodeKind.Block, 0, 0, assign);
            int method = builder.Add((byte)PascalAstNodeKind.MethodDeclaration, 0, pool.Intern("main"), xDecl, yDecl, block);
            builder.Add((byte)PascalAstNodeKind.Program, 0, 0, method);

            var transformer = new PascalAstToHlirTransformer(pool);
            var hlir = transformer.Transform(builder.Build());

            int assignIdx = -1;
            for (int i = 0; i < hlir.Count; i++)
                if (hlir.GetKind(i) == (byte)HlirNodeKind.Assign) { assignIdx = i; break; }
            Assert.That(assignIdx, Is.GreaterThanOrEqualTo(0), "Assign node should be present");

            var assignChildren = hlir.Children(assignIdx);
            Assert.That(assignChildren.Length, Is.EqualTo(2));
            Assert.That(hlir.GetKind(assignChildren[1]), Is.EqualTo((byte)HlirNodeKind.UnaryOp),
                "x := -y must lower to an HLIR UnaryOp, not vanish");

            int unaryIdx = assignChildren[1];
            Assert.That(hlir[unaryIdx].Payload, Is.EqualTo((uint)'-'), "UnaryOp payload must be the '-' op char");
            var unaryChildren = hlir.Children(unaryIdx);
            Assert.That(unaryChildren.Length, Is.EqualTo(1), "UnaryOp must have exactly one operand child");
            Assert.That(hlir.GetKind(unaryChildren[0]), Is.EqualTo((byte)HlirNodeKind.Identifier));
            Assert.That(hlir[unaryChildren[0]].Payload, Is.EqualTo(yOffset), "operand must be y");
        }

        [Test]
        public void Transform_UnaryMinusLiteral_FoldsToTwosComplement()
        {
            // x := -5  ->  Assign(Identifier x, LiteralInt "65531")
            var pool = new StringPool();
            var builder = new AstBuilder();
            uint xOffset = pool.Intern("x");
            uint intOffset = pool.Intern("integer");

            int target = builder.Add((byte)PascalAstNodeKind.Identifier, 0, xOffset);
            int literal = builder.Add((byte)PascalAstNodeKind.LiteralInt, 0, pool.Intern("5"));
            int unary = builder.Add((byte)PascalAstNodeKind.UnaryOp, 0, (uint)'-', literal);
            int assign = builder.Add((byte)PascalAstNodeKind.Assignment, 0, 0, target, unary);

            int xId = builder.Add((byte)PascalAstNodeKind.Identifier, 0, xOffset);
            int xType = builder.Add((byte)PascalAstNodeKind.TypeDefinition, 0, intOffset);
            int xDecl = builder.Add((byte)PascalAstNodeKind.VariableDeclaration, 0, 0, xId, xType);

            int block = builder.Add((byte)PascalAstNodeKind.Block, 0, 0, assign);
            int method = builder.Add((byte)PascalAstNodeKind.MethodDeclaration, 0, pool.Intern("main"), xDecl, block);
            builder.Add((byte)PascalAstNodeKind.Program, 0, 0, method);

            var transformer = new PascalAstToHlirTransformer(pool);
            var hlir = transformer.Transform(builder.Build());

            int assignIdx = -1;
            for (int i = 0; i < hlir.Count; i++)
                if (hlir.GetKind(i) == (byte)HlirNodeKind.Assign) { assignIdx = i; break; }
            Assert.That(assignIdx, Is.GreaterThanOrEqualTo(0));

            var assignChildren = hlir.Children(assignIdx);
            Assert.That(hlir.GetKind(assignChildren[1]), Is.EqualTo((byte)HlirNodeKind.LiteralInt),
                "-5 must constant-fold to a LiteralInt");
            Assert.That(pool.Resolve(hlir[assignChildren[1]].Payload), Is.EqualTo("65531"),
                "-5 folds to its 16-bit two's complement value 65531");
        }

        [Test]
        public void Transform_UnaryMinusNamedConstant_FoldsToTwosComplement()
        {
            // const FIVE = 5; x := -FIVE  ->  Assign(Identifier x, LiteralInt "65531")
            var pool = new StringPool();
            var builder = new AstBuilder();
            uint xOffset = pool.Intern("x");
            uint fiveOffset = pool.Intern("FIVE");
            uint intOffset = pool.Intern("integer");

            int constName = builder.Add((byte)PascalAstNodeKind.Identifier, 0, fiveOffset);
            int constVal = builder.Add((byte)PascalAstNodeKind.LiteralInt, 0, pool.Intern("5"));
            int constDef = builder.Add((byte)PascalAstNodeKind.ConstantDefinition, 0, 0, constName, constVal);

            int target = builder.Add((byte)PascalAstNodeKind.Identifier, 0, xOffset);
            int operand = builder.Add((byte)PascalAstNodeKind.Identifier, 0, fiveOffset);
            int unary = builder.Add((byte)PascalAstNodeKind.UnaryOp, 0, (uint)'-', operand);
            int assign = builder.Add((byte)PascalAstNodeKind.Assignment, 0, 0, target, unary);

            int xId = builder.Add((byte)PascalAstNodeKind.Identifier, 0, xOffset);
            int xType = builder.Add((byte)PascalAstNodeKind.TypeDefinition, 0, intOffset);
            int xDecl = builder.Add((byte)PascalAstNodeKind.VariableDeclaration, 0, 0, xId, xType);

            int block = builder.Add((byte)PascalAstNodeKind.Block, 0, 0, assign);
            int method = builder.Add((byte)PascalAstNodeKind.MethodDeclaration, 0, pool.Intern("main"), constDef, xDecl, block);
            builder.Add((byte)PascalAstNodeKind.Program, 0, 0, method);

            var transformer = new PascalAstToHlirTransformer(pool);
            var hlir = transformer.Transform(builder.Build());

            int assignIdx = -1;
            for (int i = 0; i < hlir.Count; i++)
                if (hlir.GetKind(i) == (byte)HlirNodeKind.Assign) { assignIdx = i; break; }
            Assert.That(assignIdx, Is.GreaterThanOrEqualTo(0));

            var assignChildren = hlir.Children(assignIdx);
            Assert.That(hlir.GetKind(assignChildren[1]), Is.EqualTo((byte)HlirNodeKind.LiteralInt));
            Assert.That(pool.Resolve(hlir[assignChildren[1]].Payload), Is.EqualTo("65531"));
        }

        [Test]
        public void UnaryMinusOfLiteralFoldsToSixteenBitTwosComplement()
        {
            // -N must fold to its 16-bit two's complement value (65536 - N),
            // not the 8-bit one: -5 is 65531, not 251. Today the fold masks
            // to 8 bits ((256 - (N & 0xFF)) & 0xFF), so -5 folds to 251 and
            // -256 folds to 0 — both silently wrong once values are 16-bit.
            var cases = new (string Literal, string Expected)[]
            {
                ("5", "65531"),
                ("1", "65535"),
                ("256", "65280"),
            };
            using (Assert.EnterMultipleScope())
            {
                foreach (var (literal, expected) in cases)
                {
                    string actual = FoldUnaryMinusOfLiteral(literal);
                    Assert.That(actual, Is.EqualTo(expected),
                        $"-{literal} must fold to its 16-bit two's complement value {expected}");
                }
            }
        }

        [Test]
        public void NotOfLiteralFoldsToSixteenBitComplement()
        {
            // not N must fold to its 16-bit complement, matching the
            // runtime lowering: not 300 is $FED3 (65235), not $D3,
            // and not 12 is $FFF3 (65523), not $F3.
            var cases = new (string Literal, string Expected)[]
            {
                ("300", "65235"),
                ("12", "65523"),
            };
            using (Assert.EnterMultipleScope())
            {
                foreach (var (literal, expected) in cases)
                {
                    string actual = FoldUnaryMinusOfLiteral(literal, '!');
                    Assert.That(actual, Is.EqualTo(expected),
                        $"not {literal} must fold to its 16-bit complement {expected}");
                }
            }
        }

        [Test]
        public void Transform_SmallLiteralAssignment_FoldsUnchanged()
        {
            // Guard: widening values to 16 bits must not disturb small
            // literals — x := 42 still folds to "42".
            Assert.That(AssignedLiteralValue("42"), Is.EqualTo("42"));
        }

        /// <summary>Builds `x := -N;` for a literal N, lowers it, and
        /// returns the folded value as decimal text.</summary>
        private static string FoldUnaryMinusOfLiteral(string literal, char op = '-')
        {
            var pool = new StringPool();
            var builder = new AstBuilder();
            uint xOffset = pool.Intern("x");
            uint intOffset = pool.Intern("integer");

            int target = builder.Add((byte)PascalAstNodeKind.Identifier, 0, xOffset);
            int literalNode = builder.Add((byte)PascalAstNodeKind.LiteralInt, 0, pool.Intern(literal));
            int unary = builder.Add((byte)PascalAstNodeKind.UnaryOp, 0, (uint)op, literalNode);
            int assign = builder.Add((byte)PascalAstNodeKind.Assignment, 0, 0, target, unary);

            int xId = builder.Add((byte)PascalAstNodeKind.Identifier, 0, xOffset);
            int xType = builder.Add((byte)PascalAstNodeKind.TypeDefinition, 0, intOffset);
            int xDecl = builder.Add((byte)PascalAstNodeKind.VariableDeclaration, 0, 0, xId, xType);

            int block = builder.Add((byte)PascalAstNodeKind.Block, 0, 0, assign);
            int method = builder.Add((byte)PascalAstNodeKind.MethodDeclaration, 0, pool.Intern("main"), xDecl, block);
            builder.Add((byte)PascalAstNodeKind.Program, 0, 0, method);

            var transformer = new PascalAstToHlirTransformer(pool);
            var hlir = transformer.Transform(builder.Build());

            int assignIdx = -1;
            for (int i = 0; i < hlir.Count; i++)
                if (hlir.GetKind(i) == (byte)HlirNodeKind.Assign) { assignIdx = i; break; }
            Assert.That(assignIdx, Is.GreaterThanOrEqualTo(0), "Assign node should be present");

            var assignChildren = hlir.Children(assignIdx);
            Assert.That(hlir.GetKind(assignChildren[1]), Is.EqualTo((byte)HlirNodeKind.LiteralInt),
                "-N must constant-fold to a LiteralInt");
            return pool.Resolve(hlir[assignChildren[1]].Payload);
        }

        /// <summary>Builds `x := N;` for a literal N, lowers it, and
        /// returns the assigned value as decimal text.</summary>
        private static string AssignedLiteralValue(string literal)
        {
            var pool = new StringPool();
            var builder = new AstBuilder();
            uint xOffset = pool.Intern("x");
            uint intOffset = pool.Intern("integer");

            int target = builder.Add((byte)PascalAstNodeKind.Identifier, 0, xOffset);
            int value = builder.Add((byte)PascalAstNodeKind.LiteralInt, 0, pool.Intern(literal));
            int assign = builder.Add((byte)PascalAstNodeKind.Assignment, 0, 0, target, value);

            int xId = builder.Add((byte)PascalAstNodeKind.Identifier, 0, xOffset);
            int xType = builder.Add((byte)PascalAstNodeKind.TypeDefinition, 0, intOffset);
            int xDecl = builder.Add((byte)PascalAstNodeKind.VariableDeclaration, 0, 0, xId, xType);

            int block = builder.Add((byte)PascalAstNodeKind.Block, 0, 0, assign);
            int method = builder.Add((byte)PascalAstNodeKind.MethodDeclaration, 0, pool.Intern("main"), xDecl, block);
            builder.Add((byte)PascalAstNodeKind.Program, 0, 0, method);

            var transformer = new PascalAstToHlirTransformer(pool);
            var hlir = transformer.Transform(builder.Build());

            int assignIdx = -1;
            for (int i = 0; i < hlir.Count; i++)
                if (hlir.GetKind(i) == (byte)HlirNodeKind.Assign) { assignIdx = i; break; }
            Assert.That(assignIdx, Is.GreaterThanOrEqualTo(0), "Assign node should be present");

            var assignChildren = hlir.Children(assignIdx);
            Assert.That(hlir.GetKind(assignChildren[1]), Is.EqualTo((byte)HlirNodeKind.LiteralInt),
                "a literal assignment must lower to a LiteralInt");
            return pool.Resolve(hlir[assignChildren[1]].Payload);
        }

        private static AstTree BuildCallStatementAst(StringPool pool, string callee)
        {
            var builder = new AstBuilder();
            // Argument-less call statement: MethodCall carries the callee name
            // in its payload and has NO children (children are the arguments).
            int call = builder.Add((byte)PascalAstNodeKind.MethodCall, 0, pool.Intern(callee));
            int block = builder.Add((byte)PascalAstNodeKind.Block, 0, 0, call);
            int method = builder.Add((byte)PascalAstNodeKind.MethodDeclaration, 0, pool.Intern("main"), block);
            builder.Add((byte)PascalAstNodeKind.Program, 0, 0, method);
            return builder.Build();
        }

        [Test]
        public void Transform_ZeroArgProcedureCallStatement_ProducesCallNode()
        {
            // Regression: ProcessMethodCall used to return -1 for childless
            // MethodCall nodes, silently discarding argument-less calls.
            var pool = new StringPool();
            var transformer = new PascalAstToHlirTransformer(pool);
            var hlir = transformer.Transform(BuildCallStatementAst(pool, "TestProc"));

            int callIdx = -1;
            for (int i = 0; i < hlir.Count; i++)
                if (hlir.GetKind(i) == (byte)HlirNodeKind.Call) { callIdx = i; break; }

            Assert.That(callIdx, Is.GreaterThanOrEqualTo(0), "zero-arg procedure call must lower to an HLIR Call");
            Assert.That(pool.Resolve(hlir[callIdx].Payload), Is.EqualTo("TestProc"));
        }

        [Test]
        public void Transform_BareWritelnStatement_ProducesOutputNode()
        {
            // Bare writeln; (no arguments) must still reach the Output
            // lowering so console-less targets can reject it loudly.
            var pool = new StringPool();
            var transformer = new PascalAstToHlirTransformer(pool);
            var hlir = transformer.Transform(BuildCallStatementAst(pool, "writeln"));

            int outputIdx = -1;
            for (int i = 0; i < hlir.Count; i++)
                if (hlir.GetKind(i) == (byte)HlirNodeKind.Output) { outputIdx = i; break; }

            Assert.That(outputIdx, Is.GreaterThanOrEqualTo(0), "bare writeln; must lower to an HLIR Output node");
            Assert.That(hlir[outputIdx].Payload, Is.EqualTo(1u), "writeln payload is 1");
        }

        [Test]
        public void LessThanOfLiteralsFoldsToCorrectValue()
        {
            // The visitor encodes '<=' as 'L' and '>=' as 'G' (single-char
            // payloads); 8-bit unsigned semantics throughout. This slice
            // covers '<' only; '>', '<=', '>=' are separate slices.
            var cases = new (string Left, char Op, string Right, string Expected)[]
            {
                ("1", '<', "2", "1"),
                ("2", '<', "1", "0"),
            };
            Assert.Multiple(() =>
            {
                foreach (var (left, op, right, expected) in cases)
                {
                    string actual = FoldComparison(left, op, right);
                    Assert.That(actual, Is.EqualTo(expected),
                        $"{left} {OpName(op)} {right} must fold to {expected}");
                }
            });
        }

        [Test]
        public void UnhandledRelationalOpsOfLiterals_DoNotFold()
        {
            // The constant fold in BuildBinaryOp had arms only for the
            // arithmetic ops and '<'. The other relational ops ('>', '=',
            // '<>', '<=', '>=') fell through to the default arm and folded
            // to 0, so `x := 3 > 2` assigned 0. Those ops must not fold at
            // all: the comparison stays a BinaryOp node and is evaluated at
            // run time. Fold arms for them are a future slice (see the
            // future-slice marker at the fold in BuildBinaryOp).
            var cases = new (string Left, char Op, string Right)[]
            {
                ("3", '>', "2"),
                ("2", '>', "3"),
                ("3", '=', "3"),
                ("3", '=', "2"),
                ("3", '!', "2"),
                ("3", '!', "3"),
                ("3", 'L', "3"),
                ("2", 'L', "3"),
                ("3", 'G', "3"),
                ("3", 'G', "2"),
            };
            using (Assert.EnterMultipleScope())
            {
                foreach (var (left, op, right) in cases)
                {
                    byte valueKind = ComparisonValueKind(left, op, right);
                    Assert.That(valueKind, Is.EqualTo((byte)HlirNodeKind.BinaryOp),
                        $"{left} {OpName(op)} {right} must not fold to a literal; it must remain a BinaryOp");
                }
            }
        }

        [Test]
        public void ModOfLiteralsFoldsToCorrectValue()
        {
            // The constant fold in BuildBinaryOp had no '%' arm, so a
            // constant mod fell through to the default and folded to
            // 0: `x := 3 mod 2` assigned 0 instead of 1 (and a constant
            // mod case selector dispatched to the wrong arm). A zero
            // divisor folds to 0, exactly as the '/' arm already
            // treats it.
            var cases = new (string Left, string Right, string Expected)[]
            {
                ("3", "2", "1"),
                ("4", "2", "0"),
                ("5", "0", "0"),
            };
            Assert.Multiple(() =>
            {
                foreach (var (left, right, expected) in cases)
                {
                    string actual = FoldMod(left, right);
                    Assert.That(actual, Is.EqualTo(expected),
                        $"{left} mod {right} must fold to {expected}");
                }
            });
        }

        /// <summary>Builds `x := left mod right;` for literal operands,
        /// lowers it, and returns the folded value as decimal text.</summary>
        private static string FoldMod(string left, string right)
        {
            var pool = new StringPool();
            var builder = new AstBuilder();
            uint xOffset = pool.Intern("x");
            uint intOffset = pool.Intern("integer");

            int target = builder.Add((byte)PascalAstNodeKind.Identifier, 0, xOffset);
            int leftLit = builder.Add((byte)PascalAstNodeKind.LiteralInt, 0, pool.Intern(left));
            int rightLit = builder.Add((byte)PascalAstNodeKind.LiteralInt, 0, pool.Intern(right));
            int mod = builder.Add((byte)PascalAstNodeKind.BinaryOp, 0, (uint)'%', leftLit, rightLit);
            int assign = builder.Add((byte)PascalAstNodeKind.Assignment, 0, 0, target, mod);

            int xId = builder.Add((byte)PascalAstNodeKind.Identifier, 0, xOffset);
            int xType = builder.Add((byte)PascalAstNodeKind.TypeDefinition, 0, intOffset);
            int xDecl = builder.Add((byte)PascalAstNodeKind.VariableDeclaration, 0, 0, xId, xType);

            int block = builder.Add((byte)PascalAstNodeKind.Block, 0, 0, assign);
            int method = builder.Add((byte)PascalAstNodeKind.MethodDeclaration, 0, pool.Intern("main"), xDecl, block);
            builder.Add((byte)PascalAstNodeKind.Program, 0, 0, method);

            var transformer = new PascalAstToHlirTransformer(pool);
            var hlir = transformer.Transform(builder.Build());

            int assignIdx = -1;
            for (int i = 0; i < hlir.Count; i++)
                if (hlir.GetKind(i) == (byte)HlirNodeKind.Assign) { assignIdx = i; break; }
            Assert.That(assignIdx, Is.GreaterThanOrEqualTo(0), "Assign node should be present");

            var assignChildren = hlir.Children(assignIdx);
            Assert.That(hlir.GetKind(assignChildren[1]), Is.EqualTo((byte)HlirNodeKind.LiteralInt),
                "a literal mod must constant-fold to a LiteralInt");
            return pool.Resolve(hlir[assignChildren[1]].Payload);
        }

        private static string OpName(char op)
        {
            return op switch
            {
                '<' => "<",
                '>' => ">",
                'L' => "<=",
                'G' => ">=",
                '!' => "<>",
                _ => op.ToString(),
            };
        }

        /// <summary>Builds `x := left op right;` for literal operands, lowers
        /// it, and returns the folded value as decimal text.</summary>
        private static string FoldComparison(string left, char op, string right)
        {
            var pool = new StringPool();
            var builder = new AstBuilder();
            uint xOffset = pool.Intern("x");
            uint intOffset = pool.Intern("integer");

            int target = builder.Add((byte)PascalAstNodeKind.Identifier, 0, xOffset);
            int leftLit = builder.Add((byte)PascalAstNodeKind.LiteralInt, 0, pool.Intern(left));
            int rightLit = builder.Add((byte)PascalAstNodeKind.LiteralInt, 0, pool.Intern(right));
            int opNode = builder.Add((byte)PascalAstNodeKind.BinaryOp, 0, (uint)op);
            int comparison = builder.Add((byte)PascalAstNodeKind.BinaryOp, 0, 0, leftLit, rightLit, opNode);
            int assign = builder.Add((byte)PascalAstNodeKind.Assignment, 0, 0, target, comparison);

            int xId = builder.Add((byte)PascalAstNodeKind.Identifier, 0, xOffset);
            int xType = builder.Add((byte)PascalAstNodeKind.TypeDefinition, 0, intOffset);
            int xDecl = builder.Add((byte)PascalAstNodeKind.VariableDeclaration, 0, 0, xId, xType);

            int block = builder.Add((byte)PascalAstNodeKind.Block, 0, 0, assign);
            int method = builder.Add((byte)PascalAstNodeKind.MethodDeclaration, 0, pool.Intern("main"), xDecl, block);
            builder.Add((byte)PascalAstNodeKind.Program, 0, 0, method);

            var transformer = new PascalAstToHlirTransformer(pool);
            var hlir = transformer.Transform(builder.Build());

            int assignIdx = -1;
            for (int i = 0; i < hlir.Count; i++)
                if (hlir.GetKind(i) == (byte)HlirNodeKind.Assign) { assignIdx = i; break; }
            Assert.That(assignIdx, Is.GreaterThanOrEqualTo(0), "Assign node should be present");

            var assignChildren = hlir.Children(assignIdx);
            Assert.That(hlir.GetKind(assignChildren[1]), Is.EqualTo((byte)HlirNodeKind.LiteralInt),
                "a literal ordering comparison must constant-fold to a LiteralInt");
            return pool.Resolve(hlir[assignChildren[1]].Payload);
        }

        /// <summary>Builds `x := left op right;` for literal operands, lowers
        /// it, and returns the kind of the Assign's value node: BinaryOp when
        /// the comparison is not folded, LiteralInt when it is.</summary>
        private static byte ComparisonValueKind(string left, char op, string right)
        {
            var pool = new StringPool();
            var builder = new AstBuilder();
            uint xOffset = pool.Intern("x");
            uint intOffset = pool.Intern("integer");

            int target = builder.Add((byte)PascalAstNodeKind.Identifier, 0, xOffset);
            int leftLit = builder.Add((byte)PascalAstNodeKind.LiteralInt, 0, pool.Intern(left));
            int rightLit = builder.Add((byte)PascalAstNodeKind.LiteralInt, 0, pool.Intern(right));
            int opNode = builder.Add((byte)PascalAstNodeKind.BinaryOp, 0, (uint)op);
            int comparison = builder.Add((byte)PascalAstNodeKind.BinaryOp, 0, 0, leftLit, rightLit, opNode);
            int assign = builder.Add((byte)PascalAstNodeKind.Assignment, 0, 0, target, comparison);

            int xId = builder.Add((byte)PascalAstNodeKind.Identifier, 0, xOffset);
            int xType = builder.Add((byte)PascalAstNodeKind.TypeDefinition, 0, intOffset);
            int xDecl = builder.Add((byte)PascalAstNodeKind.VariableDeclaration, 0, 0, xId, xType);

            int block = builder.Add((byte)PascalAstNodeKind.Block, 0, 0, assign);
            int method = builder.Add((byte)PascalAstNodeKind.MethodDeclaration, 0, pool.Intern("main"), xDecl, block);
            builder.Add((byte)PascalAstNodeKind.Program, 0, 0, method);

            var transformer = new PascalAstToHlirTransformer(pool);
            var hlir = transformer.Transform(builder.Build());

            int assignIdx = -1;
            for (int i = 0; i < hlir.Count; i++)
                if (hlir.GetKind(i) == (byte)HlirNodeKind.Assign) { assignIdx = i; break; }
            Assert.That(assignIdx, Is.GreaterThanOrEqualTo(0), "Assign node should be present");

            var assignChildren = hlir.Children(assignIdx);
            byte valueKind = hlir.GetKind(assignChildren[1]);
            if (valueKind == (byte)HlirNodeKind.BinaryOp)
            {
                Assert.That(hlir[assignChildren[1]].Payload, Is.EqualTo((uint)op),
                    "the unfolded comparison must keep its operator");
            }
            return valueKind;
        }

        [Test]
        public void RelationalComparisonOfVariables_PreservesEqualityOperator()
        {
            // Guard: a non-literal equality comparison still lowers to a
            // BinaryOp carrying '='; adding ordering comparisons must not
            // disturb equality.
            var pool = new StringPool();
            var builder = new AstBuilder();
            uint xOffset = pool.Intern("x");
            uint yOffset = pool.Intern("y");
            uint intOffset = pool.Intern("integer");

            int target = builder.Add((byte)PascalAstNodeKind.Identifier, 0, xOffset);
            int left = builder.Add((byte)PascalAstNodeKind.Identifier, 0, yOffset);
            int right = builder.Add((byte)PascalAstNodeKind.LiteralInt, 0, pool.Intern("0"));
            int opNode = builder.Add((byte)PascalAstNodeKind.BinaryOp, 0, (uint)'=');
            int comparison = builder.Add((byte)PascalAstNodeKind.BinaryOp, 0, 0, left, right, opNode);
            int assign = builder.Add((byte)PascalAstNodeKind.Assignment, 0, 0, target, comparison);

            int xId = builder.Add((byte)PascalAstNodeKind.Identifier, 0, xOffset);
            int xType = builder.Add((byte)PascalAstNodeKind.TypeDefinition, 0, intOffset);
            int xDecl = builder.Add((byte)PascalAstNodeKind.VariableDeclaration, 0, 0, xId, xType);
            int yId = builder.Add((byte)PascalAstNodeKind.Identifier, 0, yOffset);
            int yType = builder.Add((byte)PascalAstNodeKind.TypeDefinition, 0, intOffset);
            int yDecl = builder.Add((byte)PascalAstNodeKind.VariableDeclaration, 0, 0, yId, yType);

            int block = builder.Add((byte)PascalAstNodeKind.Block, 0, 0, assign);
            int method = builder.Add((byte)PascalAstNodeKind.MethodDeclaration, 0, pool.Intern("main"), xDecl, yDecl, block);
            builder.Add((byte)PascalAstNodeKind.Program, 0, 0, method);

            var transformer = new PascalAstToHlirTransformer(pool);
            var hlir = transformer.Transform(builder.Build());

            int assignIdx = -1;
            for (int i = 0; i < hlir.Count; i++)
                if (hlir.GetKind(i) == (byte)HlirNodeKind.Assign) { assignIdx = i; break; }
            Assert.That(assignIdx, Is.GreaterThanOrEqualTo(0), "Assign node should be present");

            var assignChildren = hlir.Children(assignIdx);
            Assert.That(hlir.GetKind(assignChildren[1]), Is.EqualTo((byte)HlirNodeKind.BinaryOp),
                "a non-literal comparison must lower to an HLIR BinaryOp, not fold");
            Assert.That(hlir[assignChildren[1]].Payload, Is.EqualTo((uint)'='),
                "the BinaryOp must carry the '=' operator");
        }

        [Test]
        public void NotExpressionLowersInsteadOfDroppingEnclosingStatement()
        {
            // `x := not y` must lower to an Assign whose value is a
            // UnaryOp carrying '!' over y. The visitor emits `not` as a
            // UnaryOp (see the visitor test of the same name); today
            // BuildUnaryOp accepts only '-' and returns -1 for '!', so
            // BuildExpression fails and the whole enclosing statement is
            // silently dropped from the block.
            var pool = new StringPool();
            var builder = new AstBuilder();
            uint xOffset = pool.Intern("x");
            uint yOffset = pool.Intern("y");
            uint intOffset = pool.Intern("integer");

            int target = builder.Add((byte)PascalAstNodeKind.Identifier, 0, xOffset);
            int operand = builder.Add((byte)PascalAstNodeKind.Identifier, 0, yOffset);
            int unary = builder.Add((byte)PascalAstNodeKind.UnaryOp, 0, (uint)'!', operand);
            int assign = builder.Add((byte)PascalAstNodeKind.Assignment, 0, 0, target, unary);

            int xId = builder.Add((byte)PascalAstNodeKind.Identifier, 0, xOffset);
            int xType = builder.Add((byte)PascalAstNodeKind.TypeDefinition, 0, intOffset);
            int xDecl = builder.Add((byte)PascalAstNodeKind.VariableDeclaration, 0, 0, xId, xType);
            int yId = builder.Add((byte)PascalAstNodeKind.Identifier, 0, yOffset);
            int yType = builder.Add((byte)PascalAstNodeKind.TypeDefinition, 0, intOffset);
            int yDecl = builder.Add((byte)PascalAstNodeKind.VariableDeclaration, 0, 0, yId, yType);

            int block = builder.Add((byte)PascalAstNodeKind.Block, 0, 0, assign);
            int method = builder.Add((byte)PascalAstNodeKind.MethodDeclaration, 0, pool.Intern("main"), xDecl, yDecl, block);
            builder.Add((byte)PascalAstNodeKind.Program, 0, 0, method);

            var transformer = new PascalAstToHlirTransformer(pool);
            var hlir = transformer.Transform(builder.Build());

            int assignIdx = -1;
            for (int i = 0; i < hlir.Count; i++)
                if (hlir.GetKind(i) == (byte)HlirNodeKind.Assign) { assignIdx = i; break; }
            Assert.That(assignIdx, Is.GreaterThanOrEqualTo(0),
                "x := not y must lower to an HLIR Assign, not vanish");

            using (Assert.EnterMultipleScope())
            {
                var assignChildren = hlir.Children(assignIdx);
                Assert.That(assignChildren.Length, Is.EqualTo(2));
                Assert.That(hlir.GetKind(assignChildren[1]), Is.EqualTo((byte)HlirNodeKind.UnaryOp),
                    "x := not y must lower to an HLIR UnaryOp, not vanish");

                int unaryIdx = assignChildren[1];
                Assert.That(hlir[unaryIdx].Payload, Is.EqualTo((uint)'!'), "UnaryOp payload must be the '!' op char");
                var unaryChildren = hlir.Children(unaryIdx);
                Assert.That(unaryChildren.Length, Is.EqualTo(1), "UnaryOp must have exactly one operand child");
                Assert.That(hlir.GetKind(unaryChildren[0]), Is.EqualTo((byte)HlirNodeKind.Identifier));
                Assert.That(hlir[unaryChildren[0]].Payload, Is.EqualTo(yOffset), "operand must be y");
            }
        }

        [Test]
        public void ExpressionCallLowersToCallWithCorrectFunctionName()
        {
            // Seam test through the real visitor: parse `result := Double(5);`
            // and transform the resulting AST. The HLIR Call must name Double.
            // A Call whose payload resolves to an empty name is the silent
            // miscompile this spec pins: the backend then has no label to
            // resolve for the call. The Call's only argument must be the
            // literal 5 — not the callee name consumed as a spurious
            // Identifier argument while the real argument vanishes.
            const string code = @"
                program Test;
                var result: integer;
                begin
                    result := Double(5);
                end.
            ";
            var inputStream = new AntlrInputStream(code);
            var lexer = new PascalLexer(inputStream);
            var parser = new PascalParser(new CommonTokenStream(lexer));
            var pool = new StringPool();
            var visitor = new PascalToAstVisitor(new AstBuilder(), pool);
            visitor.Visit(parser.program());
            var ast = visitor.BuildTree();

            var transformer = new PascalAstToHlirTransformer(pool);
            var hlir = transformer.Transform(ast);

            int callIdx = -1;
            for (int i = 0; i < hlir.Count; i++)
                if (hlir.GetKind(i) == (byte)HlirNodeKind.Call) { callIdx = i; break; }

            Assert.That(callIdx, Is.GreaterThanOrEqualTo(0), "an expression call must lower to an HLIR Call");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(pool.Resolve(hlir[callIdx].Payload), Is.EqualTo("double"),
                    "the HLIR Call payload must carry the callee name in its canonical (lowercase) spelling, matching statement calls and declarations");
                var callChildren = hlir.Children(callIdx);
                Assert.That(callChildren.Length, Is.EqualTo(1),
                    "the Call must have exactly its one real argument");
                Assert.That(hlir.GetKind(callChildren[0]), Is.EqualTo((byte)HlirNodeKind.LiteralInt),
                    "the argument must be the literal 5, not the callee name");
                Assert.That(pool.Resolve(hlir[callChildren[0]].Payload), Is.EqualTo("5"));
            }
        }

        /// <summary>Builds the AST for `var x: integer; begin x := not &lt;bool&gt;; end.`
        /// with children before parents (AstBuilder post-order contract).</summary>
        private static AstTree BuildNotBooleanLiteralAst(StringPool pool, uint boolPayload)
        {
            var builder = new AstBuilder();
            uint xOffset = pool.Intern("x");
            uint intOffset = pool.Intern("integer");

            int target = builder.Add((byte)PascalAstNodeKind.Identifier, 0, xOffset);
            int literal = builder.Add((byte)PascalAstNodeKind.LiteralBool, 0, boolPayload);
            int unary = builder.Add((byte)PascalAstNodeKind.UnaryOp, 0, (uint)'!', literal);
            int assign = builder.Add((byte)PascalAstNodeKind.Assignment, 0, 0, target, unary);

            int varId = builder.Add((byte)PascalAstNodeKind.Identifier, 0, xOffset);
            int typeDef = builder.Add((byte)PascalAstNodeKind.TypeDefinition, 0, intOffset);
            int varDecl = builder.Add((byte)PascalAstNodeKind.VariableDeclaration, 0, 0, varId, typeDef);

            int block = builder.Add((byte)PascalAstNodeKind.Block, 0, 0, assign);
            int method = builder.Add((byte)PascalAstNodeKind.MethodDeclaration, 0, pool.Intern("main"), varDecl, block);
            builder.Add((byte)PascalAstNodeKind.Program, 0, 0, method);
            return builder.Build();
        }

        [Test]
        public void NotOnTrueLiteralFoldsToFalseLiteralBool()
        {
            // `x := not true` must fold in the frontend to LiteralBool false.
            // Lowering it through BitwiseNot turns 1 into 0xFE, which is
            // nonzero, so a branch condition on it never fires the skip branch
            // and the then-arm runs although `not true` is false.
            var pool = new StringPool();
            var hlir = new PascalAstToHlirTransformer(pool).Transform(BuildNotBooleanLiteralAst(pool, 1));

            int assignIdx = -1;
            for (int i = 0; i < hlir.Count; i++)
                if (hlir.GetKind(i) == (byte)HlirNodeKind.Assign) { assignIdx = i; break; }
            Assert.That(assignIdx, Is.GreaterThanOrEqualTo(0), "Assign node should be present");

            var assignChildren = hlir.Children(assignIdx);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(hlir.GetKind(assignChildren[1]), Is.EqualTo((byte)HlirNodeKind.LiteralBool),
                    "not true must fold to a LiteralBool, not a UnaryOp over the literal");
                Assert.That(hlir[assignChildren[1]].Payload, Is.Zero,
                    "not true must fold to LiteralBool false (payload 0)");
            }
        }

        [Test]
        public void NotOnFalseLiteralFoldsToTrueLiteralBool()
        {
            // Mirror case: `not false` is true, so it must fold to LiteralBool
            // true (payload 1), not to a BitwiseNot over the literal.
            var pool = new StringPool();
            var hlir = new PascalAstToHlirTransformer(pool).Transform(BuildNotBooleanLiteralAst(pool, 0));

            int assignIdx = -1;
            for (int i = 0; i < hlir.Count; i++)
                if (hlir.GetKind(i) == (byte)HlirNodeKind.Assign) { assignIdx = i; break; }
            Assert.That(assignIdx, Is.GreaterThanOrEqualTo(0), "Assign node should be present");

            var assignChildren = hlir.Children(assignIdx);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(hlir.GetKind(assignChildren[1]), Is.EqualTo((byte)HlirNodeKind.LiteralBool),
                    "not false must fold to a LiteralBool, not a UnaryOp over the literal");
                Assert.That(hlir[assignChildren[1]].Payload, Is.EqualTo(1u),
                    "not false must fold to LiteralBool true (payload 1)");
            }
        }
    }
}