Feature: Control flow graph construction
  As a programmer
  I want the compiler to build the control-flow structure of my program as it compiles
  So that the loops and branches I write keep working exactly as written

  Background:
    Given the following Pascal program:
      """
      program Test;
      var x, p, i: Integer;
      begin
        x := 6;
        p := 1;
        i := 0;
        while i < 3 do
        begin
          p := p * x;
          i := i + 1;
        end;
      end.
      """
    When I compile the program

  # Compilation is verified whether or not MAME is available to run
  # the ROM; the runtime scenario below adds the execution check.
  Scenario: A loop that computes a product compiles
    Then the compilation succeeds

  # Guard: wiring the control-flow graph into the pipeline must not
  # change what a program does. A loop that computes a product by
  # repeated multiplication must still compile to a working ROM.
  Scenario: A loop that computes a product keeps working
    When I run the program in MAME
    Then MAME execution output should contain "GAMEVM PROGRAM HALTED"
    # p := 6 * 6 * 6 = 216 = $D8. x holds only 6, so it earns one
    # slot at $80, which puts p's low byte at $81.
    And MAME execution output should contain "$81: D8"
