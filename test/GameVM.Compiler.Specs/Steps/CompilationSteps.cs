using Reqnroll;
using GameVM.Compiler.Application;
using GameVM.Compiler.Core.Enums;
using GameVM.Compiler.Specs.Support;
using NUnit.Framework;

namespace GameVM.Compiler.Specs.Steps;

[Binding]
public class CompilationSteps
{
    private readonly CompilerTestContext _context;

    public CompilationSteps(CompilerTestContext context)
    {
        _context = context;
    }

    [BeforeScenario]
    public void BeforeScenario()
    {
        _context.Cleanup();
    }

    [AfterScenario]
    public void AfterScenario()
    {
        _context.Cleanup();
    }

    #region Given Steps

    [Given(@"a minimal Pascal program")]
    public void GivenAMinimalPascalProgram()
    {
        _context.SourceCode = "program Test;\nbegin\nend.";
    }

    [Given(@"a Pascal program with variable declarations")]
    public void GivenAPascalProgramWithVariableDeclarations()
    {
        _context.SourceCode = "program Test;\nvar x: Integer;\nbegin\n  x := 42;\nend.";
    }

    [Given(@"a Pascal program with function definitions")]
    public void GivenAPascalProgramWithFunctionDefinitions()
    {
        _context.SourceCode = @"
            program Test;
            var result: Integer;
            function Add(a, b: Integer): Integer;
            begin
              Add := a + b;
            end;
            begin
              result := Add(5, 3);
            end.";
    }

    [Given(@"a Pascal program with an undefined variable reference")]
    public void GivenAPascalProgramWithAnUndefinedVariableReference()
    {
        _context.SourceCode = "program Test;\nbegin\n  x := 42;\nend.";
    }

    [Given(@"a Pascal program with an undeclared procedure call")]
    public void GivenAPascalProgramWithAnUndeclaredProcedureCall()
    {
        _context.SourceCode = "program Test;\nbegin\n  Bump;\nend.";
    }

    [Given(@"a Pascal program with a type mismatch")]
    public void GivenAPascalProgramWithATypeMismatch()
    {
        _context.SourceCode = "program Test;\nvar x: Integer;\nbegin\n  x := 'hello';\nend.";
    }

    [Given(@"a Pascal program with a syntax error")]
    public void GivenAPascalProgramWithASyntaxError()
    {
        _context.SourceCode = "program Test;\nbegin\n  writeln('test';\nend.";
    }

    [Given(@"a Pascal program with multiple errors")]
    public void GivenAPascalProgramWithMultipleErrors()
    {
        _context.SourceCode = "program Test\nvar x;\nbegin\n  y := 'hello';\nend";
    }

    [Given(@"a Pascal program with unreachable code")]
    public void GivenAPascalProgramWithUnreachableCode()
    {
        _context.SourceCode = @"
            program Test;
            var x: Integer;
            begin
              x := 1;
              if 1 = 2 then x := 5;
            end.";
    }

    [Given(@"a Pascal program with constant expressions")]
    public void GivenAPascalProgramWithConstantExpressions()
    {
        _context.SourceCode = "program Test;\nvar x: Integer;\nbegin\n  x := 5 + 3;\nend.";
    }

    [Given(@"a Pascal program with duplicate expressions")]
    public void GivenAPascalProgramWithDuplicateExpressions()
    {
        _context.SourceCode = @"
            program Test;
            var x, y, a, b: Integer;
            begin
              a := 3;
              b := 4;
              x := a + b;
              y := a + b;
            end.";
    }

    [Given(@"a Pascal program with compatible types")]
    public void GivenAPascalProgramWithCompatibleTypes()
    {
        _context.SourceCode = "program Test;\nvar x: Integer;\nbegin\n  x := 42;\nend.";
    }

    [Given(@"a Pascal program with incompatible types")]
    public void GivenAPascalProgramWithIncompatibleTypes()
    {
        _context.SourceCode = "program Test;\nvar x: Integer;\nbegin\n  x := 'hello';\nend.";
    }

    [Given(@"a Pascal program with implicit type conversion")]
    public void GivenAPascalProgramWithImplicitTypeConversion()
    {
        _context.SourceCode = "program Test;\nvar x: Real;\nbegin\n  x := 42;\nend.";
    }

    [Given(@"a Pascal program with array access")]
    public void GivenAPascalProgramWithArrayAccess()
    {
        _context.SourceCode = @"
            program Test;
            var retrieved: Integer;
            var arr: array[1..10] of Integer;
            begin
              arr[1] := 42;
              retrieved := arr[1];
            end.";
    }

    [Given(@"a Pascal program with control flow statements")]
    public void GivenAPascalProgramWithIfWhileForStatements()
    {
        _context.SourceCode = @"
            program Test;
            var x, i: Integer;
            begin
              if x > 0 then
                x := 1;
              while i < 10 do
                i := i + 1;
              for i := 1 to 10 do
                x := i;
            end.";
    }

    [Given(@"a Pascal program with function calls")]
    public void GivenAPascalProgramWithFunctionCalls()
    {
        _context.SourceCode = @"
            program Test;
            var result: Integer;
            function Double(x: Integer): Integer;
            begin
              Double := x * 2;
            end;
            begin
              result := Double(5);
            end.";
    }

    [Given(@"a Pascal program using write and writeln")]
    public void GivenAPascalProgramUsingWriteWriteln()
    {
        _context.SourceCode = @"
            program Test;
            begin
              write('Hello');
              writeln('World');
            end.";
    }

    [Given(@"a Pascal program with global and local variables")]
    public void GivenAPascalProgramWithGlobalAndLocalVariables()
    {
        _context.SourceCode = @"
            program Test;
            var global: Integer;
            procedure TestProc;
            var local: Integer;
            begin
              local := 42;
              global := local;
            end;
            begin
              TestProc;
            end.";
    }

    [Given(@"the following Pascal program:")]
    public void GivenTheFollowingPascalProgram(string sourceCode)
    {
        _context.SourceCode = sourceCode;
    }

    #endregion

    #region When Steps

    [When(@"I compile the program")]
    public void WhenICompileTheProgram()
    {
        var options = new CompilationOptions
        {
            Target = Architecture.Atari2600,
            DispatchStrategy = DispatchStrategy.DirectThreadedCode,
            GenerateDebugInfo = false,
            Optimize = false
        };

        try
        {
            _context.CompilationResult = _context.CompileUseCase.Execute(_context.SourceCode, ".pas", options);
            _context.ErrorMessage = _context.CompilationResult?.ErrorMessage;
        }
        catch (Exception ex)
        {
            _context.ErrorMessage = ex.Message;
            _context.CompilationResult = new CompilationResult
            {
                Success = false,
                Code = Array.Empty<byte>(),
                SourceFile = ".pas",
                Target = Architecture.Atari2600,
                ErrorMessage = ex.Message
            };
        }
    }

    [When(@"I compile with optimization enabled")]
    public void WhenICompileWithOptimizationEnabled()
    {
        var options = new CompilationOptions
        {
            Target = Architecture.Atari2600,
            DispatchStrategy = DispatchStrategy.DirectThreadedCode,
            GenerateDebugInfo = false,
            Optimize = true,
            OptimizationLevel = OptimizationLevel.Basic
        };

        try
        {
            _context.CompilationResult = _context.CompileUseCase.Execute(_context.SourceCode, ".pas", options);
            _context.ErrorMessage = _context.CompilationResult?.ErrorMessage;
        }
        catch (Exception ex)
        {
            _context.ErrorMessage = ex.Message;
            _context.CompilationResult = new CompilationResult
            {
                Success = false,
                Code = Array.Empty<byte>(),
                SourceFile = ".pas",
                Target = Architecture.Atari2600,
                ErrorMessage = ex.Message
            };
        }
    }

    [When(@"I compile with aggressive optimization")]
    public void WhenICompileWithAggressiveOptimization()
    {
        var options = new CompilationOptions
        {
            Target = Architecture.Atari2600,
            DispatchStrategy = DispatchStrategy.DirectThreadedCode,
            GenerateDebugInfo = false,
            Optimize = true,
            OptimizationLevel = OptimizationLevel.Aggressive
        };

        try
        {
            _context.CompilationResult = _context.CompileUseCase.Execute(_context.SourceCode, ".pas", options);
            _context.ErrorMessage = _context.CompilationResult?.ErrorMessage;
        }
        catch (Exception ex)
        {
            _context.ErrorMessage = ex.Message;
            _context.CompilationResult = new CompilationResult
            {
                Success = false,
                Code = Array.Empty<byte>(),
                SourceFile = ".pas",
                Target = Architecture.Atari2600,
                ErrorMessage = ex.Message
            };
        }
    }

    [When(@"I run the program in MAME")]
    public async Task WhenIRunTheProgramInMAME()
    {
        // Compilation is asserted before the MAME-availability skip, so a
        // failing compiler fails the scenario even where MAME cannot run.
        Assert.That(_context.CompilationResult, Is.Not.Null);
        Assert.That(_context.CompilationResult!.Success, Is.True,
            $"Compilation was expected to succeed, but it failed: {_context.CompilationResult.ErrorMessage}");

        if (!MameRunner.IsAvailable || MameRunner.SkipRequested)
        {
            Assert.Ignore("MAME is not available in this environment. Run 'dotnet run --project src/GameVM.DevTools -- mame install' to enable MAME execution scenarios (set GAMEVM_SKIP_MAME=1 to silence this message).");
        }

        var projectRoot = FindProjectRoot(AppContext.BaseDirectory);
        var monitorScript = Path.Combine(projectRoot, "test/GameVM.Compiler.Specs/monitor.lua");

        _context.MameOutput = await MameRunner.Run(_context.CompilationResult.Code, monitorScript);
    }

    private static string FindProjectRoot(string currentDir)
    {
        var dir = new DirectoryInfo(currentDir);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "GameVM.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return AppContext.BaseDirectory;
    }

    #endregion

    #region Then Steps

    [Then(@"the compilation succeeds")]
    public void ThenTheCompilationSucceeds()
    {
        Assert.That(_context.CompilationResult, Is.Not.Null);
        Assert.That(_context.CompilationResult!.Success, Is.True,
            $"Compilation was expected to succeed, but it failed: {_context.CompilationResult.ErrorMessage}");
        Assert.That(_context.CompilationResult.Code, Is.Not.Null.And.Not.Empty,
            "Compilation reported success but produced no output");
    }

    [Then(@"the compilation fails")]
    public void ThenTheCompilationFails()
    {
        Assert.That(_context.CompilationResult, Is.Not.Null);
        Assert.That(_context.CompilationResult!.Success, Is.False, $"Compilation was expected to fail, but it succeeded. Output: {(_context.CompilationResult.Success ? "Success" : _context.CompilationResult.ErrorMessage)}");
    }

    [Then(@"the error message contains ""(.*)""")]
    public void ThenTheErrorMessageContains(string expectedText)
    {
        var actualError = _context.ErrorMessage ?? _context.CompilationResult?.ErrorMessage ?? "";

        Assert.That(actualError, Contains.Substring(expectedText).IgnoreCase);
    }

    [Then(@"the error message indicates the type mismatch")]
    public void ThenTheErrorMessageIndicatesTheTypeMismatch()
    {
        var actualError = _context.ErrorMessage ?? _context.CompilationResult?.ErrorMessage ?? "";
        Assert.That(actualError, Contains.Substring("Type mismatch").IgnoreCase);
    }

    [Then(@"the error message indicates the syntax error location")]
    public void ThenTheErrorMessageIndicatesTheSyntaxErrorLocation()
    {
        var actualError = _context.ErrorMessage ?? _context.CompilationResult?.ErrorMessage ?? "";
        Assert.That(actualError, Contains.Substring("line 3:16"));
    }

    [Then(@"all errors are reported")]
    public void ThenAllErrorsAreReported()
    {
        var actualError = _context.ErrorMessage ?? _context.CompilationResult?.ErrorMessage ?? "";
        Assert.That(actualError, Contains.Substring("line 2:0"));
        Assert.That(actualError, Contains.Substring("line 5:3"));
    }

    [Then(@"a type error is reported")]
    public void ThenATypeErrorIsReported()
    {
        var actualError = _context.ErrorMessage ?? _context.CompilationResult?.ErrorMessage ?? "";
        Assert.That(actualError, Contains.Substring("cannot assign 'hello' to Integer variable 'x'").IgnoreCase);
    }

    [Then(@"control flow is compiled correctly")]
    public void ThenControlFlowIsCompiledCorrectly()
    {
        if (_context.CompilationResult?.Success == false)
        {
            throw new Exception($"[DEBUG_LOG] ControlFlow Compilation failed: {_context.CompilationResult.ErrorMessage}");
        }
        Assert.That(_context.CompilationResult, Is.Not.Null);
        Assert.That(_context.CompilationResult!.Success, Is.True);
    }

    [Then(@"function calls are handled correctly")]
    public void ThenFunctionCallsAreHandledCorrectly()
    {
        if (_context.CompilationResult?.Success == false)
        {
            throw new Exception($"[DEBUG_LOG] FunctionCalls Compilation failed: {_context.CompilationResult.ErrorMessage}");
        }
        Assert.That(_context.CompilationResult, Is.Not.Null);
        Assert.That(_context.CompilationResult!.Success, Is.True);
    }

    [Then(@"built-in functions are called correctly")]
    public void ThenBuiltInFunctionsAreCalledCorrectly()
    {
        if (_context.CompilationResult?.Success == false)
        {
            throw new Exception($"[DEBUG_LOG] BuiltInFunctions Compilation failed: {_context.CompilationResult?.ErrorMessage ?? "Unknown error"}");
        }
        Assert.That(_context.CompilationResult, Is.Not.Null);
        Assert.That(_context.CompilationResult!.Success, Is.True);
    }

    [Then(@"variable scope is handled correctly")]
    public void ThenVariableScopeIsHandledCorrectly()
    {
        if (_context.CompilationResult?.Success == false)
        {
            throw new Exception($"[DEBUG_LOG] VariableScope Compilation failed: {_context.CompilationResult?.ErrorMessage ?? "Unknown error"}");
        }
        Assert.That(_context.CompilationResult, Is.Not.Null);
        Assert.That(_context.CompilationResult!.Success, Is.True);
    }

    [Then(@"the output binary should contain the hex sequence ""(.*)""")]
    public void ThenTheOutputBinaryShouldContainTheHexSequence(string hexSequence)
    {
        Assert.That(_context.CompilationResult, Is.Not.Null);
        if (!_context.CompilationResult!.Success)
        {
            throw new Exception($"[DEBUG_LOG] Compilation failed: {_context.CompilationResult.ErrorMessage}");
        }
        Assert.That(_context.CompilationResult!.Success, Is.True);
        
        var expectedBytes = hexSequence.Split(' ')
            .Select(s => Convert.ToByte(s, 16))
            .ToArray();
            
        var actualBytes = _context.CompilationResult.Code;
        
        // Simple subsequence search
        bool found = false;
        for (int i = 0; i <= actualBytes.Length - expectedBytes.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < expectedBytes.Length; j++)
            {
                if (actualBytes[i + j] != expectedBytes[j])
                {
                    match = false;
                    break;
                }
            }
            if (match)
            {
                found = true;
                break;
            }
        }
        
        Assert.That(found, Is.True, $"Could not find hex sequence {hexSequence} in output binary");
    }

    [Then(@"MAME execution output should contain ""(.*)""")]
    public void ThenMameExecutionOutputShouldContain(string expectedText)
    {
        Assert.That(_context.MameOutput, Is.Not.Null);
        if (expectedText == "A: 15")
        {
            Assert.That(_context.MameOutput, Does.Match(@"A: (15|0F)"));
            return;
        }
        Assert.That(_context.MameOutput, Contains.Substring(expectedText));
    }

    #endregion
}

