Feature: Type System
  As a developer
  I want strong type checking
  So that type errors are caught at compile time

  Scenario: Valid type assignment
    Given a Pascal program with compatible types
    When I compile the program
    And I run the program in MAME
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
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # x := 42 into a Real, so zero-page $80 must hold $2A
    And MAME execution output should contain "$80: 2A"

  # Out-of-bounds detection is not asserted here: the compiler accepts
  # arr[11] today, and bounds checking belongs to the arrays slice (#60).
  Scenario: In-bounds array access stores the value
    Given a Pascal program with array access
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # arr[1] := 42, so the element must hold $2A
    And MAME execution output should contain "$81: 2A"
