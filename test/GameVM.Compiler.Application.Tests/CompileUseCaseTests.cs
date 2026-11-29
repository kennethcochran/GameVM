using System;
using NUnit.Framework;
using GameVM.Compiler.Application;
using GameVM.Compiler.Application.Services;
using GameVM.Compiler.Core.Enums;
using GameVM.Compiler.Core.Exceptions;
using GameVM.Compiler.Core.IR;
using GameVM.Compiler.Core.IR.Interfaces;
using GameVM.Compiler.Core.Interfaces;
using GameVM.Compiler.Core.IR.Hlir;
using GameVM.Compiler.Core.IR.Buffers;
using GameVM.Compiler.Core.IR.Slab;
using GameVM.Compiler.Core.IR.Soa;

namespace UnitTests.Application
{
    [TestFixture]
    public class CompileUseCaseTests
    {
        // Successor lists shared by the Cfg shape assertions (CA1861: a
        // fresh array literal per assertion allocates on every run).
        private static readonly int[] HeaderSuccessors = { 1, 2 };
        private static readonly int[] BodySuccessors = { 0 };

        private CompileUseCase _compileUseCase = null!;

        [SetUp]
        public void Setup()
        {
            _compileUseCase = new CompileUseCase(
                new MockFrontend(),
                new MockMidLevelOptimizer(),
                new MockLowLevelOptimizer(),
                new MockMlirToLlir(),
                new MockCodeGenerator(),
                new MockCapabilityProvider(),
                new MockCapabilityValidator());
        }

        [Test]
        public void Compile_ValidPascalProgram_ReturnsSuccess()
        {
            var result = _compileUseCase.Execute("program test;\nvar x: Integer;\nbegin\n  x := 1;\nend.", ".pas", new CompilationOptions { Target = Architecture.Atari2600 });

            Assert.That(result.Success, Is.True);
            Assert.That(string.IsNullOrEmpty(result.ErrorMessage));
        }

        [Test]
        public void Compile_InvalidPascalProgram_ReturnsError()
        {
            var invalidFrontend = new MockFrontend(isInvalid: true);
            var useCase = new CompileUseCase(
                invalidFrontend,
                new MockMidLevelOptimizer(),
                new MockLowLevelOptimizer(),
                new MockMlirToLlir(),
                new MockCodeGenerator(),
                new MockCapabilityProvider(),
                new MockCapabilityValidator());
            var result = useCase.Execute("program invalid;\nbegin", ".pas", new CompilationOptions { Target = Architecture.Atari2600 });

            Assert.That(result.Success, Is.False);
            Assert.That(result.ErrorMessage, Is.Not.Null);
        }

        private class MockFrontend : ILanguageFrontend
        {
            private readonly bool _isInvalid;

            public MockFrontend(bool isInvalid = false) => _isInvalid = isInvalid;

            public ParseResult ParseToHlir(string sourceCode)
            {
                if (_isInvalid) return new ParseResult(HlirTree.Empty, new SymbolTable());
                var builder = new HlirBuilder();
                builder.Add((byte)HlirNodeKind.Nop);
                return new ParseResult(builder.Build(), new SymbolTable());
            }
            public IReadOnlyList<string>? LastParseErrors => null;
            public StringPool? StringPool => new();
            public IReadOnlyList<SemanticError>? SemanticErrors => null;
        }

        private class MockMidLevelOptimizer : IMidLevelOptimizer
        {
            public InstList OptimizeSlab(InstList hlirSlab, StringPool stringPool, OptimizationLevel optimizationLevel)
            {
                return new InstList(
                    new byte[] { 0x80 },
                    new ushort[] { 0x0000 },
                    new ushort[] { 0x0000 },
                    new uint[] { 0x00000000 },
                    new uint[] { },
                    new uint[] { 0x00000000 },
                    new int[] { 0 },
                    1, 0);
            }
        }

        private class MockLowLevelOptimizer : ILowLevelOptimizer
        {
            public InstList OptimizeSlab(InstList llirSlab, StringPool stringPool, OptimizationLevel optimizationLevel)
            {
                return new InstList(
                    new byte[] { 0x47, 0x49, 0x4D, 0x4C, 1, 3, 0, 0 },
                    new ushort[] { 0x0000 },
                    new ushort[] { 0x0000 },
                    new uint[] { 0x00000000, 0x00000000, 0x00000000, 0x00000000 },
                    new uint[] { },
                    new uint[] { 0x00000000 },
                    new int[] { 0 },
                    1, 0);
            }
        }

        private class MockMlirToLlir : IIRSlabTransformer
        {
            public InstList TransformSlab(InstList inputSlab, StringPool stringPool)
            {
                return new InstList(
                    new byte[] { 0x47, 0x49, 0x4D, 0x4C, 1, 3, 0, 0 },
                    new ushort[] { 0x0000 },
                    new ushort[] { 0x0000 },
                    new uint[] { 0x00000000, 0x00000000, 0x00000000, 0x00000000 },
                    new uint[] { },
                    new uint[] { 0x00000000 },
                    new int[] { 0 },
                    1, 0);
            }
        }

        private class MockCodeGenerator : ICodeGenerator
        {
            public byte[] GenerateFromSlab(InstList llirSlab, StringPool stringPool, CodeGenOptions options)
            {
                return new byte[] { 1, 2, 3 };
            }
        }

        private class MockCapabilityProvider : ICapabilityProvider
        {
            public CapabilityProfile GetCapabilityProfile() => new() { BaseLevel = CapabilityLevel.L3 };
            public IEnumerable<string> GetSupportedExtensions() => new List<string>();
        }

        private class MockCapabilityValidator : ICapabilityValidatorService
        {
            public IEnumerable<string> Validate(uint[] hlirSlab, CapabilityLevel profile, List<string> systemExtensions) => new List<string>();
        }

        [Test]
        public void Compile_NullSource_ThrowsArgumentNullException()
        {
            Assert.Throws<ArgumentNullException>(() =>
                _compileUseCase.Execute(null!, ".pas", new CompilationOptions { Target = Architecture.Atari2600 }));
        }

        [Test]
        public void Compile_EmptyHlir_ReturnsFailure()
        {
            var invalidFrontend = new MockFrontend(isInvalid: true);
            var useCase = new CompileUseCase(
                invalidFrontend,
                new MockMidLevelOptimizer(),
                new MockLowLevelOptimizer(),
                new MockMlirToLlir(),
                new MockCodeGenerator(),
                new MockCapabilityProvider(),
                new MockCapabilityValidator());

            var result = useCase.Execute("program test; begin end.", ".pas",
                new CompilationOptions { Target = Architecture.Atari2600 });

            Assert.That(result.Success, Is.False);
        }

        [Test]
        public void Compile_NullStringPool_ReturnsFailure()
        {
            var nullPoolFrontend = new MockFrontendNullPool();
            var useCase = new CompileUseCase(
                nullPoolFrontend,
                new MockMidLevelOptimizer(),
                new MockLowLevelOptimizer(),
                new MockMlirToLlir(),
                new MockCodeGenerator(),
                new MockCapabilityProvider(),
                new MockCapabilityValidator());

            var result = useCase.Execute("program test; begin end.", ".pas",
                new CompilationOptions { Target = Architecture.Atari2600 });

            Assert.That(result.Success, Is.False);
            Assert.That(result.ErrorMessage, Does.Contain("String pool"));
        }

        private class MockFrontendNullPool : ILanguageFrontend
        {
            public ParseResult ParseToHlir(string sourceCode)
            {
                var builder = new HlirBuilder();
                builder.Add((byte)HlirNodeKind.Nop);
                return new ParseResult(builder.Build(), new SymbolTable());
            }
            public IReadOnlyList<string>? LastParseErrors => null;
            public StringPool? StringPool => null;
            public IReadOnlyList<SemanticError>? SemanticErrors => null;
        }

        [Test]
        public void Execute_WhileLoop_ResultCarriesCfgWithLoopEdges()
        {
            // Every compilation constructs a real CFG from its MLIR and
            // exposes it on the result: a while loop has three blocks
            // (header, body, exit) with the header falling through to the
            // body and branching to the exit, and the body branching back
            // to the header. Removing the CFG construction must fail this
            // test — the table is the observable proof the wiring ran.
            var useCase = new CompileUseCase(
                new MockFrontendWhileLoop(),
                new MockMidLevelOptimizer(),
                new MockLowLevelOptimizer(),
                new MockMlirToLlir(),
                new MockCodeGenerator(),
                new MockCapabilityProvider(),
                new MockCapabilityValidator());

            var result = useCase.Execute("program test; begin end.", ".pas",
                new CompilationOptions { Target = Architecture.Atari2600 });

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Success, Is.True, result.ErrorMessage);
                Assert.That(result.Cfg, Is.Not.Null, "a successful compilation carries its CFG");
            }
            CfgTable cfg = result.Cfg!.Value;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(cfg.BlockCount, Is.EqualTo(3), "the loop has three blocks: header, body, exit");
                Assert.That(cfg.GetBlockOffset(0), Is.Zero, "header starts at instruction 0");
                Assert.That(cfg.GetBlockOffset(1), Is.EqualTo(4), "body starts at instruction 4");
                Assert.That(cfg.GetBlockOffset(2), Is.EqualTo(6), "exit starts at instruction 6");
                Assert.That(cfg.GetSuccessors(0), Is.EquivalentTo(HeaderSuccessors),
                    "the header falls through to the body and branches to the exit");
                Assert.That(cfg.GetSuccessors(1), Is.EquivalentTo(BodySuccessors),
                    "the body branches back to the header");
                Assert.That(cfg.GetSuccessors(2), Is.Empty, "the exit block has no outgoing edges");
            }
        }

        [Test]
        public void ConstructCfg_WhileLoop_ReturnsTableWithLoopEdges()
        {
            CfgTable table = CompileUseCase.ConstructCfg(BuildMlirWhileLoop());

            using (Assert.EnterMultipleScope())
            {
                Assert.That(table.BlockCount, Is.EqualTo(3), "the loop has three blocks: header, body, exit");
                Assert.That(table.GetBlockOffset(0), Is.Zero, "header starts at instruction 0");
                Assert.That(table.GetBlockOffset(1), Is.EqualTo(4), "body starts at instruction 4");
                Assert.That(table.GetBlockOffset(2), Is.EqualTo(6), "exit starts at instruction 6");
                Assert.That(table.GetSuccessors(0), Is.EquivalentTo(HeaderSuccessors),
                    "the header falls through to the body and branches to the exit");
                Assert.That(table.GetSuccessors(1), Is.EquivalentTo(BodySuccessors),
                    "the body branches back to the header");
                Assert.That(table.GetSuccessors(2), Is.Empty, "the exit block has no outgoing edges");
            }
        }

        [Test]
        public void ConstructCfg_BranchWithoutOperand_ThrowsGameVmException()
        {
            var builder = new InstListBuilder();
            builder.Add((byte)MlirInstructionKind.Label, InstructionFlag.None, 1, 11u);
            builder.Add((byte)MlirInstructionKind.Branch, InstructionFlag.Terminator, 1);
            InstList mlir = builder.Build();

            var ex = Assert.Throws<GameVmException>(() => CompileUseCase.ConstructCfg(mlir));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ex!.ErrorCode, Is.EqualTo(ErrorCode.UnhandledInstruction));
                Assert.That(ex.Message, Does.Contain("no target operand"));
                Assert.That(ex.Context["SlabIndex"], Is.EqualTo(1));
            }
        }

        [Test]
        public void ConstructCfg_BranchToMissingBlock_ThrowsGameVmException()
        {
            var builder = new InstListBuilder();
            builder.Add((byte)MlirInstructionKind.Label, InstructionFlag.None, 1, 11u);
            builder.Add((byte)MlirInstructionKind.Branch, InstructionFlag.Terminator, 1, 9u);
            InstList mlir = builder.Build();

            var ex = Assert.Throws<GameVmException>(() => CompileUseCase.ConstructCfg(mlir));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ex!.ErrorCode, Is.EqualTo(ErrorCode.UnhandledInstruction));
                Assert.That(ex.Message, Does.Contain("block 9"));
                Assert.That(ex.Context["SlabIndex"], Is.EqualTo(1));
            }
        }

        // The while-loop MLIR shape (same as the transformer's own While
        // test): Label, Cmp, Transition, Branch, Assign, Branch, Label.
        // The header branch targets the exit block (Block ID 3); the body
        // branch targets the header block (Block ID 1).
        private static InstList BuildMlirWhileLoop()
        {
            var builder = new InstListBuilder();
            builder.Add((byte)MlirInstructionKind.Label, InstructionFlag.None, 1, 11u);
            builder.Add((byte)LlirInstructionKind.Cmp, InstructionFlag.None, 1, 0x80u, 0u);
            builder.Add((byte)LlirInstructionKind.Transition, InstructionFlag.None, 1);
            builder.Add((byte)MlirInstructionKind.Branch, InstructionFlag.Terminator, 1, 3u);
            builder.Add((byte)MlirInstructionKind.Assign, InstructionFlag.None, 2, 0x80u, 0u);
            builder.Add((byte)MlirInstructionKind.Branch, InstructionFlag.Terminator, 2, 1u);
            builder.Add((byte)MlirInstructionKind.Label, InstructionFlag.None, 3, 22u);
            return builder.Build();
        }

        private class MockFrontendWhileLoop : ILanguageFrontend
        {
            // One pool for the tree and the frontend: the identifier
            // offsets in the tree must resolve in the pool the
            // transformer reads.
            private readonly StringPool _pool = new();

            public ParseResult ParseToHlir(string sourceCode)
            {
                var builder = new HlirBuilder();
                uint xOffset = _pool.Intern("x");

                // Body of while: x := 0
                int identBody = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
                int litBody = builder.Add((byte)HlirNodeKind.LiteralInt, 0, (uint)0, HlirPayloadKind.Immediate);
                int assign = builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, identBody, litBody);

                // Condition: x <> 0
                int identCond = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
                int litCond = builder.Add((byte)HlirNodeKind.LiteralInt, 0, (uint)0, HlirPayloadKind.Immediate);
                int binOpNe = builder.Add((byte)HlirNodeKind.BinaryOp, 0, (uint)'!', HlirPayloadKind.Immediate, identCond, litCond);

                // While node: 2 children — condition + body
                builder.Add((byte)HlirNodeKind.While, 0, 0, HlirPayloadKind.None, binOpNe, assign);

                return new ParseResult(builder.Build(), new SymbolTable());
            }
            public IReadOnlyList<string>? LastParseErrors => null;
            public StringPool? StringPool => _pool;
            public IReadOnlyList<SemanticError>? SemanticErrors => null;
        }
    }
}