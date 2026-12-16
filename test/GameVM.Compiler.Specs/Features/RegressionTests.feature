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
    # sum := 1 + 2 + ... + 10 = 55. i occupies $80-$81 (the step can
    # carry past a byte, so the control variable is two slots), which
    # puts sum's low byte at $82.
    And MAME execution output should contain "$82: 37"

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
    # Parameters and the result live in static slots, so recursion is a
    # loud diagnostic, not a silent overwrite of the caller's values.
    And the error message contains "Recursive call to 'recursive' is not supported"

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
    # x counts to 100. i occupies $80-$81 (two slots, as in Bug #007),
    # which puts x's low byte at $82.
    And MAME execution output should contain "$82: 64"

  Scenario: Parameter shadowing a global does not overwrite it
    Given the following Pascal program:
      """
      program ParamScope;
      var x, result: Integer;
      function F(x: Integer): Integer;
      begin
          F := x;
      end;
      begin
          x := 9;
          result := F(2);
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # The parameter is F's own slot: the global x keeps 9 ($80) and
    # result receives the argument value 2 ($81). Sharing one slot
    # for both x's would leave $80 holding 2.
    And MAME execution output should contain "$80: 09"
    And MAME execution output should contain "$81: 02"

  Scenario: For downto zero finishes instead of wrapping
    Given the following Pascal program:
      """
      program DowntoZero;
      var x, i: Integer;
      begin
          x := 0;
          for i := 3 downto 0 do
              x := x + 1;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # Four iterations (3, 2, 1, 0), so x = 4 at $80. Stepping past
    # zero would wrap i to 65535 and the loop would never halt.
    And MAME execution output should contain "$80: 04"

  Scenario: For loop with negative bounds runs the body
    Given the following Pascal program:
      """
      program NegativeBounds;
      var x, i: Integer;
      begin
          x := 0;
          for i := -2 to 2 do
              x := x + 1;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # Five iterations (-2, -1, 0, 1, 2), so x = 5 at $80. An unsigned
    # bound test reads -2 as 65534 and skips the body entirely.
    And MAME execution output should contain "$80: 05"

  Scenario: Double negation condition runs the then-arm
    Given the following Pascal program:
      """
      program DoubleNot;
      var x, a: Integer;
      begin
          a := 1;
          x := 0;
          if not not a then
              x := 1;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # not not a with a = 1 is true, so x = 1 at $80. Complementing
    # the inner not bitwise ($FE, still nonzero) would skip the arm.
    And MAME execution output should contain "$80: 01"

  Scenario: Negated comparisons branch on the negated truth
    Given the following Pascal program:
      """
      program NegatedComparisons;
      var x, a, b: Integer;
      begin
          a := 5;
          b := 3;
          x := 0;
          if not (a > b) then
              x := x + 1;
          if not (a <= b) then
              x := x + 2;
          if not (a >= b) then
              x := x + 4;
          if not (a < b) then
              x := x + 8;
          if not (a = b) then
              x := x + 16;
          if not (a <> b) then
              x := x + 32;
          if a > b then
              x := x + 64;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # With a = 5, b = 3 the true arms are not <=, not <, not =, and
    # bare >, so x = 2 + 8 + 16 + 64 = 90 = $5A at $80. Treating
    # >, <=, or >= as equality under not ran the wrong arms.
    And MAME execution output should contain "$80: 5A"

  Scenario: Negative comparisons branch on signed order
    Given the following Pascal program:
      """
      program NegativeComparisons;
      var x, a, b: Integer;
      begin
          a := -5;
          b := 3;
          x := a < b;
          if a > b then
              x := x + 2;
          if b > a then
              x := x + 4;
          if a >= b then
              x := x + 8;
          if a <= b then
              x := x + 16;
          if b <= a then
              x := x + 32;
          if b >= a then
              x := x + 64;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # Signed order with a = -5, b = 3: a < b materializes 1, and the
    # true arms are b > a, a <= b, and b >= a, so x = 1 + 4 + 16 + 64
    # = 85 = $55 at $80. The unsigned carry encoding read -5 as 65531
    # and chose the opposite arm for every relation here.
    And MAME execution output should contain "$80: 55"
