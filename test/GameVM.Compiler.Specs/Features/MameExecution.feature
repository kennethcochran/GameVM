Feature: MAME Execution Validation
  As a developer
  I want to verify that compiled programs execute correctly in MAME
  So that I can ensure behavioral correctness on the target hardware

  Scenario: Basic MAME Execution
    Given the following Pascal program:
      """
      program MAMEValidation;
      var COLUBK: Integer;
      begin
          COLUBK := 10;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "--- GAMEVM MAME DUMP ---"
    And MAME execution output should contain "CPU state:"
    And MAME execution output should contain "TIA/RAM Dump:"

  Scenario: Constant Store Lands in RAM
    Given the following Pascal program:
      """
      program ConstantStore;
      var x: integer;
      begin
          x := 5;
      end.
      """
    When I compile the program
    And I run the program in MAME
    # x allocates to zero-page $80; the constant 5 must be in RAM at the sample frame
    Then MAME execution output should contain "$80: 05"

  Scenario: Read Variable and Subtract
    Given the following Pascal program:
      """
      program ReadSubtract;
      var x: integer;
      begin
          x := 5;
          x := x - 1;
      end.
      """
    When I compile the program
    And I run the program in MAME
    # x allocates to zero-page $80; after x := 5; x := x - 1, RAM must hold 4
    Then MAME execution output should contain "$80: 04"

  Scenario: Branch on Non-Zero (<> arm executes)
    Given the following Pascal program:
      """
      program BranchOnNonZero;
      var x: integer; y: integer;
      begin
          x := 5;
          if x <> 0 then y := 1;
      end.
      """
    When I compile the program
    And I run the program in MAME
    # x allocates to $80, y to $81; after x := 5; x <> 0 is true → y := 1
    Then MAME execution output should contain "$80: 05"
    And MAME execution output should contain "$81: 01"

  Scenario: Branch on Zero (= arm executes)
    Given the following Pascal program:
      """
      program BranchOnZero;
      var x: integer; y: integer;
      begin
          x := 0;
          if x = 0 then y := 1;
      end.
      """
    When I compile the program
    And I run the program in MAME
    # x allocates to $80, y to $81; after x := 0; x = 0 is true → y := 1
    Then MAME execution output should contain "$80: 00"
    And MAME execution output should contain "$81: 01"


  Scenario: TIA Register Side Effects
    Given the following Pascal program:
      """
      program TIASideEffects;
      var COLUBK: Integer;
      begin
          COLUBK := 15;
      end.
      """
    When I compile the program
    And I run the program in MAME
    # COLUBK ($09) is write-only, so we check the A register which held the value
    Then MAME execution output should contain "A: 15"

  Scenario: Wedge Loop Terminates
    Given the following Pascal program:
      """
      program WedgeLoop;
      var x: integer;
      begin
          x := 5;
          while x <> 0 do
            begin
              x := x - 1;
            end;
      end.
      """
    When I compile the program
    And I run the program in MAME
    # x allocates to $80; after the loop x should be 0. The "GAMEVM PROGRAM
    # HALTED" marker proves the program reached its JMP * halt loop
    # (termination); no hardcoded PC address needed.
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    And MAME execution output should contain "$80: 00"

  Scenario: Case Of Dispatches To The Matching Branch
    Given the following Pascal program:
      """
      program CaseOf;
      var x: integer;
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
    # x allocates to $80; the selector is 2, so the second arm runs and x
    # becomes 20 ($14) — the other arms and the else must not run. The
    # "GAMEVM PROGRAM HALTED" marker proves the program reached its JMP *
    # halt loop (termination); no hardcoded PC address needed.
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    And MAME execution output should contain "$80: 14"

  Scenario: Case Of Falls Through To Else For An Unmatched Selector
    Given the following Pascal program:
      """
      program CaseElse;
      var x: integer;
      begin
          x := 9;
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
    # No label matches 9, so the else arm runs and x becomes 40 ($28).
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    And MAME execution output should contain "$80: 28"

  Scenario: Repeat Until Loop Terminates With Condition Met
    Given the following Pascal program:
      """
      program RepeatUntil;
      var x: integer;
      begin
          x := 0;
          repeat
            x := x + 1;
          until x = 3;
      end.
      """
    When I compile the program
    And I run the program in MAME
    # x allocates to $80; the body runs until x reaches 3, then the loop
    # exits — and the body runs at least once even though the condition is
    # false on entry. The "GAMEVM PROGRAM HALTED" marker proves the program
    # reached its JMP * halt loop (termination); no hardcoded PC address needed.
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    And MAME execution output should contain "$80: 03"

  Scenario: Function Call Returns The Value Assigned To The Function Name
    Given the following Pascal program:
      """
      program FunctionReturn;
      var x: integer;
      var y: integer;
      function Seven(n: Integer): Integer;
      begin
          Seven := 42;
          y := 7;
      end;
      begin
          x := Seven(0);
      end.
      """
    When I compile the program
    And I run the program in MAME
    # x allocates to $80 and y to $81. Seven returns 42 by assigning its
    # function name, then does other work (y := 7) before returning, so
    # the value x receives must be the returned 42 ($2A), not the 7 the
    # callee computed last. Seven takes a parameter because that is the
    # call shape the frontend accepts: parameter passing and arity
    # checking landed with PR #83, and a bare zero-argument call is
    # still rejected as an undefined variable.
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    And MAME execution output should contain "$80: 2A"
    And MAME execution output should contain "$81: 07"

  Scenario: Function Return Value Is Used In An Expression
    Given the following Pascal program:
      """
      program FunctionReturnExpression;
      var x: integer;
      var y: integer;
      function Seven(n: Integer): Integer;
      begin
          Seven := 42;
          y := 7;
      end;
      begin
          x := Seven(0) + 1;
      end.
      """
    When I compile the program
    And I run the program in MAME
    # The call's value feeds the addition: x must become 42 + 1 = 43
    # ($2B) in RAM at $80, not 7 + 1 from the callee's last assignment.
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    And MAME execution output should contain "$80: 2B"

  Scenario: Each Function Call Returns Its Own Value
    Given the following Pascal program:
      """
      program FunctionReturnTwice;
      var x: integer;
      var y: integer;
      function Seven(n: Integer): Integer;
      begin
          y := y + 1;
          Seven := y;
      end;
      begin
          y := 40;
          x := Seven(0) + Seven(0);
      end.
      """
    When I compile the program
    And I run the program in MAME
    # The first call returns 41 and the second 42, so x ($80) must
    # hold 83 ($53) and y must end at 42 ($2A). The wide addition
    # result occupies the $80-$81 pair, so y allocates to $82.
    # Capturing each call's value at call time is what keeps the first
    # result from being overwritten by the second call.
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    And MAME execution output should contain "$80: 53"
    And MAME execution output should contain "$82: 2A"

  Scenario: Arithmetic Bitwise Comparison And Case Keep Their Meaning
    Given the following Pascal program:
      """
      program MlirOwnTypesGuard;
      var a, b, x, y, z: integer;
      begin
          a := 12;
          b := 5;
          x := a + b;
          x := x * b;
          x := x - b;
          y := a and b;
          y := y or b;
          if x < 100 then
              z := 1
          else
              z := 2;
          case z of
              1: z := 3;
              2: z := 4;
          else
              z := 5
          end;
      end.
      """
    When I compile the program
    And I run the program in MAME
    # a, b, and x allocate to $80 through $82; multiplication scratch takes
    # $83, then y and z allocate to $84 and $85. The arithmetic leaves x at
    # 80 ($50), the bitwise operations leave y at 5, and the less-than and
    # case decisions leave z at 3. This is the observable-behavior guard for
    # giving MLIR its own instruction kinds: the internal kind encoding
    # changes, but the program the programmer wrote must not.
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    And MAME execution output should contain "$82: 50"
    And MAME execution output should contain "$84: 05"
    And MAME execution output should contain "$85: 03"
