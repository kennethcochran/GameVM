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

  Scenario: Membership In A Set Takes The Then Arm For A Member
    Given the following Pascal program:
      """
      program SetMembership;
      var x: integer;
      var y: integer;
      begin
          x := 2;
          y := 0;
          if x in [1, 2, 3] then
              y := 1;
      end.
      """
    When I compile the program
    And I run the program in MAME
    # x allocates to $80 and y to $81. 2 is a member of [1, 2, 3], so
    # the then-arm must run and y must end at 1.
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    And MAME execution output should contain "$80: 02"
    And MAME execution output should contain "$81: 01"

  Scenario: Membership In A Set Skips The Then Arm For A Non Member
    Given the following Pascal program:
      """
      program SetNonMembership;
      var x: integer;
      var y: integer;
      begin
          x := 5;
          y := 0;
          if x in [1, 2, 3] then
              y := 1;
      end.
      """
    When I compile the program
    And I run the program in MAME
    # x allocates to $80 and y to $81. 5 is not a member of [1, 2, 3],
    # so the then-arm must not run and y must stay 0. Together with the
    # member scenario this pins "exactly when": membership is a real
    # bit test, not a comparison path that always yields 1.
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    And MAME execution output should contain "$80: 05"
    And MAME execution output should contain "$81: 00"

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
