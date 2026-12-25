using GameVM.Compiler.Pascal.Ast;

using GameVM.Compiler.Pascal.ANTLR;
using GameVM.Compiler.Pascal.Transformers;
using GameVM.Compiler.Core.IR.Buffers;
using Antlr4.Runtime;

namespace GameVM.Compiler.Pascal.Tests.Transformers
{
    [TestFixture]
    public class PascalToAstVisitorTests
    {
        private static PascalParser.ProgramContext Parse(string code)
        {
            var inputStream = new AntlrInputStream(code);
            var lexer = new PascalLexer(inputStream);
            var tokenStream = new CommonTokenStream(lexer);
            var parser = new PascalParser(tokenStream);
            return parser.program();
        }

        [Test]
        public void Visitor_HandlesSimpleProgram()
        {
            string code = @"
                program Test;
                begin
                end.
            ";

            var context = Parse(code);
            var builder = new AstBuilder();
            var visitor = new PascalToAstVisitor(builder, new StringPool());
            visitor.Visit(context);
            AstTree tree = visitor.BuildTree();
            Assert.That(tree.Count, Is.GreaterThan(0));
            Console.WriteLine($"Node count: {tree.Count}");
            for (int i = 0; i < tree.Count; i++)
            {
                var node = tree[i];
                var children = tree.Children(i);
                Console.WriteLine($"  [{i}] Kind: {(PascalAstNodeKind)node.Kind}, Flags: {node.Flags}, Payload: {node.Payload}, FirstChild: {node.FirstChild}, ChildCount: {node.ChildCount}");
                if (children.Length > 0)
                {
                    Console.Write("    Children: ");
                    for (int c = 0; c < children.Length; c++)
                    {
                        Console.Write($"{(PascalAstNodeKind)tree[children[c]].Kind} ");
                    }
                    Console.WriteLine();
                }
            }
        }

        [Test]
        public void Visitor_HandlesVariableDeclaration()
        {
            string code = @"
                program Test;
                var x: integer;
                begin
                end.
            ";

            var context = Parse(code);
            var builder = new AstBuilder();
            var visitor = new PascalToAstVisitor(builder, new StringPool());
            visitor.Visit(context);

            AstTree tree = visitor.BuildTree();
            Assert.That(tree.Count, Is.GreaterThan(0));

            // Check for METHOD_DECLARATION (kind 10) — Program node wraps the method
            bool foundMethodDecl = false;
            for (int i = 0; i < tree.Count; i++)
            {
                if (tree.GetKind(i) == (byte)PascalAstNodeKind.MethodDeclaration || tree.GetKind(i) == (byte)PascalAstNodeKind.Program)
                {
                    foundMethodDecl = true;
                    break;
                }
            }
            Assert.That(foundMethodDecl, Is.True, "Method declaration should be present");

            Console.WriteLine($"Node count: {tree.Count}");
            for (int i = 0; i < tree.Count; i++)
            {
                var node = tree[i];
                var children = tree.Children(i);
                Console.WriteLine($"  [{i}] Kind: {(PascalAstNodeKind)node.Kind}, Flags: {node.Flags}, Payload: {node.Payload}, Children: {children.Length}");
            }
        }

        [Test]
        public void Visitor_HandlesAssignmentStatement()
        {
            string code = @"
                program Test;
                var x: integer;
                begin
                    x := 42;
                end.
            ";

            var context = Parse(code);
            var builder = new AstBuilder();
            var visitor = new PascalToAstVisitor(builder, new StringPool());
            visitor.Visit(context);

            AstTree tree = visitor.BuildTree();
            Assert.That(tree.Count, Is.GreaterThan(0));

            // Check for ASSIGNMENT (kind 7)
            bool foundAssignment = false;
            for (int i = 0; i < tree.Count; i++)
            {
                if (tree.GetKind(i) == (byte)PascalAstNodeKind.Assignment)
                {
                    foundAssignment = true;
                    var node = tree[i];
                    Assert.That(node.ChildCount, Is.EqualTo(2), "Assignment should have 2 children (target, value)");
                    break;
                }
            }
            Assert.That(foundAssignment, Is.True, "Assignment should be present in the method body");

            Console.WriteLine($"Node count: {tree.Count}");
            for (int i = 0; i < tree.Count; i++)
            {
                var node = tree[i];
                var children = tree.Children(i);
                Console.WriteLine($"  [{i}] Kind: {(PascalAstNodeKind)node.Kind}, Flags: {node.Flags}, Payload: {node.Payload}, Children: {children.Length}");
            }
        }

        [Test]
        public void Visitor_HandlesIfStatement()
        {
            string code = @"
                program Test;
                var x: integer;
                begin
                    if x > 0 then
                        x := 1
                    else
                        x := -1;
                end.
            ";

            var context = Parse(code);
            var builder = new AstBuilder();
            var visitor = new PascalToAstVisitor(builder, new StringPool());
            visitor.Visit(context);

            AstTree tree = visitor.BuildTree();
            Assert.That(tree.Count, Is.GreaterThan(0));

            // Check for IF_STATEMENT (kind 12)
            bool foundIf = false;
            for (int i = 0; i < tree.Count; i++)
            {
                if (tree.GetKind(i) == (byte)PascalAstNodeKind.IfStatement)
                {
                    foundIf = true;
                    var node = tree[i];
                    Assert.That(node.ChildCount >= 2, "If statement should have at least 2 children (condition, then)");
                    break;
                }
            }
            Assert.That(foundIf, Is.True, "If statement should be present in the method body");

            Console.WriteLine($"Node count: {tree.Count}");
            for (int i = 0; i < tree.Count; i++)
            {
                var node = tree[i];
                var children = tree.Children(i);
                Console.WriteLine($"  [{i}] Kind: {(PascalAstNodeKind)node.Kind}, Flags: {node.Flags}, Payload: {node.Payload}, Children: {children.Length}");
            }
        }

        [Test]
        public void CaseOfProducesDispatchNodeNotNop()
        {
            // `case...of` currently falls through VisitStatement to a Nop:
            // the selector and every branch vanish with no error anywhere.
            // The visitor must produce a Case node carrying the selector, one
            // CaseBranch per case list element (each holding its constant
            // labels, then its statement), and the else statements as a
            // trailing Block — the shape the grammar itself describes
            // (`caseListElement : constList COLON statement`, optional
            // `(SEMI ELSE statements)?`). A branch with several labels
            // (`1, 2: ...`) carries one LiteralInt per label.
            string code = @"
                program Test;
                var x: integer;
                begin
                    x := 2;
                    case x of
                        1, 2: x := 10;
                        3: x := 20;
                    else
                        x := 30
                    end;
                end.
            ";

            var context = Parse(code);
            var builder = new AstBuilder();
            var pool = new StringPool();
            var visitor = new PascalToAstVisitor(builder, pool);
            visitor.Visit(context);

            AstTree tree = visitor.BuildTree();
            Assert.That(tree.Count, Is.GreaterThan(0));

            int caseIdx = -1;
            for (int i = 0; i < tree.Count; i++)
            {
                if (tree.GetKind(i) == (byte)PascalAstNodeKind.Case)
                {
                    caseIdx = i;
                    break;
                }
            }
            Assert.That(caseIdx, Is.GreaterThanOrEqualTo(0),
                "Case statement should be present in the method body, not dropped to Nop");

            var caseNode = tree[caseIdx];
            Assert.That(caseNode.ChildCount, Is.EqualTo(4),
                "Case should have 4 children (selector, two branches, else block)");

            var caseChildren = tree.Children(caseIdx);
            int selectorIdx = caseChildren[0];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.GetKind(selectorIdx), Is.EqualTo((byte)PascalAstNodeKind.Identifier),
                    "Case selector must be the identifier expression");
                Assert.That(pool.Resolve(tree[selectorIdx].Payload), Is.EqualTo("x"),
                    "Case selector must be x");
            }

            // First branch: labels 1 and 2, then the assignment.
            int branch12Idx = caseChildren[1];
            Assert.That(tree.GetKind(branch12Idx), Is.EqualTo((byte)PascalAstNodeKind.CaseBranch),
                "Each case list element must be a CaseBranch node");
            var branch12 = tree[branch12Idx];
            Assert.That(branch12.ChildCount, Is.EqualTo(3),
                "A branch with two labels must have 3 children (label, label, statement)");
            var branch12Children = tree.Children(branch12Idx);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.GetKind(branch12Children[0]), Is.EqualTo((byte)PascalAstNodeKind.LiteralInt));
                Assert.That(pool.Resolve(tree[branch12Children[0]].Payload), Is.EqualTo("1"),
                    "First label of the first branch must be 1");
                Assert.That(tree.GetKind(branch12Children[1]), Is.EqualTo((byte)PascalAstNodeKind.LiteralInt));
                Assert.That(pool.Resolve(tree[branch12Children[1]].Payload), Is.EqualTo("2"),
                    "Second label of the first branch must be 2");
                Assert.That(tree.GetKind(branch12Children[2]), Is.EqualTo((byte)PascalAstNodeKind.Assignment),
                    "The last child of a branch must be its statement");
            }

            // Second branch: label 3, then the assignment.
            int branch3Idx = caseChildren[2];
            Assert.That(tree.GetKind(branch3Idx), Is.EqualTo((byte)PascalAstNodeKind.CaseBranch));
            var branch3 = tree[branch3Idx];
            Assert.That(branch3.ChildCount, Is.EqualTo(2),
                "A branch with one label must have 2 children (label, statement)");
            var branch3Children = tree.Children(branch3Idx);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.GetKind(branch3Children[0]), Is.EqualTo((byte)PascalAstNodeKind.LiteralInt));
                Assert.That(pool.Resolve(tree[branch3Children[0]].Payload), Is.EqualTo("3"),
                    "Label of the second branch must be 3");
                Assert.That(tree.GetKind(branch3Children[1]), Is.EqualTo((byte)PascalAstNodeKind.Assignment),
                    "The last child of a branch must be its statement");
            }

            // Else: a Block holding the else statements.
            int elseIdx = caseChildren[3];
            Assert.That(tree.GetKind(elseIdx), Is.EqualTo((byte)PascalAstNodeKind.Block),
                "The else part must be a Block of its statements");
            var elseChildren = tree.Children(elseIdx);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(elseChildren.Length, Is.EqualTo(1),
                    "The else block must hold the single else statement");
                Assert.That(tree.GetKind(elseChildren[0]), Is.EqualTo((byte)PascalAstNodeKind.Assignment),
                    "The else statement must be the `x := 30` assignment");
            }
        }

        [Test]
        public void CaseLabel_UppercaseConstant_InternsLikeItsDeclaration()
        {
            // `const Limit = 2` declares the name interned as written, and
            // every other constant reference (an expression variable) is
            // interned the same way — but the case-label identifier went
            // through the lowercasing InternIdentifier, so a `Limit:` label
            // carried a different pool offset than its declaration and
            // could never resolve to the constant downstream (semantic
            // analysis reported it undefined; HLIR lowering could not find
            // the registered value).
            string code = @"
                program Test;
                const Limit = 2;
                var x: integer;
                begin
                    case x of
                        Limit: x := 20;
                    else
                        x := 40
                    end;
                end.
            ";

            var context = Parse(code);
            var builder = new AstBuilder();
            var pool = new StringPool();
            var visitor = new PascalToAstVisitor(builder, pool);
            visitor.Visit(context);

            AstTree tree = visitor.BuildTree();

            int declNameIdx = -1;
            int labelIdx = -1;
            for (int i = 0; i < tree.Count; i++)
            {
                if (tree.GetKind(i) == (byte)PascalAstNodeKind.ConstantDefinition)
                    declNameIdx = tree.Children(i)[0];
                if (tree.GetKind(i) == (byte)PascalAstNodeKind.CaseBranch)
                    labelIdx = tree.Children(i)[0];
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(declNameIdx, Is.GreaterThanOrEqualTo(0), "the constant declaration must be present");
                Assert.That(labelIdx, Is.GreaterThanOrEqualTo(0), "the case branch label must be present");
                Assert.That(tree.GetKind(labelIdx), Is.EqualTo((byte)PascalAstNodeKind.Identifier),
                    "a named case label must be an Identifier node");
                Assert.That(tree[labelIdx].Payload, Is.EqualTo(tree[declNameIdx].Payload),
                    "the case label must intern the same pool offset as the constant declaration it references");
            }
        }

        [Test]
        public void Visitor_HandlesWhileLoop()
        {
            string code = @"
                program Test;
                var x: integer;
                begin
                    while x > 0 do
                        x := x - 1;
                end.
            ";

            var context = Parse(code);
            var builder = new AstBuilder();
            var visitor = new PascalToAstVisitor(builder, new StringPool());
            visitor.Visit(context);

            AstTree tree = visitor.BuildTree();
            Assert.That(tree.Count, Is.GreaterThan(0));

            // Check for WHILE_STATEMENT (kind 13)
            bool foundWhile = false;
            for (int i = 0; i < tree.Count; i++)
            {
                if (tree.GetKind(i) == (byte)PascalAstNodeKind.WhileStatement)
                {
                    foundWhile = true;
                    var node = tree[i];
                    Assert.That(node.ChildCount == 2, "While statement should have 2 children (condition, body)");
                    break;
                }
            }
            Assert.That(foundWhile, Is.True, "While statement should be present in the method body");

            Console.WriteLine($"Node count: {tree.Count}");
            for (int i = 0; i < tree.Count; i++)
            {
                var node = tree[i];
                var children = tree.Children(i);
                Console.WriteLine($"  [{i}] Kind: {(PascalAstNodeKind)node.Kind}, Flags: {node.Flags}, Payload: {node.Payload}, Children: {children.Length}");
            }
        }

        [Test]
        public void RepeatUntilProducesLoopNodeNotNop()
        {
            // `repeat...until` is currently an explicit Nop in the visitor:
            // the body compiles "successfully" and does nothing, with no
            // error anywhere. The visitor must produce a Repeat node
            // carrying the body and the exit condition, in source order.
            string code = @"
                program Test;
                var x: integer;
                begin
                    x := 0;
                    repeat
                        x := x + 1;
                    until x = 3;
                end.
            ";

            var context = Parse(code);
            var builder = new AstBuilder();
            var visitor = new PascalToAstVisitor(builder, new StringPool());
            visitor.Visit(context);

            AstTree tree = visitor.BuildTree();
            Assert.That(tree.Count, Is.GreaterThan(0));

            int repeatIdx = -1;
            for (int i = 0; i < tree.Count; i++)
            {
                if (tree.GetKind(i) == (byte)PascalAstNodeKind.Repeat)
                {
                    repeatIdx = i;
                    break;
                }
            }
            Assert.That(repeatIdx, Is.GreaterThanOrEqualTo(0),
                "Repeat statement should be present in the method body, not dropped to Nop");

            var repeatNode = tree[repeatIdx];
            Assert.That(repeatNode.ChildCount, Is.EqualTo(2),
                "Repeat should have 2 children (body, condition) in source order");

            var repeatChildren = tree.Children(repeatIdx);
            int bodyIdx = repeatChildren[0];
            int condIdx = repeatChildren[1];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ContainsKind(tree, bodyIdx, PascalAstNodeKind.Assignment), Is.True,
                    "Repeat body must contain the `x := x + 1` assignment");
                Assert.That(tree.GetKind(condIdx), Is.EqualTo((byte)PascalAstNodeKind.BinaryOp),
                    "Repeat condition must be the comparison expression");
            }

            // The condition is `x = 3`: the relational BinaryOp carries the
            // operator as a third child whose payload is the op char.
            var condChildren = tree.Children(condIdx);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(condChildren.Length, Is.EqualTo(3),
                    "Relational condition should have 3 children (left, right, operator)");
                Assert.That(tree[condChildren[2]].Payload, Is.EqualTo((uint)'='),
                    "Repeat exit condition must be the `=` comparison");
            }
        }

        private static bool ContainsKind(AstTree tree, int rootIdx, PascalAstNodeKind kind)
        {
            if (tree.GetKind(rootIdx) == (byte)kind)
                return true;
            foreach (int child in tree.Children(rootIdx))
            {
                if (ContainsKind(tree, child, kind))
                    return true;
            }
            return false;
        }

        [Test]
        public void Visitor_HandlesLiteralTypes()
        {
            string code = @"
                program Test;
                var x: integer;
                var s: string;
                begin
                    x := 42;
                    s := 'hello';
                end.
            ";

            var context = Parse(code);
            var builder = new AstBuilder();
            var visitor = new PascalToAstVisitor(builder, new StringPool());
            visitor.Visit(context);

            AstTree tree = visitor.BuildTree();
            Assert.That(tree.Count, Is.GreaterThan(0));

            // Check for literal types
            bool foundIntLiteral = false;
            bool foundStringLiteral = false;
            for (int i = 0; i < tree.Count; i++)
            {
                var kind = (PascalAstNodeKind)tree.GetKind(i);
                if (kind == PascalAstNodeKind.LiteralInt)
                    foundIntLiteral = true;
                else if (kind == PascalAstNodeKind.LiteralString)
                    foundStringLiteral = true;
            }
            Assert.That(foundIntLiteral, Is.True, "Integer literal should be present");
            Assert.That(foundStringLiteral, Is.True, "String literal should be present");
            for (int i = 0; i < tree.Count; i++)
            {
                var node = tree[i];
                var children = tree.Children(i);
                Console.WriteLine($"  [{i}] Kind: {(PascalAstNodeKind)node.Kind}, Flags: {node.Flags}, Payload: {node.Payload}, Children: {children.Length}");
            }
        }
        [Test]
        public void TrueAndFalseProduceLiteralBoolWithPayloadOneAndZero()
        {
            string code = @"
                program Test;
                var b: boolean;
                begin
                    b := true;
                    b := false;
                end.
            ";

            var context = Parse(code);
            var builder = new AstBuilder();
            var visitor = new PascalToAstVisitor(builder, new StringPool());
            visitor.Visit(context);
            AstTree tree = visitor.BuildTree();

            // Boolean literals are values, not names: true is 1, false is 0.
            // Today the visitor drops them in expression position — VisitFactor
            // has no bool_ case, so each literal becomes a Nop and no
            // LiteralBool node exists at all. (VisitBool_ itself interns
            // "true"/"false" as strings, but nothing reaches it from an
            // expression.) The fix must both visit bool_ as a factor and
            // carry 1 for true and 0 for false as the payload.
            var boolPayloads = new List<uint>();
            for (int i = 0; i < tree.Count; i++)
            {
                if (tree.GetKind(i) == (byte)PascalAstNodeKind.LiteralBool)
                    boolPayloads.Add(tree[i].Payload);
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(boolPayloads, Has.Count.EqualTo(2), "exactly two boolean literals expected");
                Assert.That(boolPayloads[0], Is.EqualTo(1u), "true must carry payload 1");
                Assert.That(boolPayloads[1], Is.Zero, "false must carry payload 0");
            }
        }

        [Test]
        public void Visitor_EmitsUnaryOpForUnaryMinus()
        {
            string code = @"
                program Test;
                var x, y: integer;
                begin
                    x := -y;
                end.
            ";

            var context = Parse(code);
            var builder = new AstBuilder();
            var pool = new StringPool();
            var visitor = new PascalToAstVisitor(builder, pool);
            visitor.Visit(context);
            AstTree tree = visitor.BuildTree();

            // The assignment must survive lowering (previously the whole
            // statement was silently dropped).
            bool foundAssignment = false;
            for (int i = 0; i < tree.Count; i++)
            {
                if (tree.GetKind(i) == (byte)PascalAstNodeKind.Assignment)
                {
                    foundAssignment = true;
                    break;
                }
            }
            Assert.That(foundAssignment, Is.True, "x := -y must not be dropped");

            // Exactly one UnaryOp node: payload '-', exactly one child (the operand).
            uint yOffset = pool.Intern("y");
            int unaryCount = 0;
            int yOperandCount = 0;
            for (int i = 0; i < tree.Count; i++)
            {
                if (tree.GetKind(i) == (byte)PascalAstNodeKind.UnaryOp)
                {
                    unaryCount++;
                    Assert.That(tree[i].Payload, Is.EqualTo((uint)'-'), "UnaryOp payload must be the '-' op char");
                    Assert.That(tree[i].ChildCount, Is.EqualTo(1), "UnaryOp must wrap exactly one operand");
                    var operand = tree[tree.Children(i)[0]];
                    Assert.That((PascalAstNodeKind)operand.Kind, Is.EqualTo(PascalAstNodeKind.Identifier));
                    Assert.That(operand.Payload, Is.EqualTo(yOffset));
                    yOperandCount++;
                }
            }
            Assert.That(unaryCount, Is.EqualTo(1), "exactly one UnaryOp node expected");
            Assert.That(yOperandCount, Is.EqualTo(1), "the factor must be visited exactly once (no duplicate subtree)");
        }

        [Test]
        public void NotEmitsUnaryOpNotSingleChildBinaryOp()
        {
            string code = @"
                program Test;
                var x, y: integer;
                begin
                    x := not y;
                end.
            ";

            var context = Parse(code);
            var builder = new AstBuilder();
            var pool = new StringPool();
            var visitor = new PascalToAstVisitor(builder, pool);
            visitor.Visit(context);
            AstTree tree = visitor.BuildTree();

            // The assignment must survive lowering (previously the whole
            // statement was silently dropped).
            bool foundAssignment = false;
            for (int i = 0; i < tree.Count; i++)
            {
                if (tree.GetKind(i) == (byte)PascalAstNodeKind.Assignment)
                {
                    foundAssignment = true;
                    break;
                }
            }
            Assert.That(foundAssignment, Is.True, "x := not y must not be dropped");

            // Exactly one UnaryOp node: payload '!', exactly one child (the operand).
            // Today `not` is emitted as a BinaryOp with payload '!' and a
            // single child, a shape the middle end rejects — so the whole
            // enclosing statement is silently dropped. No BinaryOp node may
            // carry the '!' payload.
            uint yOffset = pool.Intern("y");
            int unaryCount = 0;
            int yOperandCount = 0;
            using (Assert.EnterMultipleScope())
            {
                for (int i = 0; i < tree.Count; i++)
                {
                    if (tree.GetKind(i) == (byte)PascalAstNodeKind.UnaryOp)
                    {
                        unaryCount++;
                        Assert.That(tree[i].Payload, Is.EqualTo((uint)'!'), "UnaryOp payload must be the '!' op char");
                        Assert.That(tree[i].ChildCount, Is.EqualTo(1), "UnaryOp must wrap exactly one operand");
                        var operand = tree[tree.Children(i)[0]];
                        Assert.That((PascalAstNodeKind)operand.Kind, Is.EqualTo(PascalAstNodeKind.Identifier));
                        Assert.That(operand.Payload, Is.EqualTo(yOffset));
                        yOperandCount++;
                    }
                    if (tree.GetKind(i) == (byte)PascalAstNodeKind.BinaryOp)
                    {
                        Assert.That(tree[i].Payload, Is.Not.EqualTo((uint)'!'),
                            "a BinaryOp must never carry the '!' payload — `not` is a unary op, not a two-operand one");
                    }
                }
                Assert.That(unaryCount, Is.EqualTo(1), "exactly one UnaryOp node expected");
                Assert.That(yOperandCount, Is.EqualTo(1), "the factor must be visited exactly once (no duplicate subtree)");
            }
        }

        [Test]
        public void Visitor_EmitsUnaryOpForNegativeLiteral()
        {
            string code = @"
                program Test;
                var x: integer;
                begin
                    x := -5;
                end.
            ";

            var context = Parse(code);
            var builder = new AstBuilder();
            var visitor = new PascalToAstVisitor(builder, new StringPool());
            visitor.Visit(context);
            AstTree tree = visitor.BuildTree();

            bool foundUnary = false;
            for (int i = 0; i < tree.Count; i++)
            {
                if (tree.GetKind(i) == (byte)PascalAstNodeKind.UnaryOp)
                {
                    foundUnary = true;
                    Assert.That(tree[i].ChildCount, Is.EqualTo(1));
                    var operand = tree[tree.Children(i)[0]];
                    Assert.That((PascalAstNodeKind)operand.Kind, Is.EqualTo(PascalAstNodeKind.LiteralInt));
                    break;
                }
            }
            Assert.That(foundUnary, Is.True, "x := -5 must produce a UnaryOp node");
        }

        private static AstTree BuildTree(string code, out StringPool pool)
        {
            var context = Parse(code);
            var builder = new AstBuilder();
            pool = new StringPool();
            var visitor = new PascalToAstVisitor(builder, pool);
            visitor.Visit(context);
            return visitor.BuildTree();
        }

        // A type definition binds a name to its underlying type: a
        // TypeDefinition node with an Identifier child carrying the name.
        // (A bare TypeDefinition leaf is a type *reference*, the shape
        // variable declarations already emit; only a definition has
        // children.)
        private static int FindTypeDefinition(AstTree tree, StringPool pool, string name)
        {
            for (int i = 0; i < tree.Count; i++)
            {
                if (tree.GetKind(i) != (byte)PascalAstNodeKind.TypeDefinition)
                    continue;
                foreach (int childIdx in tree.Children(i))
                {
                    if (tree.GetKind(childIdx) == (byte)PascalAstNodeKind.Identifier &&
                        string.Equals(pool.Resolve(tree[childIdx].Payload), name, StringComparison.OrdinalIgnoreCase))
                        return i;
                }
            }
            return -1;
        }

        private static bool SubtreeContainsIdentifier(AstTree tree, StringPool pool, int rootIdx, string name)
        {
            if (tree.GetKind(rootIdx) == (byte)PascalAstNodeKind.Identifier &&
                string.Equals(pool.Resolve(tree[rootIdx].Payload), name, StringComparison.OrdinalIgnoreCase))
                return true;
            foreach (int childIdx in tree.Children(rootIdx))
            {
                if (SubtreeContainsIdentifier(tree, pool, childIdx, name))
                    return true;
            }
            return false;
        }

        private static bool SubtreeContainsLiteralInt(AstTree tree, int rootIdx, uint value)
        {
            if (tree.GetKind(rootIdx) == (byte)PascalAstNodeKind.LiteralInt && tree[rootIdx].Payload == value)
                return true;
            foreach (int childIdx in tree.Children(rootIdx))
            {
                if (SubtreeContainsLiteralInt(tree, childIdx, value))
                    return true;
            }
            return false;
        }

        [Test]
        public void Visit_TypeDeclaration_ProducesTypeDefinition()
        {
            string code = @"
                program Test;
                type TScore = Integer;
                var s: TScore;
                begin
                    s := 42;
                end.
            ";

            AstTree tree = BuildTree(code, out var pool);
            int defIdx = FindTypeDefinition(tree, pool, "tscore");

            bool bindsUnderlyingType = false;
            if (defIdx >= 0)
            {
                foreach (int childIdx in tree.Children(defIdx))
                {
                    if (tree.GetKind(childIdx) == (byte)PascalAstNodeKind.TypeDefinition &&
                        string.Equals(pool.Resolve(tree[childIdx].Payload), "integer", StringComparison.OrdinalIgnoreCase))
                        bindsUnderlyingType = true;
                }
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(defIdx, Is.GreaterThanOrEqualTo(0),
                    "a type section must produce a TypeDefinition binding the declared name — today the type section is never visited and the definition is dropped");
                Assert.That(bindsUnderlyingType, Is.True,
                    "the TypeDefinition must carry its underlying type ('integer') as a type-reference child");
            }
        }

        [Test]
        public void Visit_EnumeratedTypeDeclaration_ProducesTypeDefinitionWithMembers()
        {
            string code = @"
                program Test;
                type TColor = (Red, Green, Blue);
                var c: TColor;
                begin
                end.
            ";

            AstTree tree = BuildTree(code, out var pool);
            int defIdx = FindTypeDefinition(tree, pool, "tcolor");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(defIdx, Is.GreaterThanOrEqualTo(0),
                    "an enumerated type declaration must produce a TypeDefinition binding 'tcolor'");
                Assert.That(defIdx >= 0 && SubtreeContainsIdentifier(tree, pool, defIdx, "red"), Is.True,
                    "the definition must carry the 'Red' member");
                Assert.That(defIdx >= 0 && SubtreeContainsIdentifier(tree, pool, defIdx, "green"), Is.True,
                    "the definition must carry the 'Green' member");
                Assert.That(defIdx >= 0 && SubtreeContainsIdentifier(tree, pool, defIdx, "blue"), Is.True,
                    "the definition must carry the 'Blue' member");
            }
        }

        [Test]
        public void Visit_SubrangeTypeDeclaration_ProducesTypeDefinitionWithBounds()
        {
            string code = @"
                program Test;
                type TDigit = 0..9;
                var d: TDigit;
                begin
                end.
            ";

            AstTree tree = BuildTree(code, out var pool);
            int defIdx = FindTypeDefinition(tree, pool, "tdigit");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(defIdx, Is.GreaterThanOrEqualTo(0),
                    "a subrange type declaration must produce a TypeDefinition binding 'tdigit'");
                Assert.That(defIdx >= 0 && SubtreeContainsLiteralInt(tree, defIdx, 0), Is.True,
                    "the definition must carry the lower bound 0");
                Assert.That(defIdx >= 0 && SubtreeContainsLiteralInt(tree, defIdx, 9), Is.True,
                    "the definition must carry the upper bound 9");
            }
        }

        [Test]
        public void Visit_ProgramWithoutTypeSection_ProducesNoTypeDefinition()
        {
            string code = @"
                program Test;
                var x: integer;
                begin
                    x := 1;
                end.
            ";

            AstTree tree = BuildTree(code, out var pool);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(FindTypeDefinition(tree, pool, "integer"), Is.EqualTo(-1),
                    "a program with no type section must not gain a type definition");
                Assert.That(FindTypeDefinition(tree, pool, "x"), Is.EqualTo(-1),
                    "a variable declaration is a type reference, not a type definition");
            }
        }

        [Test]
        public void LabelDeclarationAndGotoProduceLabelAndJumpNodes()
        {
            // Labels and `goto` currently vanish: VisitBlock never visits
            // the label declaration part, VisitStatement has no goto branch
            // (a goto falls through to a Nop), and a labelled statement's
            // label is dropped while its statement is kept. A program that
            // jumps therefore compiles cleanly and goes nowhere. The
            // visitor must emit a LabelDeclaration for the `label 1;` part,
            // a Goto node for the `goto 1;` statement, and a Label node
            // marking the `1:` statement — the Goto and the Label
            // identifying the same label, matching the HLIR convention
            // (Label/Jump payload = the label's pool offset).
            string code = @"
                program Test;
                label 1;
                var x: integer;
                begin
                    x := 1;
                    goto 1;
                    x := 2;
                1:  x := 3;
                end.
            ";

            var context = Parse(code);
            var builder = new AstBuilder();
            var pool = new StringPool();
            var visitor = new PascalToAstVisitor(builder, pool);
            visitor.Visit(context);

            AstTree tree = visitor.BuildTree();
            Assert.That(tree.Count, Is.GreaterThan(0));

            int declarationIdx = -1;
            int gotoIdx = -1;
            int labelIdx = -1;
            int assignCount = 0;
            for (int i = 0; i < tree.Count; i++)
            {
                var kind = (PascalAstNodeKind)tree.GetKind(i);
                if (kind == PascalAstNodeKind.LabelDeclaration && declarationIdx < 0)
                    declarationIdx = i;
                if (kind == PascalAstNodeKind.Goto && gotoIdx < 0)
                    gotoIdx = i;
                if (kind == PascalAstNodeKind.Label && labelIdx < 0)
                    labelIdx = i;
                if (kind == PascalAstNodeKind.Assignment)
                    assignCount++;
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(declarationIdx, Is.GreaterThanOrEqualTo(0),
                    "the label declaration part must produce a LabelDeclaration node, not be dropped");
                Assert.That(gotoIdx, Is.GreaterThanOrEqualTo(0),
                    "goto must produce a Goto node, not a Nop");
                Assert.That(labelIdx, Is.GreaterThanOrEqualTo(0),
                    "the labelled statement must carry a Label node");
                Assert.That(assignCount, Is.EqualTo(3),
                    "all three assignments must survive, including the labelled one");
            }
            if (gotoIdx >= 0 && labelIdx >= 0)
            {
                Assert.That(tree[labelIdx].Payload, Is.EqualTo(tree[gotoIdx].Payload),
                    "the Label node and the Goto node must identify the same label");
            }
        }

        [Test]
        public void FunctionDeclarationProducesMethodDeclaration()
        {
            string code = @"
                program Test;
                function Seven: Integer;
                begin
                  Seven := 42;
                end;
                begin
                end.
            ";

            var context = Parse(code);
            var pool = new StringPool();
            var visitor = new PascalToAstVisitor(new AstBuilder(), pool);
            visitor.Visit(context);
            AstTree tree = visitor.BuildTree();

            int methodDeclIdx = -1;
            for (int i = 0; i < tree.Count; i++)
            {
                if ((PascalAstNodeKind)tree.GetKind(i) == PascalAstNodeKind.MethodDeclaration
                    && pool.Resolve(tree[i].Payload) == "seven")
                    methodDeclIdx = i;
            }

            Assert.That(methodDeclIdx, Is.GreaterThanOrEqualTo(0),
                "a declared function must appear in the AST as a MethodDeclaration named for the function — today it is silently dropped");

            // The declaration must carry its body: the assignment
            // `Seven := 42` lives in the declaration's subtree.
            var stack = new Stack<int>();
            stack.Push(methodDeclIdx);
            bool foundAssignment = false;
            while (stack.Count > 0)
            {
                int current = stack.Pop();
                if ((PascalAstNodeKind)tree.GetKind(current) == PascalAstNodeKind.Assignment)
                    foundAssignment = true;
                foreach (var child in tree.Children(current))
                    stack.Push(child);
            }
            Assert.That(foundAssignment, Is.True,
                "the function body must be inside the MethodDeclaration, not dropped with the declaration");
        }

        [Test]
        public void FunctionCallAsExpressionCarriesCalleeNameInPayload()
        {
            // A function call used as an expression must carry the callee
            // name in the MethodCall node's payload — the same shape a
            // statement call already uses, and the shape
            // PascalAstToHlirTransformer.ProcessMethodCall consumes. If the
            // name rides in a child Identifier instead, the middle end reads
            // an empty name and treats the callee's name as an extra
            // argument while the real argument vanishes.
            string code = @"
                program Test;
                var result: integer;
                begin
                    result := Double(5);
                end.
            ";

            var context = Parse(code);
            var builder = new AstBuilder();
            var visitor = new PascalToAstVisitor(builder, new StringPool());
            visitor.Visit(context);
            AstTree tree = visitor.BuildTree();

            int callIdx = -1;
            for (int i = 0; i < tree.Count; i++)
            {
                if (tree.GetKind(i) == (byte)PascalAstNodeKind.MethodCall)
                {
                    callIdx = i;
                    break;
                }
            }

            Assert.That(callIdx, Is.GreaterThanOrEqualTo(0), "result := Double(5) must produce a MethodCall node");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(visitor.StringPool.Resolve(tree[callIdx].Payload), Is.EqualTo("double"),
                    "the MethodCall payload must carry the callee name in its canonical (lowercase) spelling, matching statement calls and declarations");
                var callChildren = tree.Children(callIdx);
                Assert.That(callChildren.Length, Is.EqualTo(1),
                    "the call's only child must be its argument expression");
                Assert.That((PascalAstNodeKind)tree[callChildren[0]].Kind, Is.EqualTo(PascalAstNodeKind.LiteralInt),
                    "the argument must be the literal 5, not the callee name");
                Assert.That(visitor.StringPool.Resolve(tree[callChildren[0]].Payload), Is.EqualTo("5"));
            }
        }
    }
}