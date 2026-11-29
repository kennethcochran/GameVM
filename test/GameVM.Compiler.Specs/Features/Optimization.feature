Feature: Code Optimization
  As a developer
  I want my code to be optimized
  So that the generated code does only the work the program needs

  Scenario: Dead code elimination
    Given a Pascal program with unreachable code
    When I compile with optimization enabled
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # The constant-false branch never runs, so x stays 1
    And MAME execution output should contain "$80: 01"

  Scenario: Constant folding
    Given a Pascal program with constant expressions
    When I compile with optimization enabled
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # x := 5 + 3 = 8, so zero-page $80 must hold $08
    And MAME execution output should contain "$80: 08"

  Scenario: Common subexpression elimination
    Given a Pascal program with duplicate expressions
    When I compile with aggressive optimization
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # x := a + b and y := a + b with a = 3, b = 4, so both hold 7
    And MAME execution output should contain "$80: 07"
    And MAME execution output should contain "$82: 07"
