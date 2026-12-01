Feature: Integer values wider than 8 bits
  As a programmer
  I want integer values above 255 to work correctly
  So that I can count, add, and store numbers bigger than a single byte

  Scenario: Storing and reading back a value greater than 255
    Given the following Pascal program:
      """
      program Probe;
      var x, y: Integer;
      begin
        x := 300;
        y := x;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # x = 300 ($012C) at $80/$81, y = 300 at $82/$83
    And MAME execution output should contain "$80: 2C"
    And MAME execution output should contain "$81: 01"
    And MAME execution output should contain "$82: 2C"
    And MAME execution output should contain "$83: 01"

  Scenario: Adding two values above 255 carries into the high byte
    Given the following Pascal program:
      """
      program Probe;
      var x, y, z: Integer;
      begin
        x := 300;
        y := 500;
        z := x + y;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # z = 300 + 500 = 800 ($0320) at $84/$85
    And MAME execution output should contain "$84: 20"
    And MAME execution output should contain "$85: 03"

  Scenario: Comparing a value above 255 against zero compares both bytes
    Given the following Pascal program:
      """
      program Probe;
      var x, y: Integer;
      begin
        x := 256;
        if x = 0 then
          y := 1;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # x = 256 ($0100) at $80/$81, and the branch does not run, so y stays 0
    And MAME execution output should contain "$80: 00"
    And MAME execution output should contain "$81: 01"
    And MAME execution output should contain "$82: 00"

  Scenario: A less-than comparison above 255 compares the high byte first
    Given the following Pascal program:
      """
      program Probe;
      var x, y: Integer;
      begin
        x := 256;
        if x < 1 then
          y := 1;
      end.
      """
    When I compile the program
    And I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # x = 256 ($0100) at $80/$81, and the branch does not run, so y stays 0
    And MAME execution output should contain "$80: 00"
    And MAME execution output should contain "$81: 01"
    And MAME execution output should contain "$82: 00"
