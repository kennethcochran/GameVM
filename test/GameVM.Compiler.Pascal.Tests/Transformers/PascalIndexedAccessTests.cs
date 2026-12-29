using GameVM.Compiler.Core.IR.Hlir;

namespace GameVM.Compiler.Pascal.Tests.Transformers
{
    /// <summary>
    /// Indexed-access lowering at the Pascal frontend seam: an array
    /// declaration reserves its whole extent, an indexed access
    /// carries the element size, and shapes with no known layout fail
    /// loudly instead of reserving scalar storage for an array.
    /// </summary>
    [TestFixture]
    public class PascalIndexedAccessTests
    {
        private static (PascalFrontend Frontend, int HlirCount) Parse(string source)
        {
            var frontend = new PascalFrontend();
            var result = frontend.ParseToHlir(source);
            return (frontend, result.Hlir.Count);
        }

        private static (PascalFrontend Frontend, HlirTree Tree) ParseTree(string source)
        {
            var frontend = new PascalFrontend();
            var result = frontend.ParseToHlir(source);
            return (frontend, result.Hlir);
        }

        private static int CountOfKind(HlirTree tree, HlirNodeKind kind)
        {
            int count = 0;
            for (int i = 0; i < tree.Count; i++)
            {
                if ((HlirNodeKind)tree[i].Kind == kind)
                    count++;
            }
            return count;
        }

        private static List<(string Lower, string Upper)> ConversionIntervals(
            PascalFrontend frontend, HlirTree tree)
        {
            var intervals = new List<(string Lower, string Upper)>();
            for (int i = 0; i < tree.Count; i++)
            {
                if ((HlirNodeKind)tree[i].Kind != HlirNodeKind.CheckedConvert)
                    continue;
                var children = tree.Children(i);
                intervals.Add((
                    frontend.StringPool!.Resolve(tree[children[1]].Payload),
                    frontend.StringPool!.Resolve(tree[children[2]].Payload)));
            }
            return intervals;
        }

        private static List<HlirNode> NodesOfKind(PascalFrontend frontend, string source, HlirNodeKind kind)
        {
            var result = frontend.ParseToHlir(source);
            var nodes = new List<HlirNode>();
            for (int i = 0; i < result.Hlir.Count; i++)
            {
                if ((HlirNodeKind)result.Hlir[i].Kind == kind)
                    nodes.Add(result.Hlir[i]);
            }
            return nodes;
        }

        [Test]
        public void ArrayDeclaration_ReservesWholeExtent()
        {
            // Six Integer elements at one byte each — the allocation
            // an Integer holding byte-fitting values takes today: the
            // declaration payload is the 6-byte extent MLIR reserves,
            // not the one slot a scalar declaration would take.
            var frontend = new PascalFrontend();
            var declarations = NodesOfKind(frontend, @"
                program Test;
                var a: array[5..10] of Integer;
                var x: Integer;
                begin
                    x := a[5];
                end.", HlirNodeKind.VariableDeclaration);

            Assert.That(declarations.Select(d => d.Payload), Does.Contain(6u),
                "array[5..10] of Integer reserves 6 elements x 1 byte");
            Assert.That(declarations.Select(d => d.Payload), Does.Contain(0u),
                "the scalar declaration keeps payload 0");
        }

        [Test]
        public void ArrayBound_LocalConstantShadowsGlobalCaseVariant()
        {
            // Pascal names are case-insensitive, so the procedure's
            // `n = 3` shadows the program's `N = 1`: the local array
            // reserves three bytes, and the enclosing bound still
            // reserves one after the procedure.
            var frontend = new PascalFrontend();
            var declarations = NodesOfKind(frontend, @"
                program Test;
                const N = 1;
                procedure P;
                const n = 3;
                var a: array[1..n] of Integer;
                begin
                    a[3] := 7;
                end;
                var b: array[1..N] of Integer;
                begin
                    P;
                    b[1] := 1;
                end.", HlirNodeKind.VariableDeclaration);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
                Assert.That(declarations.Select(d => d.Payload), Does.Contain(3u),
                    "the local n = 3 bounds the local array");
                Assert.That(declarations.Select(d => d.Payload), Does.Contain(1u),
                    "the global N = 1 bounds the global array");
            }
        }

        [TestCase("array[1..2] of {units} Integer")]
        [TestCase("array[1 (*first*) .. 2] of Integer")]
        [TestCase("array[1 {..99, ]} .. 2] of Integer")]
        [TestCase("packed{dense}array[1..2] of{units}Integer")]
        [TestCase("array[+{low}1..2] of Integer")]
        public void ArrayDeclaration_CommentsInTypeText_DoNotReachLayout(string arrayType)
        {
            // The lexer skips both comment spellings, so a comment
            // anywhere in the type text — element type, bounds, even
            // one carrying bracket and separator characters — is not
            // layout: the declaration still reserves two bytes.
            var frontend = new PascalFrontend();
            var declarations = NodesOfKind(frontend, $@"
                program Test;
                var a: {arrayType};
                begin
                    a[1] := 7;
                end.", HlirNodeKind.VariableDeclaration);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
                Assert.That(declarations.Select(d => d.Payload), Does.Contain(2u),
                    "two Integer elements reserve 2 bytes, comment notwithstanding");
            }
        }

        [TestCase("array[-1..1] of Byte")]
        [TestCase("array[- 1..1] of Byte")]
        [TestCase("array[-  1..+ 1] of Byte")]
        public void ArrayDeclaration_SignedBoundsIgnoreWhitespaceAfterSign(string arrayType)
        {
            // The lexer skips whitespace, so a space between a bound's
            // sign and its digits is the same declaration: three Byte
            // elements reserve three bytes either way.
            var frontend = new PascalFrontend();
            var declarations = NodesOfKind(frontend, $@"
                program Test;
                var a: {arrayType};
                begin
                    a[0] := 7;
                end.", HlirNodeKind.VariableDeclaration);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
                Assert.That(declarations.Select(d => d.Payload), Does.Contain(3u),
                    "array[-1..1] of Byte reserves 3 elements x 1 byte");
            }
        }

        [Test]
        public void ArrayDeclaration_CommentsInNestedArrayType_DoNotReachLayout()
        {
            // The nested element type is layout-parsed from the same
            // stripped text, so a comment separating its keywords
            // from their neighbours is not layout either.
            var frontend = new PascalFrontend();
            var declarations = NodesOfKind(frontend, @"
                program Test;
                var a: array[1..2] of{outer}array[1..1] of{inner}Integer;
                begin
                    a[1, 1] := 7;
                end.", HlirNodeKind.VariableDeclaration);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
                Assert.That(declarations.Select(d => d.Payload), Does.Contain(2u),
                    "two Integer elements reserve 2 bytes, comment notwithstanding");
            }
        }

        [Test]
        public void IndexedAccess_CarriesElementSize()
        {
            var frontend = new PascalFrontend();
            var accesses = NodesOfKind(frontend, @"
                program Test;
                var a: array[1..10] of Integer;
                var b: array[1..10] of Byte;
                var x: Integer;
                begin
                    a[2] := 30;
                    x := a[2] + b[3];
                end.", HlirNodeKind.IndexedAccess);

            Assert.That(accesses.Select(a => a.Payload), Is.EquivalentTo(new uint[] { 1, 1, 1 }),
                "elements reserve one byte, the allocation Integer takes today");
        }

        [Test]
        public void IndexedAccess_LowerBoundIsSubtractedFromOffset()
        {
            // The first element of array[5..10] sits at byte offset 0
            // and the last at offset 5. If the lower bound were not
            // subtracted, both accesses would address five bytes past
            // their element — into whatever storage follows the array —
            // while a write-then-read-back scenario would still pass,
            // because both sides would be shifted alike.
            var frontend = new PascalFrontend();
            var result = frontend.ParseToHlir(@"
                program Test;
                var a: array[5..10] of Integer;
                begin
                    a[5] := 7;
                    a[10] := 9;
                end.");

            var offsets = new List<long>();
            for (int i = 0; i < result.Hlir.Count; i++)
            {
                if ((HlirNodeKind)result.Hlir[i].Kind != HlirNodeKind.IndexedAccess)
                    continue;
                int offsetIdx = result.Hlir.Children(i)[1];
                using (Assert.EnterMultipleScope())
                {
                    Assert.That((HlirNodeKind)result.Hlir[offsetIdx].Kind,
                        Is.EqualTo(HlirNodeKind.BinaryOp),
                        "the offset subtracts the lower bound from the index");
                    Assert.That((char)result.Hlir[offsetIdx].Payload, Is.EqualTo('-'));
                }
                var terms = result.Hlir.Children(offsetIdx);
                long index = long.Parse(frontend.StringPool!.Resolve(
                    result.Hlir[terms[0]].Payload));
                long lowerBound = long.Parse(frontend.StringPool.Resolve(
                    result.Hlir[terms[1]].Payload));
                offsets.Add(index - lowerBound);
            }

            Assert.That(offsets, Is.EqualTo(new long[] { 0, 5 }),
                "a[5] is the first element (offset 0), a[10] the last (offset 5)");
        }

        [Test]
        public void TooWideLiteralElementAssignment_FailsLoudly()
        {
            var (frontend, count) = Parse(@"
                program Test;
                var a: array[1..10] of Integer;
                begin
                    a[2] := 300;
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(count, Is.Zero);
                Assert.That(frontend.LastParseErrors, Has.Some.Contains("one-byte array element"));
            }
        }

        [TestCase("a[2] := 200 + 100;")]
        [TestCase("a[2] := 400 - 100;")]
        [TestCase("a[2] := 5 - 10;")]
        [TestCase("a[2] := 100 * 3;")]
        [TestCase("a[2] := 600 div 2;")]
        [TestCase("a[2] := 700 mod 400;")]
        [TestCase("a[2] := 511 and 300;")]
        [TestCase("a[2] := 256 or 44;")]
        [TestCase("a[2] := -5;")]
        [TestCase("a[2] := Big;")]
        [TestCase("a[2] := Big + 0;")]
        public void TooWideConstantElementAssignment_FailsLoudly(string assignment)
        {
            // The value is constant however it is spelled — a folded
            // sum or a named constant — so storing it in a one-byte
            // element would silently keep only its low byte.
            var (frontend, count) = Parse($@"
                program Test;
                const Big = 300;
                var a: array[1..10] of Integer;
                begin
                    {assignment}
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(count, Is.Zero);
                Assert.That(frontend.LastParseErrors, Has.Some.Contains("one-byte array element"));
            }
        }

        [TestCase("x: Integer;", "a[2] := x;")]
        [TestCase("x: Word;", "a[2] := x;")]
        [TestCase("x: Integer;", "a[2] := x + 0;")]
        public void WideVariableElementAssignment_CompilesWithCheckedConversion(
            string declaration, string assignment)
        {
            // x := 300 is a legal Integer value, but the element
            // reserves one byte: storing x unchecked would silently
            // keep only its low byte (44). A source whose declared
            // type is wider than one byte compiles through a
            // checked conversion instead of being rejected for a
            // value it may never hold.
            var (frontend, tree) = ParseTree($@"
                program Test;
                var a: array[1..10] of Integer;
                var {declaration}
                begin
                    x := 300;
                    {assignment}
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Not.Zero);
                Assert.That(CountOfKind(tree, HlirNodeKind.CheckedConvert), Is.EqualTo(1),
                    "a may-fit value stores through one checked conversion, never a truncated low byte");
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
            }
        }

        [TestCase("flags[0] := x = 0;")]
        [TestCase("flags[0] := x <> y;")]
        [TestCase("flags[0] := x < y;")]
        [TestCase("flags[0] := x <= 300;")]
        [TestCase("flags[0] := x > y;")]
        [TestCase("flags[0] := x >= y;")]
        [TestCase("flags[0] := (x = 0) and (y = 0);")]
        public void WideComparisonElementAssignment_IsAccepted(string assignment)
        {
            // A comparison's result is 0 or 1 however wide its
            // operands are: the operands' width does not reach the
            // element, so rejecting the write would refuse a value
            // that cannot truncate.
            var (frontend, tree) = ParseTree($@"
                program Test;
                var flags: array[0..1] of Boolean;
                var x: Integer;
                var y: Integer;
                begin
                    x := 300;
                    y := 400;
                    {assignment}
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Not.Zero);
                Assert.That(CountOfKind(tree, HlirNodeKind.CheckedConvert), Is.Zero,
                    "a provably byte-fitting value needs no runtime check");
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
            }
        }

        [TestCase("a[2] := (x = 0) + y;")]
        [TestCase("a[2] := y + (x = 0);")]
        public void ComparisonPlusWideElementAssignment_CompilesWithCheckedConversion(string assignment)
        {
            // The comparison contributes only 0 or 1, but the sum
            // still carries y whole: y := 400 makes the result 400
            // or 401, and the one-byte element would silently keep
            // only its low byte.
            var (frontend, tree) = ParseTree($@"
                program Test;
                var a: array[1..10] of Integer;
                var x: Integer;
                var y: Integer;
                begin
                    x := 300;
                    y := 400;
                    {assignment}
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Not.Zero);
                Assert.That(CountOfKind(tree, HlirNodeKind.CheckedConvert), Is.EqualTo(1),
                    "a may-fit value stores through one checked conversion, never a truncated low byte");
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
            }
        }

        [Test]
        public void NotComparisonElementAssignment_CompilesWithCheckedConversion()
        {
            // `not (x = 0)` complements in value position (BitwiseNot,
            // a 16-bit complement), so the result can leave 0..255
            // even though the comparison inside is 0 or 1; storing it
            // in a one-byte element would silently keep only its low
            // byte.
            var (frontend, tree) = ParseTree(@"
                program Test;
                var a: array[0..0] of Byte;
                var x: Integer;
                begin
                    x := 0;
                    a[0] := not (x = 0);
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Not.Zero);
                Assert.That(CountOfKind(tree, HlirNodeKind.CheckedConvert), Is.EqualTo(1),
                    "a may-fit value stores through one checked conversion, never a truncated low byte");
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
            }
        }

        [TestCase("a[0] := a[1] + a[2];")]
        [TestCase("a[0] := b + c;")]
        [TestCase("a[0] := b - c;")]
        [TestCase("a[0] := b * 2;")]
        [TestCase("a[0] := a[1] + 1;")]
        [TestCase("a[0] := -b;")]
        [TestCase("a[0] := (b*b*b*b*b*b*b*b) or 0;")]
        public void ArithmeticResultElementAssignment_CompilesWithCheckedConversion(string assignment)
        {
            // Each operand fits one byte, but the computed result
            // need not: 200 + 100 is 300, and the one-byte element
            // would silently keep only its low byte (44). A result
            // whose range can leave 0..255 stores through a checked
            // conversion exactly as a known-wide source does.
            var (frontend, tree) = ParseTree($@"
                program Test;
                var a: array[0..2] of Byte;
                var b: Byte;
                var c: Byte;
                begin
                    a[1] := 200;
                    a[2] := 100;
                    {assignment}
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Not.Zero);
                Assert.That(CountOfKind(tree, HlirNodeKind.CheckedConvert), Is.EqualTo(1),
                    "a may-fit value stores through one checked conversion, never a truncated low byte");
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
            }
        }

        [TestCase("a[0] := a[1];")]
        [TestCase("a[0] := a[1] div 2;")]
        [TestCase("a[0] := a[1] mod 16;")]
        [TestCase("a[0] := b and 15;")]
        [TestCase("a[0] := (b = 0) + (c = 0);")]
        [TestCase("a[0] := d + e;")]
        [TestCase("a[0] := not (65280 + b);")]
        public void ByteFittingArithmeticElementAssignment_IsAccepted(string assignment)
        {
            // A computed result that provably stays inside 0..255
            // needs no checked conversion: a direct element copy, a
            // halved or remaindered element, a masked byte, a sum of
            // two comparison results, a sum of two 0..100 subranges,
            // and the 16-bit complement of a value in the top byte
            // of the value space cannot truncate, so rejecting
            // them would refuse writes that are safe. This pins
            // frontend acceptance only: div/mod have no core
            // lowering yet, so those two cases do not compile end
            // to end today — core rejects them loudly in a value
            // position, scalar and indexed alike.
            var (frontend, tree) = ParseTree($@"
                program Test;
                var a: array[0..2] of Byte;
                var b: Byte;
                var c: Byte;
                var d: 0..100;
                var e: 0..100;
                begin
                    {assignment}
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Not.Zero);
                Assert.That(CountOfKind(tree, HlirNodeKind.CheckedConvert), Is.Zero,
                    "a provably byte-fitting value needs no runtime check");
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
            }
        }

        [Test]
        public void WideParameterElementAssignment_CompilesWithCheckedConversion()
        {
            var (frontend, tree) = ParseTree(@"
                program Test;
                var a: array[1..10] of Integer;
                procedure Store(x: Integer);
                begin
                    a[2] := x;
                end;
                begin
                    Store(300);
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Not.Zero);
                Assert.That(CountOfKind(tree, HlirNodeKind.CheckedConvert), Is.EqualTo(1),
                    "a may-fit value stores through one checked conversion, never a truncated low byte");
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
            }
        }

        [Test]
        public void WideFunctionResultElementAssignment_CompilesWithCheckedConversion()
        {
            // A call result carries its declared result type's
            // width: F returns 300 through an Integer result, so
            // storing it in a one-byte element would silently keep
            // only its low byte (44) — the call's arguments do not
            // set that width, the declaration does.
            var (frontend, tree) = ParseTree(@"
                program Test;
                var a: array[0..0] of Byte;
                function F(n: Integer): Integer;
                begin
                    F := 300;
                end;
                begin
                    a[0] := F(0);
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Not.Zero);
                Assert.That(CountOfKind(tree, HlirNodeKind.CheckedConvert), Is.EqualTo(1),
                    "a may-fit value stores through one checked conversion, never a truncated low byte");
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
            }
        }

        [Test]
        public void ByteFunctionResultElementAssignment_IsAccepted()
        {
            // A Byte-declared result stores whole: checking the
            // declared result width must not refuse a write that
            // cannot truncate.
            var (frontend, tree) = ParseTree(@"
                program Test;
                var a: array[0..0] of Byte;
                function F(n: Integer): Byte;
                begin
                    F := 200;
                end;
                begin
                    a[0] := F(0);
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Not.Zero);
                Assert.That(CountOfKind(tree, HlirNodeKind.CheckedConvert), Is.Zero,
                    "a provably byte-fitting value needs no runtime check");
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
            }
        }

        [Test]
        public void BareWideFunctionNameElementAssignment_CompilesWithCheckedConversion()
        {
            // Inside its own body a function's bare name reads its
            // result slot, which is as wide as the declared result
            // type: `a[0] := F` with F declared Integer truncates
            // exactly as a call result does. (Bare in the enclosing
            // body is already an undefined-variable error.)
            var (frontend, tree) = ParseTree(@"
                program Test;
                var a: array[0..0] of Byte;
                function F: Integer;
                begin
                    F := 300;
                    a[0] := F;
                end;
                begin
                    a[0] := 1;
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Not.Zero);
                Assert.That(CountOfKind(tree, HlirNodeKind.CheckedConvert), Is.EqualTo(1),
                    "a may-fit value stores through one checked conversion, never a truncated low byte");
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
            }
        }

        [Test]
        public void WideAliasFunctionResultElementAssignment_CompilesWithCheckedConversion()
        {
            // The declared result type resolves through type
            // aliases, as a variable's declared type does: a result
            // declared through an Integer alias is Integer-wide.
            var (frontend, tree) = ParseTree(@"
                program Test;
                type Num = Integer;
                var a: array[0..0] of Byte;
                function F(n: Integer): Num;
                begin
                    F := 300;
                end;
                begin
                    a[0] := F(0);
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Not.Zero);
                Assert.That(CountOfKind(tree, HlirNodeKind.CheckedConvert), Is.EqualTo(1),
                    "a may-fit value stores through one checked conversion, never a truncated low byte");
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
            }
        }

        [TestCase("type Num = Integer;", "x: Num;")]
        [TestCase("type Num = Integer; type Count = Num;", "x: Count;")]
        public void WideAliasVariableElementAssignment_CompilesWithCheckedConversion(
            string typeDeclarations, string declaration)
        {
            // An alias carries its underlying type's width: x := 300
            // is legal through Num exactly as through Integer, so
            // storing x in a one-byte element would silently keep
            // only its low byte unless the alias resolves first.
            var (frontend, tree) = ParseTree($@"
                program Test;
                {typeDeclarations}
                var a: array[1..10] of Integer;
                var {declaration}
                begin
                    x := 300;
                    a[2] := x;
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Not.Zero);
                Assert.That(CountOfKind(tree, HlirNodeKind.CheckedConvert), Is.EqualTo(1),
                    "a may-fit value stores through one checked conversion, never a truncated low byte");
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
            }
        }

        [Test]
        public void WideAliasParameterElementAssignment_CompilesWithCheckedConversion()
        {
            // A parameter declared through an alias carries the
            // underlying width into the body, exactly as a variable
            // declared through the same alias does.
            var (frontend, tree) = ParseTree(@"
                program Test;
                type Num = Integer;
                var a: array[1..10] of Integer;
                procedure Store(x: Num);
                begin
                    a[2] := x;
                end;
                begin
                    Store(300);
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Not.Zero);
                Assert.That(CountOfKind(tree, HlirNodeKind.CheckedConvert), Is.EqualTo(1),
                    "a may-fit value stores through one checked conversion, never a truncated low byte");
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
            }
        }

        [Test]
        public void ByteAliasVariableElementAssignment_IsAccepted()
        {
            // Resolving the alias must not refuse a write that
            // cannot truncate: a Byte alias stores whole.
            var (frontend, tree) = ParseTree(@"
                program Test;
                type Small = Byte;
                var a: array[1..10] of Integer;
                var x: Small;
                begin
                    a[2] := x;
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Not.Zero);
                Assert.That(CountOfKind(tree, HlirNodeKind.CheckedConvert), Is.Zero,
                    "a provably byte-fitting value needs no runtime check");
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
            }
        }

        [TestCase("type Wide = 0..300;", 1)]
        [TestCase("type Small = 0..255;", 0)]
        public void SubrangeAliasVariableElementAssignment_RespectsDeclaredWidth(
            string typeDeclaration, int expectedChecks)
        {
            // A subrange alias carries its bounds: 0..300 can hold
            // a value the one-byte element would truncate, so its
            // write is checked at runtime. 0..255 cannot leave the
            // interval, so proof eliminates the check. Both compile.
            string declaration = expectedChecks == 0 ? "x: Small;" : "x: Wide;";
            var (frontend, tree) = ParseTree($@"
                program Test;
                {typeDeclaration}
                var a: array[1..10] of Integer;
                var {declaration}
                begin
                    a[2] := x;
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Not.Zero);
                Assert.That(CountOfKind(tree, HlirNodeKind.CheckedConvert),
                    Is.EqualTo(expectedChecks));
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
            }
        }

        [TestCase("x: Byte;")]
        [TestCase("x: 0..255;")]
        [TestCase("x: Char;")]
        [TestCase("x: Boolean;")]
        public void ByteFittingVariableElementAssignment_IsAccepted(string declaration)
        {
            // A source whose declared type cannot leave one byte
            // stores whole: rejecting it would refuse a write that
            // cannot truncate.
            var (frontend, tree) = ParseTree($@"
                program Test;
                var a: array[1..10] of Integer;
                var {declaration}
                begin
                    a[2] := x;
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Not.Zero);
                Assert.That(CountOfKind(tree, HlirNodeKind.CheckedConvert), Is.Zero,
                    "a provably byte-fitting value needs no runtime check");
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
            }
        }

        [Test]
        public void ByteLocalShadowingWideGlobalElementAssignment_IsAccepted()
        {
            // The innermost declaration decides the source width: a
            // Byte local named like a wide global cannot truncate,
            // and the global's width must not refuse its write.
            var (frontend, tree) = ParseTree(@"
                program Test;
                var a: array[1..10] of Integer;
                var x: Integer;
                procedure Store;
                var x: Byte;
                begin
                    a[2] := x;
                end;
                begin
                    Store;
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Not.Zero);
                Assert.That(CountOfKind(tree, HlirNodeKind.CheckedConvert), Is.Zero,
                    "a provably byte-fitting value needs no runtime check");
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
            }
        }

        [TestCase("a[2] := -0;")]
        [TestCase("a[2] := -(-5);")]
        public void ByteFittingUnaryElementAssignment_IsAccepted(string assignment)
        {
            // A unary minus is not by itself too wide: the constant
            // value it produces fits one byte in both spellings.
            var (frontend, tree) = ParseTree($@"
                program Test;
                var a: array[1..10] of Integer;
                begin
                    {assignment}
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Not.Zero);
                Assert.That(CountOfKind(tree, HlirNodeKind.CheckedConvert), Is.Zero,
                    "a provably byte-fitting value needs no runtime check");
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
            }
        }

        [TestCase("a[1] := '12';")]
        [TestCase("a[1] := 'ab';")]
        [TestCase("a[1] := '';")]
        public void MultiCharacterLiteralCharElementAssignment_FailsLoudly(string assignment)
        {
            // A Char element holds one character. A longer literal
            // falling through to ordinary expression lowering would
            // silently store a value derived from its text ('12'
            // becoming the number 12) instead of a character.
            var (frontend, count) = Parse($@"
                program Test;
                var a: array[1..2] of Char;
                begin
                    {assignment}
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(count, Is.Zero);
                Assert.That(frontend.LastParseErrors, Has.Some.Contains("one byte"));
            }
        }

        [Test]
        public void SingleCharacterLiteralCharElementAssignment_IsAccepted()
        {
            var (frontend, count) = Parse(@"
                program Test;
                var a: array[1..2] of Char;
                begin
                    a[1] := 'x';
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(count, Is.Not.Zero);
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
            }
        }

        [Test]
        public void EscapedApostropheCharElementAssignment_StoresQuoteCode()
        {
            // '''' is Pascal's spelling of the apostrophe character:
            // the doubled quote decodes to one character, code 39,
            // rather than reading as a two-character literal.
            var frontend = new PascalFrontend();
            var literals = NodesOfKind(frontend, @"
                program Test;
                var a: array[1..2] of Char;
                begin
                    a[1] := '''';
                end.", HlirNodeKind.LiteralInt);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
                Assert.That(
                    literals.Select(n => frontend.StringPool!.Resolve(n.Payload)),
                    Does.Contain("39"),
                    "the escaped apostrophe stores character code 39");
            }
        }

        [Test]
        public void WholeArrayAssignment_FailsLoudly()
        {
            var (frontend, count) = Parse(@"
                program Test;
                var a: array[1..10] of Integer;
                var b: array[1..10] of Integer;
                begin
                    a := b;
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(count, Is.Zero);
                Assert.That(frontend.LastParseErrors, Has.Some.Contains("whole value"));
            }
        }

        [Test]
        public void IndexCountMismatch_FailsLoudly()
        {
            var (frontend, count) = Parse(@"
                program Test;
                var a: array[1..3, 1..3] of Integer;
                var x: Integer;
                begin
                    x := a[2];
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(count, Is.Zero);
                Assert.That(frontend.LastParseErrors, Has.Some.Contains("2-dimensional"));
            }
        }

        [Test]
        public void DynamicArray_FailsLoudly()
        {
            var (frontend, count) = Parse(@"
                program Test;
                var a: array of Integer;
                begin
                end.");

            // The grammar itself rejects the dynamic form; either way
            // it fails loudly rather than reserving scalar storage.
            using (Assert.EnterMultipleScope())
            {
                Assert.That(count, Is.Zero);
                Assert.That(frontend.LastParseErrors, Is.Not.Empty);
            }
        }

        [Test]
        public void UnsupportedElementType_FailsLoudly()
        {
            var (frontend, count) = Parse(@"
                program Test;
                var a: array[1..10] of Real;
                begin
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(count, Is.Zero);
                Assert.That(frontend.LastParseErrors, Has.Some.Contains("no known element size"));
            }
        }

        [Test]
        public void GlobalArray_AccessibleInsideProcedure()
        {
            var (_, count) = Parse(@"
                program Test;
                var a: array[1..10] of Integer;
                var x: Integer;
                procedure ReadFirst;
                begin
                    x := a[1];
                end;
                begin
                    ReadFirst;
                end.");

            Assert.That(count, Is.GreaterThan(0));
        }

        [Test]
        public void ScalarLocal_ShadowsOuterArray()
        {
            // The procedure's scalar x shadows the global array x:
            // indexing it must not resolve to the outer array's shape.
            var (frontend, count) = Parse(@"
                program Test;
                var x: array[1..10] of Integer;
                var y: Integer;
                procedure P;
                var x: Integer;
                begin
                    y := x[1];
                end;
                begin
                    P;
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(count, Is.Zero);
                Assert.That(frontend.LastParseErrors, Has.Some.Contains("not declared as an array"));
            }
        }

        [Test]
        public void UndefinedIndexVariable_IsReported()
        {
            var (frontend, count) = Parse(@"
                program Test;
                var a: array[1..10] of Integer;
                var x: Integer;
                begin
                    x := a[missing];
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(count, Is.Zero);
                Assert.That(frontend.LastParseErrors, Has.Some.Contains("Undefined variable 'missing'"));
            }
        }

        [Test]
        public void ScalarAliasStartingWithArrayUnderscore_IsNotAnArrayDeclaration()
        {
            // Array_Size is one identifier, not the array keyword:
            // the underscore continues the name, so a variable of
            // that alias type takes scalar lowering.
            var (frontend, count) = Parse(@"
                program Test;
                type Array_Size = Integer;
                var x: Array_Size;
                begin
                    x := 5;
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(count, Is.GreaterThan(0));
                Assert.That(frontend.LastParseErrors, Is.Null);
            }
        }

        [Test]
        public void WideValueAssignedToByteVariable_CompilesWithCheckedConversion()
        {
            // The element write trusts b's declared Byte type as
            // proof the value fits one byte, so the write that
            // could break that proof is checked instead: b := x
            // with x = 300 stores through a checked conversion and
            // fails loudly, rather than leaving 300 in b's wider
            // storage for a[0] := b to truncate silently to 44.
            var (frontend, tree) = ParseTree(@"
                program Test;
                var a: array[0..0] of Byte;
                var x: Integer;
                var b: Byte;
                begin
                    x := 300;
                    b := x;
                    a[0] := b;
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Not.Zero);
                Assert.That(CountOfKind(tree, HlirNodeKind.CheckedConvert), Is.EqualTo(1),
                    "the unchecked write into the Byte variable is the checked one");
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
            }
        }

        [TestCase("b: Byte;", "b := x;", "0", "255")]
        [TestCase("b: 0..100;", "b := x;", "0", "100")]
        [TestCase("b: Boolean;", "b := x;", "0", "1")]
        [TestCase("b: Byte;", "b := b + 1;", "0", "255")]
        public void WideValueAssignedToNarrowVariable_CompilesWithCheckedConversion(
            string declaration, string assignment, string lower, string upper)
        {
            // Every destination interval inside one byte is
            // enforced at the assignment, not just Byte: a subrange
            // or Boolean variable holds only its declared interval,
            // and b + 1 can leave Byte even though b cannot.
            var (frontend, tree) = ParseTree($@"
                program Test;
                var x: Integer;
                var {declaration}
                begin
                    x := 300;
                    {assignment}
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Not.Zero);
                Assert.That(ConversionIntervals(frontend, tree),
                    Is.EqualTo(new[] { (lower, upper) }),
                    "a value that may leave the destination interval stores through a checked conversion to that interval");
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
            }
        }

        [Test]
        public void TooWideConstantAssignedToByteVariable_IsRejected()
        {
            // A constant provably outside the destination interval
            // is a compile-time diagnostic, as at an element write:
            // it can never fit, so there is no runtime value for a
            // checked conversion to decide on.
            var (frontend, tree) = ParseTree(@"
                program Test;
                var b: Byte;
                begin
                    b := 300;
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Zero);
                Assert.That(frontend.LastParseErrors,
                    Has.Some.Contains("outside 0..255"));
            }
        }

        [Test]
        public void ComplementOfAllOnesAssignedToByteVariable_IsAccepted()
        {
            // `not` complements in 16 bits, as the lowering folds
            // it: not 65535 is 0, which fits a Byte. Evaluating the
            // complement unbounded (-65536) rejected a program
            // whose lowered value fits.
            var (frontend, tree) = ParseTree(@"
                program Test;
                var b: Byte;
                begin
                    b := not 65535;
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Not.Zero);
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
            }
        }

        [Test]
        public void ComplementAboveByteRangeAssignedToByteVariable_IsRejected()
        {
            // The 16-bit complement of 65279 is 256: still outside
            // a Byte, so the destination check rejects it.
            var (frontend, tree) = ParseTree(@"
                program Test;
                var b: Byte;
                begin
                    b := not 65279;
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Zero);
                Assert.That(frontend.LastParseErrors,
                    Has.Some.Contains("outside 0..255"));
            }
        }

        [TestCase("b: Byte;", "b := '300';")]
        [TestCase("b: Char;", "b := 'ab';")]
        [TestCase("b: Boolean;", "b := 'x';")]
        public void StringLiteralAssignedToNarrowVariable_IsRejected(
            string declaration, string assignment)
        {
            // A string literal is not a value of a narrow numeric
            // or Boolean type, and a Char holds one character: the
            // literal must not bypass the destination check the
            // way '300' stored into a Byte once did, leaving a wide
            // value in narrow storage for a later element write to
            // truncate silently.
            var (frontend, tree) = ParseTree($@"
                program Test;
                var {declaration}
                begin
                    {assignment}
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Zero);
                Assert.That(frontend.LastParseErrors,
                    Has.Some.Contains("string literal"));
            }
        }

        [Test]
        public void SingleCharacterLiteralAssignedToCharVariable_IsAccepted()
        {
            // The one string-literal shape a narrow destination
            // legitimately holds: a single character in a Char.
            var (frontend, tree) = ParseTree(@"
                program Test;
                var c: Char;
                begin
                    c := 'x';
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Not.Zero);
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
            }
        }

        [Test]
        public void ByteFittingValueAssignedToByteVariable_IsAccepted()
        {
            // A source provably inside the destination interval
            // needs no check at the assignment either: proof
            // eliminates it, exactly as at the element write.
            var (frontend, tree) = ParseTree(@"
                program Test;
                var a: array[0..0] of Byte;
                var b: Byte;
                var c: Byte;
                begin
                    b := 200;
                    c := b;
                    a[0] := c;
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Not.Zero);
                Assert.That(CountOfKind(tree, HlirNodeKind.CheckedConvert), Is.Zero,
                    "a provably byte-fitting value needs no runtime check");
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
            }
        }

        [Test]
        public void WideArgumentToByteParameter_CompilesWithCheckedConversion()
        {
            // A Byte parameter is trusted as byte-fitting inside
            // the body, so the call that could break that trust is
            // checked: Store(x) with x = 300 fails loudly at the
            // argument instead of a[0] := b truncating silently.
            var (frontend, tree) = ParseTree(@"
                program Test;
                var a: array[0..0] of Byte;
                var x: Integer;
                procedure Store(b: Byte);
                begin
                    a[0] := b;
                end;
                begin
                    x := 300;
                    Store(x);
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Not.Zero);
                Assert.That(CountOfKind(tree, HlirNodeKind.CheckedConvert), Is.EqualTo(1),
                    "the argument entering the Byte parameter is the checked one");
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
            }
        }

        [Test]
        public void WideValueAssignedToByteFunctionResult_CompilesWithCheckedConversion()
        {
            // A Byte-declared result is trusted as byte-fitting at
            // the element write, so assigning the result is checked
            // like assigning any Byte variable: F := x with x = 300
            // fails loudly instead of the call result truncating
            // silently to 44 in the element.
            var (frontend, tree) = ParseTree(@"
                program Test;
                var a: array[0..0] of Byte;
                var x: Integer;
                function F(n: Integer): Byte;
                begin
                    F := x;
                end;
                begin
                    x := 300;
                    a[0] := F(0);
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Not.Zero);
                Assert.That(CountOfKind(tree, HlirNodeKind.CheckedConvert), Is.EqualTo(1),
                    "the assignment to the Byte result is the checked one");
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
            }
        }

        [Test]
        public void WideForBoundOnByteVariable_CompilesWithCheckedConversion()
        {
            // The loop writes its control variable too: a Byte
            // control variable bounded by a wide final value could
            // count past 255 into wider storage and truncate at
            // the element, so the bound entering the loop is
            // checked against the declared interval.
            var (frontend, tree) = ParseTree(@"
                program Test;
                var a: array[0..0] of Byte;
                var x: Integer;
                var b: Byte;
                begin
                    x := 300;
                    for b := 1 to x do
                        a[0] := b;
                end.");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.Count, Is.Not.Zero);
                Assert.That(CountOfKind(tree, HlirNodeKind.CheckedConvert), Is.EqualTo(1),
                    "the wide loop bound is the checked one");
                Assert.That(frontend.LastParseErrors, Is.Null.Or.Empty);
            }
        }
    }
}
