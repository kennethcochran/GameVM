Feature: Pascal Language Extended
  As a developer
  I want to use various Pascal language features
  So that I can write complex programs for the Atari 2600

  Scenario: Arithmetic Operations
    Given the following Pascal program:
      """
      program Arithmetic;
      var x, y, z: Integer;
      begin
          x := 5;
          y := 3;
          z := x + y;
          z := x - y;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # z ends as x - y = 2, so zero-page $82 must hold $02
    And MAME execution output should contain "$82: 02"

  # The comparison values are asserted here; they fail until
  # comparisons-as-values lands (#58).
  Scenario: Comparisons
    Given the following Pascal program:
      """
      program Comparisons;
      var x, y: Integer;
      var eq, ne, lt: Boolean;
      begin
          x := 5;
          y := 3;
          eq := x = y;
          ne := x <> y;
          lt := x < y;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # x = 5, y = 3: eq is false, ne is true, lt is false
    And MAME execution output should contain "$82: 00"
    And MAME execution output should contain "$83: 01"
    And MAME execution output should contain "$84: 00"

  Scenario: Nested Blocks
    Given the following Pascal program:
      """
      program NestedBlocks;
      begin
          begin
              begin
              end;
          end;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"

  Scenario: Type Conversion
    Given the following Pascal program:
      """
      program TypeConversion;
      var x: Integer;
          y: Real;
      begin
          x := 42;
          y := x;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # x := 42 and y := x, so both must hold $2A
    And MAME execution output should contain "$80: 2A"
    And MAME execution output should contain "$81: 2A"

  Scenario: Variable Scope and Function Calls
    Given the following Pascal program:
      """
      program VarScope;
      var global: Integer;
      function Add(a, b: Integer): Integer;
      begin
          Add := a + b;
      end;
      begin
          global := Add(5, 3);
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # global := Add(5, 3) = 8, so zero-page $80 must hold $08
    And MAME execution output should contain "$80: 08"

  Scenario: Built-in Functions fail loudly (no console on the 2600)
    Given the following Pascal program:
      """
      program BuiltinFunctions;
      begin
          write('Hello');
          writeln('World');
      end.
      """
    When I compile the program
    Then the compilation fails
    And the error message contains "not supported on the Atari 2600 target"

  Scenario: Complex Expressions
    Given the following Pascal program:
      """
      program Expressions;
      var x, y, z: Integer;
      begin
          x := 5;
          y := 3;
          z := (x + y) * 2 - 1;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # z := (5 + 3) * 2 - 1 = 15, so zero-page $82 must hold $0F
    And MAME execution output should contain "$82: 0F"

  Scenario: Loops
    Given the following Pascal program:
      """
      program Loops;
      var i: Integer;
      begin
          i := 0;
          while i < 10 do
          begin
              i := i + 1;
          end;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # i counts to 10, so zero-page $80 must hold $0A
    And MAME execution output should contain "$80: 0A"

  Scenario: Repeat Until Loop
    Given the following Pascal program:
      """
      program RepeatUntil;
      var x: Integer;
      begin
          x := 0;
          repeat
              x := x + 1;
          until x = 3;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # x counts to 3, so zero-page $80 must hold $03
    And MAME execution output should contain "$80: 03"

  Scenario: Edge Cases - Zero Value
    Given the following Pascal program:
      """
      program EdgeCases;
      var x: Integer;
      begin
          x := 0;
          if x = 0 then
              x := 1;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # x = 0, so the then-arm runs and x becomes 1
    And MAME execution output should contain "$80: 01"

  Scenario: Goto Jumps Over The Statements Between It And Its Label
    Given the following Pascal program:
      """
      program GotoSkip;
      label 1;
      var x: Integer;
      begin
          x := 1;
          goto 1;
          x := 2;
      1:  x := 3;
      end.
      """
    When I compile the program
    Then the compilation succeeds
    # Guarded byte pin: a9 01 85 80 is `x := 1` (LDA #1; STA $80) and
    # 4c is the JMP opcode that must immediately follow it. This guards
    # the silent miscompile where `goto` is dropped and execution falls
    # through into `x := 2` — no jump opcode would appear here — which
    # the MAME scenario alone would only catch at runtime.
    And the output binary should contain the hex sequence "a9 01 85 80 4c"

  Scenario: Case Of Dispatches To The Matching Branch
    Given the following Pascal program:
      """
      program CaseOf;
      var x: Integer;
      begin
          x := 2;
          case x of
              1: x := 10;
              2: x := 20;
              3: x := 30;
          else
              x := 40
          end;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # The selector is 2, so x becomes 20 ($14)
    And MAME execution output should contain "$80: 14"

  Scenario: Function call in an expression keeps its argument
    Given the following Pascal program:
      """
      program Test;
      var result: Integer;
      function Double(x: Integer): Integer;
      begin
          Double := x * 2;
      end;
      begin
          result := Double(5);
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # result := Double(5) = 10, so zero-page $80 must hold $0A
    And MAME execution output should contain "$80: 0A"
