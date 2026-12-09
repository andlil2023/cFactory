---
kind: coding
severity: should
roles: [investigate, replan]
---
When planning deletion of redundant tests, name the repository-relative paths of the unchanged replacement fixtures and the observable case outcomes or theory rows they retain. Name one task responsible for executing and verifying the whole retained set; have that task identify the configured check or gate and observable outcomes it must expose. Do not treat the presence of fixtures as proof they passed.
