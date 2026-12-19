Feature: Atari 2600 Backend
  As a developer
  I want the compiler to generate valid Atari 2600 machine code
  So that I can run programs on vintage hardware

  Scenario: Hello World (Register Access)
    Given the following Pascal program:
      """
      program HelloWorld;
      var
          COLUBK: integer;
      begin
          COLUBK := 10;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # COLUBK is write-only, so the loaded value is read back from A ($0A)
    And MAME execution output should contain "A: 0A"

  Scenario: Constants
    Given the following Pascal program:
      """
      program Constants;
      const
          BLUE = 128;
      var
          COLUBK: integer;
      begin
          COLUBK := BLUE;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # COLUBK := 128, so A must hold $80
    And MAME execution output should contain "A: 80"

  Scenario: Memory Layout
    Given the following Pascal program:
      """
      program MemoryLayout;
      var
          x, y: integer;
      begin
          x := 1;
          y := 2;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # x := 1 at $80, y := 2 at $81
    And MAME execution output should contain "$80: 01"
    And MAME execution output should contain "$81: 02"

  Scenario: Arithmetic
    Given the following Pascal program:
      """
      program Arithmetic;
      var
          x: integer;
      begin
          x := 1 + 2;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # x := 1 + 2 = 3, so zero-page $80 must hold $03
    And MAME execution output should contain "$80: 03"

  Scenario: Register Allocation
    Given the following Pascal program:
      """
      program RegisterAllocation;
      var x, y, z: Integer;
      begin
          x := 1;
          y := 2;
          z := x + y;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # z := x + y = 3, so zero-page $82 must hold $03
    And MAME execution output should contain "$82: 03"
    # z := x + y must add y's VALUE: LDA $80; CLC; ADC $81; STA $82
    # (never ADC #$81 — that would add y's address, not its value)
    And the output binary should contain the hex sequence "a5 80 18 65 81 85 82"

  Scenario: Hardware Registers (TIA)
    Given the following Pascal program:
      """
      program HardwareRegisters;
      var
          COLUBK, COLUPF, COLUP0, COLUP1: integer;
      begin
          COLUBK := 1;
          COLUPF := 2;
          COLUP0 := 3;
          COLUP1 := 4;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # The TIA registers are write-only; the last value loaded is 4
    And MAME execution output should contain "A: 04"

  Scenario: ROM Generation (Size and Vectors)
    Given the following Pascal program:
      """
      program ROMGeneration;
      begin
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"

  Scenario: Unary minus on a constant folds to two's complement
    Given the following Pascal program:
      """
      program UnaryMinus;
      var
          x: integer;
      begin
          x := -5;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # x := -5, so the low byte at $80 must hold $FB
    And MAME execution output should contain "$80: FB"

  Scenario: Bitwise and, or, and not compute their values
    Given the following Pascal program:
      """
      program BitwiseOps;
      var x, y, z: Integer;
      begin
          y := 12;
          z := 10;
          x := y and z;
          x := y or z;
          x := not y;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # x ends as not y = not 12 = $FFF3, so its low byte at $80 must hold $F3
    # (x takes two slots for the 16-bit complement, so y is at $82 and z at $83)
    And MAME execution output should contain "$80: F3"
    # y and z (12 and 10 = 8) must use the 6502 AND: LDA $82; AND $83; STA $80
    # (never the comparison path, which would store 1)
    And the output binary should contain the hex sequence "a5 82 25 83 85 80"
    # not y must complement with EOR #$FF: LDA $82; EOR #$FF; STA $80
    # (never dropped — today the whole statement vanishes silently)
    And the output binary should contain the hex sequence "a5 82 49 ff 85 80"

  Scenario: And, or, and not used as branch conditions are evaluated before branching
    Given the following Pascal program:
      """
      program CondOps;
      var a, b, x: Integer;
      begin
          a := 1;
          b := 0;
          x := 0;
          if (a or b) then x := 1;
          if (a and b) then x := 2;
          if not a then x := 3;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # Only the first condition is true, so x ends as 1
    And MAME execution output should contain "$82: 01"
    # a or b as a condition must be evaluated with the 6502 ORA: LDA $80; ORA $81
    # (never compared — comparing a against b decides the branch on the wrong value)
    And the output binary should contain the hex sequence "a5 80 05 81"
    # not a as a condition is logical negation: LDA $80; CMP #$00, branching
    # past the then-arm when a is nonzero (never complemented — EOR #$FF
    # turns 1 into $FE, still nonzero, so the then-arm would run anyway)
    And the output binary should contain the hex sequence "a5 80 c9 00"
