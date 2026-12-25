Feature: Type System
  As a developer
  I want strong type checking
  So that type errors are caught at compile time

  Scenario: Valid type assignment
    Given a Pascal program with compatible types
    When I compile the program
    Then the compilation succeeds
    When I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # x := 42, so zero-page $80 must hold $2A
    And MAME execution output should contain "$80: 2A"

  Scenario: Invalid type assignment
    Given a Pascal program with incompatible types
    When I compile the program
    Then the compilation fails
    And a type error is reported

  Scenario: Implicit type conversion
    Given a Pascal program with implicit type conversion
    When I compile the program
    Then the compilation succeeds
    When I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # x := 42 into a Real, so zero-page $80 must hold $2A
    And MAME execution output should contain "$80: 2A"

  # Out-of-bounds detection is not asserted here: the compiler accepts
  # arr[11] today, and bounds checking belongs to the arrays slice (#60).
  Scenario: In-bounds array access stores and retrieves the value
    Given a Pascal program with array access
    When I compile the program
    Then the compilation succeeds
    When I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # arr[1] := 42, then retrieved := arr[1]: what is fetched by index
    # must be what was stored, so retrieved (the first variable, at
    # $80) must hold $2A — the element's own address is layout, not
    # behavior, and is not asserted.
    And MAME execution output should contain "$80: 2A"

  Scenario: Named type resolves to its underlying type for type checking
    Given the following Pascal program:
      """
      program Test;
      type TScore = Integer;
      var s: TScore;
      begin
        s := 'hello';
      end.
      """
    When I compile the program
    Then the compilation fails
    And the error message contains "Type mismatch"

  Scenario: Variable declared with an undeclared type fails compilation
    Given the following Pascal program:
      """
      program Test;
      var s: TMissing;
      begin
        s := 42;
      end.
      """
    When I compile the program
    Then the compilation fails
    And the error message contains "Undefined type"

  Scenario: Variable declared with a named type compiles and stores its value
    Given the following Pascal program:
      """
      program Test;
      type TScore = Integer;
      var s: TScore;
      begin
        s := 42;
      end.
      """
    When I compile the program
    Then the compilation succeeds
    When I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # s := 42, so zero-page $80 must hold $2A
    And MAME execution output should contain "$80: 2A"

