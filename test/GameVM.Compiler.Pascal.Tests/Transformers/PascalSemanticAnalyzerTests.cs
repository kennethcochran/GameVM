using System;
using System.Linq;
using Antlr4.Runtime;
using GameVM.Compiler.Core.IR.Buffers;
using GameVM.Compiler.Pascal.ANTLR;
using GameVM.Compiler.Pascal.Semantics;
using GameVM.Compiler.Pascal.Transformers;

namespace GameVM.Compiler.Pascal.Tests.Transformers;

/// <summary>
/// Seam tests for the dedicated semantic-analysis pass. The AST is produced by the
/// real visitor (source -> parse tree -> AstTree) so the per-node source-position
/// side table is populated, then analyzed by PascalSemanticAnalyzer alone.
/// </summary>
[TestFixture]
public class PascalSemanticAnalyzerTests
{
    private static (PascalToAstVisitor Visitor, GameVM.Compiler.Pascal.Ast.AstTree Tree) Build(string code)
    {
        var inputStream = new AntlrInputStream(code);
        var lexer = new PascalLexer(inputStream);
        var tokenStream = new CommonTokenStream(lexer);
        var parser = new PascalParser(tokenStream);
        var context = parser.program();

        var visitor = new PascalToAstVisitor(new StringPool());
        visitor.Visit(context);
        return (visitor, visitor.BuildTree());
    }

    private static GameVM.Compiler.Core.Interfaces.SemanticError[] Analyze(string code)
    {
        var (visitor, tree) = Build(code);
        var analyzer = new PascalSemanticAnalyzer(visitor.StringPool);
        return analyzer.Analyze(tree, visitor.Positions!).ToArray();
    }

    [Test]
    public void Analyze_ValidProgram_NoErrors()
    {
        var errors = Analyze("program Test;\nvar x: Integer;\nbegin\n  x := 5;\nend.");
        Assert.That(errors, Is.Empty);
    }

    [Test]
    public void Analyze_UndefinedAssignmentTarget_ReportsError()
    {
        var errors = Analyze("program Test;\nvar x: Integer;\nbegin\n  y := 5;\nend.");
        Assert.That(errors, Has.Length.EqualTo(1));
        Assert.That(errors[0].Message, Does.Contain("Undefined variable 'y'"));
        Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0001"));
    }

    [Test]
    public void Analyze_UndefinedVariableInRhsExpression_ReportsError()
    {
        var errors = Analyze("program Test;\nvar x: Integer;\nbegin\n  x := y + 1;\nend.");
        Assert.That(errors, Has.Length.EqualTo(1));
        Assert.That(errors[0].Message, Does.Contain("Undefined variable 'y'"));
        Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0001"));
    }

    [Test]
    public void Analyze_StringToIntegerMismatch_ReportsError()
    {
        var errors = Analyze("program Test;\nvar x: Integer;\nbegin\n  x := 'hello';\nend.");
        Assert.That(errors, Has.Length.EqualTo(1));
        Assert.That(errors[0].Message, Does.Contain("Type mismatch: cannot assign 'hello' to Integer variable 'x'"));
        Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0002"));
    }

    [Test]
    public void TypeMismatchMessageNamesBooleanValueCorrectly()
    {
        // A boolean literal assigned to an Integer must be reported by its
        // value ('true' / 'false'), not by whatever its payload resolves to.
        // The payload is the boolean value itself (1 / 0), not a string-pool
        // offset, so the message must map the value back to its name. Today
        // no error is reported at all: the literal is dropped to a Nop by
        // the visitor, so it never reaches the analyzer as a LiteralBool.
        var trueErrors = Analyze("program Test;\nvar x: Integer;\nbegin\n  x := true;\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(trueErrors, Has.Length.EqualTo(1));
            Assert.That(trueErrors[0].Message, Does.Contain("Type mismatch: cannot assign 'true' to Integer variable 'x'"));
            Assert.That(trueErrors[0].ErrorCode, Is.EqualTo("PAS0002"));
        }

        var falseErrors = Analyze("program Test;\nvar x: Integer;\nbegin\n  x := false;\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(falseErrors, Has.Length.EqualTo(1));
            Assert.That(falseErrors[0].Message, Does.Contain("Type mismatch: cannot assign 'false' to Integer variable 'x'"));
            Assert.That(falseErrors[0].ErrorCode, Is.EqualTo("PAS0002"));
        }
    }

    [Test]
    public void Analyze_MultipleErrors_AllReportedInOnePass()
    {
        var errors = Analyze("program Test;\nvar x: Integer;\nbegin\n  y := 'a';\n  z := 3;\nend.");
        Assert.That(errors, Has.Length.EqualTo(2));
        Assert.That(errors, Has.Some.Matches<GameVM.Compiler.Core.Interfaces.SemanticError>(e => e.Message.Contains("Undefined variable 'y'") && e.ErrorCode == "PAS0001"));
        Assert.That(errors, Has.Some.Matches<GameVM.Compiler.Core.Interfaces.SemanticError>(e => e.Message.Contains("Undefined variable 'z'") && e.ErrorCode == "PAS0001"));
    }

    [Test]
    public void Analyze_StringToIntegerMismatch_ReportsLineAndColumn()
    {
        var (visitor, _) = Build("program Test;\nvar x: Integer;\nbegin\n  x := 'hello';\nend.");
        var analyzer = new PascalSemanticAnalyzer(visitor.StringPool);
        var errors = analyzer.Analyze(visitor.BuildTree(), visitor.Positions!).ToArray();

        Assert.That(errors, Has.Length.EqualTo(1));
        Assert.That(errors[0].Line, Is.GreaterThan(0), "Line must be nonzero");
        Assert.That(errors[0].Column, Is.GreaterThan(0), "Column must be nonzero");
    }

    [Test]
    public void Analyze_DeclaredVariableInRhs_NoError()
    {
        var errors = Analyze("program Test;\nvar x: Integer; var y: Integer;\nbegin\n  x := y;\nend.");
        Assert.That(errors, Is.Empty);
    }

    [Test]
    public void Analyze_UndefinedAssignmentTargetInsideRepeatBody_ReportsError()
    {
        var errors = Analyze("program Test;\nvar x: Integer;\nbegin\n  repeat\n    y := 5;\n  until x = 5;\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].Message, Does.Contain("Undefined variable 'y'"));
            Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0001"));
        }
    }

    [Test]
    public void Analyze_UndefinedVariableInRepeatCondition_ReportsError()
    {
        var errors = Analyze("program Test;\nvar x: Integer;\nbegin\n  repeat\n    x := x + 1;\n  until y = 5;\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].Message, Does.Contain("Undefined variable 'y'"));
            Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0001"));
        }
    }

    [Test]
    public void Analyze_ValidRepeatLoop_NoErrors()
    {
        var errors = Analyze("program Test;\nvar x: Integer;\nbegin\n  repeat\n    x := x + 1;\n  until x = 5;\nend.");
        Assert.That(errors, Is.Empty);
    }

    [Test]
    public void Analyze_AssignedStringToNonIntegerType_NoError()
    {
        // Scope guard: only Integer targets are checked; a string variable accepts a string.
        var errors = Analyze("program Test;\nvar s: string;\nbegin\n  s := 'hello';\nend.");
        Assert.That(errors, Is.Empty);
    }

    [Test]
    public void Analyze_VariableDeclaredWithNamedType_ResolvesToUnderlyingType()
    {
        // TScore is an alias for Integer, so the string-to-Integer check
        // must apply to s exactly as it does to a plain Integer variable.
        // Today the type section is never visited, the analyzer records
        // the unresolved name 'tscore', and the check silently never fires.
        var errors = Analyze("program Test;\ntype TScore = Integer;\nvar s: TScore;\nbegin\n  s := 'hello';\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].Message, Does.Contain("Type mismatch: cannot assign 'hello' to Integer variable 's'"));
            Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0002"));
        }
    }

    [Test]
    public void FunctionNameAssignmentInsideFunctionIsNotUndefinedVariable()
    {
        var errors = Analyze("program Test;\nfunction Seven: Integer;\nbegin\n  Seven := 42;\nend;\nbegin\nend.");

        // Control: the body must actually be traversed. An undeclared name
        // in the same position is still an undefined variable — without
        // this half, the assertion above passes vacuously while function
        // declarations are dropped before analysis.
        var control = Analyze("program Test;\nfunction Seven: Integer;\nbegin\n  Eight := 42;\nend;\nbegin\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Is.Empty,
                "assigning to the function's own name inside its body sets its return value — the name is in scope there, not an undefined variable");
            Assert.That(control, Has.Length.EqualTo(1));
            Assert.That(control[0].Message, Does.Contain("Undefined variable 'Eight'"));
            Assert.That(control[0].ErrorCode, Is.EqualTo("PAS0001"));
        }
    }

    [Test]
    public void Analyze_NamedTypeAliasChain_ResolvesToUnderlyingType()
    {
        // Resolution is transitive: B names A, A names Integer.
        var errors = Analyze("program Test;\ntype A = Integer; B = A;\nvar x: B;\nbegin\n  x := true;\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].Message, Does.Contain("Type mismatch: cannot assign 'true' to Integer variable 'x'"));
            Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0002"));
        }
    }

    [Test]
    public void ProcedureNameAssignmentInsideProcedureIsUndefinedVariable()
    {
        // A procedure has no return value, so its name is not assignable
        // inside its own body — only a function's name is. (CodeRabbit
        // review on PR #78: the result-variable registration made procedure
        // names assignable too.)
        var errors = Analyze("program Test;\nprocedure Bump;\nbegin\n  Bump := 42;\nend;\nbegin\nend.");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].Message, Does.Contain("Undefined variable 'Bump'"));
            Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0001"));
        }
    }

    [Test]
    public void Analyze_SubrangeNamedType_ResolvesToIntegerForTypeCheck()
    {
        // A subrange of integer literals is an integer type: the check applies.
        var errors = Analyze("program Test;\ntype TDigit = 0..9;\nvar d: TDigit;\nbegin\n  d := 'x';\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].Message, Does.Contain("Type mismatch: cannot assign 'x' to Integer variable 'd'"));
            Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0002"));
        }
    }

    [Test]
    public void Analyze_NamedTypeVariableAssignedIntegerLiteral_NoErrors()
    {
        // Guard: resolving the named type must not reject valid use.
        var errors = Analyze("program Test;\ntype TScore = Integer;\nvar s: TScore;\nbegin\n  s := 42;\nend.");
        Assert.That(errors, Is.Empty);
    }

    [Test]
    public void Analyze_TypeSectionPresent_PlainIntegerTypeCheckUnchanged()
    {
        // Guard: the presence of a type section leaves the existing
        // plain-Integer check exactly as it was.
        var errors = Analyze("program Test;\ntype TScore = Integer;\nvar s: TScore; x: Integer;\nbegin\n  x := 'hello';\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].Message, Does.Contain("Type mismatch: cannot assign 'hello' to Integer variable 'x'"));
            Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0002"));
        }
    }

    [Test]
    public void Analyze_VariableDeclaredWithUndeclaredType_ReportsUndefinedType()
    {
        // A type name that is neither built in nor declared in a type
        // section is a loud diagnostic, not a silently accepted
        // declaration: today the analyzer records the unresolved name
        // and no check ever fires, so the program compiles clean.
        var errors = Analyze("program Test;\nvar s: TMissing;\nbegin\n  s := 42;\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].Message, Does.Contain("Undefined type 'tmissing'").IgnoreCase);
            Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0004"));
        }
    }

    [Test]
    public void Analyze_AliasToUndeclaredType_ReportsUndefinedType()
    {
        // Resolution is transitive, so an alias chain that ends at an
        // undeclared name is the same defect as naming it directly —
        // reported once, naming the undeclared type at the end of the
        // chain, not once per link.
        var errors = Analyze("program Test;\ntype A = Missing;\nvar x: A;\nbegin\n  x := 42;\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].Message, Does.Contain("Undefined type 'missing'").IgnoreCase);
            Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0004"));
        }
    }

[Test]
    public void Analyze_SubrangeWithNamedConstantBounds_ResolvesToIntegerForTypeCheck()
    {
        // The bounds are named integer constants, not literals: the
        // subrange is still an integer type, so the check applies exactly
        // as it does for 0..9. (CodeRabbit review on PR #77.)
        var errors = Analyze("program Test;\nconst Lo = 0; Hi = 9;\ntype T = Lo..Hi;\nvar d: T;\nbegin\n  d := 'x';\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].Message, Does.Contain("Type mismatch: cannot assign 'x' to Integer variable 'd'"));
            Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0002"));
        }
    }

    [Test]
    public void Analyze_DeclaredTypeShadowingBuiltInName_WinsOverBuiltIn()
    {
        // byte is not a reserved word, so a type section may redeclare
        // it: the declared definition (Integer) governs, not the
        // predeclared byte type, and the string-to-Integer check
        // applies. (Greptile review on PR #77.)
        var errors = Analyze("program Test;\ntype byte = Integer;\nvar x: byte;\nbegin\n  x := 'hello';\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].Message, Does.Contain("Type mismatch: cannot assign 'hello' to Integer variable 'x'"));
            Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0002"));
        }

        // Control: redeclaring byte as the predeclared byte itself is
        // not an undefined type and does not become Integer — the
        // right-hand side binds to the built-in in scope there.
        var control = Analyze("program Test;\ntype byte = byte;\nvar x: byte;\nbegin\n  x := 'hello';\nend.");
        Assert.That(control, Is.Empty);

        // Every non-reserved built-in name behaves the same, directly
        // and through an alias chain naming the redeclared type.
        // (CodeRabbit review on PR #77 raised the same defect.)
        foreach (string name in new[] { "byte", "word", "shortint", "longint" })
        {
            var direct = Analyze($"program Test;\ntype {name} = Integer;\nvar x: {name};\nbegin\n  x := true;\nend.");
            var chained = Analyze($"program Test;\ntype {name} = Integer; T = {name};\nvar x: T;\nbegin\n  x := true;\nend.");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(direct, Has.Length.EqualTo(1), name);
                Assert.That(direct[0].ErrorCode, Is.EqualTo("PAS0002"), name);
                Assert.That(chained, Has.Length.EqualTo(1), name);
                Assert.That(chained[0].ErrorCode, Is.EqualTo("PAS0002"), name);
            }
        }
    }

    [Test]
    public void Analyze_SubrangeWithAliasedConstantBound_ResolvesToIntegerForTypeCheck()
    {
        // B and C are aliases for the integer constant A, so subrange
        // bounds naming them classify the subrange as an integer type
        // exactly as bounds naming A directly do. Both bounds go
        // through aliases: a literal bound would classify the subrange
        // on its own and mask the defect. (Greptile review on PR #77:
        // the visitor emitted no Identifier for a named constant
        // value, so the aliases' kinds were never recorded.)
        var errors = Analyze("program Test;\nconst A = 0; B = A; C = A;\ntype T = B..C;\nvar d: T;\nbegin\n  d := 'x';\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].Message, Does.Contain("Type mismatch: cannot assign 'x' to Integer variable 'd'"));
            Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0002"));
        }

        // A signed alias carries the same kind through its sign.
        var signed = Analyze("program Test;\nconst A = 0; B = -A; C = A;\ntype T = B..C;\nvar d: T;\nbegin\n  d := 'x';\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(signed, Has.Length.EqualTo(1));
            Assert.That(signed[0].ErrorCode, Is.EqualTo("PAS0002"));
        }
    }

    [Test]
    public void Analyze_LocalTypeShadowsTargetName_OuterAliasKeepsItsBinding()
    {
        // B is bound to Integer where it is declared. A procedure-local
        // type named A must not retroactively rebind the outer B to
        // string. (CodeRabbit review on PR #77.)
        var errors = Analyze("program Test;\ntype A = Integer; B = A;\nprocedure P;\ntype A = string;\nvar x: B;\nbegin\n  x := 'hello';\nend;\nbegin\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].Message, Does.Contain("Type mismatch: cannot assign 'hello' to Integer variable 'x'"));
            Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0002"));
        }
    }

    [Test]
    public void Analyze_BareFileType_NoUndefinedTypeDiagnostic()
    {
        // Bare `file` is an inline file type in the grammar, not a
        // reference to a type named 'file' that must be declared.
        // (CodeRabbit review on PR #77.)
        var errors = Analyze("program Test;\nvar f: file;\nbegin\nend.");
        Assert.That(errors, Is.Empty);
    }

    [Test]
    public void Analyze_BuiltInAndDeclaredTypes_NoUndefinedTypeDiagnostic()
    {
        // Guard: built-in type names and names declared in the type
        // section are defined types — the undefined-type check must not
        // reject valid declarations.
        var errors = Analyze("program Test;\ntype TScore = Integer;\nvar x: Integer; s: string; b: Boolean; t: TScore;\nbegin\n  x := 1;\n  s := 'hello';\n  b := true;\n  t := 42;\nend.");
        Assert.That(errors, Is.Empty);
    }

    [Test]
    public void MixedCaseReferenceToIntegerVariableReportsTypeMismatch()
    {
        // Pascal identifiers are case-insensitive, so X is x — and the
        // type check must use the declaration's offset, not the reference's,
        // or the lookup misses and the mismatch is silently accepted.
        // (CodeRabbit review on PR #78.)
        var errors = Analyze("program Test;\nvar x: Integer;\nbegin\n  X := 'hello';\nend.");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].Message, Does.Contain("Type mismatch: cannot assign 'hello' to Integer variable 'x'"));
            Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0002"));
        }
    }

    [Test]
    public void MixedCaseAssignmentToIntegerVariableIsAccepted()
    {
        var errors = Analyze("program Test;\nvar x: Integer;\nbegin\n  X := 42;\nend.");

        Assert.That(errors, Is.Empty,
            "a valid assignment through a differently-cased reference is not an error — Pascal identifiers are case-insensitive");
    }

    [Test]
    public void MixedCaseTypeMismatchNamesTheReferencedVariable()
    {
        // With two Integer variables, the mismatch must name the one
        // actually assigned through — the index must map the reference to
        // that variable's declaration, not any same-named one.
        var errors = Analyze("program Test;\nvar a: Integer; var b: Integer;\nbegin\n  B := 'hello';\nend.");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].Message, Does.Contain("Integer variable 'b'"));
            Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0002"));
        }
    }

    [Test]
    public void ShadowedNameResolvesToLocalDeclaration()
    {
        // A function-local variable shadows an outer variable of the same
        // name in different case: the reference inside the function must
        // resolve to the local, not the outer. (CodeRabbit review on
        // PR #78: the exact-offset shortcut returned the outer declaration
        // even though the name index held the shadowing local, so the type
        // check reported a PAS0002 for a string target.)
        var errors = Analyze("program Test;\nvar Value: Integer;\nfunction F: Integer;\nvar value: string;\nbegin\n  Value := 'hello';\nend;\nbegin\nend.");

        Assert.That(errors, Is.Empty,
            "Value inside the function is the local string variable, not the outer Integer — assigning a string to it is not a type mismatch");
    }

    [Test]
    public void FunctionNameDoesNotInheritEnclosingVariableType()
    {
        // A function whose name matches an enclosing variable in a
        // different case must not inherit that variable's type: the
        // visitor interns the function name lowercased, so it shares the
        // global's pool offset, and the result variable itself carries no
        // type (the return type is not recorded). Assigning a value of the
        // function's own return type is therefore not a mismatch.
        // (CodeRabbit review on PR #78.)
        var errors = Analyze("program Test;\nvar f: Integer;\nprocedure P;\nfunction F: Boolean;\nbegin\n  F := true;\nend;\nbegin\nend;\nbegin\nend.");

        Assert.That(errors, Is.Empty,
            "F is a Boolean function — assigning true to its result is not a type mismatch, even though a global Integer f shares the name");
    }

    [Test]
    public void Analyze_ParameterDeclaredWithUndeclaredType_ReportsUndefinedType()
    {
        // A procedure parameter with a type name that is neither built in
        // nor declared in a type section must be a loud diagnostic,
        // exactly like a variable declaration — not silently accepted.
        var errors = Analyze("program Test;\nprocedure P(x: TMissing);\nbegin\nend;\nbegin\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].Message, Does.Contain("Undefined type 'tmissing'").IgnoreCase);
            Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0004"));
        }
    }

    [Test]
    public void Analyze_ParameterWithAliasedIntegerType_RejectsStringLiteral()
    {
        // A parameter declared with a named type that resolves to Integer
        // (e.g., type T = Integer; procedure P(x: T)) must trigger the
        // string-to-Integer check exactly as a plain Integer parameter does.
        var errors = Analyze("program Test;\ntype T = Integer;\nprocedure P(x: T);\nbegin\n  x := 'hello';\nend;\nbegin\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].Message, Does.Contain("Type mismatch: cannot assign 'hello' to Integer variable 'x'"));
            Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0002"));
        }
    }

    [Test]
    public void Analyze_ParameterWithAliasedIntegerType_RejectsBooleanLiteral()
    {
        // Same as above but with a boolean literal (true/false) — the
        // mismatch must name the boolean value, not the alias.
        var errors = Analyze("program Test;\ntype T = Integer;\nprocedure P(x: T);\nbegin\n  x := true;\nend;\nbegin\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].Message, Does.Contain("Type mismatch: cannot assign 'true' to Integer variable 'x'"));
            Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0002"));
        }
    }

    [Test]
    public void Analyze_ParameterWithIntegerType_AcceptsIntegerLiteral()
    {
        // Guard: a valid integer assignment to an Integer parameter must
        // still compile without errors.
        var errors = Analyze("program Test;\ntype T = Integer;\nprocedure P(x: T);\nbegin\n  x := 42;\nend;\nbegin\nend.");
        Assert.That(errors, Is.Empty);
    }

    [Test]
    public void Analyze_ParameterAliasToUndeclaredType_ReportsUndefinedType()
    {
        // An alias chain in a parameter type that ends at an undeclared
        // name is the same defect as naming it directly — reported once,
        // naming the undeclared type at the end of the chain.
        var errors = Analyze("program Test;\ntype A = Missing;\nprocedure P(x: A);\nbegin\nend;\nbegin\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].Message, Does.Contain("Undefined type 'missing'").IgnoreCase);
            Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0004"));
        }
    }

    [Test]
    public void Analyze_CallWithStringLiteralToIntegerParameter_ReportsTypeMismatch()
    {
        // A string literal passed to an Integer value parameter must be
        // reported as a type mismatch at the call site (PAS0002).
        var errors = Analyze("program Test;\nprocedure P(x: Integer);\nbegin\nend;\nbegin\n  P('hello');\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].Message, Does.Contain("Type mismatch: cannot pass"));
            Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0002"));
        }
    }

    [Test]
    public void Analyze_CallWithBooleanLiteralToIntegerParameter_ReportsTypeMismatch()
    {
        // A boolean literal passed to an Integer value parameter must be
        // reported as a type mismatch at the call site (PAS0002).
        var errors = Analyze("program Test;\nprocedure P(x: Integer);\nbegin\nend;\nbegin\n  P(true);\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].Message, Does.Contain("Type mismatch: cannot pass"));
            Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0002"));
        }
    }

    [Test]
    public void Analyze_CallWithIntegerLiteralToIntegerParameter_NoError()
    {
        // Guard: a valid integer argument to an Integer parameter must
        // still compile without errors.
        var errors = Analyze("program Test;\nprocedure P(x: Integer);\nbegin\nend;\nbegin\n  P(42);\nend.");
        Assert.That(errors, Is.Empty);
    }

    [Test]
    public void Analyze_CallWithStringToAliasedIntegerParameter_ReportsTypeMismatch()
    {
        // A parameter declared with a named type that resolves to Integer
        // must trigger the type check at the call site.
        var errors = Analyze("program Test;\ntype T = Integer;\nprocedure P(x: T);\nbegin\nend;\nbegin\n  P('hello');\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].Message, Does.Contain("Type mismatch: cannot pass"));
            Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0002"));
        }
    }

    [Test]
    public void Analyze_CallWithBooleanToAliasedIntegerParameter_ReportsTypeMismatch()
    {
        var errors = Analyze("program Test;\ntype T = Integer;\nprocedure P(x: T);\nbegin\nend;\nbegin\n  P(true);\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].Message, Does.Contain("Type mismatch: cannot pass"));
            Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0002"));
        }
    }

    [Test]
    public void Analyze_FunctionCallWithStringToIntegerParameter_ReportsTypeMismatch()
    {
        // Function calls in expressions must also check argument types.
        var errors = Analyze("program Test;\nfunction F(x: Integer): Integer;\nbegin\n  F := 0;\nend;\nvar y: Integer;\nbegin\n  y := F('hello');\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].Message, Does.Contain("Type mismatch: cannot pass"));
            Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0002"));
        }
    }

    [Test]
    public void Analyze_FunctionCallWithBooleanToIntegerParameter_ReportsTypeMismatch()
    {
        var errors = Analyze("program Test;\nfunction F(x: Integer): Integer;\nbegin\n  F := 0;\nend;\nvar y: Integer;\nbegin\n  y := F(true);\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].Message, Does.Contain("Type mismatch: cannot pass"));
            Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0002"));
        }
    }

    [Test]
    public void Analyze_CallWithMultipleParameters_ChecksEach()
    {
        // Each parameter is checked at its own position: the second
        // argument mismatches the second parameter.
        var errors = Analyze("program Test;\nprocedure P(x: Integer; y: Integer);\nbegin\nend;\nbegin\n  P(42, 'hello');\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].Message, Does.Contain("Type mismatch: cannot pass"));
            Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0002"));
        }
    }

    [Test]
    public void Analyze_CallWithWrongArgumentCount_NoTypeCheckCrash()
    {
        // Argument count mismatch is a separate concern (handled in the
        // backend); the type checker should not crash on wrong arity.
        var errors = Analyze("program Test;\nprocedure P(x: Integer; y: Integer);\nbegin\nend;\nbegin\n  P(42);\nend.");
        Assert.That(errors, Is.Empty);
    }

    [Test]
    public void Analyze_CallWithMatchingLiteralTypes_NoError()
    {
        // Guard: the check is against the parameter's type, not a blanket
        // rejection of string and boolean literal arguments.
        var errors = Analyze("program Test;\nprocedure P(s: string; b: Boolean);\nbegin\nend;\nbegin\n  P('hello', true);\nend.");
        Assert.That(errors, Is.Empty);
    }

    [Test]
    public void Analyze_CallToNestedCallableSharingEnclosingName_NoError()
    {
        // The inner Q shadows the outer Q in the outer body, so the
        // call there targets the inner declaration and is not
        // recursion, even though both declarations share the name.
        var errors = Analyze(
            "program Test;\n" +
            "procedure Q;\n" +
            "  procedure Q;\n" +
            "  begin\n" +
            "  end;\n" +
            "begin\n" +
            "  Q;\n" +
            "end;\n" +
            "begin\n" +
            "  Q;\n" +
            "end.");
        Assert.That(errors, Is.Empty);
    }

    [Test]
    public void Analyze_InnerCallableCallingItself_ReportsRecursiveCall()
    {
        // Guard: shadowing does not license true recursion — inside
        // the inner Q, the name binds to the inner declaration, so a
        // call there is a recursive call to itself.
        var errors = Analyze(
            "program Test;\n" +
            "procedure Q;\n" +
            "  procedure Q;\n" +
            "  begin\n" +
            "    Q;\n" +
            "  end;\n" +
            "begin\n" +
            "end;\n" +
            "begin\n" +
            "  Q;\n" +
            "end.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].Message, Does.Contain("Recursive call to 'q'"));
            Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0005"));
        }
    }

    [Test]
    public void Analyze_CallableCallingItself_ReportsRecursiveCall()
    {
        // Guard: with no shadowing declaration, a call naming the
        // enclosing callable is still recursion.
        var errors = Analyze(
            "program Test;\n" +
            "procedure Q;\n" +
            "begin\n" +
            "  Q;\n" +
            "end;\n" +
            "begin\n" +
            "  Q;\n" +
            "end.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].Message, Does.Contain("Recursive call to 'q'"));
            Assert.That(errors[0].ErrorCode, Is.EqualTo("PAS0005"));
        }
    }

    [Test]
    public void Analyze_WrappedArrayDeclaration_StillChecksElementType()
    {
        // Source whitespace is not significant in Pascal: wrapping the
        // declaration after 'of', or between 'packed' and 'array', must
        // not skip the element type check — otherwise a string literal
        // assigned to an Integer element is silently accepted.
        // (CodeRabbit review on PR #95.)
        var wrappedOf = Analyze("program Test;\nvar a: array[1..2] of\n  Integer;\nbegin\n  a[1] := '300';\nend.");
        var wrappedPacked = Analyze("program Test;\nvar a: packed\n  array[1..2] of Integer;\nbegin\n  a[1] := '300';\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(wrappedOf, Has.Length.EqualTo(1));
            Assert.That(wrappedOf[0].ErrorCode, Is.EqualTo("PAS0002"));
            Assert.That(wrappedPacked, Has.Length.EqualTo(1));
            Assert.That(wrappedPacked[0].ErrorCode, Is.EqualTo("PAS0002"));
        }
    }

    [Test]
    public void Analyze_SubrangeElementArray_StillChecksElementType()
    {
        // An integer subrange element (0..255) is numeric: a string or
        // boolean literal assigned to it is the same mismatch as for an
        // Integer element, or the literal reaches the one-byte write as
        // its numeric text (300 truncated to 44). A character subrange
        // element is not numeric and keeps accepting character literals.
        // (CodeRabbit review on PR #95.)
        var stringLiteral = Analyze("program Test;\nvar a: array[1..2] of 0..255;\nbegin\n  a[1] := '300';\nend.");
        var booleanLiteral = Analyze("program Test;\nvar a: array[1..2] of 0..255;\nbegin\n  a[1] := true;\nend.");
        var validValue = Analyze("program Test;\nvar a: array[1..2] of 0..255;\nbegin\n  a[1] := 200;\nend.");
        var charSubrange = Analyze("program Test;\nvar a: array[1..2] of 'a'..'z';\nbegin\n  a[1] := 'x';\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stringLiteral, Has.Length.EqualTo(1));
            Assert.That(stringLiteral[0].ErrorCode, Is.EqualTo("PAS0002"));
            Assert.That(booleanLiteral, Has.Length.EqualTo(1));
            Assert.That(booleanLiteral[0].ErrorCode, Is.EqualTo("PAS0002"));
            Assert.That(validValue, Is.Empty);
            Assert.That(charSubrange, Is.Empty);
        }
    }

    [Test]
    public void Analyze_CommentedArrayDeclaration_StillChecksElementType()
    {
        // The lexer skips comments, so a comment in the declared type
        // text is not part of the type: 'array[1..2] of {units} Integer'
        // is an Integer-element array and the element type check
        // applies exactly as without the comment — otherwise a string
        // literal assigned to an Integer element is silently accepted
        // by adding a comment. A valid assignment to the commented
        // declaration stays accepted. (CodeRabbit review on PR #95.)
        var commented = Analyze("program Test;\nvar a: array[1..2] of {units} Integer;\nbegin\n  a[1] := 'AB';\nend.");
        var packedCommented = Analyze("program Test;\nvar a: packed{dense}array[1..2] of{units}Integer;\nbegin\n  a[1] := 'AB';\nend.");
        var validValue = Analyze("program Test;\nvar a: array[1..2] of {units} Integer;\nbegin\n  a[1] := 7;\nend.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(commented, Has.Length.EqualTo(1));
            Assert.That(commented[0].ErrorCode, Is.EqualTo("PAS0002"));
            Assert.That(packedCommented, Has.Length.EqualTo(1));
            Assert.That(packedCommented[0].ErrorCode, Is.EqualTo("PAS0002"));
            Assert.That(validValue, Is.Empty);
        }
    }
}
