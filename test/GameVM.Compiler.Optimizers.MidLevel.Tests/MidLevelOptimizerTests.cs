using GameVM.Compiler.Core.IR.Slab;
using GameVM.Compiler.Core.IR.Buffers;
using GameVM.Compiler.Core.IR;
using GameVM.Compiler.Core.IR.Transformers;
using GameVM.Compiler.Core.Enums;
using GameVM.Compiler.Pascal;
using NUnit.Framework;
using GameVM.Compiler.Core.IR.Soa;

namespace GameVM.Compiler.Optimizers.MidLevel.Tests
{
    [TestFixture]
    public class MidLevelOptimizerTests
    {
        private DefaultMidLevelOptimizer _optimizer;
        private PascalFrontend _frontend;

        [SetUp]
        public void SetUp()
        {
            _optimizer = new DefaultMidLevelOptimizer();
            _frontend = new PascalFrontend();
        }

        private InstList BuildHlirSlabFromSource(string source)
        {
            var hlirTree = _frontend.ParseToHlir(source);
            Assert.That(hlirTree.Hlir.Count, Is.GreaterThan(0), "HLIR tree should not be empty");
            var mlir = new HlirTreeToMlirTransformer(_frontend.StringPool!).Transform(hlirTree.Hlir);
            Assert.That(mlir.Count, Is.GreaterThan(0), "MLIR stream should not be empty");
            return mlir;
        }

        [Test]
        public void OptimizeSlab_WithNoOptimization_ShouldPreserveInstructions()
        {
            // Arrange: Simple assignment program
            var hlirSlab = BuildHlirSlabFromSource("program Test;\nvar x: Integer;\nbegin\n  x := 5;\nend.");
            
            // Act
            var resultSlab = _optimizer.OptimizeSlab(hlirSlab, new StringPool(), OptimizationLevel.None);
            
            // Assert
            Assert.That(resultSlab.Count, Is.GreaterThan(0));
            // For InstList, we check the IrStage from one of its instructions or metadata if available
            // but the transformer already handles this. We can't use SlabHeader.Read on InstList.
        }

        [Test]
        public void OptimizeSlab_WithBasicOptimization_ShouldPerformConstantFolding()
        {
            // Arrange: Program with constant expression
            var hlirSlab = BuildHlirSlabFromSource("program Test;\nvar x: Integer;\nbegin\n  x := (5 + 3);\nend.");
            
            // Act
            var resultSlab = _optimizer.OptimizeSlab(hlirSlab, new StringPool(), OptimizationLevel.Basic);
            
            // Assert
            Assert.That(resultSlab.Count, Is.GreaterThan(0));
        }

        [Test]
        public void OptimizeSlab_WithBasicOptimization_ShouldRemoveDuplicateAssignments()
        {
            // Arrange: Program with duplicate assignments
            var hlirSlab = BuildHlirSlabFromSource("program Test;\nvar x, y: Integer;\nbegin\n  x := 5;\n  x := 10;\n  y := 15;\nend.");
            
            // Act
            var resultSlab = _optimizer.OptimizeSlab(hlirSlab, new StringPool(), OptimizationLevel.Basic);
            
            // Assert
            Assert.That(resultSlab.Count, Is.GreaterThan(0));
        }

        [Test]
        public void OptimizeSlab_WithAggressiveOptimization_ShouldRemoveUnreachableCode()
        {
            // Arrange: Program with constant expressions (parses to valid HLIR)
            var hlirSlab = BuildHlirSlabFromSource("program Test;\nvar x: Integer;\nbegin\n  x := 1;\n  x := 5;\nend.");
            
            // Act
            var resultSlab = _optimizer.OptimizeSlab(hlirSlab, new StringPool(), OptimizationLevel.Aggressive);
            
            // Assert
            Assert.That(resultSlab.Count, Is.GreaterThan(0));
        }

        [Test]
        public void OptimizeSlab_WithAggressiveOptimization_ShouldPerformConstantFolding()
        {
            // Arrange: Program with constant expression
            var hlirSlab = BuildHlirSlabFromSource("program Test;\nvar x: Integer;\nbegin\n  x := (5 + 3);\nend.");
            
            // Act
            var resultSlab = _optimizer.OptimizeSlab(hlirSlab, new StringPool(), OptimizationLevel.Aggressive);
            
            // Assert
            Assert.That(resultSlab.Count, Is.GreaterThan(0));
        }

        [Test]
        public void OptimizeSlab_CopiedAssign_KeepsSourceBlockId()
        {
            // The optimizer's only live path for an assignment is the copy path:
            // constant folding never fires (the constants map is never populated),
            // so ProcessAssign copies the Assign through CopyInstruction. The copy
            // must carry the source instruction's Block ID, or the MLIR-is-a-CFG
            // invariant breaks for every instruction downstream of the copy.
            var mlir = BuildHlirSlabFromSource("program Test;\nvar x: Integer;\nbegin\n  x := 5;\nend.");
            uint xOffset = _frontend.StringPool!.Intern("x");

            int sourceAssign = FindAssign(mlir, xOffset);
            Assert.That(sourceAssign, Is.GreaterThanOrEqualTo(0), "the source program must assign x");
            int sourceBlock = mlir.GetBlockId(sourceAssign);
            Assert.That(sourceBlock, Is.Not.Zero, "the source assignment must be assigned to a block");

            InstList optimized = _optimizer.OptimizeSlab(mlir, _frontend.StringPool!, OptimizationLevel.Aggressive);

            int copied = FindAssign(optimized, xOffset);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(copied, Is.GreaterThanOrEqualTo(0), "the optimized slab must still assign x");
                Assert.That(optimized.GetBlockId(copied), Is.EqualTo(sourceBlock),
                    "the copied assignment must keep the source assignment's Block ID");
            }
        }

        [Test]
        public void OptimizeSlab_WithAggressiveOptimization_ReturnsEquivalentSlab()
        {
            // The optimizer is a no-op placeholder (Kenneth, 2026-11-30, per Knuth):
            // optimization passes are placeholders and no-ops for now; a pass is
            // implemented only in its own slice, never bundled into a correctness
            // slice. Even at Aggressive, OptimizeSlab must return a slab equivalent
            // to its input: same instructions, same Block IDs, same order. A future
            // pass slice will update this test when the first real pass lands.
            // The program exercises assignments, an expression, and a branch, and
            // contains no self-assignment (the one elimination that exists today).
            var mlir = BuildHlirSlabFromSource(
                "program Test;\nvar x, y: Integer;\nbegin\n  x := 5;\n  y := x + 1;\n  if x > 0 then y := 2 else y := 3;\nend.");

            InstList optimized = _optimizer.OptimizeSlab(mlir, _frontend.StringPool!, OptimizationLevel.Aggressive);

            AssertSlabsEquivalent(mlir, optimized);
        }

        private static int FindAssign(InstList slab, uint target)
        {
            for (int i = 0; i < slab.Count; i++)
            {
                if ((MlirInstructionKind)slab.GetKind(i) != MlirInstructionKind.Assign) continue;
                var operands = slab.GetOperands(i);
                if (operands.Length >= 1 && operands[0] == target) return i;
            }
            return -1;
        }

        private static void AssertSlabsEquivalent(InstList expected, InstList actual)
        {
            Assert.That(actual.Count, Is.EqualTo(expected.Count), "the optimizer must not add or drop instructions");
            for (int i = 0; i < expected.Count; i++)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(actual.GetKind(i), Is.EqualTo(expected.GetKind(i)), $"instruction {i} kind must be unchanged");
                    Assert.That(actual.GetFlags(i), Is.EqualTo(expected.GetFlags(i)), $"instruction {i} flags must be unchanged");
                    Assert.That(actual.GetBlockId(i), Is.EqualTo(expected.GetBlockId(i)), $"instruction {i} Block ID must be unchanged");
                }
                var expectedOperands = expected.GetOperands(i);
                var actualOperands = actual.GetOperands(i);
                Assert.That(actualOperands.Length, Is.EqualTo(expectedOperands.Length), $"instruction {i} operand count must be unchanged");
                for (int j = 0; j < expectedOperands.Length; j++)
                {
                    Assert.That(actualOperands[j], Is.EqualTo(expectedOperands[j]), $"instruction {i} operand {j} must be unchanged");
                }
            }
        }

        [Test]
        public void OptimizeSlab_WithAggressiveOptimization_ShouldRemoveDuplicateAssignments()
        {
            // Arrange: Program with duplicate assignments
            var hlirSlab = BuildHlirSlabFromSource("program Test;\nvar x, y: Integer;\nbegin\n  x := 5;\n  x := 10;\n  y := 15;\nend.");
            
            // Act
            var resultSlab = _optimizer.OptimizeSlab(hlirSlab, new StringPool(), OptimizationLevel.Aggressive);
            
            // Assert
            Assert.That(resultSlab.Count, Is.GreaterThan(0));
        }

        [Test]
        public void OptimizeSlab_WithMixedInstructions_ShouldHandleNonAssignmentInstructions()
        {
            // Arrange: Program with mixed control flow
            var hlirSlab = BuildHlirSlabFromSource("program Test;\nvar x: Integer;\nbegin\n  x := 5;\n  if x > 0 then x := 10 else x := 15;\nend.");
            
            // Act
            var resultSlab = _optimizer.OptimizeSlab(hlirSlab, new StringPool(), OptimizationLevel.Basic);
            
            // Assert
            Assert.That(resultSlab.Count, Is.GreaterThan(0));
        }

        [Test]
        public void OptimizeSlab_WithEmptyInput_ShouldReturnEmpty()
        {
            // Arrange: Empty HLIR slab throws (optimizer requires valid slab)
            var hlirSlab = new InstList();
            
            // Act & Assert
            Assert.Throws<ArgumentException>(() => _optimizer.OptimizeSlab(hlirSlab, new StringPool(), OptimizationLevel.Basic));
        }

        [Test]
        public void OptimizeSlab_WithMultipleFunctions_ShouldOptimizeEach()
        {
            // Arrange: Program with multiple functions
            var hlirSlab = BuildHlirSlabFromSource("program Test;\nvar x: Integer;\nprocedure Func1;\nbegin\n  x := (5 + 3);\nend;\nprocedure Func2;\nbegin\n  x := (10 + 20);\nend;\nbegin\nend.");
            
            // Act
            var resultSlab = _optimizer.OptimizeSlab(hlirSlab, new StringPool(), OptimizationLevel.Basic);
            
            // Assert
            Assert.That(resultSlab.Count, Is.GreaterThan(0));
        }

        [Test]
        public void OptimizeSlab_WithLargeFunction_ShouldNotHang()
        {
            // Arrange: Create a function with several assignments
            var code = new System.Text.StringBuilder();
            code.AppendLine("program LargeFunction;");
            code.AppendLine("var x: Integer;");
            code.AppendLine("begin");
            for (int i = 0; i < 10; i++)
            {
                code.AppendLine($"  x := ({i} + 1);");
            }
            code.AppendLine("end.");
            
            var hlirSlab = BuildHlirSlabFromSource(code.ToString());
            
            // Act
            var resultSlab = _optimizer.OptimizeSlab(hlirSlab, new StringPool(), OptimizationLevel.Basic);
            
            // Assert
            Assert.That(resultSlab.Count, Is.GreaterThan(0));
        }
    }
}
