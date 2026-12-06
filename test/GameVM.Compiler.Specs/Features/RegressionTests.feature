Feature: Regression Tests
  As a developer
  I want to ensure that previously fixed bugs do not reappear
  So that the compiler remains stable

  Scenario: Bug #001 - Invalid Program Heading
    Given the following Pascal program:
      """
      program Bug001
      begin
          writeln('test');
      end.
      """
    When I compile the program
    Then the compilation fails
    And the error message contains "mismatched input 'begin'"

  Scenario: Bug #002 - Register Clobbering
    Given the following Pascal program:
      """
      program Bug002;
      var result: Integer;
      function Helper(n: Integer): Integer;
      begin
          Helper := 42;
      end;
      begin
          result := Helper(0);
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # result := Helper(0) = 42, so zero-page $80 must hold $2A
    And MAME execution output should contain "$80: 2A"

  Scenario: Bug #003 - Zero Page Overflow
    Given the following Pascal program:
      """
      program Bug003;
      var a, b, c, d, e, f, g, h, i, j: Integer;
      begin
          a := 1; b := 2; c := 3; d := 4; e := 5;
          f := 6; g := 7; h := 8; i := 9; j := 10;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # Ten one-byte variables at $80-$89, holding 1 through 10
    And MAME execution output should contain "$80: 01"
    And MAME execution output should contain "$81: 02"
    And MAME execution output should contain "$82: 03"
    And MAME execution output should contain "$83: 04"
    And MAME execution output should contain "$84: 05"
    And MAME execution output should contain "$85: 06"
    And MAME execution output should contain "$86: 07"
    And MAME execution output should contain "$87: 08"
    And MAME execution output should contain "$88: 09"
    And MAME execution output should contain "$89: 0A"

  Scenario: Bug #004 - Constant Folding
    Given the following Pascal program:
      """
      program Bug004;
      var x: Integer;
      begin
          x := 10 + 20 * 2;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # x := 10 + 20 * 2 = 50, so zero-page $80 must hold $32
    And MAME execution output should contain "$80: 32"

  Scenario: Bug #005 - Dead Code
    Given the following Pascal program:
      """
      program Bug005;
      var x: Integer;
      begin
          x := 1;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # x := 1, so zero-page $80 must hold $01
    And MAME execution output should contain "$80: 01"

  Scenario: Bug #006 - Type Mismatch
    Given the following Pascal program:
      """
      program Bug006;
      var x: Integer;
      begin
          x := 'string';
      end.
      """
    When I compile the program
    Then the compilation fails

  # The for loop body is never emitted today, so sum stays 0 and this
  # scenario fails until the for loop is fixed.
  Scenario: Bug #007 - Loop Optimization
    Given the following Pascal program:
      """
      program Bug007;
      var i, sum: Integer;
      begin
          sum := 0;
          for i := 1 to 10 do
              sum := sum + i;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # sum := 1 + 2 + ... + 10 = 55, so zero-page $81 must hold $37
    And MAME execution output should contain "$81: 37"

  Scenario: Bug #008 - Stack Overflow
    Given the following Pascal program:
      """
      program Bug008;
      procedure Recursive(n: Integer);
      begin
          if n > 0 then Recursive(n - 1);
      end;
      begin
          Recursive(5);
      end.
      """
    When I compile the program
    Then the compilation fails
    And the error message contains "Undefined procedure 'recursive'"

  Scenario: Bug #009 - ROM Size
    Given the following Pascal program:
      """
      program Bug009;
      begin
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"

  # The for loop body is never emitted today, so x stays 0 and this
  # scenario fails until the for loop is fixed.
  Scenario: Bug #010 - Performance
    Given the following Pascal program:
      """
      program Bug010;
      var i, x: Integer;
      begin
          for i := 1 to 100 do
              x := x + 1;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # x counts to 100, so zero-page $81 must hold $64
    And MAME execution output should contain "$81: 64"
