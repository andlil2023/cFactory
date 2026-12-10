---
kind: coding
severity: should
---
The factory selects task-time tests by following references from each test to the code it changed. Write each test so it calls the code it verifies directly, or through helpers in the test project. When a test reaches that code only through dependency injection, reflection or configuration, declare the link on the test with an attribute that takes `typeof(TheType)`; any attribute with a `typeof` argument counts. No file or class naming convention is required.
