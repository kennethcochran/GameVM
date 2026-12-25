Feature: Specs project is Gherkin-only
  As a contributor adding a test
  I want the Specs project to reject hand-written NUnit tests with guidance
  So that end-to-end behavior is expressed as scenarios and granular checks live with their component

  Scenario: A hand-written NUnit test in Specs is rejected with guidance
    Given a hand-written NUnit test method in the Specs project
    When the Specs project is analyzed
    Then the analysis fails with error GVM008 naming the method
    And the error tells me to write a scenario or relocate the test to a component unit-test project
    And the error tells me not to suppress it or add a baseline entry
