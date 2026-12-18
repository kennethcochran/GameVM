Feature: Compilation Pipeline
  As a developer
  I want to compile Pascal programs to Atari 2600 bytecode
  So that I can create games for the Atari 2600

  Scenario: Compile simple Pascal program
    Given a minimal Pascal program
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"

  Scenario: Compile program with variables
    Given a Pascal program with variable declarations
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # x := 42, so zero-page $80 must hold $2A
    And MAME execution output should contain "$80: 2A"

  Scenario: Compile program with functions
    Given a Pascal program with function definitions
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # result := Add(5, 3) = 8, so zero-page $80 must hold $08
    And MAME execution output should contain "$80: 08"
